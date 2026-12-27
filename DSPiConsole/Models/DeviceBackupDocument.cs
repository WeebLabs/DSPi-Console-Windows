using System.Text.Json;
using System.Text.Json.Serialization;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Models;

/// <summary>
/// Everything a device keeps across a power cycle, in one file: every stored
/// preset, the preset directory, and the device settings that live outside the
/// presets. Restored through the ordinary setters (see DeviceBackupService),
/// so a backup taken on newer firmware still restores what an older board
/// can hold and reports the rest.
///
/// Every section is optional. A reader ignores properties it does not know and
/// leaves alone anything a file lacks, so a file from a newer build that adds
/// sections still loads, and one from an older build restores what it has.
/// Uses the preset file's JSON conventions (<see cref="PresetDocumentJson"/>).
/// </summary>
public sealed class DeviceBackupDocument
{
    /// <summary>Bumped only when the layout changes incompatibly. Adding a
    /// section does not bump it: readers skip what they don't know. Version 1 is
    /// from firmware 1.1.7 betas, which kept the wiring, limiters and decode
    /// settings in every preset (<see cref="DeviceBackupMigration"/>).</summary>
    public const int CurrentSchemaVersion = 2;

    public const string FileExtension = ".dspibackup";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public DeviceBackupMeta Meta { get; set; } = new();

    /// <summary>The preset directory. Null leaves the device's alone.</summary>
    public DeviceBackupDirectory? Directory { get; set; }

    /// <summary>Every stored preset that could be read. Null (as opposed to an
    /// empty list) means the file says nothing about presets, so a restore
    /// neither writes nor removes any.</summary>
    public List<DeviceBackupPreset>? Presets { get; set; }

    /// <summary>Version 1 only: the live state, when it differed from the active
    /// preset. A restore loads the active preset and applies this on top,
    /// leaving it unsaved again.</summary>
    public PresetDocument? Live { get; set; }

    /// <summary>The device's own inputs, outputs and pins, with the settings
    /// that belong to them.</summary>
    public DeviceBackupHardware? Hardware { get; set; }

    /// <summary>Device-wide settings stored outside the presets.</summary>
    public DeviceBackupDeviceSettings? DeviceSettings { get; set; }

    /// <summary>Control Surfaces (DeviceBackupSections.cs). Null when the
    /// source had none or this build could not read them.</summary>
    public DeviceBackupControlSurfaces? ControlSurfaces { get; set; }

    /// <summary>Control interfaces (DeviceBackupSections.cs).</summary>
    public DeviceBackupControlInterfaces? ControlInterfaces { get; set; }

    /// <summary>Wi-Fi and Bluetooth settings (DeviceBackupSections.cs).</summary>
    public DeviceBackupWireless? Wireless { get; set; }
}

/// <summary>Provenance. Informational: nothing here gates a restore, but a
/// different board or firmware is worth telling the user about.</summary>
public sealed class DeviceBackupMeta
{
    public DateTimeOffset SavedUtc { get; set; }
    public string? AppVersion { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? Platform { get; set; }            // "RP2040" / "RP2350"
    public string? Serial { get; set; }
    public string? DeviceName { get; set; }
    public int WireFormatVersion { get; set; }

    /// <summary>What the backup could not take, in plain words (a slot whose
    /// stored data the device rejected). Kept in the file so the gap is still
    /// explained when it is restored later.</summary>
    public List<string>? Warnings { get; set; }
}

/// <summary>The preset directory: which slot starts up and is active. Each
/// field is optional; a missing one leaves the device's alone.</summary>
public sealed class DeviceBackupDirectory
{
    /// <summary>0 = load the default slot at startup, 1 = the last active one.</summary>
    public int? StartupMode { get; set; }
    public int? DefaultSlot { get; set; }
    public int? ActiveSlot { get; set; }

    /// <summary>Version 1 only. 0 = independent, 1 = with preset (output pins,
    /// types, clocking, input wiring, limiters and decode settings).</summary>
    public int? OutputConfigMode { get; set; }

    /// <summary>Version 1 only. 0 = independent, 1 = with preset.</summary>
    public int? MasterVolumeMode { get; set; }

    /// <summary>Version 1 only: the master volume the device applied at startup
    /// in independent mode.</summary>
    public float? SavedMasterVolumeDb { get; set; }

    /// <summary>Every slot that held a preset, including any the backup could
    /// not read (see <see cref="DeviceBackupMeta.Warnings"/>), so a restore
    /// that removes presets missing from the backup leaves those slots alone.</summary>
    public List<int>? OccupiedSlots { get; set; }
}

/// <summary>One stored preset.</summary>
public sealed class DeviceBackupPreset
{
    /// <summary>0-based slot index (the UI's "Preset 1" is slot 0).</summary>
    public int Slot { get; set; }

    /// <summary>The slot's name; empty when it had none.</summary>
    public string? Name { get; set; }

    public PresetDocument? Document { get; set; }

    /// <summary>The name as the user sees it, as the main window shows an
    /// unnamed slot.</summary>
    [JsonIgnore]
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? $"Preset {Slot + 1}" : Name!;
}

/// <summary>The device's inputs, outputs and pins, its limiters (by output
/// index), and its decode and LG Sound Sync settings.</summary>
public sealed class DeviceBackupHardware
{
    public PresetIoBlock Io { get; set; } = new();
    public List<PresetLimiterBlock>? Limiters { get; set; }
    public PresetDecodeBlock? Decode { get; set; }
    public bool? LgSoundSyncEnabled { get; set; }

    /// <summary>The hardware part of a whole document.</summary>
    public static DeviceBackupHardware From(PresetDocument doc)
    {
        var limiters = doc.Channels.Where(ch => ch.IsOutput && ch.Limiter != null)
            .OrderBy(ch => ch.OutputIndex ?? ch.ChannelId).Select(ch => ch.Limiter!).ToList();
        return new DeviceBackupHardware
        {
            Io = doc.Io,
            Limiters = limiters.Count > 0 ? limiters : null,
            Decode = doc.Decode,
            LgSoundSyncEnabled = doc.Global.LgSoundSyncEnabled,
        };
    }

    /// <summary>As a document for the hardware part of an apply, which finds a
    /// limiter on its output's channel block.</summary>
    public PresetDocument AsDocument(string? platform, byte inputSource) => new()
    {
        Meta = new PresetDocumentMeta { Platform = platform },
        Global = new PresetGlobalBlock { InputSource = inputSource, LgSoundSyncEnabled = LgSoundSyncEnabled ?? false },
        Decode = Decode,
        Io = Io,
        Channels = (Limiters ?? new()).Select((limiter, output) => new PresetChannelBlock
        {
            IsOutput = true, OutputIndex = output, Name = $"Output {output + 1}", Limiter = limiter,
        }).ToList(),
    };
}

/// <summary>Device-wide settings that no preset carries.</summary>
public sealed class DeviceBackupDeviceSettings
{
    /// <summary>The board's own name; empty means unnamed. Null leaves it alone.</summary>
    public string? DeviceName { get; set; }

    /// <summary>User names for the input sources, empty for one without.
    /// Null leaves them alone.</summary>
    public List<DeviceBackupSourceName>? InputSourceNames { get; set; }

    /// <summary>The stored output latency option ID. Null leaves it alone.</summary>
    public int? OutputLatencyId { get; set; }

    public float? MasterVolumeDb { get; set; }
    public DeviceBackupStartupVolume? StartupVolume { get; set; }
    public DeviceBackupSavePolicy? SavePolicy { get; set; }
}

/// <summary>The master volume at power on: a fixed one, or the last used.</summary>
public sealed class DeviceBackupStartupVolume
{
    public bool Fixed { get; set; }
    public float Db { get; set; }
}

/// <summary>When the device stores its settings: after a delay, or in silence.</summary>
public sealed class DeviceBackupSavePolicy
{
    public bool WhenSilent { get; set; }
    public int Seconds { get; set; } = SavePolicy.Default.Seconds;
}

public sealed class DeviceBackupSourceName
{
    /// <summary>Wire input source ID (0 = USB, 1 = S/PDIF, ... 7 = Bluetooth).</summary>
    public int Source { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>Reading and writing <see cref="DeviceBackupDocument"/> files.</summary>
public static class DeviceBackupJson
{
    public static string Serialize(DeviceBackupDocument doc) =>
        JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);

    /// <summary>
    /// Parse a backup. Throws <see cref="InvalidDataException"/> with a
    /// user-facing message when the file isn't a backup or was written by a
    /// newer build in a layout this one can't read. Unknown properties are
    /// ignored and missing sections stay null.
    /// </summary>
    public static DeviceBackupDocument Deserialize(string json)
    {
        DeviceBackupDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<DeviceBackupDocument>(json, PresetDocumentJson.ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Not a valid device backup: {ex.Message}");
        }

        if (doc == null)
            throw new InvalidDataException("Not a valid device backup: the file is empty.");

        if (doc.SchemaVersion > DeviceBackupDocument.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                "This backup was written by a newer version of DSPi Console " +
                $"(format {doc.SchemaVersion}, this build reads {DeviceBackupDocument.CurrentSchemaVersion}).");
        }

        // A preset file, or any other JSON, parses as a backup with nothing in
        // it: say so rather than restore nothing.
        if (doc.SchemaVersion <= 0 || !HasContent(doc))
            throw new InvalidDataException("Not a valid device backup: no device settings found.");

        // A preset inside is checked as a preset file is: one from a newer
        // layout would be applied wrongly, so the whole file is refused.
        foreach (var document in Documents(doc))
        {
            if (document.SchemaVersion > PresetDocument.CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    "This backup holds presets written by a newer version of DSPi Console " +
                    $"(preset format {document.SchemaVersion}, this build reads {PresetDocument.CurrentSchemaVersion}).");
            }
        }

        doc.Meta ??= new DeviceBackupMeta();
        // An explicit null entry would otherwise reach the restore.
        doc.Presets?.RemoveAll(p => p == null);
        DeviceBackupMigration.Migrate(doc);
        return doc;
    }

    private static bool HasContent(DeviceBackupDocument doc) =>
        doc.Directory != null || doc.Presets != null || doc.Live != null || doc.Hardware != null || doc.DeviceSettings != null
        || doc.ControlSurfaces != null || doc.ControlInterfaces != null || doc.Wireless != null;

    private static IEnumerable<PresetDocument> Documents(DeviceBackupDocument doc)
    {
        if (doc.Live != null) yield return doc.Live;
        if (doc.Presets == null) yield break;
        foreach (var preset in doc.Presets)
            if (preset?.Document != null) yield return preset.Document;
    }
}

/// <summary>
/// Brings a version 1 backup to the current layout. Before firmware 1.1.7 the
/// wiring, limiters, decode settings, LG Sound Sync and master volume could
/// belong to every preset; now the device has one of each, taken from the
/// preset it started with, as the firmware does when it takes over its own. A
/// preset wired differently gets wiring of its own.
/// </summary>
public static class DeviceBackupMigration
{
    public static void Migrate(DeviceBackupDocument doc)
    {
        if (doc.SchemaVersion >= 2) return;
        var dir = doc.Directory;
        var presets = doc.Presets?.Where(p => p.Document != null).ToList() ?? new();
        bool wiringPerPreset = dir?.OutputConfigMode == 1, volumePerPreset = dir?.MasterVolumeMode == 1;

        PresetDocument? At(int? slot) => presets.LastOrDefault(p => p.Slot == slot)?.Document;
        var startup = At(dir?.StartupMode == 1 ? dir.ActiveSlot : dir?.DefaultSlot) ?? At(dir?.ActiveSlot)
                      ?? presets.FirstOrDefault()?.Document;
        // In independent mode what was live is the device's own.
        var kept = wiringPerPreset ? startup ?? doc.Live : doc.Live ?? startup;
        var warnings = doc.Meta.Warnings ??= new List<string>();

        if (kept != null)
        {
            var hardware = DeviceBackupHardware.From(kept);
            doc.Hardware ??= hardware;
            string wiring = Wiring(kept.Io), rest = DeviceOnly(hardware);
            foreach (var p in presets)
            {
                var recall = PresetRecall.Usual;
                if (wiringPerPreset && Wiring(p.Document!.Io) != wiring) recall |= PresetRecall.Wiring;
                if (volumePerPreset) recall |= PresetRecall.MasterVolume;
                p.Document!.Global.Recall ??= (int)recall;
                if (wiringPerPreset && DeviceOnly(DeviceBackupHardware.From(p.Document)) != rest)
                    warnings.Add($"Preset \"{p.DisplayName}\" had its own limiter, decode or LG Sound Sync settings. These are "
                                 + "now one setting for the whole device, taken from the preset it started with.");
                else if (!wiringPerPreset && p.Document.Global.LgSoundSyncEnabled != kept.Global.LgSoundSyncEnabled)
                    warnings.Add($"Preset \"{p.DisplayName}\" had its own LG Sound Sync setting. This is now one setting for the "
                                 + "whole device.");
            }
        }

        if (wiringPerPreset && kept != null && doc.Live is { } live && !ReferenceEquals(live, kept)
            && (Wiring(live.Io) != Wiring(kept.Io) || DeviceOnly(DeviceBackupHardware.From(live)) != DeviceOnly(DeviceBackupHardware.From(kept)))
            && At(dir?.ActiveSlot) is { } activeDoc
            && (Wiring(live.Io) != Wiring(activeDoc.Io) || DeviceOnly(DeviceBackupHardware.From(live)) != DeviceOnly(DeviceBackupHardware.From(activeDoc))))
            warnings.Add("Unsaved changes to the hardware configuration are left out.");

        var volume = (volumePerPreset ? startup : doc.Live ?? startup)?.Global.MasterVolumeDb;
        if (volume != null || dir?.SavedMasterVolumeDb != null)
        {
            var settings = doc.DeviceSettings ??= new DeviceBackupDeviceSettings();
            settings.MasterVolumeDb ??= volume ?? dir!.SavedMasterVolumeDb;
            settings.StartupVolume ??= dir?.SavedMasterVolumeDb is float saved && !volumePerPreset
                ? new DeviceBackupStartupVolume { Fixed = true, Db = saved }
                : new DeviceBackupStartupVolume { Db = settings.MasterVolumeDb!.Value };
        }
        if (dir != null) (dir.OutputConfigMode, dir.MasterVolumeMode, dir.SavedMasterVolumeDb) = (null, null, null);
        if (warnings.Count == 0) doc.Meta.Warnings = null;
        doc.SchemaVersion = DeviceBackupDocument.CurrentSchemaVersion;
    }

    /// <summary>What a preset with wiring of its own holds, for comparing. The
    /// DAC mute stays the device's.</summary>
    private static string Wiring(PresetIoBlock io)
    {
        var mute = io.DacHwMute;
        io.DacHwMute = null;
        try { return JsonSerializer.Serialize(io, PresetDocumentJson.WriteOptions); }
        finally { io.DacHwMute = mute; }
    }

    private static string DeviceOnly(DeviceBackupHardware h) => JsonSerializer.Serialize(
        new { h.Limiters, h.Decode, h.LgSoundSyncEnabled, h.Io.DacHwMute }, PresetDocumentJson.WriteOptions);
}
