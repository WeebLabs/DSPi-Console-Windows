using System;

namespace DSPiConsole.Core.Models;

/// <summary>
/// AC-3 and DTS core decoding on the S/PDIF input (firmware 1.1.7, wire V37;
/// spec ac3_decoding_spec.md). INPUT.DECODE_CONFIG holds three settings,
/// INPUT.SPDIF_RX_BITSTREAM_STATUS reports what the receiver sees, and event
/// 0x0E announces each change of format, mute or decode state. Decoding runs on
/// RP2350 only; RP2040 detects and mutes bitstreams. After the macOS Console's
/// BitstreamDecode.swift.
/// </summary>
public static class BitstreamDecode
{
    public const byte DrcOff = 0, DrcFull = 1, DrcHalf = 2;
    public const byte DialnormIgnore = 0, DialnormApply = 1;

    /// <summary>INPUT.DECODE_CONFIG payload and reply size.</summary>
    public const int ConfigSize = 4;
    /// <summary>INPUT.SPDIF_RX_BITSTREAM_STATUS reply size.</summary>
    public const int StatusSize = 16;

    public const byte FormatPcm = 0, FormatAc3 = 1, FormatDts = 2, FormatOther = 3;

    public const byte FlagNonAudio = 0x01, FlagPcError = 0x02, FlagDecodeActive = 0x04;

    /// <summary>Inputs a decoded stream fills, in the firmware's fixed order.</summary>
    public const int DecodedInputChannels = 6;
    public static readonly string[] DecodedChannelLabels = { "L", "R", "C", "LFE", "Ls", "Rs" };

    public static string DrcName(byte mode) => mode switch { DrcOff => "Off", DrcHalf => "Half", _ => "Full" };
}

/// <summary>The three decode settings. They follow output_config_mode like the
/// output limiter: saved with each preset in with-preset mode, in the directory
/// in independent mode.</summary>
public readonly record struct DecodeConfig(bool Enabled, byte DrcMode, byte DialnormMode)
{
    public static readonly DecodeConfig Defaults = new(true, BitstreamDecode.DrcFull, BitstreamDecode.DialnormApply);

    /// <summary>The 4-byte SET payload. The firmware refuses an out-of-range
    /// field, so values are clamped before they are sent.</summary>
    public byte[] ToBytes() => new byte[]
    {
        (byte)(Enabled ? 1 : 0),
        Math.Min(DrcMode, BitstreamDecode.DrcHalf),
        Math.Min(DialnormMode, BitstreamDecode.DialnormApply),
        0,
    };

    /// <summary>Parse a GET reply. Out-of-range values read as the defaults.</summary>
    public static DecodeConfig? FromBytes(ReadOnlySpan<byte> d)
    {
        if (d.Length < BitstreamDecode.ConfigSize) return null;
        return new DecodeConfig(
            d[0] != 0,
            d[1] <= BitstreamDecode.DrcHalf ? d[1] : BitstreamDecode.DrcFull,
            d[2] <= BitstreamDecode.DialnormApply ? d[2] : BitstreamDecode.DialnormApply);
    }

    /// <summary>The bulk section stores each field plus one, so 0 is absent.
    /// An absent or out-of-range field takes its default.</summary>
    public static DecodeConfig FromBulk(byte enabledP1, byte drcP1, byte dialnormP1)
    {
        var c = Defaults;
        if (enabledP1 is 1 or 2) c = c with { Enabled = enabledP1 == 2 };
        if (drcP1 is >= 1 and <= 3) c = c with { DrcMode = (byte)(drcP1 - 1) };
        if (dialnormP1 is 1 or 2) c = c with { DialnormMode = (byte)(dialnormP1 - 1) };
        return c;
    }

    /// <summary>A PARAM_CHANGED at bulk offset +0..+2 (plus one); null when the
    /// value is absent or out of range.</summary>
    public DecodeConfig? WithNotified(int field, byte raw)
    {
        if (raw == 0) return null;
        return field switch
        {
            0 when raw <= 2 => this with { Enabled = raw == 2 },
            1 when raw <= 3 => this with { DrcMode = (byte)(raw - 1) },
            2 when raw <= 2 => this with { DialnormMode = (byte)(raw - 1) },
            _ => null,
        };
    }
}

/// <summary>INPUT.SPDIF_RX_BITSTREAM_STATUS, the 16-byte view of the S/PDIF
/// receiver. The 0x0E event carries only the first four bytes.</summary>
public sealed record SpdifBitstreamStatus
{
    public byte Format { get; init; } = BitstreamDecode.FormatPcm;
    public byte DataType { get; init; } = 0xFF;
    public bool Muted { get; init; }
    public byte Flags { get; init; }
    public ushort BurstLength { get; init; }
    public ushort BurstPeriod { get; init; }
    public uint BurstCount { get; init; }
    public byte DecodeCpuPct { get; init; }
    /// <summary>AC-3: the stream's dialnorm field (0 means -31 dB, n means
    /// -n dB). DTS: the dialogue normalisation attenuation in dB.</summary>
    public byte Dialnorm { get; init; }
    public byte AcmodFlags { get; init; }
    public byte LateBlocks { get; init; }

    public static readonly SpdifBitstreamStatus Idle = new();

    public static SpdifBitstreamStatus? FromBytes(ReadOnlySpan<byte> d)
    {
        if (d.Length < BitstreamDecode.StatusSize) return null;
        return new SpdifBitstreamStatus
        {
            Format = d[0],
            DataType = d[1],
            Muted = d[2] != 0,
            Flags = d[3],
            BurstLength = (ushort)(d[4] | d[5] << 8),
            BurstPeriod = (ushort)(d[6] | d[7] << 8),
            BurstCount = (uint)(d[8] | d[9] << 8 | d[10] << 16 | d[11] << 24),
            DecodeCpuPct = d[12],
            Dialnorm = d[13],
            AcmodFlags = d[14],
            LateBlocks = d[15],
        };
    }

    /// <summary>Fold in an event's four state bytes. A return to unmuted PCM
    /// also clears the codec fields, which the firmware zeroes on reset.</summary>
    public SpdifBitstreamStatus Apply(byte format, byte dataType, bool muted, byte flags)
    {
        var s = this with { Format = format, DataType = dataType, Muted = muted, Flags = flags };
        if (format == BitstreamDecode.FormatPcm && !muted)
            s = s with { DecodeCpuPct = 0, Dialnorm = 0, AcmodFlags = 0, LateBlocks = 0 };
        return s;
    }

    /// <summary>Inputs 1-6 carry decoded audio.</summary>
    public bool IsDecoding => (Flags & BitstreamDecode.FlagDecodeActive) != 0;

    /// <summary>Any bitstream present, decoded or muted.</summary>
    public bool IsBitstream => Format != BitstreamDecode.FormatPcm || Muted;

    public string CodecName => Format switch
    {
        BitstreamDecode.FormatAc3 => "AC-3",
        BitstreamDecode.FormatDts => "DTS",
        BitstreamDecode.FormatOther => "Bitstream",
        _ => "PCM",
    };

    /// <summary>"5.1", "2.0", "3/1 + LFE" from liba52's acmod encoding (DTS
    /// layouts map to the same codes). Null before the first decoded frame.</summary>
    public string? Layout
    {
        get
        {
            if (!IsDecoding) return null;
            bool lfe = (AcmodFlags & 0x10) != 0;
            int mode = AcmodFlags & 0x0F;
            string? baseName = mode switch
            {
                0 => "Dual Mono",
                1 => "1.0",
                2 => "2.0",
                3 => "3/0",
                4 => "2/1",
                5 => "3/1",
                6 => "2/2",
                7 => lfe ? "5.1" : "5.0",
                10 => "2.0 Matrix Surround",
                _ => null,
            };
            if (baseName == null || mode == 7 || !lfe) return baseName;
            return mode switch { 1 => "1.1", 2 => "2.1", _ => baseName + " + LFE" };
        }
    }

    /// <summary>Short badge: "PCM", "AC-3 5.1", "DTS 2.0", "DTS (muted)".</summary>
    public string Badge
    {
        get
        {
            if (IsDecoding) return Layout is { } layout ? $"{CodecName} {layout}" : CodecName;
            return Muted ? $"{CodecName} (muted)" : CodecName;
        }
    }

    /// <summary>Why a stream is silent, or null when nothing is muted.</summary>
    public string? MuteReason(bool decodeEnabled, bool canDecode)
    {
        if (!Muted) return null;
        bool decodable = Format == BitstreamDecode.FormatAc3
            || (Format == BitstreamDecode.FormatDts && DataType != 12 && DataType != 13);
        if (decodable && !canDecode)
            return $"{CodecName} is detected and muted. Decoding needs an RP2350 device.";
        if (decodable && !decodeEnabled)
            return $"{CodecName} is muted because decoding is switched off.";
        if (Format == BitstreamDecode.FormatDts)
            return "This DTS stream is a type the device does not decode (only DTS core with 512-sample frames is), so it plays as silence.";
        if (Format == BitstreamDecode.FormatOther)
            return "An encoded stream the device does not decode is muted so it never plays as noise.";
        return $"{CodecName} is muted.";
    }

    /// <summary>The dialogue normalisation the stream asks for, in dB below
    /// full level, or 0.</summary>
    public int DialnormDb =>
        Dialnorm == 0 ? 0 : Format == BitstreamDecode.FormatAc3 ? 31 - Dialnorm : Dialnorm;
}
