using System.Text.Json.Nodes;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// The backup's Control Surfaces, control interface and wireless sections:
/// the file, and the restore decisions that need no device. Restoring onto
/// older firmware rests on these: what the target can't hold must be left out
/// and named, never sent.
/// </summary>
public class DeviceBackupSectionsTests
{
    private const ushort AllActions = 0x0FFF;

    private static ushort Bits(params CsAction[] actions) =>
        (ushort)actions.Aggregate(0, (m, a) => m | (1 << (int)a));

    /// <summary>A target with every type up to <paramref name="typeCount"/>
    /// taking every action, and a handful of nouns.</summary>
    private static CsTargetInfo Target(int capsVersion, int typeCount = 11, int slots = 16, int groups = 8,
        int macros = 8, int steps = 8, int irCount = 16, CsUnit delayUnit = CsUnit.Ms, int outputs = 4, int nounCount = 80)
    {
        var nouns = new CsNounDesc?[nounCount];
        void Noun(CsNoun n, CsKind kind, CsUnit unit, ushort actions, CsTarget target = CsTarget.None, byte count = 0,
            byte enumCount = 0)
        {
            if ((int)n < nounCount)
                nouns[(int)n] = new CsNounDesc
                {
                    Kind = kind, Unit = unit, Actions = actions, TargetKind = target, TargetCount = count,
                    EnumCount = enumCount, MinQ = -32000, MaxQ = 32000,
                };
        }
        Noun(CsNoun.MasterVolume, CsKind.Continuous, CsUnit.Db,
            Bits(CsAction.Adjust, CsAction.Step, CsAction.Inc, CsAction.Dec, CsAction.Set, CsAction.IndAbove, CsAction.IndLevel));
        Noun(CsNoun.UserMute, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.Follow, CsAction.IndEquals, CsAction.Momentary));
        Noun(CsNoun.InputSource, CsKind.Enum, CsUnit.None, Bits(CsAction.Step, CsAction.Set, CsAction.IndEquals), enumCount: 3);
        Noun(CsNoun.OutputGain, CsKind.Continuous, CsUnit.Db, Bits(CsAction.Adjust, CsAction.Inc, CsAction.Dec, CsAction.Set),
            CsTarget.OutputCh, (byte)outputs);
        Noun(CsNoun.OutputMute, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.IndEquals), CsTarget.OutputCh, (byte)outputs);
        Noun(CsNoun.OutputDelay, CsKind.Continuous, delayUnit, Bits(CsAction.Adjust, CsAction.Inc, CsAction.Set),
            CsTarget.OutputCh, (byte)outputs);
        Noun(CsNoun.Aux, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.IndEquals), CsTarget.Aux, 16);
        Noun(CsNoun.AuxLevel, CsKind.Continuous, CsUnit.Percent, Bits(CsAction.Adjust, CsAction.Inc), CsTarget.Aux, 16);

        var types = Enumerable.Range(0, typeCount).Select(_ => new CsTypeDesc(AllActions, 1, CsPinClass.Any)).ToArray();
        var caps = new CsCapsHeader
        {
            CapsVersion = (byte)capsVersion, MaxBindings = (byte)slots, TypeCount = (byte)typeCount,
            NounCount = (byte)nounCount, Types = types, MaxIrCommands = (byte)irCount,
            MaxGroups = (byte)groups, MaxMacros = (byte)macros, MaxMacroSteps = (byte)steps,
        };
        return new CsTargetInfo { Caps = caps, Nouns = nouns, DisplayMaxPages = 16 };
    }

    private static CsDeviceTables Tables(CsTargetInfo t, Action<CsBinding[], string[], IrCommand[], CsGroup[], CsMacro[], CsDisplayPage[]> fill,
        CsDisplayCfg? cfg = null, bool dirty = false)
    {
        var bindings = Enumerable.Range(0, t.SlotCount).Select(_ => CsBinding.Cleared()).ToArray();
        var names = Enumerable.Repeat("", t.SlotCount).ToArray();
        var ir = Enumerable.Range(0, t.IrCount).Select(_ => new IrCommand()).ToArray();
        var groups = Enumerable.Range(0, t.GroupCount).Select(_ => CsGroup.Cleared()).ToArray();
        var macros = Enumerable.Range(0, t.MacroCount).Select(_ => new CsMacro()).ToArray();
        var pages = Enumerable.Range(0, t.PageCount).Select(_ => new CsDisplayPage()).ToArray();
        fill(bindings, names, ir, groups, macros, pages);
        return new CsDeviceTables
        {
            Caps = t.Caps, Nouns = t.Nouns, Bindings = bindings, Names = names,
            IrCommands = t.IrSupported ? ir : null,
            Groups = t.GroupsSupported ? groups : null,
            Macros = t.GroupsSupported ? macros : null,
            DisplayCfg = t.DisplaySupported ? cfg ?? new CsDisplayCfg() : null,
            DisplayPages = t.DisplaySupported ? pages : null,
            Dirty = dirty,
        };
    }

    private static CsBinding Pot(int pin, CsNoun noun, int target = 0, short value = 0) => new()
    {
        Type = CsType.Pot, Noun = (byte)noun, Action = (byte)CsAction.Adjust, Gpio0 = (byte)pin,
        Gpio1 = CsLimits.GpioUnused, Target = (byte)target, Value = value,
    };

    private static CsBinding Button(int pin, CsNoun noun, CsAction action, int target = 0, short value = 0,
        CsFlags flags = 0) => new()
    {
        Type = CsType.Button, Noun = (byte)noun, Action = (byte)action, Gpio0 = (byte)pin,
        Gpio1 = CsLimits.GpioUnused, Target = (byte)target, Value = value, Flags = flags,
    };

    /// <summary>A rich v24 config: two pots, a grouped button, an aux output
    /// and a button switching it, a remote button, a group, a macro, a page.</summary>
    private static CsDeviceTables Rich(CsTargetInfo t) => Tables(t, (b, n, ir, g, m, p) =>
    {
        b[0] = Pot(26, CsNoun.MasterVolume);
        n[0] = "Volume";
        b[1] = Pot(27, CsNoun.OutputDelay, target: 1, value: CsWire.EncodeValue(12.5, CsUnit.Ms));
        b[1].OnDelay = 15;
        b[2] = Button(4, CsNoun.OutputMute, CsAction.Toggle, target: 0, flags: CsFlags.Group);
        n[2] = "Mute subs";
        b[5] = new CsBinding
        {
            Type = CsType.AuxPwm, Gpio0 = 10, Gpio1 = CsLimits.GpioUnused, Value = 25 * 256,
            Extras = (byte)(CsAuxExtras.BootOn | CsAuxExtras.BootSaved), BaseBright = 50,
        };
        n[5] = "Amp";
        b[6] = Button(11, CsNoun.Aux, CsAction.Toggle, target: 5);
        n[9] = "Spare";
        ir[0] = new IrCommand
        {
            Proto = CsIrProto.Nec, Code = 0x00FF10EF, Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Inc,
            Step = 2 * 256,
        };
        g[0] = new CsGroup { Kind = CsTarget.OutputCh, MemberMask = 0b1100, Name = "Subs" };
        m[1] = new CsMacro { Name = "Movie", StepCount = 2 };
        m[1].Steps[0] = new CsMacroStep { Noun = (byte)CsNoun.InputSource, Action = (byte)CsAction.Set, Value = 2 };
        m[1].Steps[1] = new CsMacroStep
        {
            Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Set, Value = CsWire.EncodeValue(-20, CsUnit.Db),
            PreDelay = 50,
        };
        p[0] = new CsDisplayPage { Noun = (byte)CsNoun.MasterVolume };
        p[0].SetFlag(CsDisplayPageFlags.Active, true);
        p[0].SetFlag(CsDisplayPageFlags.Bar, true);
    }, dirty: true);

    // ── File ────────────────────────────────────────────────────────────

    [Fact]
    public void ControlSurfacesRoundTripThroughTheFile()
    {
        var t = Target(24);
        var doc = new DeviceBackupDocument { ControlSurfaces = DeviceBackupCsPlan.Capture(Rich(t)) };
        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(doc)).ControlSurfaces!;

        Assert.True(back.HadUnsavedChanges);
        Assert.Equal(24, back.CapsVersion);
        Assert.Equal(new[] { 0, 1, 2, 5, 6, 9 }, back.Slots!.Select(s => s.Slot));
        var delay = back.Slots!.Single(s => s.Slot == 1).Control!;
        Assert.Equal((int)CsUnit.Ms, delay.Unit);
        Assert.Equal(12.5, delay.Value, 3);
        Assert.Equal(1.5, delay.OnDelaySeconds, 3);
        Assert.Null(delay.Pin2);
        Assert.Null(back.Slots!.Single(s => s.Slot == 9).Control);
        var aux = back.Slots!.Single(s => s.Slot == 5).Control!;
        Assert.Equal(25, aux.Value, 3);
        Assert.Equal((int)CsUnit.Percent, aux.Unit);
        Assert.Equal(2, back.IrCommands!.Single().Step);
        Assert.Equal(0x00FF10EFu, back.IrCommands!.Single().Code);
        Assert.Equal(new[] { 2, 3 }, back.Groups!.Single().Channels);
        Assert.Equal(0.5, back.Macros!.Single().Steps![1].DelaySeconds, 3);
        Assert.True(back.Display!.Pages!.Single().Bar);

        // And back onto the same firmware, unchanged and with nothing skipped.
        var plan = DeviceBackupCsPlan.Build(back, t);
        Assert.Empty(plan.Skipped);
        var source = Rich(t);
        for (int s = 0; s < t.SlotCount; s++)
        {
            Assert.True(source.Bindings[s].WireEquals(plan.Bindings![s]), $"slot {s}");
            Assert.Equal(source.Names[s], plan.Names![s]);
        }
        Assert.True(source.IrCommands![0].WireEquals(plan.IrCommands![0]));
        Assert.True(source.Groups![0].WireEquals(plan.Groups![0]));
        Assert.True(source.Macros![1].WireEquals(plan.Macros![1]));
        Assert.True(source.DisplayPages![0].WireEquals(plan.DisplayPages![0]));
    }

    [Fact]
    public void InterfacesAndWirelessRoundTripThroughTheFile()
    {
        var doc = new DeviceBackupDocument
        {
            ControlInterfaces = new DeviceBackupControlInterfaces
            {
                Uart = DeviceBackupUartInterface.From(new UartCtrlConfig { Enabled = true, TxPin = 0, RxPin = 1, NotifyEnable = true, Baud = 115200 }),
                I2c = DeviceBackupI2cInterface.From(new I2cCtrlConfig { Enabled = false, SdaPin = 4, SclPin = 5, Address = 0x42 }),
            },
            Wireless = new DeviceBackupWireless
            {
                WifiEnabled = true, Country = "GB", Ssid = "Home",
                Control = new DeviceBackupWifiControl { Udp = true, Port = 5000, TokenSet = true },
                AirPlayEnabled = false,
                Bluetooth = new DeviceBackupBluetooth { Sink = true, Connectable = true },
            },
        };
        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(doc));

        var uart = back.ControlInterfaces!.Uart!.ToConfig(null)!;
        Assert.True(uart.Enabled && uart.NotifyEnable);
        Assert.Equal(115200u, uart.Baud);
        Assert.Equal((byte)0x42, back.ControlInterfaces.I2c!.ToConfig(null)!.Address);
        var w = back.Wireless!;
        Assert.Equal("GB", w.Country);
        Assert.Equal("Home", w.Ssid);
        Assert.Equal(WifiControlConfig.UdpBit, w.Control!.BitsOver(0));
        Assert.Equal(5000, w.Control.Port);
        Assert.False(w.AirPlayEnabled);
        Assert.True(w.Bluetooth!.Sink);
    }

    [Fact]
    public void SectionsLoadWithUnknownAndMissingProperties()
    {
        var json = JsonNode.Parse(DeviceBackupJson.Serialize(new DeviceBackupDocument
        {
            ControlSurfaces = new DeviceBackupControlSurfaces { Slots = new() { new() { Slot = 0, Name = "A" } } },
            Wireless = new DeviceBackupWireless { Country = "US" },
        }))!.AsObject();
        json["controlSurfaces"]!["futureTable"] = new JsonArray(1, 2);
        json["controlSurfaces"]!["slots"]![0]!["futureField"] = "x";
        json["wireless"]!["futureRadio"] = new JsonObject { ["on"] = true };
        json["controlInterfaces"] = new JsonObject { ["can"] = new JsonObject() };

        var back = DeviceBackupJson.Deserialize(json.ToJsonString());
        Assert.Equal("A", back.ControlSurfaces!.Slots!.Single().Name);
        Assert.Null(back.ControlSurfaces.Groups);
        Assert.Equal("US", back.Wireless!.Country);
        Assert.Null(back.Wireless.WifiEnabled);
        Assert.Null(back.ControlInterfaces!.Uart);
    }

    [Fact]
    public void MissingSectionsStayNullAndPlanNothing()
    {
        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(new DeviceBackupDocument
        {
            DeviceSettings = new DeviceBackupDeviceSettings { DeviceName = "Lounge" },
        }));
        Assert.Null(back.ControlSurfaces);
        Assert.Null(back.ControlInterfaces);
        Assert.Null(back.Wireless);

        // A section with no tables leaves every table alone.
        var plan = DeviceBackupCsPlan.Build(new DeviceBackupControlSurfaces(), Target(24));
        Assert.Null(plan.Bindings);
        Assert.Null(plan.Names);
        Assert.Null(plan.IrCommands);
        Assert.Null(plan.Groups);
        Assert.Null(plan.Macros);
        Assert.Null(plan.DisplayPages);
        Assert.Empty(plan.Skipped);
    }

    // ── Control Surfaces onto other firmware ────────────────────────────

    [Fact]
    public void OlderFirmwareKeepsWhatItCanHoldAndNamesTheRest()
    {
        var backup = DeviceBackupCsPlan.Capture(Rich(Target(24)));
        // v8: no aux types (TypeCount 8 stops before Display), no groups or
        // macros, no display; delays are there, brightness limits are not.
        var old = Target(8, typeCount: 7, groups: 0, macros: 0, steps: 0);
        var plan = DeviceBackupCsPlan.Build(backup, old);

        // The plain pots survive, the delay pot with its on delay.
        Assert.Equal(CsType.Pot, plan.Bindings![0].Type);
        Assert.Equal(CsType.Pot, plan.Bindings[1].Type);
        Assert.Equal(15, plan.Bindings[1].OnDelay);
        // The grouped button, the aux output and the button switching it don't.
        Assert.False(plan.Bindings[2].IsConfigured);
        Assert.False(plan.Bindings[5].IsConfigured);
        Assert.False(plan.Bindings[6].IsConfigured);
        // Names stay, even on a slot whose control was skipped.
        Assert.Equal("Mute subs", plan.Names![2]);
        Assert.Equal("Spare", plan.Names[9]);
        Assert.Null(plan.Groups);
        Assert.Null(plan.Macros);
        Assert.Null(plan.DisplayPages);

        Assert.Contains(plan.Skipped, l => l.Contains("control 3 \"Mute subs\"") && l.Contains("groups are not supported"));
        Assert.Contains(plan.Skipped, l => l.Contains("aux output 6 \"Amp\"") && l.Contains("not supported by this firmware"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 7") && l.Contains("(slot 6)"));
        Assert.Contains(plan.Skipped, l => l == "Control Surfaces, target groups (not supported by this firmware)");
        Assert.Contains(plan.Skipped, l => l == "Control Surfaces, macros (not supported by this firmware)");
        Assert.Contains(plan.Skipped, l => l.Contains("display pages"));
        Assert.All(plan.Skipped, l => Assert.DoesNotContain("—", l));
    }

    [Fact]
    public void FieldsAnOlderCapsVersionLacksAreDroppedAndReported()
    {
        var t = Target(24);
        var backup = DeviceBackupCsPlan.Capture(Tables(t, (b, n, ir, g, m, p) =>
        {
            b[0] = new CsBinding
            {
                Type = CsType.LedPwm, Noun = (byte)CsNoun.UserMute, Action = (byte)CsAction.IndEquals, Gpio0 = 3,
                Gpio1 = CsLimits.GpioUnused, Value = 1, BaseBright = 40, OnDelay = 5,
            };
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target(7));

        Assert.Equal(CsType.LedPwm, plan.Bindings![0].Type);
        Assert.Equal(0, plan.Bindings[0].BaseBright);
        Assert.Equal(0, plan.Bindings[0].OnDelay);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("delays"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("brightness"));
    }

    [Fact]
    public void LimitsAreClampedAndTheOverflowReported()
    {
        var t = Target(24);
        var backup = DeviceBackupCsPlan.Capture(Tables(t, (b, n, ir, g, m, p) =>
        {
            for (int s = 0; s < 16; s++) b[s] = Button(s, CsNoun.UserMute, CsAction.Toggle);
            m[0] = new CsMacro { Name = "Long", StepCount = 8 };
            for (int s = 0; s < 8; s++) m[0].Steps[s] = new CsMacroStep { Noun = (byte)CsNoun.UserMute, Action = (byte)CsAction.Toggle };
            m[7] = new CsMacro { Name = "Last", StepCount = 1 };
            m[7].Steps[0] = new CsMacroStep { Noun = (byte)CsNoun.UserMute, Action = (byte)CsAction.Toggle };
            g[6] = new CsGroup { Kind = CsTarget.OutputCh, MemberMask = 0b11, Name = "Pair" };
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target(24, slots: 12, groups: 4, macros: 4, steps: 6));

        Assert.Equal(12, plan.Bindings!.Length);
        Assert.All(plan.Bindings, b => Assert.True(b.IsConfigured));
        Assert.Equal(4, plan.Skipped.Count(l => l.Contains("this firmware has 12 control slots")));
        Assert.Equal(6, plan.Macros![0].StepCount);
        Assert.Equal(2, plan.Skipped.Count(l => l.Contains("macro 1 \"Long\"") && l.Contains("6 steps a macro")));
        Assert.Contains(plan.Skipped, l => l.Contains("macro 8 \"Last\"") && l.Contains("holds 4 macros"));
        Assert.Contains(plan.Skipped, l => l.Contains("group 7 \"Pair\"") && l.Contains("holds 4 groups"));
    }

    [Fact]
    public void ChannelsTheTargetLacksAreLeftOut()
    {
        var t = Target(24, outputs: 8);
        var backup = DeviceBackupCsPlan.Capture(Tables(t, (b, n, ir, g, m, p) =>
        {
            b[0] = Pot(26, CsNoun.OutputGain, target: 6);
            b[1] = Pot(27, CsNoun.OutputGain, target: 1);
            g[0] = new CsGroup { Kind = CsTarget.OutputCh, MemberMask = 0b1100_0011, Name = "Mixed" };
            g[1] = new CsGroup { Kind = CsTarget.OutputCh, MemberMask = 0b1100_0000, Name = "Far" };
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target(24, outputs: 4));

        Assert.False(plan.Bindings![0].IsConfigured);
        Assert.True(plan.Bindings[1].IsConfigured);
        Assert.Equal(0b0011u, plan.Groups![0].MemberMask);
        Assert.False(plan.Groups[1].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("channel 7 is not on this device"));
        Assert.Contains(plan.Skipped, l => l.Contains("group 1 \"Mixed\"") && l.Contains("channels 7, 8"));
        Assert.Contains(plan.Skipped, l => l.Contains("group 2 \"Far\"") && l.Contains("none of its channels"));
    }

    [Fact]
    public void ADelayInEightEightMsRestoresOntoTheLogUnit()
    {
        var backup = DeviceBackupCsPlan.Capture(Tables(Target(19), (b, n, ir, g, m, p) =>
        {
            b[0] = Button(4, CsNoun.OutputDelay, CsAction.Inc, target: 0);
            b[0].Step = CsWire.EncodeValue(0.5, CsUnit.Ms);
            b[1] = Button(5, CsNoun.OutputDelay, CsAction.Set, target: 0, value: CsWire.EncodeValue(20.4, CsUnit.Ms));
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target(20, delayUnit: CsUnit.MsLog));

        Assert.True(plan.Bindings![0].IsConfigured);
        Assert.Equal(0, plan.Bindings[0].Step);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("step size"));
        Assert.Equal((short)20, plan.Bindings[1].Value);
    }

    [Fact]
    public void AUnitChangeOrAMissingNounSkipsTheControl()
    {
        var backup = DeviceBackupCsPlan.Capture(Tables(Target(24), (b, n, ir, g, m, p) =>
        {
            b[0] = Pot(26, CsNoun.OutputDelay);
            b[1] = Button(4, CsNoun.InputSource, CsAction.Set, value: 2);
        }));
        var other = Target(24, delayUnit: CsUnit.Percent);
        // This target offers two input sources.
        ((CsNounDesc)other.Nouns[(int)CsNoun.InputSource]!).EnumCount = 2;
        var plan = DeviceBackupCsPlan.Build(backup, other);

        Assert.False(plan.Bindings![0].IsConfigured);
        Assert.False(plan.Bindings[1].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("different unit"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 2") && l.Contains("not offered"));

        var noNoun = DeviceBackupCsPlan.Build(backup, Target(24, nounCount: 40));
        Assert.Contains(noNoun.Skipped, l => l.Contains("control 1") && l.Contains("not available on this firmware"));
    }

    [Fact]
    public void AuxControlsNeedTheirAuxOutputRestored()
    {
        var t = Target(24);
        var backup = DeviceBackupCsPlan.Capture(Tables(t, (b, n, ir, g, m, p) =>
        {
            b[3] = Button(11, CsNoun.Aux, CsAction.Toggle, target: 9);   // slot 10 is restored below
            b[4] = Button(12, CsNoun.AuxLevel, CsAction.Inc, target: 9); // needs a dimmable one
            b[9] = new CsBinding { Type = CsType.AuxOut, Gpio0 = 20, Gpio1 = CsLimits.GpioUnused };
        }));
        var plan = DeviceBackupCsPlan.Build(backup, t);

        Assert.True(plan.Bindings![3].IsConfigured);
        Assert.False(plan.Bindings[4].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("control 5") && l.Contains("slot 10"));

        // Aux outputs go first, then the other containers, then the rest.
        var order = DeviceBackupCsPlan.BindingWriteOrder(plan.Bindings);
        Assert.Equal(9, order[0]);
    }

    [Fact]
    public void OnlySlotsThatChangeAreClearedFirst()
    {
        var keep = Pot(26, CsNoun.MasterVolume);
        var current = new[] { keep, Pot(27, CsNoun.MasterVolume), CsBinding.Cleared(), Pot(28, CsNoun.MasterVolume) };
        var planned = new[] { keep, Pot(28, CsNoun.MasterVolume), Pot(27, CsNoun.MasterVolume), CsBinding.Cleared() };
        Assert.Equal(new[] { 1, 3 }, DeviceBackupCsPlan.SlotsToClear(current, planned));
    }

    [Fact]
    public void DisplayCfgFieldsNewerThanTheTargetAreLeftOut()
    {
        var backup = new DeviceBackupControlSurfaces
        {
            Display = new DeviceBackupCsDisplay
            {
                Mode = 1, HomePage = 2, DwellSeconds = 5, LabelAlign = 1, ScrollStepMs = 300, Pages = new(),
            },
        };
        var v10 = DeviceBackupCsPlan.Build(backup, Target(10));
        Assert.Equal(CsDisplayAlign.Left, v10.DisplayCfg!.LabelAlign);
        Assert.Equal(0, v10.DisplayCfg.ScrollStep);
        Assert.Equal(50, v10.DisplayCfg.Dwell);
        Assert.Contains(v10.Skipped, l => l.Contains("alignment"));
        Assert.Contains(v10.Skipped, l => l.Contains("scroll speed"));

        var v24 = DeviceBackupCsPlan.Build(backup, Target(24));
        Assert.Equal(CsDisplayAlign.Centre, v24.DisplayCfg!.LabelAlign);
        Assert.Equal(30, v24.DisplayCfg.ScrollStep);
        Assert.Empty(v24.Skipped);
    }

    [Fact]
    public void ReadBackMatchingThePlanReportsNothingAndEachDifferenceByName()
    {
        var t = Target(24);
        var plan = DeviceBackupCsPlan.Build(DeviceBackupCsPlan.Capture(Rich(t)), t);
        Assert.Empty(DeviceBackupCsPlan.Mismatches(plan, Rich(t)));

        var after = Tables(t, (b, n, ir, g, m, p) =>
        {
            var rich = Rich(t);
            for (int s = 0; s < b.Length; s++) { b[s] = rich.Bindings[s]; n[s] = rich.Names[s]; }
            for (int i = 0; i < ir.Length; i++) ir[i] = rich.IrCommands![i];
            for (int x = 0; x < g.Length; x++) g[x] = rich.Groups![x];
            for (int x = 0; x < m.Length; x++) m[x] = rich.Macros![x];
            for (int x = 0; x < p.Length; x++) p[x] = rich.DisplayPages![x];
            b[0] = CsBinding.Cleared();     // the device dropped a control
            n[2] = "Mute all";              // and holds another name
            g[0] = CsGroup.Cleared();       // and lost a group
        });
        var differ = DeviceBackupCsPlan.Mismatches(plan, after);
        Assert.Equal(3, differ.Count);
        Assert.Contains(differ, d => d == plan.SlotLabels[0]);
        Assert.Contains(differ, d => d.StartsWith("the name of "));
        Assert.Contains(differ, d => d.StartsWith("group 1 \"Subs\""));
    }

    [Fact]
    public void ALongNameIsPlannedAsTheDeviceWillHoldIt()
    {
        var t = Target(24);
        var cs = new DeviceBackupControlSurfaces { Slots = new() { new() { Slot = 0, Name = new string('x', 40) } } };
        Assert.Equal(31, DeviceBackupCsPlan.Build(cs, t).Names![0].Length);
    }

    [Fact]
    public void ADisplaySettingTheFileLeavesOutKeepsTheDevicesValue()
    {
        var t = Target(24);
        var current = new CsDisplayCfg { Mode = CsDisplayMode.CycleAll, Brightness = 40, Dwell = 30 };
        var withCurrent = new CsTargetInfo { Caps = t.Caps, Nouns = t.Nouns, DisplayMaxPages = 16, CurrentDisplayCfg = current };
        var cs = new DeviceBackupControlSurfaces { Display = new DeviceBackupCsDisplay { Brightness = 200 } };

        var cfg = DeviceBackupCsPlan.Build(cs, withCurrent).DisplayCfg!;
        Assert.Equal((byte)200, cfg.Brightness);
        Assert.Equal(CsDisplayMode.CycleAll, cfg.Mode);
        Assert.Equal(current.Dwell, cfg.Dwell);
        Assert.Equal((byte)40, current.Brightness);   // the device's own copy is not changed
    }

    [Fact]
    public void LeavingATableAloneIsToldApart()
    {
        var t = Target(24);
        var full = DeviceBackupCsPlan.Build(DeviceBackupCsPlan.Capture(Rich(t)), t);
        Assert.False(DeviceBackupCsPlan.LeavesTablesAlone(full, t));

        // A backup from firmware without groups, macros or a display.
        var older = new DeviceBackupControlSurfaces { Slots = new() { new() { Slot = 0, Name = "A" } } };
        Assert.True(DeviceBackupCsPlan.LeavesTablesAlone(DeviceBackupCsPlan.Build(older, t), t));
    }

    // ── Control interfaces ──────────────────────────────────────────────

    [Theory]
    [InlineData(false, true, true, true, DeviceBackupControlInterfacePlan.Decision.None)]
    [InlineData(true, false, true, true, DeviceBackupControlInterfacePlan.Decision.None)]
    [InlineData(true, true, true, true, DeviceBackupControlInterfacePlan.Decision.Write)]
    [InlineData(true, true, false, true, DeviceBackupControlInterfacePlan.Decision.Skip)]
    [InlineData(true, false, false, true, DeviceBackupControlInterfacePlan.Decision.Skip)]
    [InlineData(true, true, true, false, DeviceBackupControlInterfacePlan.Decision.Skip)]
    public void ControlInterfaceWritesOnlyWhatDiffersAndCanBeSent(bool backedUp, bool differs, bool supported, bool canWrite,
        DeviceBackupControlInterfacePlan.Decision expected)
    {
        Assert.Equal(expected, DeviceBackupControlInterfacePlan.Decide(backedUp, differs, supported, canWrite).Decision);
    }

    [Fact]
    public void AHandEditedInterfaceRecordIsRejected()
    {
        var uart = new UartCtrlConfig { Enabled = true, TxPin = 0, RxPin = 1, Baud = 115200 };
        Assert.Null(new DeviceBackupUartInterface { TxPin = 300 }.ToConfig(uart));
        Assert.Null(new DeviceBackupUartInterface { Baud = -1 }.ToConfig(uart));
        Assert.Null(new DeviceBackupI2cInterface { Address = 999 }.ToConfig(new I2cCtrlConfig()));
    }

    [Theory]
    [InlineData(DeviceBackupLink.Hub, "DSPi Link hub")]
    [InlineData(DeviceBackupLink.Wifi, "USB only")]
    public void InterfacesAreNotWrittenThroughAHubOrOverWifi(DeviceBackupLink link, string reason)
    {
        // The firmware takes UART/I2C config SETs from its own USB port only.
        var (decision, why) = DeviceBackupControlInterfacePlan.Decide(true, true, true, canWrite: true, link);
        Assert.Equal(DeviceBackupControlInterfacePlan.Decision.Skip, decision);
        Assert.Contains(reason, why);
        Assert.Contains("restore over USB", why);
        Assert.Equal(DeviceBackupControlInterfacePlan.Decision.Write,
            DeviceBackupControlInterfacePlan.Decide(true, true, true, true, DeviceBackupLink.Usb).Decision);
    }

    [Fact]
    public void AnInterfaceFieldTheFileLeavesOutKeepsTheDevicesValue()
    {
        var current = new UartCtrlConfig { Enabled = false, TxPin = 4, RxPin = 5, NotifyEnable = true, Baud = 9600 };
        var want = new DeviceBackupUartInterface { Enabled = true, Baud = 115200 }.ToConfig(current)!;
        Assert.True(want.Enabled);
        Assert.Equal(115200u, want.Baud);
        Assert.Equal((byte)4, want.TxPin);
        Assert.Equal((byte)5, want.RxPin);
        Assert.True(want.NotifyEnable);

        // Nothing to fill the gaps from: not written.
        Assert.Null(new DeviceBackupUartInterface { Enabled = true }.ToConfig(null));
        Assert.Null(new DeviceBackupI2cInterface { Address = 0x20 }.ToConfig(null));
        Assert.Equal((byte)0x20, new DeviceBackupI2cInterface { Address = 0x20 }
            .ToConfig(new I2cCtrlConfig { SdaPin = 2, SclPin = 3 })!.Address);
    }

    // ── Wireless ────────────────────────────────────────────────────────

    private static DeviceBackupWirelessTarget Radio(string? country = "US", bool join = false, bool token = true) => new()
    {
        RadioPresent = true,
        WifiSupported = true,
        WifiEnabled = join,
        Country = country,
        Control = new WifiControlConfig(0, (byte)(token ? 0x01 : 0), 0, WifiControlConfig.DefaultPort),
        AirPlaySupported = true,
        AirPlayEnabled = false,
        BluetoothSupported = true,
        Bluetooth = new BluetoothConfig(),
        AutoSwitchSupported = true,
    };

    private static DeviceBackupWireless Everything() => new()
    {
        WifiEnabled = true, Country = "GB", Ssid = "Home",
        Control = new DeviceBackupWifiControl { Udp = true, Port = 5000 },
        AirPlayEnabled = true,
        Bluetooth = new DeviceBackupBluetooth { Sink = true, Connectable = true },
    };

    [Fact]
    public void OverUsbEveryDifferingSettingIsWrittenCountryLast()
    {
        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(Everything(), Radio(), DeviceBackupLink.Usb, skipped);

        Assert.Empty(skipped);
        Assert.Equal(new[]
        {
            DeviceBackupWirelessWriteKind.Bluetooth, DeviceBackupWirelessWriteKind.AirPlay,
            DeviceBackupWirelessWriteKind.WifiEnabled, DeviceBackupWirelessWriteKind.Control,
            DeviceBackupWirelessWriteKind.Country,
        }, writes.Select(w => w.Kind));
        Assert.Equal("GB", writes[^1].Country);
        Assert.Equal((ushort)5000, writes.Single(w => w.Kind == DeviceBackupWirelessWriteKind.Control).Port);
    }

    [Theory]
    [InlineData(DeviceBackupLink.Wifi)]
    [InlineData(DeviceBackupLink.Hub)]
    public void OverTheNetworkNothingIsWrittenAndEachChangeIsNamed(DeviceBackupLink link)
    {
        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(Everything(), Radio(), link, skipped);

        Assert.Empty(writes);
        Assert.Contains(skipped, l => l.StartsWith("Wi-Fi \"Join This Network\" on ("));
        Assert.Contains(skipped, l => l.StartsWith("Wi-Fi country GB ("));
        Assert.Contains(skipped, l => l.StartsWith("Wi-Fi control settings ("));
        Assert.Contains(skipped, l => l.StartsWith("Bluetooth settings ("));
        Assert.Contains(skipped, l => l.StartsWith("AirPlay on ("));
        Assert.All(skipped, l => Assert.Contains("restore over USB", l));
    }

    [Fact]
    public void SettingsThatAlreadyMatchAreNotWrittenOrReported()
    {
        var same = new DeviceBackupWireless { WifiEnabled = true, Country = "us", AirPlayEnabled = false };
        foreach (var link in new[] { DeviceBackupLink.Usb, DeviceBackupLink.Wifi })
        {
            var skipped = new List<string>();
            Assert.Empty(DeviceBackupWirelessPlan.Build(same, Radio(country: "US", join: true), link, skipped));
            Assert.Empty(skipped);
        }
    }

    [Fact]
    public void ControlIsNotSwitchedOnWithoutAToken()
    {
        var skipped = new List<string>();
        var backup = new DeviceBackupWireless { Control = new DeviceBackupWifiControl { Udp = true, Ble = true } };
        var writes = DeviceBackupWirelessPlan.Build(backup, Radio(token: false), DeviceBackupLink.Usb, skipped);

        Assert.Equal(WifiControlConfig.BleBit, writes.Single().ControlBits);
        Assert.Contains(skipped, l => l.Contains("no access token"));
    }

    [Fact]
    public void ABoardWithoutARadioSaysSoOnceOrNotAtAll()
    {
        var none = new DeviceBackupWirelessTarget { RadioPresent = false };
        var skipped = new List<string>();
        Assert.Empty(DeviceBackupWirelessPlan.Build(Everything(), none, DeviceBackupLink.Usb, skipped));
        Assert.Single(skipped);

        skipped.Clear();
        var off = new DeviceBackupWireless { WifiEnabled = false, AirPlayEnabled = false };
        Assert.Empty(DeviceBackupWirelessPlan.Build(off, none, DeviceBackupLink.Usb, skipped));
        Assert.Empty(skipped);
    }

    [Fact]
    public void AutoSwitchIsDroppedWhereTheFirmwareLacksIt()
    {
        var skipped = new List<string>();
        var backup = new DeviceBackupWireless { Bluetooth = new DeviceBackupBluetooth { Sink = true, AutoSwitch = true } };
        var writes = DeviceBackupWirelessPlan.Build(backup, Radio() with { AutoSwitchSupported = false }, DeviceBackupLink.Usb, skipped);

        Assert.False(writes.Single().Bluetooth!.AutoSwitch);
        Assert.True(writes.Single().Bluetooth!.Sink);
        Assert.Contains(skipped, l => l.Contains("auto switch"));
    }

    [Fact]
    public void TheInputsPartWritesOnlyBluetoothAndAirPlayAndTheNetworkPartTheRest()
    {
        var skipped = new List<string>();
        var inputs = DeviceBackupWirelessPlan.Build(Everything(), Radio(), DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Inputs);
        Assert.Equal(new[] { DeviceBackupWirelessWriteKind.Bluetooth, DeviceBackupWirelessWriteKind.AirPlay }, inputs.Select(w => w.Kind));

        var network = DeviceBackupWirelessPlan.Build(Everything(), Radio(), DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Network);
        Assert.Equal(new[]
        {
            DeviceBackupWirelessWriteKind.WifiEnabled, DeviceBackupWirelessWriteKind.Control, DeviceBackupWirelessWriteKind.Country,
        }, network.Select(w => w.Kind));
        Assert.Empty(skipped);

        // A board without a radio is reported by the first part only.
        var none = new DeviceBackupWirelessTarget { RadioPresent = false };
        DeviceBackupWirelessPlan.Build(Everything(), none, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Inputs);
        DeviceBackupWirelessPlan.Build(Everything(), none, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Network);
        Assert.Single(skipped);
    }

    [Fact]
    public void ARadioSettingTheFileLeavesOutKeepsTheDevicesValue()
    {
        var target = Radio() with
        {
            Bluetooth = new BluetoothConfig { Sink = false, Discoverable = true, Connectable = true },
            Control = new WifiControlConfig(WifiControlConfig.BleBit, 0x01, 6000, 6000),
        };
        var backup = new DeviceBackupWireless
        {
            Bluetooth = new DeviceBackupBluetooth { Sink = true },
            Control = new DeviceBackupWifiControl { Udp = true },
        };
        var writes = DeviceBackupWirelessPlan.Build(backup, target, DeviceBackupLink.Usb, new List<string>());

        var bt = writes.Single(w => w.Kind == DeviceBackupWirelessWriteKind.Bluetooth).Bluetooth!;
        Assert.True(bt.Sink && bt.Discoverable && bt.Connectable);
        var control = writes.Single(w => w.Kind == DeviceBackupWirelessWriteKind.Control);
        Assert.Equal((byte)(WifiControlConfig.UdpBit | WifiControlConfig.BleBit), control.ControlBits);
        Assert.Equal((ushort)6000, control.Port);

        // Partial Bluetooth and nothing read from the device: left alone, and said.
        var skipped = new List<string>();
        var btOnly = new DeviceBackupWireless { Bluetooth = new DeviceBackupBluetooth { Sink = true } };
        Assert.Empty(DeviceBackupWirelessPlan.Build(btOnly, Radio() with { Bluetooth = null }, DeviceBackupLink.Usb, skipped));
        Assert.Contains(skipped, l => l.StartsWith("Bluetooth settings ("));
    }

    [Fact]
    public void WifiControlComparesWithAQueuedWriteWhileOneWaits()
    {
        // Stored: off. Queued: UDP on. The device will hold UDP on, as the backup has it.
        var reply = new byte[] { 0x00, 0x01 | 0x02, 0, 0, 0, 0, WifiControlConfig.UdpBit, 0 };
        var queued = WifiControlConfig.FromReply(reply)!;
        Assert.Equal(WifiControlConfig.UdpBit, queued.BitsToHold);

        var backup = new DeviceBackupWireless { Control = new DeviceBackupWifiControl { Udp = true, Port = 0 } };
        Assert.Empty(DeviceBackupWirelessPlan.Build(backup, Radio() with { Control = queued }, DeviceBackupLink.Usb, new List<string>()));
    }

    [Fact]
    public void TheSecretsNoteNamesTheNetworkAndNoDashes()
    {
        Assert.Contains("\"Home\"", DeviceBackupWirelessPlan.SecretsNote("Home"));
        Assert.DoesNotContain("—", DeviceBackupWirelessPlan.SecretsNote(null));
        Assert.Equal("GB", DeviceBackupWirelessPlan.ValidCountry(" gb "));
        Assert.Null(DeviceBackupWirelessPlan.ValidCountry("G1"));
    }
}
