using System.Text.Json;
using System.Text.Json.Nodes;
using DSPiConsole.Models;
using DSPiConsole.Services;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// The device backup file and the restore plan: the parts that need no device.
/// Restoring onto older firmware depends on both: the file must load whatever
/// a newer build added, and the plan must leave out and report what the target
/// can't take rather than send it.
/// </summary>
public class DeviceBackupTests
{
    private static PresetDocument Preset(float masterDb = -10f, byte source = 0)
    {
        var doc = new PresetDocument();
        doc.Global.MasterVolumeDb = masterDb;
        doc.Global.InputSource = source;
        doc.Channels.Add(new PresetChannelBlock { ChannelId = 0, Name = "Left" });
        return doc;
    }

    private static DeviceBackupDocument Backup(params int[] slots)
    {
        return new DeviceBackupDocument
        {
            Meta = new DeviceBackupMeta { Platform = "RP2350", FirmwareVersion = "1.1.7", Serial = "ABC" },
            Directory = new DeviceBackupDirectory
            {
                StartupMode = 1,
                DefaultSlot = 2,
                ActiveSlot = slots.Length > 0 ? slots[0] : 0,
                OutputConfigMode = 1,
                MasterVolumeMode = 0,
                SavedMasterVolumeDb = -12.5f,
                OccupiedSlots = slots.ToList(),
            },
            Presets = slots.Select(s => new DeviceBackupPreset { Slot = s, Name = $"P{s}", Document = Preset() }).ToList(),
        };
    }

    private static List<DeviceBackupStepKind> Kinds(IEnumerable<DeviceBackupStep> steps) => steps.Select(s => s.Kind).ToList();

    // ── File ────────────────────────────────────────────────────────────

    [Fact]
    public void RoundTripKeepsEverySection()
    {
        var doc = Backup(0, 3);
        doc.Live = Preset(-3f, 1);
        doc.DeviceSettings = new DeviceBackupDeviceSettings
        {
            DeviceName = "Lounge",
            InputSourceNames = new() { new() { Source = 0, Name = "PC" }, new() { Source = 1, Name = "" } },
            OutputLatencyId = 2,
        };
        doc.ControlSurfaces = new DeviceBackupControlSurfaces();
        doc.Meta.Warnings = new() { "Preset 5 was not backed up." };

        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(doc));

        Assert.Equal("RP2350", back.Meta.Platform);
        Assert.Equal("ABC", back.Meta.Serial);
        Assert.Equal(new[] { "Preset 5 was not backed up." }, back.Meta.Warnings);
        Assert.Equal(2, back.Directory!.DefaultSlot);
        Assert.Equal(-12.5f, back.Directory.SavedMasterVolumeDb);
        Assert.Equal(new[] { 0, 3 }, back.Directory.OccupiedSlots);
        var presets = back.Presets!;
        Assert.Equal(new[] { 0, 3 }, presets.Select(p => p.Slot));
        Assert.Equal("P3", presets[1].Name);
        Assert.Equal("Left", presets[1].Document!.Channels[0].Name);
        Assert.Equal(-3f, back.Live!.Global.MasterVolumeDb);
        Assert.Equal(1, back.Live.Global.InputSource);
        Assert.Equal("Lounge", back.DeviceSettings!.DeviceName);
        Assert.Equal(2, back.DeviceSettings.InputSourceNames!.Count);
        Assert.Equal(2, back.DeviceSettings.OutputLatencyId);
        Assert.NotNull(back.ControlSurfaces);
        Assert.Null(back.ControlInterfaces);
        Assert.Null(back.Wireless);
    }

    [Fact]
    public void DisplayNameIsNotWritten()
    {
        string json = DeviceBackupJson.Serialize(Backup(0));
        Assert.DoesNotContain("displayName", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownPropertiesAreIgnored()
    {
        var node = JsonNode.Parse(DeviceBackupJson.Serialize(Backup(1)))!.AsObject();
        node["futureSection"] = new JsonObject { ["anything"] = 5 };
        node["directory"]!["futureFlag"] = true;
        node["presets"]![0]!["futureField"] = "x";
        node["controlSurfaces"] = new JsonObject { ["bindings"] = new JsonArray(1, 2, 3) };

        var back = DeviceBackupJson.Deserialize(node.ToJsonString());

        Assert.Equal(1, back.Presets!.Single().Slot);
        Assert.NotNull(back.ControlSurfaces);
    }

    [Fact]
    public void MissingSectionsStayNull()
    {
        var back = DeviceBackupJson.Deserialize("""{ "schemaVersion": 1, "deviceSettings": { "deviceName": "Den" } }""");

        Assert.NotNull(back.Meta);
        Assert.Null(back.Directory);
        Assert.Null(back.Presets);
        Assert.Null(back.Live);
        Assert.Null(back.DeviceSettings!.InputSourceNames);
        Assert.Null(back.DeviceSettings.OutputLatencyId);
        Assert.Equal("Den", back.DeviceSettings.DeviceName);
    }

    [Fact]
    public void NewerSchemaIsRejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            DeviceBackupJson.Deserialize("""{ "schemaVersion": 99, "directory": {} }"""));
        Assert.Contains("newer version", ex.Message);
    }

    [Fact]
    public void PresetFromNewerSchemaIsRejected()
    {
        var node = JsonNode.Parse(DeviceBackupJson.Serialize(Backup(0)))!.AsObject();
        node["presets"]![0]!["document"]!["schemaVersion"] = PresetDocument.CurrentSchemaVersion + 1;

        var ex = Assert.Throws<InvalidDataException>(() => DeviceBackupJson.Deserialize(node.ToJsonString()));
        Assert.Contains("newer version", ex.Message);
    }

    [Fact]
    public void PresetFileAndOtherJsonAreRejected()
    {
        string presetFile = JsonSerializer.Serialize(Preset(), PresetDocumentJson.WriteOptions);
        Assert.Throws<InvalidDataException>(() => DeviceBackupJson.Deserialize(presetFile));
        Assert.Throws<InvalidDataException>(() => DeviceBackupJson.Deserialize("{}"));
        Assert.Throws<InvalidDataException>(() => DeviceBackupJson.Deserialize("null"));
        Assert.Throws<InvalidDataException>(() => DeviceBackupJson.Deserialize("not json"));
    }

    [Fact]
    public void NullPresetEntriesAreDropped()
    {
        var back = DeviceBackupJson.Deserialize("""{ "presets": [ null, { "slot": 2 } ] }""");
        Assert.Equal(2, back.Presets!.Single().Slot);
    }

    // ── Plan ────────────────────────────────────────────────────────────

    [Fact]
    public void PlanRunsModesFirstThenPresetsThenDirectoryThenLiveThenDeviceWide()
    {
        var doc = Backup(0, 3);
        doc.Live = Preset();
        doc.DeviceSettings = new DeviceBackupDeviceSettings { DeviceName = "x" };
        var target = new DeviceBackupTarget { OutputConfigMode = 0, MasterVolumeMode = 1, OccupiedMask = 0b10_0000, ActiveSlot = 5 };
        var report = new DeviceBackupRestoreReport();

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, report);

        Assert.Equal(new[]
        {
            DeviceBackupStepKind.OutputConfigMode,
            DeviceBackupStepKind.MasterVolumeMode,
            DeviceBackupStepKind.SavedMasterVolume,
            DeviceBackupStepKind.RestorePreset,
            DeviceBackupStepKind.RestorePreset,
            DeviceBackupStepKind.RemovePreset,
            DeviceBackupStepKind.StartupSlot,
            DeviceBackupStepKind.LoadActivePreset,
            DeviceBackupStepKind.ApplyUnsavedChanges,
            DeviceBackupStepKind.IndependentMasterVolume,
            DeviceBackupStepKind.DeviceSettings,
            DeviceBackupStepKind.OtherSections,
        }, Kinds(steps));
        Assert.Equal(1, steps[0].Value);   // with-preset output config
        Assert.Equal(0, steps[1].Value);   // independent master volume
        Assert.Equal(5, steps.Single(s => s.Kind == DeviceBackupStepKind.RemovePreset).Slot);
        Assert.Equal(-10f, steps.Single(s => s.Kind == DeviceBackupStepKind.IndependentMasterVolume).Db);
        Assert.False(report.HasProblems);
    }

    [Fact]
    public void IndependentOutputConfigIsAppliedBeforePresetsAndSavedAtTheEnd()
    {
        var doc = Backup(0, 1);
        doc.Directory!.OutputConfigMode = 0;
        doc.Live = Preset();
        var target = new DeviceBackupTarget { OutputConfigMode = 0, MasterVolumeMode = 0 };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, new()));

        int io = kinds.IndexOf(DeviceBackupStepKind.IndependentOutputConfig);
        int firstPreset = kinds.IndexOf(DeviceBackupStepKind.RestorePreset);
        int save = kinds.IndexOf(DeviceBackupStepKind.SaveOutputConfig);
        Assert.True(io >= 0 && io < firstPreset);
        Assert.True(save > kinds.LastIndexOf(DeviceBackupStepKind.ApplyUnsavedChanges));
    }

    [Fact]
    public void HardwareIoOffLeavesIndependentOutputConfigAlone()
    {
        var doc = Backup(0);
        doc.Directory!.OutputConfigMode = 0;
        var target = new DeviceBackupTarget { OutputConfigMode = 0 };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions { HardwareIo = false }, target, new()));

        Assert.DoesNotContain(DeviceBackupStepKind.IndependentOutputConfig, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.SaveOutputConfig, kinds);
    }

    [Fact]
    public void ModesAlreadyMatchingAreNotWritten()
    {
        var doc = Backup(0);
        var target = new DeviceBackupTarget { OutputConfigMode = 1, MasterVolumeMode = 0, StartupMode = 1, DefaultSlot = 2 };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, new()));

        Assert.DoesNotContain(DeviceBackupStepKind.OutputConfigMode, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.MasterVolumeMode, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.StartupSlot, kinds);
    }

    [Fact]
    public void UnsupportedFeaturesAreSkippedAndReported()
    {
        var doc = Backup(0);
        var target = new DeviceBackupTarget
        {
            OutputConfigMode = 0,
            MasterVolumeMode = 1,
            CanSetOutputConfigMode = false,
            CanSetMasterVolumeMode = false,
            CanSaveMasterVolume = false,
            CanSetStartup = false,
        };
        var report = new DeviceBackupRestoreReport();

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, report));

        Assert.DoesNotContain(DeviceBackupStepKind.OutputConfigMode, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.MasterVolumeMode, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.SavedMasterVolume, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.StartupSlot, kinds);
        Assert.Contains(DeviceBackupStepKind.RestorePreset, kinds);
        Assert.Equal(4, report.Skipped.Count);
        // The target stays in independent output config, so the IO is applied
        // device-wide rather than per preset.
        Assert.Contains(DeviceBackupStepKind.IndependentOutputConfig, kinds);
    }

    [Fact]
    public void SlotsBeyondTheDeviceAreSkippedAndReported()
    {
        var doc = Backup(1, 12);
        doc.Directory!.ActiveSlot = 12;
        doc.Directory.DefaultSlot = 11;
        var report = new DeviceBackupRestoreReport();

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), new DeviceBackupTarget { SlotCount = 10 }, report);

        Assert.Equal(new[] { 1 }, steps.Where(s => s.Kind == DeviceBackupStepKind.RestorePreset).Select(s => s.Slot));
        Assert.DoesNotContain(DeviceBackupStepKind.LoadActivePreset, Kinds(steps));
        Assert.DoesNotContain(DeviceBackupStepKind.StartupSlot, Kinds(steps));
        Assert.Contains(report.Skipped, s => s.Contains("slot 13 is beyond"));
        Assert.Contains(report.Skipped, s => s.StartsWith("Active preset"));
        Assert.Contains(report.Skipped, s => s.StartsWith("Startup preset"));
    }

    [Fact]
    public void RepeatedSlotUsesTheLastEntry()
    {
        var doc = Backup(2);
        doc.Presets!.Add(new DeviceBackupPreset { Slot = 2, Name = "Second", Document = Preset() });
        var report = new DeviceBackupRestoreReport();

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), new DeviceBackupTarget(), report);

        Assert.Equal("Second", steps.Single(s => s.Kind == DeviceBackupStepKind.RestorePreset).Preset!.Name);
        Assert.Single(report.Notes);
    }

    [Fact]
    public void PresetWithoutSettingsIsSkippedAndItsSlotKept()
    {
        var doc = Backup(0, 4);
        doc.Presets![1].Document = null;
        var target = new DeviceBackupTarget { OccupiedMask = 0b1_0001 };
        var report = new DeviceBackupRestoreReport();

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, report);

        Assert.Equal(new[] { 0 }, steps.Where(s => s.Kind == DeviceBackupStepKind.RestorePreset).Select(s => s.Slot));
        Assert.DoesNotContain(DeviceBackupStepKind.RemovePreset, Kinds(steps));
        Assert.Single(report.Skipped);
    }

    [Fact]
    public void UnreadableSlotListedAsOccupiedIsNotRemoved()
    {
        var doc = Backup(0);
        doc.Directory!.OccupiedSlots = new() { 0, 6 };   // slot 6 failed to read when backed up
        var target = new DeviceBackupTarget { OccupiedMask = (1 << 6) | (1 << 7) };

        var removed = DeviceBackupPlan.SlotsToRemove(doc, target).ToList();

        Assert.Equal(new[] { 7 }, removed);
    }

    [Fact]
    public void RemovalIsOptional()
    {
        var doc = Backup(0);
        var target = new DeviceBackupTarget { OccupiedMask = 0b110 };

        var keep = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions { RemovePresetsNotInBackup = false }, target, new());
        var remove = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, new());

        Assert.DoesNotContain(DeviceBackupStepKind.RemovePreset, Kinds(keep));
        Assert.Equal(new[] { 1, 2 }, remove.Where(s => s.Kind == DeviceBackupStepKind.RemovePreset).Select(s => s.Slot));
    }

    [Fact]
    public void BackupWithoutPresetSectionRemovesNothing()
    {
        var doc = new DeviceBackupDocument { DeviceSettings = new DeviceBackupDeviceSettings { DeviceName = "x" } };
        var target = new DeviceBackupTarget { OccupiedMask = 0b111 };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, new()));

        Assert.DoesNotContain(DeviceBackupStepKind.RemovePreset, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.RestorePreset, kinds);
        Assert.Contains(DeviceBackupStepKind.DeviceSettings, kinds);
    }

    [Fact]
    public void PresetsOptionOffLeavesPresetsAndDirectoryAlone()
    {
        var doc = Backup(0, 1);
        doc.Live = Preset();
        doc.DeviceSettings = new DeviceBackupDeviceSettings { DeviceName = "x" };
        var target = new DeviceBackupTarget { OutputConfigMode = 0, MasterVolumeMode = 1, OccupiedMask = 0b100 };
        var options = new DeviceBackupRestoreOptions { Presets = false, HardwareIo = false };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, options, target, new()));

        Assert.Equal(new[] { DeviceBackupStepKind.DeviceSettings, DeviceBackupStepKind.OtherSections }, kinds);
    }

    [Fact]
    public void DeviceActiveSlotIsNotSavedFirst()
    {
        var doc = Backup(0, 2, 5);

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(),
            new DeviceBackupTarget { ActiveSlot = 0, OccupiedMask = 0b1 }, new());

        Assert.Equal(new[] { 2, 5, 0 }, steps.Where(s => s.Kind == DeviceBackupStepKind.RestorePreset).Select(s => s.Slot));
    }

    [Fact]
    public void SinglePresetOnTheActiveSlotStaysPut()
    {
        var ordered = DeviceBackupPlan.OrderForSaving(
            new[] { new DeviceBackupPreset { Slot = 3, Document = Preset() } }, deviceActiveSlot: 3).ToList();
        Assert.Equal(3, ordered.Single().Slot);
    }

    [Fact]
    public void UnsavedChangesWithoutAnActivePresetAreReported()
    {
        var doc = Backup(0);
        doc.Directory!.ActiveSlot = null;
        doc.Live = Preset();
        var report = new DeviceBackupRestoreReport();

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), new DeviceBackupTarget(), report));

        Assert.DoesNotContain(DeviceBackupStepKind.ApplyUnsavedChanges, kinds);
        Assert.Contains(report.Skipped, s => s.StartsWith("Unsaved changes"));
    }

    [Fact]
    public void SavingUnsupportedSkipsEveryPreset()
    {
        var report = new DeviceBackupRestoreReport();
        var kinds = Kinds(DeviceBackupPlan.Build(Backup(0, 1), new DeviceBackupRestoreOptions(),
            new DeviceBackupTarget { CanSavePresets = false, OccupiedMask = 0b100 }, report));

        Assert.DoesNotContain(DeviceBackupStepKind.RestorePreset, kinds);
        Assert.DoesNotContain(DeviceBackupStepKind.RemovePreset, kinds);
        Assert.Contains(report.Skipped, s => s.StartsWith("Presets"));
    }

    [Fact]
    public void BluetoothAndAirPlayGoBeforeAnyPresetAndTheRestOfTheRadioLast()
    {
        var doc = Backup(0, 1);
        doc.Wireless = new DeviceBackupWireless { AirPlayEnabled = true };
        var target = new DeviceBackupTarget { OutputConfigMode = 1, MasterVolumeMode = 0 };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, new()));

        int inputs = kinds.IndexOf(DeviceBackupStepKind.WirelessInputs);
        Assert.True(inputs >= 0 && inputs < kinds.IndexOf(DeviceBackupStepKind.RestorePreset));
        Assert.Equal(DeviceBackupStepKind.OtherSections, kinds[^1]);

        // Not without the option, nor without the section.
        Assert.DoesNotContain(DeviceBackupStepKind.WirelessInputs,
            Kinds(DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions { Wireless = false }, target, new())));
        Assert.DoesNotContain(DeviceBackupStepKind.WirelessInputs,
            Kinds(DeviceBackupPlan.Build(Backup(0), new DeviceBackupRestoreOptions(), target, new())));
    }

    [Fact]
    public void HardwareWithoutPresetsInWithPresetModeIsSkippedWithTheReason()
    {
        var doc = Backup(0, 1);
        var options = new DeviceBackupRestoreOptions { Presets = false, HardwareIo = true };
        var report = new DeviceBackupRestoreReport();

        var kinds = Kinds(DeviceBackupPlan.Build(doc, options, new DeviceBackupTarget { OutputConfigMode = 1 }, report));

        Assert.DoesNotContain(DeviceBackupStepKind.IndependentOutputConfig, kinds);
        Assert.Contains(report.Skipped, s => s.StartsWith("Hardware configuration (") && s.Contains("tick Presets"));

        // In independent mode it has its own step, and nothing is skipped.
        var independent = new DeviceBackupRestoreReport();
        Assert.Contains(DeviceBackupStepKind.IndependentOutputConfig,
            Kinds(DeviceBackupPlan.Build(doc, options, new DeviceBackupTarget { OutputConfigMode = 0 }, independent)));
        Assert.DoesNotContain(independent.Skipped, s => s.StartsWith("Hardware configuration"));
    }

    [Theory]
    [InlineData(0, false, null)]
    [InlineData(1, true, "could not be restored")]
    [InlineData(null, true, "independent")]
    public void TheIndependentMasterVolumeSkipDependsOnTheBackupsMode(int? backupMode, bool kept, string? says)
    {
        const string line = "Master volume (independent)";
        string? result = DeviceBackupPlan.MasterVolumeSkip(line, backupMode);
        Assert.Equal(kept, result != null);
        if (says != null) Assert.Contains(says, result);
    }

    [Fact]
    public void DormantPerPresetValuesAreWarnedAboutInIndependentModeOnly()
    {
        Assert.Equal(2, DeviceBackupPlan.DormantValueWarnings(0, 0, presetCount: 3).Count());
        Assert.Contains("master volume", DeviceBackupPlan.DormantValueWarnings(0, 1, 3).Single());
        Assert.Contains("hardware configuration", DeviceBackupPlan.DormantValueWarnings(1, 0, 3).Single());
        Assert.Empty(DeviceBackupPlan.DormantValueWarnings(1, 1, 3));
        Assert.Empty(DeviceBackupPlan.DormantValueWarnings(0, 0, presetCount: 0));
        Assert.All(DeviceBackupPlan.DormantValueWarnings(0, 0, 3), w => Assert.DoesNotContain("—", w));
    }

    [Fact]
    public void LockRenewalLeavesAWideMarginUnderTheHubCap()
    {
        foreach (var timing in new[] { DeviceBackupTiming.Usb, DeviceBackupTiming.Network })
        {
            Assert.True(timing.LockRenewAfter <= TimeSpan.FromSeconds(20));
            Assert.True(timing.SourceLand > timing.SourceSettle);
        }
    }

    // ── Report ──────────────────────────────────────────────────────────

    [Fact]
    public void PresetSkipsFoldAcrossPresets()
    {
        var report = new DeviceBackupRestoreReport();
        report.AddPresetSkip("Movies", "Upmixer (not supported by this firmware)");
        report.AddPresetSkip("Music", "Upmixer (not supported by this firmware)");
        report.AddPresetSkip("Music", "Upmixer (not supported by this firmware)");
        report.AddPresetSkip("Night", "Upmixer (not supported by this firmware)");
        report.AddPresetSkip("Games", "Upmixer (not supported by this firmware)");
        report.AddPresetSkip("Night", "Tube (not supported by this firmware)");

        Assert.Equal(new[]
        {
            "Upmixer (not supported by this firmware) (in 4 presets: Movies, Music, Night and 1 more)",
            "Night: Tube (not supported by this firmware)",
        }, report.PresetSkips);
        Assert.True(report.HasProblems);
    }

    [Fact]
    public void RepeatedLinesAreCounted()
    {
        var report = new DeviceBackupRestoreReport();
        report.Fail("Refused by the device: band");
        report.Fail("Refused by the device: band");
        report.Fail("Other");

        Assert.Equal(new[] { "Refused by the device: band (2 times)", "Other" }, report.Failed);
    }

    [Fact]
    public void StepWeightsFavourPresets()
    {
        Assert.True(new DeviceBackupStep(DeviceBackupStepKind.RestorePreset).Weight
                    > new DeviceBackupStep(DeviceBackupStepKind.StartupSlot).Weight);
    }
}
