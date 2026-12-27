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
/// The Bluetooth input on radio builds (firmware 1.1.7): its switches (the
/// Bluetooth row of RADIO.WL_SOURCES), the live state (RADIO.BT_AUDIO_STATUS),
/// Bluetooth as input source 7 and forgetting the pairings. Gated on
/// RADIO.PRESENCE: every 1.1.7 board has the RADIO page, a plain Pico included.
/// Writes are USB only (the firmware refuses them off USB), and unapplied edits
/// survive a refresh.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised (as a property name) when anything below changed.</summary>
    public const string BluetoothProperty = "Bluetooth";

    /// <summary>A radio is fitted and the firmware has the Bluetooth sink.</summary>
    [ObservableProperty]
    private bool _bluetoothInputSupported;

    /// <summary>The sink switch: the Bluetooth source's "input block".</summary>
    [ObservableProperty]
    private bool _bluetoothInputEnabled;

    private WirelessSources? _wirelessSources;
    private BluetoothConfig? _btEdits;
    private string? _btEditsSerial;
    private BluetoothLive _btLive = BluetoothLive.None;

    /// <summary>Bluetooth's row as last read; null when the firmware was built without it.</summary>
    public WirelessSourceRow? BluetoothRow => _wirelessSources?.Built(WirelessSources.Bluetooth);

    /// <summary>The switches the device holds, or will once a queued write lands.</summary>
    public BluetoothConfig? BluetoothStored => BluetoothRow is { } row ? BluetoothConfig.FromRaw(row.InEffect) : null;
    public BluetoothLive BluetoothLive => _btLive;

    /// <summary>What the controls show: the edits, else the device's switches.</summary>
    public BluetoothConfig BluetoothDraft => _btEdits ?? BluetoothStored ?? new BluetoothConfig();
    public bool BluetoothDirty => _btEdits != null && BluetoothRow != null;

    /// <summary>A write or a pairing reset is under way.</summary>
    public bool BluetoothBusy { get; private set; }
    public bool BluetoothForgetting { get; private set; }

    /// <summary>The last write's failure, or null.</summary>
    public string? BluetoothError { get; private set; }

    /// <summary>The last outcome to show beside Apply ("Saved to the device"), or null.</summary>
    public (string Message, bool IsError)? BluetoothApplyStatus { get; private set; }

    /// <summary>Pairings were forgotten by the last reset.</summary>
    public bool BluetoothPairingsForgotten { get; private set; }

    public bool BluetoothAutoSwitchSupported => BluetoothRow?.Caps.HasFlag(WirelessSourceCaps.AutoSwitch) == true;

    /// <summary>Writes need local USB; over a hub or this PC's Wi-Fi the values show read-only.</summary>
    public bool BluetoothWritable => IsDeviceConnected && !_device.IsRemote && !_device.IsOverWifi;

    public bool BluetoothIsInputSource => ActiveInputSource == InputSource.Bluetooth;

    /// <summary>The firmware keeps the sink on while it is the source (VC_ERR_STATE).</summary>
    public bool BluetoothSinkHeld => BluetoothIsInputSource && BluetoothRow is { Enabled: true };

    /// <summary>A Wireless action (the wireless reset clears Bluetooth too) also locks it.</summary>
    public bool BluetoothLocked => !BluetoothWritable || BluetoothBusy || BluetoothForgetting || WirelessBusy;

    /// <summary>Read the switches and the live state. Blocks: call off the UI
    /// thread. <paramref name="discardEdits"/> drops unapplied edits (after a
    /// confirmed reset or a device change).</summary>
    public void FetchBluetooth(bool discardEdits = false)
    {
        ReadBluetooth(discardEdits);
    }

    /// <summary><see cref="FetchBluetooth"/>, returning whether the device still
    /// has a write of these switches to store.</summary>
    private bool ReadBluetooth(bool discardEdits = false)
    {
        var serial = _device.SelectedDeviceInfo?.Serial;
        WirelessSources? sources = null;
        BluetoothLive? live = null;
        if (IsDeviceConnected && _device.Implements(VC.RADIO.WL_SOURCES, get: true)
            && _device.GetRadioPresent() != false)
        {
            sources = _device.GetWirelessSources();
            live = _device.GetBluetoothLive();
        }
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial) return;
            bool wasSupported = BluetoothInputSupported;
            _wirelessSources = sources;
            _btLive = live ?? BluetoothLive.None;
            // Edits made for another device, or now matching the device, are no edits.
            var stored = BluetoothStored;
            if (discardEdits || stored == null || _btEditsSerial != serial || _btEdits == stored)
                _btEdits = null;
            BluetoothInputSupported = stored != null;
            BluetoothInputEnabled = stored?.Sink == true;
            OnPropertyChanged(BluetoothProperty);
            if (wasSupported != BluetoothInputSupported) InputSourceNamesChanged?.Invoke();
        });
        return sources?.Built(WirelessSources.Bluetooth) is { WriteQueued: true };
    }

    /// <summary>The state changed (event 0x13, or the source changed): the row
    /// says why Bluetooth is the source and whether it is reachable, so it is
    /// read with the live status.</summary>
    private void FetchBluetoothLive()
    {
        if (BluetoothInputSupported) ReadBluetooth();
    }

    /// <summary>After a write, reads again while the device has yet to store
    /// it, so the page's "Saving" ends on its own.</summary>
    private void FollowBluetoothWrite()
    {
        for (int i = 0; i < 24; i++)
        {
            System.Threading.Thread.Sleep(250);
            if (!IsDeviceConnected || !ReadBluetooth()) return;
        }
    }

    /// <summary>Stage an edit. UI thread.</summary>
    public void EditBluetooth(BluetoothConfig value)
    {
        if (BluetoothStored is not { } stored) return;
        _btEdits = value == stored ? null : value;
        _btEditsSerial = _device.SelectedDeviceInfo?.Serial;
        BluetoothError = null;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
    }

    public void RevertBluetooth()
    {
        _btEdits = null;
        BluetoothError = null;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
    }

    /// <summary>Store the draft. UI thread; the write runs off it.</summary>
    public async Task ApplyBluetoothAsync()
    {
        if (!BluetoothDirty || BluetoothBusy || !BluetoothWritable || BluetoothRow is not { } row) return;
        var config = BluetoothDraft;
        byte settings = (byte)(config.Raw & row.WritableBits);
        BluetoothBusy = true;
        BluetoothError = null;
        BluetoothApplyStatus = null;
        OnPropertyChanged(BluetoothProperty);
        // Read back before the outcome shows, so it does not say saved while the write is queued.
        var (status, queued) = await Task.Run(() =>
        {
            var result = _device.SetWirelessSource(WirelessSources.Bluetooth, settings);
            return (result, ReadBluetooth());
        });
        BluetoothBusy = false;
        if (status != LinkStatus.Ok)
            BluetoothError = WirelessSources.RefusalText(status, WirelessSources.Bluetooth, turningOff: !config.Sink)
                ?? $"The device refused the change: {new VendorRefusal(VC.RADIO.WL_SOURCES, 0, status).Reason}.";
        BluetoothApplyStatus = BluetoothError is { } e ? (e, true) : ("Saved to the device", false);
        OnPropertyChanged(BluetoothProperty);
        if (queued) await Task.Run(FollowBluetoothWrite);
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
        _wirelessSources = null;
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
