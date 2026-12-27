using System.Buffers.Binary;
using System.Text;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>A clock the test moves by hand. Timers fire inside <see cref="Advance"/>,
/// in due order, on the test's thread.</summary>
internal sealed class ManualWifiClock : IWifiClock
{
    private readonly object _lock = new();
    public bool RunsEventsInline => true;
    private readonly List<Item> _items = new();
    private TimeSpan _now = TimeSpan.FromSeconds(1000);
    private long _order;

    private sealed class Item : IDisposable
    {
        public TimeSpan Due;
        public long Order;
        public required Action Action;
        public bool Cancelled;
        public void Dispose() => Cancelled = true;
    }

    public TimeSpan Now { get { lock (_lock) return _now; } }

    public IDisposable Schedule(TimeSpan due, Action action)
    {
        lock (_lock)
        {
            var item = new Item { Due = _now + (due < TimeSpan.Zero ? TimeSpan.Zero : due), Order = _order++, Action = action };
            _items.Add(item);
            return item;
        }
    }

    public void Advance(TimeSpan by)
    {
        TimeSpan target;
        lock (_lock) target = _now + by;
        while (true)
        {
            Item? next;
            lock (_lock)
            {
                _items.RemoveAll(i => i.Cancelled);
                next = _items.Where(i => i.Due <= target).OrderBy(i => i.Due).ThenBy(i => i.Order).FirstOrDefault();
                if (next == null) { _now = target; return; }
                _items.Remove(next);
                if (next.Due > _now) _now = next.Due;
            }
            next.Action();
        }
    }

    public void AdvanceMs(double ms) => Advance(TimeSpan.FromMilliseconds(ms));
}

/// <summary>
/// An in-memory DSPi UDP control port that behaves like the firmware's
/// radio/ctrl_wire.c: token check, open mode, the one SET dedupe slot, one
/// network controller (HELLO identity, take, BYE, IN_USE, lapse, the
/// control-taken notice), a STORE.ALL_PARAMS_CHUNK session a holder change
/// aborts, and RADIO.TELEMETRY. Replies are delivered synchronously. Port of
/// the macOS Console's WiFiFakeDevice, without a real socket.
/// </summary>
internal sealed class WifiFakeDevice
{
    public sealed record Received(int ClientPort, WifiRequest Request, byte[] Raw)
    {
        public VendorCommand Command => Request.Command;
    }

    public sealed class Client : IWifiDatagramSocket
    {
        private readonly WifiFakeDevice _device;
        private Action<byte[]>? _handler;
        public int Port { get; }
        public bool Closed { get; private set; }
        /// <summary>Over Bluetooth: <see cref="Silent"/> does not apply.</summary>
        public bool Ble { get; }
        public Client(WifiFakeDevice device, int port, bool ble = false) { _device = device; Port = port; Ble = ble; }
        public void Start(Action<byte[]> handler) => _handler = handler;
        public void Send(byte[] datagram) { if (!Closed) _device.Receive(this, datagram); }
        public void Deliver(byte[] datagram) { if (!Closed) _handler?.Invoke(datagram); }
        public void Dispose() => Closed = true;
    }

    private readonly object _lock = new();
    private readonly IWifiClock _clock;
    private readonly Dictionary<int, Client> _clients = new();
    private int _nextPort = 50000;

    public WifiFakeDevice(IWifiClock clock) => _clock = clock;

    // Behaviour.
    public byte[] Token = { 1, 2, 3, 4, 5, 6, 7, 8 };
    public bool Open;
    public bool Enabled = true;
    /// <summary>Answer nothing at all, as a device that left the network.</summary>
    public bool Silent;
    public TimeSpan PeerExpiry = TimeSpan.FromSeconds(10);
    public string Serial = "0123456789ABCDEF";
    public string Name = "Bench DSPi";
    /// <summary>SYS.PLATFORM: RP2350, 1.1.7 final, 8 outputs.</summary>
    public byte[] Platform = { 1, 1, 0x17, 8, 1, 7, 0 };
    public bool TelemetrySupported = true;
    /// <summary>A request this returns true for is lost before the device sees it.</summary>
    public Func<WifiRequest, bool>? DropRequest;
    /// <summary>A request this returns true for runs, and its reply is lost.</summary>
    public Func<WifiRequest, bool>? DropReply;
    public readonly Dictionary<VendorCommand, Func<ushort, byte[]>> GetReplies = new();
    public readonly Dictionary<VendorCommand, byte> SetStatus = new();
    /// <summary>Chunk GETs answered VC_ERR_BUSY before the chunk is served.</summary>
    public int BusyChunks;
    /// <summary>Control-taken notices are lost on the way.</summary>
    public bool DropNotices;
    public byte[] Blob = MakeBlob(5692);

    // Observation.
    public readonly List<Received> Log = new();
    public readonly List<(VendorCommand Command, ushort Value, byte[] Payload)> SetsRun = new();
    public byte[]? AppliedBlob;
    public int Claims, Takeovers, InUseAnswers, Releases;

    // Holder state.
    private int? _holder;
    private byte[] _holderId = new byte[8];
    private byte[] _holderName = new byte[24];
    private TimeSpan _peerUntil;
    // Dedupe.
    private bool _dedValid;
    private int _dedPort;
    private ushort _dedSeq;
    private byte _dedStatus;
    // Telemetry.
    public WifiTelemetry.Subscription? Subscription;
    public byte Epoch;
    public ushort TelemetrySeq;
    // Chunk sessions.
    private byte[]? _snapshot;
    private int _getPos = -1;
    private int _setPos = -1;
    private byte[]? _setBuf;

    public static byte[] MakeBlob(int length)
    {
        var b = new byte[length];
        for (int i = 0; i < length; i++) b[i] = (byte)(i * 7 + 3);
        b[0] = 0x44; b[1] = 0x53;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), (ushort)length);
        return b;
    }

    public WifiSocketFactory Factory => (host, port) =>
    {
        lock (_lock)
        {
            var c = new Client(this, _nextPort++);
            _clients[c.Port] = c;
            return c;
        }
    };

    /// <summary>A Bluetooth central connected.</summary>
    public Client BleClient()
    {
        lock (_lock)
        {
            var c = new Client(this, _nextPort++, ble: true);
            _clients[c.Port] = c;
            return c;
        }
    }

    /// <summary>It disconnected: the device frees its hold at once.</summary>
    public void BleGone(Client client)
    {
        client.Dispose();
        lock (_lock) if (_holder == client.Port) DropHolder();
    }

    public bool HeldOverBle { get { lock (_lock) return Held && _clients[_holder!.Value].Ble; } }

    public int? HolderPort { get { lock (_lock) return Held ? _holder : null; } }
    public string HolderName { get { lock (_lock) return WifiWire.HolderName(_holderName); } }
    private bool Held => _holder != null && _clock.Now < _peerUntil;

    public IEnumerable<Received> Requests(WifiPacketType type) { lock (_lock) return Log.Where(r => r.Request.Type == type).ToArray(); }
    public int Count(WifiPacketType type) => Requests(type).Count();
    public int Count(VendorCommand command) { lock (_lock) return Log.Count(r => r.Request.Type is WifiPacketType.Get or WifiPacketType.Set && r.Command == command); }

    /// <summary>Another client on the network, for duels.</summary>
    public Client OtherClient(out List<byte[]> inbox)
    {
        var c = (Client)Factory("x", 0);
        var box = new List<byte[]>();
        c.Start(d => { lock (box) box.Add(d); });
        inbox = box;
        return c;
    }

    // ── Pushes from the device ──

    public void SendNotification(byte[] packet)
    {
        var d = new byte[6 + packet.Length];
        d[0] = 0xA5; d[1] = 0x40;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), (ushort)packet.Length);
        packet.CopyTo(d, 6);
        ToHolder(d);
    }

    /// <summary>One telemetry datagram to the holder with the next sequence of this epoch.</summary>
    public void SendTelemetry(byte part, byte parts, params WifiTelemetrySection[] sections)
    {
        WifiTelemetryPacket p;
        lock (_lock) p = new WifiTelemetryPacket(TelemetrySeq++, 0, part, parts, Epoch, sections);
        ToHolder(p.Encode());
    }

    public void ToHolder(byte[] datagram)
    {
        Client? c;
        lock (_lock) c = Held && _clients.TryGetValue(_holder!.Value, out var x) ? x : null;
        c?.Deliver(datagram);
    }

    // ── The control port ──

    private void Receive(Client from, byte[] raw)
    {
        var outgoing = new List<(Client To, byte[] Data)>();
        lock (_lock)
        {
            var q = WifiRequest.TryDecode(raw);
            if (q == null) return;
            Log.Add(new Received(from.Port, q, raw));
            if ((Silent && !from.Ble) || DropRequest?.Invoke(q) == true) return;
            var reply = Handle(from, q, outgoing);
            if (reply != null && DropReply?.Invoke(q) != true) outgoing.Insert(0, (from, reply));
        }
        foreach (var (to, data) in outgoing) to.Deliver(data);
    }

    private byte[] Reply(WifiRequest q, byte status, byte[]? payload = null) =>
        new WifiReply(q.Type, q.Seq, status, payload ?? Array.Empty<byte>()).Encode();

    private byte[]? Handle(Client from, WifiRequest q, List<(Client, byte[])> outgoing)
    {
        var now = _clock.Now;
        if (q.Type == WifiPacketType.Discover) return Enabled ? Reply(q, 0, DiscoverPayload()) : null;
        if (!(Open && Enabled) && !q.Token.AsSpan().SequenceEqual(Token)) return Enabled ? Reply(q, WifiAccessStatus.Auth) : null;
        if (!Enabled) return Reply(q, WifiAccessStatus.Disabled);
        bool mine = Held && _holder == from.Port;
        if (mine) _peerUntil = now + PeerExpiry;
        if (_holder != null && !Held) DropHolder();
        if (q.Type is WifiPacketType.Hello or WifiPacketType.Bye) return HelloBye(from, q, mine, outgoing);
        if (!mine)
        {
            if (Held)
            {
                InUseAnswers++;
                return Reply(q, WifiAccessStatus.InUse);
            }
            Claim(from, new byte[8], new byte[24]);
        }
        if (q.Type == WifiPacketType.Get)
        {
            var (st, data) = Get(q);
            return Reply(q, st, st == 0 ? data : null);
        }
        if (_dedValid && _dedPort == from.Port && _dedSeq == q.Seq) return Reply(q, _dedStatus);
        byte status = Set(q);
        if (status is not (0x01 or 0x04 or 0x17))
        {
            _dedValid = true; _dedPort = from.Port; _dedSeq = q.Seq; _dedStatus = status;
        }
        return Reply(q, status);
    }

    private void DropHolder()
    {
        _holder = null;
        HolderClean();
    }

    private void HolderClean()
    {
        _dedValid = false;
        Subscription = null;
        _snapshot = null; _getPos = -1; _setPos = -1; _setBuf = null;
    }

    private void Claim(Client from, byte[] id, byte[] name)
    {
        HolderClean();
        _holder = from.Port;
        _peerUntil = _clock.Now + PeerExpiry;
        _holderId = id;
        _holderName = name;
        Claims++;
    }

    private byte[]? HelloBye(Client from, WifiRequest q, bool mine, List<(Client, byte[])> outgoing)
    {
        if (q.Type == WifiPacketType.Bye)
        {
            if (mine) { DropHolder(); Releases++; }
            return Reply(q, 0);
        }
        var p = q.PayloadBytes;
        if (p.Length is > 0 and < WifiWire.HelloPayloadSize) return Reply(q, 0x07);
        var id = p.Length > 0 ? p[..8] : new byte[8];
        var name = p.Length > 0 ? p[8..32] : new byte[24];
        bool take = p.Length > 0 && (p[32] & 1) != 0;
        bool any = id.Any(b => b != 0);
        if (!Held) Claim(from, id, name);
        else if (mine) { if (p.Length > 0) { _holderId = id; _holderName = name; } }
        else if (any && id.AsSpan().SequenceEqual(_holderId))
        {
            HolderClean();
            _holder = from.Port;
            _peerUntil = _clock.Now + PeerExpiry;
            _holderName = name;
        }
        else if (take)
        {
            var old = _holder!.Value;
            HolderClean();
            _holder = from.Port;
            _peerUntil = _clock.Now + PeerExpiry;
            _holderId = id;
            _holderName = name;
            Takeovers++;
            var notice = new byte[30];
            notice[0] = 0xA5; notice[1] = 0x41; notice[4] = 24;
            name.CopyTo(notice, 6);
            if (!DropNotices && _clients.TryGetValue(old, out var oldClient)) outgoing.Add((oldClient, notice));
        }
        else
        {
            InUseAnswers++;
            return Reply(q, WifiAccessStatus.InUse, _holderName.ToArray());
        }
        return Reply(q, 0);
    }

    private byte[] DiscoverPayload()
    {
        var p = new byte[97];
        p[0] = 1; p[1] = Platform[0]; p[2] = 1; p[3] = 1; p[4] = 7; p[5] = 0; p[6] = 1;
        p[7] = (byte)((Open ? 0 : 1) | 2);
        p[8] = 2; p[13] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(14), WifiTuning.DefaultPort);
        Encoding.UTF8.GetBytes(Name).CopyTo(p, 16);
        Encoding.ASCII.GetBytes(Serial).CopyTo(p, 48);
        p[64] = (byte)((Open ? 1 : 0) | (Held ? 2 : 0));
        if (Held)
        {
            _holderId.CopyTo(p, 65);
            _holderName.CopyTo(p, 73);
        }
        return p;
    }

    private (byte, byte[]) Get(WifiRequest q)
    {
        var cmd = q.Command;
        int want = q.WLength == 0 || q.WLength > 512 ? 512 : q.WLength;
        if (WifiWire.IsRefusedOverWifi(cmd, isSet: false)) return (0x16, Array.Empty<byte>());
        if (GetReplies.TryGetValue(cmd, out var f)) return (0, Cap(f(q.WValue), want));
        if (cmd == VC.SYS.PROTOCOL_INFO)
            return (0, new byte[] { (byte)'D', (byte)'S', (byte)'P', (byte)'i', VendorProtocolVersion.Major, 0, 3, 0, 64, 0, 0, 2, 0, 0, 0, 0 });
        if (cmd == VC.SYS.SERIAL) return (0, Encoding.ASCII.GetBytes(Serial));
        if (cmd == VC.SYS.PLATFORM) return (0, Platform.ToArray());
        if (cmd == VC.SYS.DEVICE_NAME)
        {
            var n = new byte[32];
            Encoding.UTF8.GetBytes(Name).CopyTo(n, 0);
            return (0, n);
        }
        if (cmd == VC.SYS.PAGE_LIST) return (0, new byte[] { 1, 2, 2, 1, 0x0D, 1 });
        if (cmd == VC.SYS.PAGE_COMMANDS)
        {
            var bitmap = new byte[64];
            foreach (var info in VendorCommandRegistry.All.Where(i => i.Command.Page == q.WValue))
            {
                if (info.Command == VC.RADIO.TELEMETRY && !TelemetrySupported) continue;
                int n = info.Command.Number;
                if (info.HasGet) bitmap[n >> 3] |= (byte)(1 << (n & 7));
                if (info.HasSet) bitmap[32 + (n >> 3)] |= (byte)(1 << (n & 7));
            }
            return (0, bitmap);
        }
        if (cmd == VC.RADIO.TELEMETRY)
        {
            if (!TelemetrySupported) return (0x10, Array.Empty<byte>());
            var s = new byte[24];
            s[0] = (byte)(Subscription != null ? 1 : 0);
            s[11] = Epoch;
            BinaryPrimitives.WriteUInt16LittleEndian(s.AsSpan(12), TelemetrySeq);
            return (0, s);
        }
        if (cmd == VC.STORE.ALL_PARAMS_CHUNK)
        {
            if (BusyChunks > 0) { BusyChunks--; return (0x17, Array.Empty<byte>()); }
            int off = q.WValue;
            if (off == 0) { _snapshot = Blob.ToArray(); _getPos = 0; }
            if (_snapshot == null || off != _getPos) return (0x18, Array.Empty<byte>());
            int n = Math.Min(want, _snapshot.Length - off);
            var chunk = _snapshot.AsSpan(off, n).ToArray();
            _getPos = off + n;
            if (_getPos >= _snapshot.Length) { _snapshot = null; _getPos = -1; }
            return (0, chunk);
        }
        return (0, new byte[Math.Min(want, 8)]);
    }

    private static byte[] Cap(byte[] b, int want) => b.Length > want ? b[..want] : b;

    private byte Set(WifiRequest q)
    {
        var cmd = q.Command;
        var p = q.PayloadBytes;
        if (WifiWire.IsRefusedOverWifi(cmd, isSet: true)) return 0x16;
        if (cmd == VC.RADIO.TELEMETRY)
        {
            if (!TelemetrySupported) return 0x10;
            if (p.Length != 10) return 0x12;
            ushort ms = BinaryPrimitives.ReadUInt16LittleEndian(p);
            if (ms == 0) { Subscription = null; return 0; }
            if (Subscription == null) { Epoch++; TelemetrySeq = 0; }
            Subscription = new WifiTelemetry.Subscription(ms, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(2)),
                BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)), p[8]);
            return 0;
        }
        if (cmd == VC.STORE.ALL_PARAMS_CHUNK)
        {
            int off = q.WValue;
            if (off == 0) { _setBuf = new byte[0]; _setPos = 0; }
            if (_setBuf == null || off != _setPos) return 0x18;
            _setBuf = _setBuf.Concat(p).ToArray();
            _setPos += p.Length;
            if (_setBuf.Length >= 16 && _setBuf.Length >= BinaryPrimitives.ReadUInt16LittleEndian(_setBuf.AsSpan(6)))
            {
                AppliedBlob = _setBuf;
                _setBuf = null;
                _setPos = -1;
            }
            return 0;
        }
        if (SetStatus.TryGetValue(cmd, out var status)) return status;
        SetsRun.Add((cmd, q.WValue, p));
        return 0;
    }
}
