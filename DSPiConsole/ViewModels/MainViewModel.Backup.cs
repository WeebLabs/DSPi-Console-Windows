using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using Microsoft.UI.Dispatching;

namespace DSPiConsole.ViewModels;

/// <summary>
/// What a device backup and restore (DeviceBackupService) needs from the view
/// model. A backup reads the view model straight after a load, and a restore
/// saves a preset straight after applying one, so each of these returns only
/// once the device has done it and the view model shows the result.
///
/// All of these are called on the UI thread, and none takes the device lock:
/// the caller holds it for the whole backup or restore.
/// </summary>
public partial class MainViewModel
{
    // ── App-wide gate ───────────────────────────────────────────────────

    /// <summary>
    /// A device backup or restore is running (DeviceBackupService). The rest
    /// of the app stays inert meanwhile (the main window disables its other
    /// windows and turns its shortcuts away), so nothing else writes to the
    /// device, saves, or changes what a step is about to capture. The run's
    /// own writes go through the ordinary setters and are not blocked by it.
    /// </summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _deviceFlowRunning;

    /// <summary>Sets <see cref="DeviceFlowRunning"/> until disposed. UI thread.</summary>
    internal IDisposable BeginDeviceFlow()
    {
        DeviceFlowRunning = true;
        _flowGeneration = _device.Generation;
        return new FlowScope(this);
    }

    private ulong _flowGeneration;

    /// <summary>The device the running backup or restore works on is still
    /// connected, and was all the time: after a break it may be another one, or
    /// have gone back to its stored settings.</summary>
    internal bool FlowDeviceConnected => _device.IsConnected && _device.Generation == _flowGeneration;

    private sealed class FlowScope : IDisposable
    {
        private MainViewModel? _vm;
        public FlowScope(MainViewModel vm) => _vm = vm;

        public void Dispose()
        {
            if (_vm == null) return;
            _vm.DeviceFlowRunning = false;
            _vm = null;
        }
    }

    // ── Settle points ───────────────────────────────────────────────────

    /// <summary>True when the device is reached over Wi-Fi or a DSPi Link hub,
    /// where every round trip and every notification takes longer.</summary>
    internal bool IsNetworkLink => _device.IsRemote || _device.IsOverWifi;

    /// <summary>Resolves once every dispatcher item queued before it has run:
    /// Low priority runs only when nothing of normal priority is waiting.</summary>
    internal Task FlushDispatcherAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult()))
            tcs.TrySetResult();
        return tcs.Task;
    }

    /// <summary>
    /// Let the writes already made reach the device before the next step
    /// depends on them (a preset save stores the live state). The ordered
    /// write queue is drained; while <see cref="DeviceFlowRunning"/> it also
    /// carries the setters that otherwise send on their own task (master and
    /// user volume, bypass: <see cref="SendLoose"/>), so they are sent before
    /// this returns too. Then the pause gives the device's main loop time to
    /// apply what it was sent, and one GET goes out behind all of it. The pause
    /// is a judgement, not a guarantee: no command reports that the main loop
    /// has caught up.
    /// </summary>
    internal async Task QuiesceAsync(TimeSpan settle, CancellationToken ct)
    {
        await DeviceWriteAsync(static () => { });
        await Task.Delay(settle, ct);
        await DeviceWriteAsync(static () => { });
        await Task.Run(() => _device.GetPresetDirectory(), ct);
    }

    /// <summary>Read everything and show it.</summary>
    internal async Task<bool> RefetchSettledAsync()
    {
        bool ok = await Task.Run(() =>
        {
            bool fetched = FetchAll();
            if (fetched) FetchPresetInfo();
            return fetched;
        });
        await FlushDispatcherAsync();
        return ok;
    }

    // ── Preset operations that wait ─────────────────────────────────────

    /// <summary>
    /// Load a slot and return once the view model shows it in full. A preset
    /// that recalls its input switches to it on the device's main loop, after a
    /// fade, so everything is read again after <paramref name="sourceSettle"/>.
    /// <paramref name="afterLoad"/> runs before anything is read back.
    /// </summary>
    internal async Task<byte> LoadPresetSettledAsync(int slot, TimeSpan sourceSettle, Action? afterLoad = null)
    {
        byte status = await Task.Run(() => LoadPresetCore(slot, afterLoad));
        if (status != PresetResult.Ok) return status;
        await FlushDispatcherAsync();
        if (ActivePresetRecall.HasFlag(PresetRecall.Input) || WiringIsPresets)
        {
            await Task.Delay(sourceSettle);
            if (!await RefetchSettledAsync()) return PresetResult.FlashWriteError;
        }
        return status;
    }

    /// <summary>The live sound back to its defaults, shown by the view model.
    /// The device also ends the user mute.</summary>
    internal async Task<byte> ResetSoundSettledAsync(Action? afterReset = null)
    {
        byte status = await ResetSound(afterReset);
        await FlushDispatcherAsync();
        return status;
    }

    /// <summary>Empty a slot; the view model shows it.</summary>
    internal async Task<byte> DeletePresetSettledAsync(int slot, Action? afterDelete = null)
    {
        byte status = await DeletePreset(slot, afterDelete);
        await FlushDispatcherAsync();
        return status;
    }

    /// <summary>Save the live sound to a slot under this name, "" for none.</summary>
    internal async Task<byte> SavePresetSettledAsync(int slot, string name)
    {
        byte status = await Task.Run(() => SavePresetCore(slot, name));
        await FlushDispatcherAsync();
        return status;
    }

    /// <summary>What the active preset recalls, with its wiring in use. Null
    /// when done, else why not.</summary>
    internal async Task<string?> SetPresetRecallSettledAsync(PresetRecall recall)
    {
        if (ActivePresetRecall == recall) return null;
        string? problem = await Task.Run(() => SetPresetRecallCore(recall));
        await FlushDispatcherAsync();
        return problem;
    }

    // ── Device-global values ────────────────────────────────────────────

    /// <summary>Set the live master volume and wait for the write, behind any
    /// earlier write that would otherwise land after it.</summary>
    internal async Task<bool> SetMasterVolumeNowAsync(float db)
    {
        float send = db <= -127.5f ? -128f : MathF.Round(db, 1);
        ApplyFromDevice(() => MasterVolumeDb = send);
        bool ok = false;
        await DeviceWriteAsync(() => ok = _device.SetMasterVolume(send));
        return ok;
    }
}
