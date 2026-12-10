using DSPiConsole.Models;

namespace DSPiConsole.Services;

// The parts of the device backup that need no device: options, progress, the
// report, and the order a restore runs in. Kept apart from
// DeviceBackupService (which drives the view model) so the unit tests can
// compile them without the WinUI app.

/// <summary>What a restore writes. Everything is on by default; a section the
/// backup lacks is left alone whatever its option says.</summary>
public sealed class DeviceBackupRestoreOptions
{
    /// <summary>The stored presets, the startup slot, the persistence modes,
    /// the active preset and its unsaved changes, and the saved master volume.</summary>
    public bool Presets { get; set; } = true;

    /// <summary>Remove presets the device has in slots the backup leaves
    /// empty, so the device ends up with exactly the backed-up set. Only with
    /// <see cref="Presets"/>.</summary>
    public bool RemovePresetsNotInBackup { get; set; } = true;

    /// <summary>Output pins and types, clocking, input wiring, limiters and
    /// decode settings. When off, every restored preset keeps this board's own
    /// wiring.</summary>
    public bool HardwareIo { get; set; } = true;

    /// <summary>The board name, the input source names and the output latency.</summary>
    public bool DeviceSettings { get; set; } = true;

    public bool ControlSurfaces { get; set; } = true;
    public bool ControlInterfaces { get; set; } = true;
    public bool Wireless { get; set; } = true;
}

/// <summary>How far a backup or restore has got: 0..1, and a line for the
/// user ("Reading preset 3 of 7: Movies").</summary>
public readonly record struct DeviceBackupProgress(double Fraction, string Status);

/// <summary>A backup that could not be taken. The message is for the user.
/// When the presets were all read but the device could not be put back as it
/// was, <see cref="Document"/> holds the finished backup, which is still good
/// to save.</summary>
public sealed class DeviceBackupException : Exception
{
    public DeviceBackupException(string message, Exception? inner = null, DeviceBackupDocument? document = null)
        : base(message, inner)
    {
        Document = document;
    }

    public DeviceBackupDocument? Document { get; }

    /// <summary>The lock was refused: another console is applying changes.</summary>
    public bool LockRefused { get; init; }
}

/// <summary>
/// What a restore did, so the user is told rather than left to compare. Lines
/// repeated across presets are folded together: one feature this firmware
/// lacks reads as one line naming how many presets had it.
/// </summary>
public sealed class DeviceBackupRestoreReport
{
    /// <summary>Nothing was written: another console holds the device.</summary>
    public bool LockRefused { get; set; }

    /// <summary>Every step ran (some may still have been skipped or refused).</summary>
    public bool Completed { get; set; }

    /// <summary>The user cancelled. Steps already done stay done.</summary>
    public bool Cancelled { get; set; }

    /// <summary>Why the restore stopped early, for the user; null when it
    /// completed or was cancelled.</summary>
    public string? AbortReason { get; set; }

    /// <summary>A step that writes to the device had started. False after a
    /// cancel or a stop means the device was left exactly as it was.</summary>
    public bool WroteAnything { get; set; }

    /// <summary>Presets written, by display name.</summary>
    public List<string> PresetsRestored { get; } = new();

    /// <summary>Presets removed because the backup left their slots empty.</summary>
    public List<string> PresetsRemoved { get; } = new();

    private readonly CountedLines _skipped = new();
    private readonly CountedLines _failed = new();
    private readonly CountedLines _notes = new();
    private readonly List<(string Line, List<string> Presets)> _presetSkips = new();

    /// <summary>Settings the backup has that this device or firmware can't
    /// take, so they were left as they are.</summary>
    public IReadOnlyList<string> Skipped => _skipped.Lines;

    /// <summary>Writes the device refused or never confirmed.</summary>
    public IReadOnlyList<string> Failed => _failed.Lines;

    /// <summary>Anything else the user should know.</summary>
    public IReadOnlyList<string> Notes => _notes.Lines;

    /// <summary>Per-preset skips, one line per distinct reason.</summary>
    public IReadOnlyList<string> PresetSkips
    {
        get
        {
            var lines = new List<string>(_presetSkips.Count);
            foreach (var (line, presets) in _presetSkips)
                lines.Add(FoldPresetSkip(line, presets));
            return lines;
        }
    }

    public bool HasProblems =>
        LockRefused || AbortReason != null || _failed.Count > 0 || _skipped.Count > 0 || _presetSkips.Count > 0;

    public void Skip(string line) => _skipped.Add(line);
    public void Fail(string line) => _failed.Add(line);
    public void Note(string line) => _notes.Add(line);

    /// <summary>A skip that belongs to one preset. The same reason from
    /// several presets becomes one line.</summary>
    public void AddPresetSkip(string preset, string line)
    {
        foreach (var (existing, presets) in _presetSkips)
        {
            if (existing != line) continue;
            if (!presets.Contains(preset)) presets.Add(preset);
            return;
        }
        _presetSkips.Add((line, new List<string> { preset }));
    }

    /// <summary>"Movies: X" for one preset, "X (in 3 presets: A, B, C)" for
    /// several, naming at most three.</summary>
    internal static string FoldPresetSkip(string line, IReadOnlyList<string> presets)
    {
        if (presets.Count == 1) return $"{presets[0]}: {line}";
        const int named = 3;
        string names = string.Join(", ", presets.Take(named));
        if (presets.Count > named) names += $" and {presets.Count - named} more";
        return $"{line} (in {presets.Count} presets: {names})";
    }

    /// <summary>Lines in first-seen order; a repeated one gains a count.</summary>
    private sealed class CountedLines
    {
        private readonly List<string> _order = new();
        private readonly Dictionary<string, int> _counts = new();

        public int Count => _order.Count;

        public void Add(string line)
        {
            if (_counts.TryGetValue(line, out int n)) { _counts[line] = n + 1; return; }
            _counts[line] = 1;
            _order.Add(line);
        }

        public IReadOnlyList<string> Lines =>
            _order.Select(l => _counts[l] > 1 ? $"{l} ({_counts[l]} times)" : l).ToList();
    }
}

/// <summary>How long each wait may take. A board on Wi-Fi or behind a DSPi
/// Link hub gets more time for every round trip and notification.</summary>
public sealed record DeviceBackupTiming(
    TimeSpan Reload,         // a preset load or reset, until its re-read has landed
    TimeSpan SourceSettle,   // a load's input source switch, which follows its re-read
    TimeSpan WriteSettle,    // writes in flight before a save snapshots the state
    TimeSpan Flash,          // a deferred flash write showing in the directory
    TimeSpan LockRenewAfter, // hubs drop a lock after 60 s (spec 7.7)
    TimeSpan SourceLand)     // a restored preset's input source reading back active before its save
{
    // A lock is renewed every 20 s, checked between steps and inside the
    // long ones, so even a slow step leaves a wide margin before the 60 s cap.
    // A source switch waits for the fade and the DAC mute hold (up to 500 ms)
    // and, in with-preset IO mode, behind the pin changes applied just before.
    public static readonly DeviceBackupTiming Usb = new(
        TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(150),
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(4));

    public static readonly DeviceBackupTiming Network = new(
        TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2.5), TimeSpan.FromMilliseconds(600),
        TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8));
}

/// <summary>The device a restore writes to, as read when it starts.</summary>
public sealed record DeviceBackupTarget
{
    public int SlotCount { get; init; } = 10;
    public ushort OccupiedMask { get; init; }
    public int ActiveSlot { get; init; }
    public byte OutputConfigMode { get; init; } = 1;
    public byte MasterVolumeMode { get; init; }
    public byte StartupMode { get; init; }
    public byte DefaultSlot { get; init; }

    // What the firmware implements (SYS.PAGE_COMMANDS).
    public bool CanSetOutputConfigMode { get; init; } = true;
    public bool CanSetMasterVolumeMode { get; init; } = true;
    public bool CanSaveMasterVolume { get; init; } = true;
    public bool CanSaveOutputConfig { get; init; } = true;
    public bool CanSetStartup { get; init; } = true;
    public bool CanFactoryReset { get; init; } = true;
    public bool CanSavePresets { get; init; } = true;
    public bool CanLoadPresets { get; init; } = true;
    public bool CanDeletePresets { get; init; } = true;

    public bool IsOccupied(int slot) => slot >= 0 && slot < 16 && (OccupiedMask & (1 << slot)) != 0;
}

public enum DeviceBackupStepKind
{
    /// <summary>STORE.OUTPUT_CONFIG_MODE (Value).</summary>
    OutputConfigMode,
    /// <summary>ROUTE.MASTER_VOLUME_MODE (Value).</summary>
    MasterVolumeMode,
    /// <summary>The radio settings inputs depend on (Bluetooth, AirPlay),
    /// before any preset selects one (DeviceBackupService.Sections.cs).</summary>
    WirelessInputs,
    /// <summary>Independent output-config mode: the device-wide IO, applied
    /// once from Document before the presets.</summary>
    IndependentOutputConfig,
    /// <summary>The independent-mode startup master volume (Db), saved with
    /// MASTER_VOLUME_SAVE.</summary>
    SavedMasterVolume,
    /// <summary>Reset, apply Preset's document, save it to its slot.</summary>
    RestorePreset,
    /// <summary>Delete Slot.</summary>
    RemovePreset,
    /// <summary>STORE.STARTUP (Value = mode, Slot = default slot).</summary>
    StartupSlot,
    /// <summary>Load Slot, the backup's active preset.</summary>
    LoadActivePreset,
    /// <summary>Apply Document (the backup's unsaved state) and leave it unsaved.</summary>
    ApplyUnsavedChanges,
    /// <summary>The live master volume in independent mode (Db).</summary>
    IndependentMasterVolume,
    /// <summary>STORE.OUTPUT_CONFIG_SAVE of the live IO.</summary>
    SaveOutputConfig,
    /// <summary>Board name, input source names, output latency.</summary>
    DeviceSettings,
    /// <summary>Control Surfaces, control interfaces and the network part of
    /// wireless (DeviceBackupService.Sections.cs).</summary>
    OtherSections,
}

public sealed record DeviceBackupStep(
    DeviceBackupStepKind Kind,
    int Slot = -1,
    int Value = 0,
    float Db = 0f,
    DeviceBackupPreset? Preset = null,
    PresetDocument? Document = null)
{
    /// <summary>Share of the progress bar: a preset is a reset, a full apply
    /// and a flash save; most other steps are one write.</summary>
    public int Weight => Kind switch
    {
        DeviceBackupStepKind.RestorePreset => 8,
        DeviceBackupStepKind.LoadActivePreset or DeviceBackupStepKind.ApplyUnsavedChanges
            or DeviceBackupStepKind.IndependentOutputConfig => 3,
        _ => 1,
    };
}

/// <summary>
/// The order a restore runs in, and what it leaves out. Pure: it reads the
/// backup, the options and what the target device reported, and notes in the
/// report every part it can't restore.
///
/// The modes come first, since they decide what a preset save stores and
/// what a load or reset touches; then the radio settings inputs depend on,
/// so every input a preset selects is there. In independent output-config mode the
/// device-wide IO is applied before the presets: loads and resets leave it
/// alone in that mode, so it holds through them, and each preset's input
/// source then finds its input switched on. The saved master volume goes
/// early for the same reason: the live value it passes through is replaced by
/// each preset (with-preset mode) or set at the end (independent mode). Then
/// each preset, removals, the startup slot, the active preset and its unsaved
/// changes, and the independent values that a preset load must not clobber.
/// </summary>
public static class DeviceBackupPlan
{
    public static IReadOnlyList<DeviceBackupStep> Build(
        DeviceBackupDocument doc, DeviceBackupRestoreOptions options, DeviceBackupTarget target,
        DeviceBackupRestoreReport report)
    {
        var steps = new List<DeviceBackupStep>();
        var dir = doc.Directory;
        bool presets = options.Presets;
        int slots = target.SlotCount;

        // ── Persistence modes ──
        byte ioMode = target.OutputConfigMode;
        byte volumeMode = target.MasterVolumeMode;
        if (presets && dir?.OutputConfigMode is int om)
        {
            byte want = om == 1 ? (byte)1 : (byte)0;   // the firmware stores anything else as independent
            if (want != ioMode)
            {
                if (target.CanSetOutputConfigMode)
                {
                    steps.Add(new DeviceBackupStep(DeviceBackupStepKind.OutputConfigMode, Value: want));
                    ioMode = want;
                }
                else report.Skip("Output configuration mode (not supported by this firmware)");
            }
        }
        if (presets && dir?.MasterVolumeMode is int mm)
        {
            byte want = mm == 1 ? (byte)1 : (byte)0;
            if (want != volumeMode)
            {
                if (target.CanSetMasterVolumeMode)
                {
                    steps.Add(new DeviceBackupStep(DeviceBackupStepKind.MasterVolumeMode, Value: want));
                    volumeMode = want;
                }
                else report.Skip("Master volume mode (not supported by this firmware)");
            }
        }

        // Bluetooth and AirPlay before anything selects an input: a preset
        // whose input is Bluetooth must find it on, or it is saved on USB.
        if (options.Wireless && doc.Wireless != null)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.WirelessInputs));

        // The state the device-wide values come from: what was live when the
        // backup was taken. Every captured preset carries the same device-wide
        // values in independent mode (a load leaves them alone), so a preset
        // stands in when there was no unsaved state.
        var restorable = presets ? RestorablePresets(doc, target, report) : new List<DeviceBackupPreset>();
        var activePreset = dir?.ActiveSlot is int a ? doc.Presets?.LastOrDefault(p => p.Slot == a && p.Document != null) : null;
        var liveSource = doc.Live ?? activePreset?.Document
                         ?? doc.Presets?.FirstOrDefault(p => p.Document != null)?.Document;

        // In with-preset mode the wiring lives in each preset, so without the
        // presets there is nothing to put it in.
        if (options.HardwareIo && !presets && ioMode == 1 && liveSource != null)
            report.Skip("Hardware configuration (this device stores it with each preset, so it is restored with "
                        + "the presets; tick Presets as well to restore it)");

        bool independentIo = options.HardwareIo && ioMode == 0 && liveSource != null;
        if (independentIo)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.IndependentOutputConfig, Document: liveSource));

        if (presets && dir?.SavedMasterVolumeDb is float saved)
        {
            if (target.CanSaveMasterVolume)
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.SavedMasterVolume, Db: saved));
            else
                report.Skip("Saved master volume (not supported by this firmware)");
        }

        // ── Presets ──
        if (restorable.Count > 0)
        {
            if (!target.CanSavePresets)
            {
                report.Skip("Presets (saving presets is not supported by this firmware)");
                restorable.Clear();
            }
            else
            {
                if (!target.CanFactoryReset)
                    report.Note("This firmware cannot reset its live settings, so each preset was written over the one "
                                + "before it; a setting the backup does not carry may have carried over.");
                foreach (var p in OrderForSaving(restorable, target.ActiveSlot))
                    steps.Add(new DeviceBackupStep(DeviceBackupStepKind.RestorePreset, Slot: p.Slot, Preset: p));
            }
        }

        if (presets && options.RemovePresetsNotInBackup && doc.Presets != null && target.CanSavePresets)
        {
            foreach (int slot in SlotsToRemove(doc, target))
            {
                if (target.CanDeletePresets)
                    steps.Add(new DeviceBackupStep(DeviceBackupStepKind.RemovePreset, Slot: slot));
                else
                    report.Skip($"Removing preset {slot + 1} (not supported by this firmware)");
            }
        }

        // ── Directory ──
        if (presets && dir != null && (dir.StartupMode != null || dir.DefaultSlot != null))
        {
            int mode = dir.StartupMode ?? target.StartupMode;
            int def = dir.DefaultSlot ?? target.DefaultSlot;
            if (mode is not (0 or 1))
                report.Skip($"Startup preset (startup mode {mode} is not known to this firmware)");
            else if (def < 0 || def >= slots)
                report.Skip($"Startup preset (slot {def + 1} is beyond this device's {slots} preset slots)");
            else if (mode != target.StartupMode || def != target.DefaultSlot)
            {
                if (target.CanSetStartup)
                    steps.Add(new DeviceBackupStep(DeviceBackupStepKind.StartupSlot, Slot: def, Value: mode));
                else
                    report.Skip("Startup preset (not supported by this firmware)");
            }
        }

        bool activeLoaded = false;
        if (presets && dir?.ActiveSlot is int active)
        {
            if (active < 0 || active >= slots)
                report.Skip($"Active preset (slot {active + 1} is beyond this device's {slots} preset slots)");
            else if (!target.CanLoadPresets)
                report.Skip("Active preset (loading presets is not supported by this firmware)");
            else
            {
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.LoadActivePreset, Slot: active));
                activeLoaded = true;
            }
        }
        if (presets && doc.Live != null)
        {
            if (activeLoaded)
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.ApplyUnsavedChanges, Document: doc.Live));
            else
                report.Skip("Unsaved changes (the preset they belong to could not be selected)");
        }

        // ── Device-wide values a load must not clobber ──
        if (presets && volumeMode == 0 && liveSource != null)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.IndependentMasterVolume, Db: liveSource.Global.MasterVolumeDb));

        if (independentIo)
        {
            if (target.CanSaveOutputConfig)
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.SaveOutputConfig));
            else
                report.Skip("Saving the output configuration (not supported by this firmware); "
                            + "it was applied but lasts only until the device restarts");
        }

        if (options.DeviceSettings && doc.DeviceSettings != null)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.DeviceSettings));

        if (options.ControlSurfaces || options.ControlInterfaces || options.Wireless)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.OtherSections));

        return steps;
    }

    /// <summary>The backup's presets this device can take, one per slot (the
    /// last wins if a hand-edited file repeats one). The rest are reported.</summary>
    internal static List<DeviceBackupPreset> RestorablePresets(
        DeviceBackupDocument doc, DeviceBackupTarget target, DeviceBackupRestoreReport report)
    {
        var bySlot = new SortedDictionary<int, DeviceBackupPreset>();
        if (doc.Presets == null) return new List<DeviceBackupPreset>();
        foreach (var p in doc.Presets)
        {
            if (p.Slot < 0 || p.Slot >= target.SlotCount)
            {
                report.Skip($"Preset \"{p.DisplayName}\" (slot {p.Slot + 1} is beyond this device's {target.SlotCount} preset slots)");
                continue;
            }
            if (p.Document == null || p.Document.Channels.Count == 0)
            {
                report.Skip($"Preset \"{p.DisplayName}\" (the backup holds no settings for it)");
                continue;
            }
            if (bySlot.ContainsKey(p.Slot))
                report.Note($"The backup lists preset slot {p.Slot + 1} more than once; the last one was used.");
            bySlot[p.Slot] = p;
        }
        return bySlot.Values.ToList();
    }

    /// <summary>
    /// Slot order for saving. A save is confirmed by the directory showing its
    /// slot occupied and active, which says nothing if the slot already was
    /// both: so the device's active slot is not saved first when another slot
    /// can go before it (after that save, another slot is the active one).
    /// </summary>
    internal static IEnumerable<DeviceBackupPreset> OrderForSaving(IReadOnlyList<DeviceBackupPreset> presets, int deviceActiveSlot)
    {
        var ordered = presets.OrderBy(p => p.Slot).ToList();
        if (ordered.Count >= 2 && ordered[0].Slot == deviceActiveSlot)
        {
            var first = ordered[0];
            ordered.RemoveAt(0);
            ordered.Add(first);
        }
        return ordered;
    }

    /// <summary>
    /// What a restored preset's "independent master volume" skip becomes.
    /// From a backup in independent mode the master volume is restored on its
    /// own, so the line goes (null). From one with per-preset volumes it means
    /// those could not be restored on this device, and says so. With the mode
    /// unknown the apply's own line stands.
    /// </summary>
    public static string? MasterVolumeSkip(string line, int? backupMasterVolumeMode) => backupMasterVolumeMode switch
    {
        0 => null,
        1 => "Master volume (this device keeps one master volume for every preset, so the presets' own master "
             + "volumes could not be restored)",
        _ => line,
    };

    /// <summary>
    /// The backup's own warnings about values a preset stores but a load does
    /// not bring back while the device runs in independent mode: the walk can
    /// only read what a load makes live, so every captured preset holds the
    /// device-wide value instead. A restore does not try to bring them back.
    /// </summary>
    public static IEnumerable<string> DormantValueWarnings(int masterVolumeMode, int outputConfigMode, int presetCount)
    {
        if (presetCount <= 0) yield break;
        if (masterVolumeMode == 0)
            yield return "This device uses one master volume for all presets, so the master volume each preset keeps "
                         + "for per-preset mode could not be read; every preset here holds the device's master volume.";
        if (outputConfigMode == 0)
            yield return "This device uses one hardware configuration for all presets, so the wiring each preset keeps "
                         + "for per-preset mode could not be read; every preset here holds the device's hardware configuration.";
    }

    /// <summary>Occupied slots on the device that the backup leaves empty.
    /// A slot the backup had but could not read, or lists without settings,
    /// is kept: the backup says nothing about what it should hold.</summary>
    internal static IEnumerable<int> SlotsToRemove(DeviceBackupDocument doc, DeviceBackupTarget target)
    {
        var keep = new HashSet<int>();
        if (doc.Presets != null)
            foreach (var p in doc.Presets) keep.Add(p.Slot);
        if (doc.Directory?.OccupiedSlots is { } occupied)
            foreach (int s in occupied) keep.Add(s);
        for (int slot = 0; slot < target.SlotCount; slot++)
            if (target.IsOccupied(slot) && !keep.Contains(slot))
                yield return slot;
    }
}
