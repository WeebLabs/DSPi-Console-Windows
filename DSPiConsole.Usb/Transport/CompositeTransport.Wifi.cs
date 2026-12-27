using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport;

/// <summary>
/// This PC's own wireless links (radio builds) as routes of the composite: one
/// entry per serial, USB first, then this PC's Wi-Fi or Bluetooth (see
/// CompositeTransport.Bluetooth.cs for which), then a hub; a device
/// another controller holds ranks its wireless route after the hubs.
/// "Wifi" in the names below covers both links unless it says otherwise.
///
/// <b>USB wins.</b> When USB opens the board being driven over Wi-Fi, the
/// composite moves to USB in place: the view model sees no
/// Disconnected/Connected pair, only the selection's link change and a
/// synthetic BULK_INVALIDATED (as the Mac's hub sends every session a RESYNC
/// on a change of link), so it re-reads the board. Its generation does not
/// change: the board, its command set and its pins are the same. The other way
/// round there is no such move: a board that leaves USB has almost always lost
/// power, so it is an ordinary disconnect, and the automatic connect (see
/// CompositeTransport.AutoConnect.cs) finds the board if it answers over Wi-Fi.
///
/// One controller at a time: a device another controller holds is never
/// contacted by an automatic connect or a plain pick; <see cref="WifiConflict"/>
/// carries the prompt until a person takes control, picks a device, or plugs in USB.
/// Port of the Wi-Fi parts of the macOS Console's LinkHub, HubTransport,
/// CompositeTransport and DeviceLinkStatusFeeder.
/// </summary>
public sealed partial class CompositeTransport
{
    public const string WifiUnreachableMessage = "Could not reach the device over Wi-Fi.";
    public const string WifiLostMessage = "Lost contact with the device over Wi-Fi.";

    /// <summary>v2 BULK_INVALIDATED with source UNKNOWN: the view model re-reads everything.</summary>
    private static readonly byte[] SyntheticBulkInvalidated = { 0x02, 0x03, 0, 0, 0, 0, 0, 0 };

    private WifiLinkCoordinator? _wifi;
    private IReadOnlyList<WifiReachableDevice> _wifiReachable = Array.Empty<WifiReachableDevice>();
    /// <summary>Names discovery gave, kept so a pinned entry keeps its name.</summary>
    private readonly Dictionary<string, string> _wifiNames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The no-ping-pong ledger: serials another controller holds
    /// against this PC. While listed, no automatic connect contacts the
    /// device; only Take Control, picking it again, or USB clears an entry.</summary>
    private readonly Dictionary<string, WifiAccessProblem> _heldElsewhere = new(StringComparer.OrdinalIgnoreCase);
    private WifiControlConflict? _conflict;
    /// <summary>The device's refusal of this PC (not a holder), kept after the
    /// failure it caused until a link comes up or another device is picked.</summary>
    private WifiAccessProblem? _wifiAccess;
    /// <summary>Why the last Wi-Fi attempt failed, while nothing is connected.</summary>
    private string? _wifiError;
    /// <summary>A person's pick of a Wi-Fi device is connecting.</summary>
    private bool _pickingWifi;

    /// <summary>How long a device has to answer an attempt nobody asked for (a
    /// retry, or an automatic connect).</summary>
    public TimeSpan ConnectWindow { get; init; } = WifiTuning.ConnectWindow;

    /// <summary>How often a device lost over Wi-Fi is tried again.</summary>
    public TimeSpan WifiRetryInterval { get; init; } = WifiTuning.ReconnectInterval;

    /// <summary>How long a device lost over Wi-Fi is tried again (the Mac's
    /// device-registry offline grace).</summary>
    public TimeSpan WifiRetryGrace { get; init; } = TimeSpan.FromSeconds(60);

    private sealed record WifiRetry(string Serial, DateTime Until, int Id);
    private WifiRetry? _wifiRetry;
    private int _wifiRetryId;

    /// <summary>The serial being tried again over Wi-Fi, for tests and logs.</summary>
    public string? WifiRetrySerial { get { lock (_lock) return _wifiRetry?.Serial; } }

    /// <summary>Anything below changed (link, liveness, access, conflict). Any thread.</summary>
    public event EventHandler? WifiStatusChanged;

    /// <summary>The device being driven moved to another link. Any thread.</summary>
    public event EventHandler<LinkChangeNotice>? LinkNoticePosted;

    /// <summary>The Wi-Fi paths. Set once, when discovery is wired.</summary>
    public WifiLinkCoordinator? WifiLinks { get { lock (_lock) return _wifi; } }

    public void AttachWifi(WifiLinkCoordinator coordinator)
    {
        lock (_lock)
        {
            if (_wifi != null) return;
            _wifi = coordinator;
        }
        coordinator.ReachableChanged += (_, _) => WifiReachableChanged();
        coordinator.PathRemoved += (_, serial) => WifiPathRemoved(serial);
        coordinator.Answered += (_, serials) => WifiAnswered(serials);
        WifiReachableChanged();
    }

    /// <summary>True while the device being driven is reached over this PC's Wi-Fi or Bluetooth.</summary>
    public bool IsWifiActive { get { lock (_lock) return _active is WifiTransport; } }

    private WifiTransport? ActiveWifi { get { lock (_lock) return _active as WifiTransport; } }

    /// <summary>Liveness of this PC's wireless link to the device being driven; Idle on any other link.</summary>
    public WifiLiveness WifiLiveness => ActiveWifi?.Liveness ?? WifiLiveness.Idle;

    /// <summary>The device's refusal of this PC (token, control off, open
    /// mode off); a holder is reported through <see cref="WifiConflict"/>.</summary>
    public WifiAccessProblem? WifiAccessProblem
    {
        get
        {
            var w = ActiveWifi;
            if (w?.AccessProblem is { IsHeldElsewhere: false } p) return p;
            lock (_lock) return _active is WifiTransport ? _wifiAccess : null;
        }
    }

    /// <summary>The address the active Wi-Fi link sends to, for "Reached over Wi-Fi (ip)".</summary>
    public string? WifiHost => ActiveWifi?.Host is { Length: > 0 } host ? host : null;

    /// <summary>Another controller holds a device this PC wanted over Wi-Fi or Bluetooth.
    /// Shown whatever is selected, until a person picks a device or takes control.</summary>
    public WifiControlConflict? WifiConflict { get { lock (_lock) return _conflict; } }

    // ── Discovery ──

    private void WifiReachableChanged()
    {
        lock (_lock)
        {
            _wifiReachable = _wifi?.Reachable ?? _wifiReachable;
            _bleReachable = _ble?.Reachable ?? _bleReachable;
            foreach (var d in _bleReachable.Concat(_wifiReachable))
                if (!string.IsNullOrWhiteSpace(d.Name)) _wifiNames[d.Serial] = d.Name!;
        }
        Recompute();
        RaiseWifiStatus();
    }

    /// <summary>The coordinator dropped a path (forgotten, moved, token gone).
    /// The one in use is a normal drop: back to whatever USB has open.</summary>
    private void WifiPathRemoved(string serial, DeviceLinkKind kind = DeviceLinkKind.Wifi)
    {
        WifiTransport dropped;
        lock (_lock)
        {
            // What failed on it says nothing about the one that replaces it.
            (kind == DeviceLinkKind.Bluetooth ? _autoBluetooth : _auto).Succeeded(serial);
            if (_active is not WifiTransport w || w.Kind != kind || !string.Equals(w.Serial, serial, StringComparison.OrdinalIgnoreCase)) return;
            _wifiError = LostMessage(kind);
            dropped = w;
        }
        LinkLog.Write($"devices: the {LinkName(kind)} path in use went away");
        Attach(_local);
        RaiseWifiStatus();
        if (kind == DeviceLinkKind.Bluetooth) return;   // its next advertisement brings it back
        // The coordinator replaces a path that moved: keep trying the device
        // on whichever path it has for the serial next.
        StartWifiRetry(serial, dropped.AccessProblem);
    }

    // ── List entries ──

    /// <summary>The picker's entry for <paramref name="serial"/> on this PC's
    /// own links, by the one a pick would try first; the one in use is never
    /// marked as held. Under <c>_lock</c>.</summary>
    private DSPiDeviceInfo WifiEntryLocked(string serial, bool inUse)
    {
        var path = inUse ? _active as WifiTransport : WifiPathsLocked(serial).FirstOrDefault();
        var kind = path?.Kind ?? DeviceLinkKind.Wifi;
        WifiReachableDevice? In(IReadOnlyList<WifiReachableDevice> list) =>
            list.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase));
        var reachable = In(kind == DeviceLinkKind.Bluetooth ? _bleReachable : _wifiReachable);
        var host = reachable?.Host ?? path?.Host ?? "";
        var port = reachable?.Port ?? path?.Port ?? WifiTuning.DefaultPort;
        string? heldBy = null;
        if (!inUse)
        {
            // One controller across both links: whichever knows of it.
            if ((In(_wifiReachable)?.HeldBy ?? In(_bleReachable)?.HeldBy) is { } h) heldBy = h.Name;
            else if (_heldElsewhere.TryGetValue(serial, out var p)) heldBy = p.HolderName ?? "";
        }
        return new DSPiDeviceInfo(path?.Serial ?? reachable?.Serial ?? serial, WifiTransport.PathFor(kind, serial, host, port))
        {
            Kind = kind,
            RemoteName = _wifiNames.GetValueOrDefault(serial),
            InUseBy = heldBy,
        };
    }

    /// <summary>The wireless entries for the list, for serials USB doesn't have
    /// (USB wins). Under <c>_lock</c>.</summary>
    private List<DSPiDeviceInfo> WifiEntriesLocked(HashSet<string> usb)
    {
        var entries = new List<DSPiDeviceInfo>();
        var active = _active as WifiTransport;
        foreach (var d in _wifiReachable.Concat(_bleReachable).DistinctBy(d => d.Serial, StringComparer.OrdinalIgnoreCase))
            if (!usb.Contains(d.Serial))
                entries.Add(WifiEntryLocked(d.Serial, active != null && string.Equals(active.Serial, d.Serial, StringComparison.OrdinalIgnoreCase)));
        // The device being driven stays listed while discovery has lost sight of it.
        if (active != null && !usb.Contains(active.Serial) && !entries.Any(e => e.Serial == active.Serial))
            entries.Add(WifiEntryLocked(active.Serial, inUse: true));
        return entries;
    }

    /// <summary>Route order: this PC's own link, then hubs (in list order); a
    /// wireless route another controller holds goes behind every hub, so a
    /// Console sharing the device is used silently instead of a takeover.</summary>
    private static int RouteRank(DSPiDeviceInfo d) =>
        d.Kind != DeviceLinkKind.Remote ? (d.InUseBy != null ? 3 : 0) : 1;

    // ── Picking ──

    /// <summary>A person picked a device: any conflict prompt and failed
    /// attempt are dismissed, and no board is waited for.</summary>
    private void NotePick()
    {
        bool changed;
        _local.Expected?.End();
        lock (_lock)
        {
            _picks++;
            _wifiHeldUntil = default;
            changed = _conflict != null || _wifiError != null || _wifiAccess != null;
            _conflict = null;
            _wifiError = null;
            _wifiAccess = null;
            _wifiRetry = null;
        }
        if (changed) RaiseWifiStatus();
    }

    /// <summary>Take Control of a device another controller holds over this
    /// PC's own link: the next HELLO displaces it. Blocks; call off the UI thread.</summary>
    public void TakeWifiControl(string serial)
    {
        lock (_lock)
        {
            _remoteWasAutoSelected = false;
            _pendingSwitch = null;
        }
        NotePick();
        SelectWifi(serial, take: true);
    }

    /// <summary>Connects to <paramref name="serial"/> over Wi-Fi or Bluetooth,
    /// trying each it may be on. A device
    /// DISCOVER says another controller holds is not contacted unless taking,
    /// so the current device stays.</summary>
    private void SelectWifi(string serial, bool take)
    {
        IReadOnlyList<WifiTransport> paths;
        WifiHolder? holder;
        bool already;
        lock (_lock)
        {
            _heldElsewhere.Remove(serial);
            _conflict = null;
            _wifiError = null;
            _wifiAccess = null;
            _pendingSwitch = null;
            _wifiRetry = null;
            paths = WifiPathsLocked(serial);
            holder = _wifi?.HolderFor(serial);
            already = _active is WifiTransport { IsConnected: true } current && paths.Contains(current);
        }
        _wifi?.AccessChanged(serial, null);
        if (paths.Count == 0)
        {
            lock (_lock) _wifiError = WifiUnreachableMessage;
            ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            AttachOpenUsb();
            RaiseWifiStatus();
            return;
        }
        if (already)
        {
            Recompute();
            RaiseWifiStatus();
            return;
        }
        if (!take && holder != null)
        {
            HeldElsewhere(serial, WifiAccessProblem.InUse(holder.Name));
            AttachOpenUsb();
            return;
        }
        var path = paths[0];
        lock (_lock) _pickingWifi = true;
        try
        {
            foreach (var next in paths)
            {
                path = next;
                if (take) path.Link.TakeControl();
                else path.Link.PrepareToConnect();
                var leaving = ActiveWifi;
                Attach(path);
                if (leaving != null && leaving != path) leaving.Bye();
                RaiseWifiStatus();
                lock (_attemptLock) path.Connect();
                if (path.IsConnected) return;
                // An answer ends the search, except that control over this one link
                // is off; so does USB, or another pick, having taken over.
                if (path.AccessProblem is { Kind: not WifiAccessProblemKind.ControlDisabled } || ActiveWifi != path) break;
                if (path != paths[^1]) path.Bye();
            }
        }
        finally { lock (_lock) _pickingWifi = false; }

        // It did not come up: say why, and go back to a board USB has open.
        var problem = path.AccessProblem;
        if (problem is { IsHeldElsewhere: true }) HeldElsewhere(serial, problem);
        else
            lock (_lock)
            {
                _wifiAccess = problem;
                _wifiError = problem?.UserMessage ?? path.ErrorMessage ?? UnreachableMessage(paths);
            }
        path.Bye();
        if (ActiveWifi == path && _local.IsConnected && _local.SelectedDevice != null) Attach(_local);
        else AttachOpenUsb();
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        RaiseWifiStatus();
    }

    /// <summary>Record that another controller holds <paramref name="serial"/>,
    /// for the ledger and the prompt.</summary>
    private void HeldElsewhere(string serial, WifiAccessProblem problem)
    {
        var named = problem.Naming(_wifi?.HolderFor(serial)?.Name);
        lock (_lock)
        {
            _heldElsewhere[serial] = named;
            _conflict = new WifiControlConflict(serial, named);
        }
        _wifi?.AccessChanged(serial, named);
        Recompute();
        RaiseWifiStatus();
    }

    /// <summary>This PC has the device now, so whatever refused it before on
    /// any link is out of date and must not keep the links from standing in
    /// for each other.</summary>
    private void ForgetHolder(string serial)
    {
        bool known;
        WifiTransport?[] paths;
        lock (_lock)
        {
            known = _heldElsewhere.Remove(serial);
            if (_conflict is { } c && string.Equals(c.Serial, serial, StringComparison.OrdinalIgnoreCase))
            {
                _conflict = null;
                known = true;
            }
            paths = new[] { _wifi?.PathFor(serial), _ble?.PathFor(serial) };
        }
        foreach (var path in paths)
            if (path?.AccessProblem is { IsHeldElsewhere: true }) path.Link.PrepareToConnect();
        if (!known) return;
        _wifi?.AccessChanged(serial, null);
        RaiseWifiStatus();
    }

    /// <summary>BYE to the device held over Wi-Fi or Bluetooth, so the next
    /// Console connects with no prompt. At quit; waits for it to leave, which
    /// over Bluetooth takes a moment.</summary>
    public void ReleaseWifiForQuit()
    {
        lock (_lock) _quitting = true;
        ActiveWifi?.Bye().Wait(TimeSpan.FromSeconds(1));
    }

    /// <summary>Wi-Fi control was turned off on <paramref name="serial"/> (over
    /// USB): its path says BYE and stops, unless it is the link in use.</summary>
    public void ReleaseWifi(string serial)
    {
        var path = WifiLinks?.PathFor(serial);
        if (path != null && ActiveWifi != path) path.Bye();
    }

    // ── Trying a lost device again ──

    /// <summary>Keep trying <paramref name="serial"/> over Wi-Fi through the
    /// grace, unless the device refused this PC, another controller holds it,
    /// or something else connects meanwhile. Port of the Mac's startWiFiRetry.</summary>
    private void StartWifiRetry(string serial, WifiAccessProblem? problem)
    {
        WifiRetry retry;
        lock (_lock)
        {
            if (problem != null || _heldElsewhere.ContainsKey(serial) || _connected || _wifi == null) return;
            retry = new WifiRetry(serial, DateTime.UtcNow + WifiRetryGrace, ++_wifiRetryId);
            _wifiRetry = retry;
        }
        LinkLog.Write("devices: will keep trying the board over Wi-Fi");
        ScheduleWifiRetry(retry);
    }

    private void ScheduleWifiRetry(WifiRetry retry) =>
        _ = Task.Delay(WifiRetryInterval).ContinueWith(_ => RetryWifi(retry), TaskScheduler.Default);

    private bool IsCurrentRetry(WifiRetry retry)
    {
        lock (_lock) return _wifiRetry?.Id == retry.Id;
    }

    private void StopRetry(WifiRetry retry)
    {
        lock (_lock) if (_wifiRetry?.Id == retry.Id) _wifiRetry = null;
    }

    private void RetryWifi(WifiRetry retry)
    {
        WifiTransport? path;
        WifiHolder? holder;
        lock (_lock)
        {
            if (_wifiRetry?.Id != retry.Id) return;
            if (DateTime.UtcNow >= retry.Until || _connected
                || _active is WifiTransport { IsConnected: true } || _heldElsewhere.ContainsKey(retry.Serial))
            {
                _wifiRetry = null;
                return;
            }
            path = _wifi?.PathFor(retry.Serial);
            holder = path != null ? _wifi!.HolderFor(retry.Serial) : null;
        }
        // The coordinator may be between paths after an address change.
        if (path == null) { ScheduleWifiRetry(retry); return; }
        if (path.AccessProblem is { } refused)
        {
            StopRetry(retry);
            NoteAccessProblem(path.Serial, refused);
            return;
        }
        // Someone took the device while it was out of reach: this PC was the
        // holder, so it was displaced. Nothing is sent.
        if (holder != null)
        {
            StopRetry(retry);
            HeldElsewhere(retry.Serial, WifiAccessProblem.ControlTaken(holder.Name));
            return;
        }

        path.Link.PrepareToConnect();
        bool answered = AnswersWithinWindow(path);

        bool attach;
        lock (_lock)
        {
            attach = answered && _wifiRetry?.Id == retry.Id && !_connected;
            if (attach) _wifiRetry = null;
        }
        if (!attach)
        {
            if (ActiveWifi != path) path.Bye();
            if (!answered && IsCurrentRetry(retry))
            {
                if (path.AccessProblem is { } problem)
                {
                    StopRetry(retry);
                    NoteAccessProblem(path.Serial, problem);
                }
                else ScheduleWifiRetry(retry);
            }
            return;
        }
        LinkLog.Write("devices: the board answered over Wi-Fi again");
        EnsureSubscribed(path);
        Attach(path);
        if (!IsWifiActive) path.Bye();   // the path went away meanwhile
        RaiseWifiStatus();
    }

    /// <summary>The device refused this PC on <paramref name="serial"/>: a
    /// holder goes to the ledger and the prompt, anything else to the status.</summary>
    private void NoteAccessProblem(string serial, WifiAccessProblem problem)
    {
        if (problem.IsHeldElsewhere) { HeldElsewhere(serial, problem); return; }
        lock (_lock)
        {
            _wifiAccess = problem;
            if (!_connected) _wifiError = problem.UserMessage;
        }
        _wifi?.AccessChanged(serial, problem);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        RaiseWifiStatus();
    }

    /// <summary>Connect to the board USB has open, if the view model is on
    /// USB with nothing connected.</summary>
    private void AttachOpenUsb()
    {
        lock (_lock)
            if (_active != _local || _connected) return;
        if (_local.IsConnected && _local.SelectedDevice is { } device) SetConnected(true, device, _local);
    }

    /// <summary>USB opened a board. The one held over Wi-Fi moves to USB in
    /// place (USB wins): the view model stays connected and re-reads. True when
    /// handled here.</summary>
    private bool LocalConnected(DSPiDeviceInfo device)
    {
        WifiTransport? leaving = null;
        ForgetHolder(device.Serial);   // on USB the device is never blocked
        lock (_lock)
        {
            _wifiRetry = null;
            if (_active is WifiTransport w && string.Equals(w.Serial, device.Serial, StringComparison.OrdinalIgnoreCase))
            {
                leaving = w;
                _active = _local;
                _moves++;
                _remoteWasAutoSelected = false;
                _wifiError = null;
                _wifiAccess = null;
            }
        }
        if (leaving == null) return false;
        leaving.Bye();
        LinkLog.Write("devices: back on USB");
        MovedInPlace(_local, device);
        Recompute();
        RaiseWifiStatus();
        LinkNoticePosted?.Invoke(this, LinkChangeNotice.BackOnUsb);
        return true;
    }

    // ── Events of a Wi-Fi path ──

    private void SubscribeWifi(WifiTransport w)
    {
        w.LivenessChanged += (s, _) => { if (IsActive(s)) RaiseWifiStatus(); };
        w.AccessProblemChanged += (s, _) => { if (IsActive(s)) RaiseWifiStatus(); };
        w.HolderConflict += (s, problem) =>
        {
            lock (_lock) if (_handover == w) return;
            if (IsActive(s)) HeldElsewhere(w.Serial, problem);
        };
    }

    /// <summary>The view model re-reads the board, as on a Link RESYNC.</summary>
    private void Resync() =>
        NotificationReceived?.Invoke(this, new LinkNotification((byte[])SyntheticBulkInvalidated.Clone(), LinkNotification.Unattributed, DateTime.Now));

    private void RaiseWifiStatus() => WifiStatusChanged?.Invoke(this, EventArgs.Empty);
}
