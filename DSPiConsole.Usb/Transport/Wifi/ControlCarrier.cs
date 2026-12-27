using DSPiConsole.Core.Link;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// What moves one device's control datagrams for <see cref="UdpControlLink"/>:
/// a UDP socket, or a Bluetooth LE connection. The datagrams are the same on
/// both. A carrier is used once: opened, then lost or closed; the link makes a
/// new one to go on.
/// </summary>
public interface IControlCarrier
{
    /// <summary>Called once, off the link's lock. The handlers may run on any
    /// thread, also inside this call: <paramref name="opened"/> once when
    /// datagrams can move, <paramref name="lost"/> once, with a reason for the
    /// log, when they no longer can or never could. Neither runs after <see cref="Close"/>.</summary>
    void Open(Action opened, Action<byte[]> received, Action<string> lost);

    /// <summary>One datagram; it may be lost, as on the air.</summary>
    void Send(byte[] datagram);

    /// <summary>Closes for good, sending <paramref name="final"/> (a BYE) first
    /// if there is one. The task ends once it has left. Safe before or during <see cref="Open"/>.</summary>
    Task Close(byte[]? final = null);
}

/// <summary>A UDP socket to the device's control port. Never lost once open:
/// a device that goes away is only silent.</summary>
public sealed class UdpCarrier : IControlCarrier
{
    private readonly string _host;
    private readonly ushort _port;
    private readonly WifiSocketFactory _factory;
    private readonly bool _inline;
    private readonly object _lock = new();
    private IWifiDatagramSocket? _socket;
    private bool _closed;

    /// <param name="inline">Make the socket inside <see cref="Open"/> even for
    /// a host name, whose lookup may block (tests).</param>
    public UdpCarrier(string host, ushort port, WifiSocketFactory factory, bool inline)
    {
        _host = host;
        _port = port;
        _factory = factory;
        _inline = inline;
    }

    public void Open(Action opened, Action<byte[]> received, Action<string> lost)
    {
        if (_inline || System.Net.IPAddress.TryParse(_host, out _)) Create(opened, received, lost);
        else _ = Task.Run(() => Create(opened, received, lost));
    }

    private void Create(Action opened, Action<byte[]> received, Action<string> lost)
    {
        IWifiDatagramSocket s;
        try { s = _factory(_host, _port); }
        catch (Exception ex)
        {
            lock (_lock) if (_closed) return;
            lost($"no socket to {_host}:{_port}: {ex.GetType().Name}");
            return;
        }
        bool keep;
        lock (_lock)
        {
            keep = !_closed;
            if (keep) _socket = s;
        }
        if (!keep) { s.Dispose(); return; }
        s.Start(received);
        opened();
    }

    public void Send(byte[] datagram)
    {
        IWifiDatagramSocket? s;
        lock (_lock) s = _socket;
        s?.Send(datagram);
    }

    public Task Close(byte[]? final = null)
    {
        IWifiDatagramSocket? s;
        lock (_lock)
        {
            if (_closed) return Task.CompletedTask;
            _closed = true;
            s = _socket;
            _socket = null;
        }
        if (final != null) s?.Send(final);
        s?.Dispose();
        return Task.CompletedTask;
    }
}
