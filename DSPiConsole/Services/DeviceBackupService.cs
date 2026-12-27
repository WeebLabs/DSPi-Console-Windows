using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.ViewModels;

namespace DSPiConsole.Services;

/// <summary>
/// Backs up everything a device stores to one file, and restores it, also
/// onto a board that has since gone back to older firmware: each setting goes
/// through the ordinary view model setters (as a .dspipreset import does,
/// <see cref="PresetFileService"/>), gated on what the connected firmware
/// implements, and whatever it can't take is reported rather than written.
///
/// No command reads a stored preset without loading it, so a backup loads
/// each occupied slot in turn, waits until the device has applied it and the
/// view model has read it back (MainViewModel.Backup.cs), and captures it;
/// then it puts the device back as it was.
///
/// Call both from the UI thread. Each sets MainViewModel.DeviceFlowRunning
/// for its whole length, which the main window uses to keep the rest of the
/// app from changing the device meanwhile (its own dialog is modal): a backup
/// loads every preset, so the sound changes while it runs. Each run holds the
/// device lock throughout.
/// </summary>
public static partial class DeviceBackupService
{
    public const string FileExtension = DeviceBackupDocument.FileExtension;

    /// <summary>What the main window and the menus call the unsaved state.</summary>
    private const string UnsavedChangesName = "Unsaved changes";

    // ── Sections filled in by DeviceBackupService.Sections.cs ───────────

    /// <summary>Fill <paramref name="doc"/>'s ControlSurfaces, ControlInterfaces
    /// and Wireless sections. Runs once per backup, holding the device lock,
    /// before any preset is loaded; leave a section null when the device has
    /// nothing for it.</summary>
    private static partial Task CaptureSectionsAsync(
        MainViewModel vm, DeviceBackupDocument doc, Func<Task> keepLock, CancellationToken ct);

    /// <summary>Write <paramref name="doc"/>'s ControlSurfaces, ControlInterfaces
    /// and the network part of its Wireless section (the inputs part ran before
    /// the presets), each only when its option is on and the section is
    /// present. Runs last in a restore, holding the device lock;
    /// <paramref name="keepLock"/> renews it when due, for between writes.
    /// Record every part the firmware lacks in <c>report.Skip</c> and every
    /// refused write in <c>report.Fail</c>; don't throw for either.</summary>
    private static partial Task RestoreSectionsAsync(
        DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        DeviceBackupRestoreReport report, DeviceQuiet quiet, Func<Task> keepLock, CancellationToken ct);

    // ── Files ───────────────────────────────────────────────────────────

    public static string Serialize(DeviceBackupDocument doc) => DeviceBackupJson.Serialize(doc);

    /// <summary>Throws <see cref="InvalidDataException"/> with a user-facing
    /// message for a file that isn't a backup or is from a newer layout.</summary>
    public static DeviceBackupDocument Deserialize(string json) => DeviceBackupJson.Deserialize(json);

    // ── Backup ──────────────────────────────────────────────────────────

    /// <summary>
    /// Read everything the device stores. Throws <see cref="DeviceBackupException"/>
    /// (message for the user) when the backup can't be taken, and
    /// <see cref="OperationCanceledException"/> when cancelled; in both cases
    /// the device has been put back as far as it could be first. When every
    /// preset was read but the put-back failed, the exception carries the
    /// finished backup in <see cref="DeviceBackupException.Document"/>.
    /// </summary>
    public static async Task<DeviceBackupDocument> CaptureAsync(
        MainViewModel vm, IProgress<DeviceBackupProgress>? progress, CancellationToken ct)
    {
        if (!vm.IsDeviceConnected) throw new DeviceBackupException("No DSPi is connected.");
        var device = vm.Device;
        var timing = TimingFor(vm);

        // The rest of the app stays inert until this returns.
        using var flow = vm.BeginDeviceFlow();

        progress?.Report(new DeviceBackupProgress(0, "Waiting for the device"));
        using var lease = await LockLease.AcquireAsync(device, LinkLockFlow.BackingUpDevice, timing.LockRenewAfter)
            ?? throw new DeviceBackupException(LockRefusedMessage("back up")) { LockRefused = true };

        // Edits still on their way (a slider's last value, a filter edit's
        // 500 ms deferred send) must land on the state they were made to, not
        // on a preset the walk below has loaded.
        await vm.QuiesceAsync(Max(timing.WriteSettle, TimeSpan.FromMilliseconds(700)), ct);
        if (await Task.Run(() => device.GetSaveState(), ct) is not { } state)
            throw new DeviceBackupException(DisconnectedOr(vm, "The device did not say what it has stored."));
        if (state.Has(SaveFlags.SoundChanged | SaveFlags.SoundAutomatic))
            throw new DeviceBackupException(UnsavedSoundMessage);
        if (state.Has(SaveFlags.Temporary))
            throw new DeviceBackupException(TemporarySettingsMessage);

        string? serial = device.SelectedDeviceInfo?.Serial;
        // Loading presets moves the input and the volumes, which are put back
        // at the end; the hold keeps the device from storing them meanwhile.
        using var hold = await BeginHoldAsync(device);
        var listening = await Task.Run(() => DeviceListening.Read(device));
        DeviceQuiet? quiet = null;

        DeviceBackupDocument? doc = null;
        Exception? failure = null;
        bool reload = false;
        int active = -1;
        try
        {
            progress?.Report(new DeviceBackupProgress(0.02, "Reading device settings"));
            if (!await vm.RefetchSettledAsync())
                throw new IOException(DisconnectedOr(vm, "The device's settings could not be read."));
            EnsureConnected(vm);
            var dir = await Task.Run(() => device.GetPresetDirectory(), ct)
                      ?? throw new IOException(DisconnectedOr(vm, "The device's preset list could not be read."));

            int slotCount = MainViewModel.PresetSlotCount;
            active = dir.ActiveSlot < slotCount ? dir.ActiveSlot : Math.Clamp(vm.ActivePreset, 0, slotCount - 1);
            var occupied = Enumerable.Range(0, slotCount).Where(s => (dir.OccupiedMask & (1 << s)) != 0).ToList();

            var warnings = new List<string>();
            var backup = doc = new DeviceBackupDocument
            {
                Meta = new DeviceBackupMeta
                {
                    SavedUtc = DateTimeOffset.UtcNow,
                    AppVersion = AppInfo.Version,
                    FirmwareVersion = vm.DeviceFirmwareVersion?.ToString(),
                    Platform = vm.Platform,
                    Serial = device.SelectedDeviceInfo?.Serial,
                    DeviceName = vm.DeviceNameSupported ? vm.DeviceName : null,
                    WireFormatVersion = device.WireFormatVersion,
                    Warnings = warnings,
                },
                Directory = new DeviceBackupDirectory
                {
                    StartupMode = dir.StartupMode,
                    DefaultSlot = dir.StartupSlot,
                    ActiveSlot = active,
                    OccupiedSlots = occupied,
                },
                Presets = new List<DeviceBackupPreset>(),
                DeviceSettings = CaptureDeviceSettings(vm),
            };

            await CaptureSectionsAsync(vm, backup, lease.RenewIfDueAsync, ct);
            if (backup.Meta.Warnings is { } added && !ReferenceEquals(added, warnings)) warnings.AddRange(added);
            backup.Meta.Warnings = warnings;

            // The device's own wiring shows only while no preset replaces it.
            void NoteHardware()
            {
                if (backup.Hardware == null && !vm.WiringIsPresets)
                    backup.Hardware = DeviceBackupHardware.From(PresetFileService.Capture(vm));
            }
            void AddPreset(int slot)
            {
                string name = vm.StoredPresetName(slot);
                backup.Presets!.Add(new DeviceBackupPreset
                {
                    Slot = slot, Name = name, Document = PresetFileService.Capture(vm, name.Length > 0 ? name : null),
                });
                NoteHardware();
            }

            // Nothing is unsaved, so the live sound is the active preset's. An
            // input or volume it recalls may have been changed since: that is
            // no unsaved change, and only a load shows what is stored.
            NoteHardware();
            bool recalls = (vm.ActivePresetRecall & (PresetRecall.Input | PresetRecall.ListeningVolume | PresetRecall.MasterVolume)) != 0;
            if (!recalls && occupied.Contains(active)) AddPreset(active);

            var others = recalls ? occupied : occupied.Where(s => s != active).ToList();
            if (others.Count > 0 || backup.Hardware == null) quiet = await Task.Run(() => DeviceQuiet.Begin(device, heldByCaller: true));
            for (int i = 0; i < others.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                await lease.RenewIfDueAsync();
                EnsureConnected(vm);
                int slot = others[i];
                string display = vm.GetPresetName(slot);
                progress?.Report(new DeviceBackupProgress(
                    0.05 + 0.85 * i / others.Count, $"Reading preset {i + 1} of {others.Count}: {display}"));

                reload = true;
                bool loaded = await vm.LoadPresetSettledAsync(slot, timing.SourceSettle, quiet!.Renew) == PresetResult.Ok;
                EnsureConnected(vm);
                if (!loaded)
                {
                    warnings.Add($"Preset {slot + 1} \"{display}\" was not backed up: the device would not load it.");
                    continue;
                }
                if (vm.ActivePreset != slot)
                {
                    warnings.Add($"Preset {slot + 1} \"{display}\" was not backed up: the device did not stay on it after "
                                 + "loading it (a control on the device may have switched presets meanwhile).");
                    continue;
                }
                AddPreset(slot);
            }
            ct.ThrowIfCancellationRequested();
            if (backup.Hardware == null)
            {
                // Every preset has its own. Loading the active one again undoes this.
                reload = true;
                if (await vm.SetPresetRecallSettledAsync(vm.ActivePresetRecall & ~PresetRecall.Wiring) is { } why)
                    warnings.Add($"The device's own inputs, outputs and pins were not backed up: {why}.");
                EnsureConnected(vm);
                NoteHardware();
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        string? putBackProblem = null;
        bool here = await WaitForSameBoardAsync(vm, serial);
        if (reload && !here)
        {
            putBackProblem = "The device was not put back as it was: an input, a volume or another preset may be in use now.";
        }
        else if (reload)
        {
            progress?.Report(new DeviceBackupProgress(0.92, "Putting the device back as it was"));
            try
            {
                if (await vm.LoadPresetSettledAsync(active, TimeSpan.Zero, quiet is { } q ? q.Renew : null) != PresetResult.Ok)
                    putBackProblem = $"Preset {active + 1} could not be selected again; select it from the preset menu.";
                if (!await Task.Run(() => listening.PutBack(device)))
                    putBackProblem = $"{putBackProblem} The input or volume could not be put back.".TrimStart();
                await vm.RefetchSettledAsync();
            }
            catch (Exception ex)
            {
                putBackProblem = $"The device could not be put back as it was ({Describe(ex)}).";
            }
        }
        bool released = await Task.Run(() =>
        {
            bool done = quiet?.Release() ?? true;
            hold.Save();
            return done;
        });
        if (!released) putBackProblem = $"{putBackProblem} {StaysMutedText}".TrimStart();

        if (failure is OperationCanceledException)
        {
            throw new OperationCanceledException(
                putBackProblem == null ? "The backup was cancelled." : $"The backup was cancelled. {putBackProblem}",
                failure, ct);
        }
        if (failure != null)
        {
            string message = $"The backup could not be completed: {Describe(failure)}";
            throw new DeviceBackupException(putBackProblem == null ? message : $"{message} {putBackProblem}", failure);
        }
        doc!.Presets!.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        if (doc.Meta.Warnings is { Count: 0 }) doc.Meta.Warnings = null;
        if (putBackProblem != null)
            throw new DeviceBackupException($"The backup is complete, but {Lower(putBackProblem)}", null, doc);

        progress?.Report(new DeviceBackupProgress(1, "Backup complete"));
        return doc;
    }

    private static DeviceBackupDeviceSettings CaptureDeviceSettings(MainViewModel vm)
    {
        var settings = new DeviceBackupDeviceSettings { MasterVolumeDb = vm.MasterVolumeDb };
        if (vm.DeviceStartupVolume is { } start)
            settings.StartupVolume = new DeviceBackupStartupVolume { Fixed = start.Fixed, Db = start.Db };
        if (vm.DeviceSavePolicy is { } policy)
            settings.SavePolicy = new DeviceBackupSavePolicy { WhenSilent = policy.WhenSilent, Seconds = policy.Seconds };
        if (vm.DeviceNameSupported) settings.DeviceName = vm.DeviceName;
        if (vm.InputSourceNamesSupported)
        {
            // Bluetooth's name is read only on radio builds; on others it is
            // unknown rather than empty, so it is left out.
            bool bluetooth = vm.Device.Implements(VC.RADIO.BT_AUDIO_STATUS, get: true);
            settings.InputSourceNames = vm.InputSourceNames
                .Select((name, source) => new DeviceBackupSourceName { Source = source, Name = name })
                .Where(s => s.Source != (int)InputSource.Bluetooth || bluetooth)
                .ToList();
        }
        if (vm.OutputLatencySupported && vm.OutputLatencyStatus.RequestedId != 0)
            settings.OutputLatencyId = vm.OutputLatencyStatus.RequestedId;
        return settings;
    }

    // ── Restore ─────────────────────────────────────────────────────────

    /// <summary>What the steps of one restore share.</summary>
    private sealed record RestoreRun(
        DeviceBackupDocument Doc, MainViewModel Vm, DeviceBackupRestoreOptions Options, DeviceBackupRestoreReport Report,
        DeviceBackupTiming Timing, DeviceQuiet Quiet, Func<Task> KeepLock, CancellationToken Ct)
    {
        /// <summary>The preset an early stop goes back to.</summary>
        public required int ActiveSlot { get; init; }
        /// <summary>What the backup itself set of the input and volumes. The rest
        /// is put back at the end, unless the active preset recalls it.</summary>
        public PresetRecall Chosen { get; set; }
        /// <summary>Stored at once, so an early stop does not take it back.</summary>
        public bool WirelessWritten { get; set; }
        /// <summary>The live sound is not the active preset any more.</summary>
        public bool SoundReplaced { get; set; }
        /// <summary>The latency went ahead of the wiring.</summary>
        public bool LatencyDone { get; set; }
    }

    /// <summary>
    /// Write a backup to the connected device. Never throws for the device's
    /// sake: a refused write, a missing feature or a lost connection is in the
    /// report (<see cref="DeviceBackupRestoreReport.AbortReason"/> when it had
    /// to stop). The device stores its settings only once all of it is done;
    /// cancelling stops between steps and puts the stored settings back, while
    /// presets already saved stay.
    /// </summary>
    public static async Task<DeviceBackupRestoreReport> RestoreAsync(
        DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        IProgress<DeviceBackupProgress>? progress, CancellationToken ct)
    {
        var report = new DeviceBackupRestoreReport();
        if (!vm.IsDeviceConnected)
        {
            report.AbortReason = "No DSPi is connected.";
            return report;
        }
        var device = vm.Device;
        var timing = TimingFor(vm);

        // The rest of the app stays inert until this returns.
        using var flow = vm.BeginDeviceFlow();

        progress?.Report(new DeviceBackupProgress(0, "Waiting for the device"));
        using var lease = await LockLease.AcquireAsync(device, LinkLockFlow.RestoringBackup, timing.LockRenewAfter);
        if (lease == null)
        {
            report.LockRefused = true;
            report.AbortReason = LockRefusedMessage("restore");
            return report;
        }

        string? serial = device.SelectedDeviceInfo?.Serial;
        DeviceSaveHold started;
        try
        {
            await vm.QuiesceAsync(Max(timing.WriteSettle, TimeSpan.FromMilliseconds(700)), ct);
            // An early stop goes back to what is stored, so that has to be all of it.
            if (!await Task.Run(device.StorePending, ct))
                throw new DeviceBackupException(DisconnectedOr(vm, "The device could not store its latest settings first. Nothing was changed."));
            started = await BeginHoldAsync(device);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException) report.Cancelled = true;
            else report.AbortReason = Describe(ex);
            return report;
        }

        using var hold = started;
        var listening = await Task.Run(() => DeviceListening.Read(device));
        var quiet = await Task.Run(() => DeviceQuiet.Begin(device, heldByCaller: true));

        // Every write the device turns down during the run, whichever setter
        // sent it; most setters don't report their own.
        var refusals = new List<VendorRefusal>();
        Action<VendorRefusal> onRefused = r => { lock (refusals) refusals.Add(r); };
        DeviceRefusal.Refused += onRefused;

        var run = new RestoreRun(doc, vm, options, report, timing, quiet, lease.RenewIfDueAsync, ct) { ActiveSlot = vm.ActivePreset };
        try
        {
            var dir = await Task.Run(() => device.GetPresetDirectory(), ct)
                      ?? throw new IOException(DisconnectedOr(vm, "The device's preset list could not be read."));
            var target = new DeviceBackupTarget
            {
                SlotCount = MainViewModel.PresetSlotCount,
                OccupiedMask = dir.OccupiedMask,
                ActiveSlot = dir.ActiveSlot,
                StartupMode = dir.StartupMode,
                DefaultSlot = dir.StartupSlot,
                LatencyId = vm.OutputLatencySupported ? vm.OutputLatencyStatus.RequestedId : (byte)0,
            };
            NoteProvenance(doc, vm, report);

            var steps = DeviceBackupPlan.Build(doc, options, target, report);
            int totalWeight = Math.Max(1, steps.Sum(s => s.Weight));
            int doneWeight = 0;
            int presetIndex = 0, presetCount = steps.Count(s => s.Kind == DeviceBackupStepKind.RestorePreset);

            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                await lease.RenewIfDueAsync();
                EnsureConnected(vm);
                if (hold.Lapsed) throw new IOException(LapsedMessage);
                if (step.Kind == DeviceBackupStepKind.RestorePreset) presetIndex++;
                progress?.Report(new DeviceBackupProgress(
                    0.02 + 0.94 * doneWeight / totalWeight, Describe(step, vm, presetIndex, presetCount)));
                report.WroteAnything = true;
                await RunStepAsync(step, run);
                doneWeight += step.Weight;
            }
            EnsureConnected(vm);
            if (hold.Lapsed) throw new IOException(LapsedMessage);
            report.Completed = true;
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
        }
        catch (Exception ex)
        {
            report.AbortReason = $"The restore stopped: {Describe(ex)}";
        }

        if (await WaitForSameBoardAsync(vm, serial))
        {
            progress?.Report(new DeviceBackupProgress(0.97, report.Completed ? "Saving" : "Putting the device back"));
            // After a break the hold ends by itself, which does the same.
            if (!report.Completed && !await Task.Run(() => vm.FlowDeviceConnected ? hold.Discard()
                    : device.Poll(TimeSpan.FromSeconds(12), () => device.GetSaveState() is { } s && !s.Has(SaveFlags.Held))))
                report.PutBackFailed("The earlier device settings could not all be put back");
            // Stopped half way through a preset, or its own wiring gave way to
            // the device's and no restored preset took its place.
            if (run.SoundReplaced)
            {
                if (await vm.LoadPresetSettledAsync(run.ActiveSlot, timing.SourceSettle, quiet.Renew) != PresetResult.Ok)
                    report.PutBackFailed("The preset that was active could not be loaded again");
                else if (!report.Completed)
                    report.Note($"Preset {run.ActiveSlot + 1} was selected again.");
            }
            // The run moved these for each preset.
            var keep = PresetRecall.None;
            if (report.Completed)
            {
                keep = run.Chosen;
                if (!run.SoundReplaced) keep |= vm.ActivePresetRecall;
                if (listening.Input is { } input && !await vm.CheckInputSourceSelectableAsync(input)) keep |= PresetRecall.Input;
            }
            if (!await Task.Run(() => listening.PutBack(device, keep)))
                report.PutBackFailed("The input or a volume could not be put back");
            await vm.QuiesceAsync(timing.WriteSettle, CancellationToken.None);
            if (!report.Completed) quiet.AutomationsAfter = null;
            await Task.Run(quiet.Release);
            if (report.Completed && !await Task.Run(hold.Save))
                report.Fail("The device settings are active but could not be stored. Use Save Now in Settings to try again");
            await vm.RefetchSettledAsync();
            // Not among those: the Control Surfaces, which a discard puts back too.
            await Task.Run(vm.FetchControlSurfaces);
        }
        else if (!await Task.Run(quiet.Release))
        {
            report.StaysMuted = true;
        }
        if (report.WroteAnything) vm.ForgetSettingsHistory();
        if (!report.Completed && run.WirelessWritten)
            report.Note("Wireless settings that were already restored stay that way.");
        DeviceRefusal.Refused -= onRefused;
        // Filters are tried again, and reported by name when that fails too.
        lock (refusals)
            foreach (var r in refusals.Where(r => r.Command != VC.FILTER.BAND))
                report.Fail($"Refused by the device: {r.Detail}");

        progress?.Report(new DeviceBackupProgress(1, report.Completed ? "Restore complete" : "Restore stopped"));
        return report;
    }

    private static async Task RunStepAsync(DeviceBackupStep step, RestoreRun run)
    {
        var (doc, vm, options, report, timing, _, keepLock, ct) = run;
        switch (step.Kind)
        {
            case DeviceBackupStepKind.WirelessInputs:
                run.WirelessWritten = true;
                await RestoreWirelessAsync(doc.Wireless!, vm, report, DeviceBackupWirelessPart.Inputs, ct);
                break;

            case DeviceBackupStepKind.LongerLatency:
                run.LatencyDone = true;
                await RestoreLatencyAsync(step.Value, vm, report);
                break;

            case DeviceBackupStepKind.Hardware:
                await RestoreHardwareAsync(run);
                break;

            case DeviceBackupStepKind.RestorePreset:
                await RestorePresetAsync(step.Preset!, run);
                break;

            case DeviceBackupStepKind.RemovePreset:
            {
                string name = vm.GetPresetName(step.Slot);
                // Emptying the active slot also ends the mute.
                byte result = await vm.DeletePresetSettledAsync(step.Slot, run.Quiet.Renew);
                if (result == PresetResult.Ok) report.PresetsRemoved.Add(name);
                else FailUnlessGone(vm, report, $"Removing preset {step.Slot + 1} \"{name}\" (the device refused)");
                break;
            }

            case DeviceBackupStepKind.StartupSlot:
                if (!await vm.SetPresetStartup((byte)step.Value, (byte)step.Slot))
                    FailUnlessGone(vm, report, "Startup preset (the device did not take it)");
                break;

            case DeviceBackupStepKind.LoadActivePreset:
            {
                int slot = step.Slot;
                if (await vm.LoadPresetSettledAsync(slot, timing.SourceSettle, run.Quiet.Renew) != PresetResult.Ok)
                {
                    FailUnlessGone(vm, report, $"Selecting preset {slot + 1} (the device would not load it)");
                    break;
                }
                run.SoundReplaced = false;
                if (doc.Presets?.Any(p => p.Slot == slot && p.Document != null) != true && vm.IsPresetOccupied(slot))
                    report.Note($"The backup's active preset slot {slot + 1} was empty, but this device has a preset there; "
                                + "it was selected.");
                break;
            }

            case DeviceBackupStepKind.ApplyUnsavedChanges:
            {
                var applied = await PresetFileService.ApplyLockedAsync(
                    step.Document!, vm, new PresetApplyOptions { VolumeLevels = true, Restoring = true }, null);
                run.Chosen |= PresetRecall.Input | PresetRecall.ListeningVolume;
                AddApplyReport(report, UnsavedChangesName, applied);
                await vm.QuiesceAsync(timing.WriteSettle, ct);
                await vm.FlushDispatcherAsync();
                break;
            }

            case DeviceBackupStepKind.DeviceSettings:
                await RestoreDeviceSettingsAsync(doc.DeviceSettings!, run);
                break;

            case DeviceBackupStepKind.OtherSections:
                run.WirelessWritten |= options.Wireless && doc.Wireless != null;
                await RestoreSectionsAsync(doc, vm, options, report, run.Quiet, keepLock, ct);
                break;
        }
    }

    /// <summary>The device's own inputs, outputs and pins, which the presets run on.</summary>
    private static async Task RestoreHardwareAsync(RestoreRun run)
    {
        var (doc, vm, options, report, timing, _, _, ct) = run;
        // The writes must not land in a preset that has its own.
        if (vm.ActivePresetRecall.HasFlag(PresetRecall.Wiring))
        {
            run.SoundReplaced = true;
            if (await vm.SetPresetRecallSettledAsync(vm.ActivePresetRecall & ~PresetRecall.Wiring) is { } why)
            {
                FailUnlessGone(vm, report, $"Inputs and outputs ({why})");
                return;
            }
        }
        // An input cannot be switched off while it plays, and each preset
        // chooses its own.
        var source = options.Presets && doc.Presets is { Count: > 0 } ? InputSource.Usb : vm.ActiveInputSource;
        var applied = await PresetFileService.ApplyLockedAsync(
            doc.Hardware!.AsDocument(doc.Meta.Platform, (byte)source), vm,
            new PresetApplyOptions { AudioProcessing = false, HardwareIo = true }, null);
        foreach (var s in applied.Skipped) report.Skip($"Inputs and outputs: {s}");
        foreach (var s in applied.NotWritten) report.Fail($"Inputs and outputs: {s} (the device did not take it)");
        await vm.QuiesceAsync(timing.WriteSettle, ct);
        await vm.RefetchSettledAsync();
    }

    /// <summary>
    /// One preset: reset the live sound so the slot is never a blend of the one
    /// before, apply the backed-up document, and save it to its slot. The reset
    /// leaves the device's settings, the input and the volumes alone. The apply
    /// leaves alone what a document omits (a channel with no bands, a feature
    /// block the source firmware lacked), which after the reset means the
    /// default, as that slot loads on newer firmware.
    /// </summary>
    private static async Task RestorePresetAsync(DeviceBackupPreset preset, RestoreRun run)
    {
        var (_, vm, options, report, timing, quiet, keepLock, ct) = run;
        string name = preset.DisplayName;
        var doc = preset.Document!;

        run.SoundReplaced = true;
        // The reset ends the mute.
        if (await vm.ResetSoundSettledAsync(quiet.Renew) != FlashResult.Ok)
        {
            FailUnlessGone(vm, report, $"Preset \"{name}\" (the device refused the reset before it)");
            return;
        }

        var recall = (PresetRecall)(doc.Global.Recall ?? (int)PresetRecall.Usual) & PresetRecall.All;
        if (recall.HasFlag(PresetRecall.Wiring) && !options.HardwareIo)
        {
            recall &= ~PresetRecall.Wiring;
            report.AddPresetSkip(name, "Its own inputs, outputs and pins (the hardware configuration was not restored)");
        }
        // Wiring of its own starts from the device's, not from the preset before this one.
        string? why = vm.ActivePresetRecall.HasFlag(PresetRecall.Wiring)
            ? await vm.SetPresetRecallSettledAsync(vm.ActivePresetRecall & ~PresetRecall.Wiring) : null;
        why ??= await vm.SetPresetRecallSettledAsync(recall);
        if (why != null)
        {
            FailUnlessGone(vm, report, $"What preset \"{name}\" brings back besides its sound ({why})");
            recall &= ~PresetRecall.Wiring;
        }

        // Its wiring may switch off the input the preset before it chose.
        if (recall.HasFlag(PresetRecall.Wiring) && !recall.HasFlag(PresetRecall.Input) && vm.ActiveInputSource != InputSource.Usb)
        {
            await vm.SetInputSourceAsync(InputSource.Usb);
            await Task.Run(() => vm.Device.Poll(timing.SourceLand, () => vm.Device.GetInputSource() == InputSource.Usb), ct);
            await vm.RefetchSettledAsync();
        }

        var applied = await PresetFileService.ApplyLockedAsync(doc, vm, new PresetApplyOptions
        {
            VolumeLevels = recall.HasFlag(PresetRecall.ListeningVolume),
            MasterVolume = recall.HasFlag(PresetRecall.MasterVolume),
            InputSource = recall.HasFlag(PresetRecall.Input),
            HardwareIo = recall.HasFlag(PresetRecall.Wiring),
            OnlyPresetWiring = true,
            Restoring = true,
        }, null);
        AddApplyReport(report, name, applied);

        await vm.QuiesceAsync(timing.WriteSettle, ct);
        if (recall.HasFlag(PresetRecall.Input)) await WaitForInputSourceToLandAsync(vm, doc, name, report, timing, ct);

        await keepLock();
        byte result = await vm.SavePresetSettledAsync(preset.Slot, preset.Name ?? "");
        if (result == PresetResult.Ok) report.PresetsRestored.Add(name);
        else FailUnlessGone(vm, report, $"Preset \"{name}\" (the device did not save it)");
    }

    /// <summary>
    /// A save stores the input the device is on (preset_save takes the active
    /// source), and a switch lands only after the fade and the DAC mute hold,
    /// behind any pin changes the apply made; the save does not wait for it.
    /// So before saving, read the device's own active source until it is the
    /// document's, sending the switch again now and then: a request for a
    /// source that was not selectable yet (its input still being switched on)
    /// is dropped, not queued. A wireless source is only waited for, since
    /// selecting it again has side effects on the radio. A source the apply already
    /// reported as off is not waited for. Never fails the save itself.
    /// </summary>
    private static async Task WaitForInputSourceToLandAsync(
        MainViewModel vm, PresetDocument doc, string preset, DeviceBackupRestoreReport report,
        DeviceBackupTiming timing, CancellationToken ct)
    {
        var wanted = (InputSource)doc.Global.InputSource;
        if (!vm.InputSourceSupported || !await vm.CheckInputSourceSelectableAsync(wanted)) return;

        var deadline = DateTime.UtcNow + timing.SourceLand;
        var resendEvery = vm.IsNetworkLink ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1);
        var lastSent = DateTime.UtcNow;
        while (true)
        {
            if (await Task.Run(() => vm.Device.GetInputSource(), ct) == wanted) return;
            EnsureConnected(vm);
            if (DateTime.UtcNow >= deadline) break;
            if (WirelessSources.RowOf((int)wanted) == null && DateTime.UtcNow - lastSent >= resendEvery)
            {
                await vm.SetInputSourceAsync(wanted);
                lastSent = DateTime.UtcNow;
            }
            await Task.Delay(vm.IsNetworkLink ? 250 : 100, ct);
        }
        report.Fail($"{preset}: input source {vm.InputSourceTitle(wanted)} (the device did not switch to it before the "
                    + "preset was saved, so the preset may start on another input)");
    }

    private static async Task RestoreDeviceSettingsAsync(
        DeviceBackupDeviceSettings settings, RestoreRun run)
    {
        var (vm, report) = (run.Vm, run.Report);
        if (settings.DeviceName is { } deviceName)
        {
            if (!vm.DeviceNameSupported)
            {
                if (deviceName.Length > 0) report.Skip("Device name (not supported by this firmware)");
            }
            else if (DeviceNameText.Sanitize(deviceName) != vm.DeviceName && !await vm.SetDeviceNameAsync(deviceName))
            {
                FailUnlessGone(vm, report, "Device name (the device did not take it)");
            }
        }

        if (settings.InputSourceNames is { } sourceNames)
        {
            if (!vm.InputSourceNamesSupported)
            {
                if (sourceNames.Any(s => !string.IsNullOrEmpty(s.Name)))
                    report.Skip("Input source names (not supported by this firmware)");
            }
            else
            {
                bool bluetooth = vm.Device.Implements(VC.RADIO.WL_SOURCES, get: true);
                foreach (var entry in sourceNames)
                {
                    string wanted = DeviceNameText.Sanitize(entry.Name);
                    if (entry.Source is < 0 or > DeviceNameText.MaxSourceId
                        || (entry.Source == (int)InputSource.Bluetooth && !bluetooth))
                    {
                        if (wanted.Length > 0)
                            report.Skip($"Name \"{wanted}\" for input source {entry.Source} (this device has no such input)");
                        continue;
                    }
                    if (wanted == vm.InputSourceNames[entry.Source]) continue;
                    if (!await vm.SetInputSourceNameAsync(entry.Source, wanted))
                        FailUnlessGone(vm, report, $"Name for the {vm.BuiltInInputSourceTitle(entry.Source)} input (the device did not take it)");
                }
            }
        }

        if (settings.SavePolicy is { } policy)
            vm.SetSavePolicy(new SavePolicy(policy.WhenSilent, Math.Clamp(policy.Seconds, SavePolicy.MinSeconds, SavePolicy.MaxSeconds)));
        // A preset that recalls the master volume has just set it.
        if (settings.MasterVolumeDb is float master && !vm.ActivePresetRecall.HasFlag(PresetRecall.MasterVolume))
        {
            run.Chosen |= PresetRecall.MasterVolume;
            if (!await vm.SetMasterVolumeNowAsync(master))
                FailUnlessGone(vm, report, "Master volume (the device did not take it)");
        }
        if (settings.StartupVolume is { } start)
            vm.SetStartupVolume(new StartupVolume(start.Fixed, start.Db));

        if (settings.OutputLatencyId is int latency && !run.LatencyDone) await RestoreLatencyAsync(latency, vm, report);
    }

    private static async Task RestoreLatencyAsync(int latency, MainViewModel vm, DeviceBackupRestoreReport report)
    {
        string label = vm.OutputLatencyLabel(latency);
        if (!vm.OutputLatencySupported)
            report.Skip("Output latency (not supported by this firmware)");
        else if (latency is < 1 or > 255
                 || (vm.OutputLatencyOptions.Count > 0 && vm.OutputLatencyOptions.All(o => o.Id != latency)))
            report.Skip($"Output latency {label} (not offered by this firmware)");
        else if (latency != vm.OutputLatencyStatus.RequestedId && !await vm.SetOutputLatencyAsync((byte)latency))
            FailUnlessGone(vm, report, $"Output latency {label} (the device did not take it)");
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private const string UnsavedSoundMessage =
        "The current sound is not saved to a preset. Save or revert it first, then back up again.";
    private const string TemporarySettingsMessage =
        "Some settings were changed by a control or an automation and last only until the device restarts. "
        + "Choose Keep or Discard for them at the foot of the Settings window, then back up again.";

    /// <summary>The device stores nothing until the hold ends.</summary>
    private static async Task<DeviceSaveHold> BeginHoldAsync(DspDevice device)
    {
        var status = LinkStatus.Error;
        var hold = await Task.Run(() => DeviceSaveHold.Begin(device, out status));
        return hold ?? throw new DeviceBackupException(status == LinkStatus.VcUnknown
            ? "This version of DSPi Console needs newer firmware on the device. Update the firmware first."
            : $"The device could not be prepared ({new VendorRefusal(VC.STORE.SAVE_HOLD, 0, status).Reason}). Nothing was changed.");
    }

    /// <summary>One preset's apply, folded into the restore report.</summary>
    private static void AddApplyReport(DeviceBackupRestoreReport report, string preset, PresetApplyReport applied)
    {
        foreach (var s in applied.Skipped) report.AddPresetSkip(preset, s);
        foreach (var c in applied.MissingChannels)
            report.AddPresetSkip(preset, $"Channel {c} (not on this device)");
        foreach (var w in applied.NotWritten)
            report.Fail($"{preset}: {w} (the device did not take it)");
    }

    /// <summary>Tell the user when the backup came from another board or other
    /// firmware: the restore goes ahead, but the skips then make sense.</summary>
    private static void NoteProvenance(DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreReport report)
    {
        var meta = doc.Meta;
        if (!string.IsNullOrEmpty(meta.Platform) && !string.IsNullOrEmpty(vm.Platform) && meta.Platform != vm.Platform)
            report.Note($"The backup is from an {meta.Platform} board and this one is an {vm.Platform}; "
                        + "outputs and inputs it lacks were left out.");
        string? firmware = vm.DeviceFirmwareVersion?.ToString();
        if (!string.IsNullOrEmpty(meta.FirmwareVersion) && firmware != null && meta.FirmwareVersion != firmware)
            report.Note($"The backup was taken on firmware {meta.FirmwareVersion}; this device runs {firmware}.");
        if (meta.Warnings is { Count: > 0 } warnings)
            foreach (var w in warnings) report.Note($"When backed up: {w}");
    }

    private static string Describe(DeviceBackupStep step, MainViewModel vm, int presetIndex, int presetCount) => step.Kind switch
    {
        DeviceBackupStepKind.WirelessInputs => "Restoring the Bluetooth, AirPlay and VBAN input settings",
        DeviceBackupStepKind.LongerLatency => "Restoring the output latency",
        DeviceBackupStepKind.Hardware => "Restoring inputs, outputs and pins",
        DeviceBackupStepKind.RestorePreset => $"Writing preset {presetIndex} of {presetCount}: {step.Preset!.DisplayName}",
        DeviceBackupStepKind.RemovePreset => $"Removing preset {step.Slot + 1}: {vm.GetPresetName(step.Slot)}",
        DeviceBackupStepKind.StartupSlot => "Setting the startup preset",
        DeviceBackupStepKind.LoadActivePreset => $"Selecting preset {step.Slot + 1}",
        DeviceBackupStepKind.ApplyUnsavedChanges => "Restoring unsaved changes",
        DeviceBackupStepKind.DeviceSettings => "Restoring device settings",
        _ => "Restoring Control Surfaces, control interfaces and wireless settings",
    };

    private static DeviceBackupTiming TimingFor(MainViewModel vm) =>
        vm.IsNetworkLink ? DeviceBackupTiming.Network : DeviceBackupTiming.Usb;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string LockRefusedMessage(string action) =>
        $"Could not {action} the device: {LinkLockNotice.LastRefusal}{LinkLockNotice.RetryHint}.";

    /// <summary>A refused write is recorded; a vanished device ends the run,
    /// since every later step would fail the same way.</summary>
    private static void FailUnlessGone(MainViewModel vm, DeviceBackupRestoreReport report, string line)
    {
        EnsureConnected(vm);
        report.Fail(line);
    }

    private static void EnsureConnected(MainViewModel vm)
    {
        if (!vm.FlowDeviceConnected) throw new IOException("The device disconnected.");
    }

    private const string LapsedMessage =
        "The computer or the connection paused for too long, so the device went back to its own settings.";
    internal const string StaysMutedText =
        "If the device kept its power it stays muted; the mute ends as soon as this app connects to it again.";

    /// <summary>The device of this run is connected, if need be after giving a
    /// short break in the connection time to end.</summary>
    private static async Task<bool> WaitForSameBoardAsync(MainViewModel vm, string? serial)
    {
        if (vm.FlowDeviceConnected) return true;
        for (int i = 0; serial != null && i < 40; i++)
        {
            if (vm.IsDeviceConnected && vm.Device.SelectedDeviceInfo?.Serial == serial) return true;
            await Task.Delay(250);
        }
        return false;
    }

    private static string DisconnectedOr(MainViewModel vm, string message) =>
        vm.FlowDeviceConnected ? message : "The device disconnected.";

    /// <summary>The user-facing part of an exception: ours carry a sentence,
    /// anything else is unexpected and says so.</summary>
    private static string Describe(Exception ex) => ex switch
    {
        DeviceBackupException or TimeoutException or IOException or LockLostException => ex.Message,
        _ => $"an unexpected error occurred ({ex.Message})",
    };

    private static string Lower(string s) => s.Length > 0 ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    private sealed class LockLostException : Exception
    {
        public LockLostException(string message) : base(message) { }
    }

    /// <summary>
    /// The device lock, held for a whole backup or restore. Hubs cap a lock at
    /// 60 s and let it lapse without telling anyone (spec 7.7), and a restore
    /// over Wi-Fi can take longer, so a long run hands the lock back and takes
    /// it again: between steps, and inside the long ones (before a preset's
    /// save, between Control Surfaces writes). Over USB the lock costs nothing.
    /// </summary>
    private sealed class LockLease : IDisposable
    {
        private readonly DspDevice _device;
        private readonly LinkLockFlow _flow;
        private readonly TimeSpan _renewAfter;
        private DateTime _since = DateTime.UtcNow;
        private bool _held = true;

        private LockLease(DspDevice device, LinkLockFlow flow, TimeSpan renewAfter)
        {
            _device = device;
            _flow = flow;
            _renewAfter = renewAfter;
        }

        /// <summary>Null when another console holds the device.</summary>
        public static async Task<LockLease?> AcquireAsync(DspDevice device, LinkLockFlow flow, TimeSpan renewAfter) =>
            await Task.Run(() => device.AcquireLock(flow)) ? new LockLease(device, flow, renewAfter) : null;

        public async Task RenewIfDueAsync()
        {
            if (!_held || DateTime.UtcNow - _since < _renewAfter) return;
            bool again = await Task.Run(() =>
            {
                _device.ReleaseLock();
                return _device.AcquireLock(_flow);
            });
            _held = again;
            _since = DateTime.UtcNow;
            if (!again)
                throw new LockLostException($"{LinkLockNotice.LastRefusal}; another console took the device part way through.");
        }

        public void Dispose()
        {
            if (!_held) return;
            _held = false;
            _ = Task.Run(_device.ReleaseLock);
        }
    }
}
