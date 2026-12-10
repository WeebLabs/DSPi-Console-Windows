using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DSPiConsole.Usb.Transport.Wifi;

// The seams the Wi-Fi pieces run on, so tests drive them without the network
// or the wall clock: a monotonic clock with one-shot timers, and the two kinds
// of UDP socket (one device endpoint, and the DISCOVER broadcast socket).

/// <summary>Monotonic time and one-shot timers.</summary>
public interface IWifiClock
{
    /// <summary>Time since an arbitrary start; never goes back.</summary>
    TimeSpan Now { get; }

    /// <summary>Runs <paramref name="action"/> once after <paramref name="due"/>,
    /// on a thread of the clock's choosing. Disposing cancels it if it has not run.</summary>
    IDisposable Schedule(TimeSpan due, Action action);

    /// <summary>True for a test clock that drives everything on one thread:
    /// link events then run as they are raised rather than on the thread pool,
    /// and sockets are made at once.</summary>
    bool RunsEventsInline => false;
}

/// <summary>Runs posted actions one at a time, in order, on the thread pool,
/// so an event handler never runs on a socket's receive thread or under a
/// caller's lock, and may block (on a request, say) without stopping the
/// replies that request waits for. Inline: each runs when posted.</summary>
public sealed class WifiEventQueue
{
    private readonly bool _inline;
    private readonly object _gate = new();
    private readonly Queue<Action> _queue = new();
    private bool _draining;

    public WifiEventQueue(bool inline = false) => _inline = inline;

    public void Post(Action action)
    {
        if (_inline)
        {
            Invoke(action);
            return;
        }
        lock (_gate)
        {
            _queue.Enqueue(action);
            if (_draining) return;
            _draining = true;
        }
        ThreadPool.UnsafeQueueUserWorkItem(_ => Drain(), null);
    }

    private void Drain()
    {
        while (true)
        {
            Action next;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    _draining = false;
                    return;
                }
                next = _queue.Dequeue();
            }
            Invoke(next);
        }
    }

    private static void Invoke(Action action)
    {
        try { action(); }
        catch (Exception ex) { DSPiConsole.Core.Link.LinkLog.Write($"wifi: event handler threw {ex.GetType().Name}: {ex.Message}"); }
    }
}

/// <summary>The real clock: a stopwatch and thread-pool timers.</summary>
public sealed class SystemWifiClock : IWifiClock
{
    public static readonly SystemWifiClock Instance = new();
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public TimeSpan Now => _watch.Elapsed;

    public IDisposable Schedule(TimeSpan due, Action action)
    {
        var holder = new TimerHolder();
        holder.Timer = new Timer(_ =>
        {
            holder.Timer?.Dispose();
            try { action(); }
            catch (Exception ex) { DSPiConsole.Core.Link.LinkLog.Write($"wifi: timer threw {ex.GetType().Name}: {ex.Message}"); }
        }, null, due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
        return holder;
    }

    private sealed class TimerHolder : IDisposable
    {
        public Timer? Timer;
        public void Dispose() => Timer?.Dispose();
    }
}

/// <summary>A UDP socket to one device endpoint.</summary>
public interface IWifiDatagramSocket : IDisposable
{
    /// <summary>Starts delivering datagrams from the device to <paramref name="handler"/>,
    /// on any thread. Called once.</summary>
    void Start(Action<byte[]> handler);
    /// <summary>Sends one datagram; a failure only loses that datagram.</summary>
    void Send(byte[] datagram);
}

/// <summary>Makes the socket for a device endpoint (host, port).</summary>
public delegate IWifiDatagramSocket WifiSocketFactory(string host, ushort port);

/// <summary>The real socket: IPv4 UDP connected to the device, so only its
/// datagrams are received.</summary>
public sealed class UdpWifiSocket : IWifiDatagramSocket
{
    // WSAIoctl SIO_UDP_CONNRESET: without it an ICMP port-unreachable from a
    // device that is off makes every later receive throw ConnectionReset.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private readonly Socket _socket;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;

    /// <summary>Connects to an IPv4 address; nothing here looks a name up.</summary>
    public UdpWifiSocket(IPAddress address, ushort port)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("An IPv4 address is needed.", nameof(address));
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            try { _socket.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
            _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            _socket.Connect(new IPEndPoint(address, port));
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    /// <summary>The default factory: resolves <paramref name="host"/> (a name
    /// may block; the link calls this off its lock) to its first IPv4 address,
    /// then connects. Throws when there is none.</summary>
    public static IWifiDatagramSocket Create(string host, ushort port) => new UdpWifiSocket(Resolve(host), port);

    public static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    public void Start(Action<byte[]> handler) => _ = Task.Run(() => ReceiveLoop(handler));

    private async Task ReceiveLoop(Action<byte[]> handler)
    {
        var buffer = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            int n;
            try { n = await _socket.ReceiveAsync(buffer, SocketFlags.None, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                // Unreachable and the like: wait a little rather than spin.
                try { await Task.Delay(50, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            if (n <= 0) continue;
            try { handler(buffer.AsSpan(0, n).ToArray()); }
            catch (Exception ex) { DSPiConsole.Core.Link.LinkLog.Write($"wifi: datagram handler threw {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    public void Send(byte[] datagram)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _socket.Send(datagram); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _socket.Dispose();
    }
}

/// <summary>The socket a DISCOVER round uses: sends to any address (broadcasts
/// included) and hears every reply with its source.</summary>
public interface IWifiDiscoverSocket : IDisposable
{
    /// <summary>Delivers each datagram with its source IPv4 address, on any thread.</summary>
    void StartReceiving(Action<byte[], string> handler);
    void Send(byte[] datagram, IPEndPoint destination);
}

/// <summary>IPv4 UDP with SO_BROADCAST on an ephemeral port.</summary>
public sealed class UdpWifiDiscoverSocket : IWifiDiscoverSocket
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private readonly Socket _socket;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;

    private UdpWifiDiscoverSocket(Socket socket) => _socket = socket;

    public static IWifiDiscoverSocket? Create()
    {
        try
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            try { s.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
            // Bound now so replies to the first send are not missed.
            s.Bind(new IPEndPoint(IPAddress.Any, 0));
            return new UdpWifiDiscoverSocket(s);
        }
        catch (SocketException) { return null; }
    }

    public void StartReceiving(Action<byte[], string> handler) => _ = Task.Run(async () =>
    {
        var buffer = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (r.RemoteEndPoint is IPEndPoint from && r.ReceivedBytes > 0)
            {
                try { handler(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), from.Address.MapToIPv4().ToString()); }
                catch (Exception) { }
            }
        }
    });

    /// <summary>A failed send (no route on one interface) only loses that destination.</summary>
    public void Send(byte[] datagram, IPEndPoint destination)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _socket.SendTo(datagram, destination); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _socket.Dispose();
    }
}

/// <summary>One IPv4 interface address, host byte order.</summary>
public sealed record WifiInterfaceRecord(string Name, bool IsUp, bool IsLoopback, bool IsPointToPoint, uint Address, uint? Netmask);

/// <summary>Directed broadcast addresses for the DISCOVER round.</summary>
public static class WifiBroadcast
{
    public const string Limited = "255.255.255.255";

    /// <summary>Directed broadcast address of each usable interface, in order
    /// and without repeats. Point-to-point (VPN) and loopback interfaces are
    /// skipped, as is any /31 or /32, which has no broadcast address.</summary>
    public static IReadOnlyList<string> DirectedBroadcasts(IEnumerable<WifiInterfaceRecord> records)
    {
        var output = new List<string>();
        foreach (var r in records)
        {
            if (!r.IsUp || r.IsLoopback || r.IsPointToPoint) continue;
            if (r.Netmask is not { } mask || mask == 0) continue;
            if (System.Numerics.BitOperations.PopCount(mask) >= 31) continue;
            var text = Dotted(r.Address | ~mask);
            if (!output.Contains(text)) output.Add(text);
        }
        return output;
    }

    /// <summary>This PC's IPv4 interfaces.</summary>
    public static IReadOnlyList<WifiInterfaceRecord> SystemInterfaces()
    {
        var output = new List<WifiInterfaceRecord>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool p2p = nic.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel;
                bool loop = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    uint? mask = u.IPv4Mask is { } m && !m.Equals(IPAddress.Any) ? ToUInt(m) : null;
                    output.Add(new WifiInterfaceRecord(nic.Name, nic.OperationalStatus == OperationalStatus.Up,
                        loop, p2p, ToUInt(u.Address), mask));
                }
            }
        }
        catch (NetworkInformationException) { }
        return output;
    }

    public static string Dotted(uint v) => $"{v >> 24 & 0xFF}.{v >> 16 & 0xFF}.{v >> 8 & 0xFF}.{v & 0xFF}";

    /// <summary>A dotted quad in host byte order; null for anything else, names included.</summary>
    public static uint? ParseIPv4(string text)
    {
        var parts = text.Split('.');
        if (parts.Length != 4) return null;
        uint v = 0;
        foreach (var p in parts)
        {
            if (!byte.TryParse(p, System.Globalization.NumberStyles.None, null, out var octet)) return null;
            v = v << 8 | octet;
        }
        return v;
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }
}
