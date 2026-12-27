using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport;

/// <summary>A hub found by discovery or typed in by the user.</summary>
public sealed record LinkHubRecord(
    string Id,
    string Name,
    LinkHubKind Kind,
    LinkAuthMode Auth,
    int DeviceCount,
    IReadOnlyList<string> Serials,
    LinkEndpoint Endpoint,
    bool IsManual = false)
{
    /// <summary>"host:port" for display.</summary>
    public string DisplayAddress => LinkHubAddress.Display(Endpoint.Address?.ToString() ?? Endpoint.Host, Endpoint.Port);
}

/// <summary>
/// The one transport <see cref="DspDevice"/> sits on: the boards plugged into
/// this PC and the devices other hubs share, as one list. Selecting a device
/// routes to whichever transport owns it, and the connection, selection,
/// error and notification streams follow the active one, so the view model
/// never learns whether its device is local or remote. A switch between
/// transports looks to the facade like a disconnect then a connect, which is
/// the order it has always handled. Port of the macOS Console's
/// CompositeTransport (plan L1 item 2, the "DeviceManager").
/// </summary>
public sealed partial class CompositeTransport : IDspTransport
{
    private readonly IDspTransport _local;
    private readonly LinkTokenStore _tokens;
    private readonly Func<string, LinkHubRecord, NetworkTransport> _makeRemote;
    private readonly object _lock = new();

    private readonly Dictionary<string, NetworkTransport> _remotes = new();
    private IReadOnlyList<LinkHubRecord> _hubs = Array.Empty<LinkHubRecord>();
    private IDspTransport _active;
    private IReadOnlyList<DSPiDeviceInfo> _devices = Array.Empty<DSPiDeviceInfo>();
    private IReadOnlyDictionary<string, IReadOnlyList<DSPiDeviceInfo>> _routes = new Dictionary<string, IReadOnlyList<DSPiDeviceInfo>>();
    private bool _connected;
    private ulong _generation;
    private IDspTransport? _lockedTransport;

    /// <summary>True while the active hub device or wireless board was chosen
    /// automatically (no board here); a board that appears on USB then takes over.</summary>
    private bool _remoteWasAutoSelected;

    /// <summary>A switch to a remote that has not connected yet, and where it
    /// came from. The view model is attached to the remote at once, so
    /// cancelling its PIN prompt would otherwise leave it on a device nothing
    /// can reach. Cleared once the remote connects or anything else is picked.</summary>
    private (NetworkTransport To, IDspTransport Previous, bool PreviousAutoSelected)? _pendingSwitch;

    /// <summary>Hubs that gave up pairing while picked automatically: not
    /// picked automatically again (the user can still choose them).</summary>
    private readonly HashSet<string> _declinedAutoSelect = new(StringComparer.OrdinalIgnoreCase);
    private bool _autoSelecting;

    /// <summary>How long a hub must stay off the browse list with its session
    /// down before its transport is dropped: rides out a missed announcement
    /// and the first rungs of the reconnect ladder.</summary>
    public TimeSpan PruneGrace { get; init; } = TimeSpan.FromSeconds(10);
    private readonly Dictionary<string, DateTime> _pruneSince = new();
    private int _pruneCheckBooked;

    /// <summary>Asked when a hub needs a PIN (see <see cref="NetworkTransport.PairingPrompt"/>).</summary>
    public Func<LinkPairingRequest, Task<string?>>? PairingPrompt { get; set; }

    /// <summary>A hub's connection failed: discovery may re-resolve it.</summary>
    public event EventHandler<string>? HubUnreachable;

    /// <param name="local">The USB transport.</param>
    /// <param name="makeRemote">Builds the transport for a hub (tests pass one
    /// over a fake hub).</param>
    public CompositeTransport(IDspTransport local, LinkTokenStore tokens, Func<string, LinkHubRecord, NetworkTransport> makeRemote)
    {
        _local = local;
        _tokens = tokens;
        _makeRemote = makeRemote;
        _active = local;
        Subscribe(local);
        local.AvailableDevicesChanged += (_, _) => Recompute();
        local.Connected += (_, _) => LocalOpened();
        local.SelectedDeviceChanged += (_, _) => { if (local.SelectedDevice == null) Recompute(); };
        // The end of the wait for a board gives the automatic pick its chance.
        if (local.Expected is { } expected) expected.AwaitedChanged += (_, _) => Recompute();
    }

    /// <summary>True while the device being driven is on another hub (not this
    /// PC's own Wi-Fi: see <see cref="IsWifiActive"/>).</summary>
    public bool IsRemoteActive { get { lock (_lock) return _active is NetworkTransport; } }

    /// <summary>The hubs currently known, as last given to <see cref="UpdateHubs"/>.</summary>
    public IReadOnlyList<LinkHubRecord> Hubs { get { lock (_lock) return _hubs; } }

    // ── Hubs ──

    /// <summary>
    /// Discovery's current view of the network. Devices a hub's TXT record
    /// lists appear before any connection. A hub with a transport already is
    /// told its address (one back on a new lease is dialled there); one that
    /// has gone takes its unconnected transport with it after the grace.
    /// </summary>
    public void UpdateHubs(IReadOnlyList<LinkHubRecord> hubs)
    {
        List<(NetworkTransport, LinkHubRecord, bool)> seen = new();
        lock (_lock)
        {
            var previous = _hubs.Select(h => h.Id).ToHashSet();
            _hubs = hubs;
            foreach (var hub in hubs)
                if (_remotes.TryGetValue(hub.Id, out var remote))
                    seen.Add((remote, hub, !previous.Contains(hub.Id)));
        }
        foreach (var (remote, hub, reappeared) in seen) remote.HubSeen(hub.Endpoint, reappeared, hub.Name);
        Prune();
        Recompute();
    }

    private NetworkTransport RemoteFor(LinkHubRecord hub)
    {
        NetworkTransport transport;
        lock (_lock)
        {
            if (_remotes.TryGetValue(hub.Id, out var existing)) return existing;
            transport = _makeRemote(hub.Id, hub);
            transport.PairingPrompt = PairingPrompt;
            var made = transport;
            // A hub picked on its own never interrupts with a PIN prompt.
            transport.MayPromptForPairing = () => { lock (_lock) return !(_remoteWasAutoSelected && _active == made); };
            _remotes[hub.Id] = transport;
        }
        var id = hub.Id;
        transport.AvailableDevicesChanged += (_, _) => Recompute();
        transport.PairingCancelled += (_, _) => PairingCancelled(transport);
        transport.ConnectionFailed += (_, _) =>
        {
            HubUnreachable?.Invoke(this, id);
            Prune();
            Recompute();
        };
        transport.Connect(hub.Endpoint);
        return transport;
    }

    /// <summary>Drops every transport whose hub has been off the list with no
    /// session up for the grace period; if it was driving the view model, the
    /// local transport takes over.</summary>
    private void Prune()
    {
        var now = DateTime.UtcNow;
        List<NetworkTransport> gone = new();
        bool waiting;
        bool fallBack = false;
        lock (_lock)
        {
            var listed = _hubs.Select(h => h.Id).ToHashSet();
            foreach (var (id, remote) in _remotes.ToList())
            {
                if (listed.Contains(id) || !remote.IsSessionDown)
                {
                    _pruneSince.Remove(id);
                    continue;
                }
                var since = _pruneSince.TryGetValue(id, out var s) ? s : now;
                _pruneSince[id] = since;
                if (now - since < PruneGrace) continue;
                _pruneSince.Remove(id);
                _remotes.Remove(id);
                gone.Add(remote);
                if (_active == remote) fallBack = true;
            }
            waiting = _pruneSince.Count > 0;
        }
        if (fallBack)
        {
            lock (_lock) _remoteWasAutoSelected = false;
            Attach(_local);
        }
        foreach (var remote in gone) remote.Dispose();
        if (waiting && Interlocked.Exchange(ref _pruneCheckBooked, 1) == 0)
        {
            // Nothing else is sure to call Prune once the grace runs out.
            _ = Task.Delay(PruneGrace + TimeSpan.FromMilliseconds(50)).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _pruneCheckBooked, 0);
                Prune();
                Recompute();
            }, TaskScheduler.Default);
        }
    }

    // ── The list ──

    private void Recompute()
    {
        List<DSPiDeviceInfo> merged;
        IReadOnlyList<LinkHubRecord> hubs;
        bool changed;
        lock (_lock)
        {
            merged = _local.AvailableDevices.ToList();
            var local = merged.Select(d => d.Serial).ToHashSet();
            var seen = new HashSet<string>(local);
            // Every route a device away from USB can be reached by: this PC's
            // Wi-Fi, then every hub, in list order. A board plugged in here
            // has no other routes worth offering (USB wins).
            var routes = new Dictionary<string, List<DSPiDeviceInfo>>();
            void Add(DSPiDeviceInfo d)
            {
                if (seen.Add(d.Serial)) merged.Add(d);
                if (d.Kind == DeviceLinkKind.Usb || local.Contains(d.Serial)) return;
                if (!routes.TryGetValue(d.Serial, out var list)) routes[d.Serial] = list = new();
                if (!list.Any(r => r.Kind == d.Kind && r.HubId == d.HubId)) list.Add(d);
            }

            foreach (var w in WifiEntriesLocked(local)) Add(w);

            var listed = new HashSet<string>();
            foreach (var hub in _hubs)
            {
                if (_remotes.TryGetValue(hub.Id, out var t) && t.AvailableDevices.Count > 0)
                {
                    foreach (var d in t.AvailableDevices) Add(d);
                    listed.Add(hub.Id);
                }
                else
                {
                    // Not connected yet: what its TXT record advertises.
                    foreach (var serial in hub.Serials)
                        Add(new DSPiDeviceInfo(serial, $"dspilink://{hub.Id}/{NetworkTransport.PlaceholderHandle}")
                        {
                            Kind = DeviceLinkKind.Remote,
                            HubId = hub.Id,
                            HubName = hub.Name,
                        });
                }
            }
            // A session that is up lists its devices whether or not discovery
            // shows the hub right now.
            foreach (var (id, t) in _remotes.OrderBy(r => r.Key))
                if (!listed.Contains(id))
                    foreach (var d in t.AvailableDevices) Add(d);
            // Each device's default route is its best ranked (stable: hub order
            // survives within a rank).
            foreach (var serial in routes.Keys.ToList())
            {
                var ranked = routes[serial].Select((d, i) => (d, i)).OrderBy(x => RouteRank(x.d)).ThenBy(x => x.i).Select(x => x.d).ToList();
                routes[serial] = ranked;
                int at = merged.FindIndex(d => d.Serial == serial);
                if (at >= 0) merged[at] = ranked[0];
            }
            // The device being driven over this PC's own link is listed by that route.
            if (_active is WifiTransport activeWifi)
            {
                int at = merged.FindIndex(d => d.Serial == activeWifi.Serial);
                if (at >= 0 && merged[at].Kind != DeviceLinkKind.Usb
                    && routes.GetValueOrDefault(activeWifi.Serial)?.FirstOrDefault(r => r.Kind != DeviceLinkKind.Remote) is { } wifiRoute)
                    merged[at] = wifiRoute;
            }
            // The device being driven stays listed while its hub is unreachable.
            if (_active is NetworkTransport && _active.SelectedDevice is { } selected)
            {
                Add(selected);
                // One device on several hubs is listed once, by the route in
                // use, so the picker shows the hub actually being driven.
                // That holds over a Wi-Fi route ranked first, too.
                int at = merged.FindIndex(d => d.Serial == selected.Serial);
                if (at >= 0 && merged[at].Kind != DeviceLinkKind.Usb
                    && routes.GetValueOrDefault(selected.Serial)?.FirstOrDefault(r => r.Kind == DeviceLinkKind.Remote && r.HubId == selected.HubId) is { } inUse)
                    merged[at] = inUse;
            }

            // The view model rebuilds the picker on every change: only a real one.
            changed = !_devices.SequenceEqual(merged);
            _devices = merged;
            _routes = routes.ToDictionary(p => p.Key, p => (IReadOnlyList<DSPiDeviceInfo>)p.Value.ToArray());
            hubs = _hubs;
        }
        if (changed) AvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        AutoSelectRemoteIfIdle(merged, hubs);
    }

    /// <summary>With no board here, a lone shared device is picked on its own,
    /// but only on a hub that won't stop to ask for a PIN: a pairing prompt
    /// nobody asked for at launch is worse than a click.</summary>
    private void AutoSelectRemoteIfIdle(List<DSPiDeviceInfo> merged, IReadOnlyList<LinkHubRecord> hubs)
    {
        DSPiDeviceInfo? candidate;
        lock (_lock)
        {
            if (_autoSelecting || _active != _local) return;
            // A board lost over Wi-Fi is being tried again, or one is expected
            // back on USB: not idle.
            if (_wifiRetry != null || _local.Expected?.Awaited != null) return;
            if (_local.AvailableDevices.Count > 0 || _local.SelectedDevice != null) return;
            // This PC's own wireless devices count as local, as on the Mac.
            if (_active is WifiTransport || merged.Any(d => d.Kind is DeviceLinkKind.Wifi or DeviceLinkKind.Bluetooth)) return;
            candidate = merged.FirstOrDefault(d =>
                d.Kind == DeviceLinkKind.Remote && !_declinedAutoSelect.Contains(d.HubId!)
                && hubs.FirstOrDefault(h => h.Id == d.HubId) is { } hub
                && (hub.Auth == LinkAuthMode.None || _tokens.Token(hub.Id) != null));
            if (candidate == null) return;
            _autoSelecting = true;
        }
        try
        {
            Select(candidate);
            lock (_lock) _remoteWasAutoSelected = _active != _local;
        }
        finally
        {
            lock (_lock) _autoSelecting = false;
        }
    }

    /// <summary>A board opened here takes over from a device picked on its own,
    /// and from a Wi-Fi board that is out of reach (nothing is lost by it).</summary>
    private void LocalOpened()
    {
        WifiTransport? leaving;
        lock (_lock)
        {
            leaving = _active as WifiTransport;
            bool unreachable = leaving != null && !_connected && !_pickingWifi;
            if (_active == _local || !(_remoteWasAutoSelected || unreachable)) return;
            _remoteWasAutoSelected = false;
        }
        Attach(_local);
        leaving?.Bye();
    }

    // ── Switching ──

    private void Subscribe(IDspTransport t)
    {
        t.Connected += OnConnected;
        t.Disconnected += OnDisconnected;
        t.ErrorMessageChanged += OnError;
        t.SelectedDeviceChanged += OnSelected;
        t.NotificationReceived += OnNotification;
        if (t is WifiTransport w) SubscribeWifi(w);
    }

    /// <summary>Subscribes once per transport: the handlers filter on the active one.</summary>
    private void EnsureSubscribed(IDspTransport t)
    {
        bool subscribe;
        lock (_lock) subscribe = t != _local && _subscribed.Add(t);
        if (subscribe) Subscribe(t);
    }

    private bool IsActive(object? sender)
    {
        lock (_lock) return ReferenceEquals(sender, _active);
    }

    private void OnConnected(object? sender, DSPiDeviceInfo device)
    {
        if (ReferenceEquals(sender, _local) && LocalConnected(device)) return;
        if (!IsActive(sender)) return;
        // A Wi-Fi device as the list shows it (its advertised name).
        if (sender is WifiTransport && SelectedDevice is { } entry) device = entry;
        lock (_lock)
            if (_pendingSwitch is { } pending && ReferenceEquals(pending.To, sender)) _pendingSwitch = null;
        SetConnected(true, device, (IDspTransport)sender!);
        if (sender is WifiTransport) ForgetHolder(device.Serial);
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        if (!IsActive(sender)) return;
        if (sender is WifiTransport w)
        {
            bool moving;
            lock (_lock) moving = _handover == w;
            if (moving)
            {
                // The move decides what is next, but until then nothing can be
                // sent: shown, so that no change is made and lost unseen.
                SetConnected(false, null, w);
                return;
            }
            if (TakeOver(w)) return;
            NoteWifiLost(w);
        }
        SetConnected(false, null, (IDspTransport)sender!);
        if (sender is WifiTransport lost) ReturnToOpenUsb(lost);
    }

    /// <summary>The wireless link in use is gone for good or for now: a board
    /// open on USB takes its place, unless one that is restarting is waited
    /// for. Port of the Mac's dropWiFi. True when it did.</summary>
    private bool ReturnToOpenUsb(WifiTransport lost)
    {
        if (!_local.IsConnected || _local.Expected?.Awaited != null) return false;
        var problem = lost.AccessProblem;
        LocalOpened();
        if (IsActive(lost)) return false;
        // Its status is no longer the active link's, so it is kept here.
        if (problem is { IsHeldElsewhere: false }) NoteAccessProblem(lost.Serial, problem);
        return true;
    }

    private void OnError(object? sender, EventArgs e)
    {
        if (IsActive(sender)) ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSelected(object? sender, EventArgs e)
    {
        if (IsActive(sender)) SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnNotification(object? sender, LinkNotification n)
    {
        if (IsActive(sender)) NotificationReceived?.Invoke(this, n);
    }

    /// <summary>Raises Connected / Disconnected on a real change only, so the
    /// facade sees exactly one of each per connection.</summary>
    /// <summary>Held while a connection change is decided and raised, so
    /// changes from different threads reach the facade in order.</summary>
    private readonly object _connectedRaise = new();

    /// <param name="of">Whose connection it is: nothing changes if another
    /// transport has become the active one meanwhile.</param>
    private void SetConnected(bool value, DSPiDeviceInfo? device, IDspTransport of)
    {
        lock (_connectedRaise)
        {
            bool own;
            lock (_lock)
            {
                if (_connected == value || _active != of) return;
                _connected = value;
                if (value)
                {
                    _generation++;
                    _wifiError = null;
                }
                own = value && _active is not NetworkTransport;
            }
            if (value) Connected?.Invoke(this, device!);
            else Disconnected?.Invoke(this, EventArgs.Empty);
            if (own) NoteLastAttached(device!.Serial);
        }
    }

    /// <summary>Points everything at <paramref name="transport"/>: the old
    /// connection ends for the facade, and the new one begins if it is up.
    /// With <paramref name="unless"/>, an automatic pick, dropped if that holds
    /// at the moment of the switch.</summary>
    private void Attach(IDspTransport transport, Func<bool>? unless = null)
    {
        lock (_lock)
        {
            if (_active == transport) return;
            // A remote pruned meanwhile, or a Wi-Fi path dropped, is not attached.
            if (transport != _local && !(transport is NetworkTransport n && _remotes.ContainsValue(n))
                && !(transport is WifiTransport w && PathLocked(w.Serial, w.Kind) == w)) return;
            if (unless != null)
            {
                if (unless()) return;
                // The device a person picked, found again on the other link, stays their pick.
                if (!(_active is WifiTransport before && transport is WifiTransport after
                      && string.Equals(before.Serial, after.Serial, StringComparison.OrdinalIgnoreCase)))
                    _remoteWasAutoSelected = true;
            }
            _active = transport;
        }
        LinkLog.Write($"devices: now driving {transport switch
        {
            NetworkTransport n2 => $"a device on {n2.HubName}",
            WifiTransport own => $"a board over {LinkName(own.Kind)}",
            _ => "a board on USB",
        }}");
        EnsureSubscribed(transport);
        SetConnected(false, null, transport);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
        if (transport.IsConnected && transport.SelectedDevice is { } device)
        {
            // A Wi-Fi device as the list shows it (its advertised name).
            SetConnected(true, transport is WifiTransport ? SelectedDevice ?? device : device, transport);
            if (transport is WifiTransport) ForgetHolder(device.Serial);
        }
        Recompute();
    }

    private readonly HashSet<IDspTransport> _subscribed = new(ReferenceEqualityComparer.Instance);

    // ── IDspTransport ──

    private IDspTransport Active { get { lock (_lock) return _active; } }

    public ushort Session => Active.Session;
    public ulong Generation { get { lock (_lock) return _generation; } }
    public bool IsConnected { get { lock (_lock) return _connected; } }
    public string? ErrorMessage
    {
        get
        {
            IDspTransport active;
            lock (_lock)
            {
                if (!_connected && _wifiError != null && (_active == _local || _active is WifiTransport)) return _wifiError;
                active = _active;
            }
            return active.ErrorMessage;
        }
    }

    /// <summary>Over Wi-Fi, the list's entry (its advertised name).</summary>
    public DSPiDeviceInfo? SelectedDevice
    {
        get
        {
            lock (_lock)
                if (_active is WifiTransport w) return WifiEntryLocked(w.Serial, inUse: true);
            return Active.SelectedDevice;
        }
    }
    public IReadOnlyList<DSPiDeviceInfo> AvailableDevices { get { lock (_lock) return _devices; } }
    public DSPiConsole.Usb.Protocol.VendorProtocolState Protocol => Active.Protocol;
    public DSPiConsole.Usb.Protocol.VendorProtocolInfo? ProtocolInfo => Active.ProtocolInfo;

    /// <summary>
    /// The hubs a listed device can be reached through, one entry each, when
    /// there is more than one (the same board on a computer's USB and a
    /// bridge's UART, say); empty otherwise. <see cref="AvailableDevices"/>
    /// lists such a device once (spec 3.1); the picker offers these as a
    /// submenu, and selecting one drives the device through that hub.
    /// </summary>
    public IReadOnlyList<DSPiDeviceInfo> RoutesFor(string serial)
    {
        lock (_lock)
            return _routes.TryGetValue(serial, out var list) && list.Count > 1 ? list : Array.Empty<DSPiDeviceInfo>();
    }

    public event EventHandler<DSPiDeviceInfo>? Connected;
    public event EventHandler? Disconnected;
    public event EventHandler? AvailableDevicesChanged;
    public event EventHandler? ErrorMessageChanged;
    public event EventHandler? SelectedDeviceChanged;
    public event EventHandler<LinkNotification>? NotificationReceived;

    public void Start() => _local.Start();

    public void Stop()
    {
        ReleaseWifiForQuit();
        _local.Stop();
        List<NetworkTransport> remotes;
        lock (_lock) remotes = _remotes.Values.ToList();
        foreach (var r in remotes) r.Disconnect();
    }

    /// <summary>The user's choice: a remote picked here stays when a board appears.</summary>
    public void SelectDevice(DSPiDeviceInfo device)
    {
        lock (_lock) _remoteWasAutoSelected = false;
        NotePick();
        Select(device);
    }

    private void Select(DSPiDeviceInfo device)
    {
        if (device.Kind is DeviceLinkKind.Wifi or DeviceLinkKind.Bluetooth)
        {
            SelectWifi(device.Serial, take: false);
            return;
        }
        // Leaving this PC's own wireless link: BYE once the switch is made.
        var leaving = ActiveWifi;
        try { SelectOther(device); }
        finally
        {
            if (leaving != null && ActiveWifi != leaving) leaving.Bye();
        }
    }

    private void SelectOther(DSPiDeviceInfo device)
    {
        if (device.Kind != DeviceLinkKind.Remote || device.HubId == null)
        {
            lock (_lock) _pendingSwitch = null;
            Attach(_local);
            _local.SelectDevice(device);
            return;
        }
        NetworkTransport? transport;
        LinkHubRecord? hub;
        lock (_lock)
        {
            _remotes.TryGetValue(device.HubId, out transport);
            hub = _hubs.FirstOrDefault(h => h.Id == device.HubId);
        }
        if (transport == null)
        {
            if (hub == null) return; // gone from the network: nothing to dial
            transport = RemoteFor(hub);
        }
        transport.Bind(device.Serial);
        lock (_lock)
            _pendingSwitch = transport.IsConnected || _active == transport
                ? null
                : (transport, _active, _remoteWasAutoSelected);
        Attach(transport);
    }

    /// <summary>
    /// The user cancelled pairing with a hub. If the view model is on it, go
    /// back to the device it was on before, when that is still reachable, or
    /// else to the local transport (which may have no device: then nothing is
    /// selected, as before the remote was picked).
    /// </summary>
    private void PairingCancelled(NetworkTransport transport)
    {
        IDspTransport back = _local;
        bool backAuto = false;
        lock (_lock)
        {
            if (_active != transport) return;
            if (_remoteWasAutoSelected) _declinedAutoSelect.Add(transport.HubId);
            if (_pendingSwitch is { } pending && pending.To == transport
                && (pending.Previous == _local || pending.Previous is NetworkTransport p && _remotes.ContainsValue(p)))
            {
                back = pending.Previous;
                backAuto = pending.PreviousAutoSelected;
            }
            _pendingSwitch = null;
            _remoteWasAutoSelected = backAuto;
        }
        LinkLog.Write($"devices: pairing with {transport.HubName} cancelled, going back");
        Attach(back);
    }

    /// <summary>
    /// Opens a session to a hub without choosing one of its devices (the Pair
    /// button in Settings › Networking): a hub that asks for a PIN asks now,
    /// and once paired its devices are listed from the session rather than
    /// from its announcement. The device being driven doesn't change.
    /// </summary>
    public void OpenHub(LinkHubRecord hub)
    {
        NetworkTransport? existing;
        lock (_lock) _remotes.TryGetValue(hub.Id, out existing);
        if (existing == null) RemoteFor(hub);
        else if (existing.IsSessionDown) existing.Connect(hub.Endpoint);
    }

    public void Reconnect() => Active.Reconnect();
    public void Disconnect() => Active.Disconnect();
    public void MarkDisconnected()
    {
        lock (_lock) if (_handover != null) return;   // being moved to its other link
        Active.MarkDisconnected();
    }

    /// <summary>The computer is about to sleep: the USB board in use is waited for after it wakes.</summary>
    public void SystemSuspending() => _local.Expected?.ExpectThroughSleep(_local.SelectedDevice?.Serial);
    public void SystemResumed()
    {
        _local.Expected?.Woke(_local.SelectedDevice?.Serial);
        BluetoothLinks?.Refresh();
    }

    // A request the old link gave up on when the device moved to another one
    // goes once more, there.

    public LinkStatus ControlOut(byte request, ushort value, ushort index, ReadOnlySpan<byte> data) =>
        Write(request, value, index, data, wait: false);

    public LinkStatus ControlOutAndWait(byte request, ushort value, ushort index, ReadOnlySpan<byte> data) =>
        Write(request, value, index, data, wait: true);

    private sealed class WriteOrder
    {
        public long Newest;
        public readonly SortedSet<long> UnderWay = new();
    }

    /// <summary>Numbers the writes to each address.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(byte Request, ushort Value, ushort Index), WriteOrder> _writes = new();

    private LinkStatus Write(byte request, ushort value, ushort index, ReadOnlySpan<byte> data, bool wait)
    {
        var order = _writes.GetOrAdd((request, value, index), _ => new WriteOrder());
        long mine;
        lock (order) order.UnderWay.Add(mine = ++order.Newest);
        try
        {
            var (t, moves) = ActiveAndMoves;
            var status = Send(t, data);
            if (status != LinkStatus.NoDevice || !MovedSince(moves)) return status;
            // A move fails every waiting write at once, so they come here in any
            // order. A newer value replaces an older one; what is not a plain
            // value goes again in the order it was made. A write made from now
            // on waits for this resend, so nothing old can land after it.
            bool replaceable = LinkCommandIds.CoalescesRepeats(LinkDirection.Set, VendorGate.CommandId(request, index), data.Length);
            lock (order)
            {
                if (replaceable && order.Newest != mine) return LinkStatus.Ok;
                while (order.UnderWay.Min != mine) Monitor.Wait(order);
                return Send(Active, data);
            }
        }
        finally
        {
            lock (order)
            {
                order.UnderWay.Remove(mine);
                Monitor.PulseAll(order);
            }
        }

        LinkStatus Send(IDspTransport to, ReadOnlySpan<byte> d) =>
            wait ? to.ControlOutAndWait(request, value, index, d) : to.ControlOut(request, value, index, d);
    }

    public LinkStatus ControlIn(byte request, ushort value, ushort index, int length, out byte[] data)
    {
        var (t, moves) = ActiveAndMoves;
        var status = t.ControlIn(request, value, index, length, out data);
        return status == LinkStatus.NoDevice && MovedSince(moves) ? Active.ControlIn(request, value, index, length, out data) : status;
    }

    public T Exclusive<T>(Func<T> body) => Active.Exclusive(body);

    public byte[]? ReadBulkParams()
    {
        var (t, moves) = ActiveAndMoves;
        return t.ReadBulkParams() ?? (MovedSince(moves) ? Active.ReadBulkParams() : null);
    }
    public byte[]? LegacyPlatformReply => Active.LegacyPlatformReply;
    /// <summary>Only to this PC's own USB board: a remote or Wi-Fi one is never sent to its bootloader (N6).</summary>
    public LinkStatus EnterLegacyBootloader()
    {
        lock (_lock)
            if (_active != _local) return LinkStatus.Unsupported;
        return _local.EnterLegacyBootloader();
    }

    /// <summary>The lock is released where it was granted, even if the device
    /// was switched mid-flow.</summary>
    public bool AcquireDeviceLock(string reason, TimeSpan timeout)
    {
        var t = Active;
        bool granted = t.AcquireDeviceLock(reason, timeout);
        lock (_lock)
        {
            _lastLockRefused = !granted && t.LastLockRefused;
            if (granted) _lockedTransport = t;
        }
        return granted;
    }

    private bool _lastLockRefused;
    public bool LastLockRefused { get { lock (_lock) return _lastLockRefused; } }

    public void ReleaseDeviceLock()
    {
        IDspTransport? t;
        lock (_lock)
        {
            t = _lockedTransport;
            _lockedTransport = null;
        }
        t?.ReleaseDeviceLock();
    }

    public void Dispose()
    {
        ReleaseWifiForQuit();
        List<NetworkTransport> remotes;
        lock (_lock)
        {
            remotes = _remotes.Values.ToList();
            _remotes.Clear();
        }
        foreach (var r in remotes) r.Dispose();
        _local.Dispose();
    }
}
