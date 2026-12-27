using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport.Ble;

/// <summary>
/// Keeps one Bluetooth path (a <see cref="WifiTransport"/>) per device this PC
/// may control over Bluetooth, and listens for their advertisements, for
/// <see cref="CompositeTransport"/> to connect and for the picker to list.
///
/// Bluetooth is not touched until a device with Bluetooth control on, and a
/// token here or open mode, is known. With no adapter, one switched off, or no
/// permission, nothing runs: the operating system says when that changes.
/// Listening goes in rounds, and rests while a Bluetooth link is up. Thread
/// safe; events are raised off the lock. Port of the macOS Console's BLELinkCoordinator.
/// </summary>
public sealed class BleLinkCoordinator : IDisposable
{
    /// <summary>A device advertises several times a second; it is acted on this often.</summary>
    private static readonly TimeSpan SightingInterval = TimeSpan.FromSeconds(1);

    private readonly BleDeviceRecords _records;
    private readonly Func<string, byte[]?> _tokenFor;
    private readonly Func<string, bool> _hasToken;
    private readonly WifiClientIdentity _identity;
    private readonly Func<IBleCentral> _makeCentral;
    private readonly UdpControlTuning _tuning;
    private readonly IWifiClock _clock;
    private readonly object _lock = new();

    private sealed record Entry(WifiTransport Path, ulong Address, bool Open);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Open-mode devices nobody set up here, for this run only: a
    /// neighbour's must not keep the radio listening for good.</summary>
    private readonly Dictionary<string, BleDeviceRecord> _found = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, TimeSpan> _identifyAfter = new();
    private bool _identifying;
    private IReadOnlyList<WifiReachableDevice> _reachable = Array.Empty<WifiReachableDevice>();

    private IBleCentral? _central;
    private bool _active, _disposed;
    /// <summary>The radio should be listening; <see cref="ApplyScan"/> makes it so.</summary>
    private bool _scanWanted;
    private bool _scanning;
    private readonly object _scanGate = new();
    private IDisposable? _round;
    private int _roundId;

    /// <param name="makeCentral">Called once a device needs it; must not block.</param>
    public BleLinkCoordinator(BleDeviceRecords records, Func<string, byte[]?> tokenFor, Func<string, bool> hasToken,
        WifiClientIdentity identity, Func<IBleCentral> makeCentral, UdpControlTuning? tuning = null, IWifiClock? clock = null)
    {
        _records = records;
        _tokenFor = tokenFor;
        _hasToken = hasToken;
        _identity = identity;
        _makeCentral = makeCentral;
        _tuning = tuning ?? BleTuning.Link;
        _clock = clock ?? SystemWifiClock.Instance;
        _records.Changed += OnRecordsChanged;
    }

    /// <summary>The app's: tokens from the store, this PC's radio.</summary>
    public static BleLinkCoordinator CreateDefault(BleDeviceRecords records, WifiTokenStore tokens, WifiClientIdentity identity)
    {
        var c = new BleLinkCoordinator(records, tokens.TokenFor, tokens.HasToken, identity, () => new WinRtBleCentral());
        tokens.Changed += (_, serial) => c.TokenChanged(serial);
        return c;
    }

    /// <summary>Devices in reach over Bluetooth now, sorted by serial.</summary>
    public IReadOnlyList<WifiReachableDevice> Reachable { get { lock (_lock) return _reachable; } }
    /// <summary>Any thread, as the events below.</summary>
    public event EventHandler? ReachableChanged;
    /// <summary>A serial's path was dropped (forgotten, a new token or address) and stopped.</summary>
    public event EventHandler<string>? PathRemoved;
    /// <summary>A device with a path advertised just now: it is up, and no one is connected to it.</summary>
    public event EventHandler<string>? Sighted;

    /// <summary><see cref="BleAvailability.Unknown"/> while nothing needs Bluetooth.</summary>
    public BleAvailability Availability { get { lock (_lock) return _central?.Availability ?? BleAvailability.Unknown; } }
    public event EventHandler? AvailabilityChanged;

    public WifiTransport? PathFor(string serial)
    {
        lock (_lock) return _entries.TryGetValue(serial, out var e) ? e.Path : null;
    }

    public bool IsReachable(string serial)
    {
        lock (_lock) return _reachable.Any(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Starts from the stored records. Called once the app is up.</summary>
    public void Start() => Reconcile();

    /// <summary>Looks at the adapter again and listens now: after waking, or
    /// when the person looks at the page.</summary>
    public void Refresh()
    {
        IBleCentral? central;
        lock (_lock) central = _central;
        if (central == null) return;
        central.Refresh();
        Rescan();
    }

    private void OnRecordsChanged(object? sender, EventArgs e) => Reconcile();

    /// <summary>The device accepts only the new token, so its path starts over.</summary>
    public void TokenChanged(string serial) => Reconcile(replace: serial);

    private bool MayControl(BleDeviceRecord r) => r.ControlOn && (r.OpenMode || _hasToken(r.Serial));

    private void Reconcile(string? replace = null)
    {
        var dropped = new List<(string Serial, WifiTransport Path)>();
        IBleCentral? made = null, retired = null;
        bool added = false;
        // Read before the lock: both ask other stores.
        var stored = _records.All.Where(MayControl).ToList();
        lock (_lock)
        {
            if (_disposed) return;
            _active = stored.Count > 0;
            if (_active && _central == null) made = _central = _makeCentral();
            if (!_active && _central != null) { retired = _central; _central = null; }
            var wanted = new Dictionary<string, BleDeviceRecord>(StringComparer.OrdinalIgnoreCase);
            if (_active)
                foreach (var r in stored.Concat(_found.Values.Where(f => stored.All(s => s.Serial != f.Serial))))
                    if (r.AddressValue != null) wanted[r.Serial] = r;

            foreach (var (serial, entry) in _entries.ToList())
            {
                bool keep = wanted.TryGetValue(serial, out var r) && r.AddressValue == entry.Address
                    && (r.OpenMode && !_hasToken(serial)) == entry.Open
                    && !string.Equals(serial, replace, StringComparison.OrdinalIgnoreCase);
                if (keep) continue;
                _entries.Remove(serial);
                dropped.Add((serial, entry.Path));
            }
            foreach (var (serial, r) in wanted)
            {
                if (_entries.ContainsKey(serial)) continue;
                bool open = r.OpenMode && !_hasToken(serial);
                ulong address = r.AddressValue!.Value;
                var path = WifiTransport.OverBluetooth(serial, () => new BleCarrier(() => Connection(address)),
                    open ? _ => new byte[WifiWire.TokenLength] : _tokenFor, _identity, _tuning, _clock);
                path.LivenessChanged += OnPathChanged;
                path.AccessProblemChanged += OnPathAccessChanged;
                _entries[serial] = new Entry(path, address, open);
                added = true;
            }
        }
        foreach (var (serial, path) in dropped)
        {
            path.LivenessChanged -= OnPathChanged;
            path.AccessProblemChanged -= OnPathAccessChanged;
            PathRemoved?.Invoke(this, serial);
            path.Dispose();
        }
        if (retired != null) Retire(retired);
        if (made != null)
        {
            made.AvailabilityChanged += OnAvailability;
            made.Sighted += OnAdvertisement;
            made.Refresh();
        }
        if (made != null || retired != null) AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        if (added) Rescan();
        else UpdateRounds();
        Publish();
    }

    private void Retire(IBleCentral central)
    {
        central.AvailabilityChanged -= OnAvailability;
        central.Sighted -= OnAdvertisement;
        lock (_scanGate) _scanning = false;
        central.Dispose();
    }

    private IBleConnection Connection(ulong address)
    {
        IBleCentral? central;
        lock (_lock) central = _central;
        return central?.Connection(address) ?? throw new InvalidOperationException("Bluetooth is not in use.");
    }

    // ── Listening ──

    private void OnAvailability(object? sender, EventArgs e)
    {
        var now = Availability;
        LinkLog.Write($"bluetooth: this PC's adapter: {now}");
        if (now != BleAvailability.On) lock (_lock) _seen.Clear();
        UpdateRounds();
        Publish();
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Starts the rounds when they can run, stops them when not.</summary>
    private void UpdateRounds()
    {
        bool start;
        lock (_lock)
        {
            bool can = !_disposed && _active && _central?.Availability == BleAvailability.On;
            start = can && _round == null;
            if (!can) EndRoundsLocked();
        }
        if (start) Rescan();
        else ApplyScan();
    }

    private void EndRoundsLocked()
    {
        _round?.Dispose();
        _round = null;
        _roundId++;
        _scanWanted = false;
    }

    /// <summary>A round starts now, whatever the last one was doing.</summary>
    private void Rescan()
    {
        lock (_lock)
        {
            EndRoundsLocked();
            if (!_disposed && _active && _central?.Availability == BleAvailability.On) ScheduleRoundLocked(listen: true);
        }
        ApplyScan();
        Publish();
    }

    private void ScheduleRoundLocked(bool listen)
    {
        // A device is not looked for while a link is up: listening takes air
        // time from it, and its device does not advertise.
        if (listen && _entries.Values.Any(e => e.Path.Link.Engine.HasCarrier)) listen = false;
        _scanWanted = listen;
        int id = ++_roundId;
        _round = _clock.Schedule(listen ? BleTuning.ScanOn : BleTuning.ScanOff, () =>
        {
            lock (_lock)
            {
                if (id != _roundId || _round == null) return;
                ScheduleRoundLocked(!_scanWanted);
            }
            ApplyScan();
            Publish();
        });
    }

    private void ApplyScan()
    {
        lock (_scanGate)
        {
            IBleCentral? central;
            bool want;
            lock (_lock)
            {
                central = _central;
                want = _scanWanted;
            }
            if (central == null || want == _scanning) return;
            _scanning = want;
            if (want) central.StartScan();
            else central.StopScan();
        }
    }

    private void OnAdvertisement(object? sender, ulong address)
    {
        var record = _records.RecordAt(address);
        lock (_lock)
        {
            if (_disposed || !_active) return;
            record ??= _found.Values.FirstOrDefault(f => f.AddressValue == address);
            if (record != null)
            {
                if (_seen.TryGetValue(record.Serial, out var last) && _clock.Now - last < SightingInterval) return;
                _seen[record.Serial] = _clock.Now;
            }
        }
        if (record == null)
        {
            Identify(address);
            return;
        }
        // An advertising device has Bluetooth control on, whoever switched it.
        if (!record.ControlOn) _records.Save(record with { ControlOn = true });
        Publish();
        if (PathFor(record.Serial) != null) Sighted?.Invoke(this, record.Serial);
    }

    /// <summary>An advertiser at an address no record has: a device never read
    /// over USB here, or one whose address changed. DISCOVER says who it is,
    /// with no token; one device at a time.</summary>
    private void Identify(ulong address)
    {
        lock (_lock)
        {
            if (_identifying || _identifyAfter.TryGetValue(address, out var after) && _clock.Now < after) return;
            if (_entries.Values.Any(e => e.Path.Link.Engine.HasCarrier)) return;
            _identifying = true;
            _identifyAfter[address] = _clock.Now + BleTuning.IdentifyRetry;
        }
        _ = Task.Run(() =>
        {
            try { IdentifyNow(address); }
            catch (Exception ex) { LinkLog.Write($"bluetooth: identifying a device threw {ex.GetType().Name}"); }
            finally { lock (_lock) _identifying = false; }
        });
    }

    private void IdentifyNow(ulong address)
    {
        using var link = new UdpControlLink(() => new BleCarrier(() => Connection(address)), token: null, identity: null, _tuning, _clock);
        link.Start();
        if (link.RoundTrip(WifiPacketType.Discover).Reply is not { Status: 0, Payload: var p }
            || WifiIdentityField.SerialFromDiscoverPayload(p) is not { } serial) return;
        int end = Array.IndexOf(p, (byte)0, 16, 32);
        var found = new BleDeviceRecord
        {
            Serial = serial, Address = BleDeviceRecord.Format(address), ControlOn = true,
            Name = Encoding.UTF8.GetString(p, 16, (end < 0 ? 48 : end) - 16),
            OpenMode = WifiIdentityField.ControlFromDiscoverPayload(p)?.OpenMode == true,
        };
        if (_records.RecordFor(serial) != null || _hasToken(serial)) _records.Save(found);
        else
        {
            // Someone else's: never asked again in this run, and usable only in open mode.
            lock (_lock)
            {
                _identifyAfter[address] = TimeSpan.MaxValue;
                if (found.OpenMode) _found[serial] = found;
            }
            if (found.OpenMode) Reconcile();
        }
    }

    // ── The list ──

    private void OnPathChanged(object? sender, WifiLiveness liveness)
    {
        // Dropped: look for it at once. Up: stop looking.
        if (liveness == WifiLiveness.Offline || liveness == WifiLiveness.Online) Rescan();
        else Publish();
    }

    private void OnPathAccessChanged(object? sender, WifiAccessProblem? problem) => Publish();

    /// <summary>A device another controller holds stays listed, marked, so it
    /// can be taken over; one that refused this PC's token does not.</summary>
    private void Publish()
    {
        bool changed;
        lock (_lock)
        {
            var list = new List<WifiReachableDevice>();
            foreach (var (serial, entry) in _entries)
            {
                var problem = entry.Path.AccessProblem;
                if (problem != null && !problem.IsHeldElsewhere) continue;
                bool live = entry.Path.Liveness is WifiLiveness.Online or WifiLiveness.Degraded;
                if (!live && !(_seen.TryGetValue(serial, out var at) && _clock.Now - at < BleTuning.SightingFreshness)) continue;
                var name = (_records.RecordFor(serial) ?? _found.GetValueOrDefault(serial))?.Name;
                list.Add(new WifiReachableDevice(serial, string.IsNullOrWhiteSpace(name) ? null : name,
                    problem == null ? null : new WifiHolder(new byte[WifiWire.ClientIdLength], problem.HolderName ?? ""),
                    entry.Open, "", 0));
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
        IBleCentral? central;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            EndRoundsLocked();
            paths = _entries.Values.Select(e => e.Path).ToList();
            _entries.Clear();
            central = _central;
            _central = null;
        }
        _records.Changed -= OnRecordsChanged;
        foreach (var p in paths)
        {
            p.LivenessChanged -= OnPathChanged;
            p.AccessProblemChanged -= OnPathAccessChanged;
            p.Dispose();
        }
        if (central != null) Retire(central);
    }
}
