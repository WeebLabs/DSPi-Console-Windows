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
    /// <summary>The stored presets, the startup slot and the active preset.</summary>
    public bool Presets { get; set; } = true;

    /// <summary>Remove presets the device has in slots the backup leaves
    /// empty, so the device ends up with exactly the backed-up set. Only with
    /// <see cref="Presets"/>.</summary>
    public bool RemovePresetsNotInBackup { get; set; } = true;

    /// <summary>Output pins and types, clocking, input wiring, limiters and
    /// decode settings. When off, the device keeps its own, also for presets
    /// that had wiring of their own.</summary>
    public bool HardwareIo { get; set; } = true;

    /// <summary>The board name, the input source names, the master volume, when
    /// settings are saved, and the output latency.</summary>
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

    /// <summary>Something could not be put back after the run.</summary>
    public bool PutBackIncomplete { get; private set; }

    /// <summary>The device went away while it was muted.</summary>
    public bool StaysMuted { get; set; }

    public void PutBackFailed(string line)
    {
        PutBackIncomplete = true;
        Fail(line);
    }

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
    TimeSpan SourceSettle,   // a load's input source or pin change, which follows its re-read
    TimeSpan WriteSettle,    // writes in flight before a save stores the state
    TimeSpan LockRenewAfter, // hubs drop a lock after 60 s (spec 7.7)
    TimeSpan SourceLand)     // a restored preset's input source reading back active before its save
{
    // A lock is renewed every 20 s, checked between steps and inside the
    // long ones, so even a slow step leaves a wide margin before the 60 s cap.
    // A source switch waits for the fade and the DAC mute hold (up to 500 ms)
    // and, for a preset with wiring of its own, the pin changes before it.
    public static readonly DeviceBackupTiming Usb = new(
        TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(150),
        TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(4));

    public static readonly DeviceBackupTiming Network = new(
        TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(600),
        TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8));
}

/// <summary>The device a restore writes to, as read when it starts.</summary>
public sealed record DeviceBackupTarget
{
    public int SlotCount { get; init; } = 10;
    public ushort OccupiedMask { get; init; }
    public int ActiveSlot { get; init; }
    public byte StartupMode { get; init; }
    public byte DefaultSlot { get; init; }
    /// <summary>The output latency option it is on; 0 when it has none.</summary>
    public byte LatencyId { get; init; }

    public bool IsOccupied(int slot) => slot >= 0 && slot < 16 && (OccupiedMask & (1 << slot)) != 0;
}

public enum DeviceBackupStepKind
{
    /// <summary>The radio settings inputs depend on (Bluetooth, AirPlay, VBAN),
    /// before any preset selects one (DeviceBackupService.Sections.cs).</summary>
    WirelessInputs,
    /// <summary>A longer output latency (Value), before any wiring: the device
    /// takes no PWM output while it is on one of the shortest.</summary>
    LongerLatency,
    /// <summary>The device's own inputs, outputs and pins, with its limiters and
    /// decode settings (Hardware), before the presets that use them.</summary>
    Hardware,
    /// <summary>Reset the sound, apply Preset's document, save it to its slot.</summary>
    RestorePreset,
    /// <summary>Delete Slot.</summary>
    RemovePreset,
    /// <summary>STORE.STARTUP (Value = mode, Slot = default slot).</summary>
    StartupSlot,
    /// <summary>Load Slot, the backup's active preset.</summary>
    LoadActivePreset,
    /// <summary>Apply Document (a version 1 backup's unsaved state) and leave it unsaved.</summary>
    ApplyUnsavedChanges,
    /// <summary>Names, master volume, when settings are saved, output latency.</summary>
    DeviceSettings,
    /// <summary>Control Surfaces, control interfaces and the network part of
    /// wireless (DeviceBackupService.Sections.cs).</summary>
    OtherSections,
}

public sealed record DeviceBackupStep(
    DeviceBackupStepKind Kind,
    int Slot = -1,
    int Value = 0,
    DeviceBackupPreset? Preset = null,
    PresetDocument? Document = null)
{
    /// <summary>Share of the progress bar: a preset is a reset, a full apply
    /// and a flash save; most other steps are one write.</summary>
    public int Weight => Kind switch
    {
        DeviceBackupStepKind.RestorePreset => 8,
        DeviceBackupStepKind.LoadActivePreset or DeviceBackupStepKind.ApplyUnsavedChanges
            or DeviceBackupStepKind.Hardware => 3,
        _ => 1,
    };
}

/// <summary>
/// The order a restore runs in, and what it leaves out. Pure: it reads the
/// backup, the options and what the target device reported, and notes in the
/// report every part it can't restore.
///
/// The radio settings come first, so that every input a preset selects is there,
/// then the device's own wiring, which the presets run on. Then each preset,
/// removals, the startup slot and the active preset. Loading that one may
/// change the volume, so the device settings follow it. Only a longer output
/// latency goes ahead of the wiring, which may need it; a shorter one waits,
/// since the device's own wiring may not allow it.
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

        // Wireless inputs before anything selects an input: a preset
        // whose input is Bluetooth must find it on, or it is saved on USB.
        if (options.Wireless && doc.Wireless != null)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.WirelessInputs));
        if (options.DeviceSettings && doc.DeviceSettings?.OutputLatencyId is <= 255 and var latency
            && target.LatencyId > 0 && latency > target.LatencyId)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.LongerLatency, Value: latency));
        if (options.HardwareIo && doc.Hardware != null)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.Hardware));

        var restorable = presets ? RestorablePresets(doc, target, report) : new List<DeviceBackupPreset>();

        // ── Presets ──
        foreach (var p in restorable)
            steps.Add(new DeviceBackupStep(DeviceBackupStepKind.RestorePreset, Slot: p.Slot, Preset: p));
        if (presets && options.RemovePresetsNotInBackup && doc.Presets != null)
            foreach (int slot in SlotsToRemove(doc, target))
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.RemovePreset, Slot: slot));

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
                steps.Add(new DeviceBackupStep(DeviceBackupStepKind.StartupSlot, Slot: def, Value: mode));
        }

        bool activeLoaded = false;
        if (presets && dir?.ActiveSlot is int active)
        {
            if (active < 0 || active >= slots)
                report.Skip($"Active preset (slot {active + 1} is beyond this device's {slots} preset slots)");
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
