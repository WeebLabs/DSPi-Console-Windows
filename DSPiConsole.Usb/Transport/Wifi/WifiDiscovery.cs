using System.Net;
using System.Net.Sockets;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Usb.Transport.Wifi;

// Finds DSPi devices on the local network: a periodic DISCOVER broadcast round
// plus a `_dspi._udp` DNS-SD browse, merged into one entry per device. Port of
// the macOS Console's WiFiDiscovery.swift.

/// <summary>A UDP destination.</summary>
public readonly record struct WifiAddress(string Host, ushort Port);

/// <summary>
/// One DISCOVER: the same datagram to every destination, replies gathered for
/// the listen time, one advert per source IP (the first reply wins).
/// <see cref="Reply"/> gives each one as it arrives.
/// </summary>
public sealed class WifiDiscoverRound
{
    private readonly IWifiDiscoverSocket _socket;
    private readonly IReadOnlyList<WifiAddress> _destinations;
    private readonly TimeSpan _listen;
    private readonly ushort _seq;
    private readonly IWifiClock _clock;
    private readonly object _lock = new();
    private Action<IReadOnlyList<WifiAdvert>>? _completion;
    private readonly List<WifiAdvert> _replies = new();
    private readonly HashSet<string> _seenHosts = new();
    private IDisposable? _timer;

    /// <summary>A reply arrived; on the socket's thread.</summary>
    public event Action<WifiAdvert>? Reply;

    public WifiDiscoverRound(IWifiDiscoverSocket socket, IReadOnlyList<WifiAddress> destinations, TimeSpan listen,
        ushort seq, Action<IReadOnlyList<WifiAdvert>> completion, IWifiClock? clock = null)
    {
        _socket = socket;
        _destinations = destinations;
        _listen = listen;
        _seq = seq;
        _completion = completion;
        _clock = clock ?? SystemWifiClock.Instance;
    }

    /// <summary>The limited broadcast first, since it needs no interface list,
    /// then each directed broadcast (Windows may route the limited one onto a
    /// single adapter), then addresses already known.</summary>
    public static IReadOnlyList<WifiAddress> Destinations(IEnumerable<string> directedBroadcasts, IEnumerable<WifiAddress> known,
        ushort port = WifiTuning.DefaultPort)
    {
        var output = new List<WifiAddress>();
        foreach (var d in new[] { new WifiAddress(WifiBroadcast.Limited, port) }
                     .Concat(directedBroadcasts.Select(b => new WifiAddress(b, port))).Concat(known))
            if (!output.Contains(d)) output.Add(d);
        return output;
    }

    public void Start()
    {
        _socket.StartReceiving(Receive);
        var datagram = WifiWire.DiscoverRequest(_seq);
        foreach (var d in _destinations)
        {
            // Only dotted IPv4 destinations; a host name would need a blocking lookup.
            if (WifiBroadcast.ParseIPv4(d.Host) == null) continue;
            _socket.Send(datagram, new IPEndPoint(IPAddress.Parse(d.Host), d.Port));
        }
        lock (_lock) _timer = _clock.Schedule(_listen, Finish);
    }

    public void Receive(byte[] datagram, string host)
    {
        WifiAdvert? advert;
        lock (_lock)
        {
            if (_completion == null || _seenHosts.Contains(host)) return;
            advert = WifiWire.ParseDiscoverReply(datagram, host);
            if (advert == null) return;
            _seenHosts.Add(host);
            _replies.Add(advert);
        }
        Reply?.Invoke(advert);
    }

    /// <summary>Closes the socket and reports. Later calls do nothing.</summary>
    public void Finish()
    {
        Action<IReadOnlyList<WifiAdvert>>? done;
        IReadOnlyList<WifiAdvert> replies;
        lock (_lock)
        {
            done = _completion;
            _completion = null;
            _timer?.Dispose();
            replies = _replies.ToArray();
        }
        if (done == null) return;
        _socket.Dispose();
        done(replies);
    }

    /// <summary>Closes the socket without reporting.</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_completion == null) return;
            _completion = null;
            _timer?.Dispose();
        }
        _socket.Dispose();
    }
}

/// <summary>
/// Browses <c>_dspi._udp</c> through <see cref="IDnsSdBrowser"/> and resolves
/// each instance to an IPv4 address and port. The current set of adverts goes
/// to <see cref="Changed"/>; an instance that says goodbye is withdrawn. A
/// failed resolve is tried again, backing off to 30 s, while announced.
/// </summary>
public sealed class WifiDnsSdBrowser : IDisposable
{
    private readonly IDnsSdBrowser _dns;
    private readonly object _lock = new();
    private readonly Dictionary<string, WifiAdvert> _adverts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    private bool _running;

    public TimeSpan ResolveTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ResolveRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Every advert now known, on a background thread, whenever it changes.</summary>
    public event EventHandler<IReadOnlyList<WifiAdvert>>? Changed;

    public WifiDnsSdBrowser(IDnsSdBrowser dns)
    {
        _dns = dns;
        _dns.Found += (_, instance) => Found(instance);
        _dns.Lost += (_, instance) =>
        {
            bool changed;
            lock (_lock)
            {
                _present.Remove(instance);
                changed = _adverts.Remove(instance);
            }
            if (changed) Publish();
        };
    }

    public IReadOnlyList<WifiAdvert> Adverts { get { lock (_lock) return _adverts.Values.ToArray(); } }

    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            _running = true;
        }
        _dns.Start(WifiTuning.DnsSdServiceType);
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _present.Clear();
            _adverts.Clear();
        }
        _dns.Stop();
        Publish();
    }

    /// <summary>An announcement (also a re-announcement: a device on a new lease).</summary>
    private void Found(string instance)
    {
        lock (_lock)
        {
            if (!_running) return;
            _present.Add(instance);
        }
        _ = ResolveAsync(instance, 0);
    }

    private async Task ResolveAsync(string instance, int attempt)
    {
        DnsSdService? service;
        try { service = await _dns.ResolveAsync(instance, ResolveTimeout).ConfigureAwait(false); }
        catch (Exception) { service = null; }
        // The device has no IPv6 stack: only an IPv4 address will do, else the host name.
        var address = service?.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
        var host = address ?? (string.IsNullOrEmpty(service?.Host) ? null : service!.Host.TrimEnd('.'));
        if (service == null || host == null || service.Port is <= 0 or > ushort.MaxValue)
        {
            bool again;
            lock (_lock) again = _running && _present.Contains(instance) && attempt < 6;
            if (!again) return;
            LinkLog.Write($"wifi: {instance} did not resolve (attempt {attempt + 1})");
            await Task.Delay(TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(30).Ticks, ResolveRetryDelay.Ticks << attempt))).ConfigureAwait(false);
            await ResolveAsync(instance, attempt + 1).ConfigureAwait(false);
            return;
        }
        var advert = WifiWire.ParseDnsSd(InstanceName(instance), host, (ushort)service.Port, service.Txt);
        bool changed;
        lock (_lock)
        {
            if (!_running || !_present.Contains(instance)) return;
            if (advert == null) changed = _adverts.Remove(instance);
            else
            {
                changed = !_adverts.TryGetValue(instance, out var old) || old != advert;
                _adverts[instance] = advert;
            }
        }
        if (changed) Publish();
    }

    /// <summary>"DSPi-0001._dspi._udp.local" reads "DSPi-0001".</summary>
    public static string InstanceName(string full)
    {
        int i = full.IndexOf("." + WifiTuning.DnsSdServiceType, StringComparison.OrdinalIgnoreCase);
        return i > 0 ? full[..i] : full;
    }

    private void Publish()
    {
        IReadOnlyList<WifiAdvert> list;
        lock (_lock) list = _adverts.Values.ToArray();
        Changed?.Invoke(this, list);
    }

    public void Dispose()
    {
        Stop();
        _dns.Dispose();
    }
}

/// <summary>One device on the network, from every sighting of it.</summary>
/// <param name="Id">"sn:&lt;serial&gt;", else "mac:&lt;mac&gt;", else "host:&lt;ip&gt;". It changes when a
/// later sighting brings a serial, so key long-lived state on <see cref="Serial"/>.</param>
/// <param name="Control">Open mode and the holder from the freshest DISCOVER reply; null from older firmware.</param>
public sealed record WifiDiscoveredDevice(
    string Id,
    string? Serial,
    string? Mac,
    string Host,
    ushort Port,
    string? Name,
    byte? Platform,
    FirmwareVersion? Firmware,
    byte? VendorMajor,
    byte? WireVersion,
    bool? TokenProvisioned,
    string? DnsSdInstance,
    IReadOnlySet<WifiAdvertSource> Sources,
    TimeSpan LastSeen,
    WifiControlAdvert? Control)
{
    /// <summary>Another client holds control (DISCOVER says so).</summary>
    public WifiHolder? Holder => Control?.Holder;

    public bool Equals(WifiDiscoveredDevice? other) =>
        other is not null && Id == other.Id && Serial == other.Serial && Mac == other.Mac && Host == other.Host
        && Port == other.Port && Name == other.Name && Platform == other.Platform && Firmware == other.Firmware
        && VendorMajor == other.VendorMajor && WireVersion == other.WireVersion && TokenProvisioned == other.TokenProvisioned
        && DnsSdInstance == other.DnsSdInstance && Sources.SetEquals(other.Sources) && LastSeen == other.LastSeen
        && Equals(Control, other.Control);

    public override int GetHashCode() => HashCode.Combine(Id, Host, Port, LastSeen);
}

public readonly record struct WifiSighting(WifiAdvert Advert, TimeSpan LastSeen);

public static class WifiDiscoveryMerger
{
    /// <summary>Two serials, or else two MACs, decide on their own. Otherwise
    /// the same host joins them, which is how a DNS-SD record without <c>sn</c>
    /// finds its DISCOVER reply.</summary>
    public static bool SameDevice(WifiAdvert a, WifiAdvert b)
    {
        if (a.Serial != null && b.Serial != null) return a.Serial == b.Serial;
        if (a.Mac != null && b.Mac != null) return a.Mac == b.Mac;
        return a.Host == b.Host;
    }

    public static IReadOnlyList<WifiDiscoveredDevice> Merge(IReadOnlyList<WifiSighting> sightings)
    {
        var parent = Enumerable.Range(0, sightings.Count).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i]; return i; }
        for (int i = 0; i < sightings.Count; i++)
            for (int j = i + 1; j < sightings.Count; j++)
                if (SameDevice(sightings[i].Advert, sightings[j].Advert)) parent[Root(j)] = Root(i);
        return Enumerable.Range(0, sightings.Count)
            .GroupBy(Root)
            .Select(g => Device(g.Select(i => sightings[i]).ToList()))
            .OrderBy(d => (d.Name ?? d.Host).ToLowerInvariant(), StringComparer.Ordinal)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Freshest first, DISCOVER ahead of DNS-SD on a tie, so the
    /// freshest address wins and the other fields come from whichever has them.</summary>
    private static WifiDiscoveredDevice Device(List<WifiSighting> group)
    {
        var s = group.OrderByDescending(x => x.LastSeen)
            .ThenBy(x => x.Advert.Source == WifiAdvertSource.Discover ? 0 : 1).ToList();
        var ads = s.Select(x => x.Advert).ToList();
        var serial = ads.Select(a => a.Serial).FirstOrDefault(v => v != null);
        var mac = ads.Select(a => a.Mac).FirstOrDefault(v => v != null);
        var instance = ads.Select(a => a.Instance).FirstOrDefault(v => v != null);
        var id = serial != null ? $"sn:{serial}" : mac != null ? $"mac:{mac}" : $"host:{ads[0].Host}";
        return new WifiDiscoveredDevice(
            id, serial, mac, ads[0].Host, ads[0].Port,
            ads.Where(a => a.Source == WifiAdvertSource.Discover).Select(a => a.Name).FirstOrDefault(v => v != null) ?? instance,
            ads.Select(a => a.Platform).FirstOrDefault(v => v != null),
            ads.Select(a => a.Firmware).FirstOrDefault(v => v != null),
            ads.Select(a => a.VendorMajor).FirstOrDefault(v => v != null),
            ads.Select(a => a.WireVersion).FirstOrDefault(v => v != null),
            ads.Select(a => a.TokenProvisioned).FirstOrDefault(v => v != null),
            instance,
            ads.Select(a => a.Source).ToHashSet(),
            s[0].LastSeen,
            ads.Select(a => a.Control).FirstOrDefault(v => v != null));
    }
}

/// <summary>Every live sighting. DISCOVER sightings are keyed by source IP and
/// expire after <see cref="MaxMissedRounds"/> rounds without a reply, but not
/// before <see cref="MinMissedAge"/>, or after <see cref="MaxAge"/>. DNS-SD sightings are keyed by instance and last until
/// the browse withdraws them.</summary>
public sealed class WifiSightingTable
{
    public int MaxMissedRounds { get; init; } = 3;
    /// <summary>Rounds can be a second apart, and a busy device misses a few.</summary>
    public TimeSpan MinMissedAge { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromSeconds(30);

    public sealed record Entry(WifiAdvert Advert, TimeSpan LastSeen, int MissedRounds = 0);

    private readonly Dictionary<string, Entry> _discovered = new();
    private Dictionary<string, Entry> _browsed = new();

    public IReadOnlyDictionary<string, Entry> Discovered => _discovered;
    public IReadOnlyDictionary<string, Entry> Browsed => _browsed;

    public void ApplyRound(IEnumerable<WifiAdvert> replies, TimeSpan now)
    {
        var replied = new HashSet<string>();
        foreach (var r in replies.Where(r => r.Source == WifiAdvertSource.Discover))
        {
            replied.Add(r.Host);
            _discovered[r.Host] = new Entry(r, now);
        }
        foreach (var host in _discovered.Keys.ToList())
            if (!replied.Contains(host)) _discovered[host] = _discovered[host] with { MissedRounds = _discovered[host].MissedRounds + 1 };
        Expire(now);
    }

    /// <summary>One DISCOVER reply, applied as it arrives; the end of the round
    /// still counts the misses.</summary>
    public void ApplyReply(WifiAdvert reply, TimeSpan now) => _discovered[reply.Host] = new Entry(reply, now);

    /// <summary>Replaces the DNS-SD sightings with the browse's current set. An
    /// unchanged advert keeps its time. True when one is new or changed.</summary>
    public bool SetDnsSd(IEnumerable<WifiAdvert> adverts, TimeSpan now)
    {
        bool arrived = false;
        var next = new Dictionary<string, Entry>();
        foreach (var a in adverts)
        {
            if (a.Instance is not { } name) continue;
            bool known = _browsed.TryGetValue(name, out var old) && old.Advert == a;
            next[name] = known ? old! : new Entry(a, now);
            arrived |= !known;
        }
        _browsed = next;
        return arrived;
    }

    public void Expire(TimeSpan now)
    {
        foreach (var (host, e) in _discovered.ToList())
            if (now - e.LastSeen >= (e.MissedRounds >= MaxMissedRounds ? MinMissedAge : MaxAge)) _discovered.Remove(host);
    }

    public void Clear()
    {
        _discovered.Clear();
        _browsed.Clear();
    }

    public IReadOnlyList<WifiDiscoveredDevice> Devices =>
        WifiDiscoveryMerger.Merge(_discovered.Values.Concat(_browsed.Values).Select(e => new WifiSighting(e.Advert, e.LastSeen)).ToList());
}

/// <summary>
/// Runs a DISCOVER round every 5 s, or every second while <see cref="FastRounds"/> (to the limited
/// broadcast, each directed broadcast and each known address) and the DNS-SD
/// browse while started, and publishes the merged list. Each record carries
/// the serial (when the firmware sends it), name, endpoint and the holder.
/// </summary>
public sealed class WifiDiscovery : IDisposable
{
    private readonly Func<IWifiDiscoverSocket?> _socketFactory;
    private readonly Func<IReadOnlyList<WifiInterfaceRecord>> _interfaces;
    private readonly WifiDnsSdBrowser? _dnsSd;
    private readonly IWifiClock _clock;
    private readonly object _lock = new();
    private readonly WifiSightingTable _table;
    private IReadOnlyList<WifiDiscoveredDevice> _devices = Array.Empty<WifiDiscoveredDevice>();
    private WifiDiscoverRound? _round;
    private IDisposable? _nextRound;
    private bool _refreshPending;
    private bool _running;
    private bool _fastRounds;
    private ushort _seq;

    /// <param name="dnsSd">The DNS-SD browser; null leaves DNS-SD out (tests).</param>
    public WifiDiscovery(Func<IWifiDiscoverSocket?>? socketFactory = null,
        Func<IReadOnlyList<WifiInterfaceRecord>>? interfaces = null, IDnsSdBrowser? dnsSd = null,
        IWifiClock? clock = null, WifiSightingTable? table = null)
    {
        _socketFactory = socketFactory ?? UdpWifiDiscoverSocket.Create;
        _interfaces = interfaces ?? WifiBroadcast.SystemInterfaces;
        _clock = clock ?? SystemWifiClock.Instance;
        _table = table ?? new WifiSightingTable();
        if (dnsSd != null)
        {
            _dnsSd = new WifiDnsSdBrowser(dnsSd);
            _dnsSd.Changed += (_, adverts) => DnsSdChanged(adverts);
        }
    }

    /// <summary>The real browser: Windows DNS-SD and a broadcast socket.</summary>
    public static WifiDiscovery CreateDefault() => new(dnsSd: new WindowsDnsSdBrowser());

    /// <summary>A round every second, for while the Console has no device.</summary>
    public bool FastRounds
    {
        get { lock (_lock) return _fastRounds; }
        set
        {
            lock (_lock)
            {
                if (_fastRounds == value) return;
                _fastRounds = value;
            }
            if (value) Refresh();   // schedules the next at the new pace
        }
    }

    /// <summary>Devices recorded at an address, DISCOVERed by unicast too in
    /// case the broadcast does not reach them or they listen on another port.</summary>
    public IReadOnlyList<WifiAddress> KnownAddresses { get; set; } = Array.Empty<WifiAddress>();

    public bool IsRunning { get { lock (_lock) return _running; } }
    /// <summary>Rounds that ran to the end.</summary>
    public int RoundsCompleted { get; private set; }

    public IReadOnlyList<WifiDiscoveredDevice> Devices { get { lock (_lock) return _devices; } }

    /// <summary>The merged list changed; on a background thread.</summary>
    public event EventHandler<IReadOnlyList<WifiDiscoveredDevice>>? DevicesChanged;

    /// <summary>Starts the browse and a DISCOVER round now, then one every interval.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            _running = true;
        }
        _dnsSd?.Start();
        RunRound();
    }

    /// <summary>Stops everything and forgets every sighting.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _nextRound?.Dispose();
            _nextRound = null;
            _round?.Cancel();
            _round = null;
            _refreshPending = false;
            _table.Clear();
        }
        _dnsSd?.Stop();
        Publish();
    }

    /// <summary>A DISCOVER round now, or straight after the one in flight.</summary>
    public void Refresh()
    {
        lock (_lock)
        {
            if (!_running) return;
            if (_round != null) { _refreshPending = true; return; }
        }
        RunRound();
    }

    private void RunRound()
    {
        WifiDiscoverRound round;
        lock (_lock)
        {
            if (!_running || _round != null) return;
            _nextRound?.Dispose();
            var interval = _fastRounds ? WifiTuning.DiscoverIdleRoundInterval : WifiTuning.DiscoverRoundInterval;
            // Kept inside a short interval, so each round ends before the next.
            var listen = _fastRounds ? interval * 0.8 : WifiTuning.DiscoverListen;
            _nextRound = _clock.Schedule(interval, Refresh);
            var socket = _socketFactory();
            if (socket == null)
            {
                LinkLog.Write("wifi discover: no UDP socket");
                return;
            }
            var dests = WifiDiscoverRound.Destinations(WifiBroadcast.DirectedBroadcasts(_interfaces()), KnownAddresses);
            _seq++;
            round = new WifiDiscoverRound(socket, dests, listen, _seq, RoundFinished, _clock);
            round.Reply += ReplyArrived;
            _round = round;
        }
        round.Start();
    }

    private void ReplyArrived(WifiAdvert advert)
    {
        lock (_lock)
        {
            if (!_running) return;
            _table.ApplyReply(advert, _clock.Now);
        }
        Publish();
    }

    private void RoundFinished(IReadOnlyList<WifiAdvert> replies)
    {
        bool again;
        lock (_lock)
        {
            _round = null;
            if (!_running) return;
            RoundsCompleted++;
            _table.ApplyRound(replies, _clock.Now);
            again = _refreshPending;
            _refreshPending = false;
        }
        Publish();
        if (again) RunRound();
    }

    private void DnsSdChanged(IReadOnlyList<WifiAdvert> adverts)
    {
        bool arrived;
        lock (_lock)
        {
            if (!_running) return;
            var now = _clock.Now;
            arrived = _table.SetDnsSd(adverts, now);
            _table.Expire(now);
        }
        Publish();
        // A new or changed advert is often a device that just started: ask it at once.
        if (arrived) Refresh();
    }

    private void Publish()
    {
        IReadOnlyList<WifiDiscoveredDevice> next;
        lock (_lock)
        {
            next = _table.Devices;
            if (next.SequenceEqual(_devices)) return;
            _devices = next;
        }
        DevicesChanged?.Invoke(this, next);
    }

    public void Dispose()
    {
        Stop();
        _dnsSd?.Dispose();
    }
}
