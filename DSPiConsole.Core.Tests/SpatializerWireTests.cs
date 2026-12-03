using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// Byte-exact wire-format tests for the Stereo Spatializer (wire V36, FX 0x08B0-0x08BA)
/// and V35/V36 BulkParams tail sections.
/// </summary>
public class SpatializerWireTests
{
    [Fact]
    public void LayoutAndDefaultsMatchFirmware()
    {
        Assert.Equal(0, SpatialMode.Width);
        Assert.Equal(1, SpatialMode.Xtc);
        Assert.Equal(32, SpatialConfig.WireSize);

        var c = new SpatialConfig();
        Assert.False(c.Enabled);
        Assert.Equal(SpatialMode.Width, c.Mode);
        Assert.Equal(SpatialLimits.DefaultPairs, c.PairMask);
        Assert.Equal(SpatialLimits.DefaultWidthPct, c.WidthPct);
        Assert.Equal(SpatialLimits.DefaultBassWidthPct, c.BassWidthPct);
        Assert.Equal(SpatialLimits.DefaultShelfHz, c.ShelfHz);
        Assert.Equal(SpatialLimits.DefaultSpanDeg, c.SpanDeg);
        Assert.Equal(SpatialLimits.DefaultAttenDb, c.AttenDb);
        Assert.Equal(SpatialLimits.DefaultMidPct, c.MidPct);
        Assert.Equal(SpatialLimits.DefaultTrimDb, c.TrimDb);
    }

    [Fact]
    public void PacketRoundTrips()
    {
        var c = new SpatialConfig
        {
            Enabled = true,
            Mode = SpatialMode.Xtc,
            PairMask = 0x05,
            WidthPct = 140f,
            BassWidthPct = 160f,
            ShelfHz = 650f,
            SpanDeg = 12.5f,
            AttenDb = 4f,
            MidPct = 60f,
            TrimDb = -3f,
        };

        var p = c.ToBytes();
        Assert.Equal(32, p.Length);
        Assert.Equal(new byte[] { 1, 1, 0x05, 0 }, p[..4]);
        Assert.Equal(140f, BitConverter.ToSingle(p, 4));
        Assert.Equal(160f, BitConverter.ToSingle(p, 8));
        Assert.Equal(650f, BitConverter.ToSingle(p, 12));
        Assert.Equal(12.5f, BitConverter.ToSingle(p, 16));
        Assert.Equal(4f, BitConverter.ToSingle(p, 20));
        Assert.Equal(60f, BitConverter.ToSingle(p, 24));
        Assert.Equal(-3f, BitConverter.ToSingle(p, 28));

        Assert.Equal(c, SpatialConfig.FromBytes(p));
    }

    [Fact]
    public void UnknownModeLoadsAsWidthDisabled()
    {
        var c = new SpatialConfig { Enabled = true, Mode = SpatialMode.Xtc };
        var p = c.ToBytes();
        p[1] = 7;

        var decoded = SpatialConfig.FromBytes(p);
        Assert.NotNull(decoded);
        Assert.False(decoded!.Enabled);
        Assert.Equal(SpatialMode.Width, decoded.Mode);
    }

    [Fact]
    public void BulkV36ParsesUpmix2AndSpatializer()
    {
        Assert.Equal(6136, BulkParamsParser.OffsetUpmix2);
        Assert.Equal(116, BulkParamsParser.Upmix2Size);
        Assert.Equal(6252, BulkParamsParser.PacketSizeV35);
        Assert.Equal(6252, BulkParamsParser.OffsetSpatial);
        Assert.Equal(6284, BulkParamsParser.PacketSizeV36);

        var buf = new byte[BulkParamsParser.PacketSizeV36];
        buf[0] = 36; // FormatVersion
        buf[1] = 1;  // RP2350
        buf[2] = 17;
        buf[3] = 9;
        buf[4] = 8;
        buf[5] = 12;
        BitConverter.GetBytes((ushort)buf.Length).CopyTo(buf, 6);

        var p0 = new UpmixProfile { Enabled = true, SrcA = 0, SrcB = 1, ActiveCounts = 0x01, BackOffsetMs = 3f };
        p0.Routes[UpmixLimits.GenC] = new UpmixRoute(0x0004, -2, false);

        var p1 = new UpmixProfile { Enabled = true, SrcA = 2, SrcB = 3, ActiveCounts = 0x04, BackOffsetMs = 5f };
        p1.Routes[UpmixLimits.GenBA] = new UpmixRoute(0x0040, 4, true);

        p0.BaseToBytes().CopyTo(buf, BulkParamsParser.OffsetUpmix);
        p0.ExtToBytes().CopyTo(buf, BulkParamsParser.OffsetUpmix2);
        p1.BaseToBytes().CopyTo(buf, BulkParamsParser.OffsetUpmix2 + UpmixProfile.ExtWireSize);
        p1.ExtToBytes().CopyTo(buf, BulkParamsParser.OffsetUpmix2 + UpmixProfile.ExtWireSize + UpmixProfile.BaseWireSize);

        var spatial = new SpatialConfig { Enabled = true, Mode = SpatialMode.Xtc, PairMask = 0x03, SpanDeg = 18f };
        spatial.ToBytes().CopyTo(buf, BulkParamsParser.OffsetSpatial);

        var parsed = BulkParamsParser.Parse(buf);
        Assert.NotNull(parsed);
        Assert.True(parsed!.HasUpmix2);
        Assert.Equal(2, parsed.UpmixProfiles.Length);
        Assert.Equal(p0, parsed.UpmixProfiles[0]);
        Assert.Equal(p1, parsed.UpmixProfiles[1]);
        Assert.True(parsed.HasSpatial);
        Assert.Equal(spatial, parsed.Spatial);
    }

    [Fact]
    public void NotifyDecoderNamesUpmix2AndSpatialOffsets()
    {
        var (uName, _) = NotifyDecoder.Param(6136, 1, new byte[] { 2 });
        Assert.Equal("upmix.p0.src_a", uName);

        var (p1Name, _) = NotifyDecoder.Param(6136 + 36 + 44 + 4, 4, BitConverter.GetBytes(3.5f));
        Assert.Equal("upmix.p1.back_offset_ms", p1Name);

        var (sName, sVal) = NotifyDecoder.Param(6252 + 1, 1, new byte[] { SpatialMode.Xtc });
        Assert.Equal("spatial.mode", sName);
        Assert.Equal("XTC", sVal);
    }
}
