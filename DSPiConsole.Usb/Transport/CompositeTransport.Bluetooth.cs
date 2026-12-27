using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport;

/// <summary>
/// This PC's Bluetooth links beside its Wi-Fi ones: which of the two a device
/// is reached by, and the moves between them. The order is USB, Wi-Fi,
/// Bluetooth: Bluetooth carries on when Wi-Fi drops, and gives way as soon as
/// Wi-Fi answers. From a link that works the view model stays connected and
/// re-reads the board after the move, as when a board moves to USB; from one
/// that dropped it is disconnected until the other is up. Both links use this PC's
/// one client ID, so the device passes control from one to the other without a
/// takeover; they are never both in use. Port of those parts of the macOS
/// Console's LinkHub.
/// </summary>
public sealed partial class CompositeTransport
{
    public const string BluetoothUnreachableMessage = "Could not reach the device over Bluetooth.";
    public const string BluetoothLostMessage = "Lost contact with the device over Bluetooth.";
    private const string BothUnreachableMessage = "Could not reach the device over Wi-Fi or Bluetooth.";

    /// <summary>Bluetooth's <see cref="ConnectWindow"/>.</summary>
    public TimeSpan BluetoothConnectWindow { get; init; } = BleTuning.ConnectWindow;
    /// <summary>Pause after a failed move to Wi-Fi, doubled for each one in a
    /// row: every try holds the user's changes back for a moment.</summary>
    public TimeSpan WifiMoveCooldown { get; init; } = WifiTuning.AutoConnectCooldown;

    private BleLinkCoordinator? _ble;
    private IReadOnlyList<WifiReachableDevice> _bleReachable = Array.Empty<WifiReachableDevice>();
    /// <summary>The path in use while the device moves to its other link; its
    /// events mean nothing until the move is decided.</summary>
    private WifiTransport? _handover;
    /// <summary>Counts moves in place, to tell a request that failed because of one.</summary>
    private int _moves;
    private DateTime _wifiMoveAfter;
    private int _wifiMoveMisses;

    public BleLinkCoordinator? BluetoothLinks { get { lock (_lock) return _ble; } }

    /// <summary>The device being driven is reached over this PC's Bluetooth.</summary>
    public bool IsBluetoothActive { get { lock (_lock) return _active is WifiTransport { Kind: DeviceLinkKind.Bluetooth }; } }

    public void AttachBluetooth(BleLinkCoordinator coordinator)
    {
        lock (_lock)
        {
            if (_ble != null) return;
            _ble = coordinator;
        }
        coordinator.ReachableChanged += (_, _) => WifiReachableChanged();
        coordinator.PathRemoved += (_, serial) => WifiPathRemoved(serial, DeviceLinkKind.Bluetooth);
        coordinator.Sighted += (_, serial) => BluetoothSighted(serial);
        WifiReachableChanged();
    }

    internal static string LinkName(DeviceLinkKind kind) => kind == DeviceLinkKind.Bluetooth ? "Bluetooth" : "Wi-Fi";

    public static string LostMessage(DeviceLinkKind kind) =>
        kind == DeviceLinkKind.Bluetooth ? BluetoothLostMessage : WifiLostMessage;

    private static string UnreachableMessage(IReadOnlyList<WifiTransport> tried) =>
        tried.Count > 1 ? BothUnreachableMessage
        : tried[0].Kind == DeviceLinkKind.Bluetooth ? BluetoothUnreachableMessage : WifiUnreachableMessage;

    private WifiTransport? PathLocked(string serial, DeviceLinkKind kind) =>
        kind == DeviceLinkKind.Bluetooth ? _ble?.PathFor(serial) : _wifi?.PathFor(serial);

    /// <summary>The paths to a device in the order to try them: Wi-Fi if the
    /// device answers there, Bluetooth if it is in range, then Wi-Fi at the last
    /// known address. Under <c>_lock</c>.</summary>
    private IReadOnlyList<WifiTransport> WifiPathsLocked(string serial)
    {
        var paths = new List<WifiTransport>(2);
        var wifi = _wifi?.PathFor(serial);
        if (wifi != null && WifiAnswersLocked(wifi)) paths.Add(wifi);
        if (_ble?.IsReachable(serial) == true && _ble.PathFor(serial) is { } ble) paths.Add(ble);
        if (wifi != null && !paths.Contains(wifi)) paths.Add(wifi);
        return paths;
    }

    private bool WifiAnswersLocked(WifiTransport wifi) =>
        wifi.IsConnected || (wifi.AccessProblem is null or { IsHeldElsewhere: true } && _wifi!.IsAnswering(wifi.Serial));

    /// <summary>The device's other link, when it can take over now. Under <c>_lock</c>.</summary>
    private WifiTransport? OtherPathLocked(WifiTransport from)
    {
        if (_wifi?.HolderFor(from.Serial) != null || _heldElsewhere.ContainsKey(from.Serial)) return null;
        var other = WifiPathsLocked(from.Serial).FirstOrDefault(p => p.Kind != from.Kind);
        if (other is not { AccessProblem: null }) return null;
        return other.Kind == DeviceLinkKind.Bluetooth || WifiAnswersLocked(other) ? other : null;
    }

    // ── What starts a move ──

    /// <summary>The link in use dropped: the other one takes over if it can.
    /// True when it is being tried. The view model is disconnected meanwhile:
    /// it takes seconds, and no change made in them could reach the device.</summary>
    private bool TakeOver(WifiTransport lost)
    {
        WifiTransport other;
        lock (_lock)
        {
            if (_quitting || _handover != null || _active != lost) return false;
            // Refused, not dropped: the other link would be too.
            if (lost.AccessProblem is { Kind: not WifiAccessProblemKind.ControlDisabled }) return false;
            if (OtherPathLocked(lost) is not { } o) return false;
            other = o;
            _handover = lost;
            _wifiError = $"{LostMessage(lost.Kind)} Trying {LinkName(other.Kind)} instead.";
        }
        SetConnected(false, null, lost);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => Move(lost, other, upgrade: false));
        return true;
    }

    /// <summary>Devices answering over Wi-Fi now. The one in use over Bluetooth moves there.</summary>
    private void WifiAnswered(IReadOnlySet<string> serials)
    {
        WifiTransport? from = null, wifi = null;
        lock (_lock)
        {
            if (_active is WifiTransport { Kind: DeviceLinkKind.Bluetooth, IsConnected: true } ble && serials.Contains(ble.Serial)
                && !_quitting && !_pickingWifi && _handover == null && _lockedTransport == null && DateTime.UtcNow >= _wifiMoveAfter
                && OtherPathLocked(ble) is { } other)
            {
                (from, wifi) = (ble, other);
                _handover = ble;
            }
        }
        if (from != null) _ = Task.Run(() => Move(from, wifi!, upgrade: true));
        else AutoConnectIfIdle(serials, DeviceLinkKind.Wifi);
    }

    /// <summary>A device advertises over Bluetooth. If it is the one lost over
    /// Wi-Fi, Bluetooth takes over; the Wi-Fi link would try alone otherwise.</summary>
    private void BluetoothSighted(string serial)
    {
        WifiTransport? lost = null;
        bool rested;
        lock (_lock)
        {
            if (_active is WifiTransport { Kind: DeviceLinkKind.Wifi, IsConnected: false } w && !_pickingWifi && !_connected
                && string.Equals(w.Serial, serial, StringComparison.OrdinalIgnoreCase)) lost = w;
            rested = _autoBluetooth.MayTry(serial, DateTime.UtcNow);
        }
        if (lost != null)
        {
            if (rested) TakeOver(lost);
            return;
        }
        AutoConnectIfIdle(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { serial }, DeviceLinkKind.Bluetooth);
    }

    // ── The move ──

    /// <param name="upgrade">From a Bluetooth link that works: it is kept, and
    /// silent, until Wi-Fi is up. Otherwise <paramref name="from"/> has dropped.</param>
    private void Move(WifiTransport from, WifiTransport to, bool upgrade)
    {
        if (upgrade) from.Link.Engine.Pause(TimeSpan.FromSeconds(2));
        else from.Bye();
        to.Link.PrepareToConnect();
        bool up = AnswersWithinWindow(to);

        bool left, moved;
        lock (_lock)
        {
            // A pick, USB, or the end of the app came first.
            left = _active != from || _quitting;
            moved = up && !left && PathLocked(to.Serial, to.Kind) == to;
            if (moved)
            {
                _active = to;
                if (_connected) _moves++;
                _wifiError = null;
                _wifiAccess = null;
            }
            _handover = null;
            var auto = to.Kind == DeviceLinkKind.Bluetooth ? _autoBluetooth : _auto;
            if (up) auto.Succeeded(to.Serial);
            else auto.Failed(to.Serial, DateTime.UtcNow);
            if (upgrade)
            {
                _wifiMoveMisses = up ? 0 : _wifiMoveMisses + 1;
                _wifiMoveAfter = up ? default : DateTime.UtcNow + WifiMoveCooldown * (1 << Math.Min(_wifiMoveMisses - 1, 4));
            }
        }
        if (moved)
        {
            LinkLog.Write($"devices: the board moved from {LinkName(from.Kind)} to {LinkName(to.Kind)}");
            EnsureSubscribed(to);
            // Requests that waited on the old link fail now and go again on the new one.
            from.Bye();
            MovedInPlace(to, SelectedDevice ?? to.Device);
            Recompute();
            RaiseWifiStatus();
            LinkNoticePosted?.Invoke(this, upgrade ? LinkChangeNotice.BackOnWifi
                : to.Kind == DeviceLinkKind.Bluetooth ? LinkChangeNotice.WifiToBluetooth : LinkChangeNotice.BluetoothToWifi);
            // Its events counted only from the switch on.
            if (!to.IsConnected) OnDisconnected(to, EventArgs.Empty);
            return;
        }
        if (up && ActiveWifi != to) to.Bye();
        if (left)
        {
            if (ActiveWifi != from) from.Bye();
            return;
        }
        LinkLog.Write($"devices: the board did not come up over {LinkName(to.Kind)}");
        if (upgrade)
        {
            from.Link.Engine.Resume();
            if (!from.IsConnected) OnDisconnected(from, EventArgs.Empty);
            return;
        }
        NoteWifiLost(from);
        SetConnected(false, null, from);
        lock (_lock) _wifiError = null;
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        RaiseWifiStatus();
        // Its own retries, stopped for the move.
        if (!ReturnToOpenUsb(from) && from.Kind == DeviceLinkKind.Wifi) from.Start();
    }

    /// <summary>Tells the facade the device is now reached over <paramref name="to"/>:
    /// the same board, so a re-read and no reconnect, unless it was disconnected.
    /// After a connection still being announced, which has the old link's entry.</summary>
    private void MovedInPlace(IDspTransport to, DSPiDeviceInfo device)
    {
        lock (_connectedRaise)
        {
            bool connected;
            lock (_lock)
            {
                if (_active != to) return;
                connected = _connected;
            }
            SelectedDeviceChanged?.Invoke(this, EventArgs.Empty);
            ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            if (connected) Resync();
            else SetConnected(true, device, to);
        }
        ForgetHolder(device.Serial);
    }

    private (IDspTransport Transport, int Moves) ActiveAndMoves { get { lock (_lock) return (_active, _moves); } }

    private bool MovedSince(int moves) { lock (_lock) return _moves != moves; }
}
