using System;
using System.Collections.Generic;
using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>What a step of undo in Settings goes back to.</summary>
public enum SettingsUndoKind { Wiring, Controls, Device }

/// <summary>
/// The steps back in Settings. Every edit there takes effect at once and the
/// device stores it by itself, so going back means writing the earlier values
/// again: each step holds what the device had before an edit. Edits of one kind
/// less than a second apart, such as a slider's, are one step.
/// </summary>
public sealed class SettingsHistory
{
    private const int Limit = 50;
    private static readonly TimeSpan StepGap = TimeSpan.FromSeconds(1);

    private readonly List<(SettingsUndoKind Kind, object Before)> _steps = new();
    private DateTime _lastEdit;

    /// <summary>What Undo would take back, or null.</summary>
    public SettingsUndoKind? Last => _steps.Count > 0 ? _steps[^1].Kind : null;

    public int Count => _steps.Count;

    public void Record(SettingsUndoKind kind, object before, DateTime now)
    {
        bool continues = Last == kind && now - _lastEdit < StepGap;
        _lastEdit = now;
        if (continues || (Last == kind && _steps[^1].Before.Equals(before))) return;
        _steps.Add((kind, before));
        if (_steps.Count > Limit) _steps.RemoveAt(0);
    }

    /// <summary>Drops the steps that would change nothing, which edits the device
    /// refused leave behind. Not while the last edit may still be going on.</summary>
    public void DropUnchanged(Func<SettingsUndoKind, object> current, DateTime now)
    {
        if (now - _lastEdit < StepGap) return;
        while (_steps.Count > 0 && _steps[^1].Before.Equals(current(_steps[^1].Kind))) _steps.RemoveAt(_steps.Count - 1);
    }

    public (SettingsUndoKind Kind, object Before)? Take()
    {
        if (_steps.Count == 0) return null;
        var step = _steps[^1];
        _steps.RemoveAt(_steps.Count - 1);
        _lastEdit = default;
        return step;
    }

    public void Forget(SettingsUndoKind? kind = null) => _steps.RemoveAll(s => kind == null || s.Kind == kind);
}

/// <summary>Inputs, outputs and pins, with how a compressed input is decoded.</summary>
public sealed record WiringSnapshot(PinIOConfig Io, DecodeConfig Decode);

/// <summary>Everything the control pages edit. The records are replaced, never
/// changed, by whoever holds them, so only the lists are copies.</summary>
public sealed class ControlsSnapshot : IEquatable<ControlsSnapshot>
{
    public required CsBinding[] Bindings { get; init; }
    public required string[] Names { get; init; }
    public required IrCommand[] IrCommands { get; init; }
    public required CsMacro[] Macros { get; init; }
    public required CsAutoTrigger[] Triggers { get; init; }
    /// <summary>Whether automations may start by themselves. Null when the device has none.</summary>
    public bool? Armed { get; init; }
    public required CsDisplayCfg Display { get; init; }
    public required CsDisplayPage[] Pages { get; init; }

    public bool Equals(ControlsSnapshot? o) =>
        o != null && Armed == o.Armed && Names.SequenceEqual(o.Names)
        && Same(Bindings, o.Bindings, (a, b) => a.WireEquals(b)) && Same(IrCommands, o.IrCommands, (a, b) => a.WireEquals(b))
        && Same(Macros, o.Macros, (a, b) => a.WireEquals(b)) && Same(Triggers, o.Triggers, (a, b) => a.WireEquals(b))
        && Display.WireEquals(o.Display) && Same(Pages, o.Pages, (a, b) => a.WireEquals(b));

    private static bool Same<T>(T[] a, T[] b, Func<T, T, bool> equal) =>
        a.Length == b.Length && a.Zip(b).All(p => equal(p.First, p.Second));

    public override bool Equals(object? obj) => Equals(obj as ControlsSnapshot);
    public override int GetHashCode() => HashCode.Combine(Bindings.Length, Armed);
}

/// <summary>The device's own settings outside its wiring and controls. Null
/// where the device lacks one.</summary>
public sealed record DeviceSettingsSnapshot(
    byte StartupMode, byte DefaultSlot, SavePolicy? SavePolicy, StartupVolume? StartupVolume, DacHwMuteConfig ExternalMute,
    byte? LatencyId, bool? LgSoundSync, string Name, string SourceNames);
