using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The Bluetooth input on radio builds (firmware 1.1.7; Mac 73767e5, ff1180d,
/// 891880c, 5b3fab0): the stored switches (RADIO.BT_CONFIG), the live state
/// (RADIO.BT_AUDIO_STATUS), Bluetooth as input source 7 and forgetting the
/// pairings. Gated on RADIO.PRESENCE: every 1.1.7 board has the RADIO page,
/// a plain Pico included. Writes are USB only (the firmware refuses them off
/// USB), and unapplied edits survive a refresh.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised (as a property name) when anything below changed.</summary>
    public const string BluetoothProperty = "Bluetooth";

    /// <summary>A radio is fitted and the firmware has the Bluetooth sink.</summary>
    [ObservableProperty]
    private bool _bluetoothInputSupported;

    /// <summary>The stored sink switch: the Bluetooth source's "input block".</summary>
    [ObservableProperty]
    private bool _bluetoothInputEnabled;

    private BluetoothConfig? _btStored;
    private BluetoothConfig? _btEdits;
    private string? _btEditsSerial;
    private BluetoothLive _btLive = BluetoothLive.None;

    public BluetoothConfig? BluetoothStored => _btStored;
    public BluetoothLive BluetoothLive => _btLive;

    /// <summary>What the controls show: the edits, else the stored config.</summary>
    public BluetoothConfig BluetoothDraft => _btEdits ?? _btStored ?? new BluetoothConfig();
    public bool BluetoothDirty => _btStored != null && _btEdits != null;

    /// <summary>A write or a pairing reset is under way.</summary>
    public bool BluetoothBusy { get; private set; }
    public bool BluetoothForgetting { get; private set; }

    /// <summary>The last write's failure, or null.</summary>
    public string? BluetoothError { get; private set; }

    /// <summary>The last outcome to show beside Apply ("Saved to the device"), or null.</summary>
    public (string Message, bool IsError)? BluetoothApplyStatus { get; private set; }

    /// <summary>Pairings were forgotten by the last reset.</summary>
    public bool BluetoothPairingsForgotten { get; private set; }

    /// <summary>Auto Switch predates control surface caps v23 (both shipped in
    /// 1.1.7 beta 3), and firmware without it refuses the bit; a device already
    /// holding the bit proves it knows it.</summary>
    public bool BluetoothAutoSwitchSupported => _csCaps?.CapsVersion >= 23 || _btStored?.AutoSwitch == true;

    /// <summary>Writes need local USB; over a hub or this PC's Wi-Fi the values show read-only.</summary>
    public bool BluetoothWritable => IsDeviceConnected && !_device.IsRemote && !_device.IsOverWifi;

    public bool BluetoothIsInputSource => ActiveInputSource == InputSource.Bluetooth;

    /// <summary>The firmware keeps the sink on while it is the source (VC_ERR_STATE).</summary>
    public bool BluetoothSinkHeld => BluetoothIsInputSource && _btStored?.Sink == true;

    /// <summary>A Wireless action (the wireless reset clears Bluetooth too) also locks it.</summary>
    public bool BluetoothLocked => !BluetoothWritable || BluetoothBusy || BluetoothForgetting || WirelessBusy;

    /// <summary>Read the switches and the live state. Blocks: call off the UI
    /// thread. <paramref name="discardEdits"/> drops unapplied edits (after a
    /// confirmed reset or a device change).</summary>
    public void FetchBluetooth(bool discardEdits = false)
    {
        var serial = _device.SelectedDeviceInfo?.Serial;
        BluetoothConfig? config = null;
        BluetoothLive? live = null;
        bool supported = false;
        if (IsDeviceConnected && _device.Implements(VC.RADIO.BT_CONFIG, get: true)
            && _device.GetRadioPresent() != false)
        {
            config = _device.GetBluetoothConfig();
            live = _device.GetBluetoothLive();
            supported = config != null;
        }
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial) return;
            bool wasSupported = BluetoothInputSupported;
            _btStored = config;
            _btLive = live ?? BluetoothLive.None;
            // Edits made for another device, or now matching the device, are no edits.
            if (discardEdits || config == null || _btEditsSerial != serial || _btEdits == config)
                _btEdits = null;
            BluetoothInputSupported = supported;
            BluetoothInputEnabled = config?.Sink == true;
            OnPropertyChanged(BluetoothProperty);
            if (wasSupported != supported) InputSourceNamesChanged?.Invoke();
        });
    }

    /// <summary>Only the live state (event 0x13, or the source changed).</summary>
    private void FetchBluetoothLive()
    {
        if (!BluetoothInputSupported) return;
        var serial = _device.SelectedDeviceInfo?.Serial;
        var live = _device.GetBluetoothLive();
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial || live == null || live == _btLive) return;
            _btLive = live;
            OnPropertyChanged(BluetoothProperty);
        });
    }

    /// <summary>Stage an edit. UI thread.</summary>
    public void EditBluetooth(BluetoothConfig value)
    {
        if (_btStored is not { } stored) return;
        _btEdits = value == stored ? null : value;
        _btEditsSerial = _device.SelectedDeviceInfo?.Serial;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
    }

    public void RevertBluetooth()
    {
        _btEdits = null;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
    }

    /// <summary>Store the draft. UI thread; the write runs off it.</summary>
    public async Task ApplyBluetoothAsync()
    {
        if (!BluetoothDirty || BluetoothBusy || !BluetoothWritable) return;
        var config = BluetoothDraft;
        if (!BluetoothAutoSwitchSupported) config = config with { AutoSwitch = false };
        BluetoothBusy = true;
        BluetoothError = null;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
        var status = await Task.Run(() => _device.SetBluetoothConfig(config.Raw));
        BluetoothBusy = false;
        if (status != LinkStatus.Ok)
            BluetoothError = !config.Sink && status == LinkStatus.VcState
                ? Bluetooth.InputSourceHoldsMessage
                : $"The device refused the change: {new VendorRefusal(VC.RADIO.BT_CONFIG, 0, status).Reason}.";
        BluetoothApplyStatus = BluetoothError is { } e ? (e, true) : ("Saved to the device", false);
        OnPropertyChanged(BluetoothProperty);
        await Task.Run(() => FetchBluetooth());
    }

    /// <summary>Forget every Bluetooth pairing (RADIO.WIFI_FORGET scope 2), then
    /// wait for the flash write and re-read. Ask the user first. UI thread.</summary>
    public async Task ForgetBluetoothPairingsAsync()
    {
        if (BluetoothLocked) return;
        BluetoothForgetting = true;
        BluetoothError = null;
        // An earlier Apply's "Saved to the device" would hide this one's error.
        BluetoothApplyStatus = null;
        BluetoothPairingsForgotten = false;
        OnPropertyChanged(BluetoothProperty);
        string? error = await Task.Run(() =>
        {
            var status = LinkStatus.VcBusy;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (attempt > 0) System.Threading.Thread.Sleep(100);
                status = _device.ForgetWireless(Bluetooth.ForgetPairings);
                if (status is not (LinkStatus.VcBusy or LinkStatus.Busy)) break;
            }
            if (status != LinkStatus.Ok)
                return $"The device refused the change: {new VendorRefusal(VC.RADIO.WIFI_FORGET, 0, status).Reason}.";
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsDeviceConnected)
                    return "The device was disconnected before the change finished. Reconnect it over USB and check this page.";
                if (_device.GetRadioWritePending() == false) return null;
                System.Threading.Thread.Sleep(100);
            }
            return "The device is still saving. Check this page again in a moment.";
        });
        BluetoothForgetting = false;
        BluetoothError = error;
        BluetoothPairingsForgotten = error == null;
        OnPropertyChanged(BluetoothProperty);
        // A confirmed reset replaces unapplied edits unless the device refused it.
        bool refused = error?.StartsWith("The device refused") == true;
        await Task.Run(() => FetchBluetooth(discardEdits: !refused));
    }

    /// <summary>Select Bluetooth as the source, wording the refusal when it was
    /// switched off since the picker offered it (another console, a reset).</summary>
    private void SetBluetoothSource()
    {
        var status = _device.SetInputSourceStatus(InputSource.Bluetooth);
        if (status == LinkStatus.Ok) return;
        DeviceRefusal.Post(new VendorRefusal(VC.INPUT.SOURCE, 0, status));
        if (status != LinkStatus.VcState) return;
        DeviceRefusal.Show(Bluetooth.SourceOffMessage);
        FetchBluetooth();
    }

    private void ResetBluetooth()
    {
        _btStored = null;
        _btEdits = null;
        _btLive = BluetoothLive.None;
        BluetoothError = null;
        BluetoothApplyStatus = null;
        BluetoothPairingsForgotten = false;
        BluetoothInputSupported = false;
        BluetoothInputEnabled = false;
        OnPropertyChanged(BluetoothProperty);
    }

    private void SubscribeBluetooth()
    {
        _device.BluetoothStateNotified += (_, _) => Task.Run(FetchBluetoothLive);
    }
}
