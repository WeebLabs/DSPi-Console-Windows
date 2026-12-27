using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>
/// Presets, and how the device stores its settings (STORE page, firmware
/// commands.md 7). The device saves its own settings; only the sound needs
/// PRESET_SAVE. OK to a preset request means it was queued, so each of these
/// returns once the device shows that it ran. They all block.
/// </summary>
public partial class DspDevice
{
    /// <summary>NOTIFY_EVT_SAVE_STATE (0x18), when any of its flags change.
    /// The countdown is not announced.</summary>
    public event EventHandler<DeviceSaveState>? SaveStateNotified;

    // ── What the device reports ──

    public DeviceSaveState? GetSaveState() =>
        ControlTransferIn(VC.STORE.SAVE_STATE, 0, DeviceSaveState.WireSize) is { } r ? DeviceSaveState.FromReply(r) : null;

    public SavePolicy? GetSavePolicy() => ControlTransferIn(VC.STORE.SAVE_POLICY, 0, 2) is { } r ? SavePolicy.FromReply(r) : null;
    public bool SetSavePolicy(SavePolicy policy) => ControlTransferOut(VC.STORE.SAVE_POLICY, 0, policy.ToBytes(), wait: true);

    public StartupVolume? GetStartupVolume() =>
        ControlTransferIn(VC.ROUTE.STARTUP_VOLUME, 0, 5) is { } r ? StartupVolume.FromReply(r) : null;
    public bool SetStartupVolume(StartupVolume volume) => ControlTransferOut(VC.ROUTE.STARTUP_VOLUME, 0, volume.ToBytes(), wait: true);

    /// <summary>Store everything that waits. Mutes the audio for a moment.</summary>
    public LinkStatus SaveNow() => SetAndWait(VC.STORE.SAVE_NOW);

    public TemporaryChanges? GetTemporaryChanges() =>
        ControlTransferIn(VC.STORE.TEMPORARY, 0, TemporaryChanges.WireSize) is { } r ? TemporaryChanges.FromReply(r) : null;

    /// <summary>Keep them, so that they are stored, or put the stored values back.</summary>
    public LinkStatus ResolveTemporaryChanges(bool keep) => SetAndWait(VC.STORE.TEMPORARY, 0, new[] { (byte)(keep ? 1 : 2) });

    /// <summary>Erase what is stored and restart. USB only.</summary>
    public LinkStatus Erase(EraseScope what)
    {
        var data = new byte[5];
        data[0] = (byte)what;
        BitConverter.TryWriteBytes(data.AsSpan(1), 0x45524153u);   // the confirmation it asks for
        return SetAndWait(VC.STORE.ERASE, 0, data);
    }

    /// <summary>Start, repeat, or end a hold on every save. See <see cref="DeviceSaveHold"/>.</summary>
    internal LinkStatus SetSaveHold(byte op) => SetAndWait(VC.STORE.SAVE_HOLD, 0, new[] { op });

    /// <summary>Put the live sound back to its defaults. Stores nothing, and
    /// leaves the presets and the device settings alone.</summary>
    public byte ResetSound() =>
        Action(VC.STORE.RESET_SOUND, 0, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Flash, FlashResult.ErrWrite);

    // ── Presets ──

    private static readonly Dictionary<LinkStatus, byte> PresetOverrides = new()
    {
        [LinkStatus.VcState] = PresetResult.CrcFailure,   // a damaged preset
        [LinkStatus.VcBusy] = PresetResult.Busy,
    };

    private byte PresetAction(VendorCommand command, int slot) =>
        Action(command, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, PresetResult.FlashWriteError, PresetOverrides);

    /// <summary>Save the live state to a slot, which becomes the active one.
    /// Returns when the device has stored the preset or failed to.</summary>
    public byte SavePreset(int slot)
    {
        if (GetSaveState() is not { } before) return PresetResult.FlashWriteError;
        byte status = PresetAction(VC.STORE.PRESET_SAVE, slot);
        if (status != PresetResult.Ok) return status;

        // The device stores its list first and counts that as a save, so only
        // the result says whether the preset followed.
        var after = WaitForSaveState(TimeSpan.FromSeconds(5), now =>
            (now.Saves != before.Saves && !now.PresetListPending) || (now.LastResult != 0 && before.LastResult == 0));
        if (after is { } done) return done.LastResult;
        return before.LastResult != 0 ? before.LastResult : PresetResult.FlashWriteError;
    }

    /// <summary>Presets the device has announced as loaded.</summary>
    private int _presetLoads;

    /// <summary>Load a slot; an empty one loads the defaults. Returns when the
    /// slot is active and its sound is live.</summary>
    public byte LoadPreset(int slot)
    {
        // Loading the active preset again shows only in the announcement.
        bool again = GetActivePreset() == slot;
        int loads = Volatile.Read(ref _presetLoads);
        byte status = PresetAction(VC.STORE.PRESET_LOAD, slot);
        if (status != PresetResult.Ok) return status;
        if (again) Poll(TimeSpan.FromSeconds(1.5), () => Volatile.Read(ref _presetLoads) != loads);
        if (!Poll(TimeSpan.FromSeconds(5), () => GetActivePreset() == slot)) return PresetResult.FlashWriteError;
        WaitForSaveState(TimeSpan.FromSeconds(1), now => !now.Has(SaveFlags.SoundChanged | SaveFlags.SoundAutomatic));
        return status;
    }

    /// <summary>Empty a slot. Returns when the directory shows it empty; an
    /// active slot stays selected, and its sound is then the defaults.</summary>
    public byte DeletePreset(int slot)
    {
        byte status = PresetAction(VC.STORE.PRESET_DELETE, slot);
        if (status != PresetResult.Ok) return status;
        return Poll(TimeSpan.FromSeconds(3), () => GetPresetDirectory() is { } d && (d.OccupiedMask & 1 << slot) == 0)
            ? status : PresetResult.FlashWriteError;
    }

    public byte ClearAllPresets()
    {
        if (GetPresetDirectory() is not { } dir) return PresetResult.FlashWriteError;
        for (int slot = 0; slot < 10; slot++)
        {
            if ((dir.OccupiedMask & 1 << slot) == 0)
            {
                // A name is kept apart from its slot, so an empty one can have one.
                if (GetPresetName(slot) is { Length: > 0 }) SetPresetName(slot, "");
                continue;
            }
            byte status = DeletePreset(slot);
            if (status != PresetResult.Ok) return status;
        }
        return PresetResult.Ok;
    }

    /// <summary>The last save or clear the device can take back.</summary>
    public PresetUndo? GetPresetUndo() =>
        ControlTransferIn(VC.STORE.PRESET_UNDO, 0, PresetUndo.WireSize) is { } r ? PresetUndo.FromReply(r) : null;

    /// <summary>Put back what the last save or clear replaced, unless something
    /// else was saved since <paramref name="offered"/> was read.</summary>
    public PresetUndoResult UndoPreset(PresetUndo offered)
    {
        if (ControlTransferIn(VC.STORE.PRESET_UNDO, 0, PresetUndo.WireSize) is not { } now) return PresetUndoResult.Failed;
        if (PresetUndo.FromReply(now) != offered) return PresetUndoResult.Superseded;
        if (SetAndWait(VC.STORE.PRESET_UNDO) != LinkStatus.Ok) return PresetUndoResult.Failed;
        return Poll(TimeSpan.FromSeconds(3), () =>
            ControlTransferIn(VC.STORE.PRESET_UNDO, 0, PresetUndo.WireSize) is { Length: >= 2 } r && r[0] == 0)
            ? PresetUndoResult.Done : PresetUndoResult.Failed;
    }

    public PresetRecall? GetPresetRecall() =>
        ControlTransferIn(VC.STORE.PRESET_RECALL, 0, 1) is { Length: >= 1 } r ? (PresetRecall)r[0] : null;

    public LinkStatus SetPresetRecall(PresetRecall recall) => SetAndWait(VC.STORE.PRESET_RECALL, 0, new[] { (byte)recall });

    /// <summary>
    /// Set the name for a preset slot: at most 31 UTF-8 bytes (32-byte buffer,
    /// null-terminated), cut at a character boundary.
    /// </summary>
    public bool SetPresetName(int slot, string name)
    {
        var data = new byte[32];
        var bytes = System.Text.Encoding.UTF8.GetBytes(ChannelNameLimit.Fit(name));
        Array.Copy(bytes, data, Math.Min(bytes.Length, 31));
        return ControlTransferOut(VC.STORE.PRESET_NAME, (ushort)slot, data);
    }

    /// <summary>
    /// Get the name for a preset slot. Returns null on failure.
    /// </summary>
    public string? GetPresetName(int slot)
    {
        var response = ControlTransferIn(VC.STORE.PRESET_NAME, (ushort)slot, 32);
        if (response == null || response.Length < 1) return null;
        int end = Array.IndexOf(response, (byte)0);
        return System.Text.Encoding.UTF8.GetString(response, 0, end < 0 ? response.Length : end);
    }

    /// <summary>The active slot, or -1 when the device does not answer.</summary>
    public int GetActivePreset() =>
        ControlTransferIn(VC.STORE.PRESET_ACTIVE, 0, 1) is { Length: >= 1 } r ? r[0] : -1;

    public PresetDirectoryInfo? GetPresetDirectory() =>
        ControlTransferIn(VC.STORE.DIRECTORY, 0, 5) is { Length: >= 5 } r
            ? new PresetDirectoryInfo(BitConverter.ToUInt16(r, 0), r[2], r[3], r[4]) : null;

    /// <summary>The preset at power on: mode 0 loads <paramref name="slot"/>, 1 the last used one.</summary>
    public bool SetPresetStartup(byte mode, byte slot) => ControlTransferOut(VC.STORE.STARTUP, 0, new[] { mode, slot }, wait: true);

    /// <summary>Store what waits and see it done. Blocks.</summary>
    public bool StorePending()
    {
        if (GetSaveState() is not { } before) return false;
        if (!before.IsPending) return true;
        return SaveNow() == LinkStatus.Ok && WaitUntilStored(before.Has(SaveFlags.WriteFailed));
    }

    // ── Waiting ──

    internal bool WaitUntilStored(bool failedBefore)
    {
        var after = WaitForSaveState(TimeSpan.FromSeconds(8),
            s => (!s.IsPending && !s.Has(SaveFlags.Held)) || (!failedBefore && s.Has(SaveFlags.WriteFailed)));
        return after is { IsPending: false } s && !s.Has(SaveFlags.Held);
    }

    /// <summary>Poll until <paramref name="done"/>. Null after the timeout, or
    /// when the board changed.</summary>
    internal DeviceSaveState? WaitForSaveState(TimeSpan timeout, Func<DeviceSaveState, bool> done)
    {
        DeviceSaveState? result = null;
        Poll(timeout, () =>
        {
            if (GetSaveState() is not { } now || !done(now)) return false;
            result = now;
            return true;
        });
        return result;
    }

    public bool Poll(TimeSpan timeout, Func<bool> done)
    {
        ulong generation = Generation;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Generation == generation)
        {
            if (done()) return Generation == generation;
            if (clock.Elapsed >= timeout) return false;
            Thread.Sleep(20);
        }
        return false;
    }
}

/// <summary>
/// STORE.SAVE_HOLD around a flow of many writes: the device stores them in one
/// go at the end, or puts back what it had. It ends a hold by itself, putting
/// the stored settings back, 10 s after the last repeat, so a crash of this app
/// leaves the device as it was.
/// </summary>
public sealed class DeviceSaveHold : IDisposable
{
    private const byte OpSave = 0, OpHold = 1, OpDiscard = 2;
    private const long LapseMs = 9500;
    private readonly DspDevice _device;
    private readonly ulong _generation;
    // Ending takes it too, so a repeat can never follow the end and start a new hold.
    private readonly object _gate = new();
    private Timer? _timer;
    private long _lastRepeat = Environment.TickCount64;

    private DeviceSaveHold(DspDevice device)
    {
        _device = device;
        _generation = device.Generation;
        _timer = new Timer(_ =>
        {
            lock (_gate)
                // After a long gap (the computer slept) a repeat would start a new hold.
                if (_timer != null && !Lapsed && Send(OpHold) == LinkStatus.Ok)
                    Volatile.Write(ref _lastRepeat, Environment.TickCount64);
        }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    /// <summary>Null, with the device's answer, when it does not take the hold. Blocks.</summary>
    public static DeviceSaveHold? Begin(DspDevice device, out LinkStatus status)
    {
        status = device.SetSaveHold(OpHold);
        return status == LinkStatus.Ok ? new DeviceSaveHold(device) : null;
    }

    /// <summary>The device has ended the hold by itself and put its stored settings back.</summary>
    public bool Lapsed => Environment.TickCount64 - Volatile.Read(ref _lastRepeat) > LapseMs;

    private LinkStatus Send(byte op) =>
        _device.Generation == _generation ? _device.SetSaveHold(op) : LinkStatus.NoDevice;

    /// <summary>End the hold and wait for the save. True when everything is stored.</summary>
    public bool Save()
    {
        if (Lapsed) return false;
        // The device reports an earlier failure until a save works.
        bool failedBefore = _device.GetSaveState()?.Has(SaveFlags.WriteFailed) == true;
        return End(OpSave) == LinkStatus.Ok && _device.WaitUntilStored(failedBefore);
    }

    /// <summary>End the hold and wait until the stored settings are back.</summary>
    public bool Discard() => Lapsed || (End(OpDiscard) == LinkStatus.Ok
        && _device.WaitForSaveState(TimeSpan.FromSeconds(8), s => !s.Has(SaveFlags.Held)) != null);

    private LinkStatus End(byte op)
    {
        lock (_gate)
        {
            if (_timer == null) return LinkStatus.Error;
            _timer.Dispose();
            _timer = null;
            return Lapsed ? LinkStatus.Error : Send(op);
        }
    }

    /// <summary>Discards when neither <see cref="Save"/> nor <see cref="Discard"/> ended it.</summary>
    public void Dispose() => End(OpDiscard);
}

/// <summary>
/// A quiet stretch: the user mute on and automations off, both as they were
/// again on <see cref="Release"/>. The mute is never stored. The automation
/// switch is, so it is only changed under a <see cref="DeviceSaveHold"/>, whose
/// end without this app brings it back: the caller's, or one of its own. When
/// the connection is lost, both are put right as soon as the same board is
/// back. Blocks.
/// </summary>
public sealed class DeviceQuiet
{
    private static readonly List<DeviceQuiet> LeftOver = new();

    private readonly DspDevice _device;
    private readonly string? _serial;
    private ulong _generation;
    private byte? _mute;
    private bool _automationsPaused;
    private DeviceSaveHold? _ownHold;

    /// <summary>Whether automations run after <see cref="Release"/>, where a restore
    /// decides that; null for as they were.</summary>
    public bool? AutomationsAfter { get; set; }

    private DeviceQuiet(DspDevice device) =>
        (_device, _generation, _serial) = (device, device.Generation, device.SelectedDeviceInfo?.Serial);

    public static DeviceQuiet Begin(DspDevice device, bool heldByCaller = false)
    {
        var quiet = new DeviceQuiet(device);
        if (device.Implements(VC.CS.AUTO_ARM, get: false)
            && device.Get(VC.CS.AUTO_ARM, 0, 1, out var arm) == LinkStatus.Ok && arm is [1, ..]
            && (heldByCaller || (quiet._ownHold = DeviceSaveHold.Begin(device, out _)) != null)
            && device.SetAndWait(VC.CS.AUTO_ARM, 0, new byte[] { 0 }) == LinkStatus.Ok)
            quiet._automationsPaused = true;
        if (device.Get(VC.ROUTE.USER_MUTE, 0, 1, out var mute) == LinkStatus.Ok && mute.Length >= 1
            && device.SetAndWait(VC.ROUTE.USER_MUTE, 0, new byte[] { 1 }) == LinkStatus.Ok)
            quiet._mute = mute[0];
        return quiet;
    }

    /// <summary>Mute again: a reset of the sound, or loading an empty preset, ends it.</summary>
    public void Renew()
    {
        if (_mute != null && _device.Generation == _generation)
            _device.SetAndWait(VC.ROUTE.USER_MUTE, 0, new byte[] { 1 });
    }

    /// <summary>False when the board is gone: it stays muted until it is back.</summary>
    public bool Release()
    {
        if (_device.Generation == _generation)
        {
            End();
            return true;
        }
        if (_mute == null && !_automationsPaused) return true;
        lock (LeftOver)
        {
            if (FinishOnSameBoard()) return true;
            LeftOver.Add(this);
            return false;
        }
    }

    private void End()
    {
        if (_mute is { } mute) _device.SetAndWait(VC.ROUTE.USER_MUTE, 0, new[] { (byte)(mute != 0 ? 1 : 0) });
        // They react to what changes from now on.
        if (AutomationsAfter ?? _automationsPaused) _device.SetAndWait(VC.CS.AUTO_ARM, 0, new byte[] { 1 });
        _mute = null;
        _automationsPaused = false;
        AutomationsAfter = null;
        _ownHold?.Save();
        _ownHold?.Dispose();
        _ownHold = null;
    }

    private bool FinishOnSameBoard()
    {
        if (!_device.IsConnected || _serial == null || _device.SelectedDeviceInfo?.Serial != _serial) return false;
        // What a restore decided went back with everything else.
        AutomationsAfter = null;
        _generation = _device.Generation;
        End();
        return true;
    }

    /// <summary>A board has connected: end what a lost connection left on it.</summary>
    public static void FinishLeftOver(DspDevice device)
    {
        lock (LeftOver) LeftOver.RemoveAll(q => ReferenceEquals(q._device, device) && q.FinishOnSameBoard());
    }
}

/// <summary>The input and volumes in use. Loading a preset may change them.</summary>
public sealed class DeviceListening
{
    private readonly byte[]? _input, _userVolume, _masterVolume;

    private DeviceListening(DspDevice device)
    {
        byte[]? Read(VendorCommand command, ushort length) =>
            device.Get(command, 0, length, out var data) == LinkStatus.Ok && data.Length == length ? data : null;
        _input = Read(VC.INPUT.SOURCE, 1);
        _userVolume = Read(VC.ROUTE.USER_VOLUME, 4);
        _masterVolume = Read(VC.ROUTE.MASTER_VOLUME, 4);
    }

    public static DeviceListening Read(DspDevice device) => new(device);

    public InputSource? Input => _input is [var source] ? (InputSource)source : null;

    /// <summary>Returns once the device uses them again, false when it does not.
    /// Leaves alone what <paramref name="except"/> names. Blocks.</summary>
    public bool PutBack(DspDevice device, PresetRecall except = PresetRecall.None)
    {
        bool done = true;
        foreach (var (command, was) in new[]
                 {
                     (VC.ROUTE.USER_VOLUME, except.HasFlag(PresetRecall.ListeningVolume) ? null : _userVolume),
                     (VC.ROUTE.MASTER_VOLUME, except.HasFlag(PresetRecall.MasterVolume) ? null : _masterVolume),
                 })
        {
            if (was == null || (device.Get(command, 0, 4, out var now) == LinkStatus.Ok && now.AsSpan().SequenceEqual(was))) continue;
            done &= device.SetAndWait(command, 0, was) == LinkStatus.Ok;
        }
        if (_input is not { Length: 1 } || except.HasFlag(PresetRecall.Input)) return done;
        // The device switches on its main loop, after a fade.
        bool Uses() => device.Get(VC.INPUT.SOURCE, 0, 1, out var now) == LinkStatus.Ok && now.AsSpan().SequenceEqual(_input);
        // Asking for a wireless source counts as choosing it by hand: a device
        // that went there for a stream would no longer go back afterwards. So it
        // is asked for only once a switch the load queued has gone through.
        if (WirelessSources.RowOf(_input[0]) != null && !device.Poll(TimeSpan.FromSeconds(1.5), () => !Uses())) return done;
        // Any other is asked for even when it still reads the same, which
        // cancels such a switch.
        return done & (device.SetAndWait(VC.INPUT.SOURCE, 0, _input) == LinkStatus.Ok && device.Poll(TimeSpan.FromSeconds(3), Uses));
    }
}
