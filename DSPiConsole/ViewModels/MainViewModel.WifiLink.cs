using System;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The link to the selected device as the status row shows it: USB, this
/// PC's own Wi-Fi or Bluetooth link (its liveness, address and the device's refusals),
/// the one-controller conflict with Take Control, and the short notice of a
/// change of link. Read from the composite transport; views never ask a transport.
/// Port of the macOS Console's DeviceLinkStatus and its feeder.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised (as a property name) when anything below changed.</summary>
    public const string WifiLinkProperty = "WifiLink";

    private CompositeTransport? Composite => _device.Transport as CompositeTransport;

    /// <summary>The selected device is reached over this PC's own wireless link,
    /// Wi-Fi or Bluetooth. Wired-only controls are unavailable then (P9d gating keys on this).</summary>
    public bool IsOverWifi => _device.IsOverWifi;

    /// <summary>That link is the Bluetooth one.</summary>
    public bool IsOverBluetooth => _device.IsOverBluetooth;

    /// <summary>The selected device is on this PC's USB: the only link for
    /// wired-only writes, firmware install and the radio settings.</summary>
    public bool IsLocalUsb => _device.IsLocalUsb;

    // ── Wired-only gating (P9d) ──
    // Over Wi-Fi the device refuses wired-only and USB-only SETs (registry
    // flags), so the controls for them are disabled up front. Pages refresh
    // on PropertyChanged(IsOverWifi).

    /// <summary>A SET of <paramref name="command"/> can be sent on the link
    /// the selected device is reached on. The registry decides.</summary>
    public bool CanWrite(VendorCommand command) => WiredOnlyGate.CanWrite(command, IsOverWifi);

    /// <summary>"Available over USB only." when <paramref name="command"/>
    /// can't be written on this link, else null (a disabled control's tooltip).</summary>
    public string? WiredOnlyReason(VendorCommand command) => CanWrite(command) ? null : Wireless.WiredOnlyHelp;

    /// <summary>Why a pin picker for <paramref name="function"/> is read-only:
    /// its SET is refused on this link, or the pin map is unavailable.
    /// Null when it can be changed (Mac pinEditUnavailableReason).</summary>
    public string? PinEditUnavailableReason(PinFunction function) =>
        (WiredOnlyGate.CanMovePin(function, IsOverWifi) ? null : Wireless.WiredOnlyHelp) ?? PinMapUnavailableReason;

    /// <summary>Firmware installs need USB: locally, or through a hub whose
    /// own link is USB (the hub check stays with the callers).</summary>
    public bool FirmwareInstallAvailable => !IsOverWifi;

    /// <summary>Erase Device can be sent on this link.</summary>
    public bool CanErase => CanWrite(VC.STORE.ERASE);

    /// <summary>Over this PC's Wi-Fi: online, degraded (4 s silent) or offline (10 s).</summary>
    public WifiLiveness WifiLinkLiveness { get; private set; }

    /// <summary>The address the Wi-Fi link sends to, for the tooltip. Null over Bluetooth.</summary>
    public string? WifiLinkHost { get; private set; }

    /// <summary>The device refused this PC (token, control off, open mode off).</summary>
    public WifiAccessProblem? WifiLinkProblem { get; private set; }

    /// <summary>Another controller holds a device this PC wanted over Wi-Fi or Bluetooth.</summary>
    public WifiControlConflict? WifiConflict { get; private set; }

    /// <summary>"Back on USB." and the like, for <see cref="LinkChangeNotice.Duration"/>.</summary>
    public LinkChangeNotice? LinkNotice { get; private set; }

    /// <summary>Over Wi-Fi or Bluetooth with the link lost or refused: the dot is red.</summary>
    public bool WifiLinkLost => IsOverWifi && (WifiLinkProblem != null || WifiLinkLiveness == WifiLiveness.Offline);

    /// <summary>What a lost link says, by the link.</summary>
    public string WifiLostText => CompositeTransport.LostMessage(IsOverBluetooth ? Usb.DeviceLinkKind.Bluetooth : Usb.DeviceLinkKind.Wifi);

    /// <summary>The conflict line, naming the unit when its name is known
    /// (read from it here before, or advertised on the network).</summary>
    public string? WifiConflictMessage
    {
        get
        {
            if (WifiConflict is not { } c) return null;
            var name = _knownDeviceNames.TryGetValue(c.Serial, out var known) && known.Length > 0 ? known
                : _device.AvailableDevicesList.FirstOrDefault(d => d.Serial == c.Serial)?.RemoteName;
            return c.Message(name);
        }
    }

    private int _linkNoticeSerial;

    private void SubscribeWifiLink()
    {
        var composite = Composite;
        if (composite == null) return;
        composite.WifiStatusChanged += (_, _) => _dispatcher.TryEnqueue(RefreshWifiLink);
        composite.LinkNoticePosted += (_, notice) => _dispatcher.TryEnqueue(() => ShowLinkNotice(notice));
        composite.LastAttachedChanged += (_, serial) => _dispatcher.TryEnqueue(() =>
        {
            AppSettings.Instance.LastAttachedSerial = serial;
            AppSettings.Instance.Save();
        });
        DeviceNamesChanged += () => { if (WifiConflict != null) OnPropertyChanged(WifiLinkProperty); };
    }

    /// <summary>Re-read the link state. UI thread.</summary>
    private void RefreshWifiLink()
    {
        var composite = Composite;
        WifiLinkLiveness = composite?.WifiLiveness ?? WifiLiveness.Idle;
        WifiLinkHost = composite?.WifiHost;
        WifiLinkProblem = composite?.WifiAccessProblem;
        WifiConflict = composite?.WifiConflict;
        OnPropertyChanged(WifiLinkProperty);
    }

    /// <summary>The selected device's link may have changed (a pick, a move
    /// to USB). UI thread.</summary>
    private void OnDeviceLinkChanged()
    {
        OnPropertyChanged(nameof(IsOverWifi));
        OnPropertyChanged(nameof(IsOverBluetooth));
        OnPropertyChanged(nameof(IsLocalUsb));
        OnPropertyChanged(nameof(BluetoothWritable));
        OnPropertyChanged(nameof(CanEnterBootloader));
        OnPropertyChanged(nameof(FirmwareInstallAvailable));
        OnPropertyChanged(nameof(CanErase));
        OnPropertyChanged(WirelessProperty);
        RefreshWifiLink();
    }

    private void ShowLinkNotice(LinkChangeNotice notice)
    {
        int serial = ++_linkNoticeSerial;
        LinkNotice = notice;
        OnPropertyChanged(WifiLinkProperty);
        _ = Task.Delay(LinkChangeNotice.Duration).ContinueWith(_ => _dispatcher.TryEnqueue(() =>
        {
            if (serial != _linkNoticeSerial) return;
            LinkNotice = null;
            OnPropertyChanged(WifiLinkProperty);
        }), TaskScheduler.Default);
    }

    /// <summary>True when Take Control would move the view model off the
    /// device it is connected to (the conflict is for another board), so the
    /// usual checks before a switch apply.</summary>
    public bool TakeWifiControlSwitchesDevice =>
        WifiConflict is { } c && IsDeviceConnected
        && !string.Equals(_device.SelectedDeviceInfo?.Serial, c.Serial, StringComparison.OrdinalIgnoreCase);

    /// <summary>Take Control of the conflict's device: the other controller is
    /// disconnected and this PC connects. No confirmation of the takeover: the
    /// notice already names who is disconnected, and the button's tooltip
    /// repeats it. Leaving a connected device asks about unsaved presets
    /// first, as any switch does (the window checks staged Settings).</summary>
    public async Task TakeWifiControlAsync()
    {
        if (WifiConflict is not { } conflict || Composite is not { } composite) return;
        if (TakeWifiControlSwitchesDevice)
        {
            if (!await ConfirmLeavingDeviceAsync()) return;
            PrepareForDeviceSwitch();
        }
        _ = Task.Run(() => composite.TakeWifiControl(conflict.Serial));
    }
}
