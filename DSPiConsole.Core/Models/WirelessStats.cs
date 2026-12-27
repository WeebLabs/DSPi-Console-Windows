using System.Buffers.Binary;
using System.Net;

namespace DSPiConsole.Core.Models;

// The Stats window's figures for the wireless inputs. Reply layouts:
// firmware vendor/pages/radio.def. Port of the macOS Console's WirelessStats.

/// <summary>RADIO.BT_AUDIO_STATUS (256 B) and the codec from RADIO.BT_AAC_STATUS (48 B).</summary>
public sealed record BluetoothStats
{
    public const int AudioLength = 256, AacLength = 48;

    public bool Connected { get; init; }
    public byte PlayoutState { get; init; }
    public string Codec { get; init; } = "-";
    /// <summary>The phone's link signal; null when the radio has no reading.</summary>
    public int? Rssi { get; init; }
    public double FillMs { get; init; }
    public int DepthMs { get; init; }
    public int LowestFillFrames { get; init; }
    public uint Underruns { get; init; }
    public uint UnderrunMs { get; init; }
    public uint LateDropped { get; init; }
    public uint SequenceGaps { get; init; }
    public uint BadFrames { get; init; }
    public double LongestGapMs { get; init; }
    public double TrimPpm { get; init; }
    public double CpuPercent { get; init; }

    public static BluetoothStats? FromReplies(ReadOnlySpan<byte> b, ReadOnlySpan<byte> aac)
    {
        if (b.Length < 228) return null;
        return new BluetoothStats
        {
            Connected = (b[0] & 0x08) != 0,
            PlayoutState = b[168],
            Codec = CodecText(b, aac),
            Rssi = (sbyte)b[167] is var rssi && rssi != sbyte.MinValue ? rssi : null,
            SequenceGaps = StatsReply.U32(b, 40),
            LongestGapMs = StatsReply.U32(b, 52) / 1000.0,
            LowestFillFrames = StatsReply.U16(b, 172),
            DepthMs = StatsReply.U16(b, 178),
            FillMs = StatsReply.U16(b, 180) / 10.0,
            Underruns = StatsReply.U32(b, 184),
            UnderrunMs = StatsReply.U32(b, 188),
            LateDropped = StatsReply.U32(b, 192),
            BadFrames = StatsReply.U32(b, 212),
            TrimPpm = StatsReply.I32(b, 216) / 100.0,
            CpuPercent = StatsReply.U16(b, 220) / 10.0,
        };
    }

    private static string CodecText(ReadOnlySpan<byte> b, ReadOnlySpan<byte> aac)
    {
        switch (aac.Length >= 12 ? aac[1] : 0xFF)
        {
            case 1:
                return StatsReply.U32(aac, 8) is > 0 and var bps ? FormattableString.Invariant($"AAC {bps / 1000.0:0} kbit/s") : "AAC";
            case 2: return "aptX HD";
            case 3: return "aptX";
        }
        // The newest frame's SBC header: byte 2 is its bitpool. Zero before a first frame.
        bool streaming = (b[0] & 0x20) != 0;
        if (!streaming && b[18] == 0) return "-";
        return b[23] == 0 ? "SBC" : $"SBC (quality {b[23]})";
    }

    public string PlayoutText => !Connected ? "No device connected"
        : StatsReply.Word(PlayoutState, "Not playing", "Starting", "Playing", "Ran out of audio", "Recovering");
}

/// <summary>RADIO.AIRPLAY_STATUS (156 B) and this session's RADIO.AIRPLAY_STREAM (240 B).</summary>
public sealed record AirPlayStats
{
    public const int StatusLength = 156, StreamLength = 240;
    /// <summary>One ALAC packet: 352 frames at 44.1 kHz.</summary>
    private const double PacketMs = 352.0 / 44.1;

    public byte Session { get; init; }
    public string Sender { get; init; } = "-";
    public byte PlayoutState { get; init; }
    public int LatencyMs { get; init; }
    public double BufferMs { get; init; }
    public uint Underruns { get; init; }
    public double MissedMs { get; init; }
    public uint ResendsAsked { get; init; }
    public uint ResendsReceived { get; init; }
    public double LongestGapMs { get; init; }
    public double WorstLatenessMs { get; init; }
    public double SenderPpm { get; init; }

    public static AirPlayStats? FromReplies(ReadOnlySpan<byte> b, ReadOnlySpan<byte> stream)
    {
        if (b.Length < 100) return null;
        var s = new AirPlayStats
        {
            Session = b[1],
            Sender = b[1] == 0 ? "-" : new IPAddress(b.Slice(4, 4)).ToString(),
            LongestGapMs = StatsReply.U32(b, 24) / 1000.0,
            WorstLatenessMs = StatsReply.U32(b, 40) / 1000.0,
            PlayoutState = b[93],
        };
        return stream.Length < 72 ? s : s with
        {
            LatencyMs = StatsReply.U16(stream, 6),
            BufferMs = StatsReply.U16(stream, 14) * PacketMs,
            SenderPpm = StatsReply.I32(stream, 28) / 100.0,
            MissedMs = Counter(stream, 3) * PacketMs,
            Underruns = Counter(stream, 4),
            ResendsAsked = Counter(stream, 12),
            ResendsReceived = Counter(stream, 13),
        };
    }

    /// <summary>Session counters, in radio/ap_recv.h AP_S_* order.</summary>
    private static uint Counter(ReadOnlySpan<byte> r, int index) =>
        index < StatsReply.U16(r, 2) && 72 + 4 * index + 4 <= r.Length ? StatsReply.U32(r, 72 + 4 * index) : 0;

    public string SessionText => StatsReply.Word(Session, "Not connected", "Connected", "Preparing", "Ready to play", "Receiving audio");
    public string PlayoutText => StatsReply.NetworkPlayout(PlayoutState);
}

/// <summary>RADIO.VBAN_STATUS (134 B). Everything but the flags reads zero
/// unless VBAN is the input.</summary>
public sealed record VbanStats
{
    public const int Length = 134;

    public byte Flags { get; init; }
    public byte PlayoutState { get; init; }
    public byte Channels { get; init; }
    public IPEndPoint? Sender { get; init; }
    public int SamplesPerPacket { get; init; }
    public string StreamName { get; init; } = "";
    public uint RateHz { get; init; }
    public int LatencyMs { get; init; }
    public int MostLatencyMs { get; init; }
    public uint FillFrames { get; init; }
    public uint Lost { get; init; }
    public uint Late { get; init; }
    public uint Reordered { get; init; }
    public uint Duplicates { get; init; }
    public uint OtherSenders { get; init; }
    public uint WrongFormat { get; init; }
    public uint Malformed { get; init; }
    public uint LongestGapUs { get; init; }
    public uint Underruns { get; init; }
    public uint SilentFrames { get; init; }
    public uint Resyncs { get; init; }
    public double TrimPpm { get; init; }

    public bool IsInput => (Flags & 0x04) != 0;
    public bool StreamLive => (Flags & 0x10) != 0;
    /// <summary>The stream's first 5 s: arrival gaps are not measured yet.</summary>
    public bool Settling => (Flags & 0x20) != 0;

    public static VbanStats? FromReply(ReadOnlySpan<byte> b)
    {
        if (b.Length < Length) return null;
        var s = new VbanStats { Flags = b[0] };
        if (!s.IsInput) return s;
        return s with
        {
            PlayoutState = b[1],
            Channels = b[2],
            Sender = s.StreamLive ? new IPEndPoint(new IPAddress(b.Slice(4, 4)), StatsReply.U16(b, 8)) : null,
            SamplesPerPacket = StatsReply.U16(b, 10),
            StreamName = VbanStreamName.Decode(b.Slice(12, VbanStreamName.MaxLength)),
            RateHz = StatsReply.U32(b, 28),
            LatencyMs = StatsReply.U16(b, 32),
            MostLatencyMs = StatsReply.U16(b, 34),
            FillFrames = StatsReply.U32(b, 40),
            Lost = StatsReply.U32(b, 52),
            Late = StatsReply.U32(b, 56),
            Reordered = StatsReply.U32(b, 60),
            Duplicates = StatsReply.U32(b, 64),
            OtherSenders = StatsReply.U32(b, 68),
            WrongFormat = StatsReply.U32(b, 72),
            Malformed = StatsReply.U32(b, 76),
            LongestGapUs = StatsReply.U32(b, 84),
            Underruns = StatsReply.U32(b, 100),
            SilentFrames = StatsReply.U32(b, 104),
            Resyncs = StatsReply.U32(b, 108),
            TrimPpm = StatsReply.I32(b, 116) / 100.0,
        };
    }

    public string StateText => !IsInput ? "Not the selected input" : !StreamLive ? "No stream received" : Settling ? "Just started"
        : PlayoutState == 2 ? "Playing" : PlayoutText;

    public string PlayoutText => StatsReply.NetworkPlayout(PlayoutState);
    public string FormatText => !StreamLive || RateHz == 0 ? "-"
        : FormattableString.Invariant($"{RateHz / 1000.0:0.0} kHz, {Channels} channels");

    public double BufferMs => Ms(FillFrames);
    public double SilentMs => Ms(SilentFrames);
    private double Ms(uint frames) => RateHz > 0 ? frames * 1000.0 / RateHz : 0;

    /// <summary>All dropped on arrival.</summary>
    public ulong Ignored => (ulong)Duplicates + OtherSenders + WrongFormat + Malformed;
}

internal static class StatsReply
{
    public static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    public static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    public static int I32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b[at..]);

    public static string Word(byte state, params string[] words) => state < words.Length ? words[state] : $"Unknown state ({state})";

    /// <summary>AirPlay and VBAN share the playout.</summary>
    public static string NetworkPlayout(byte state) => Word(state, "Not playing", "Synchronising", "Playing", "Synchronising again", "Filling the buffer");
}
