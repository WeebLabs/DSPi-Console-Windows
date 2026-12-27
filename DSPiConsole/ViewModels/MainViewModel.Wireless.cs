using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Settings > Connectivity > Wi-Fi on radio builds (firmware 1.1.7; Mac 34ebb84, b311366,
/// 50eb397, 4e95378, 5b3fab0): the device's Wi-Fi network, Wi-Fi and Bluetooth control
/// (adoption: a random 8-byte token set over USB and kept per serial in
/// <see cref="WifiTokenStore"/>) and the wireless reset. Gated on RADIO.PRESENCE,
/// as the Bluetooth input is. Each control acts at once, as the Mac's do:
/// there is nothing staged here. Reads run on any link; every change needs
/// local USB (<see cref="WirelessWritable"/>).
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised (as a property name) when anything below changed.</summary>
    public const string WirelessProperty = "Wireless";

    /// <summary>What a Wireless action is doing, for the spinners.</summary>
    public enum WirelessActivity
    {
        None, Reading, Joining, ForgettingNetwork, ChangingJoinSwitch,
        EnablingControl, DisablingControl, ChangingOpenMode, Resetting,
        EnablingBluetooth, DisablingBluetooth,
    }

    private readonly WifiTokenStore _wifiTokens = WifiTokenStore.Shared;
    private readonly WifiDeviceRecords _wifiRecords = WifiDeviceRecords.Shared;
    private readonly BleDeviceRecords _bleRecords = BleDeviceRecords.Shared;

    /// <summary>A radio is fitted and the firmware has the Wi-Fi commands.</summary>
    [ObservableProperty]
    private bool _wirelessSupported;

    public RadioSnapshot? WirelessSnapshot { get; private set; }

    /// <summary>The build has the radio page but the radio did not answer.</summary>
    public bool WirelessRadioAbsent { get; private set; }

    public WirelessActivity WirelessAction { get; private set; }
    public bool WirelessBusy => WirelessAction is not (WirelessActivity.None or WirelessActivity.Reading);

    /// <summary>While joining: where it is up to, and the network it is for.</summary>
    public WifiJoinStage? WirelessJoinStage { get; private set; }
    public string? WirelessJoinSsid { get; private set; }

    /// <summary>The last action's failure, the section it belongs under, and
    /// (for the line) the network it concerned.</summary>
    public WirelessFailure? WirelessFailure { get; private set; }
    public WirelessArea WirelessFailureArea { get; private set; }

    /// <summary>A green line after an action that landed, with its section.</summary>
    public (string Message, WirelessArea Area)? WirelessDone { get; private set; }

    /// <summary>Changes need local USB: the passphrase and token SETs are USB
    /// only on the device, and a change made over Wi-Fi could cut off the link
    /// it travels on. A remote hub's board reads only.</summary>
    public bool WirelessWritable => IsDeviceConnected && !_device.IsRemote && !WirelessReachedOverWifi;

    /// <summary>The selected board is reached over this PC's own Wi-Fi or Bluetooth link.</summary>
    public bool WirelessReachedOverWifi => _device.IsOverWifi;

    /// <summary>Why this PC can't use Bluetooth; Unknown while no device needs it.</summary>
    public BleAvailability PcBluetooth => Composite?.BluetoothLinks?.Availability ?? BleAvailability.Unknown;

    /// <summary>Looks at this PC's adapter again, in case a permission changed,
    /// which Windows does not announce.</summary>
    public void RefreshPcBluetooth() => Composite?.BluetoothLinks?.Refresh();

    /// <summary>The banner over a read-only page, or null when writable.</summary>
    public string? WirelessReadOnlyReason =>
        !IsDeviceConnected || WirelessWritable ? null
        : IsOverBluetooth ? Wireless.OverBluetoothBanner
        : WirelessReachedOverWifi ? Wireless.OverWifiBanner
        : Wireless.NotOverUsbBanner(WirelessSnapshot?.BluetoothControlSupported == true);

    public bool WirelessLocked => !WirelessWritable || WirelessBusy || BluetoothBusy || BluetoothForgetting;

    /// <summary>Read the radio's state. Blocks: call off the UI thread. Skipped
    /// (apart from the gate) while an action runs; it reads at its end.</summary>
    public void FetchWireless()
    {
        var serial = _device.SelectedDeviceInfo?.Serial;
        bool supported = IsDeviceConnected && _device.Implements(VC.RADIO.WIFI_STATUS, get: true)
                         && _device.GetRadioPresent() != false;
        RadioSnapshot? snap = null;
        bool absent = false, read = false;
        if (supported && !WirelessBusy)
        {
            read = true;
            try
            {
                snap = _device.ReadRadioSnapshot(_wifiTokens.HasToken);
                // The spec has the stored MAC and address refreshed on every USB attach.
                if (_device.IsLocalUsb)
                {
                    RefreshWifiRecord(snap);
                    NoteBluetoothControl(snap);
                }
            }
            catch (WirelessException e) when (e.Failure.Kind == WirelessErrorKind.RadioAbsent) { absent = true; }
            catch (WirelessException) { read = false; }   // keep what is shown
        }
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial) return;
            WirelessSupported = supported;
            if (!supported) { ClearWireless(); return; }
            if (read && !WirelessBusy)
            {
                WirelessSnapshot = snap;
                WirelessRadioAbsent = absent;
                if (snap != null && WirelessFailure is { } failure && Wireless.JoinedAfterAll(failure, snap)) WirelessFailure = null;
            }
            OnPropertyChanged(WirelessProperty);
        });
    }

    private void RefreshWifiRecord(RadioSnapshot snap) =>
        _wifiRecords.Update(snap.Serial, r => r with
        {
            Mac = snap.Mac,
            LastHost = snap.IpAddress ?? r.LastHost,
            Port = snap.ControlEnabled && snap.Port != 0 ? snap.Port : r.Port,
            Name = DeviceName.Length > 0 ? DeviceName : r.Name,
        });

    /// <summary>Remembers whether Bluetooth control is on, which decides if
    /// Console uses this PC's Bluetooth at all.</summary>
    private void NoteBluetoothControl(RadioSnapshot snap)
    {
        if (!snap.BluetoothControlSupported) return;
        _bleRecords.NoteRead(new BleDeviceRecord
        {
            Serial = snap.Serial, Address = snap.BluetoothAddress, Name = DeviceName,
            ControlOn = snap.BluetoothControlEnabled, OpenMode = snap.OpenMode,
        });
    }

    // ── Actions (UI thread; the device work runs off it) ──

    /// <summary>Send a network. The password goes to the device and nowhere else.</summary>
    public Task JoinWifiAsync(string ssid, string password, WifiSecurity security)
    {
        WirelessJoinSsid = ssid;
        return RunWireless(WirelessActivity.Joining, WirelessArea.Network, null, () =>
            _device.JoinWifi(ssid, password, security, _wifiTokens.HasToken,
                stage => _dispatcher.TryEnqueue(() =>
                {
                    WirelessJoinStage = stage;
                    OnPropertyChanged(WirelessProperty);
                })));
    }

    /// <summary>Forget the stored network (WIFI_FORGET scope 0).</summary>
    public Task ForgetWifiNetworkAsync() =>
        RunWireless(WirelessActivity.ForgettingNetwork, WirelessArea.Network, null,
            () => _device.ForgetWifiNetwork(_wifiTokens.HasToken));

    public Task SetWifiJoinEnabledAsync(bool on) =>
        RunWireless(WirelessActivity.ChangingJoinSwitch, WirelessArea.Network, null,
            () => _device.SetWifiJoin(on, _wifiTokens.HasToken));

    /// <summary>Adopt: a fresh token over USB, then UDP control on at the stored
    /// port. With a token another computer set, call only after the user agreed
    /// to replace it (<paramref name="allowReplace"/>).</summary>
    public Task EnableWifiControlAsync(bool allowReplace = false)
    {
        var name = DeviceName;
        return RunWireless(WirelessActivity.EnablingControl, WirelessArea.Control, Wireless.SavedToDevice,
            () => _device.ProvisionWifiControl(_wifiTokens, _wifiRecords, null, allowReplace, name));
    }

    /// <summary>A new token, leaving Wi-Fi control as it is. With one set already
    /// its other holders lose access: ask first.</summary>
    public Task RegenerateWifiTokenAsync()
    {
        var name = DeviceName;
        return RunWireless(WirelessActivity.EnablingControl, WirelessArea.Control, Wireless.SavedToDevice,
            () => _device.RegenerateWifiToken(_wifiTokens, _wifiRecords, name));
    }

    /// <summary>The user declined to replace another computer's token.</summary>
    public void DeclineWifiTokenReplace()
    {
        WirelessFailure = WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere);
        WirelessFailureArea = WirelessArea.Control;
        WirelessDone = null;
        OnPropertyChanged(WirelessProperty);
    }

    /// <summary>Control off. This PC's Wi-Fi path to the board says BYE and
    /// stops, so no keepalive goes to a device that refuses it.</summary>
    public Task DisableWifiControlAsync()
    {
        var serial = _device.SelectedDeviceInfo?.Serial;
        return RunWireless(WirelessActivity.DisablingControl, WirelessArea.Control, null, () =>
        {
            var snap = _device.DisableWifiControl(_wifiTokens.HasToken);
            if (serial != null) (_device.Transport as CompositeTransport)?.ReleaseWifi(serial);
            return snap;
        });
    }

    /// <summary>Bluetooth control on, with a fresh token only where none is set
    /// (see <see cref="EnableWifiControlAsync"/> for <paramref name="allowReplace"/>).</summary>
    public Task EnableBluetoothControlAsync(bool allowReplace = false)
    {
        var name = DeviceName;
        return RunWireless(WirelessActivity.EnablingBluetooth, WirelessArea.Control, Wireless.SavedToDevice,
            () => _device.EnableBluetoothControl(_wifiTokens, _wifiRecords, allowReplace, name));
    }

    /// <summary>Bluetooth control off. The record read after it ends this PC's path.</summary>
    public Task DisableBluetoothControlAsync() =>
        RunWireless(WirelessActivity.DisablingBluetooth, WirelessArea.Control, null,
            () => _device.DisableBluetoothControl(_wifiTokens.HasToken));

    /// <summary>Open mode on (ask first) or off.</summary>
    public Task SetWifiOpenModeAsync(bool on) =>
        RunWireless(WirelessActivity.ChangingOpenMode, WirelessArea.Control, null,
            () => _device.SetWifiOpenMode(on, _wifiTokens.HasToken));

    /// <summary>Reset Wireless Settings (WIFI_FORGET scope 1). Ask first. Once the
    /// device accepts it this PC's token and record go; the Bluetooth input
    /// and pairings go too, so its state is read again.</summary>
    public async Task ResetWirelessSettingsAsync()
    {
        bool accepted = await RunWireless(WirelessActivity.Resetting, WirelessArea.Reset, Wireless.ResetDone,
            () => _device.ResetWirelessSettings(_wifiTokens, _wifiRecords, _bleRecords));
        // Only a reset the device took replaces unapplied Bluetooth edits: one that
        // never ran (busy, not on USB, refused, timed out) leaves them alone.
        await Task.Run(() => FetchBluetooth(discardEdits: accepted));
    }

    /// <summary>Runs one Wireless action. True when the device took it: it
    /// finished, or only the wait for its flash write ran out.</summary>
    private async Task<bool> RunWireless(WirelessActivity action, WirelessArea area, string? done, Func<RadioSnapshot> body)
    {
        if (WirelessBusy) return false;
        if (!WirelessWritable)
        {
            WirelessFailure = WirelessFailure.Of(WirelessErrorKind.NotOverUsb);
            WirelessFailureArea = area;
            OnPropertyChanged(WirelessProperty);
            return false;
        }
        var serial = _device.SelectedDeviceInfo?.Serial;
        WirelessAction = action;
        WirelessJoinStage = action == WirelessActivity.Joining ? WifiJoinStage.SendingNetwork : null;
        WirelessFailure = null;
        WirelessFailureArea = area;
        WirelessDone = null;
        OnPropertyChanged(WirelessProperty);

        RadioSnapshot? snap = null;
        WirelessFailure? failure = null;
        await Task.Run(() =>
        {
            try
            {
                snap = body();
                NoteBluetoothControl(snap);
            }
            catch (WirelessException e) { failure = e.Failure; }
            catch (Exception) { failure = WirelessFailure.Of(WirelessErrorKind.TimedOut); }
        });

        WirelessAction = WirelessActivity.None;
        WirelessJoinStage = null;
        bool accepted = snap != null || failure?.Kind == WirelessErrorKind.StillSaving;
        if (_device.SelectedDeviceInfo?.Serial != serial) { OnPropertyChanged(WirelessProperty); return accepted; }
        WirelessFailure = failure;
        if (failure?.Kind == WirelessErrorKind.RadioAbsent) WirelessRadioAbsent = true;
        if (snap != null)
        {
            WirelessSnapshot = snap;
            WirelessRadioAbsent = false;
            if (done != null) WirelessDone = (done, area);
        }
        OnPropertyChanged(WirelessProperty);
        // A failure leaves the device somewhere in between: show where.
        if (snap == null) _ = Task.Run(FetchWireless);
        return accepted;
    }

    private void ClearWireless()
    {
        WirelessSnapshot = null;
        WirelessRadioAbsent = false;
        WirelessFailure = null;
        WirelessDone = null;
        WirelessJoinStage = null;
        WirelessJoinSsid = null;
        OnPropertyChanged(WirelessProperty);
    }

    /// <summary>Another device, or none. UI thread.</summary>
    private void ResetWireless()
    {
        WirelessSupported = false;
        ClearWireless();
    }

    private void SubscribeWireless()
    {
        if (Composite?.BluetoothLinks is { } bluetooth)
            bluetooth.AvailabilityChanged += (_, _) => _dispatcher.TryEnqueue(() => OnPropertyChanged(WirelessProperty));
        _device.RadioStateNotified += (_, _) =>
        {
            if (WirelessSupported && !WirelessBusy) Task.Run(FetchWireless);
        };
    }
}
