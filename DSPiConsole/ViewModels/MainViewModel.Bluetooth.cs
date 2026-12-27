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
/// Each change is written at once, over USB only (the firmware refuses it off
/// USB), and shows until a read has seen it.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised (as a property name) when anything below changed.</summary>
    public const string BluetoothProperty = "Bluetooth";

    /// <summary>A radio is fitted and the firmware has the Bluetooth sink.</summary>
    [ObservableProperty]
    private bool _bluetoothInputSupported;

    private WirelessSources? _wirelessSources;
    private BluetoothLive _btLive = BluetoothLive.None;

    /// <summary>Bluetooth's row as last read; null when the firmware was built without it.</summary>
    public WirelessSourceRow? BluetoothRow => _wirelessSources?.Built(WirelessSources.Bluetooth);

    /// <summary>The switches the device holds, or will once a queued write lands.</summary>
    public BluetoothConfig? BluetoothStored => BluetoothRow is { } row ? BluetoothConfig.FromRaw(row.InEffect) : null;
    public BluetoothLive BluetoothLive => _btLive;

    /// <summary>What the switches show: a write still under way, else the device's.</summary>
    public BluetoothConfig BluetoothShown =>
        BluetoothRow != null && _sourceWrites.Values.TryGetValue(WirelessSources.Bluetooth, out var wrote)
            ? BluetoothConfig.FromRaw(wrote) : BluetoothStored ?? new BluetoothConfig();

    /// <summary>A write is being sent, or the device has yet to store one.</summary>
    public bool BluetoothSaving => _sourceWrites.Values.ContainsKey(WirelessSources.Bluetooth) || BluetoothRow is { WriteQueued: true };

    public bool BluetoothForgetting { get; private set; }

    /// <summary>Why the last change or pairing reset failed, or null.</summary>
    public string? BluetoothError { get; private set; }

    /// <summary>Pairings were forgotten by the last reset.</summary>
    public bool BluetoothPairingsForgotten { get; private set; }

    public bool BluetoothAutoSwitchSupported => BluetoothRow?.Caps.HasFlag(WirelessSourceCaps.AutoSwitch) == true;

    /// <summary>Writes need local USB; over a hub or this PC's Wi-Fi the values show read-only.</summary>
    public bool BluetoothWritable => IsDeviceConnected && !_device.IsRemote && !_device.IsOverWifi;

    public bool BluetoothIsInputSource => ActiveInputSource == InputSource.Bluetooth;

    /// <summary>The firmware keeps the sink on while it is the source (VC_ERR_STATE).</summary>
    public bool BluetoothSinkHeld => BluetoothIsInputSource && BluetoothRow is { Enabled: true };

    /// <summary>A Wireless action (the wireless reset clears Bluetooth too) also locks it.</summary>
    public bool BluetoothLocked => !BluetoothWritable || BluetoothForgetting || WirelessBusy;

    /// <summary>Read the switches and the live state. Blocks: call off the UI thread.</summary>
    public void FetchBluetooth() => ReadBluetooth();

    /// <summary><see cref="FetchBluetooth"/>, returning whether the device still
    /// has a write of a wireless source's settings to store.</summary>
    private bool ReadBluetooth()
    {
        var serial = _device.SelectedDeviceInfo?.Serial;
        WirelessSources? sources = null;
        BluetoothLive? live = null;
        VbanStreamName? vbanName = null;
        int wroteRows = _sourceWrites.Clock, wroteName = _vbanNameWrites.Clock;
        if (IsDeviceConnected && _device.Implements(VC.RADIO.WL_SOURCES, get: true)
            && _device.GetRadioPresent() != false)
        {
            sources = _device.GetWirelessSources();
            live = _device.GetBluetoothLive();
            if (sources?.Built(WirelessSources.Vban) != null) vbanName = _device.GetVbanStreamName();
        }
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial) return;
            bool wasSupported = BluetoothInputSupported;
            _wirelessSources = sources;
            _btLive = live ?? BluetoothLive.None;
            BluetoothInputSupported = BluetoothStored != null;
            _vbanName = vbanName;
            if (sources != null) _sourceWrites.Reconcile(wroteRows);
            if (vbanName != null) _vbanNameWrites.Reconcile(wroteName);
            WifiInputsSupported = WifiInputs.IsShown;
            OnPropertyChanged(BluetoothProperty);
            if (wasSupported != BluetoothInputSupported) InputSourceNamesChanged?.Invoke();
        });
        return sources?.Rows.Any(r => r.WriteQueued) == true || vbanName?.WriteQueued == true;
    }

    /// <summary>The state changed (event 0x13, or the source changed): the row
    /// says why Bluetooth is the source and whether it is reachable, so it is
    /// read with the live status.</summary>
    private void FetchBluetoothLive()
    {
        if (BluetoothInputSupported || WifiInputsSupported) ReadBluetooth();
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

    /// <summary>Send a change of the switches. UI thread; the write runs off it.</summary>
    public async Task WriteBluetoothAsync(BluetoothConfig config)
    {
        if (BluetoothRow is not { } row || config == BluetoothShown || BluetoothLocked) return;
        byte settings = (byte)(config.Raw & row.WritableBits);
        BluetoothError = null;
        int ticket = _sourceWrites.Begin(WirelessSources.Bluetooth, settings);
        await SendWirelessSourceWriteAsync(async current =>
        {
            if (await WriteSourceAsync(WirelessSources.Bluetooth, settings, ticket, current) is { } refusal)
                BluetoothError = refusal;
            if (current()) await Task.Run(FetchInputSourceMasks);   // the picker offers only sources that are on
        });
    }

    /// <summary>Forget every Bluetooth pairing (RADIO.WIFI_FORGET scope 2), then
    /// wait for the flash write and re-read. Ask the user first. UI thread.</summary>
    public async Task ForgetBluetoothPairingsAsync()
    {
        if (BluetoothLocked) return;
        BluetoothForgetting = true;
        BluetoothError = null;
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
                return RefusedText(VC.RADIO.WIFI_FORGET, status);
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsDeviceConnected)
                    return WirelessFailure.Of(WirelessErrorKind.Disconnected).UserMessage;
                if (_device.GetRadioWritePending() == false) return null;
                System.Threading.Thread.Sleep(100);
            }
            return WirelessFailure.Of(WirelessErrorKind.StillSaving).UserMessage;
        });
        BluetoothForgetting = false;
        BluetoothError = error;
        BluetoothPairingsForgotten = error == null;
        OnPropertyChanged(BluetoothProperty);
        await Task.Run(FetchBluetooth);
    }

    private void ResetBluetooth()
    {
        _wirelessSources = null;
        _btLive = BluetoothLive.None;
        BluetoothError = null;
        BluetoothPairingsForgotten = false;
        BluetoothInputSupported = false;
        ResetWifiInputs();
        OnPropertyChanged(BluetoothProperty);
    }

    private void SubscribeBluetooth()
    {
        _device.BluetoothStateNotified += (_, _) => Task.Run(FetchBluetoothLive);
    }
}
