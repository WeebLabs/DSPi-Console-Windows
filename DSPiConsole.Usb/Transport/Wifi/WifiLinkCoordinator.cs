using DSPiConsole.Core.Link;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>A device this PC could reach over its own Wi-Fi or Bluetooth now:
/// adopted here, or in open mode. Host and port are empty over Bluetooth.</summary>
/// <param name="Name">The name the device advertises, when discovery carried one.</param>
/// <param name="HeldBy">Another client holds its network control (DISCOVER, or a
/// refusal of this PC); null while free or held by this Console. Its name may be empty.</param>
/// <param name="OpenMode">Reached with no token: the device allows any Console on the network.</param>
public sealed record WifiReachableDevice(string Serial, string? Name, WifiHolder? HeldBy, bool OpenMode, string Host, ushort Port);

/// <summary>
/// Keeps one Wi-Fi path (a <see cref="WifiTransport"/>) per adopted device,
/// from discovery and the adoption records, for <see cref="CompositeTransport"/>
/// to connect and for the picker to list. One path per
/// serial with a stored token, and one per device DISCOVER reports in open
/// mode (with a zero token, which only open mode accepts); any other device is
/// never sent a request. It neither starts discovery nor starts its paths: the
/// composite does. Thread safe; events are raised off the caller's lock.
/// Port of the macOS Console's WiFiLinkCoordinator (WiFiFailover.swift);
/// rules from DSPi-Link spec 9.1.2 "One device, two links".
/// </summary>
public sealed class WifiLinkCoordinator : IDisposable
{
    /// <summary>Builds the path for a serial; <c>open</c> means no token (open mode).</summary>
    public delegate WifiTransport PathFactory(string serial, string host, ushort port, bool open);

    private readonly WifiDeviceRecords _records;
    private readonly Func<string, bool> _hasToken;
    private readonly PathFactory _makePath;
    /// <summary>This install's client ID, so a device held by this Console reads as free.</summary>
    private readonly byte[] _clientId;
    private readonly Func<TimeSpan> _now;
    private readonly object _lock = new();

    private sealed record Entry(WifiTransport Path, string Host, ushort Port, bool Open);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The latest discovery round, keyed by resolved serial.</summary>
    private Dictionary<string, WifiDiscoveredDevice> _sightings = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<WifiReachableDevice> _reachable = Array.Empty<WifiReachableDevice>();
    /// <summary>Refusals of this PC by another controller, kept while DISCOVER can't say (older firmware).</summary>
    private readonly Dictionary<string, WifiAccessProblem> _refusals = new(StringComparer.OrdinalIgnoreCase);
    private WifiDiscovery? _following;
    private bool _disposed;

    /// <param name="now">The clock discovery stamps its sightings with.</param>
    public WifiLinkCoordinator(WifiDeviceRecords records, Func<string, bool> hasToken, byte[] clientId, PathFactory makePath,
        Func<TimeSpan>? now = null)
    {
        _now = now ?? (() => SystemWifiClock.Instance.Now);
        _records = records;
        _hasToken = hasToken;
        _clientId = clientId;
        _makePath = makePath;
        _records.Changed += OnRecordsChanged;
    }

    /// <summary>Production wiring: tokens from the store, real UDP links with this install's identity.</summary>
    public static WifiLinkCoordinator CreateDefault(WifiDeviceRecords records, WifiTokenStore tokens, WifiClientIdentity identity)
    {
        var coordinator = new WifiLinkCoordinator(records, tokens.HasToken, identity.ClientId, (serial, host, port, open) =>
            new WifiTransport(serial, host, port, open ? _ => new byte[WifiWire.TokenLength] : tokens.TokenFor, identity));
        tokens.Changed += (_, serial) => coordinator.TokenChanged(serial);
        return coordinator;
    }

    /// <summary>Devices reachable over Wi-Fi now, sorted by serial.</summary>
    public IReadOnlyList<WifiReachableDevice> Reachable { get { lock (_lock) return _reachable; } }

    /// <summary>The reachable list changed. Any thread.</summary>
    public event EventHandler? ReachableChanged;

    /// <summary>A serial's path was dropped (forgotten, token gone, moved
    /// address) and stopped. Any thread.</summary>
    public event EventHandler<string>? PathRemoved;

    /// <summary>After every discovery update, the serials that answered
    /// DISCOVER just now. Only a powered device answers, while a DNS-SD sighting
    /// can outlive a power cut by hours, so this, not <see cref="Reachable"/>,
    /// says a device is up. Any thread.</summary>
    public event EventHandler<IReadOnlySet<string>>? Answered;

    public WifiTransport? PathFor(string serial)
    {
        lock (_lock) return _entries.TryGetValue(serial, out var e) ? e.Path : null;
    }

    /// <summary>The address the path for <paramref name="serial"/> sends to, for the status tooltip.</summary>
    public string? HostFor(string serial)
    {
        lock (_lock) return _entries.TryGetValue(serial, out var e) ? e.Host : null;
    }

    /// <summary>The device answered DISCOVER lately: it is up and on this network.</summary>
    public bool IsAnswering(string serial)
    {
        lock (_lock)
            return _sightings.TryGetValue(serial, out var d) && d.Sources.Contains(WifiAdvertSource.Discover)
                && _now() - d.LastSeen < WifiTuning.DiscoverAnswering;
    }

    /// <summary>Another client holding <paramref name="serial"/>, as the latest
    /// DISCOVER round saw it. Null when free, held by this Console, or unknown
    /// (older firmware).</summary>
    public WifiHolder? HolderFor(string serial)
    {
        lock (_lock) return HolderLocked(serial);
    }

    private WifiHolder? HolderLocked(string serial) =>
        _sightings.TryGetValue(serial, out var d) && d.Control?.Holder is { } h && !h.ClientId.AsSpan().SequenceEqual(_clientId)
            ? h
            : null;

    /// <summary>Feeds every discovery round from <paramref name="discovery"/> into <see cref="Update"/>.</summary>
    public void Follow(WifiDiscovery discovery)
    {
        lock (_lock)
        {
            if (_following == discovery) return;
            if (_following != null) _following.DevicesChanged -= OnDiscovered;
            _following = discovery;
        }
        discovery.DevicesChanged += OnDiscovered;
        Update(discovery.Devices);
    }

    private void OnDiscovered(object? sender, IReadOnlyList<WifiDiscoveredDevice> devices) => Update(devices);

    public void Update(IReadOnlyList<WifiDiscoveredDevice> discovered)
    {
        var bySerial = new Dictionary<string, WifiDiscoveredDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in discovered)
        {
            // A reply without a serial is matched by the MAC recorded at adoption.
            var serial = d.Serial ?? (d.Mac is { } mac ? _records.RecordForMac(mac)?.Serial : null);
            if (serial != null) bySerial[serial] = d;
        }
        lock (_lock) _sightings = bySerial;
        Reconcile();
        var fresh = _now() - WifiTuning.DiscoverAnswerFreshness;
        var answered = bySerial.Where(d => d.Value.Sources.Contains(WifiAdvertSource.Discover) && d.Value.LastSeen >= fresh)
            .Select(d => d.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (answered.Count > 0) Answered?.Invoke(this, answered);
    }

    /// <summary>Re-read the adoption records and tokens, after an adoption or a forget.</summary>
    public void RecordsChanged() => Reconcile();

    private void OnRecordsChanged(object? sender, EventArgs e) => Reconcile();

    /// <summary>The token for <paramref name="serial"/> was replaced: its path
    /// starts over, since the device accepts only the new one, and a refusal of
    /// the old one no longer counts.</summary>
    public void TokenChanged(string serial) => Reconcile(replace: serial);

    /// <summary>Another controller refused this PC on <paramref name="serial"/>'s
    /// path (or the refusal cleared): the list shows who holds it.</summary>
    public void AccessChanged(string serial, WifiAccessProblem? problem)
    {
        lock (_lock)
        {
            if (problem is { IsHeldElsewhere: true }) _refusals[serial] = problem;
            else _refusals.Remove(serial);
        }
        Publish();
    }

    private void Reconcile(string? replace = null)
    {
        var updates = new List<(string Serial, string Host, ushort Port)>();
        var dropped = new List<(string Serial, WifiTransport Path)>();
        var added = new List<WifiTransport>();
        lock (_lock)
        {
            if (_disposed) return;
            var wanted = new Dictionary<string, (string Host, ushort Port, bool Open)>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in _records.All)
            {
                if (!_hasToken(record.Serial)) continue;
                if (_sightings.TryGetValue(record.Serial, out var seen))
                {
                    wanted[record.Serial] = (seen.Host, seen.Port, false);
                    if (record.LastHost != seen.Host || record.Port != seen.Port) updates.Add((record.Serial, seen.Host, seen.Port));
                }
                else if (record.LastHost is { } host)
                    wanted[record.Serial] = (host, record.Port, false);
            }
            // Open mode needs no token; nothing is recorded for such a device.
            foreach (var (serial, seen) in _sightings)
                if (!wanted.ContainsKey(serial) && seen.Control?.OpenMode == true)
                    wanted[serial] = (seen.Host, seen.Port, true);

            if (replace != null && _entries.ContainsKey(replace)) Drop(replace);
            foreach (var (serial, entry) in _entries.ToList())
            {
                if (!wanted.TryGetValue(serial, out var want))
                {
                    // An open path in use outlives its advert; the device answers AUTH if open mode went off.
                    if (!(entry.Open && IsLive(entry.Path.Liveness))) Drop(serial);
                    continue;
                }
                // A path that still answers is kept even if discovery reports a
                // new address; it is replaced once it has gone quiet. So is one
                // whose token went (forgotten) or arrived (adopted from open mode).
                bool moved = want.Host != entry.Host || want.Port != entry.Port;
                if ((moved && !IsLive(entry.Path.Liveness)) || want.Open != entry.Open) Drop(serial);
            }
            foreach (var (serial, want) in wanted)
            {
                if (_entries.ContainsKey(serial)) continue;
                var path = _makePath(serial, want.Host, want.Port, want.Open);
                _entries[serial] = new Entry(path, want.Host, want.Port, want.Open);
                added.Add(path);
            }

            void Drop(string serial)
            {
                var entry = _entries[serial];
                _entries.Remove(serial);
                _refusals.Remove(serial);
                dropped.Add((serial, entry.Path));
            }
        }
        foreach (var path in added)
        {
            path.LivenessChanged += OnPathChanged;
            path.AccessProblemChanged += OnPathAccessChanged;
        }
        foreach (var (serial, host, port) in updates)
            _records.Update(serial, r => r with { LastHost = host, Port = port });
        foreach (var (serial, path) in dropped)
        {
            path.LivenessChanged -= OnPathChanged;
            path.AccessProblemChanged -= OnPathAccessChanged;
            PathRemoved?.Invoke(this, serial);
            path.Dispose();
        }
        Publish();
    }

    private void OnPathChanged(object? sender, WifiLiveness liveness) => Publish();

    private void OnPathAccessChanged(object? sender, WifiAccessProblem? problem)
    {
        if (sender is WifiTransport t) AccessChanged(t.Serial, problem);
    }

    private static bool IsLive(WifiLiveness l) => l is WifiLiveness.Online or WifiLiveness.Degraded;

    /// <summary>A device held by another controller stays listed, marked, so it
    /// can be taken over; one that refused this PC's token or is switched off
    /// does not.</summary>
    private void Publish()
    {
        bool changed;
        lock (_lock)
        {
            var list = new List<WifiReachableDevice>();
            foreach (var (serial, entry) in _entries)
            {
                var problem = entry.Path.AccessProblem ?? _refusals.GetValueOrDefault(serial);
                if (problem != null && !problem.IsHeldElsewhere) continue;
                bool seen = _sightings.TryGetValue(serial, out var sighting);
                if (!seen && !IsLive(entry.Path.Liveness)) continue;
                // DISCOVER is the live view; without it (older firmware, no reply yet) the refusal stands.
                WifiHolder? held = null;
                if (sighting?.Control != null) held = HolderLocked(serial);
                else if (problem is { IsHeldElsewhere: true })
                    held = new WifiHolder(new byte[WifiWire.ClientIdLength], problem.HolderName ?? "");
                list.Add(new WifiReachableDevice(serial, sighting?.Name, held, entry.Open, entry.Host, entry.Port));
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Serial, b.Serial));
            changed = !list.SequenceEqual(_reachable);
            if (changed) _reachable = list;
        }
        if (changed) ReachableChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        List<WifiTransport> paths;
        WifiDiscovery? following;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            paths = _entries.Values.Select(e => e.Path).ToList();
            _entries.Clear();
            following = _following;
            _following = null;
        }
        _records.Changed -= OnRecordsChanged;
        if (following != null) following.DevicesChanged -= OnDiscovered;
        foreach (var p in paths)
        {
            p.LivenessChanged -= OnPathChanged;
            p.AccessProblemChanged -= OnPathAccessChanged;
            p.Dispose();
        }
    }
}
