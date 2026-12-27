using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// How the connected device stores its settings (firmware 1.1.7). The device
/// saves its own settings by itself and says what is unsaved; this follows it,
/// and adds what it cannot say: the list of changed sounds, from a snapshot
/// taken when the preset was last in step.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Null without a device.</summary>
    [ObservableProperty]
    private DeviceSaveState? _saveState;

    [ObservableProperty]
    private SavePolicy? _deviceSavePolicy;

    [ObservableProperty]
    private StartupVolume? _deviceStartupVolume;

    /// <summary>Device settings that last until a restart unless they are kept.</summary>
    [ObservableProperty]
    private TemporaryChanges _temporarySettings;

    /// <summary>The last save or clear of a preset that the device can take back.</summary>
    [ObservableProperty]
    private PresetUndo? _offeredPresetUndo;

    /// <summary>What the active preset brings back besides its sound.</summary>
    [ObservableProperty]
    private PresetRecall _activePresetRecall;

    /// <summary>Wiring changes go to the active preset, not to the device's settings.</summary>
    public bool WiringIsPresets => SaveState?.Has(SaveFlags.PresetWiring) == true;

    /// <summary>An automation changed the sound: a save would keep that in the preset.</summary>
    public bool HasAutomaticChanges => SaveState?.Has(SaveFlags.SoundAutomatic) == true;

    /// <summary>A limiter or other device setting that is not stored until the audio stops.</summary>
    public bool DeviceWaitsForSilence =>
        SaveState is { } s && SaveStatus.From(s) is { Kind: SaveStatusKind.AtSilence, VolumeOnly: false };

    // ── Reads ──

    /// <summary>Counts the announcements, so that a read which one overtook is
    /// not applied over it. A flag that stays set is announced only once.</summary>
    private int _saveStateSeq;

    /// <summary>Everything, after each full read. Off the UI thread.</summary>
    private void FetchSaving()
    {
        ulong generation = _device.Generation;
        // After the bulk read, so that a clear flag vouches for what was read.
        int seq = Volatile.Read(ref _saveStateSeq);
        var state = _device.GetSaveState();
        var policy = _device.GetSavePolicy();
        var volume = _device.GetStartupVolume();
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.Generation != generation || !_device.IsConnected) return;
            DeviceSavePolicy = policy;
            DeviceStartupVolume = volume;
            // Announced again since, so this one may be older.
            if (seq != Volatile.Read(ref _saveStateSeq)) { Task.Run(FetchSaving); return; }
            ApplySaveState(state);
            AdoptFetchedSnapshot();
        });
    }

    /// <summary>Forget the device that went away. UI thread.</summary>
    private void ResetSaving()
    {
        ApplySaveState(null);
        DeviceSavePolicy = null;
        DeviceStartupVolume = null;
        OfferedPresetUndo = null;
        DacHwMute = DacHwMuteConfig.CreateDefault();
        ActivePresetRecall = PresetRecall.None;
        _savedSnapshot = null;
        _savedSnapshotIsStale = false;
        _presetSourceSettleUntil = default;
    }

    /// <summary>Every notification and every read ends here. UI thread.</summary>
    private void ApplySaveState(DeviceSaveState? now)
    {
        bool unsaved = now?.Has(SaveFlags.SoundChanged) == true;
        if (now == null || (PresetsDirty && !unsaved))
        {
            // What is live now is what the preset holds.
            _changesPredateSnapshot = false;
            if (now != null)
            {
                UpdateSavedSnapshot();
                // Another console, or a control, may have saved to another slot.
                if (Volatile.Read(ref _ownPresetWrites) == 0 && !DeviceFlowRunning) Task.Run(FetchPresetInfo);
            }
        }
        else if (SaveState == null && unsaved)
        {
            _changesPredateSnapshot = true;
        }
        if (now?.Has(SaveFlags.SoundAutomatic) != true) _automaticGroups.Clear();

        SaveState = now;
        FollowWiringOwner();
        PresetsDirty = unsaved;
        if (now?.Has(SaveFlags.Temporary) == true) ReadTemporarySettings();
        else TemporarySettings = default;
        FollowCountdown();
    }

    partial void OnSaveStateChanged(DeviceSaveState? oldValue, DeviceSaveState? newValue)
    {
        OnPropertyChanged(nameof(HasAutomaticChanges));
        if ((oldValue?.Has(SaveFlags.PresetWiring) ?? false) != (newValue?.Has(SaveFlags.PresetWiring) ?? false))
            OnPropertyChanged(nameof(WiringIsPresets));
    }

    private bool _followingCountdown;

    /// <summary>The countdown is not announced, so it is read while one runs.</summary>
    private async void FollowCountdown()
    {
        if (_followingCountdown || SaveState is not { IsPending: true, Seconds: not DeviceSaveState.AtSilence }) return;
        _followingCountdown = true;
        ulong generation = _device.Generation;
        await Task.Delay(500);
        int seq = Volatile.Read(ref _saveStateSeq);
        var now = await Task.Run(() => _device.GetSaveState());
        _followingCountdown = false;
        if (now == null || SaveState == null) return;
        if (_device.Generation == generation && seq == Volatile.Read(ref _saveStateSeq)) ApplySaveState(now);
        else FollowCountdown();
    }

    private void ReadTemporarySettings() => Task.Run(() =>
    {
        ulong generation = _device.Generation;
        if (_device.GetTemporaryChanges() is not { } now) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (_device.Generation == generation && SaveState?.Has(SaveFlags.Temporary) == true) TemporarySettings = now;
        });
    });

    /// <summary>What the last start of the device had to put right. At connect only.</summary>
    private void AnnounceLastStart()
    {
        if (SaveState is not { } s) return;
        if (s.Has(SaveFlags.RolledBack))
            DeviceRefusal.Show("The last settings change was undone because the device stopped working right after it", null, TimeSpan.FromSeconds(20));
        else if (s.Has(SaveFlags.ListRebuilt))
            DeviceRefusal.Show("The device rebuilt its preset list. Check the preset names and the startup preset.", null, TimeSpan.FromSeconds(20));
    }

    // ── Writes ──

    /// <summary>Store everything that waits. Mutes the audio for a moment, so only when the user asks.</summary>
    public void SaveDeviceSettingsNow() => Task.Run(() => _device.SaveNow());

    public void SetSavePolicy(SavePolicy policy)
    {
        NoteDeviceEdit();
        DeviceSavePolicy = policy;
        DeviceWrite(() =>
        {
            if (!_device.SetSavePolicy(policy) && _device.GetSavePolicy() is { } now)
                _dispatcher.TryEnqueue(() => DeviceSavePolicy = now);
        });
    }

    public void SetStartupVolume(StartupVolume volume)
    {
        NoteDeviceEdit();
        DeviceStartupVolume = volume;
        DeviceWrite(() =>
        {
            if (!_device.SetStartupVolume(volume) && _device.GetStartupVolume() is { } now)
                _dispatcher.TryEnqueue(() => DeviceStartupVolume = now);
        });
    }

    /// <summary>Store the temporary settings, or put the stored ones back. The
    /// device announces each value it puts back.</summary>
    public void ResolveTemporarySettings(bool keep) => Task.Run(() => _device.ResolveTemporaryChanges(keep));

    /// <summary>Whether preset <paramref name="slot"/>, the active one, recalls
    /// <paramref name="part"/>. Without its own wiring it goes back to the
    /// device's at once.</summary>
    public async Task SetActivePresetRecallAsync(int slot, PresetRecall part, bool on)
    {
        // The command acts on whatever preset is active now, which a control or
        // another console may just have changed.
        var (active, stored) = await Task.Run(() => (_device.GetActivePreset(), _device.GetPresetRecall()));
        if (active != slot || slot != ActivePreset || stored is not { } old) return;
        var recall = on ? old | part : old & ~part;
        if (recall == old) return;
        ActivePresetRecall = recall;
        if (await Task.Run(() => SetPresetRecallCore(recall)) is null) return;
        // It may have been taken all the same, only not in time.
        var now = await Task.Run(_device.GetPresetRecall);
        if (ActivePresetRecall == recall) ActivePresetRecall = now ?? old;
    }

    /// <summary>Returns once the wiring it asks for is in use and read back.
    /// Null when done, else why not. Blocks.</summary>
    private string? SetPresetRecallCore(PresetRecall recall)
    {
        var status = _device.SetPresetRecall(recall);
        if (status != LinkStatus.Ok)
        {
            var refusal = new VendorRefusal(VC.STORE.PRESET_RECALL, 0, status);
            DeviceRefusal.Post(refusal);
            return refusal.Reason;
        }
        bool wiring = recall.HasFlag(PresetRecall.Wiring), changed = false;
        bool done = _device.Poll(TimeSpan.FromSeconds(5), () =>
        {
            if (_device.GetSaveState() is not { } now) return false;
            if (now.Has(SaveFlags.PresetWiring) == wiring) return true;
            changed = true;
            return false;
        });
        if (!done) return "the device did not change the wiring";
        if (changed || wiring != WiringIsPresets)
        {
            // The pins themselves follow on the device's main loop.
            Thread.Sleep(300);
            FetchAll();
        }
        else
        {
            _dispatcher.TryEnqueue(() => ActivePresetRecall = recall);
        }
        return null;
    }

    // ── What is unsaved ──

    private PresetSnapshot? _savedSnapshot;
    /// <summary>Another sound was loaded: the next full read is the new baseline.</summary>
    private bool _savedSnapshotIsStale;
    /// <summary>Some changes are older than the baseline, so they cannot be listed.</summary>
    private bool _changesPredateSnapshot;
    private readonly List<string> _automaticGroups = new();

    private void UpdateSavedSnapshot() => _savedSnapshot = PresetSnapshot.Capture(this);

    /// <summary>Everything was read back. With unsaved changes a current
    /// baseline still says what they are.</summary>
    private void AdoptFetchedSnapshot()
    {
        if (_savedSnapshot != null && !_savedSnapshotIsStale && PresetsDirty) return;
        UpdateSavedSnapshot();
        _savedSnapshotIsStale = false;
        _changesPredateSnapshot = PresetsDirty;
    }

    /// <summary>A load or a reset replaced the sound. The input source it
    /// brings may follow a little later.</summary>
    private void NoteSoundReplaced() => _dispatcher.TryEnqueue(() =>
    {
        _savedSnapshotIsStale = true;
        _presetSourceSettleUntil = DateTime.UtcNow + PresetSourceSettleTime;
        // It ends with the old sound, unannounced.
        if (SubharmSolo) Task.Run(FetchSubharmRuntimeState);
    });

    private void NoteAutomaticChange(int offset)
    {
        if (PresetDiff.GroupAt(offset) is { } group && !_automaticGroups.Contains(group)) _automaticGroups.Add(group);
    }

    /// <summary>The changes in words, or null when the app has none to list.</summary>
    public string? GetChangeSummary()
    {
        if (_savedSnapshot == null) return null;
        var changes = PresetDiff.Diff(_savedSnapshot, PresetSnapshot.Capture(this), this);
        return changes.Count > 0 ? PresetDiff.FormatSummary(changes) : null;
    }

    /// <summary>Null when no automation changed the sound.</summary>
    public string? AutomaticChangesText()
    {
        if (!HasAutomaticChanges) return null;
        string what = _automaticGroups.Count == 0 ? "the sound" : WordList.Join(_automaticGroups);
        return $"An automation changed {what}. Saving keeps that in the preset too.";
    }

    /// <summary>The text of the question to save, copy or discard first.</summary>
    public string UnsavedChangesText()
    {
        var parts = new List<string>();
        if (PresetsDirty || !HasAutomaticChanges)
        {
            if (GetChangeSummary() is { } summary)
            {
                parts.Add("The current preset has unsaved changes:\n\n" + summary);
                if (_changesPredateSnapshot) parts.Add("There are also changes from before this app connected.");
            }
            else
            {
                parts.Add(_changesPredateSnapshot
                    ? "The current preset has unsaved changes from before this app connected."
                    : "The current preset has unsaved changes.");
            }
        }
        if (AutomaticChangesText() is { } automatic) parts.Add(automatic);
        parts.Add("Save before continuing?");
        return string.Join("\n\n", parts);
    }
}
