namespace DSPiConsole.Core.Models;

/// <summary>
/// Wire constants for AC-3 and DTS core decoding on the S/PDIF input
/// (firmware 1.1.7, wire V37).
/// </summary>
public static class BitstreamDecodeWire
{
    /// <summary>WireDecodeParams (V37): enabled_p1, drc_mode_p1, dialnorm_mode_p1, 5 reserved bytes.</summary>
    public const int BulkDecodeOffset = 6284;
    public const int WireDecodeParamsSize = 8;
    public const int WireFormatVersionV37 = 37;
    public const int BulkParamsSizeV37 = 6292;

    /// <summary>INPUT.DECODE_CONFIG payload and reply size.</summary>
    public const int DecodeConfigSize = 4;

    /// <summary>INPUT.SPDIF_RX_BITSTREAM_STATUS reply size.</summary>
    public const int SpdifBitstreamStatusSize = 16;

    /// <summary>NOTIFY_EVT_SPDIF_FORMAT: [ver, evt, flags, seq, format, data_type, muted, bs_flags].</summary>
    public const byte NotifyEvtSpdifFormat = 0x0E;

    /// <summary>Inputs a decoded stream fills, in the firmware's fixed order.</summary>
    public const int DecodedInputChannels = 6;

    public static readonly string[] DecodedChannelLabels = { "L", "R", "C", "LFE", "Ls", "Rs" };
}

public static class DecodeDrcMode
{
    public const byte Off = 0;
    public const byte Full = 1;
    public const byte Half = 2;
}

public static class DecodeDialnormMode
{
    public const byte Ignore = 0;
    public const byte Apply = 1;
}

public static class SpdifStreamFormat
{
    public const byte Pcm = 0;
    public const byte Ac3 = 1;
    public const byte Dts = 2;
    public const byte Other = 3;
}

public static class SpdifBitstreamFlags
{
    public const byte NonAudio = 0x01;
    public const byte PcError = 0x02;
    public const byte DecodeActive = 0x04;
}

/// <summary>
/// The three AC-3 / DTS decode settings. They follow output_config_mode like the
/// output limiter: saved with each preset in with-preset mode, in the directory
/// (SaveOutputConfig) in independent mode.
/// </summary>
public sealed record DecodeConfig
{
    public bool Enabled { get; init; } = true;
    public byte DrcMode { get; init; } = DecodeDrcMode.Full;
    public byte DialnormMode { get; init; } = DecodeDialnormMode.Apply;

    public static DecodeConfig Defaults { get; } = new();

    /// <summary>The 4-byte INPUT.DECODE_CONFIG payload. Out-of-range fields are clamped
    /// before sending because the firmware refuses them.</summary>
    public byte[] ToPayload() => new byte[]
    {
        Enabled ? (byte)1 : (byte)0,
        Math.Min(DrcMode, DecodeDrcMode.Half),
        Math.Min(DialnormMode, DecodeDialnormMode.Apply),
        0,
    };

    /// <summary>Parse an INPUT.DECODE_CONFIG reply. Out-of-range fields read as defaults.</summary>
    public static DecodeConfig? FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < BitstreamDecodeWire.DecodeConfigSize) return null;
        return new DecodeConfig
        {
            Enabled = data[0] != 0,
            DrcMode = data[1] <= DecodeDrcMode.Half ? data[1] : DecodeDrcMode.Full,
            DialnormMode = data[2] <= DecodeDialnormMode.Apply ? data[2] : DecodeDialnormMode.Apply,
        };
    }

    /// <summary>Parse the plus-one bulk section. Each 0 (absent) or out-of-range
    /// field takes its default.</summary>
    public static DecodeConfig FromBulk(ReadOnlySpan<byte> data, int offset = BitstreamDecodeWire.BulkDecodeOffset)
    {
        if (data.Length < offset + 3) return Defaults;
        byte en = data[offset];
        byte drc = data[offset + 1];
        byte dn = data[offset + 2];
        return new DecodeConfig
        {
            Enabled = (en == 1 || en == 2) ? en == 2 : Defaults.Enabled,
            DrcMode = (drc >= 1 && drc <= 3) ? (byte)(drc - 1) : Defaults.DrcMode,
            DialnormMode = (dn == 1 || dn == 2) ? (byte)(dn - 1) : Defaults.DialnormMode,
        };
    }

    /// <summary>Apply a decode setting announced via PARAM_CHANGED at
    /// BULK_DECODE_OFFSET..+2 (stored plus one).</summary>
    public bool TryApplyNotifiedParam(int offset, ReadOnlySpan<byte> payload, out DecodeConfig updated)
    {
        updated = this;
        if (offset < BitstreamDecodeWire.BulkDecodeOffset ||
            offset >= BitstreamDecodeWire.BulkDecodeOffset + 3 ||
            payload.Length < 1 || payload[0] == 0)
        {
            return false;
        }

        byte raw = payload[0];
        updated = (offset - BitstreamDecodeWire.BulkDecodeOffset) switch
        {
            0 => raw <= 2 ? this with { Enabled = raw == 2 } : this,
            1 => raw <= 3 ? this with { DrcMode = (byte)(raw - 1) } : this,
            _ => raw <= 2 ? this with { DialnormMode = (byte)(raw - 1) } : this,
        };
        return true;
    }
}

/// <summary>
/// INPUT.SPDIF_RX_BITSTREAM_STATUS, the 16-byte view of the S/PDIF receiver.
/// </summary>
public sealed record SpdifBitstreamStatus
{
    public byte Format { get; init; } = SpdifStreamFormat.Pcm;
    public byte DataType { get; init; } = 0xFF;
    public bool Muted { get; init; }
    public byte Flags { get; init; }
    public ushort BurstLength { get; init; }
    public ushort BurstPeriod { get; init; }
    public uint BurstCount { get; init; }
    public byte DecodeCpuPct { get; init; }
    /// <summary>AC-3: stream dialnorm field (0 means -31 dB, n means -n dB).
    /// DTS: dialogue normalisation attenuation in dB.</summary>
    public byte Dialnorm { get; init; }
    public byte AcmodFlags { get; init; }
    public byte LateBlocks { get; init; }

    public static SpdifBitstreamStatus? FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < BitstreamDecodeWire.SpdifBitstreamStatusSize) return null;
        return new SpdifBitstreamStatus
        {
            Format = data[0],
            DataType = data[1],
            Muted = data[2] != 0,
            Flags = data[3],
            BurstLength = (ushort)(data[4] | (data[5] << 8)),
            BurstPeriod = (ushort)(data[6] | (data[7] << 8)),
            BurstCount = (uint)(data[8] | (data[9] << 8) | (data[10] << 16) | (data[11] << 24)),
            DecodeCpuPct = data[12],
            Dialnorm = data[13],
            AcmodFlags = data[14],
            LateBlocks = data[15],
        };
    }

    /// <summary>Fold in a NOTIFY_EVT_SPDIF_FORMAT packet's four state bytes.
    /// A return to unmuted PCM clears the codec fields the firmware zeroes on reset.</summary>
    public SpdifBitstreamStatus WithAppliedNotify(byte format, byte dataType, bool muted, byte flags)
    {
        if (format == SpdifStreamFormat.Pcm && !muted)
        {
            return this with
            {
                Format = format,
                DataType = dataType,
                Muted = muted,
                Flags = flags,
                DecodeCpuPct = 0,
                Dialnorm = 0,
                AcmodFlags = 0,
                LateBlocks = 0,
            };
        }
        return this with
        {
            Format = format,
            DataType = dataType,
            Muted = muted,
            Flags = flags,
        };
    }

    public bool IsDecoding => (Flags & SpdifBitstreamFlags.DecodeActive) != 0;

    public bool IsBitstream => Format != SpdifStreamFormat.Pcm || Muted;

    public string CodecName => Format switch
    {
        SpdifStreamFormat.Ac3 => "AC-3",
        SpdifStreamFormat.Dts => "DTS",
        SpdifStreamFormat.Other => "Bitstream",
        _ => "PCM",
    };

    /// <summary>"5.1", "2.0", "3/1 + LFE" from liba52's acmod encoding (DTS layouts
    /// map to the same codes). Null before the first decoded frame.</summary>
    public string? LayoutString
    {
        get
        {
            if (!IsDecoding) return null;
            bool lfe = (AcmodFlags & 0x10) != 0;
            int acmod = AcmodFlags & 0x0F;
            if (acmod == 7) return lfe ? "5.1" : "5.0";
            string? @base = acmod switch
            {
                0 => "Dual Mono",
                1 => "1.0",
                2 => "2.0",
                3 => "3/0",
                4 => "2/1",
                5 => "3/1",
                6 => "2/2",
                10 => "2.0 Matrix Surround",
                _ => null,
            };
            if (@base == null) return null;
            if (!lfe) return @base;
            return acmod switch
            {
                1 => "1.1",
                2 => "2.1",
                _ => $"{@base} + LFE",
            };
        }
    }

    /// <summary>Short source badge: "PCM", "AC-3 5.1", "DTS 2.0", "DTS (muted)".</summary>
    public string Badge
    {
        get
        {
            if (IsDecoding)
                return LayoutString is { } layout ? $"{CodecName} {layout}" : CodecName;
            if (Muted)
                return $"{CodecName} (muted)";
            return CodecName;
        }
    }

    /// <summary>One line saying why a stream is silent, or null when nothing is muted.</summary>
    public string? MuteReason(bool decodeEnabled, bool canDecode)
    {
        if (!Muted) return null;
        bool decodable = Format == SpdifStreamFormat.Ac3 ||
                         (Format == SpdifStreamFormat.Dts && DataType != 12 && DataType != 13);
        if (decodable && !canDecode)
            return $"{CodecName} is detected and muted. Decoding needs an RP2350 device.";
        if (decodable && !decodeEnabled)
            return $"{CodecName} is muted because decoding is switched off.";
        if (Format == SpdifStreamFormat.Dts)
            return "This DTS stream is a type the device does not decode (only DTS core with 512-sample frames is), so it plays as silence.";
        if (Format == SpdifStreamFormat.Other)
            return "An encoded stream the device does not decode is muted so it never plays as noise.";
        return $"{CodecName} is muted.";
    }

    /// <summary>Extract "SPDIF" or "SPDIF 2".."SPDIF 4" when <paramref name="name"/> is
    /// a firmware S/PDIF input default ("SPDIF L", "SPDIF 3 R").</summary>
    public static bool TryGetSpdifDefaultNamePrefix(string name, out string prefix)
    {
        prefix = "";
        if (!name.EndsWith(" L", StringComparison.Ordinal) && !name.EndsWith(" R", StringComparison.Ordinal))
            return false;
        string candidate = name[..^2];
        if (candidate == "SPDIF")
        {
            prefix = candidate;
            return true;
        }
        if (candidate.StartsWith("SPDIF ", StringComparison.Ordinal) &&
            int.TryParse(candidate.AsSpan(6), out int n) &&
            n is >= 2 and <= 4)
        {
            prefix = candidate;
            return true;
        }
        return false;
    }
}
