using System.Text.Json;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// Wire-format tests for AC-3 / DTS decoding (firmware ac3_decoding_spec.md).
/// Ported from BitstreamDecodeWireTests.swift.
/// </summary>
public class BitstreamDecodeWireTests
{
    [Fact]
    public void CommandIdsAndLayout()
    {
        Assert.Equal((ushort)0x0360, VC.INPUT.DECODE_CONFIG.Id);
        Assert.Equal((ushort)0x0328, VC.INPUT.SPDIF_RX_BITSTREAM_STATUS.Id);
        Assert.Equal(6284, BitstreamDecodeWire.BulkDecodeOffset);
        Assert.Equal(8, BitstreamDecodeWire.WireDecodeParamsSize);
        Assert.Equal(BitstreamDecodeWire.BulkParamsSizeV37,
                     BitstreamDecodeWire.BulkDecodeOffset + BitstreamDecodeWire.WireDecodeParamsSize);
        Assert.Equal((byte)0x0E, BitstreamDecodeWire.NotifyEvtSpdifFormat);

        var info = VendorCommandRegistry.Info(VC.INPUT.DECODE_CONFIG);
        Assert.NotNull(info);
        Assert.Equal(VendorReplyLength.Fixed(BitstreamDecodeWire.DecodeConfigSize), info!.GetLength);
    }

    [Fact]
    public void ConfigPayloadAndParse()
    {
        var c = new DecodeConfig();
        Assert.Equal(new byte[] { 1, 1, 1, 0 }, c.ToPayload());

        c = new DecodeConfig { Enabled = false, DrcMode = DecodeDrcMode.Half, DialnormMode = DecodeDialnormMode.Ignore };
        Assert.Equal(new byte[] { 0, 2, 0, 0 }, c.ToPayload());
        Assert.Equal(c, DecodeConfig.FromBytes(c.ToPayload()));

        // Out-of-range bytes are clamped before they are sent (firmware refuses them)
        // and read back as the defaults.
        var clamped = new DecodeConfig { Enabled = false, DrcMode = 9, DialnormMode = 7 };
        Assert.Equal(new byte[] { 0, 2, 1, 0 }, clamped.ToPayload());

        var wild = DecodeConfig.FromBytes(new byte[] { 1, 9, 7, 0 });
        Assert.NotNull(wild);
        Assert.Equal(DecodeDrcMode.Full, wild!.DrcMode);
        Assert.Equal(DecodeDialnormMode.Apply, wild.DialnormMode);

        Assert.Null(DecodeConfig.FromBytes(new byte[] { 1, 1 }));
    }

    [Fact]
    public void BulkSectionPlusOne()
    {
        var bulk = new byte[BitstreamDecodeWire.BulkParamsSizeV37];
        Assert.Equal(DecodeConfig.Defaults, DecodeConfig.FromBulk(bulk, BitstreamDecodeWire.BulkDecodeOffset));

        bulk[BitstreamDecodeWire.BulkDecodeOffset] = 1;     // off
        bulk[BitstreamDecodeWire.BulkDecodeOffset + 1] = 3; // half
        bulk[BitstreamDecodeWire.BulkDecodeOffset + 2] = 1; // ignore
        var c = DecodeConfig.FromBulk(bulk, BitstreamDecodeWire.BulkDecodeOffset);
        Assert.False(c.Enabled);
        Assert.Equal(DecodeDrcMode.Half, c.DrcMode);
        Assert.Equal(DecodeDialnormMode.Ignore, c.DialnormMode);

        bulk[BitstreamDecodeWire.BulkDecodeOffset + 1] = 4; // out of range takes the default
        Assert.Equal(DecodeDrcMode.Full, DecodeConfig.FromBulk(bulk, BitstreamDecodeWire.BulkDecodeOffset).DrcMode);
    }

    [Fact]
    public void StatusParse()
    {
        byte[] raw =
        {
            1, 7, 0, 0x04,          // AC-3, data type 7, not muted, decode active
            0x00, 0x60, 0x00, 0x06, // burst length 24576, period 1536
            0x10, 0x27, 0x00, 0x00, // 10000 bursts
            23, 27, 0x17, 2,        // cpu 23%, dialnorm 27, 3/2+LFE, 2 late
        };
        var s = SpdifBitstreamStatus.FromBytes(raw);
        Assert.NotNull(s);
        Assert.Equal(SpdifStreamFormat.Ac3, s!.Format);
        Assert.Equal((byte)7, s.DataType);
        Assert.False(s.Muted);
        Assert.True(s.IsDecoding);
        Assert.Equal((ushort)24576, s.BurstLength);
        Assert.Equal((ushort)1536, s.BurstPeriod);
        Assert.Equal(10000u, s.BurstCount);
        Assert.Equal((byte)23, s.DecodeCpuPct);
        Assert.Equal((byte)27, s.Dialnorm);
        Assert.Equal((byte)2, s.LateBlocks);
        Assert.Equal("AC-3 5.1", s.Badge);
        Assert.Null(SpdifBitstreamStatus.FromBytes(raw.AsSpan(0, 15)));
    }

    [Fact]
    public void LayoutStrings()
    {
        static string? Layout(byte acmod)
        {
            var s = new SpdifBitstreamStatus
            {
                Format = SpdifStreamFormat.Dts,
                Flags = SpdifBitstreamFlags.DecodeActive,
                AcmodFlags = acmod,
            };
            return s.LayoutString;
        }

        Assert.Equal("5.1", Layout(0x17));
        Assert.Equal("5.0", Layout(0x07));
        Assert.Equal("2.0", Layout(0x02));
        Assert.Equal("2.1", Layout(0x12));
        Assert.Equal("1.0", Layout(0x01));
        Assert.Equal("3/1 + LFE", Layout(0x15));
        Assert.Equal("Dual Mono", Layout(0x00));
        Assert.Equal("2.0 Matrix Surround", Layout(0x0A));
        Assert.Null(Layout(0x0C));

        var idle = new SpdifBitstreamStatus { AcmodFlags = 0x17 };
        Assert.Null(idle.LayoutString);
        Assert.Equal("PCM", idle.Badge);
    }

    [Fact]
    public void MuteReasons()
    {
        var s = new SpdifBitstreamStatus { Format = SpdifStreamFormat.Ac3, Muted = true, DataType = 1 };
        Assert.Equal("AC-3 (muted)", s.Badge);
        Assert.Contains("switched off", s.MuteReason(decodeEnabled: false, canDecode: true));
        Assert.Contains("RP2350", s.MuteReason(decodeEnabled: true, canDecode: false));

        s = s with { Format = SpdifStreamFormat.Dts, DataType = 12 }; // DTS type II, never decoded
        Assert.Contains("does not decode", s.MuteReason(decodeEnabled: true, canDecode: true));

        s = s with { Muted = false };
        Assert.Null(s.MuteReason(decodeEnabled: true, canDecode: true));
    }

    [Fact]
    public void NotifyApply()
    {
        var s = new SpdifBitstreamStatus { AcmodFlags = 0x17, DecodeCpuPct = 20 };
        s = s.WithAppliedNotify(SpdifStreamFormat.Dts, 11, muted: false, SpdifBitstreamFlags.DecodeActive);
        Assert.True(s.IsDecoding);
        Assert.Equal((byte)0x17, s.AcmodFlags);

        s = s.WithAppliedNotify(SpdifStreamFormat.Pcm, 0xFF, muted: false, 0);
        Assert.False(s.IsBitstream);
        Assert.Equal((byte)0, s.AcmodFlags);
        Assert.Equal((byte)0, s.DecodeCpuPct);
    }

    [Fact]
    public void SpdifDefaultNamePrefix()
    {
        Assert.True(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("SPDIF L", out var p1));
        Assert.Equal("SPDIF", p1);
        Assert.True(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("SPDIF R", out var p2));
        Assert.Equal("SPDIF", p2);
        Assert.True(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("SPDIF 3 L", out var p3));
        Assert.Equal("SPDIF 3", p3);
        Assert.False(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("SPDIF 5 L", out _));
        Assert.False(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("Centre", out _));
        Assert.False(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("USB 1", out _));
        Assert.False(SpdifBitstreamStatus.TryGetSpdifDefaultNamePrefix("TV L", out _));
    }

    [Fact]
    public void PresetBlockRoundTrips()
    {
        var c = new DecodeConfig { Enabled = false, DrcMode = DecodeDrcMode.Off, DialnormMode = DecodeDialnormMode.Apply };
        var doc = new PresetDocument { Decode = PresetDecodeBlock.From(c) };
        var json = JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);
        var back = JsonSerializer.Deserialize<PresetDocument>(json, PresetDocumentJson.ReadOptions)!;
        Assert.Equal(c, back.Decode!.ToConfig());

        const string wild = """{"enabled": true, "drcMode": 9}""";
        var w = JsonSerializer.Deserialize<PresetDecodeBlock>(wild, PresetDocumentJson.ReadOptions)!.ToConfig();
        Assert.Equal(DecodeDrcMode.Full, w.DrcMode);
        Assert.Equal(DecodeDialnormMode.Apply, w.DialnormMode);

        // v1.1.6 preset compatibility: absent decode block deserializes to null
        const string legacy = """{"formatVersion": 1}""";
        var oldDoc = JsonSerializer.Deserialize<PresetDocument>(legacy, PresetDocumentJson.ReadOptions)!;
        Assert.Null(oldDoc.Decode);
    }

    [Fact]
    public void BulkParamsParserParsesV37DecodeSection()
    {
        var buf = new byte[BulkParamsParser.PacketSizeV37];
        buf[0] = 37;
        buf[1] = 1; // RP2350
        buf[2] = 17;
        buf[3] = 9;
        buf[4] = 8;
        buf[5] = 12;
        BitConverter.GetBytes((ushort)buf.Length).CopyTo(buf, 6);
        buf[BulkParamsParser.OffsetDecode + 0] = 1; // off (plus-one)
        buf[BulkParamsParser.OffsetDecode + 1] = 3; // half (plus-one)
        buf[BulkParamsParser.OffsetDecode + 2] = 1; // ignore (plus-one)

        var parsed = BulkParamsParser.Parse(buf);
        Assert.NotNull(parsed);
        Assert.True(parsed!.HasDecode);
        Assert.Equal(new DecodeConfig { Enabled = false, DrcMode = DecodeDrcMode.Half, DialnormMode = DecodeDialnormMode.Ignore },
                     parsed.Decode);
    }
}
