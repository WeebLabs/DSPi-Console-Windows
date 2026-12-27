using System.Globalization;

namespace DSPiConsole.Core.Models;

// How a device stores its settings (firmware 1.1.7 commands.md 7). The device
// saves by itself; these are what it reports and the few choices about it.

/// <summary>STORE.SAVE_STATE flags.</summary>
[Flags]
public enum SaveFlags : ushort
{
    None = 0,
    /// <summary>The active preset has unsaved sound changes.</summary>
    SoundChanged = 0x0001,
    DevicePending = 0x0002,
    /// <summary>A remembered value, such as a volume, waits.</summary>
    ValuePending = 0x0004,
    WaitsForSilence = 0x0008,
    Held = 0x0010,
    WriteFailed = 0x0020,
    /// <summary>At boot the last save was undone after a crash.</summary>
    RolledBack = 0x0040,
    ListRebuilt = 0x0080,
    /// <summary>STORE.TEMPORARY has something to list.</summary>
    Temporary = 0x0100,
    /// <summary>An automation changed the sound since the last load or save.</summary>
    SoundAutomatic = 0x0200,
    /// <summary>The active preset has wiring of its own, and it is in use.</summary>
    PresetWiring = 0x0400,
}

/// <summary>STORE.SAVE_STATE, or its notification, which carries less.</summary>
public readonly record struct DeviceSaveState(SaveFlags Flags, byte Seconds, byte LastResult, uint Saves = 0, uint PendingRecords = 0)
{
    public const int WireSize = 16;
    /// <summary>Also reported during a hold and after a failed write.</summary>
    public const byte AtSilence = 0xFF;

    public static DeviceSaveState? FromReply(ReadOnlySpan<byte> b) => b.Length < WireSize ? null : new DeviceSaveState(
        (SaveFlags)BitConverter.ToUInt16(b), b[3], b[2], BitConverter.ToUInt32(b[4..]), BitConverter.ToUInt32(b[8..]));

    /// <summary>Event 0x18: [ver, evt, flags, seq, flags u16, seconds, last result].
    /// The last two are the other way round in the reply.</summary>
    public static DeviceSaveState? FromNotification(ReadOnlySpan<byte> b) => b.Length < 8 ? null : new DeviceSaveState(
        (SaveFlags)BitConverter.ToUInt16(b[4..]), b[6], b[7]);

    public bool Has(SaveFlags flag) => (Flags & flag) != 0;
    public bool IsPending => Has(SaveFlags.DevicePending | SaveFlags.ValuePending);
    /// <summary>The preset list waits: an accepted preset request has not run yet.</summary>
    public bool PresetListPending => (PendingRecords & 1u << 1) != 0;   // REC_PRESET_INDEX
}

/// <summary>STORE.SAVE_POLICY. Volumes and the limiter wait for silence in both modes.</summary>
public readonly record struct SavePolicy(bool WhenSilent, int Seconds)
{
    public const int MinSeconds = 1, MaxSeconds = 60;
    public static readonly SavePolicy Default = new(false, 3);

    public static SavePolicy? FromReply(ReadOnlySpan<byte> b) => b.Length < 2 ? null : new SavePolicy(b[0] == 1, b[1]);
    public byte[] ToBytes() => [(byte)(WhenSilent ? 1 : 0), (byte)Math.Clamp(Seconds, MinSeconds, MaxSeconds)];
}

/// <summary>ROUTE.STARTUP_VOLUME: the master volume the device starts with,
/// the last used one or a fixed one.</summary>
public readonly record struct StartupVolume(bool Fixed, float Db)
{
    public const float MinDb = -127f;

    public static StartupVolume? FromReply(ReadOnlySpan<byte> b) =>
        b.Length < 5 ? null : new StartupVolume(b[0] == 1, BitConverter.ToSingle(b[1..]));

    public byte[] ToBytes()
    {
        var b = new byte[5];
        b[0] = (byte)(Fixed ? 1 : 0);
        BitConverter.TryWriteBytes(b.AsSpan(1), Db);
        return b;
    }
}

/// <summary>STORE.PRESET_RECALL: what the active preset brings back besides its
/// sound. What it does not recall stays as the device has it.</summary>
[Flags]
public enum PresetRecall : byte
{
    None = 0,
    Input = 0x01,
    ListeningVolume = 0x02,
    MasterVolume = 0x04,
    Wiring = 0x08,
    /// <summary>Presets saved before this existed bring these back.</summary>
    Usual = Input | ListeningVolume,
    All = Input | ListeningVolume | MasterVolume | Wiring,
}

/// <summary>STORE.PRESET_UNDO: the last save or clear of a preset, while its
/// earlier version is still on the device.</summary>
public readonly record struct PresetUndo(bool IsSave, int Slot)
{
    public const int WireSize = 2;

    /// <summary>Null when there is nothing to undo.</summary>
    public static PresetUndo? FromReply(ReadOnlySpan<byte> b) =>
        b.Length < WireSize || b[0] is not (1 or 2) || b[1] >= 10 ? null : new PresetUndo(b[0] == 1, b[1]);

    public string Title => $"Undo {(IsSave ? "Save" : "Clear")} of Preset {Slot + 1}…";
}

public enum PresetUndoResult { Done, Superseded, Failed }

/// <summary>STORE.TEMPORARY: device settings a control or an automation
/// changed. They last until a restart unless they are kept.</summary>
public readonly record struct TemporaryChanges(ushort Limiters, bool Latency, bool LgSoundSync, bool AutomaticRuns, bool ByAutomation)
{
    public const int WireSize = 4;

    public static TemporaryChanges? FromReply(ReadOnlySpan<byte> b) => b.Length < WireSize ? null : new TemporaryChanges(
        BitConverter.ToUInt16(b), (b[2] & 1) != 0, (b[2] & 2) != 0, (b[2] & 4) != 0, (b[3] & 1) != 0);

    public bool IsEmpty => Limiters == 0 && !Latency && !LgSoundSync && !AutomaticRuns;

    public bool IsOnlyLimiterOf(int output) => Limiters == 1 << output && !Latency && !LgSoundSync && !AutomaticRuns;

    /// <summary>"Limiter of Woofer L and output latency", for "… changed by a control".</summary>
    public string Subject(Func<int, string> outputName)
    {
        var parts = new List<string>();
        var limiters = Limiters;
        var outputs = Enumerable.Range(0, 16).Where(o => (limiters & 1 << o) != 0).ToList();
        if (outputs.Count > 3) parts.Add($"{outputs.Count} limiters");
        else if (outputs.Count > 0)
            parts.Add((outputs.Count == 1 ? "limiter of " : "limiters of ") + WordList.Join(outputs.Select(outputName)));
        if (Latency) parts.Add("output latency");
        if (LgSoundSync) parts.Add("LG Sound Sync");
        if (AutomaticRuns) parts.Add("Automatic Runs");
        var text = WordList.Join(parts);
        return text.Length == 0 ? text : char.ToUpper(text[0], CultureInfo.InvariantCulture) + text[1..];
    }

    public string Origin => ByAutomation ? "an automation" : "a control";
}

/// <summary>What STORE.ERASE removes.</summary>
[Flags]
public enum EraseScope : byte
{
    None = 0,
    Presets = 1,
    DeviceSettings = 2,
    Wireless = 4,
}

public enum SaveStatusKind { Saved, Saving, AtSilence, Held, Failed }

/// <summary>The save state in one line, most important first.</summary>
public readonly record struct SaveStatus(SaveStatusKind Kind, int Seconds = 0, bool VolumeOnly = false)
{
    public static SaveStatus From(DeviceSaveState s)
    {
        if (s.Has(SaveFlags.WriteFailed)) return new(SaveStatusKind.Failed);
        if (s.Has(SaveFlags.Held)) return new(SaveStatusKind.Held);
        if (!s.IsPending) return new(SaveStatusKind.Saved);
        return s.Seconds == DeviceSaveState.AtSilence
            ? new(SaveStatusKind.AtSilence, VolumeOnly: !s.Has(SaveFlags.DevicePending))
            : new(SaveStatusKind.Saving, s.Seconds);
    }

    public string Title => Kind switch
    {
        SaveStatusKind.Failed => "The last save did not work",
        SaveStatusKind.Held => "Applying changes",
        SaveStatusKind.AtSilence => VolumeOnly ? "Volume saves when the audio stops" : "Saves when the audio stops",
        SaveStatusKind.Saving => Seconds > 0 ? $"Saving in {Seconds} s" : "Saving",
        // Not "All changes": a page can hold edits that wait for its Apply.
        _ => "Device settings saved",
    };

    public string Detail => Kind switch
    {
        SaveStatusKind.Failed => "Your changes are active but not stored yet. The device tries again after the next change.",
        SaveStatusKind.Held => "The device saves everything at once when this has finished.",
        SaveStatusKind.AtSilence => "Changes are active now. Saving mutes the audio for a moment, so the device waits until nothing is playing.",
        SaveStatusKind.Saving => "Changes are active now. Further changes start the wait again.",
        _ => "Everything on this page is stored on the device.",
    };

    public bool CanSaveNow => Kind is SaveStatusKind.Failed or SaveStatusKind.AtSilence or SaveStatusKind.Saving;
}

/// <summary>"A", "A and B", "A, B and C".</summary>
public static class WordList
{
    public static string Join(IEnumerable<string> items)
    {
        var list = items as IReadOnlyList<string> ?? items.ToList();
        return list.Count switch
        {
            0 => "",
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1],
        };
    }
}
