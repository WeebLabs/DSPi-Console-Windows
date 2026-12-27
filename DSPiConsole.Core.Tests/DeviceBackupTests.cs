using System.Text.Json;
using System.Text.Json.Nodes;
using DSPiConsole.Core.Models;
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
                OccupiedSlots = slots.ToList(),
            },
            Presets = slots.Select(s => new DeviceBackupPreset { Slot = s, Name = $"P{s}", Document = Preset() }).ToList(),
            Hardware = new DeviceBackupHardware(),
        };
    }

    private static List<DeviceBackupStepKind> Kinds(IEnumerable<DeviceBackupStep> steps) => steps.Select(s => s.Kind).ToList();

    // ── File ────────────────────────────────────────────────────────────

    [Fact]
    public void RoundTripKeepsEverySection()
    {
        var doc = Backup(0, 3);
        doc.Presets![1].Document!.Global.Recall = (int)PresetRecall.Wiring;
        doc.DeviceSettings = new DeviceBackupDeviceSettings
        {
            DeviceName = "Lounge",
            InputSourceNames = new() { new() { Source = 0, Name = "PC" }, new() { Source = 1, Name = "" } },
            OutputLatencyId = 2,
            MasterVolumeDb = -7f,
            StartupVolume = new() { Fixed = true, Db = -20f },
            SavePolicy = new() { WhenSilent = true, Seconds = 12 },
        };
        doc.Hardware = new DeviceBackupHardware { LgSoundSyncEnabled = true, Limiters = new() { new() { Enabled = true, ThresholdDb = -4 } } };
        doc.ControlSurfaces = new DeviceBackupControlSurfaces();
        doc.Meta.Warnings = new() { "Preset 5 was not backed up." };

        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(doc));

        Assert.Equal("RP2350", back.Meta.Platform);
        Assert.Equal("ABC", back.Meta.Serial);
        Assert.Equal(new[] { "Preset 5 was not backed up." }, back.Meta.Warnings);
        Assert.Equal(2, back.Directory!.DefaultSlot);
        Assert.Equal(new[] { 0, 3 }, back.Directory.OccupiedSlots);
        var presets = back.Presets!;
        Assert.Equal(new[] { 0, 3 }, presets.Select(p => p.Slot));
        Assert.Equal("P3", presets[1].Name);
        Assert.Equal("Left", presets[1].Document!.Channels[0].Name);
        Assert.Null(presets[0].Document!.Global.Recall);
        Assert.Equal((int)PresetRecall.Wiring, presets[1].Document!.Global.Recall);
        Assert.True(back.Hardware!.LgSoundSyncEnabled);
        Assert.Equal(-4f, back.Hardware.Limiters!.Single().ThresholdDb);
        Assert.Equal("Lounge", back.DeviceSettings!.DeviceName);
        Assert.Equal(2, back.DeviceSettings.InputSourceNames!.Count);
        Assert.Equal(2, back.DeviceSettings.OutputLatencyId);
        Assert.Equal(-7f, back.DeviceSettings.MasterVolumeDb);
        Assert.Equal((true, -20f), (back.DeviceSettings.StartupVolume!.Fixed, back.DeviceSettings.StartupVolume.Db));
        Assert.Equal((true, 12), (back.DeviceSettings.SavePolicy!.WhenSilent, back.DeviceSettings.SavePolicy.Seconds));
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

    // ── Files from before firmware 1.1.7 ────────────────────────────────

    /// <summary>Two presets on different pins with their own limiters, saved
    /// with the two modes there were.</summary>
    private static string Version1(int outputConfigMode, int masterVolumeMode, int startupMode = 0)
    {
        var doc = Backup(0, 3);
        doc.SchemaVersion = 1;
        doc.Hardware = null;
        doc.Directory = new DeviceBackupDirectory
        {
            StartupMode = startupMode, DefaultSlot = 3, ActiveSlot = 0,
            OutputConfigMode = outputConfigMode, MasterVolumeMode = masterVolumeMode, SavedMasterVolumeDb = -12.5f,
        };
        for (int i = 0; i < 2; i++)
        {
            var preset = Preset(-10 - i);
            preset.Io.OutputPins = new[] { (byte)(6 + i) };
            preset.Channels.Add(new PresetChannelBlock
            {
                ChannelId = 8, IsOutput = true, OutputIndex = 0, Limiter = new() { ThresholdDb = -1 - i },
            });
            doc.Presets![i].Document = preset;
        }
        return DeviceBackupJson.Serialize(doc);
    }

    [Theory]
    [InlineData(0, 7, -2f)] // the default slot, 3
    [InlineData(1, 6, -1f)] // the last used slot, 0
    public void WiringOfTheStartupPresetBecomesTheDevices(int startupMode, int pin, float threshold)
    {
        var doc = DeviceBackupJson.Deserialize(Version1(1, 0, startupMode));

        Assert.Equal(DeviceBackupDocument.CurrentSchemaVersion, doc.SchemaVersion);
        Assert.Equal(pin, doc.Hardware!.Io.OutputPins[0]);
        Assert.Equal(threshold, doc.Hardware.Limiters!.Single().ThresholdDb);
        // Only the other one is wired differently.
        foreach (var p in doc.Presets!)
        {
            bool own = p.Document!.Io.OutputPins[0] != pin;
            Assert.Equal(own ? PresetRecall.Usual | PresetRecall.Wiring : PresetRecall.Usual, (PresetRecall)p.Document.Global.Recall!);
        }
        Assert.Contains("had its own limiter", doc.Meta.Warnings!.Single());
        Assert.Null(doc.Directory!.OutputConfigMode);
    }

    [Fact]
    public void IndependentWiringWasTheLiveOneAndNoPresetHasItsOwn()
    {
        var node = JsonNode.Parse(Version1(0, 0))!.AsObject();
        var live = Preset(-30f);
        live.Io.OutputPins = new byte[] { 22 };
        node["live"] = JsonSerializer.SerializeToNode(live, PresetDocumentJson.WriteOptions);

        var doc = DeviceBackupJson.Deserialize(node.ToJsonString());

        Assert.Equal(22, doc.Hardware!.Io.OutputPins[0]);
        Assert.All(doc.Presets!, p => Assert.Equal((int)PresetRecall.Usual, p.Document!.Global.Recall));
        Assert.Null(doc.Meta.Warnings);
        Assert.NotNull(doc.Live);
        // The saved master volume was the one at startup.
        Assert.Equal(-30f, doc.DeviceSettings!.MasterVolumeDb);
        Assert.Equal((true, -12.5f), (doc.DeviceSettings.StartupVolume!.Fixed, doc.DeviceSettings.StartupVolume.Db));
    }

    [Fact]
    public void MasterVolumeOfEveryPresetIsRecalled()
    {
        var doc = DeviceBackupJson.Deserialize(Version1(0, 1));

        Assert.All(doc.Presets!, p => Assert.True(((PresetRecall)p.Document!.Global.Recall!).HasFlag(PresetRecall.MasterVolume)));
        Assert.Equal(-11f, doc.DeviceSettings!.MasterVolumeDb);
        Assert.False(doc.DeviceSettings.StartupVolume!.Fixed);
    }

    [Fact]
    public void HardwareMakesADocumentForTheHardwareApply()
    {
        var hardware = DeviceBackupJson.Deserialize(Version1(1, 0)).Hardware!;
        var doc = hardware.AsDocument("RP2350", 1);

        Assert.Equal(1, doc.Global.InputSource);
        Assert.Same(hardware.Io, doc.Io);
        Assert.Equal((true, 0, -2f), (doc.Channels[0].IsOutput, doc.Channels[0].OutputIndex, doc.Channels[0].Limiter!.ThresholdDb));
    }

    // ── Plan ────────────────────────────────────────────────────────────

    [Fact]
    public void PlanRunsHardwareThenPresetsThenDirectoryThenDeviceWide()
    {
        var doc = Backup(0, 3);
        doc.Live = Preset();
        doc.DeviceSettings = new DeviceBackupDeviceSettings { DeviceName = "x" };
        var target = new DeviceBackupTarget { OccupiedMask = 0b10_0000, ActiveSlot = 5 };
        var report = new DeviceBackupRestoreReport();

        var steps = DeviceBackupPlan.Build(doc, new DeviceBackupRestoreOptions(), target, report);

        Assert.Equal(new[]
        {
            DeviceBackupStepKind.Hardware,
            DeviceBackupStepKind.RestorePreset,
            DeviceBackupStepKind.RestorePreset,
            DeviceBackupStepKind.RemovePreset,
            DeviceBackupStepKind.StartupSlot,
            DeviceBackupStepKind.LoadActivePreset,
            DeviceBackupStepKind.ApplyUnsavedChanges,
            DeviceBackupStepKind.DeviceSettings,
            DeviceBackupStepKind.OtherSections,
        }, Kinds(steps));
        Assert.Equal(5, steps.Single(s => s.Kind == DeviceBackupStepKind.RemovePreset).Slot);
        Assert.False(report.HasProblems);
    }

    [Fact]
    public void HardwareIsAStepOfItsOwn()
    {
        var doc = Backup(0);
        bool Planned(DeviceBackupRestoreOptions o) =>
            Kinds(DeviceBackupPlan.Build(doc, o, new DeviceBackupTarget(), new())).Contains(DeviceBackupStepKind.Hardware);

        Assert.True(Planned(new() { Presets = false }));
        Assert.False(Planned(new() { HardwareIo = false }));
        doc.Hardware = null;
        Assert.False(Planned(new()));
    }

    [Theory]
    [InlineData(6, 1, true)]    // the wiring may need it
    [InlineData(1, 6, false)]   // the device's own wiring may not allow it yet
    [InlineData(5, 5, false)]
    [InlineData(5, 0, false)]   // a device without the setting
    public void OnlyALongerLatencyGoesAheadOfTheWiring(int wanted, byte now, bool first)
    {
        var doc = Backup(0);
        doc.DeviceSettings = new DeviceBackupDeviceSettings { OutputLatencyId = wanted };
        var target = new DeviceBackupTarget { LatencyId = now };
        Assert.Equal(first, Kinds(DeviceBackupPlan.Build(doc, new(), target, new()))[0] == DeviceBackupStepKind.LongerLatency);
        Assert.DoesNotContain(DeviceBackupStepKind.LongerLatency,
            Kinds(DeviceBackupPlan.Build(doc, new() { DeviceSettings = false }, target, new())));
    }

    [Fact]
    public void AStartupPresetAlreadySetIsNotWritten()
    {
        var kinds = Kinds(DeviceBackupPlan.Build(Backup(0), new DeviceBackupRestoreOptions(),
            new DeviceBackupTarget { StartupMode = 1, DefaultSlot = 2 }, new()));
        Assert.DoesNotContain(DeviceBackupStepKind.StartupSlot, kinds);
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
        var target = new DeviceBackupTarget { OccupiedMask = 0b100 };
        var options = new DeviceBackupRestoreOptions { Presets = false, HardwareIo = false };

        var kinds = Kinds(DeviceBackupPlan.Build(doc, options, target, new()));

        Assert.Equal(new[] { DeviceBackupStepKind.DeviceSettings, DeviceBackupStepKind.OtherSections }, kinds);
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
    public void WirelessInputsGoBeforeAnyPresetAndTheRestOfTheRadioLast()
    {
        var doc = Backup(0, 1);
        doc.Wireless = new DeviceBackupWireless { Sources = new() { new() { Source = WirelessSources.AirPlay, Settings = 1 } } };
        var target = new DeviceBackupTarget();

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
