using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The Wi-Fi inputs (AirPlay and VBAN): their rows of RADIO.WL_SOURCES and
/// VBAN's stream name, read together with Bluetooth's row. Each change is
/// written at once, over USB only, and shows until a read has seen it.
/// Changes are announced with <see cref="BluetoothProperty"/>. UI thread.
/// </summary>
public partial class MainViewModel
{
    /// <summary>The device can take some Wi-Fi protocol as its input.</summary>
    [ObservableProperty]
    private bool _wifiInputsSupported;

    private VbanStreamName? _vbanName;
    private readonly PendingWrites<byte> _wifiInputWrites = new();
    private readonly PendingWrites<string> _vbanNameWrites = new();
    private readonly DeviceWriteQueue _wifiInputWriter = new();
    private int _wifiInputsWriting;

    /// <summary>The name to show, null when the device reports none.</summary>
    private string? ShownVbanName => _vbanName == null ? null : _vbanNameWrites.Values.GetValueOrDefault(0, _vbanName.InEffect);

    public WifiInputs WifiInputs => new(_wirelessSources, _wifiInputWrites.Values, (int)ActiveInputSource, ShownVbanName);

    /// <summary>A write is being sent, or the device has yet to store one.</summary>
    public bool WifiInputsSaving => _wifiInputsWriting > 0 || _vbanName?.WriteQueued == true
        || WifiInputs.Items.Any(i => i.WriteQueued);

    /// <summary>The first refused row write, shown under its own row.</summary>
    public (int Index, string Message)? WifiInputsError { get; private set; }
    public string? VbanNameError { get; private set; }

    /// <summary>A wireless reset clears these too, so it locks them.</summary>
    public bool WifiInputsLocked => !BluetoothWritable || WirelessBusy;

    /// <summary>Changes with each connection, so text typed for one device is not stored in the next.</summary>
    public ulong ConnectionGeneration => _device.Generation;

    public async Task WriteWifiInputsAsync(IReadOnlyList<(int Index, byte Settings)> writes)
    {
        if (writes.Count == 0 || WifiInputsLocked) return;
        WifiInputsError = null;
        var tickets = writes.Select(w => _wifiInputWrites.Begin(w.Index, w.Settings)).ToList();
        await SendWifiInputWriteAsync(async current =>
        {
            for (int i = 0; i < writes.Count; i++)
            {
                var (index, settings) = writes[i];
                var status = await Task.Run(() => current() ? _device.SetWirelessSource(index, settings) : LinkStatus.NoDevice);
                _wifiInputWrites.Finish(index, tickets[i], status == LinkStatus.Ok);
                if (status != LinkStatus.Ok && current())
                    WifiInputsError ??= (index, WirelessSources.RefusalText(status, index,
                        turningOff: (settings & WirelessSources.EnabledBit) == 0) ?? RefusedText(VC.RADIO.WL_SOURCES, status));
            }
            if (current()) await Task.Run(FetchInputSourceMasks);   // the picker offers only sources that are on
        });
    }

    /// <summary>Store the stream name VBAN's auto switch takes; empty is none.</summary>
    public async Task WriteVbanNameAsync(string name)
    {
        name = VbanStreamName.Typed(name);
        if (ShownVbanName is not { } shown || name == shown || WifiInputsLocked) return;
        VbanNameError = null;
        int ticket = _vbanNameWrites.Begin(0, name);
        await SendWifiInputWriteAsync(async current =>
        {
            var status = await Task.Run(() => current() ? _device.SetVbanStreamName(name) : LinkStatus.NoDevice);
            _vbanNameWrites.Finish(0, ticket, status == LinkStatus.Ok);
            if (status != LinkStatus.Ok && current())
                VbanNameError = status == LinkStatus.VcUnsupported
                    ? WirelessSources.RefusalText(status, WirelessSources.Vban, turningOff: false)
                    : RefusedText(VC.RADIO.VBAN_NAME, status);
        });
    }

    private async Task SendWifiInputWriteAsync(Func<Func<bool>, Task> send)
    {
        _wifiInputsWriting++;
        OnPropertyChanged(BluetoothProperty);
        try { await _wifiInputWriter.RunAsync(() => IsDeviceConnected ? _device.Generation : null, send); }
        finally
        {
            _wifiInputsWriting--;
            OnPropertyChanged(BluetoothProperty);
        }
        await Task.Run(() =>
        {
            if (ReadBluetooth()) FollowBluetoothWrite();
        });
    }

    private static string RefusedText(VendorCommand command, LinkStatus status) =>
        $"The device refused the change: {new VendorRefusal(command, 0, status).Reason}.";

    private void ResetWifiInputs()
    {
        _vbanName = null;
        _wifiInputWrites.Clear();
        _vbanNameWrites.Clear();
        WifiInputsError = null;
        VbanNameError = null;
        WifiInputsSupported = false;
    }
}
