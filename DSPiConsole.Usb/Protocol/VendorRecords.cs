using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Usb.Protocol;

/// <summary>
/// The fixed-layout records of firmware 1.1.7's paged commands (commands.md),
/// kept free of USB so their layouts can be tested.
/// </summary>
public static class VendorRecords
{
    /// <summary>The wValue of FILTER.BAND and FILTER.BAND_BYPASS: (channel &lt;&lt; 8) | band.</summary>
    public static ushort BandAddress(int wireChannel, int band) => (ushort)((wireChannel << 8) | (band & 0xFF));

    public const int BandLength = 16;

    /// <summary>
    /// FILTER.BAND, 16 bytes both ways (commands.md 11.1): u8 type, u8 bypass,
    /// u16 qp_x512, f32 frequency, f32 Q, f32 gain dB. qp is always sent; 0
    /// selects the default, and the board ignores it on a band that isn't EQ.
    /// </summary>
    public static byte[] EncodeBand(FilterParams p)
    {
        var data = new byte[BandLength];
        data[0] = (byte)p.Type;
        data[1] = p.Bypass ? (byte)1 : (byte)0;
        BitConverter.GetBytes(p.QpEncoded).CopyTo(data, 2);
        BitConverter.GetBytes(p.Frequency).CopyTo(data, 4);
        BitConverter.GetBytes(p.Q).CopyTo(data, 8);
        BitConverter.GetBytes(p.Gain).CopyTo(data, 12);
        return data;
    }

    public static FilterParams? DecodeBand(ReadOnlySpan<byte> data)
    {
        if (data.Length < BandLength) return null;
        var p = new FilterParams
        {
            Type = (FilterType)data[0],
            Bypass = data[1] == 1,
            Frequency = BitConverter.ToSingle(data[4..8]),
            Q = BitConverter.ToSingle(data[8..12]),
            Gain = BitConverter.ToSingle(data[12..16]),
        };
        if (p.Type == FilterType.LinkwitzTransform)
            p.Qp = FilterParams.DecodeQp(BitConverter.ToUInt16(data[2..4]));
        return p;
    }

    /// <summary>The wValue of ROUTE.MATRIX_ROUTE: (input &lt;&lt; 8) | output.</summary>
    public static ushort CrosspointAddress(int input, int output) => (ushort)((input << 8) | (output & 0xFF));

    public const int CrosspointLength = 8;

    /// <summary>ROUTE.MATRIX_ROUTE, 8 bytes both ways (commands.md 10.1): u8
    /// enabled, u8 phase invert, u16 reserved, f32 gain dB.</summary>
    public static byte[] EncodeCrosspoint(bool enabled, bool phaseInvert, float gainDb)
    {
        var data = new byte[CrosspointLength];
        data[0] = enabled ? (byte)1 : (byte)0;
        data[1] = phaseInvert ? (byte)1 : (byte)0;
        BitConverter.GetBytes(gainDb).CopyTo(data, 4);
        return data;
    }

    public static (bool Enabled, bool PhaseInvert, float GainDb)? DecodeCrosspoint(ReadOnlySpan<byte> data) =>
        data.Length < CrosspointLength ? null : (data[0] != 0, data[1] != 0, BitConverter.ToSingle(data[4..8]));
}

/// <summary>
/// How a 1.1.6 write-as-read answered: a status byte from one of these families
/// (legacy_map.json <c>status_families</c>). 1.1.7 makes each one a SET, refused
/// with a VC_ERR_* code; <see cref="LegacyStatus"/> maps that back, so the
/// messages built on the old bytes (pin conflicts, preset errors) still read the same.
/// </summary>
public enum LegacyStatusFamily
{
    /// <summary>PIN_CONFIG_*: 0 success.</summary>
    Pin,
    /// <summary>PRESET_*: 0 success.</summary>
    Preset,
    /// <summary>FLASH_*: 0 success; 1.1.6 never refused these.</summary>
    Flash,
    /// <summary>An acknowledge byte of 1.</summary>
    Ack1,
}

public static class LegacyStatus
{
    public static byte Success(LegacyStatusFamily family) => family == LegacyStatusFamily.Ack1 ? (byte)1 : (byte)0;

    /// <summary>The family's byte for a refusal, or null when the family has
    /// none for it (the caller reports a transfer failure).</summary>
    public static byte? FromRefusal(LegacyStatusFamily family, LinkStatus status) => family switch
    {
        LegacyStatusFamily.Pin => status switch
        {
            LinkStatus.VcPinInvalid => 1,
            LinkStatus.VcPinInUse => 2,
            LinkStatus.VcAddress or LinkStatus.VcUnknown or LinkStatus.VcUnsupported => 3,
            LinkStatus.VcState => 4,
            LinkStatus.VcValue => 5,
            // Console only (PinIO.PinConfigWiredOnly): a wired-only SET refused on this link.
            LinkStatus.VcBlocked => 0xFE,
            _ => null,
        },
        LegacyStatusFamily.Preset => status switch
        {
            LinkStatus.VcAddress => 1,
            LinkStatus.VcState => 2,
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// The old status byte for a SET's result: the family's success byte on OK,
    /// an override or the family's code on a refusal, else <paramref name="failure"/>.
    /// </summary>
    public static byte From(LinkStatus status, LegacyStatusFamily family, byte failure,
        IReadOnlyDictionary<LinkStatus, byte>? overrides = null)
    {
        if (status == LinkStatus.Ok) return Success(family);
        if (overrides != null && overrides.TryGetValue(status, out var o)) return o;
        return FromRefusal(family, status) ?? failure;
    }
}

/// <summary>SYS.SYSTEM_STATUS, 16 bytes (commands.md 6.5).</summary>
public readonly record struct SystemStatusRecord(uint ClockHz, uint SampleRateHz, ushort CoreMillivolts, short TempCentiC, byte Cpu0, byte Cpu1)
{
    public const int Length = 16;
    public static SystemStatusRecord? TryParse(ReadOnlySpan<byte> d) => d.Length < 14 ? null : new(
        BitConverter.ToUInt32(d[0..4]), BitConverter.ToUInt32(d[4..8]),
        BitConverter.ToUInt16(d[8..10]), BitConverter.ToInt16(d[10..12]), d[12], d[13]);
}

/// <summary>SYS.USB_AUDIO_STATUS, 16 bytes (commands.md 6.5).</summary>
public readonly record struct UsbAudioStatusRecord(uint Packets, uint RingOverruns, uint WorstPacketGapUs, byte AltSetting, bool Mounted)
{
    public const int Length = 16;
    public static UsbAudioStatusRecord? TryParse(ReadOnlySpan<byte> d) => d.Length < 14 ? null : new(
        BitConverter.ToUInt32(d[0..4]), BitConverter.ToUInt32(d[4..8]), BitConverter.ToUInt32(d[8..12]), d[12], d[13] != 0);
}

/// <summary>SYS.PIPELINE_STATS, 24 bytes (commands.md 6.5). LowestPrewriteFill
/// is 0xFFFFFFFF until the first sample. PwmLateWrites (offset 20) counts audio
/// that reached a PWM output after its point had played, since boot.</summary>
public readonly record struct PipelineStatsRecord(uint UnderrunEpisodes, uint RefusedBlocks, uint LowestPrewriteFill, uint WorstInputGapUs, uint OverBudgetSteps, uint PwmLateWrites = 0)
{
    public const int Length = 24;
    public static PipelineStatsRecord? TryParse(ReadOnlySpan<byte> d) => d.Length < 20 ? null : new(
        BitConverter.ToUInt32(d[0..4]), BitConverter.ToUInt32(d[4..8]), BitConverter.ToUInt32(d[8..12]),
        BitConverter.ToUInt32(d[12..16]), BitConverter.ToUInt32(d[16..20]),
        d.Length >= 24 ? BitConverter.ToUInt32(d[20..24]) : 0);
}

/// <summary>SYS.SPDIF_TX_STATS, 24 bytes (commands.md 6.5): USB packet gaps
/// that would starve the outputs, total output DMA starvations, and the
/// starvations of slots 0-3.</summary>
public readonly record struct SpdifTxStatsRecord(uint UsbGapUnderruns, uint StarvationTotal, uint[] StarvationPerSlot)
{
    public const int Length = 24;
    public static SpdifTxStatsRecord? TryParse(ReadOnlySpan<byte> d)
    {
        if (d.Length < Length) return null;
        var slots = new uint[4];
        for (int i = 0; i < 4; i++) slots[i] = BitConverter.ToUInt32(d.Slice(8 + 4 * i, 4));
        return new(BitConverter.ToUInt32(d[0..4]), BitConverter.ToUInt32(d[4..8]), slots);
    }
}

/// <summary>INPUT.STATUS, 12 bytes (commands.md 8.1).</summary>
public readonly record struct InputStatusRecord(byte Source, byte ActiveChannels, uint SpdifRateMilliHz, int VcxoTrimCentiPpm)
{
    public const int Length = 12;
    public static InputStatusRecord? TryParse(ReadOnlySpan<byte> d) => d.Length < Length ? null : new(
        d[0], d[1], BitConverter.ToUInt32(d[4..8]), BitConverter.ToInt32(d[8..12]));
}
