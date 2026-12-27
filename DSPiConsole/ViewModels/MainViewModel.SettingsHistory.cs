using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using CsResult = DSPiConsole.Core.Models.CsStatus;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Undo in Settings (<see cref="SettingsHistory"/>). A setter says what it is
/// about to change with one of the NoteEdit calls, which keep what the device
/// holds. A step belongs to one device, and a step of wiring to its owner too:
/// the device itself or one preset.
/// </summary>
public partial class MainViewModel
{
    private readonly SettingsHistory _settingsHistory = new();
    private string? _historySerial;
    /// <summary>The preset whose own wiring is in use, or -1 for the device's.</summary>
    private int _wiringOwner = -1;
    /// <summary>Above 0 while something writes many settings that are one step.</summary>
    private int _historyPaused;
    /// <summary>Above 0 while an edit is on its way, which Undo waits for.</summary>
    private int _editsUnderWay;

    [ObservableProperty]
    private bool _isUndoingSettings;

    /// <summary>What <see cref="UndoSettingsAsync"/> would take back, or null.</summary>
    public SettingsUndoKind? SettingsUndo => _historySerial == _device.SelectedDeviceInfo?.Serial ? _settingsHistory.Last : null;

    public bool CanUndoSettings => SettingsUndo != null && !IsUndoingSettings && IsDeviceConnected && !DeviceFlowRunning
                                   && Volatile.Read(ref _editsUnderWay) == 0;

    // ── Recording ──

    private void NoteWiringEdit() => NoteEdit(SettingsUndoKind.Wiring);
    private void NoteDeviceEdit() => NoteEdit(SettingsUndoKind.Device);

    /// <summary>Any thread, before the change.</summary>
    private void NoteEdit(SettingsUndoKind kind)
    {
        if (Volatile.Read(ref _historyPaused) > 0 || DeviceFlowRunning || IsUndoingSettings || !IsDeviceConnected) return;
        var before = CurrentSettings(kind);
        var serial = _device.SelectedDeviceInfo?.Serial;
        var now = DateTime.UtcNow;
        OnUiThread(() =>
        {
            if (_device.SelectedDeviceInfo?.Serial != serial) return;
            if (_historySerial != serial) _settingsHistory.Forget();
            _historySerial = serial;
            _settingsHistory.Record(kind, before, now);
            OnPropertyChanged(nameof(SettingsUndo));
            // An edit the device refused leaves nothing to go back to.
            _ = DropUnchangedLater();
        });
    }

    private async Task DropUnchangedLater()
    {
        do await Task.Delay(2000);
        while (Volatile.Read(ref _editsUnderWay) > 0);
        if (!CanUndoSettings) return;
        _settingsHistory.DropUnchanged(CurrentSettings, DateTime.UtcNow);
        OnPropertyChanged(nameof(SettingsUndo));
    }

    /// <summary>Notes a change of the controls, which takes until it is disposed.</summary>
    private IDisposable BeginControlsEdit()
    {
        if (CsConfigRead) NoteEdit(SettingsUndoKind.Controls);
        return new EditScope(this, oneStep: false);
    }

    /// <summary>One step for all the wiring written until it is disposed.</summary>
    private IDisposable BeginWiringEdit()
    {
        NoteWiringEdit();
        return new EditScope(this, oneStep: true);
    }

    /// <summary>The hardware settings of a preset file: a step of each kind for
    /// all that is written until it is disposed.</summary>
    internal IDisposable NoteHardwareImport()
    {
        NoteDeviceEdit();
        return BeginWiringEdit();
    }

    private sealed class EditScope : IDisposable
    {
        private readonly MainViewModel _vm;
        private readonly bool _oneStep;

        public EditScope(MainViewModel vm, bool oneStep)
        {
            (_vm, _oneStep) = (vm, oneStep);
            if (oneStep) Interlocked.Increment(ref vm._historyPaused);
            if (Interlocked.Increment(ref vm._editsUnderWay) == 1) Show();
        }

        public void Dispose()
        {
            if (_oneStep) Interlocked.Decrement(ref _vm._historyPaused);
            if (Interlocked.Decrement(ref _vm._editsUnderWay) == 0) Show();
        }

        private void Show() => _vm.OnUiThread(() => _vm.OnPropertyChanged(nameof(SettingsUndo)));
    }

    /// <summary>A restore or an erase replaced everything the steps describe. UI thread.</summary>
    internal void ForgetSettingsHistory(SettingsUndoKind? kind = null)
    {
        _settingsHistory.Forget(kind);
        OnPropertyChanged(nameof(SettingsUndo));
    }

    partial void OnActivePresetChanged(int value) => FollowWiringOwner();

    /// <summary>Earlier wiring must not be written to another owner. UI thread.</summary>
    private void FollowWiringOwner()
    {
        if (SaveState == null) return;   // not known, as after a disconnect
        int owner = WiringIsPresets ? ActivePreset : -1;
        if (owner == _wiringOwner) return;
        _wiringOwner = owner;
        ForgetSettingsHistory(SettingsUndoKind.Wiring);
    }

    // ── What the device holds ──

    private object CurrentSettings(SettingsUndoKind kind) => kind switch
    {
        SettingsUndoKind.Wiring => CurrentWiring(),
        SettingsUndoKind.Controls => CurrentControls(),
        _ => CurrentDeviceSettings(),
    };

    private WiringSnapshot CurrentWiring()
    {
        var io = CurrentPinIOConfig();
        io.InputSource = null;   // chosen in the main window, not in Settings
        return new(io, _decodeConfig);
    }

    private ControlsSnapshot CurrentControls() => new()
    {
        Bindings = _csBindings.ToArray(), Names = _csNames.ToArray(), IrCommands = _csIrCommands.ToArray(),
        Macros = _csMacros.ToArray(), Triggers = _csTriggers.ToArray(),
        Armed = CsAutomationsSupported ? _csAutoStatus?.Armed : null,
        Display = _csDisplayCfg, Pages = _csDisplayPages.ToArray(),
    };

    private DeviceSettingsSnapshot CurrentDeviceSettings() => new(
        _presetStartupMode, _presetDefaultSlot, DeviceSavePolicy, DeviceStartupVolume, DacHwMute,
        OutputLatencySupported ? OutputLatencyStatus.RequestedId : null, LgSoundSyncSupported ? LgSoundSyncEnabled : null,
        DeviceName, string.Join('\0', _inputSourceNames));

    // ── Undo ──

    /// <summary>Take back the last step. Returns what the device did not take.</summary>
    public async Task<IReadOnlyList<string>> UndoSettingsAsync()
    {
        if (!CanUndoSettings) return [];
        _settingsHistory.DropUnchanged(CurrentSettings, DateTime.MaxValue);
        if (_settingsHistory.Take() is not { } step)
        {
            OnPropertyChanged(nameof(SettingsUndo));
            return [];
        }
        IsUndoingSettings = true;
        OnPropertyChanged(nameof(SettingsUndo));
        ulong generation = _device.Generation;
        try
        {
            var problems = step.Before switch
            {
                WiringSnapshot wiring => await PutBackAsync(wiring),
                ControlsSnapshot controls => await Task.Run(() => PutBack(controls)),
                DeviceSettingsSnapshot device => await PutBackAsync(device),
                _ => [],
            };
            return _device.Generation == generation ? problems : [];
        }
        finally { IsUndoingSettings = false; }
    }

    private async Task<IReadOnlyList<string>> PutBackAsync(WiringSnapshot wiring)
    {
        ulong generation = _device.Generation;
        var (problems, notes) = await Task.Run(() => ApplyPinIO(wiring.Io));
        if (_device.Generation != generation) return problems;
        // Why an input stayed on, say.
        if (!CurrentWiring().Io.Equals(wiring.Io)) problems = [.. problems, .. notes];
        if (wiring.Decode != _decodeConfig && !await SetDecodeConfigAsync(wiring.Decode))
            problems = [.. problems, "The decoding of AC-3 and DTS was not changed back"];
        NotifyHardwareConfigPropertiesChanged();
        OnPropertyChanged(OutputSlotsProperty);
        return problems;
    }

    /// <summary>The records that differ. The controls that others name (remote,
    /// display, auxiliary outputs) go first, then the automations. Blocks.</summary>
    private IReadOnlyList<string> PutBack(ControlsSnapshot target)
    {
        var problems = new List<string>();
        lock (_csWriteLock)
        {
            if (_csGeneration is not { } generation || generation != _device.Generation) return problems;
            var live = CurrentControls();
            void Write(string what, Func<byte> set)
            {
                if (_device.Generation != generation) return;
                byte status = set();
                if (status != CsResult.Success) problems.Add($"{what}: {CsResult.Message(status)}");
            }

            // Nothing may start by itself while its actions and controls are replaced.
            bool pauses = live.Armed == true && _device.SetCsAutoArmed(false, clearTrips: false);

            // A slot gives up its pins before another one asks for them.
            foreach (int s in DeviceBackupCsPlan.SlotsToClear(live.Bindings, target.Bindings))
                Write($"Clearing control {s + 1}", () => SetCsBinding(s, CsBinding.Cleared()));
            WriteBindings(containers: true);
            for (int m = 0; m < Math.Min(CsMacroMax, target.Macros.Length); m++)
                if (!target.Macros[m].WireEquals(_csMacros[m]) || !target.Triggers[m].WireEquals(_csTriggers[m]))
                    Write($"Automation {m + 1}", () => SetCsMacro(m, target.Macros[m], CsAutomationsSupported ? target.Triggers[m] : null));
            WriteBindings(containers: false);
            for (int s = 0; s < target.Names.Length; s++)
                if (target.Names[s] != _csNames[s]) Write($"The name of control {s + 1}", () => SetCsName(s, target.Names[s]));
            for (int i = 0; i < target.IrCommands.Length; i++)
                if (!target.IrCommands[i].WireEquals(_csIrCommands[i]))
                    Write($"Remote button {i + 1}", () => SetCsIrCommand(i, target.IrCommands[i]));
            if (CsDisplaySupported)
            {
                // A display that attaches to a device without pages gets some of the firmware's own.
                RefreshCsDisplay();
                if (!target.Display.WireEquals(_csDisplayCfg)) Write("The display's settings", () => SetCsDisplayCfg(target.Display));
                for (int p = 0; p < CsDisplayPageCount; p++)
                    if (!target.Pages[p].WireEquals(_csDisplayPages[p])) Write($"Display page {p + 1}", () => SetCsDisplayPage(p, target.Pages[p]));
            }

            if (_device.Generation != generation) return problems;
            bool armed = target.Armed ?? live.Armed ?? false;
            if (live.Armed != null && armed != (live.Armed == true && !pauses) && !_device.SetCsAutoArmed(armed, clearTrips: false))
                problems.Add($"Automatic Runs was left {(armed ? "off" : "on")}");
            RefreshCsAutoStatus();
        }
        RefreshPinMap(force: true);
        PublishCsReload(true);
        return problems;

        void WriteBindings(bool containers)
        {
            foreach (int s in DeviceBackupCsPlan.BindingWriteOrder(target.Bindings))
                if (target.Bindings[s] is { IsConfigured: true } b && b.IsContainer == containers && !b.WireEquals(_csBindings[s])
                    && SetCsBinding(s, b) is var status and not CsResult.Success)
                    problems.Add($"Control {s + 1}: {CsResult.Message(status)}");
        }
    }

    /// <summary>UI thread.</summary>
    private async Task<IReadOnlyList<string>> PutBackAsync(DeviceSettingsSnapshot old)
    {
        var problems = new List<string>();
        ulong generation = _device.Generation;
        async Task Write(bool differs, string what, Func<Task<bool>> set)
        {
            if (differs && _device.Generation == generation && !await set()) problems.Add($"{what} was not changed back");
        }
        var now = CurrentDeviceSettings();
        await Write((old.StartupMode, old.DefaultSlot) != (now.StartupMode, now.DefaultSlot), "The startup preset",
            () => SetPresetStartup(old.StartupMode, old.DefaultSlot));
        if (old.SavePolicy is { } policy && policy != now.SavePolicy && _device.Generation == generation) SetSavePolicy(policy);
        if (old.StartupVolume is { } volume && volume != now.StartupVolume && _device.Generation == generation) SetStartupVolume(volume);
        await Write(!old.ExternalMute.Equals(now.ExternalMute), "The external mute",
            async () => (await ApplyDacHwMuteAsync(old.ExternalMute))?.Enabled == old.ExternalMute.Enabled);
        if (old.LatencyId is { } latency)
            await Write(latency != now.LatencyId, "The output latency", () => SetOutputLatencyAsync(latency));
        if (old.LgSoundSync is { } lg && lg != now.LgSoundSync && _device.Generation == generation) LgSoundSyncEnabled = lg;
        await Write(old.Name != now.Name, "The device name", () => SetDeviceNameAsync(old.Name));
        var names = old.SourceNames.Split('\0');
        for (int s = 0; s < Math.Min(names.Length, _inputSourceNames.Length); s++)
        {
            int source = s;
            await Write(names[s] != _inputSourceNames[s], $"The name of the {BuiltInInputSourceTitle(s)} input",
                () => SetInputSourceNameAsync(source, names[source]));
        }
        RefreshPinMap(force: true);
        return problems;
    }
}
