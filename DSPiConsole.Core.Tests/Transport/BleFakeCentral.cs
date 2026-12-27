using DSPiConsole.Usb.Transport.Ble;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>A PC's Bluetooth radio with one simulated board in range, over the
/// device half of <see cref="WifiFakeDevice"/>: advertising that stops while a
/// central is connected, one connection, fragments both ways at an MTU, and a
/// hold freed by a disconnect.</summary>
internal sealed class BleFakeCentral : IBleCentral
{
    public const ulong Address = 0xC0A1B2C3D4E5;

    private readonly WifiFakeDevice _board;
    private BleAvailability _availability = BleAvailability.On;
    private Link? _live;

    public BleFakeCentral(WifiFakeDevice board) => _board = board;

    public int Mtu = BleWire.MaxMtu;
    public bool InRange = true;
    /// <summary>Connects, and then nothing: the attempt never ends by itself.</summary>
    public bool Hangs;
    /// <summary>A written fragment this returns true for is lost.</summary>
    public Func<byte[], bool>? DropWrite;
    /// <summary>Replies wait for <see cref="Deliver"/>.</summary>
    public bool HoldReplies;
    private readonly List<Action> _held = new();
    public readonly List<byte[]> Written = new();
    public readonly List<bool> Confirmed = new();
    public int Refreshes, ScanStarts, Connections;
    public bool Scanning, Disposed;

    public bool Connected => _live != null;

    public BleAvailability Availability => _availability;
    public event EventHandler? AvailabilityChanged;
    public event EventHandler<ulong>? Sighted;

    public void Become(BleAvailability availability)
    {
        _availability = availability;
        if (availability != BleAvailability.On) { Scanning = false; Drop(); }
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Refresh() => Refreshes++;
    public void StartScan() { Assert.False(Scanning); Assert.Equal(BleAvailability.On, _availability); Scanning = true; ScanStarts++; }
    public void StopScan() => Scanning = false;
    public void Dispose() { Disposed = true; Scanning = false; }
    public IBleConnection Connection(ulong address) { Connections++; return new Link(this, address); }

    /// <summary>One advertisement, if the board sends one and the PC listens.</summary>
    public void Advertise(ulong address = Address)
    {
        if (Scanning && InRange && _live == null) Sighted?.Invoke(this, address);
    }

    /// <summary>The connection is lost: out of range, or the board reset.</summary>
    public void Drop() => _live?.Lose("dropped");

    public void Deliver()
    {
        Action[] held;
        lock (_held) { held = _held.ToArray(); _held.Clear(); }
        foreach (var a in held) a();
    }

    private sealed class Link : IBleConnection
    {
        private readonly BleFakeCentral _central;
        private readonly ulong _address;
        private readonly BleReassembler _requests = new();
        private WifiFakeDevice.Client? _client;
        private BleConnectionHandler? _handler;
        private bool _ended;

        public Link(BleFakeCentral central, ulong address) { _central = central; _address = address; }

        public int FragmentData => BleWire.FragmentData(_central.Mtu);

        public void Open(TimeSpan timeout, BleConnectionHandler handler)
        {
            _handler = handler;
            if (_central.Hangs) return;
            if (_ended) return;
            if (!_central.InRange || _address != Address || _central._live != null) { Lose("not found"); return; }
            _central._live = this;
            _client = _central._board.BleClient();
            _client.Start(message =>
            {
                foreach (var f in BleWire.Fragments(message, FragmentData))
                {
                    if (_central.HoldReplies) lock (_central._held) _central._held.Add(() => { if (!_ended) handler.Notified(f); });
                    else handler.Notified(f);
                }
            });
            handler.Ready();
        }

        public Task<bool> Write(IReadOnlyList<byte[]> fragments, bool confirmLast)
        {
            foreach (var f in fragments)
            {
                if (_ended || _client == null) return Task.FromResult(false);
                lock (_central.Written) _central.Written.Add(f);
                if (_central.DropWrite?.Invoke(f) == true) continue;
                if (_requests.Add(f) is { } message) _client.Send(message);
            }
            lock (_central.Written) _central.Confirmed.Add(confirmLast);
            return Task.FromResult(true);
        }

        public void Close() => End();

        public void Lose(string reason) { if (End()) _handler?.Closed(reason); }

        private bool End()
        {
            if (_ended) return false;
            _ended = true;
            if (_client != null) _central._board.BleGone(_client);
            if (_central._live == this) _central._live = null;
            return true;
        }
    }
}
