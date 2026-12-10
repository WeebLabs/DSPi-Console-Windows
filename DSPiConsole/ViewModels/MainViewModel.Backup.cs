using System.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using Microsoft.UI.Dispatching;

namespace DSPiConsole.ViewModels;

/// <summary>
/// What a device backup and restore (DeviceBackupService) needs from the view
/// model that the interactive preset commands don't give. Those return as
/// soon as the device has queued a request; these return only once the device
/// has done it and the view model shows the result, because a backup reads the
/// view model straight after a load, and a restore writes a preset straight
/// after applying one.
///
/// A preset load is finished when the re-read that its BULK_INVALIDATED starts
/// has landed. The firmware applies a load on its main loop (after the fade
/// and any DAC mute hold), then sends PRESET_LOADED(slot) and BULK_INVALIDATED
/// (source PRESET), in that order (flash_storage.c preset_load). The handler in
/// MainViewModel.cs notes each BULK_INVALIDATED on the notify thread, with the
/// slot of the last PRESET_LOADED, and reports here once its re-read has been
/// applied on the UI thread. LoadPreset's own fixed 100 ms read is not used:
/// it can run before the main loop has applied the load.
///
/// All of these are called on the UI thread, and none takes the device lock:
/// the caller holds it for the whole backup or restore.
/// </summary>
public partial class MainViewModel
{
    private sealed class BulkWait
    {
        public required ParamSource Source { get; init; }
        /// <summary>The slot a preset load must report, or -1 for any.</summary>
        public required int Slot { get; init; }
        /// <summary>Only a BULK_INVALIDATED that arrived after this counts.</summary>
        public required long After { get; init; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct BulkArrival(ParamSource Source, long Seq, int LoadedSlot);

    private readonly object _bulkWaitLock = new();
    private readonly List<BulkWait> _bulkWaits = new();
    private long _bulkArrivalSeq;
    private int _lastPresetLoadedSlot = -1;

    /// <summary>Loads the device accepted whose caller stopped waiting
    /// (cancelled, or timed out) before their re-read landed, oldest first.
    /// Their waits stay registered, so the arrival each causes is taken by it
    /// and not by a load of the same slot sent after it.</summary>
    private readonly List<BulkWait> _orphanedLoads = new();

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
        return new FlowScope(this);
    }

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

    /// <summary>Called once from the constructor.</summary>
    private void SubscribeBackup()
    {
        // Raised on the notify thread just before the BULK_INVALIDATED that
        // follows it, so the arrival noted for that event carries this slot.
        _device.PresetLoadedNotified += (_, slot) => Volatile.Write(ref _lastPresetLoadedSlot, slot);

        // A board that goes away fails every wait at once rather than leaving
        // the backup to run into its timeout.
        _device.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DspDevice.IsConnected) && !_device.IsConnected)
                FailBulkWaits(new IOException("The device disconnected."));
        };
    }

    private BulkArrival NoteBulkInvalidated(ParamSource source) =>
        new(source, Interlocked.Increment(ref _bulkArrivalSeq), Volatile.Read(ref _lastPresetLoadedSlot));

    /// <summary>A BULK_INVALIDATED's re-read has been applied (UI thread).</summary>
    private void CompleteBulkRefetch(BulkArrival arrival, bool fetched)
    {
        List<BulkWait> done;
        lock (_bulkWaitLock)
        {
            done = _bulkWaits.FindAll(w => arrival.Seq > w.After && arrival.Source == w.Source
                                           && (w.Slot < 0 || w.Slot == arrival.LoadedSlot));
            // One load, one arrival: the earliest wait takes it. Two waits
            // for a load are only ever registered when an earlier load was
            // abandoned in flight, and its arrival must not vouch for the
            // load sent after it.
            if (arrival.Source == ParamSource.Preset && done.Count > 1) done.RemoveRange(1, done.Count - 1);
            foreach (var w in done) _bulkWaits.Remove(w);
        }
        foreach (var w in done) w.Done.TrySetResult(fetched);
    }

    private void FailBulkWaits(Exception error)
    {
        List<BulkWait> all;
        lock (_bulkWaitLock)
        {
            all = new List<BulkWait>(_bulkWaits);
            _bulkWaits.Clear();
            _orphanedLoads.Clear();
        }
        foreach (var w in all) w.Done.TrySetException(error);
    }

    /// <summary>
    /// Wait (up to <paramref name="timeout"/>, never cancelled) for a load
    /// that was abandoned in flight to land, rather than send the same load
    /// again and have the first one land over what comes after it. Landed is
    /// true with the slot it loaded once it has landed and been read back
    /// (Slot -1 when none was in flight), false when it was not read back or
    /// did not land in time. One that did not land stays registered, so it
    /// still cannot satisfy a later load's wait.
    /// </summary>
    internal async Task<(bool Landed, int Slot)> DrainOrphanedLoadAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        bool landed = true;
        int slot = -1;
        while (true)
        {
            BulkWait? orphan;
            lock (_bulkWaitLock) orphan = _orphanedLoads.Count > 0 ? _orphanedLoads[0] : null;
            if (orphan == null) break;
            try
            {
                var left = deadline - DateTime.UtcNow;
                bool fetched = await orphan.Done.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                lock (_bulkWaitLock) _orphanedLoads.Remove(orphan);
                landed = fetched;
                slot = orphan.Slot;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                return (false, orphan.Slot);
            }
        }
        if (slot >= 0) await FlushDispatcherAsync();
        return (landed, slot);
    }

    /// <summary>At the end of a run: stop holding loads that never landed.
    /// Should one land later, it is a re-read like any other.</summary>
    internal void ForgetOrphanedLoads()
    {
        lock (_bulkWaitLock)
        {
            foreach (var orphan in _orphanedLoads) _bulkWaits.Remove(orphan);
            _orphanedLoads.Clear();
        }
    }

    /// <summary>Registered before the request is sent, so the event it causes
    /// can't arrive first and be missed.</summary>
    private BulkWait RegisterBulkWait(ParamSource source, int slot)
    {
        lock (_bulkWaitLock)
        {
            // A PRESET_LOADED from before this request must not vouch for the
            // BULK_INVALIDATED this one causes.
            if (source == ParamSource.Preset) Volatile.Write(ref _lastPresetLoadedSlot, -1);
            var wait = new BulkWait { Source = source, Slot = slot, After = Interlocked.Read(ref _bulkArrivalSeq) };
            _bulkWaits.Add(wait);
            return wait;
        }
    }

    private void RemoveBulkWait(BulkWait wait)
    {
        lock (_bulkWaitLock) _bulkWaits.Remove(wait);
    }

    private static async Task AwaitBulkWaitAsync(BulkWait wait, TimeSpan timeout, CancellationToken ct, string what)
    {
        bool fetched;
        try
        {
            fetched = await wait.Done.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The device did not confirm {what} within {timeout.TotalSeconds:0} seconds.");
        }
        if (!fetched)
            throw new IOException($"The device's settings could not be read back after {what}.");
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
    /// depends on them (a preset save snapshots the live state). The ordered
    /// write queue is drained; while <see cref="DeviceFlowRunning"/> it also
    /// carries the setters that otherwise send on their own task (master and
    /// user volume, bypass, LG Sound Sync: <see cref="SendLoose"/>), so they
    /// are sent before this returns too. Then the pause gives the device's
    /// main loop time to apply what it was sent, and one GET goes out behind
    /// all of it. The pause is a judgement, not a guarantee: no command
    /// reports that the main loop has caught up.
    /// </summary>
    internal async Task QuiesceAsync(TimeSpan settle, CancellationToken ct)
    {
        await DeviceWriteAsync(static () => { });
        await Task.Delay(settle, ct);
        await DeviceWriteAsync(static () => { });
        await Task.Run(() => _device.GetPresetDirectory(), ct);
    }

    /// <summary>Re-run the unsaved-changes check, for after an apply that may
    /// have overlapped a re-read with the check suppressed.</summary>
    internal void RecheckDirty() => CheckDirty();

    /// <summary>Poll the preset directory until <paramref name="done"/> holds.
    /// Flash writes are deferred to the device's main loop, and the directory
    /// is the one place their completion shows.</summary>
    internal async Task<bool> WaitForDirectoryAsync(Func<PresetDirectoryInfo, bool> done, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (!_device.IsConnected) throw new IOException("The device disconnected.");
            if (await Task.Run(() => _device.GetPresetDirectory(), ct) is { } dir && done(dir)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(IsNetworkLink ? 100 : 25, ct);
        }
    }

    /// <summary>Wait until the view model shows <paramref name="source"/> as
    /// the active input. Source switches land after the change that asked for
    /// them, and the view model learns of them only from a notification.</summary>
    internal async Task<bool> WaitForInputSourceAsync(InputSource source, TimeSpan timeout, CancellationToken ct)
    {
        if (ActiveInputSource == source) return true;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(ActiveInputSource) && ActiveInputSource == source) tcs.TrySetResult();
        };
        PropertyChanged += handler;
        try
        {
            await tcs.Task.WaitAsync(timeout, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            PropertyChanged -= handler;
        }
    }

    // ── Preset operations that wait ─────────────────────────────────────

    /// <summary>
    /// Load a slot and return once the view model shows it in full. Returns
    /// the device's status; throws <see cref="TimeoutException"/> when the
    /// device never confirms the load, <see cref="IOException"/> when it can't
    /// be read back or goes away. A load can also switch the input source after
    /// its BULK_INVALIDATED (the switch waits for the fade), with nothing to say
    /// one is coming, so this then waits up to <paramref name="sourceSettle"/>
    /// for that switch's notification.
    /// </summary>
    internal async Task<byte> LoadPresetSettledAsync(int slot, TimeSpan timeout, TimeSpan sourceSettle, CancellationToken ct)
    {
        if (!IsDeviceConnected) throw new IOException("The device is not connected.");
        var wait = RegisterBulkWait(ParamSource.Preset, slot);
        var sourceSwitched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<InputSource> onSource = (_, _) => sourceSwitched.TrySetResult();
        _device.InputSourceNotified += onSource;
        bool sent = false, orphaned = false;
        try
        {
            byte result = await Task.Run(() => _device.LoadPreset(slot), ct);
            if (result != PresetResult.Ok) return result;
            sent = true;

            // As LoadPreset does, so listeners see the new slot at once.
            _activePresetSlot = slot;
            ActivePreset = slot;

            await AwaitBulkWaitAsync(wait, timeout, ct, $"loading preset {slot + 1}");
            if (sourceSettle > TimeSpan.Zero)
            {
                await Task.WhenAny(sourceSwitched.Task, Task.Delay(sourceSettle, ct));
                ct.ThrowIfCancellationRequested();
            }
            await FlushDispatcherAsync();
            PresetsChanged?.Invoke(this, EventArgs.Empty);
            return result;
        }
        catch (Exception ex) when (sent && !wait.Done.Task.IsCompleted && ex is OperationCanceledException or TimeoutException)
        {
            // The device took the load and will still apply it: keep its wait
            // so that arrival is accounted for (DrainOrphanedLoadAsync).
            lock (_bulkWaitLock) _orphanedLoads.Add(wait);
            orphaned = true;
            throw;
        }
        finally
        {
            _device.InputSourceNotified -= onSource;
            if (!orphaned) RemoveBulkWait(wait);
        }
    }

    /// <summary>
    /// Reset the live state to factory defaults (STORE.FACTORY_RESET: no flash
    /// write, stored presets kept) and return once the view model shows it.
    /// Unlike <see cref="FactoryResetParams"/> this reads nothing until the
    /// device's own BULK_INVALIDATED(FACTORY), so it never reads the state from
    /// before the reset. The reset also queues a switch to USB input; this
    /// waits up to <paramref name="sourceSettle"/> for it, so a following apply
    /// compares against the source the device will really be on.
    /// </summary>
    internal async Task<byte> FactoryResetSettledAsync(TimeSpan timeout, TimeSpan sourceSettle, CancellationToken ct)
    {
        if (!IsDeviceConnected) throw new IOException("The device is not connected.");
        var wait = RegisterBulkWait(ParamSource.Factory, -1);
        try
        {
            byte result = await Task.Run(() => _device.FactoryReset(), ct);
            if (result != FlashResult.Ok) return result;
            await AwaitBulkWaitAsync(wait, timeout, ct, "the reset to factory settings");
            await FlushDispatcherAsync();
            if (ActiveInputSource != InputSource.Usb)
                await WaitForInputSourceAsync(InputSource.Usb, sourceSettle, ct);
            return result;
        }
        finally
        {
            RemoveBulkWait(wait);
        }
    }

    /// <summary>
    /// Delete a slot and return once the directory shows it empty. When it was
    /// the device's active slot the device also resets its live state, with no
    /// BULK_INVALIDATED for it; once the directory shows the slot gone that has
    /// run too (both happen in one main-loop pass), so the state is read back
    /// then, as <see cref="DeletePreset"/> does.
    /// </summary>
    internal async Task<byte> DeletePresetSettledAsync(int slot, TimeSpan timeout, TimeSpan sourceSettle, CancellationToken ct)
    {
        if (!IsDeviceConnected) throw new IOException("The device is not connected.");
        var before = await Task.Run(() => _device.GetPresetDirectory(), ct);
        bool wasActive = before is { } d && d.LastActiveSlot == slot;

        byte result = await Task.Run(() => _device.DeletePreset(slot), ct);
        if (result != PresetResult.Ok) return result;

        ushort bit = (ushort)(1 << slot);
        if (!await WaitForDirectoryAsync(dir => (dir.OccupiedMask & bit) == 0, timeout, ct))
            throw new TimeoutException($"The device did not confirm removing preset {slot + 1}.");
        _presetOccupiedMask &= (ushort)~bit;
        _presetNames[slot] = "";

        if (wasActive)
        {
            _suppressDirtyCheck = true;
            bool fetched;
            try
            {
                fetched = await Task.Run(() => FetchAll(), ct);
                await FlushDispatcherAsync();
            }
            finally
            {
                UpdateSavedSnapshotAfterLoad();
                PresetsDirty = false;
                _suppressDirtyCheck = false;
            }
            if (!fetched)
                throw new IOException($"The device's settings could not be read back after removing preset {slot + 1}.");
            if (ActiveInputSource != InputSource.Usb)
                await WaitForInputSourceAsync(InputSource.Usb, sourceSettle, ct);
        }

        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>
    /// Name a slot and save the live state to it, returning once the directory
    /// shows the save. The directory says a slot holds data and is the active
    /// one only after the slot's flash write, so that is the completion signal;
    /// the caller must make sure the slot is not already both before the save
    /// (DeviceBackupService removes it first in that one case). An empty name
    /// clears the slot's name, which a save alone would keep. NameStored is
    /// false when the name never read back as sent.
    /// </summary>
    internal async Task<(byte Result, bool NameStored)> SavePresetSettledAsync(int slot, string? name, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsDeviceConnected) throw new IOException("The device is not connected.");
        // What the device will hold: 31 UTF-8 bytes.
        string stored = ChannelNameLimit.Fit(name ?? "");
        bool nameSent = false;
        byte result = await Task.Run(() =>
        {
            nameSent = _device.SetPresetName(slot, stored);
            return _device.SavePreset(slot);
        }, ct);
        if (result != PresetResult.Ok) return (result, false);

        ushort bit = (ushort)(1 << slot);
        if (!await WaitForDirectoryAsync(dir => (dir.OccupiedMask & bit) != 0 && dir.LastActiveSlot == slot, timeout, ct))
            throw new TimeoutException($"The device did not confirm saving preset {slot + 1}.");

        // The name is its own deferred directory write.
        bool nameStored = nameSent && await WaitForPresetNameAsync(slot, stored, timeout, ct);

        _presetOccupiedMask |= bit;
        _activePresetSlot = slot;
        _presetNames[slot] = nameStored ? stored : await Task.Run(() => _device.GetPresetName(slot) ?? "", ct);
        ActivePreset = slot;
        PresetsDirty = false;
        UpdatePresetBaseline();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return (result, nameStored);
    }

    private async Task<bool> WaitForPresetNameAsync(int slot, string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await Task.Run(() => _device.GetPresetName(slot), ct) == name) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(IsNetworkLink ? 100 : 25, ct);
        }
    }

    // ── Device-global values ────────────────────────────────────────────

    /// <summary>Set the live master volume and wait for the write, rather than
    /// the setter's fire-and-forget send, so a MASTER_VOLUME_SAVE right after
    /// stores this value. It goes through the ordered queue, behind any
    /// earlier write that would otherwise land after it.</summary>
    internal async Task<bool> SetMasterVolumeNowAsync(float db)
    {
        float send = db <= -127.5f ? -128f : MathF.Round(db, 1);
        ApplyFromDevice(() => MasterVolumeDb = send);
        bool ok = false;
        await DeviceWriteAsync(() => ok = _device.SetMasterVolume(send));
        return ok;
    }

    /// <summary>MASTER_VOLUME_SAVE, confirmed by reading the saved value back.
    /// False when the device refused it or never showed the value.</summary>
    internal async Task<bool> SaveMasterVolumeSettledAsync(float expectedDb, TimeSpan timeout, CancellationToken ct)
    {
        byte status = await Task.Run(() => _device.SaveMasterVolume(), ct);
        if (status != PresetResult.Ok) return false;
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await Task.Run(() => _device.GetSavedMasterVolume(), ct) is float saved
                && Math.Abs(saved - expectedDb) < 0.06f)
                return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(IsNetworkLink ? 100 : 25, ct);
        }
    }

    /// <summary>STORE.OUTPUT_CONFIG_SAVE without <see cref="SaveOutputConfig"/>'s
    /// shortcut, which skips the write when the view model's baseline already
    /// matches: after a restore the baseline says nothing about what the
    /// device has stored. The firmware has no read-back for it.</summary>
    internal async Task<byte> SaveOutputConfigNowAsync()
    {
        byte status = await Task.Run(() => _device.SaveOutputConfig());
        if (status == PresetResult.Ok)
        {
            _savedSnapshot?.CopyIoBlockFrom(PresetSnapshot.Capture(this));
            ClearIoUndoLog();
            CheckDirty();
        }
        return status;
    }
}
