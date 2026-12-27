using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport.Ble;

// The firmware's Bluetooth LE control transport (its
// Documentation/Features/ble_control_spec.md): the same datagrams as over
// Wi-Fi, cut into fragments. Not yet tried against a real board from Windows:
// see BleCentral.cs.

/// <summary>UUIDs and sizes of the control service.</summary>
public static class BleWire
{
    public static readonly Guid Service = new("dcdd934e-90a2-4b1b-acfe-65cb2a3eb724");
    /// <summary>Requests, by write with or without response.</summary>
    public static readonly Guid Command = new("dcdd934f-90a2-4b1b-acfe-65cb2a3eb724");
    /// <summary>Replies, notifications and telemetry, by GATT notification.</summary>
    public static readonly Guid Reply = new("dcdd9350-90a2-4b1b-acfe-65cb2a3eb724");

    public const byte First = 0x80, Last = 0x40, IndexMask = 0x3F;

    /// <summary>Largest message either way; the device drops a longer one unanswered.</summary>
    public const int MaxMessage = 276;
    /// <summary>Largest SET payload (256; a GET reply carries up to 268).</summary>
    public const int ChunkSize = 256;

    /// <summary>The ATT MTU of a connection that agreed none, and the device's own.</summary>
    public const int MinMtu = 23, MaxMtu = 247;

    /// <summary>Message bytes per fragment: the MTU less the ATT header (3) and
    /// the fragment header (1).</summary>
    public static int FragmentData(int mtu) => Math.Clamp(mtu, MinMtu, MaxMtu) - 4;

    /// <summary>One message as the values to write, in order.</summary>
    public static IReadOnlyList<byte[]> Fragments(ReadOnlySpan<byte> message, int fragmentData)
    {
        var output = new List<byte[]>();
        int offset = 0;
        do
        {
            int n = Math.Min(fragmentData, message.Length - offset);
            var f = new byte[1 + n];
            f[0] = (byte)(output.Count & IndexMask);
            if (offset == 0) f[0] |= First;
            if (offset + n >= message.Length) f[0] |= Last;
            message.Slice(offset, n).CopyTo(f.AsSpan(1));
            output.Add(f);
            offset += n;
        }
        while (offset < message.Length);
        return output;
    }
}

/// <summary>Puts messages back together from the fragments of one connection.
/// A first fragment discards anything partial: the device cuts a message off
/// when a new request arrives. A gap discards too; there is no time limit.</summary>
public sealed class BleReassembler
{
    private readonly List<byte> _message = new();
    private int _next;
    private bool _gathering;

    /// <summary>The whole message, when this fragment completes one.</summary>
    public byte[]? Add(ReadOnlySpan<byte> fragment)
    {
        if (fragment.Length == 0) return null;
        byte header = fragment[0];
        if ((header & BleWire.First) != 0)
        {
            _message.Clear();
            _next = 0;
            _gathering = true;
        }
        if (!_gathering) return null;
        if ((header & BleWire.IndexMask) != _next || _message.Count + fragment.Length - 1 > BleWire.MaxMessage)
        {
            _gathering = false;
            return null;
        }
        _message.AddRange(fragment[1..]);
        _next = _next + 1 & BleWire.IndexMask;
        if ((header & BleWire.Last) == 0) return null;
        _gathering = false;
        return _message.ToArray();
    }
}

/// <summary>Every Bluetooth timing in one place (Mac BLETuning). A round trip
/// is about 60 ms, and the device takes one request at a time.</summary>
public static class BleTuning
{
    /// <summary>Finding the services and subscribing included.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    /// <summary>How long a device has to connect and identify itself.</summary>
    public static readonly TimeSpan ConnectWindow = TimeSpan.FromSeconds(10);
    /// <summary>How long a BYE may take to leave before the disconnect.</summary>
    public static readonly TimeSpan ByeWait = TimeSpan.FromMilliseconds(500);

    /// <summary>A round of listening lasts this long, then a rest. The device
    /// advertises every 153 ms, or about every second while it plays Bluetooth audio.</summary>
    public static readonly TimeSpan ScanOn = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan ScanOff = TimeSpan.FromSeconds(9);
    /// <summary>A device heard this recently is in reach: a round and its rest, and a margin.</summary>
    public static readonly TimeSpan SightingFreshness = TimeSpan.FromSeconds(20);
    /// <summary>An advertiser that did not say who it is is asked again after this.</summary>
    public static readonly TimeSpan IdentifyRetry = TimeSpan.FromSeconds(120);

    /// <summary>Meters arrive this often (the device's own floor for Bluetooth).</summary>
    public static readonly TimeSpan TelemetryInterval = TimeSpan.FromMilliseconds(250);

    public static UdpControlTuning Link { get; } = new()
    {
        OverBluetooth = true,
        ChunkSize = BleWire.ChunkSize,
        ConnectTimeout = ConnectTimeout,
        ResendSchedule = new[] { 1, 2, 3 }.Select(s => TimeSpan.FromSeconds(s)).ToArray(),
        PollDeadline = TimeSpan.FromMilliseconds(500),
        PollFloor = TelemetryInterval,
        PollHold = TimeSpan.FromMilliseconds(10),
        DegradedAfter = TimeSpan.FromSeconds(4.5),
        OfflineAfter = TimeSpan.FromSeconds(8),
        // The device lapses a silent holder after 10 s: this and the resends stay under it.
        ReclaimAfter = TimeSpan.FromSeconds(3.5),
        TelemetryInterval = TelemetryInterval,
        TelemetrySlowDivider = 2,
        TelemetryStallAfter = TimeSpan.FromSeconds(1.5),
    };
}
