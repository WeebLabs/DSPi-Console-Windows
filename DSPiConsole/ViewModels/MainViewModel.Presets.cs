using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The preset slots. The device runs a request on its main loop after it
/// accepted it, so each operation here returns once the device has done it and
/// the view model shows the result.
/// </summary>
public partial class MainViewModel
{
    /// <summary>A load of this app's own is under way: it reads everything back
    /// itself, so the BULK_INVALIDATED that load causes is not worth another.</summary>
    private int _ownLoadPending;

    /// <summary>The directory, the names and what can be undone. Off the UI thread.</summary>
    public void FetchPresetInfo()
    {
        ulong generation = _device.Generation;
        if (_device.GetPresetDirectory() is not { } dir) return;
        // A name is kept apart from its slot, so an empty slot can have one.
        var names = new string?[PresetSlotCount];
        for (int i = 0; i < PresetSlotCount; i++) names[i] = _device.GetPresetName(i);
        var undo = _device.GetPresetUndo();
        if (_device.Generation != generation) return;

        _presetsChecked = true;
        _presetOccupiedMask = dir.OccupiedMask;
        _presetStartupMode = dir.StartupMode;
        _presetDefaultSlot = dir.StartupSlot;
        for (int i = 0; i < PresetSlotCount; i++) _presetNames[i] = names[i] ?? "";
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.Generation != generation) return;
            ActivePreset = dir.ActiveSlot < PresetSlotCount ? dir.ActiveSlot : 0;
            OfferedPresetUndo = undo;
            PresetsChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Firmware 1.1.7 has no separate flash save: a save to the active
    /// slot is it, and other consoles see it under that name (spec 7.7).</summary>
    public static LinkLockFlow PresetSaveLockFlow(int slot, int activeSlot) =>
        slot == activeSlot ? LinkLockFlow.SavingToFlash : LinkLockFlow.SavingPreset;

    /// <summary>Save the live sound to a slot, which becomes the active one. A
    /// slot without a name gets "Preset N".</summary>
    public async Task<byte> SavePreset(int slot, string? name = null)
    {
        if (!IsDeviceConnected) return PresetResult.FlashWriteError;
        var flow = PresetSaveLockFlow(slot, ActivePreset);
        byte status = await Task.Run(() => _device.WithLock(flow, () => SavePresetCore(slot, name), LockRefusedStatus));
        if (status == PresetResult.Ok) ActivePreset = slot;
        return status;
    }

    /// <summary>The save, for a caller that holds the lock. A name of "" clears
    /// the slot's name; null keeps it. Blocks.</summary>
    private byte SavePresetCore(int slot, string? name)
    {
        ulong generation = _device.Generation;
        using var own = OwnPresetWrite();
        FlushEdits();
        string nameBefore = _presetNames[slot] ?? "";
        if (name == null && string.IsNullOrEmpty(_presetNames[slot])) name = $"Preset {slot + 1}";
        // The device keeps 31 UTF-8 bytes: cache what it will hold. The name goes
        // first, so that both are stored at once.
        if (name != null)
        {
            name = ChannelNameLimit.Fit(name);
            if (_device.SetPresetName(slot, name)) _presetNames[slot] = name;
        }
        byte status = _device.SavePreset(slot);
        // The slot holds what it held, so it keeps its name.
        if (status != PresetResult.Ok && name != null && name != nameBefore && _device.Generation == generation
            && _device.SetPresetName(slot, nameBefore))
            _presetNames[slot] = nameBefore;
        int seq = Volatile.Read(ref _saveStateSeq);
        var state = _device.GetSaveState();
        var undo = _device.GetPresetUndo();
        int active = _device.GetActivePreset();
        if (_device.Generation != generation) return PresetResult.FlashWriteError;
        if (status == PresetResult.Ok) _presetOccupiedMask |= (ushort)(1 << slot);
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.Generation != generation) return;
            if (active is >= 0 and < PresetSlotCount) ActivePreset = active;
            // Not over a newer one, announced since.
            if (state != null && seq == Volatile.Read(ref _saveStateSeq)) ApplySaveState(state);
            OfferedPresetUndo = undo;
            PresetsChanged?.Invoke(this, EventArgs.Empty);
        });
        return status;
    }

    /// <summary>Load a slot, or load the active one again. An empty one gives the defaults.</summary>
    public async Task<byte> LoadPreset(int slot)
    {
        if (!IsDeviceConnected) return PresetResult.FlashWriteError;
        return await Task.Run(() => LoadPresetCore(slot));
    }

    /// <summary>Blocks until the device has loaded the slot and everything has
    /// been read back; the view model then follows on the dispatcher.</summary>
    private byte LoadPresetCore(int slot, Action? afterLoad = null)
    {
        using var own = OwnPresetWrite();
        // An edit still on its way belongs to the sound this replaces.
        FlushEdits();
        // Before the request, so that the notification cannot come first.
        Interlocked.Exchange(ref _ownLoadPending, 1);
        try
        {
            byte status = _device.LoadPreset(slot);
            if (status != PresetResult.Ok)
            {
                // Accepted but not seen to finish: show what the device has.
                if (status == PresetResult.FlashWriteError && _device.IsConnected) RefetchAll();
                return status;
            }
            afterLoad?.Invoke();
            _dispatcher.TryEnqueue(() => ActivePreset = slot);
            NoteSoundReplaced();
            if (!FetchAll() && !FetchAll()) return PresetResult.FlashWriteError;
            _dispatcher.TryEnqueue(() => PresetsChanged?.Invoke(this, EventArgs.Empty));
            return status;
        }
        finally { Interlocked.Exchange(ref _ownLoadPending, 0); }
    }

    private void RefetchAll()
    {
        FetchAll();
        FetchPresetInfo();
    }

    /// <summary>
    /// Copy the live sound to another slot and leave the active preset active.
    /// A save makes its slot active, so the source is loaded again after it:
    /// saving it again would replace what the device can undo. The load may
    /// bring back another input and volume, so those are put back.
    /// </summary>
    public async Task<byte> CopyToPreset(int slot)
    {
        if (!IsDeviceConnected || ActivePreset is not (>= 0 and < PresetSlotCount and var source)) return PresetResult.FlashWriteError;
        return await Task.Run(() => _device.WithLock(LinkLockFlow.CopyingPreset, () =>
        {
            ulong generation = _device.Generation;
            var listening = DeviceListening.Read(_device);
            byte status = SavePresetCore(slot, null);
            // A device switch in between must not load the source on another board.
            if (status != PresetResult.Ok || _device.Generation != generation)
                return status == PresetResult.Ok ? PresetResult.FlashWriteError : status;
            var quiet = DeviceQuiet.Begin(_device);
            byte loaded;
            bool putBack;
            try
            {
                loaded = LoadPresetCore(source);
                putBack = _device.Generation != generation || listening.PutBack(_device);
            }
            finally { quiet.Release(); }
            if (!putBack) DeviceRefusal.Show("The input or volume could not be put back", null);
            // This app's own writes are not announced to it.
            if (_device.Generation == generation) RefetchAll();
            return loaded;
        }, LockRefusedStatus));
    }

    /// <summary>Empty a slot. An active one stays selected, with the default sound.</summary>
    public async Task<byte> DeletePreset(int slot, Action? afterDelete = null)
    {
        if (!IsDeviceConnected) return PresetResult.FlashWriteError;
        return await Task.Run(() => ClearSlots(() =>
        {
            byte status = _device.DeletePreset(slot);
            afterDelete?.Invoke();
            return status;
        }));
    }

    public async Task<byte> ClearAllPresets()
    {
        if (!IsDeviceConnected) return PresetResult.FlashWriteError;
        return await Task.Run(() => ClearSlots(_device.ClearAllPresets));
    }

    private byte ClearSlots(Func<byte> clear)
    {
        using var own = OwnPresetWrite();
        FlushEdits();
        bool ActiveStored() => _device.GetPresetDirectory() is { } dir && (dir.OccupiedMask & 1 << dir.ActiveSlot) != 0;
        bool before = ActiveStored();
        // Clearing the active slot also resets the sound, which the device
        // announces; it is read back here instead.
        if (before) Interlocked.Exchange(ref _ownLoadPending, 1);
        try
        {
            byte status = clear();
            // Some slots may be gone even after a failure.
            if (!_device.IsConnected) return status;
            if (before && !ActiveStored())
            {
                NoteSoundReplaced();
                RefetchAll();
            }
            else FetchPresetInfo();
            return status;
        }
        finally { Interlocked.Exchange(ref _ownLoadPending, 0); }
    }

    private int _ownPresetWrites;

    /// <summary>While this app saves, loads or clears, it follows the active slot itself.</summary>
    private IDisposable OwnPresetWrite()
    {
        Interlocked.Increment(ref _ownPresetWrites);
        return new OwnPresetWriteScope(this);
    }

    private sealed class OwnPresetWriteScope(MainViewModel vm) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref vm._ownPresetWrites);
    }

    /// <summary>Put back what the last save or clear replaced, unless something
    /// else has been saved since it was offered.</summary>
    public async Task<PresetUndoResult> UndoPresetChange(PresetUndo offered)
    {
        if (!IsDeviceConnected) return PresetUndoResult.Failed;
        return await Task.Run(() =>
        {
            using var own = OwnPresetWrite();
            FlushEdits();
            var result = _device.WithLock(LinkLockFlow.UndoingPreset, () => _device.UndoPreset(offered), PresetUndoResult.Failed);
            // An active slot is loaded again, which the device announces.
            if (_device.IsConnected) FetchPresetInfo();
            return result;
        });
    }

    // ── Reset Sound ──

    private TaskCompletionSource<bool>? _resetDone;

    /// <summary>The live sound back to its defaults, unsaved. The presets and
    /// the device settings stay. Returns once the view model shows it;
    /// <paramref name="afterReset"/> runs before anything is read back.</summary>
    public async Task<byte> ResetSound(Action? afterReset = null)
    {
        if (!IsDeviceConnected) return FlashResult.ErrWrite;
        var done = _resetDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        byte status = await Task.Run(() =>
        {
            FlushEdits();
            byte result = _device.ResetSound();
            if (result == FlashResult.Ok) afterReset?.Invoke();
            return result;
        });
        if (status != FlashResult.Ok) return status;
        // The device announces it, which reads everything back.
        if (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5))) != done.Task)
        {
            NoteSoundReplaced();
            return await Task.Run(() => FetchAll()) ? status : FlashResult.ErrWrite;
        }
        return await done.Task ? status : FlashResult.ErrWrite;
    }

    private void CompleteReset(bool fetched)
    {
        _resetDone?.TrySetResult(fetched);
        _resetDone = null;
    }
}
