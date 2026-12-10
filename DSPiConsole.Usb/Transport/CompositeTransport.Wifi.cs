using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport;

/// <summary>
/// This PC's own Wi-Fi links (radio builds) as routes of the composite: one
/// entry per serial, USB first, then this PC's Wi-Fi, then a hub; a device
/// another controller holds ranks its Wi-Fi route after the hubs.
///
/// <b>USB wins.</b> When the USB board the view model is on drops and the
/// same board has a Wi-Fi path, the composite tries that path for
/// <see cref="FailoverWindow"/> while the view model stays connected: it sees
/// no Disconnected/Connected pair, only the selection's link change and a
/// synthetic BULK_INVALIDATED (as the Mac's hub sends every session a RESYNC
/// on a change of link), so it re-reads the board. Its generation does not
/// change: the board, its command set and its pins are the same. When USB
/// brings the board back, the composite takes it back the same way. A failed
/// failover is an ordinary disconnect with the tooltip
/// <see cref="FailoverFailedMessage"/>.
///
/// One controller at a time: a device another controller holds is never
/// contacted by a failover or a plain pick; <see cref="WifiConflict"/> carries
/// the prompt until a person takes control, picks a device, or plugs in USB.
/// Port of the Wi-Fi parts of the macOS Console's LinkHub, HubTransport,
/// CompositeTransport and DeviceLinkStatusFeeder.
/// </summary>
public sealed partial class CompositeTransport
{
    public const string FailoverFailedMessage = "USB disconnected and the device did not answer over Wi-Fi.";
    public const string WifiUnreachableMessage = "Could not reach the device over Wi-Fi.";
    public const string WifiLostMessage = "Lost contact with the device over Wi-Fi.";

    /// <summary>v2 BULK_INVALIDATED with source UNKNOWN: the view model re-reads everything.</summary>
    private static readonly byte[] SyntheticBulkInvalidated = { 0x02, 0x03, 0, 0, 0, 0, 0, 0 };

    private WifiLinkCoordinator? _wifi;
    private IReadOnlyList<WifiReachableDevice> _wifiReachable = Array.Empty<WifiReachableDevice>();
    /// <summary>Names discovery gave, kept so a pinned entry keeps its name.</summary>
    private readonly Dictionary<string, string> _wifiNames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The no-ping-pong ledger: serials another controller holds
    /// against this PC. While listed, no failover or plain pick contacts the
    /// device; only Take Control, picking it again, or USB clears an entry.</summary>
    private readonly Dictionary<string, WifiAccessProblem> _heldElsewhere = new(StringComparer.OrdinalIgnoreCase);
    private WifiControlConflict? _conflict;
    /// <summary>The device's refusal of this PC (not a holder), kept after the
    /// failure it caused until a link comes up or another device is picked.</summary>
    private WifiAccessProblem? _wifiAccess;
    /// <summary>Why the last Wi-Fi attempt failed, while nothing is connected.</summary>
    private string? _wifiError;
    /// <summary>The last board USB connected, the one a failover keeps.</summary>
    private DSPiDeviceInfo? _lastUsbDevice;
    private sealed record Failover(string Serial, WifiTransport Path, int Attempt, DSPiDeviceInfo Held);
    private Failover? _failover;
    private int _failoverAttempt;
    /// <summary>A USB drop before this is the user's doing (a switch, a
    /// reconnect, the bootloader), not an unplug: no failover.</summary>
    private DateTime _noFailoverUntil;

    /// <summary>How long a Wi-Fi path has to identify itself after USB drops.</summary>
    public TimeSpan FailoverWindow { get; init; } = WifiTuning.FailoverWindow;

    /// <summary>How often a device lost over Wi-Fi is tried again.</summary>
    public TimeSpan WifiRetryInterval { get; init; } = WifiTuning.ReconnectInterval;

    /// <summary>How long a device lost over Wi-Fi is tried again (the Mac's
    /// device-registry offline grace).</summary>
    public TimeSpan WifiRetryGrace { get; init; } = TimeSpan.FromSeconds(60);

    private sealed record WifiRetry(string Serial, DateTime Until, int Id);
    private WifiRetry? _wifiRetry;
    private int _wifiRetryId;

    /// <summary>Held while a link-change notice is decided and posted, so a
    /// failover's notice can't land after the return to USB's.</summary>
    private readonly object _noticeLock = new();

    /// <summary>The serial being tried again over Wi-Fi, for tests and logs.</summary>
    public string? WifiRetrySerial { get { lock (_lock) return _wifiRetry?.Serial; } }

    /// <summary>Anything below changed (link, liveness, access, conflict). Any thread.</summary>
    public event EventHandler? WifiStatusChanged;

    /// <summary>A failover to Wi-Fi or a return to USB under the same device. Any thread.</summary>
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
        WifiReachableChanged();
    }

    /// <summary>True while the device being driven is reached over this PC's Wi-Fi.</summary>
    public bool IsWifiActive { get { lock (_lock) return _active is WifiTransport; } }

    /// <summary>A USB drop is being tried over Wi-Fi; the view model is still connected.</summary>
    public bool IsFailingOver { get { lock (_lock) return _failover != null; } }

    private WifiTransport? ActiveWifi { get { lock (_lock) return _active as WifiTransport; } }

    /// <summary>Liveness of this PC's Wi-Fi link to the device being driven; Idle on any other link.</summary>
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
    public string? WifiHost => ActiveWifi?.Host;

    /// <summary>Another controller holds a device this PC wanted over Wi-Fi.
    /// Shown whatever is selected, until a person picks a device or takes control.</summary>
    public WifiControlConflict? WifiConflict { get { lock (_lock) return _conflict; } }

    // ── Discovery ──

    private void WifiReachableChanged()
    {
        WifiLinkCoordinator? wifi;
        lock (_lock) wifi = _wifi;
        if (wifi == null) return;
        var list = wifi.Reachable;
        lock (_lock)
        {
            _wifiReachable = list;
            foreach (var d in list)
                if (!string.IsNullOrWhiteSpace(d.Name)) _wifiNames[d.Serial] = d.Name!;
        }
        Recompute();
        RaiseWifiStatus();
    }

    /// <summary>The coordinator dropped a path (forgotten, moved, token gone).
    /// The one in use is a normal drop: back to whatever USB has open.</summary>
    private void WifiPathRemoved(string serial)
    {
        WifiTransport? dropped = null;
        lock (_lock)
        {
            if (_failover is { } f && string.Equals(f.Serial, serial, StringComparison.OrdinalIgnoreCase))
            {
                _failover = null;
                _failoverAttempt++;
                _wifiError = FailoverFailedMessage;
                dropped = f.Path;
            }
            else if (_active is WifiTransport w && string.Equals(w.Serial, serial, StringComparison.OrdinalIgnoreCase))
            {
                _wifiError = WifiLostMessage;
                dropped = w;
            }
        }
        if (dropped == null) return;
        LinkLog.Write("devices: the Wi-Fi path in use went away");
        if (ActiveWifi == dropped) Attach(_local);
        else
        {
            SetConnected(false, null);
            SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
            ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            AttachOpenUsb();
        }
        Recompute();
        RaiseWifiStatus();
        // The coordinator replaces a path that moved: keep trying the device
        // on whichever path it has for the serial next.
        StartWifiRetry(serial, dropped.AccessProblem);
    }

    // ── List entries ──

    /// <summary>The picker's Wi-Fi entry for <paramref name="serial"/>; the one
    /// in use is never marked as held. Under <c>_lock</c>.</summary>
    private DSPiDeviceInfo WifiEntryLocked(string serial, bool inUse)
    {
        var reachable = _wifiReachable.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase));
        var path = _wifi?.PathFor(serial);
        var host = reachable?.Host ?? path?.Host ?? "";
        var port = reachable?.Port ?? path?.Port ?? WifiTuning.DefaultPort;
        string? heldBy = null;
        if (!inUse)
        {
            if (reachable?.HeldBy is { } h) heldBy = h.IsAnonymous ? "" : h.Name;
            else if (_heldElsewhere.TryGetValue(serial, out var p)) heldBy = p.HolderName ?? "";
        }
        return new DSPiDeviceInfo(path?.Serial ?? reachable?.Serial ?? serial, $"wifi://{host}:{port}")
        {
            Kind = DeviceLinkKind.Wifi,
            RemoteName = _wifiNames.GetValueOrDefault(serial),
            InUseBy = heldBy,
        };
    }

    /// <summary>The Wi-Fi entries for the list, for serials USB doesn't have
    /// (USB wins). Under <c>_lock</c>.</summary>
    private List<DSPiDeviceInfo> WifiEntriesLocked(HashSet<string> usb)
    {
        var entries = new List<DSPiDeviceInfo>();
        var active = _active as WifiTransport;
        foreach (var d in _wifiReachable)
            if (!usb.Contains(d.Serial))
                entries.Add(WifiEntryLocked(d.Serial, active != null && string.Equals(active.Serial, d.Serial, StringComparison.OrdinalIgnoreCase)));
        // The device being driven stays listed while discovery has lost sight of it.
        if (active != null && !usb.Contains(active.Serial) && !entries.Any(e => e.Serial == active.Serial))
            entries.Add(WifiEntryLocked(active.Serial, inUse: true));
        return entries;
    }

    /// <summary>Route order: this PC's Wi-Fi, then hubs (in list order); a
    /// Wi-Fi route another controller holds goes behind every hub, so a
    /// Console sharing the device is used silently instead of a takeover.</summary>
    private static int RouteRank(DSPiDeviceInfo d) =>
        d.Kind == DeviceLinkKind.Wifi ? (d.InUseBy != null ? 3 : 0) : 1;

    // ── Picking ──

    /// <summary>A person picked a device: any conflict prompt and failed
    /// attempt are dismissed, and a failover in flight gives up.</summary>
    private void NotePick()
    {
        bool changed;
        lock (_lock)
        {
            changed = _conflict != null || _wifiError != null || _wifiAccess != null;
            _conflict = null;
            _wifiError = null;
            _wifiAccess = null;
            _wifiRetry = null;
        }
        if (CancelFailoverForPick() | changed) RaiseWifiStatus();
    }

    /// <summary>A pick gives up a failover in flight. The view model was still
    /// on the dropped board: it now sees that board's disconnect, and then
    /// whatever the pick connects, in the usual order. True when one was cancelled.</summary>
    private bool CancelFailoverForPick()
    {
        lock (_lock)
        {
            if (_failover == null) return false;
            _failover = null;
            _failoverAttempt++;
        }
        LinkLog.Write("devices: a pick replaced the Wi-Fi failover");
        SetConnected(false, null);
        SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        Recompute();
        return true;
    }

    /// <summary>Take Control of a device another controller holds over this
    /// PC's Wi-Fi: the next HELLO displaces it. Blocks; call off the UI thread.</summary>
    public void TakeWifiControl(string serial)
    {
        lock (_lock)
        {
            _remoteWasAutoSelected = false;
            _pendingSwitch = null;
        }
        SelectWifi(serial, take: true);
    }

    /// <summary>Connects to <paramref name="serial"/> over Wi-Fi. A device
    /// DISCOVER says another controller holds is not contacted unless taking,
    /// so the current device stays.</summary>
    private void SelectWifi(string serial, bool take)
    {
        WifiTransport? path;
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
        }
        CancelFailoverForPick();
        lock (_lock)
        {
            path = _wifi?.PathFor(serial);
            holder = path != null ? _wifi!.HolderFor(serial) : null;
            already = path != null && _active == path && path.IsConnected;
        }
        _wifi?.AccessChanged(serial, null);
        if (path == null)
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
        if (take) path.Link.TakeControl();
        else path.Link.PrepareToConnect();
        var leaving = ActiveWifi;
        Attach(path);
        if (leaving != null && leaving != path) leaving.Bye();
        RaiseWifiStatus();
        path.Connect();
        if (path.IsConnected) return;

        // It did not come up: say why, and go back to a board USB has open.
        var problem = path.AccessProblem;
        if (problem is { IsHeldElsewhere: true }) HeldElsewhere(serial, problem);
        else
            lock (_lock)
            {
                _wifiAccess = problem;
                _wifiError = problem?.UserMessage ?? path.ErrorMessage ?? WifiUnreachableMessage;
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

    /// <summary>BYE to the device held over Wi-Fi (and one being failed over
    /// to), so the next Console connects with no prompt. At quit.</summary>
    public void ReleaseWifiForQuit()
    {
        WifiTransport? active, failing;
        lock (_lock)
        {
            active = _active as WifiTransport;
            failing = _failover?.Path;
            _failover = null;
            _failoverAttempt++;
        }
        active?.Bye();
        failing?.Bye();
    }

    /// <summary>Wi-Fi control was turned off on <paramref name="serial"/> (over
    /// USB): its path says BYE and stops, unless it is the link in use.</summary>
    public void ReleaseWifi(string serial)
    {
        var path = WifiLinks?.PathFor(serial);
        if (path != null && ActiveWifi != path) path.Bye();
    }

    // ── Failover ──

    /// <summary>The USB transport dropped. With a Wi-Fi path for the board the
    /// view model is on, keep it connected and try the path; true when a
    /// failover started (the disconnect is then held back).</summary>
    private bool TryBeginFailover()
    {
        WifiTransport? path;
        WifiAccessProblem? held;
        DSPiDeviceInfo device;
        int attempt = 0;
        lock (_lock)
        {
            if (_active != _local || !_connected || _wifi == null || _failover != null) return false;
            if (DateTime.UtcNow < _noFailoverUntil) return false;
            if (_lastUsbDevice is not { } last) return false;
            device = last;
            path = _wifi.PathFor(device.Serial);
            if (path == null) return false;
            held = _heldElsewhere.GetValueOrDefault(device.Serial)
                   ?? (_wifi.HolderFor(device.Serial) is { } h ? WifiAccessProblem.InUse(h.Name) : null);
            if (held == null)
            {
                attempt = ++_failoverAttempt;
                _failover = new Failover(device.Serial, path, attempt, device);
            }
        }
        if (held != null)
        {
            // Held by another controller: show it, and never contact it.
            HeldElsewhere(device.Serial, held);
            return false;
        }
        LinkLog.Write("devices: USB dropped, trying the board over Wi-Fi");
        EnsureSubscribed(path);
        _ = Task.Run(() => RunFailover(device.Serial, path, attempt));
        Recompute();
        return true;
    }

    private void RunFailover(string serial, WifiTransport path, int attempt)
    {
        bool answered;
        try
        {
            path.Link.PrepareToConnect();
            var connect = Task.Run(path.Connect);
            answered = connect.Wait(FailoverWindow) && path.IsConnected;
        }
        catch (Exception ex)
        {
            LinkLog.Write($"devices: Wi-Fi failover threw {ex.GetType().Name}");
            answered = false;
        }

        bool current;
        lock (_lock)
        {
            current = _failover is { } f && f.Attempt == attempt;
            if (current)
            {
                _failover = null;
                if (answered)
                {
                    _active = path;
                    _wifiError = null;
                    _wifiAccess = null;
                }
                else _wifiError = FailoverFailedMessage;
            }
        }
        if (!current)
        {
            // USB came back (or the user picked something) meanwhile.
            if (ActiveWifi != path) path.Bye();
            return;
        }

        if (answered)
        {
            LinkLog.Write("devices: now driving the board over Wi-Fi (failover)");
            SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
            ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            Recompute();
            RaiseWifiStatus();
            PostNoticeIf(() => _active == path, LinkChangeNotice.FailedOverToWifi);
            Resync();
            return;
        }

        path.Bye();
        var problem = path.AccessProblem;
        if (problem is { IsHeldElsewhere: true })
        {
            lock (_lock) _wifiError = null;
            HeldElsewhere(serial, problem);
        }
        LinkLog.Write("devices: the board did not answer over Wi-Fi");
        SetConnected(false, null);
        SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        AttachOpenUsb();
        Recompute();
        RaiseWifiStatus();
        // The board may only have been out of reach: keep trying it (the Mac's usbDetached).
        StartWifiRetry(serial, problem);
    }

    /// <summary>Posts <paramref name="notice"/> if <paramref name="stillTrue"/>
    /// holds (under <c>_lock</c>) at the moment of posting.</summary>
    private void PostNoticeIf(Func<bool> stillTrue, LinkChangeNotice notice)
    {
        lock (_noticeLock)
        {
            bool post;
            lock (_lock) post = stillTrue();
            if (post) LinkNoticePosted?.Invoke(this, notice);
        }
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
            if (DateTime.UtcNow >= retry.Until || _connected || _failover != null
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

        bool answered;
        try
        {
            path.Link.PrepareToConnect();
            answered = Task.Run(path.Connect).Wait(FailoverWindow) && path.IsConnected;
        }
        catch (Exception ex)
        {
            LinkLog.Write($"devices: Wi-Fi retry threw {ex.GetType().Name}");
            answered = false;
        }

        bool attach;
        lock (_lock)
        {
            attach = answered && _wifiRetry?.Id == retry.Id && !_connected && _failover == null;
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

    /// <summary>Another board USB opened while a failover held the view model
    /// (its Connected was swallowed then): connect to it now.</summary>
    private void AttachOpenUsb()
    {
        lock (_lock)
            if (_active != _local || _connected || _failover != null) return;
        if (_local.IsConnected && _local.SelectedDevice is { } device) SetConnected(true, device);
    }

    /// <summary>USB opened a board. The one being failed over, or held over
    /// Wi-Fi, comes back to USB in place (USB wins): the view model stays
    /// connected and re-reads. True when handled here.</summary>
    private bool LocalConnected(DSPiDeviceInfo device)
    {
        WifiTransport? leaving = null;
        bool takeBack = false, cancelled = false, wasConnected, conflictCleared;
        lock (_lock)
        {
            _lastUsbDevice = device;
            _wifiRetry = null;
            // On USB the device is never blocked; a later unplug may try Wi-Fi once more.
            conflictCleared = _heldElsewhere.Remove(device.Serial);
            if (_conflict is { } c && string.Equals(c.Serial, device.Serial, StringComparison.OrdinalIgnoreCase))
            {
                _conflict = null;
                conflictCleared = true;
            }
            if (_failover is { } f && string.Equals(f.Serial, device.Serial, StringComparison.OrdinalIgnoreCase))
            {
                _failover = null;
                _failoverAttempt++;
                cancelled = true;
                leaving = f.Path;
            }
            else if (_active is WifiTransport w && string.Equals(w.Serial, device.Serial, StringComparison.OrdinalIgnoreCase))
            {
                takeBack = true;
                leaving = w;
                _active = _local;
            }
            wasConnected = _connected;
            if (cancelled || takeBack)
            {
                _wifiError = null;
                _wifiAccess = null;
            }
        }
        if (!cancelled && !takeBack)
        {
            if (conflictCleared)
            {
                _wifi?.AccessChanged(device.Serial, null);
                RaiseWifiStatus();
            }
            return false;
        }
        leaving?.Bye();
        LinkLog.Write(takeBack ? "devices: back on USB" : "devices: USB came back before the Wi-Fi failover finished");
        if (wasConnected)
        {
            // The same board for the view model: a re-read, no reconnect.
            SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
            ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            Resync();
        }
        else
        {
            SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
            SetConnected(true, device);
        }
        if (conflictCleared) _wifi?.AccessChanged(device.Serial, null);
        Recompute();
        RaiseWifiStatus();
        if (takeBack) PostNoticeIf(() => _active == _local, LinkChangeNotice.BackOnUsb);
        return true;
    }

    /// <summary>The next USB drop within <paramref name="span"/> is the user's
    /// doing, not an unplug.</summary>
    private void HoldOffFailover(TimeSpan span)
    {
        lock (_lock)
        {
            var until = DateTime.UtcNow + span;
            if (until > _noFailoverUntil) _noFailoverUntil = until;
        }
    }

    // ── Events of a Wi-Fi path ──

    private void SubscribeWifi(WifiTransport w)
    {
        w.LivenessChanged += (s, _) => { if (IsActive(s)) RaiseWifiStatus(); };
        w.AccessProblemChanged += (s, _) => { if (IsActive(s)) RaiseWifiStatus(); };
        w.HolderConflict += (s, problem) =>
        {
            bool mine;
            lock (_lock) mine = ReferenceEquals(s, _active) || ReferenceEquals(s, _failover?.Path);
            if (mine) HeldElsewhere(w.Serial, problem);
        };
    }

    /// <summary>The view model re-reads the board, as on a Link RESYNC.</summary>
    private void Resync() =>
        NotificationReceived?.Invoke(this, new LinkNotification((byte[])SyntheticBulkInvalidated.Clone(), LinkNotification.Unattributed, DateTime.Now));

    private void RaiseWifiStatus() => WifiStatusChanged?.Invoke(this, EventArgs.Empty);
}
