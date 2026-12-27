using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Which input sources the device has and offers, and switching between them.
/// INPUT.SOURCES is the one authority: read once per connection, then kept by
/// event 0x16 (the device sends none at start-up). If that read fails, the
/// separate input settings stand in for it.
/// </summary>
public partial class MainViewModel
{
    private static readonly InputSource[] SourceMenuOrder =
    {
        InputSource.Usb, InputSource.Spdif, InputSource.Spdif2, InputSource.Spdif3, InputSource.Spdif4,
        InputSource.I2s, InputSource.Adat, InputSource.Bluetooth, InputSource.AirPlay, InputSource.Vban,
    };

    /// <summary>How long the picker shows a requested source the device has not switched to.</summary>
    private static readonly TimeSpan SourceRequestExpiry = TimeSpan.FromSeconds(3);

    /// <summary>The settings <see cref="MasksFromSettings"/> reads.</summary>
    private static readonly HashSet<string> SourceSettingNames = new()
    {
        nameof(MultiSpdifSupported), nameof(SpdifInputCount), nameof(SpdifRxEnabled), nameof(InputI2sSupported),
        nameof(I2sInputEnabled), nameof(AdatInputSupported), nameof(AdatInputEnabled), nameof(AdatInputPin), BluetoothProperty,
    };

    private InputSourceMasks? _inputSourceMasks;   // the device's own
    private bool _inputSourcesUnread;
    // Counts the events, so a read that was out when one arrived drops its older answer.
    private int _inputSourcesEvents;

    // The source the user last picked, until the device's notification for it
    // arrives. UI thread only.
    private InputSource? _requestedInputSource;

    /// <summary>What the picker shows: a switch still under way, else the live source.</summary>
    public InputSource ShownInputSource => _requestedInputSource ?? ActiveInputSource;

    /// <summary>The sources offered for selection, in menu order. The live one
    /// stays listed whatever its switch says, so the picker always shows what is playing.</summary>
    public IReadOnlyList<InputSource> InputSourceOptions =>
        SourceMenuOrder.Where(s => InputSourceSelectable(s) || s == ActiveInputSource).ToList();

    /// <summary>The offered sources the device keeps a name for; AirPlay and VBAN have none.</summary>
    public IReadOnlyList<InputSource> NameableInputSources =>
        InputSourceOptions.Where(s => (int)s <= DeviceNameText.MaxSourceId).ToList();

    /// <summary>The device would accept <paramref name="source"/> now.</summary>
    public bool InputSourceSelectable(InputSource source) => CurrentSourceMasks.IsSelectable((int)source);

    public bool InputSourceExists(InputSource source) => CurrentSourceMasks.Exists((int)source);

    private InputSourceMasks CurrentSourceMasks => _inputSourceMasks ?? (_inputSourcesUnread ? MasksFromSettings : default);

    private InputSourceMasks MasksFromSettings => InputSourceMasks.FromSettings(
        MultiSpdifSupported ? SpdifInputCount : 1,
        !SpdifRxEnabled ? 0 : MultiSpdifSupported ? SpdifEnabledCount : 1,
        InputI2sSupported ? I2sInputEnabled : null,
        AdatInputSupported ? AdatInputEnabled && AdatInputPin != 0xFF : null,
        _wirelessSources);

    /// <summary><see cref="InputSourceSelectable"/> asked of the device, for a
    /// caller that has just switched inputs on: the event for that is still on its way.</summary>
    public async Task<bool> CheckInputSourceSelectableAsync(InputSource source) =>
        await Task.Run(FetchInputSourceMasks) is { } masks
            ? masks.IsSelectable((int)source)
            : InputSourceSelectable(source);

    /// <summary>Blocks: call off the UI thread.</summary>
    private InputSourceMasks? FetchInputSourceMasks()
    {
        ulong generation = _device.Generation;
        int events = Volatile.Read(ref _inputSourcesEvents);
        var read = _device.GetInputSourceMasks();
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.Generation != generation || !IsDeviceConnected || Volatile.Read(ref _inputSourcesEvents) != events) return;
            if (read is { } masks) ApplyInputSourceMasks(masks);
            else if (_inputSourceMasks == null && !_inputSourcesUnread)
            {
                _inputSourcesUnread = true;
                OnPropertyChanged(nameof(InputSourceOptions));
            }
        });
        return read;
    }

    private void ApplyInputSourceMasks(InputSourceMasks? masks)
    {
        if (_inputSourceMasks == masks && !_inputSourcesUnread) return;
        _inputSourceMasks = masks;
        _inputSourcesUnread = false;
        OnPropertyChanged(nameof(InputSourceOptions));
    }

    /// <summary>
    /// Switch the input source. The device defers the switch and mutes for its
    /// duration, and its notification brings the new source and that source's
    /// user volume together, so nothing is assigned ahead of it here.
    /// </summary>
    public async Task SetInputSourceAsync(InputSource source)
    {
        if (!IsDeviceConnected || !InputSourceSupported) return;
        _requestedInputSource = source;
        var status = await Task.Run(() => RequestInputSource(source));
        if (status != LinkStatus.Ok) DropSourceRequest(source);
        else _ = ExpireSourceRequestAsync(source);
    }

    private async Task ExpireSourceRequestAsync(InputSource source)
    {
        await Task.Delay(SourceRequestExpiry);
        DropSourceRequest(source);
    }

    private void DropSourceRequest(InputSource source)
    {
        if (_requestedInputSource != source) return;
        _requestedInputSource = null;
        InputSourceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Asks the device for a source and words a refusal, a wireless
    /// one's by name: it was switched off since the picker offered it (another
    /// console, a reset). Blocks.</summary>
    private LinkStatus RequestInputSource(InputSource source)
    {
        var status = _device.SetInputSource(source);
        if (status == LinkStatus.Ok) return status;
        DeviceRefusal.Post(new VendorRefusal(VC.INPUT.SOURCE, 0, status));
        if (status == LinkStatus.VcState)
        {
            if (WirelessSources.RowOf((int)source) is { } row)
            {
                DeviceRefusal.Show(WirelessSources.SourceOffMessage(row));
                FetchBluetooth();
            }
            FetchInputSourceMasks();
        }
        return status;
    }

    private void SubscribeInputSources()
    {
        _device.InputSourcesNotified += (_, masks) =>
        {
            Interlocked.Increment(ref _inputSourcesEvents);
            _dispatcher.TryEnqueue(() => ApplyInputSourceMasks(masks));
        };
        PropertyChanged += (_, e) =>
        {
            if (_inputSourcesUnread && e.PropertyName is { } name && SourceSettingNames.Contains(name))
                OnPropertyChanged(nameof(InputSourceOptions));
        };
    }

    private void ResetInputSources()
    {
        _requestedInputSource = null;
        ApplyInputSourceMasks(null);
    }
}
