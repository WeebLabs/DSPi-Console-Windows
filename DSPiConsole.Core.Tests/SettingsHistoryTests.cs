using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class SettingsHistoryTests
{
    private static readonly DateTime Start = new(2026, 1, 1);
    private static DateTime At(double seconds) => Start.AddSeconds(seconds);

    [Fact]
    public void QuickEditsOfOneKindAreOneStep()
    {
        var h = new SettingsHistory();
        h.Record(SettingsUndoKind.Device, "a", At(0));
        h.Record(SettingsUndoKind.Device, "b", At(0.9));
        h.Record(SettingsUndoKind.Device, "c", At(1.8));   // still going on
        Assert.Equal(1, h.Count);
        h.Record(SettingsUndoKind.Wiring, "w", At(1.9));
        h.Record(SettingsUndoKind.Device, "d", At(2.0));
        h.Record(SettingsUndoKind.Device, "e", At(3.5));

        Assert.Equal((SettingsUndoKind.Device, (object)"e"), h.Take());
        Assert.Equal((SettingsUndoKind.Device, (object)"d"), h.Take());
        Assert.Equal((SettingsUndoKind.Wiring, (object)"w"), h.Take());
        Assert.Equal((SettingsUndoKind.Device, (object)"a"), h.Take());
        Assert.Null(h.Take());
        Assert.Null(h.Last);
    }

    [Fact]
    public void ARefusedEditLeavesNoStep()
    {
        var h = new SettingsHistory();
        h.Record(SettingsUndoKind.Device, "a", At(0));
        h.Record(SettingsUndoKind.Device, "b", At(5));
        h.Record(SettingsUndoKind.Device, "b", At(10));    // the edit at 5 changed nothing
        Assert.Equal(2, h.Count);

        h.DropUnchanged(_ => "b", At(10.5));               // may still be under way
        Assert.Equal(2, h.Count);
        h.DropUnchanged(_ => "b", At(12));
        Assert.Equal((SettingsUndoKind.Device, (object)"a"), h.Take());
    }

    [Fact]
    public void ForgetsOneKindOrAllAndKeepsTheLatestFifty()
    {
        var h = new SettingsHistory();
        for (int i = 0; i < 60; i++) h.Record(i % 2 == 0 ? SettingsUndoKind.Wiring : SettingsUndoKind.Controls, i, At(i * 2));
        Assert.Equal(50, h.Count);
        h.Forget(SettingsUndoKind.Wiring);
        Assert.Equal(25, h.Count);
        Assert.Equal(SettingsUndoKind.Controls, h.Last);
        h.Forget();
        Assert.Null(h.Last);
    }

    [Fact]
    public void SnapshotsCompareByWhatTheyHold()
    {
        static WiringSnapshot Wiring(byte pin) => new(new PinIOConfig { OutputPins = [pin, 7], MckEnabled = false }, DecodeConfig.Defaults);
        Assert.Equal(Wiring(6), Wiring(6));
        Assert.NotEqual(Wiring(6), Wiring(8));
        Assert.NotEqual(Wiring(6), Wiring(6) with { Decode = DecodeConfig.Defaults with { DrcMode = 9 } });

        static ControlsSnapshot Controls(string name, bool? armed = true) => new()
        {
            Bindings = [CsBinding.Cleared()], Names = [name], IrCommands = [new()], Macros = [new()], Triggers = [new()],
            Armed = armed, Display = new(), Pages = [new()],
        };
        Assert.Equal(Controls("Knob"), Controls("Knob"));
        Assert.NotEqual(Controls("Knob"), Controls("Button"));
        Assert.NotEqual(Controls("Knob"), Controls("Knob", armed: false));
    }
}
