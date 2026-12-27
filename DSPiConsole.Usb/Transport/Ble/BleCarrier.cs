using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport.Ble;

/// <summary>A Bluetooth LE connection to one device as the carrier of its
/// control datagrams. Port of the macOS Console's BLECarrier.</summary>
public sealed class BleCarrier : IControlCarrier
{
    private readonly Func<IBleConnection> _connect;
    private readonly TimeSpan _connectTimeout, _byeWait;
    private readonly BleReassembler _reassembler = new();
    private readonly object _lock = new();
    private IBleConnection? _connection;
    private bool _ready, _ended;

    /// <param name="connect">A connection to the device, not yet opened.</param>
    public BleCarrier(Func<IBleConnection> connect, TimeSpan? connectTimeout = null, TimeSpan? byeWait = null)
    {
        _connect = connect;
        _connectTimeout = connectTimeout ?? BleTuning.ConnectTimeout;
        _byeWait = byeWait ?? BleTuning.ByeWait;
    }

    public void Open(Action opened, Action<byte[]> received, Action<string> lost)
    {
        IBleConnection connection;
        try
        {
            lock (_lock)
            {
                if (_ended) return;
                _connection = connection = _connect();
            }
        }
        catch (InvalidOperationException ex)
        {
            lost(ex.Message);
            return;
        }
        connection.Open(_connectTimeout, new BleConnectionHandler(
            Ready: () =>
            {
                lock (_lock)
                {
                    if (_ended) return;
                    _ready = true;
                }
                opened();
            },
            Notified: fragment =>
            {
                byte[]? message;
                lock (_lock) message = _ended ? null : _reassembler.Add(fragment);
                if (message != null) received(message);
            },
            Closed: reason =>
            {
                lock (_lock)
                {
                    if (_ended) return;
                    _ended = true;
                    _ready = false;
                }
                lost(reason);
            }));
    }

    public void Send(byte[] datagram)
    {
        if (datagram.Length > BleWire.MaxMessage)
        {
            LinkLog.Write($"bluetooth: a request of {datagram.Length} bytes is too long to send");
            return;
        }
        IBleConnection connection;
        lock (_lock)
        {
            if (!_ready || _connection is not { } c) return;
            connection = c;
        }
        _ = connection.Write(BleWire.Fragments(datagram, connection.FragmentData), confirmLast: false);
    }

    /// <summary>The last fragment of a BYE is written with a response, so the
    /// disconnect after it cannot overtake it. Windows may keep a connection up
    /// for a while after the app lets go, and until the BYE the device keeps
    /// other Consoles out.</summary>
    public async Task Close(byte[]? final = null)
    {
        IBleConnection? connection;
        bool ready;
        lock (_lock)
        {
            ready = _ready && !_ended;
            _ended = true;
            _ready = false;
            connection = _connection;
            _connection = null;
        }
        if (connection == null) return;
        if (ready && final != null)
        {
            var written = connection.Write(BleWire.Fragments(final, connection.FragmentData), confirmLast: true);
            await Task.WhenAny(written, Task.Delay(_byeWait)).ConfigureAwait(false);
        }
        connection.Close();
    }
}
