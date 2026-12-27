using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>Editing an automation, what it says about itself, and the names of the
/// functions caps v25 to v30 added. After the macOS Console's AutomationsTests.</summary>
public class ControlSurfaceAutomationTests
{
    private const ushort All = 0x0FFF;

    private static readonly CsNounDesc Switch = new() { Kind = CsKind.Bool, Actions = All },
        List = new() { Kind = CsKind.Enum, EnumCount = 10, Actions = All },
        Level = new() { Kind = CsKind.Continuous, Unit = CsUnit.Db, MinQ = -128 * 256, MaxQ = 0, Actions = All },
        Gain = new() { Kind = CsKind.Continuous, Unit = CsUnit.Db, MinQ = -60 * 256, MaxQ = 10 * 256, Actions = All,
                       TargetKind = CsTarget.OutputCh, TargetCount = 8 },
        Band = new() { Kind = CsKind.Continuous, Unit = CsUnit.Hz, MinQ = 20, MaxQ = 20000, Actions = All,
                       TargetKind = CsTarget.DspBand, TargetCount = 16 };

    private static CsNounDesc? Desc(int noun) => (CsNoun)noun switch
    {
        CsNoun.InputLevelMax => Level,
        CsNoun.OutputGain => Gain,
        CsNoun.FilterFreq => Band,
        CsNoun.SpdifFormat or CsNoun.InputSource or CsNoun.Preset => List,
        _ => Switch,
    };

    private static readonly CsAutomationText Words =
        new(Desc, (_, targets, _) => $"{CsChannelLayout.Count(targets)} ch", (_, value) => $"V{value}");

    private static CsAutoTerm Term(CsNoun noun, ushort targets = 0)
    {
        var t = new CsAutoTerm { Noun = (byte)noun, Targets = targets };
        t.ResetComparison(Desc((int)noun)!);
        return t;
    }

    private static CsMacroStep Step(CsNoun noun, CsAction action, double wait = 0) =>
        new() { Noun = (byte)noun, Action = (byte)action, PreDelaySeconds = wait };

    private static CsMacro Macro(params CsMacroStep[] steps)
    {
        var m = new CsMacro { StepCount = (byte)steps.Length };
        steps.CopyTo(m.Steps, 0);
        return m;
    }

    // ── Triggers and conditions ──

    [Fact]
    public void FirstTriggerBringsTheDefaults()
    {
        var t = new CsAutoTrigger();
        t.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        Assert.Equal(CsAutoFlags.Enabled | CsAutoFlags.FireAtBoot, t.Flags);
        Assert.Equal(0.5, t.HoldOffSeconds, 6);
        Assert.Equal(2, t.ReleaseSeconds, 6);
        Assert.Equal(0, t.Release);

        // A second one leaves what the user chose meanwhile.
        t.SetFlag(CsAutoFlags.Enabled, false);
        t.HoldOffSeconds = 0;
        t.Add(CsAutoPart.Events, Term(CsNoun.SpdifLock));
        Assert.False(t.IsEnabled);
        Assert.Equal(0, t.HoldOff);
        Assert.Equal(2, t.EventCount);
    }

    [Fact]
    public void ListsStopAtThree()
    {
        var t = new CsAutoTrigger();
        for (int i = 0; i < 5; i++) t.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        Assert.Equal(CsLimits.MaxAutoEvents, t.EventCount);
        Assert.Equal(0, t.ConditionCount);
    }

    [Fact]
    public void ConditionsAloneCheckManualRuns()
    {
        var t = new CsAutoTrigger();
        t.Add(CsAutoPart.Conditions, Term(CsNoun.SpdifLock));
        Assert.Equal(CsAutoFlags.GateManual, t.Flags);
        Assert.False(t.ConditionsUnused);
        t.SetFlag(CsAutoFlags.GateManual, false);
        Assert.True(t.ConditionsUnused);

        var started = new CsAutoTrigger();
        started.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        started.Add(CsAutoPart.Conditions, Term(CsNoun.SpdifLock));
        Assert.False(started.Flags.HasFlag(CsAutoFlags.GateManual));
        Assert.False(started.ConditionsUnused);
    }

    [Fact]
    public void RemovingClosesTheGapAndDropsWhatLostItsMeaning()
    {
        var t = new CsAutoTrigger();
        t.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        t.Add(CsAutoPart.Events, Term(CsNoun.SpdifLock));
        t.SetFlag(CsAutoFlags.AllEvents, true);
        t.ReleaseSeconds = 9;
        t.Remove(CsAutoPart.Events, 0);
        Assert.Equal((byte)CsNoun.SpdifLock, t.Events[0].Noun);
        Assert.False(t.Events[1].IsConfigured);
        Assert.False(t.Flags.HasFlag(CsAutoFlags.AllEvents));
        Assert.True(t.IsEnabled);

        t.Add(CsAutoPart.Conditions, Term(CsNoun.LgPresent));
        t.SetFlag(CsAutoFlags.GateManual, true);
        t.Remove(CsAutoPart.Conditions, 0);
        t.Remove(CsAutoPart.Events, 0);
        Assert.False(t.IsConfigured);
    }

    [Fact]
    public void ResetAfterIsNeverStoredAsZeroUnlessItIsTheDefault()
    {
        var t = new CsAutoTrigger { ReleaseSeconds = 0 };
        Assert.Equal(1, t.Release);
        t.ReleaseSeconds = 2;
        Assert.Equal(0, t.Release);
        t.ReleaseSeconds = 100000;
        Assert.Equal(ushort.MaxValue, t.Release);
    }

    [Fact]
    public void ComparisonsStartValid()
    {
        var on = Term(CsNoun.SpdifLock);
        Assert.Equal((CsAutoOp.Eq, (short)1), (on.Op, on.Value));
        var pick = Term(CsNoun.InputSource);
        Assert.Equal((CsAutoOp.Eq, (short)0), (pick.Op, pick.Value));
        var level = Term(CsNoun.InputLevelMax);
        Assert.Equal((CsAutoOp.Ge, (short)(-96 * 256)), (level.Op, level.Value));
    }

    [Fact]
    public void StateReadsBothWaysOfSayingIt()
    {
        Assert.False(new CsAutoTerm { Op = CsAutoOp.Ne, Value = 1 }.State);
        Assert.True(new CsAutoTerm { Op = CsAutoOp.Ne, Value = 0 }.State);
        var t = new CsAutoTerm { Op = CsAutoOp.Ne, Value = 1, State = false };
        Assert.Equal((CsAutoOp.Eq, (short)0), (t.Op, t.Value));
    }

    [Fact]
    public void EveryChannelNeedsTwo()
    {
        var t = new CsAutoTerm { Targets = 0b11, Flags = CsFlags.RequireAll };
        t.Sanitize();
        Assert.Equal(CsFlags.RequireAll, t.Flags);
        t.Targets = 0b10;
        t.Sanitize();
        Assert.Equal(CsFlags.None, t.Flags);
    }

    // ── Actions ──

    [Fact]
    public void ActionsStartWithOperandsThatFit()
    {
        var step = new CsMacroStep { Action = (byte)CsAction.Set, Step = 4, Flags = CsFlags.Wrap };
        step.ResetOperands(Gain);
        Assert.Equal((Gain.MaxQ, (short)0, CsFlags.None), (step.Value, step.Step, step.Flags));
        step.ResetOperands(Switch);
        Assert.Equal(1, step.Value);
        step.ResetOperands(List);
        Assert.Equal(0, step.Value);

        // A wrap stays where it means something, and only there.
        step.Action = (byte)CsAction.Inc;
        step.Flags = CsFlags.Wrap;
        step.ResetOperands(List);
        Assert.Equal(CsFlags.Wrap, step.Flags);
        step.ResetOperands(Gain);
        Assert.Equal((CsFlags.None, (short)0), (step.Flags, step.Value));

        Assert.Equal(new[] { CsAction.Set, CsAction.Toggle, CsAction.Inc, CsAction.Dec, CsAction.Trigger }, CsMacroStep.ActionsFor(List));
        Assert.Equal(new[] { CsAction.Trigger }, CsMacroStep.ActionsFor(new CsNounDesc { Actions = 1 << (int)CsAction.Trigger }));
    }

    // ── In words ──

    [Fact]
    public void TermsInWords()
    {
        Assert.Equal("Bluetooth is connected", Words.Term(Term(CsNoun.BtConnected)));
        Assert.Equal("LG Source is present", Words.Term(Term(CsNoun.LgPresent)));
        var format = Term(CsNoun.SpdifFormat);
        (format.Op, format.Value) = (CsAutoOp.Ne, 3);
        Assert.Equal("S/PDIF Format is not V3", Words.Term(format));
        var level = Term(CsNoun.InputLevelMax);
        (level.Op, level.Value) = (CsAutoOp.Lt, -45 * 256);
        Assert.Equal("Input Signal Level is below -45.0 dB", Words.Term(level));
        var gain = Term(CsNoun.OutputGain, 0b101);
        gain.Value = 0;
        Assert.Equal($"{CsNounInfo.Name(CsNoun.OutputGain)} (2 ch) is at least 0.0 dB", Words.Term(gain));
    }

    [Fact]
    public void ActionsInWords()
    {
        Assert.Equal("Set Preset", Words.Action(Step(CsNoun.Preset, CsAction.Set)));
        Assert.Equal("After 1 s, set Preset", Words.Action(Step(CsNoun.Preset, CsAction.Set, 1)));
        Assert.Equal("Select the next Preset", Words.Action(Step(CsNoun.Preset, CsAction.Inc)));
        Assert.Equal("Lower Input Signal Level", Words.Action(Step(CsNoun.InputLevelMax, CsAction.Dec)));
        Assert.Equal("Send Next Track to the Bluetooth device", Words.Action(Step(CsNoun.BtNext, CsAction.Trigger)));
        Assert.Equal("Load the previous preset", Words.Action(Step(CsNoun.PresetPrevious, CsAction.Trigger)));
        var filter = Step(CsNoun.FilterFreq, CsAction.Set);
        (filter.Targets, filter.Index) = (1, 2);
        Assert.Equal("Set Filter Frequency (1 ch, PEQ 3)", Words.Action(filter));
    }

    [Fact]
    public void SummariesOfAnAutomation()
    {
        var none = new CsAutoTrigger();
        Assert.Equal("No actions yet.", Words.Automation(new CsMacro(), none, default));
        var macro = Macro(Step(CsNoun.Preset, CsAction.Set), Step(CsNoun.UserMute, CsAction.Set, 1.5));
        Assert.Equal("2 actions, 1.5 s total", Words.Automation(macro, none, default));
        Assert.Equal("1 action", Words.Automation(Macro(Step(CsNoun.Preset, CsAction.Set)), none, default));
        Assert.Equal("Running - action 2 of 2.", CsAutomationText.Running(macro, 1));

        var t = new CsAutoTrigger();
        t.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        t.Add(CsAutoPart.Events, Term(CsNoun.SpdifLock));
        t.Add(CsAutoPart.Conditions, Term(CsNoun.InputSource));
        Assert.StartsWith("When Bluetooth is connected or ", Words.Automation(macro, t, default));
        t.SetFlag(CsAutoFlags.AllEvents, true);
        string text = Words.Automation(macro, t, new(true, true, 1));
        Assert.Contains("Bluetooth is connected and ", text);
        Assert.EndsWith(", if Input Source is V0: 2 actions, 1.5 s total. Waiting to run. Ran once by itself since power-on.", text);
        Assert.EndsWith("Ran at least 255 times by itself since power-on.", Words.Automation(macro, t, new(true, false, 255)));

        var manual = new CsAutoTrigger();
        manual.Add(CsAutoPart.Conditions, Term(CsNoun.InputSource));
        Assert.Equal("Only if Input Source is V0: 2 actions, 1.5 s total", Words.Automation(macro, manual, default));
        manual.SetFlag(CsAutoFlags.GateManual, false);
        Assert.Equal("2 actions, 1.5 s total", Words.Automation(macro, manual, default));
    }

    [Theory]
    [InlineData(0.5, "0.5 s")]
    [InlineData(1.25, "1.25 s")]
    [InlineData(12.5, "12.5 s")]
    [InlineData(60, "1 min")]
    [InlineData(90, "1.5 min")]
    public void Delays(double seconds, string text) => Assert.Equal(text, CsAutomationText.Delay(seconds));

    [Fact]
    public void TheFirstProblemIsNamedByItsPlace()
    {
        static string? NoChannel(int noun, ushort targets, int band) =>
            noun == (int)CsNoun.OutputGain && targets == 0 ? "Choose at least one channel" : null;
        var macro = Macro(Step(CsNoun.Preset, CsAction.Set), Step(CsNoun.OutputGain, CsAction.Set));
        var t = new CsAutoTrigger();
        Assert.Equal("Action 2: choose at least one channel", CsAutomationText.Problem(macro, t, NoChannel));
        t.Add(CsAutoPart.Conditions, Term(CsNoun.OutputGain));
        Assert.Equal("Condition 1: choose at least one channel", CsAutomationText.Problem(macro, t, NoChannel));
        t.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        t.Add(CsAutoPart.Events, Term(CsNoun.OutputGain));
        Assert.Equal("Trigger 2: choose at least one channel", CsAutomationText.Problem(macro, t, NoChannel));
        Assert.Null(CsAutomationText.Problem(new CsMacro(), new CsAutoTrigger(), NoChannel));
    }

    [Fact]
    public void AFaultIsReportedOnlyForWhatIsStored()
    {
        var macro = Macro(Step(CsNoun.Preset, CsAction.Set));
        var trigger = new CsAutoTrigger();
        trigger.Add(CsAutoPart.Events, Term(CsNoun.BtConnected));
        var auto = new CsAutoStatusPacket();
        auto.Status[2] = CsStatus.InvalidTrigger;
        Assert.Equal(CsStatus.InvalidTrigger, CsAutomationText.Fault(2, macro, trigger, null, auto));
        Assert.Null(CsAutomationText.Fault(2, macro, new CsAutoTrigger(), null, auto));
        Assert.Null(CsAutomationText.Fault(1, macro, trigger, null, auto));
        Assert.Null(CsAutomationText.Fault(2, macro, trigger, null, null));
    }

    // ── What the device says ──

    [Fact]
    public void StatusMasksReadByAutomation()
    {
        var wire = new byte[CsAutoStatusPacket.WireSize];
        wire[2] = 1; wire[4] = 0b100; wire[5] = 0b1000_0001; wire[16 + 3] = 7;
        var s = CsAutoStatusPacket.FromBytes(wire)!;
        Assert.True(s.Armed);
        Assert.True(s.IsPending(2));
        Assert.False(s.IsPending(1));
        Assert.True(s.IsTripped(0) && s.IsTripped(7));
        Assert.Equal(7, s.FireCount[3]);
    }

    [Fact]
    public void AutomationNotification()
    {
        byte[] wire = { 2, 0x17, 0, 9, 3, 2, 1, 0 };
        Assert.Equal(new CsAutomationEvent(3, CsAutomationReason.Tripped), CsAutomationEvent.FromNotification(wire));
        Assert.Null(CsAutomationEvent.FromNotification(wire.AsSpan(0, 7)));
        wire[4] = 8;
        Assert.Null(CsAutomationEvent.FromNotification(wire));
        wire[4] = 3; wire[1] = 0x0C;
        Assert.Null(CsAutomationEvent.FromNotification(wire));
    }

    [Fact]
    public void RefusalsSayWhatToDo()
    {
        Assert.Contains("Connect the DSPi by USB", CsStatus.AutomationMessage(CsStatus.WiredOnly));
        Assert.StartsWith("One of its actions", CsStatus.AutomationMessage(CsStatus.WiredOnly));
        Assert.Equal(CsStatus.Message(CsStatus.ConditionFalse), CsStatus.AutomationMessage(CsStatus.ConditionFalse));
        Assert.Contains("Choose other channels", CsStatus.InactiveReason(CsStatus.InvalidTarget));
        Assert.Equal("Not running: pin already in use by another peripheral.", CsStatus.InactiveReason(CsStatus.PinInUse));
        Assert.Equal("PWM slice", CsStatus.Lower("PWM slice"));
        foreach (byte code in new byte[] { 0x20, 0x21, 0x27, 0x28, 0x99 }) Assert.DoesNotContain("acro", CsStatus.Message(code));
    }

    // ── Functions ──

    [Fact]
    public void EveryFunctionThroughCapsV30IsNamedAndFiledOnce()
    {
        Assert.Equal(95, (int)CsNoun.WifiIp);
        Assert.Equal(107, (int)CsNoun.SpdifFormat);
        Assert.Equal(115, (int)CsNoun.ToneMode);
        for (int n = 0; n <= (int)CsNoun.ToneMode; n++)
        {
            Assert.DoesNotContain("Noun ", CsNounInfo.Name(n));
            Assert.NotEqual("?", CsPageLabel.NounLabel(n));
            Assert.Single(CsNounInfo.Categories, c => c.Nouns.Contains((CsNoun)n));
        }
        Assert.Equal((int)CsNoun.ToneMode + 1, CsPageLabel.Count);
        Assert.Equal("Run Automation", CsNounInfo.Name((int)CsNoun.Macro, CsType.Button));
        Assert.Equal("Running Automation", CsNounInfo.Name((int)CsNoun.Macro, CsType.Led));
        Assert.Equal("Automatic Runs", CsNounInfo.Name(CsNoun.AutomationArm));
    }

    [Fact]
    public void AutomationMenuListsTheSameFamiliesInAnotherOrder()
    {
        Assert.Equal(CsNounInfo.Categories.OrderBy(c => c.Title), CsNounInfo.AutomationCategories.OrderBy(c => c.Title));
        Assert.Equal("Status", CsNounInfo.AutomationCategories[0].Title);
        Assert.Equal("Device", CsNounInfo.AutomationCategories[1].Title);
    }

    [Fact]
    public void AMenuDropsTheFamilyNameOnlyFromTheFront()
    {
        string In(CsNoun n) => CsNounInfo.MenuLabel((int)n, CsType.Led, CsNounInfo.CategoryOf((int)n));
        Assert.Equal("Bass", In(CsNoun.ToneBass));
        Assert.Equal("Enabled", In(CsNoun.Tone));
        Assert.Equal("IP Address", In(CsNoun.WifiIp));
        Assert.Equal("S/PDIF Format", In(CsNoun.SpdifFormat));
    }

    [Fact]
    public void StatesReadInTheFunctionsOwnWords()
    {
        Assert.Equal("Muted", CsNounInfo.BoolLabel((int)CsNoun.UserMute, true));
        Assert.Equal("Unlocked", CsNounInfo.BoolLabel((int)CsNoun.SpdifLock, false));
        Assert.Equal("Offline", CsNounInfo.BoolLabel((int)CsNoun.WifiConnected, false));
        Assert.Equal("Off", CsNounInfo.BoolLabel((int)CsNoun.AutomationArm, false));
        Assert.Equal("AirPlay", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 8));
        Assert.Equal("Quad 33", CsNounInfo.EnumLabel((int)CsNoun.ToneMode, 1));
        Assert.Equal("Mode 7", CsNounInfo.EnumLabel((int)CsNoun.ToneMode, 7));
    }

    [Theory]
    [InlineData(-45, CsUnit.Db, "-45.0 dB")]
    [InlineData(1000, CsUnit.Hz, "1000 Hz")]
    [InlineData(0.7, CsUnit.Q, "Q 0.70")]
    [InlineData(328, CsUnit.Kbps, "328 kbps")]
    [InlineData(3, CsUnit.None, "3")]
    public void ValuesWithTheirUnit(double value, CsUnit unit, string text) => Assert.Equal(text, CsWire.FormatValue(value, unit));

    [Fact]
    public void KbpsArePlainNumbersInLinearSteps()
    {
        Assert.Equal(328, CsWire.EncodeValue(328, CsUnit.Kbps));
        Assert.Equal(328, CsWire.DecodeValue(328, CsUnit.Kbps));
        Assert.False(CsWire.UnitStepsInOctaves(CsUnit.Kbps));
    }

    // ── Automatic page titles ──

    private static readonly CsChannelLayout Rp2350 = new(8, 8);
    private static readonly CsNounDesc DspLevel = new() { Actions = All, TargetKind = CsTarget.DspCh, TargetCount = 16 },
        AuxOut = new() { Actions = All, TargetKind = CsTarget.Aux, TargetCount = 16 };

    private static string Title(CsNoun noun, CsNounDesc? nd, ushort targets = 0, byte band = 0, int columns = 21, string aux = "") =>
        CsPageLabel.Automatic(new CsDisplayPage { Noun = (byte)noun, Targets = targets, Index = band }, nd, Rp2350, columns, _ => aux);

    [Fact]
    public void AutomaticTitlesFollowTheFirmware()
    {
        Assert.Equal("Volume", Title(CsNoun.UserVolume, Switch));
        Assert.Equal("Out3 Gain", Title(CsNoun.OutputGain, Gain, 0b100));
        Assert.Equal("Out1,3 Gain", Title(CsNoun.OutputGain, Gain, 0b101));
        Assert.Equal("Out1-3 Gain", Title(CsNoun.OutputGain, Gain, 0b111));
        Assert.Equal("All Out Gain", Title(CsNoun.OutputGain, Gain, 0xFF));
        Assert.Equal("Out2 B3 Freq", Title(CsNoun.FilterFreq, Band, 1 << 9, 2));
        Assert.Equal("Out2 X1 Freq", Title(CsNoun.FilterFreq, Band, 1 << 9, 20));
        Assert.Equal("All Ch Level", Title(CsNoun.Level, DspLevel, 0xFFFF));
        Assert.Equal("2 ch Level", Title(CsNoun.Level, DspLevel, 0b1_0000_0001));
        // Too wide for the panel: a count.
        Assert.Equal("5 ch Gain", Title(CsNoun.OutputGain, Gain, 0b0101_0111, columns: 16));
    }

    [Fact]
    public void AuxPagesAreTitledByTheirOutput()
    {
        Assert.Equal("Lamp", Title(CsNoun.Aux, AuxOut, 0b10, aux: "Lamp"));
        Assert.Equal("Lamp Level", Title(CsNoun.AuxLevel, AuxOut, 0b10, aux: "Lamp"));
        Assert.Equal("Aux 2", Title(CsNoun.Aux, AuxOut, 0b10));
    }

    [Fact]
    public void PagesThatFillTheTitleRowHaveNoTitle()
    {
        Assert.False(CsPageLabel.DrawsTitle((int)CsNoun.BtNowPlaying));
        Assert.False(CsPageLabel.DrawsTitle((int)CsNoun.WifiStatus));
        Assert.True(CsPageLabel.DrawsTitle((int)CsNoun.WifiIp));
        Assert.Equal(16, CsDisplayModels.Columns((int)CsDisplayModel.Lcd1602));
        Assert.Equal(21, CsDisplayModels.Columns((int)CsDisplayModel.Ssd1306_128x64));
    }
}
