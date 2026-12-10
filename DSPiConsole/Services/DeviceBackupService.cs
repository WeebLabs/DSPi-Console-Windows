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
/// then it puts the device back as it was, unsaved changes included.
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
        DeviceBackupRestoreReport report, Func<Task> keepLock, CancellationToken ct);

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
        bool? userMute;
        try
        {
            await vm.QuiesceAsync(Max(timing.WriteSettle, TimeSpan.FromMilliseconds(700)), ct);
            // The mute is a session value no preset holds. A load of a stored
            // slot keeps it, but anything that falls back to the defaults
            // clears it, so the put-back sets it as it was either way.
            userMute = await ReadUserMuteAsync(device);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DeviceBackupException(Describe(ex), ex);
        }

        progress?.Report(new DeviceBackupProgress(0.02, "Reading device settings"));
        var dir = await Task.Run(() => device.GetPresetDirectory(), ct)
                  ?? throw new DeviceBackupException(DisconnectedOr(vm, "The device's preset list could not be read."));

        int slotCount = MainViewModel.PresetSlotCount;
        int originalActive = dir.LastActiveSlot < slotCount ? dir.LastActiveSlot : Math.Clamp(vm.ActivePreset, 0, slotCount - 1);
        var occupied = Enumerable.Range(0, slotCount).Where(s => (dir.OccupiedMask & (1 << s)) != 0).ToList();
        var names = await Task.Run(() => occupied.ToDictionary(s => s, s => device.GetPresetName(s)), ct);
        float? savedMaster = device.Implements(VC.ROUTE.MASTER_VOLUME_SAVED, get: true)
            ? await Task.Run(() => device.GetSavedMasterVolume(), ct)
            : null;

        var doc = new DeviceBackupDocument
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
            },
            Directory = new DeviceBackupDirectory
            {
                StartupMode = dir.StartupMode,
                DefaultSlot = dir.DefaultSlot,
                ActiveSlot = originalActive,
                OutputConfigMode = dir.OutputConfigMode == 1 ? 1 : 0,
                MasterVolumeMode = dir.MasterVolumeMode == 1 ? 1 : 0,
                SavedMasterVolumeDb = savedMaster,
                OccupiedSlots = occupied,
            },
            Presets = new List<DeviceBackupPreset>(),
            DeviceSettings = CaptureDeviceSettings(vm),
        };

        // The live state: kept in the file when it is not just the active
        // preset, and needed below to put unsaved changes back either way.
        bool activeOccupied = occupied.Contains(originalActive);
        var live = PresetFileService.Capture(vm);
        bool keepLive = vm.PresetsDirty || !activeOccupied;
        if (keepLive) doc.Live = live;

        // Warnings gather here from every part of the capture; the file
        // leaves the list out when there are none.
        var warnings = new List<string>(DeviceBackupPlan.DormantValueWarnings(
            dir.MasterVolumeMode == 1 ? 1 : 0, dir.OutputConfigMode == 1 ? 1 : 0, occupied.Count));
        doc.Meta.Warnings = warnings;

        try
        {
            await CaptureSectionsAsync(vm, doc, lease.RenewIfDueAsync, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DeviceBackupException(Describe(ex), ex);
        }
        if (doc.Meta.Warnings is { } added && !ReferenceEquals(added, warnings)) warnings.AddRange(added);
        doc.Meta.Warnings = warnings;

        // The active preset last: when nothing was unsaved, loading it is
        // the whole put-back.
        var order = occupied.Where(s => s != originalActive).ToList();
        if (activeOccupied) order.Add(originalActive);

        int lastLoaded = -1;
        bool touched = false;
        Exception? failure = null;
        try
        {
            for (int i = 0; i < order.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                await lease.RenewIfDueAsync();
                int slot = order[i];
                string? name = names.TryGetValue(slot, out var n) && !string.IsNullOrEmpty(n) ? n : null;
                string display = name ?? $"Preset {slot + 1}";
                progress?.Report(new DeviceBackupProgress(
                    0.05 + 0.85 * i / order.Count, $"Reading preset {i + 1} of {order.Count}: {display}"));

                touched = true;
                lastLoaded = -1;
                byte result = await vm.LoadPresetSettledAsync(slot, timing.Reload, timing.SourceSettle, ct);
                if (result != PresetResult.Ok)
                {
                    EnsureConnected(vm);
                    warnings.Add($"Preset {slot + 1} \"{display}\" was not backed up: the device would not load it.");
                    continue;
                }
                // A slot whose stored data fails its check is announced like
                // any load but leaves the live state as it was; only the
                // active slot tells them apart. A physical control switching
                // presets meanwhile looks the same from here.
                var check = await Task.Run(() => device.GetPresetDirectory(), ct);
                if (check is not { } c || c.LastActiveSlot != slot)
                {
                    EnsureConnected(vm);
                    warnings.Add($"Preset {slot + 1} \"{display}\" was not backed up: the device did not stay on it after "
                                 + "loading it (its stored data may be damaged, or a control on the device switched "
                                 + "presets meanwhile).");
                    continue;
                }
                lastLoaded = slot;
                doc.Presets.Add(new DeviceBackupPreset
                {
                    Slot = slot,
                    Name = name ?? "",
                    Document = PresetFileService.Capture(vm, name),
                });
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        string? putBackProblem = null;
        if (touched)
        {
            progress?.Report(new DeviceBackupProgress(0.92, "Putting the device back as it was"));
            putBackProblem = await PutBackAsync(vm, originalActive, lastLoaded, keepLive ? live : null, timing);
        }
        vm.ForgetOrphanedLoads();
        if (await RestoreUserMuteAsync(vm, userMute) is { } muteProblem)
            putBackProblem = putBackProblem == null ? muteProblem : $"{putBackProblem} {muteProblem}";

        doc.Presets.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        doc.Meta.Warnings = warnings.Count > 0 ? warnings : null;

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
        if (putBackProblem != null)
            throw new DeviceBackupException($"The backup is complete, but {Lower(putBackProblem)}", null, doc);

        progress?.Report(new DeviceBackupProgress(1, "Backup complete"));
        return doc;
    }

    /// <summary>
    /// Leave the device as the backup found it: the active preset selected
    /// and, if there were unsaved changes (or the active slot was empty), the
    /// live state put back over it, unsaved as it was. Never throws: returns
    /// what could not be put back, for the user.
    /// </summary>
    private static async Task<string?> PutBackAsync(
        MainViewModel vm, int originalActive, int lastLoaded, PresetDocument? live, DeviceBackupTiming timing)
    {
        try
        {
            // A load cancelled in flight still lands. Wait for it rather than
            // send another behind it; when it was the original preset and the
            // device took it, that is the load the put-back needed.
            var (landed, drained) = await vm.DrainOrphanedLoadAsync(timing.Reload);
            if (!landed)
            {
                vm.ForgetOrphanedLoads();
            }
            else if (drained == originalActive
                     && await Task.Run(() => vm.Device.GetPresetDirectory()) is { } d && d.LastActiveSlot == drained)
            {
                await Task.Delay(timing.SourceSettle);
                await vm.FlushDispatcherAsync();
                lastLoaded = drained;
            }
            else if (drained >= 0)
            {
                lastLoaded = -1;
            }

            if (lastLoaded != originalActive)
            {
                byte result = await vm.LoadPresetSettledAsync(originalActive, timing.Reload, timing.SourceSettle, CancellationToken.None);
                if (result != PresetResult.Ok)
                    return $"Preset {originalActive + 1} could not be selected again; select it from the preset menu.";
            }
            if (live != null)
            {
                // In independent mode no load touched the wiring, so it is
                // left alone rather than rewritten.
                var options = new PresetApplyOptions
                {
                    AudioProcessing = true,
                    VolumeLevels = true,
                    HardwareIo = vm.OutputConfigMode == 1,
                };
                await PresetFileService.ApplyLockedAsync(live, vm, options, null);
                await ConfirmInputSourceAsync(vm, live);
                await vm.QuiesceAsync(timing.WriteSettle, CancellationToken.None);
                await vm.FlushDispatcherAsync();
                vm.RecheckDirty();
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"The device could not be put back as it was ({Describe(ex)}). Its stored presets are unchanged; "
                   + "unsaved changes may be lost.";
        }
    }

    private static DeviceBackupDeviceSettings? CaptureDeviceSettings(MainViewModel vm)
    {
        var settings = new DeviceBackupDeviceSettings();
        if (vm.DeviceNameSupported) settings.DeviceName = vm.DeviceName;
        if (vm.InputSourceNamesSupported)
        {
            // Bluetooth's name is read only on radio builds; on others it is
            // unknown rather than empty, so it is left out.
            bool bluetooth = vm.Device.Implements(VC.RADIO.BT_CONFIG, get: true);
            settings.InputSourceNames = vm.InputSourceNames
                .Select((name, source) => new DeviceBackupSourceName { Source = source, Name = name })
                .Where(s => s.Source != (int)InputSource.Bluetooth || bluetooth)
                .ToList();
        }
        if (vm.OutputLatencySupported && vm.OutputLatencyStatus.RequestedId != 0)
            settings.OutputLatencyId = vm.OutputLatencyStatus.RequestedId;

        return settings.DeviceName == null && settings.InputSourceNames == null && settings.OutputLatencyId == null
            ? null
            : settings;
    }

    // ── Restore ─────────────────────────────────────────────────────────

    /// <summary>
    /// Write a backup to the connected device. Never throws for the device's
    /// sake: a refused write, a missing feature or a lost connection is in the
    /// report (<see cref="DeviceBackupRestoreReport.AbortReason"/> when it had
    /// to stop). Cancelling stops between steps; steps already done stay done.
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

        // Every write the device turns down during the run, whichever setter
        // sent it; most setters don't report their own.
        var refusals = new List<VendorRefusal>();
        Action<VendorRefusal> onRefused = r => { lock (refusals) refusals.Add(r); };
        DeviceRefusal.Refused += onRefused;

        bool liveDisturbed = false;
        bool? userMute = null;
        try
        {
            await vm.QuiesceAsync(Max(timing.WriteSettle, TimeSpan.FromMilliseconds(700)), ct);
            // The reset before each preset clears the mute (a session value no
            // preset holds); it is set back as it was at the end.
            userMute = await ReadUserMuteAsync(device);
            var dir = await Task.Run(() => device.GetPresetDirectory(), ct)
                      ?? throw new IOException(DisconnectedOr(vm, "The device's preset list could not be read."));

            var target = new DeviceBackupTarget
            {
                SlotCount = MainViewModel.PresetSlotCount,
                OccupiedMask = dir.OccupiedMask,
                ActiveSlot = dir.LastActiveSlot,
                OutputConfigMode = dir.OutputConfigMode == 1 ? (byte)1 : (byte)0,
                MasterVolumeMode = dir.MasterVolumeMode == 1 ? (byte)1 : (byte)0,
                StartupMode = dir.StartupMode,
                DefaultSlot = dir.DefaultSlot,
                CanSetOutputConfigMode = device.Implements(VC.STORE.OUTPUT_CONFIG_MODE, get: false),
                CanSetMasterVolumeMode = device.Implements(VC.ROUTE.MASTER_VOLUME_MODE, get: false),
                CanSaveMasterVolume = device.Implements(VC.ROUTE.MASTER_VOLUME_SAVE, get: false)
                                      && device.Implements(VC.ROUTE.MASTER_VOLUME_SAVED, get: true),
                CanSaveOutputConfig = device.Implements(VC.STORE.OUTPUT_CONFIG_SAVE, get: false),
                CanSetStartup = device.Implements(VC.STORE.STARTUP, get: false),
                CanFactoryReset = device.Implements(VC.STORE.FACTORY_RESET, get: false),
                CanSavePresets = device.Implements(VC.STORE.PRESET_SAVE, get: false),
                CanLoadPresets = device.Implements(VC.STORE.PRESET_LOAD, get: false),
                CanDeletePresets = device.Implements(VC.STORE.PRESET_DELETE, get: false),
            };

            NoteProvenance(doc, vm, report);

            // This board's own wiring, for presets restored without the
            // hardware option in with-preset mode: the reset before each one
            // returns the wiring to defaults, and a preset must not be saved so.
            var boardIo = PresetFileService.Capture(vm);

            var steps = DeviceBackupPlan.Build(doc, options, target, report);
            int totalWeight = Math.Max(1, steps.Sum(s => s.Weight));
            int doneWeight = 0;
            int presetIndex = 0, presetCount = steps.Count(s => s.Kind == DeviceBackupStepKind.RestorePreset);

            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                await lease.RenewIfDueAsync();
                EnsureConnected(vm);
                if (step.Kind == DeviceBackupStepKind.RestorePreset) presetIndex++;
                progress?.Report(new DeviceBackupProgress(
                    0.02 + 0.96 * doneWeight / totalWeight, Describe(step, vm, presetIndex, presetCount)));

                liveDisturbed |= step.Kind is DeviceBackupStepKind.RestorePreset or DeviceBackupStepKind.ApplyUnsavedChanges
                                 or DeviceBackupStepKind.RemovePreset;
                report.WroteAnything = true;
                await RunStepAsync(step, doc, vm, options, report, timing, boardIo, lease.RenewIfDueAsync, ct);
                // From here the live state is the one the backup asked for.
                if (step.Kind is DeviceBackupStepKind.LoadActivePreset or DeviceBackupStepKind.ApplyUnsavedChanges)
                    liveDisturbed = false;
                doneWeight += step.Weight;
            }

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
        finally
        {
            DeviceRefusal.Refused -= onRefused;
        }

        lock (refusals)
            foreach (var r in refusals)
                report.Fail($"Refused by the device: {r.Detail}");

        // Stopped half way through a preset: its writes are live but unsaved.
        // Select the device's active preset again so what plays is a stored
        // preset rather than a mix.
        if (!report.Completed && liveDisturbed && vm.Device.IsConnected)
            await ReselectActivePresetAsync(vm, report, timing);
        vm.ForgetOrphanedLoads();

        if (report.WroteAnything && await RestoreUserMuteAsync(vm, userMute) is { } muteProblem)
            report.Fail(muteProblem);

        progress?.Report(new DeviceBackupProgress(1, report.Completed ? "Restore complete" : "Restore stopped"));
        return report;
    }

    private static async Task RunStepAsync(
        DeviceBackupStep step, DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        DeviceBackupRestoreReport report, DeviceBackupTiming timing, PresetDocument boardIo,
        Func<Task> keepLock, CancellationToken ct)
    {
        switch (step.Kind)
        {
            case DeviceBackupStepKind.WirelessInputs:
                await RestoreWirelessAsync(doc.Wireless!, vm, report, DeviceBackupWirelessPart.Inputs, ct);
                break;

            case DeviceBackupStepKind.OutputConfigMode:
            {
                byte mode = (byte)step.Value;
                bool ok = await vm.SetOutputConfigMode(mode)
                          && await vm.WaitForDirectoryAsync(d => (d.OutputConfigMode == 1 ? 1 : 0) == mode, timing.Flash, ct);
                if (!ok) FailUnlessGone(vm, report, "Output configuration mode (the device did not take it)");
                break;
            }

            case DeviceBackupStepKind.MasterVolumeMode:
            {
                byte mode = (byte)step.Value;
                bool ok = await vm.SetMasterVolumeMode(mode)
                          && await vm.WaitForDirectoryAsync(d => (d.MasterVolumeMode == 1 ? 1 : 0) == mode, timing.Flash, ct);
                if (!ok) FailUnlessGone(vm, report, "Master volume mode (the device did not take it)");
                break;
            }

            case DeviceBackupStepKind.IndependentOutputConfig:
            {
                var applied = await PresetFileService.ApplyLockedAsync(step.Document!, vm, IoOnly, null);
                foreach (var s in applied.Skipped) report.Skip($"Output configuration: {s}");
                foreach (var s in applied.NotWritten) report.Fail($"Output configuration: {s} (the device did not take it)");
                await vm.QuiesceAsync(timing.WriteSettle, ct);
                break;
            }

            case DeviceBackupStepKind.SavedMasterVolume:
            {
                // The saved value is stored from the live one; the live value
                // is put back after, as the presets or the independent step
                // below set it anyway.
                float before = vm.MasterVolumeDb;
                float stored = MasterVolumeWireValue(step.Db);
                if (!await vm.SetMasterVolumeNowAsync(stored))
                    FailUnlessGone(vm, report, "Saved master volume (the device did not take it)");
                else if (!await vm.SaveMasterVolumeSettledAsync(stored, timing.Flash, ct))
                    FailUnlessGone(vm, report, "Saved master volume (the device did not store it)");
                if (Math.Abs(before - stored) > 0.05f) await vm.SetMasterVolumeNowAsync(before);
                break;
            }

            case DeviceBackupStepKind.RestorePreset:
                await RestorePresetAsync(step.Preset!, doc, vm, options, report, timing, boardIo, keepLock, ct);
                break;

            case DeviceBackupStepKind.RemovePreset:
            {
                string name = vm.GetPresetName(step.Slot);
                byte result = await vm.DeletePresetSettledAsync(step.Slot, timing.Flash, timing.SourceSettle, ct);
                if (result == PresetResult.Ok) report.PresetsRemoved.Add(name);
                else FailUnlessGone(vm, report, $"Removing preset {step.Slot + 1} \"{name}\" (the device refused)");
                break;
            }

            case DeviceBackupStepKind.StartupSlot:
            {
                byte mode = (byte)step.Value, slot = (byte)step.Slot;
                bool ok = await vm.SetPresetStartup(mode, slot)
                          && await vm.WaitForDirectoryAsync(d => d.StartupMode == mode && d.DefaultSlot == slot, timing.Flash, ct);
                if (!ok) FailUnlessGone(vm, report, "Startup preset (the device did not take it)");
                break;
            }

            case DeviceBackupStepKind.LoadActivePreset:
            {
                int slot = step.Slot;
                bool backupHadIt = doc.Presets?.Any(p => p.Slot == slot && p.Document != null) == true;
                byte result = await vm.LoadPresetSettledAsync(slot, timing.Reload, timing.SourceSettle, ct);
                var check = await Task.Run(() => vm.Device.GetPresetDirectory(), ct);
                if (result != PresetResult.Ok || check is not { } c || c.LastActiveSlot != slot)
                {
                    FailUnlessGone(vm, report, $"Selecting preset {slot + 1} (the device would not load it)");
                    break;
                }
                if (!backupHadIt && vm.IsPresetOccupied(slot))
                    report.Note($"The backup's active preset slot {slot + 1} was empty, but this device has a preset there; "
                                + "it was selected and the backup's unsaved changes, if any, were applied over it.");
                break;
            }

            case DeviceBackupStepKind.ApplyUnsavedChanges:
            {
                var applyOptions = new PresetApplyOptions
                {
                    AudioProcessing = true,
                    VolumeLevels = true,
                    HardwareIo = options.HardwareIo && vm.OutputConfigMode == 1,
                };
                var applied = await PresetFileService.ApplyLockedAsync(step.Document!, vm, applyOptions, null);
                AddApplyReport(report, UnsavedChangesName, applied, doc.Directory?.MasterVolumeMode);
                await ConfirmInputSourceAsync(vm, step.Document!);
                await vm.QuiesceAsync(timing.WriteSettle, ct);
                await vm.FlushDispatcherAsync();
                // A re-read overlapping the apply may have had the check off.
                vm.RecheckDirty();
                break;
            }

            case DeviceBackupStepKind.IndependentMasterVolume:
                if (vm.MasterVolumeMode == 0 && Math.Abs(vm.MasterVolumeDb - MasterVolumeWireValue(step.Db)) > 0.05f
                    && !await vm.SetMasterVolumeNowAsync(step.Db))
                    FailUnlessGone(vm, report, "Master volume (the device did not take it)");
                break;

            case DeviceBackupStepKind.SaveOutputConfig:
            {
                await vm.QuiesceAsync(timing.WriteSettle, ct);
                byte status = await vm.SaveOutputConfigNowAsync();
                if (status != PresetResult.Ok)
                    FailUnlessGone(vm, report, "Saving the output configuration (the device refused; it lasts until the device restarts)");
                break;
            }

            case DeviceBackupStepKind.DeviceSettings:
                await RestoreDeviceSettingsAsync(doc.DeviceSettings!, vm, report);
                break;

            case DeviceBackupStepKind.OtherSections:
                await RestoreSectionsAsync(doc, vm, options, report, keepLock, ct);
                break;
        }
    }

    /// <summary>
    /// One preset: reset the live state so the slot is never a blend of the
    /// one before, apply the backed-up document, and save it to its slot.
    ///
    /// The reset (STORE.FACTORY_RESET) touches only the live state: every DSP
    /// block, the matrix, channel names, the input source (to USB) and LG
    /// Sound Sync go to defaults, while stored presets, the master volume, the
    /// radio settings and, in independent mode, the wiring stay. So in
    /// with-preset mode the wiring comes from the document (or this board's
    /// own when the hardware option is off), and the master volume from the
    /// document. The apply leaves alone what a document omits (a channel with
    /// no bands, a feature block the source firmware lacked), which after the
    /// reset means the default, as that slot loads on newer firmware.
    /// </summary>
    private static async Task RestorePresetAsync(
        DeviceBackupPreset preset, DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        DeviceBackupRestoreReport report, DeviceBackupTiming timing, PresetDocument boardIo,
        Func<Task> keepLock, CancellationToken ct)
    {
        int slot = preset.Slot;
        string name = preset.DisplayName;
        ushort bit = (ushort)(1 << slot);

        // A save is confirmed by the slot showing occupied and active, which
        // proves nothing if it already is both; clear it first in that case
        // (DeviceBackupPlan orders slots so this is at most the first one).
        // Firmware that can't delete a slot is saved over unconfirmed.
        var dir = await Task.Run(() => vm.Device.GetPresetDirectory(), ct)
                  ?? throw new IOException(DisconnectedOr(vm, "The device's preset list could not be read."));
        bool unconfirmed = false;
        if ((dir.OccupiedMask & bit) != 0 && dir.LastActiveSlot == slot)
        {
            if (!vm.Device.Implements(VC.STORE.PRESET_DELETE, get: false))
            {
                unconfirmed = true;
            }
            else if (await vm.DeletePresetSettledAsync(slot, timing.Flash, timing.SourceSettle, ct) != PresetResult.Ok)
            {
                FailUnlessGone(vm, report, $"Preset \"{name}\" (the device would not clear slot {slot + 1} first)");
                return;
            }
        }

        if (vm.Device.Implements(VC.STORE.FACTORY_RESET, get: false)
            && await vm.FactoryResetSettledAsync(timing.Reload, timing.SourceSettle, ct) != FlashResult.Ok)
        {
            FailUnlessGone(vm, report, $"Preset \"{name}\" (the device refused the reset before it)");
            return;
        }

        bool withPresetIo = vm.OutputConfigMode == 1;
        if (withPresetIo && !options.HardwareIo)
        {
            var kept = await PresetFileService.ApplyLockedAsync(boardIo, vm, IoOnly, null);
            foreach (var s in kept.Skipped) report.AddPresetSkip(name, $"Keeping this board's wiring: {s}");
            foreach (var s in kept.NotWritten) report.Fail($"{name}: {s} (the device did not take it)");
        }

        var applyOptions = new PresetApplyOptions
        {
            AudioProcessing = true,
            VolumeLevels = true,
            HardwareIo = withPresetIo && options.HardwareIo,
        };
        var applied = await PresetFileService.ApplyLockedAsync(preset.Document!, vm, applyOptions, null);
        AddApplyReport(report, name, applied, doc.Directory?.MasterVolumeMode);
        await ConfirmInputSourceAsync(vm, preset.Document!);

        await vm.QuiesceAsync(timing.WriteSettle, ct);
        await WaitForInputSourceToLandAsync(vm, preset.Document!, name, report, timing, ct);

        await keepLock();
        var (result, nameStored) = await vm.SavePresetSettledAsync(slot, preset.Name, timing.Flash, ct);
        if (result != PresetResult.Ok)
        {
            FailUnlessGone(vm, report, $"Preset \"{name}\" (the device did not save it)");
            return;
        }
        if (!nameStored)
            report.Fail($"Name of preset {slot + 1} \"{name}\" (the device did not store it)");
        if (unconfirmed)
            report.Note($"Preset \"{name}\" was saved over the one already in slot {slot + 1}; this firmware cannot "
                        + "clear a slot first, so the save could not be confirmed.");
        report.PresetsRestored.Add(name);
    }

    /// <summary>
    /// A save stores the input the device is on (preset_save takes the active
    /// source), and a switch lands only after the fade and the DAC mute hold,
    /// behind any pin changes the apply made; the save does not wait for it.
    /// So before saving, read the device's own active source until it is the
    /// document's, sending the switch again now and then: a request for a
    /// source that was not selectable yet (its input still being switched on)
    /// is dropped, not queued. Bluetooth is only waited for, since selecting it
    /// again has side effects on the radio. A source the apply already
    /// reported as off is not waited for. Never fails the save itself.
    /// </summary>
    private static async Task WaitForInputSourceToLandAsync(
        MainViewModel vm, PresetDocument doc, string preset, DeviceBackupRestoreReport report,
        DeviceBackupTiming timing, CancellationToken ct)
    {
        var wanted = (InputSource)doc.Global.InputSource;
        if (!vm.InputSourceSupported || !vm.InputSourceSelectable(wanted)) return;

        var deadline = DateTime.UtcNow + timing.SourceLand;
        var resendEvery = vm.IsNetworkLink ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1);
        var lastSent = DateTime.UtcNow;
        while (true)
        {
            if (await Task.Run(() => vm.Device.GetInputSource(), ct) == wanted) return;
            EnsureConnected(vm);
            if (DateTime.UtcNow >= deadline) break;
            if (wanted != InputSource.Bluetooth && DateTime.UtcNow - lastSent >= resendEvery)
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
        DeviceBackupDeviceSettings settings, MainViewModel vm, DeviceBackupRestoreReport report)
    {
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
                bool bluetooth = vm.Device.Implements(VC.RADIO.BT_CONFIG, get: true);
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

        if (settings.OutputLatencyId is int latency)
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
    }

    /// <summary>After a failed restore, select the device's active preset so
    /// the live state is a stored one again. Best effort.</summary>
    private static async Task ReselectActivePresetAsync(MainViewModel vm, DeviceBackupRestoreReport report, DeviceBackupTiming timing)
    {
        try
        {
            // A load cancelled in flight lands first, not over this one.
            if (!(await vm.DrainOrphanedLoadAsync(timing.Reload)).Landed) vm.ForgetOrphanedLoads();
            if (await Task.Run(() => vm.Device.GetPresetDirectory()) is not { } dir
                || dir.LastActiveSlot >= MainViewModel.PresetSlotCount)
                return;
            if (await vm.LoadPresetSettledAsync(dir.LastActiveSlot, timing.Reload, TimeSpan.Zero, CancellationToken.None) == PresetResult.Ok)
                report.Note($"Preset {dir.LastActiveSlot + 1} was selected again, so the device plays a stored preset "
                            + "rather than one half restored.");
        }
        catch
        {
            // The report already says why the restore stopped.
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>ROUTE.USER_MUTE: null when the firmware lacks it or it would
    /// not read. The view model does not track it.</summary>
    private static Task<bool?> ReadUserMuteAsync(DspDevice device) => Task.Run(() =>
        device.Implements(VC.ROUTE.USER_MUTE, get: true)
        && device.Get(VC.ROUTE.USER_MUTE, 0, 1, out var d) == LinkStatus.Ok && d.Length >= 1
            ? d[0] != 0
            : (bool?)null);

    /// <summary>Put the user mute back as <paramref name="wanted"/> after a
    /// run that may have cleared it. Best effort, never throws: returns what
    /// went wrong, for the user, or null.</summary>
    private static async Task<string?> RestoreUserMuteAsync(MainViewModel vm, bool? wanted)
    {
        if (wanted is not bool mute || !vm.Device.IsConnected) return null;
        try
        {
            if (await ReadUserMuteAsync(vm.Device) == mute) return null;
            var status = await Task.Run(() => vm.Device.SetAndWait(VC.ROUTE.USER_MUTE, 0, new[] { (byte)(mute ? 1 : 0) }));
            if (status == LinkStatus.Ok) return null;
        }
        catch
        {
            // Reported below.
        }
        return mute
            ? "The device was muted before this ran, and could not be muted again."
            : "The device was not muted before this ran, and could not be unmuted again.";
    }

    private static readonly PresetApplyOptions IoOnly = new()
    {
        AudioProcessing = false,
        VolumeLevels = false,
        HardwareIo = true,
    };

    /// <summary>One preset's apply, folded into the restore report. The apply's
    /// "independent master volume" skip depends on the mode the backup was
    /// taken in (<see cref="DeviceBackupPlan.MasterVolumeSkip"/>).</summary>
    private static void AddApplyReport(
        DeviceBackupRestoreReport report, string preset, PresetApplyReport applied, int? backupMasterVolumeMode)
    {
        foreach (var s in applied.Skipped)
        {
            string? line = s == PresetFileService.IndependentMasterVolumeSkip
                ? DeviceBackupPlan.MasterVolumeSkip(s, backupMasterVolumeMode)
                : s;
            if (line != null) report.AddPresetSkip(preset, line);
        }
        foreach (var c in applied.MissingChannels)
            report.AddPresetSkip(preset, $"Channel {c} (not on this device)");
        foreach (var w in applied.NotWritten)
            report.Fail($"{preset}: {w} (the device did not take it)");
    }

    /// <summary>
    /// Send the document's input source even when the view model already shows
    /// it. The apply skips a source that matches what the view model shows, and
    /// right after a reset or load that can be a switch the device has not
    /// made yet (its notification still on the way); the device drops a
    /// request for the source it is already on. Not Bluetooth, whose selection
    /// has side effects on the radio.
    /// </summary>
    private static async Task ConfirmInputSourceAsync(MainViewModel vm, PresetDocument doc)
    {
        var source = (InputSource)doc.Global.InputSource;
        if (!vm.InputSourceSupported || source == InputSource.Bluetooth) return;
        if (vm.ActiveInputSource == source && vm.InputSourceSelectable(source))
            await vm.SetInputSourceAsync(source);
    }

    /// <summary>Restores the stored value the way the master volume setter
    /// rounds it, so a read-back compares like with like.</summary>
    private static float MasterVolumeWireValue(float db) => db <= -127.5f ? -128f : MathF.Round(db, 1);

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
        DeviceBackupStepKind.OutputConfigMode => "Setting the output configuration mode",
        DeviceBackupStepKind.MasterVolumeMode => "Setting the master volume mode",
        DeviceBackupStepKind.WirelessInputs => "Restoring Bluetooth and AirPlay settings",
        DeviceBackupStepKind.IndependentOutputConfig => "Restoring the output configuration",
        DeviceBackupStepKind.SavedMasterVolume => "Restoring the saved master volume",
        DeviceBackupStepKind.RestorePreset => $"Writing preset {presetIndex} of {presetCount}: {step.Preset!.DisplayName}",
        DeviceBackupStepKind.RemovePreset => $"Removing preset {step.Slot + 1}: {vm.GetPresetName(step.Slot)}",
        DeviceBackupStepKind.StartupSlot => "Setting the startup preset",
        DeviceBackupStepKind.LoadActivePreset => $"Selecting preset {step.Slot + 1}",
        DeviceBackupStepKind.ApplyUnsavedChanges => "Restoring unsaved changes",
        DeviceBackupStepKind.IndependentMasterVolume => "Restoring the master volume",
        DeviceBackupStepKind.SaveOutputConfig => "Saving the output configuration",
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
        if (!vm.Device.IsConnected) throw new IOException("The device disconnected.");
    }

    private static string DisconnectedOr(MainViewModel vm, string message) =>
        vm.Device.IsConnected ? message : "The device disconnected.";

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
