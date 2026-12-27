using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

// The firmware's UDP control framing, the tuning every Wi-Fi piece shares, and
// the DISCOVER and DNS-SD parsers. Pure values, no sockets. Wire format:
// firmware radio/ctrl_wire.h and current_architecture.md "UDP control
// transport (Phase 4)", "One network controller" and "Telemetry push".
// Port of the macOS Console's WiFiWire.swift.

/// <summary>Every Wi-Fi timing and size in one place (Mac WiFiTuning).</summary>
public static class WifiTuning
{
    /// <summary>CTRL_WIRE_PORT_DEFAULT.</summary>
    public const ushort DefaultPort = 43715;
    public const string DnsSdServiceType = "_dspi._udp";

    /// <summary>Waits before each resend of a reliable request, the same seq
    /// every time; the firmware's own client (tools/dspi_test/device.py UDP_RETRY_S).</summary>
    public static readonly IReadOnlyList<TimeSpan> ResendSchedule =
        new[] { 150, 300, 600, 1200 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();

    /// <summary>A disposable poll is sent once and dropped after this: the
    /// longest round trip measured under Bluetooth load (170 ms) plus a margin.</summary>
    public static readonly TimeSpan PollDeadline = TimeSpan.FromMilliseconds(200);

    /// <summary>HELLO period while notifications are wanted. The device drops
    /// its holder 10 s after the last authenticated request.</summary>
    public static readonly TimeSpan HelloInterval = TimeSpan.FromSeconds(3);

    /// <summary>Silence after which a link reads as degraded, then offline.</summary>
    public static readonly TimeSpan DegradedAfter = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(10);

    /// <summary>Silence after which the next request starts with HELLO. The
    /// device lapses a silent holder after 10 s; this plus the reliable budget stays under it.</summary>
    public static readonly TimeSpan ReclaimAfter = TimeSpan.FromSeconds(7);

    /// <summary>How long a device has to answer an attempt nobody asked for.</summary>
    public static readonly TimeSpan ConnectWindow = TimeSpan.FromSeconds(2);

    /// <summary>Largest GET reply or SET payload (CTRL_WIRE_CHUNK_MAX), and the
    /// largest datagram the device takes (20 + 512): it drops IP fragments.</summary>
    public const int ChunkSize = 512;
    public const int MaxDatagram = 532;

    /// <summary>How long a DISCOVER round listens for replies.</summary>
    public static readonly TimeSpan DiscoverListen = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DiscoverRoundInterval = TimeSpan.FromSeconds(5);
    /// <summary>Round interval while the Console has no device, so a board that
    /// comes up is connected about a second after it can answer.</summary>
    public static readonly TimeSpan DiscoverIdleRoundInterval = TimeSpan.FromSeconds(1);
    /// <summary>A DISCOVER reply this recent means the device is up now.</summary>
    public static readonly TimeSpan DiscoverAnswerFreshness = TimeSpan.FromSeconds(3);
    /// <summary>A reply this recent (two rounds and a margin) means Wi-Fi is worth
    /// trying before Bluetooth.</summary>
    public static readonly TimeSpan DiscoverAnswering = TimeSpan.FromSeconds(12);
    /// <summary>Pause after a failed automatic connect before that device is tried again.</summary>
    public static readonly TimeSpan AutoConnectCooldown = TimeSpan.FromSeconds(15);

    /// <summary>Pause between attempts to reach a dropped device again.</summary>
    public static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(3);

    /// <summary>Telemetry push period: the meter timer, so a push serves each tick.</summary>
    public static readonly TimeSpan TelemetryInterval = TimeSpan.FromMilliseconds(60);
    /// <summary>Slow sections (status reads polled at 0.3 s or slower) ride every 4th push.</summary>
    public const byte TelemetrySlowDivider = 4;
    /// <summary>No push for this long while subscribed: poll again, resubscribe after a backoff.</summary>
    public static readonly TimeSpan TelemetryStallAfter = TimeSpan.FromSeconds(1);
    /// <summary>The SET is re-sent this often: a keepalive and a repair.</summary>
    public static readonly TimeSpan TelemetryKeepalive = TimeSpan.FromSeconds(3);
    public static readonly IReadOnlyList<TimeSpan> TelemetryRetryBackoff =
        new[] { 0.5, 1, 2, 4, 8, 15, 30 }.Select(TimeSpan.FromSeconds).ToArray();
}

/// <summary>GETs that only feed a live display: meters, analyser frames,
/// status counters. Over Wi-Fi these go on the disposable lane (sent once,
/// dropped after <see cref="WifiTuning.PollDeadline"/>) and the telemetry
/// sections among them are answered from pushes.</summary>
public static class WifiPollClass
{
    public static readonly IReadOnlySet<VendorCommand> DisplayTelemetry = new HashSet<VendorCommand>
    {
        VC.MEAS.LEVELS, VC.MEAS.RTA_BANDS, VC.MEAS.RTA_BANDS_ALL, VC.MEAS.RTA_BINS, VC.MEAS.RTA_STATUS,
        VC.MEAS.SIGGEN_STATUS, VC.DYN.LIMITER_METERS, VC.FX.UPMIX_STATUS, VC.FX.SUBHARM_METER,
        VC.OUTPUT.LATENCY_STATUS, VC.SYS.PIPELINE_STATS, VC.SYS.USB_AUDIO_STATUS, VC.SYS.SPDIF_TX_STATS,
        VC.CLOCK.I2S_SLAVE_STATUS, VC.SYS.BUFFER_STATS, VC.OUTPUT.ADAT_TX_STATUS, VC.INPUT.LG_SOUND_SYNC_STATUS,
        VC.INPUT.SPDIF_RX_STATUS,
    };

    public static bool IsDisplayTelemetry(VendorCommand command) => DisplayTelemetry.Contains(command);
}

/// <summary>Request and reply types (CW_* in ctrl_wire.h).</summary>
public enum WifiPacketType : byte
{
    Set = 0x01,
    Get = 0x02,
    Discover = 0x10,
    Hello = 0x20,
    Bye = 0x21,
    Notify = 0x40,
}

/// <summary>Statuses that exist only on this transport. They mean the device
/// is out of reach for control; the command layer sees NO_DEVICE.</summary>
public static class WifiAccessStatus
{
    /// <summary>Wrong or no token.</summary>
    public const byte Auth = 0x08;
    /// <summary>Wi-Fi control switched off.</summary>
    public const byte Disabled = 0x09;
    /// <summary>Another client holds control; the request did not run.</summary>
    public const byte InUse = 0x0A;

    public static bool IsAccess(byte status) => status is Auth or Disabled or InUse;
}

/// <summary>One request datagram: 20-byte header, then the SET payload.</summary>
public sealed record WifiRequest(
    WifiPacketType Type,
    ushort Seq,
    byte[] Token,
    byte BRequest = 0,
    ushort WValue = 0,
    ushort WIndex = 0,
    ushort WLength = 0,
    byte[]? Payload = null)
{
    public byte[] PayloadBytes => Payload ?? Array.Empty<byte>();

    /// <summary>A token shorter than 8 bytes is zero padded; DISCOVER sends zeros.</summary>
    public byte[] Encode()
    {
        var p = PayloadBytes;
        var d = new byte[WifiWire.RequestHeaderSize + p.Length];
        d[0] = WifiWire.Sync;
        d[1] = (byte)Type;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), Seq);
        Token.AsSpan(0, Math.Min(Token.Length, WifiWire.TokenLength)).CopyTo(d.AsSpan(4));
        d[12] = BRequest;
        d[13] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14), WValue);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16), WIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(18), WLength);
        p.CopyTo(d.AsSpan(WifiWire.RequestHeaderSize));
        return d;
    }

    public static WifiRequest? TryDecode(ReadOnlySpan<byte> b)
    {
        if (b.Length < WifiWire.RequestHeaderSize || b[0] != WifiWire.Sync) return null;
        var type = (WifiPacketType)b[1];
        if (type is not (WifiPacketType.Set or WifiPacketType.Get or WifiPacketType.Discover
            or WifiPacketType.Hello or WifiPacketType.Bye)) return null;
        return new WifiRequest(type, WifiWire.Le16(b, 2), b[4..12].ToArray(), b[12],
            WifiWire.Le16(b, 14), WifiWire.Le16(b, 16), WifiWire.Le16(b, 18), b[20..].ToArray());
    }

    /// <summary>The paged command this request addresses.</summary>
    public VendorCommand Command => new((ushort)((WIndex & 0xFF00) | BRequest));
}

/// <summary>One reply: the request type without the reply bit, seq, status, payload.</summary>
public sealed record WifiReply(WifiPacketType Type, ushort Seq, byte Status, byte[] Payload)
{
    public byte[] Encode()
    {
        var d = new byte[WifiWire.ReplyHeaderSize + Payload.Length];
        d[0] = WifiWire.Sync;
        d[1] = (byte)((byte)Type | WifiWire.ReplyBit);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), Seq);
        d[4] = Status;
        d[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), (ushort)Payload.Length);
        Payload.CopyTo(d.AsSpan(WifiWire.ReplyHeaderSize));
        return d;
    }
}

/// <summary>One telemetry section: its payload is byte for byte the reply of the GET it stands for.</summary>
public sealed record WifiTelemetrySection(byte Id, byte[] Payload);

/// <summary>One telemetry datagram (A5 42, 13-byte header, then sections).</summary>
public sealed record WifiTelemetryPacket(
    ushort Seq,
    uint DeviceTimeUs,
    byte Part,
    byte PartCount,
    byte Epoch,
    IReadOnlyList<WifiTelemetrySection> Sections)
{
    public byte[] Encode()
    {
        var body = new List<byte>();
        foreach (var s in Sections)
        {
            body.Add(s.Id);
            body.Add((byte)s.Payload.Length);
            body.Add((byte)(s.Payload.Length >> 8));
            body.AddRange(s.Payload);
        }
        var d = new byte[WifiWire.TelemetryHeaderSize + body.Count];
        d[0] = WifiWire.Sync;
        d[1] = WifiWire.TelemetryType;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), (ushort)body.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(6), DeviceTimeUs);
        d[10] = Part;
        d[11] = PartCount;
        d[12] = Epoch;
        body.CopyTo(d, WifiWire.TelemetryHeaderSize);
        return d;
    }

    /// <summary>Strict: the body length must match the datagram, every section
    /// must fit exactly, and the part fields must be 0 of 1, or 0 or 1 of 2.</summary>
    public static WifiTelemetryPacket? TryDecode(ReadOnlySpan<byte> b)
    {
        int h = WifiWire.TelemetryHeaderSize;
        if (b.Length < h || b[0] != WifiWire.Sync || b[1] != WifiWire.TelemetryType) return null;
        if (WifiWire.Le16(b, 4) != b.Length - h) return null;
        byte part = b[10], count = b[11];
        if (count is < 1 or > 2 || part >= count) return null;
        var sections = new List<WifiTelemetrySection>();
        int i = h;
        while (i < b.Length)
        {
            if (b.Length - i < WifiWire.TelemetrySectionHeaderSize) return null;
            int n = WifiWire.Le16(b, i + 1);
            int start = i + WifiWire.TelemetrySectionHeaderSize;
            if (b.Length - start < n) return null;
            sections.Add(new WifiTelemetrySection(b[i], b.Slice(start, n).ToArray()));
            i = start + n;
        }
        return new WifiTelemetryPacket(WifiWire.Le16(b, 2), BinaryPrimitives.ReadUInt32LittleEndian(b[6..]),
            part, count, b[12], sections);
    }
}

/// <summary>A datagram from the device: a reply, a notification, the
/// control-taken notice or a telemetry push.</summary>
public abstract record WifiDatagram
{
    private WifiDatagram() { }
    public sealed record Reply(WifiReply Value) : WifiDatagram;
    /// <summary>One notification packet, as on USB.</summary>
    public sealed record Notification(byte[] Packet) : WifiDatagram;
    /// <summary>Another client took control; the new holder's name, empty when anonymous.</summary>
    public sealed record ControlTaken(string Holder) : WifiDatagram;
    public sealed record Telemetry(WifiTelemetryPacket Packet) : WifiDatagram;
}

public static class WifiWire
{
    public const byte Sync = 0xA5;
    public const byte Version = 1;
    public const int RequestHeaderSize = 20;
    public const int ReplyHeaderSize = 8;
    public const int NotifyHeaderSize = 6;
    public const int TokenLength = 8;
    public const int DiscoverPayloadSize = 48;
    /// <summary>The full DISCOVER reply payload of current firmware (CTRL_WIRE_DISCOVER_LEN).</summary>
    public const int DiscoverPayloadFull = 97;
    public const int ClientIdLength = 8;
    public const int HolderNameLength = 24;
    public const int HelloPayloadSize = 33;
    public const byte ReplyBit = 0x80;
    /// <summary>The control-taken notice (CW_TAKEN).</summary>
    public const byte ControlTakenType = 0x41;
    /// <summary>A telemetry push (CW_TELEM).</summary>
    public const byte TelemetryType = 0x42;
    public const int TelemetryHeaderSize = 13;
    public const int TelemetrySectionHeaderSize = 3;

    internal static ushort Le16(ReadOnlySpan<byte> b, int i) => (ushort)(b[i] | (b[i + 1] << 8));

    /// <summary>The UDP wIndex carries the page in its high byte and 0 below;
    /// USB adds its interface number, which the device does not want here.</summary>
    public static ushort WireIndex(ushort usbIndex) => (ushort)(usbIndex & 0xFF00);

    /// <summary>Null for anything that is not a well-formed reply, notification or push.</summary>
    public static WifiDatagram? Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length < 2 || b[0] != Sync) return null;
        if (b[1] == TelemetryType)
            return WifiTelemetryPacket.TryDecode(b) is { } t ? new WifiDatagram.Telemetry(t) : null;
        if (b[1] == ControlTakenType)
        {
            if (b.Length < NotifyHeaderSize) return null;
            int n = Math.Min(Le16(b, 4), b.Length - NotifyHeaderSize);
            return new WifiDatagram.ControlTaken(HolderName(b.Slice(NotifyHeaderSize, n)));
        }
        if (b[1] == (byte)WifiPacketType.Notify)
        {
            if (b.Length < NotifyHeaderSize) return null;
            int n = Le16(b, 4);
            if (b.Length < NotifyHeaderSize + n) return null;
            return new WifiDatagram.Notification(b.Slice(NotifyHeaderSize, n).ToArray());
        }
        if ((b[1] & ReplyBit) == 0) return null;
        var type = (WifiPacketType)(b[1] & ~ReplyBit);
        if (type is not (WifiPacketType.Set or WifiPacketType.Get or WifiPacketType.Discover
            or WifiPacketType.Hello or WifiPacketType.Bye)) return null;
        if (b.Length < ReplyHeaderSize) return null;
        int len = Le16(b, 6);
        if (b.Length < ReplyHeaderSize + len) return null;
        return new WifiDatagram.Reply(new WifiReply(type, Le16(b, 2), b[4], b.Slice(ReplyHeaderSize, len).ToArray()));
    }

    /// <summary>A reply status as the command layer sees it. AUTH, DISABLED and
    /// IN_USE mean the device is out of reach for control, so they read as
    /// NO_DEVICE; the link reports which one through <see cref="WifiAccessProblem"/>.
    /// A code this build does not know reads as ERROR.</summary>
    public static LinkStatus LinkStatusOf(byte raw)
    {
        if (WifiAccessStatus.IsAccess(raw)) return LinkStatus.NoDevice;
        return LinkStatusExtensions.IsDefined(raw) ? (LinkStatus)raw : LinkStatus.Error;
    }

    /// <summary>
    /// Whether the device refuses <paramref name="command"/> over Wi-Fi with
    /// VC_ERR_BLOCKED, so the transport refuses it locally and the UI can
    /// disable it up front. This is the firmware's own rule (vc_core.c
    /// vc_check and vc_bulk.c vc_bulk_ext_check for a wireless source), read
    /// from the registry flags:
    /// <list type="bullet">
    /// <item>USB_ONLY, both directions, except a USB_ONLY bulk command, which is left to the bulk rule;</item>
    /// <item>any bulk command other than STORE.ALL_PARAMS_CHUNK (so MEAS.RTA_BANDS_ALL);</item>
    /// <item>WIRED_ONLY and SET_USB_ONLY SETs.</item>
    /// </list>
    /// STORE.ALL_PARAMS is not refused here: the transport moves it as
    /// ALL_PARAMS_CHUNK in 512-byte pieces. OUTPUT.PIN, PIN_R, ADAT_TX_PIN and
    /// DAC_MUTE_CONFIG are allowed because firmware 0ae2558 took WIRED_ONLY
    /// off them in the registry, not by an exception in code.
    /// </summary>
    public static bool IsRefusedOverWifi(VendorCommand command, bool isSet)
    {
        if (command == VC.STORE.ALL_PARAMS || command == VC.STORE.ALL_PARAMS_CHUNK) return false;
        if (VendorCommandRegistry.Info(command) is not { } info) return false;
        var f = info.Flags;
        if ((f & VendorCommandFlags.Bulk) != 0) return true;
        if ((f & VendorCommandFlags.UsbOnly) != 0) return true;
        return isSet && (f & (VendorCommandFlags.SetUsbOnly | VendorCommandFlags.WiredOnly)) != 0;
    }

    /// <summary>HELLO payload: client ID[8], name[24] UTF-8 NUL padded, flags (bit 0 take control).</summary>
    public static byte[] HelloPayload(ReadOnlySpan<byte> clientId, string name, bool take)
    {
        var d = new byte[HelloPayloadSize];
        clientId[..Math.Min(clientId.Length, ClientIdLength)].CopyTo(d);
        var n = Encoding.UTF8.GetBytes(TruncatedName(name, HolderNameLength));
        n.CopyTo(d, ClientIdLength);
        d[ClientIdLength + HolderNameLength] = take ? (byte)1 : (byte)0;
        return d;
    }

    /// <summary>A name cut to at most <paramref name="maxBytes"/> of UTF-8 on a
    /// character (text element) boundary.</summary>
    public static string TruncatedName(string name, int maxBytes)
    {
        var sb = new StringBuilder();
        int used = 0;
        var e = StringInfo.GetTextElementEnumerator(name);
        while (e.MoveNext())
        {
            var element = e.GetTextElement();
            int n = Encoding.UTF8.GetByteCount(element);
            if (used + n > maxBytes) break;
            sb.Append(element);
            used += n;
        }
        return sb.ToString();
    }

    /// <summary>A NUL-padded name off the wire, control characters dropped.
    /// Empty for an anonymous client; bad UTF-8 is replaced, never fatal.</summary>
    public static string HolderName(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end < 0) end = bytes.Length;
        var raw = Encoding.UTF8.GetString(bytes[..end]);
        var sb = new StringBuilder(raw.Length);
        foreach (var r in raw.EnumerateRunes())
            if (!Rune.IsControl(r)) sb.Append(r.ToString());
        return sb.ToString().Trim(' ', '\t');
    }

    /// <summary>A DISCOVER request: no token, seq only.</summary>
    public static byte[] DiscoverRequest(ushort seq) =>
        new WifiRequest(WifiPacketType.Discover, seq, Array.Empty<byte>()).Encode();

    /// <summary>A DISCOVER reply datagram from <paramref name="host"/>. Null unless
    /// it is a well-formed OK reply of framing version 1; a longer payload is tolerated.</summary>
    public static WifiAdvert? ParseDiscoverReply(ReadOnlySpan<byte> datagram, string host)
    {
        if (Decode(datagram) is not WifiDatagram.Reply { Value: var r }
            || r.Type != WifiPacketType.Discover || r.Status != 0 || r.Payload.Length < DiscoverPayloadSize)
            return null;
        var p = r.Payload;
        if (p[0] != Version) return null;
        var mac = string.Join(":", p[8..14].Select(x => x.ToString("x2")));
        int nameEnd = Array.IndexOf(p, (byte)0, 16, 32);
        if (nameEnd < 0) nameEnd = 48;
        var name = nameEnd > 16 ? Encoding.UTF8.GetString(p, 16, nameEnd - 16) : null;
        return new WifiAdvert(
            WifiAdvertSource.Discover,
            Serial: WifiIdentityField.SerialFromDiscoverPayload(p),
            Mac: mac,
            Host: host,
            Port: Le16(p, 14),
            Platform: p[1],
            Firmware: new FirmwareVersion(p[2], p[3], p[4], p[5]),
            VendorMajor: p[6],
            WireVersion: p[0],
            Name: name,
            TokenProvisioned: (p[7] & 0x02) != 0,
            Instance: null,
            Control: WifiIdentityField.ControlFromDiscoverPayload(p));
    }

    /// <summary>A resolved <c>_dspi._udp</c> instance. Null when its framing
    /// version is known and not 1.</summary>
    public static WifiAdvert? ParseDnsSd(string instance, string host, ushort port, IReadOnlyDictionary<string, string> txt)
    {
        byte? wire = txt.TryGetValue("wire", out var w) && byte.TryParse(w, out var wv) ? wv : null;
        if (wire is { } v && v != Version) return null;
        byte? platform = txt.TryGetValue("plat", out var plat) ? plat.ToLowerInvariant() switch
        {
            "rp2040" => (byte)0,
            "rp2350" => (byte)1,
            _ => null,
        } : null;
        return new WifiAdvert(
            WifiAdvertSource.DnsSd,
            Serial: WifiIdentityField.SerialFromTxt(txt),
            Mac: null,
            Host: host,
            Port: port,
            Platform: platform,
            Firmware: txt.TryGetValue("fw", out var fw) ? FirmwareVersion.Parse(fw) : null,
            VendorMajor: txt.TryGetValue("vc", out var vc) && byte.TryParse(vc, out var vcv) ? vcv : null,
            WireVersion: wire,
            Name: null,
            TokenProvisioned: null,
            Instance: instance,
            Control: null);
    }
}

// ── Control holder ──

/// <summary>Who holds a device's network control, from DISCOVER. The firmware
/// serves one network client at a time; USB, UART and I2C are never blocked.</summary>
public sealed record WifiHolder(byte[] ClientId, string Name)
{
    /// <summary>All-zero ID: a client that sent no HELLO identity.</summary>
    public bool IsAnonymous => ClientId.All(b => b == 0);

    public bool Equals(WifiHolder? other) =>
        other is not null && ClientId.AsSpan().SequenceEqual(other.ClientId) && Name == other.Name;

    public override int GetHashCode() => HashCode.Combine(Convert.ToHexString(ClientId), Name);
}

/// <summary>DISCOVER payload bytes 64 to 96.</summary>
/// <param name="OpenMode">Any client on the network may control the device, no token checked.</param>
/// <param name="Holder">Null while control is free.</param>
public sealed record WifiControlAdvert(bool OpenMode, WifiHolder? Holder);

// ── Liveness and access ──

/// <summary>How this PC's own Wi-Fi or Bluetooth link to one device is doing, from the replies it gets.</summary>
public enum WifiLiveness
{
    /// <summary>Not started, or stopped, or not answered yet.</summary>
    Idle,
    Online,
    /// <summary>Silent for <see cref="WifiTuning.DegradedAfter"/>: requests may be timing out.</summary>
    Degraded,
    /// <summary>Silent for <see cref="WifiTuning.OfflineAfter"/>, refused for
    /// access, or its Bluetooth connection dropped.</summary>
    Offline,
}

public enum WifiAccessProblemKind
{
    /// <summary>AUTH: someone set a new token over USB. Recovery is re-adoption over USB.</summary>
    TokenRejected,
    /// <summary>DISABLED: control over this link was switched off on the device.</summary>
    ControlDisabled,
    /// <summary>AUTH to a link with no token: the device left open mode.</summary>
    OpenModeOff,
    /// <summary>IN_USE before this PC held control.</summary>
    InUse,
    /// <summary>Another client took control from this PC: the notice, or IN_USE after holding it.</summary>
    ControlTaken,
}

/// <summary>Why the device stopped serving this PC, as opposed to merely going quiet.</summary>
public sealed record WifiAccessProblem(WifiAccessProblemKind Kind, string? Holder = null)
{
    /// <summary>The Bluetooth link met it.</summary>
    public bool OverBluetooth { get; init; }

    public static readonly WifiAccessProblem TokenRejected = new(WifiAccessProblemKind.TokenRejected);
    public static readonly WifiAccessProblem ControlDisabled = new(WifiAccessProblemKind.ControlDisabled);
    public static readonly WifiAccessProblem OpenModeOff = new(WifiAccessProblemKind.OpenModeOff);
    public static WifiAccessProblem InUse(string? holder) => new(WifiAccessProblemKind.InUse, holder);
    public static WifiAccessProblem ControlTaken(string? holder) => new(WifiAccessProblemKind.ControlTaken, holder);

    /// <summary>The link sends nothing more until a person acts (Take Control,
    /// picking the device again, or USB). Never retried on a timer.</summary>
    public bool IsTerminal => Kind != WifiAccessProblemKind.ControlDisabled;

    /// <summary>Another controller holds the device: listed, and Take Control offered.</summary>
    public bool IsHeldElsewhere => Kind is WifiAccessProblemKind.InUse or WifiAccessProblemKind.ControlTaken;

    /// <summary>The holder's name, null when unknown or anonymous.</summary>
    public string? HolderName => IsHeldElsewhere && !string.IsNullOrEmpty(Holder) ? Holder : null;

    public string UserMessage => Kind switch
    {
        WifiAccessProblemKind.TokenRejected =>
            "The device did not accept this PC's access key. Connect it over USB to set up wireless control again.",
        WifiAccessProblemKind.ControlDisabled =>
            $"Control over {(OverBluetooth ? "Bluetooth" : "Wi-Fi")} is turned off on the device. Connect it over USB to turn it on.",
        WifiAccessProblemKind.OpenModeOff =>
            "This DSPi now requires an access key, and this PC does not have it. Connect it over USB to set up wireless control from this PC.",
        WifiAccessProblemKind.InUse => $"This DSPi is in use by {HolderName ?? "another computer or app"}.",
        _ => HolderName is { } n
            ? $"Disconnected because {n} took control of this DSPi."
            : "Disconnected because another computer or app took control of this DSPi.",
    };

    /// <summary>"In use by &lt;name&gt;", or the anonymous wording, for the picker and the prompt.</summary>
    public static string InUseText(string? holder) =>
        string.IsNullOrEmpty(holder) ? "In use by another computer or app" : $"In use by {holder}";

    /// <summary>The same problem with the holder's name filled in when the device did not send it.</summary>
    public WifiAccessProblem Naming(string? holder) =>
        HolderName == null && !string.IsNullOrEmpty(holder) && IsHeldElsewhere ? this with { Holder = holder } : this;
}

// ── Discovery adverts ──

public enum WifiAdvertSource { Discover, DnsSd }

/// <summary>One sighting of a device on the network, from a DISCOVER reply or DNS-SD.</summary>
/// <param name="Serial">The USB serial (16 upper-case hex digits), when the firmware carries it.</param>
/// <param name="Mac">Radio MAC, lower-case and colon separated. DISCOVER only.</param>
/// <param name="Host">IPv4 address in dotted form, or a host name from DNS-SD.</param>
/// <param name="Platform">0 RP2040, 1 RP2350.</param>
/// <param name="TokenProvisioned">DISCOVER flag 2; null when unknown.</param>
/// <param name="Instance">DNS-SD instance name.</param>
/// <param name="Control">Open mode and the holder; null from firmware whose reply stops at 64 bytes.</param>
public sealed record WifiAdvert(
    WifiAdvertSource Source,
    string? Serial,
    string? Mac,
    string Host,
    ushort Port,
    byte? Platform,
    FirmwareVersion? Firmware,
    byte? VendorMajor,
    byte? WireVersion,
    string? Name,
    bool? TokenProvisioned,
    string? Instance,
    WifiControlAdvert? Control);

/// <summary>Where the serial and holder sit in each advert. The serial is the
/// USB iSerialNumber, compared as an exact string.</summary>
public static class WifiIdentityField
{
    /// <summary>DISCOVER payload bytes 48 to 63, ASCII with no NUL.</summary>
    public const int DiscoverSerialOffset = 48;
    public const int SerialLength = 16;
    public const string TxtSerialKey = "sn";
    /// <summary>CTRL_WIRE_DISC_HOLDER.</summary>
    public const int DiscoverControlOffset = 64;
    public const int DiscoverControlEnd = 97;

    public static string? SerialFromDiscoverPayload(ReadOnlySpan<byte> p) =>
        p.Length < DiscoverSerialOffset + SerialLength ? null
            : ValidSerial(p.Slice(DiscoverSerialOffset, SerialLength));

    public static string? SerialFromTxt(IReadOnlyDictionary<string, string> txt) =>
        txt.TryGetValue(TxtSerialKey, out var s) ? ValidSerial(Encoding.UTF8.GetBytes(s)) : null;

    /// <summary>Open mode is read only from offset 64 bit 0, never from byte 7:
    /// some builds keep "token required" set while open. The holder needs all 97 bytes.</summary>
    public static WifiControlAdvert? ControlFromDiscoverPayload(ReadOnlySpan<byte> p)
    {
        int o = DiscoverControlOffset;
        if (p.Length <= o) return null;
        bool open = (p[o] & 0x01) != 0;
        if (p.Length < DiscoverControlEnd) return new WifiControlAdvert(open, null);
        bool held = (p[o] & 0x02) != 0;
        int idEnd = o + 1 + WifiWire.ClientIdLength;
        var holder = held
            ? new WifiHolder(p[(o + 1)..idEnd].ToArray(), WifiWire.HolderName(p[idEnd..DiscoverControlEnd]))
            : null;
        return new WifiControlAdvert(open, holder);
    }

    private static string? ValidSerial(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != SerialLength) return null;
        foreach (var b in bytes)
            if (b is not ((>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x46))) return null;
        return Encoding.ASCII.GetString(bytes);
    }
}
