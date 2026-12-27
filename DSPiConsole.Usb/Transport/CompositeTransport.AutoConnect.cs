using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb.Transport;

/// <summary>
/// With no device attached and no board on USB, a known Wi-Fi device that just
/// answered DISCOVER is connected, as a plugged-in USB board would be; so is one
/// heard over Bluetooth that does not answer over Wi-Fi. This is
/// also how a board comes back after its USB dropped. A device another
/// controller holds, or that refused this PC, is never contacted, and a failure
/// stays silent: no error, no prompt. Port of the macOS Console's
/// LinkHub.autoConnectIfIdle.
/// </summary>
public sealed partial class CompositeTransport
{
    private readonly WifiAutoConnect _auto = new();
    private readonly WifiAutoConnect _autoBluetooth = new() { BacksOff = true };
    /// <summary>One connect attempt at a time: WifiTransport.Connect returns at
    /// once while another caller is in it, which would read as a failure.</summary>
    private readonly object _attemptLock = new();
    private bool _autoConnecting;
    private bool _quitting;
    /// <summary>Counts a person's picks, so one made during an attempt wins.</summary>
    private int _picks;
    /// <summary>A device lost over Wi-Fi has until then to come back by itself.</summary>
    private DateTime _wifiHeldUntil;

    /// <summary>The device this PC last drove over USB or its own wireless links, which
    /// the automatic connect prefers. The app keeps it between launches.</summary>
    public string? LastAttachedSerial
    {
        get { lock (_lock) return _auto.LastAttached; }
        set { lock (_lock) _auto.LastAttached = _autoBluetooth.LastAttached = value; }
    }

    /// <summary><see cref="LastAttachedSerial"/> changed by a connection. Any thread.</summary>
    public event EventHandler<string>? LastAttachedChanged;

    private void NoteLastAttached(string serial)
    {
        lock (_lock)
        {
            if (_auto.LastAttached == serial) return;
            _auto.LastAttached = _autoBluetooth.LastAttached = serial;
        }
        LastAttachedChanged?.Invoke(this, serial);
    }

    /// <summary>The device in use stopped answering. Its path keeps trying by
    /// itself, so it keeps the choice for a while, unless it refused this PC. A
    /// Bluetooth one is found again by its advertising.</summary>
    private void NoteWifiLost(WifiTransport path)
    {
        lock (_lock)
            _wifiHeldUntil = path.AccessProblem == null && path.Kind == DeviceLinkKind.Wifi ? DateTime.UtcNow + WifiRetryGrace : default;
    }

    /// <summary>Something holds the choice of device: one attached, being
    /// picked or tried again, any USB board (one never attached included), a
    /// hub's device a person picked, or a firmware install. Under <c>_lock</c>.</summary>
    private bool AutoConnectBlocked =>
        _quitting || _pickingWifi || _wifiRetry != null || _handover != null
        || (_active is NetworkTransport ? !_remoteWasAutoSelected : _connected)
        || (_active is WifiTransport && DateTime.UtcNow < _wifiHeldUntil)
        || _local.IsConnected || _local.AvailableDevices.Count > 0
        || _local.Expected?.IsInstalling == true;

    /// <param name="answering">Devices that are up now, over <paramref name="kind"/>.</param>
    private void AutoConnectIfIdle(IReadOnlySet<string> answering, DeviceLinkKind kind)
    {
        WifiTransport path;
        var auto = kind == DeviceLinkKind.Bluetooth ? _autoBluetooth : _auto;
        int picks;
        lock (_lock)
        {
            if (answering.Count == 0 || _autoConnecting || AutoConnectBlocked) return;
            if (_local.Expected?.Awaited is { } awaited && !answering.Contains(awaited)) return;
            var eligible = (kind == DeviceLinkKind.Bluetooth ? _bleReachable : _wifiReachable)
                .Where(d => answering.Contains(d.Serial) && d.HeldBy == null && _wifi?.HolderFor(d.Serial) == null
                    && !_heldElsewhere.ContainsKey(d.Serial) && PathLocked(d.Serial, kind) is { AccessProblem: null });
            if (auto.Choose(eligible, DateTime.UtcNow) is not { } serial || PathLocked(serial, kind) is not { } chosen) return;
            path = chosen;
            picks = _picks;
            _autoConnecting = true;
        }
        _ = Task.Run(() => AutoConnect(path, auto, picks));
    }

    private void AutoConnect(WifiTransport path, WifiAutoConnect auto, int picks)
    {
        try
        {
            bool answered = AnswersWithinWindow(path);
            lock (_lock)
            {
                if (answered) auto.Succeeded(path.Serial);
                else auto.Failed(path.Serial, DateTime.UtcNow);
            }
            LinkLog.Write($"devices: a known board {(answered ? "answered" : "did not connect")} over {LinkName(path.Kind)}");
            if (!answered) return;

            var leaving = ActiveWifi;
            Attach(path, unless: () => _picks != picks || AutoConnectBlocked);
            if (ActiveWifi != path) { path.Bye(); return; }
            if (leaving != path) leaving?.Bye();
            // A board USB opened between the check and the switch.
            if (_local.IsConnected) LocalOpened();
            RaiseWifiStatus();
        }
        finally { lock (_lock) _autoConnecting = false; }
    }

    /// <summary>Connects <paramref name="path"/> and says whether the device
    /// identified itself within its link's window; if not, all traffic to it stops.</summary>
    private bool AnswersWithinWindow(WifiTransport path)
    {
        lock (_attemptLock)
        {
            var connect = Task.Run(path.Connect);
            try
            {
                var window = path.Kind == DeviceLinkKind.Bluetooth ? BluetoothConnectWindow : ConnectWindow;
                if (connect.Wait(window) && path.IsConnected) return true;
            }
            catch (AggregateException ex)
            {
                LinkLog.Write($"devices: a wireless connect threw {ex.InnerException?.GetType().Name}");
            }
            path.Bye();
            return false;
        }
    }
}
