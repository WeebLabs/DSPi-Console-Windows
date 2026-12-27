using System.Text.Json.Nodes;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// The backup's Control Surfaces, control interface and wireless sections:
/// the file, and the restore decisions that need no device. Restoring onto
/// another board or firmware rests on these: what the target can't hold must be left out
/// and named, never sent.
/// </summary>
public class DeviceBackupSectionsTests
{
    private const ushort AllActions = 0x0FFF;

    private static ushort Bits(params CsAction[] actions) =>
        (ushort)actions.Aggregate(0, (m, a) => m | (1 << (int)a));

    /// <summary>A target with every type up to <paramref name="typeCount"/>
    /// taking every action, and a handful of nouns. An RP2040 by its channels
    /// unless told otherwise.</summary>
    private static CsTargetInfo Target(int capsVersion = 28, int typeCount = 11, int slots = 16,
        int macros = 8, int steps = 8, int irCount = 16, CsUnit delayUnit = CsUnit.MsLog, int inputs = 2, int outputs = 4,
        int nounCount = 80)
    {
        var nouns = new CsNounDesc?[nounCount];
        void Noun(CsNoun n, CsKind kind, CsUnit unit, ushort actions, CsTarget target = CsTarget.None, int count = 0,
            byte enumCount = 0)
        {
            if ((int)n < nounCount)
                nouns[(int)n] = new CsNounDesc
                {
                    Kind = kind, Unit = unit, Actions = actions, TargetKind = target, TargetCount = (byte)count,
                    EnumCount = enumCount, MinQ = -32000, MaxQ = 32000,
                };
        }
        int channels = inputs + outputs;
        Noun(CsNoun.MasterVolume, CsKind.Continuous, CsUnit.Db,
            Bits(CsAction.Adjust, CsAction.Step, CsAction.Inc, CsAction.Dec, CsAction.Set, CsAction.IndAbove, CsAction.IndLevel));
        Noun(CsNoun.UserMute, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.Follow, CsAction.IndEquals, CsAction.Momentary));
        Noun(CsNoun.InputSource, CsKind.Enum, CsUnit.None, Bits(CsAction.Step, CsAction.Set, CsAction.IndEquals), enumCount: 3);
        Noun(CsNoun.Preamp, CsKind.Continuous, CsUnit.Db, Bits(CsAction.Adjust), CsTarget.InputCh, inputs);
        Noun(CsNoun.OutputGain, CsKind.Continuous, CsUnit.Db, Bits(CsAction.Adjust, CsAction.Inc, CsAction.Dec, CsAction.Set),
            CsTarget.OutputCh, outputs);
        Noun(CsNoun.OutputMute, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.IndEquals), CsTarget.OutputCh, outputs);
        Noun(CsNoun.FilterFreq, CsKind.Continuous, CsUnit.Hz, Bits(CsAction.Adjust), CsTarget.DspBand, channels);
        Noun(CsNoun.Level, CsKind.Continuous, CsUnit.Db, Bits(CsAction.IndAbove, CsAction.IndLevel), CsTarget.DspCh, channels);
        Noun(CsNoun.OutputDelay, CsKind.Continuous, delayUnit, Bits(CsAction.Adjust, CsAction.Inc, CsAction.Set),
            CsTarget.OutputCh, outputs);
        Noun(CsNoun.Aux, CsKind.Bool, CsUnit.None, Bits(CsAction.Toggle, CsAction.IndEquals), CsTarget.Aux, 16);
        Noun(CsNoun.AuxLevel, CsKind.Continuous, CsUnit.Percent, Bits(CsAction.Adjust, CsAction.Inc), CsTarget.Aux, 16);

        var types = Enumerable.Range(0, typeCount).Select(_ => new CsTypeDesc(AllActions, 1, CsPinClass.Any)).ToArray();
        var caps = new CsCapsHeader
        {
            CapsVersion = (byte)capsVersion, MaxBindings = (byte)slots, TypeCount = (byte)typeCount,
            NounCount = (byte)nounCount, Types = types, MaxIrCommands = (byte)irCount,
            MaxMacros = (byte)macros, MaxMacroSteps = (byte)steps,
        };
        return new CsTargetInfo { Caps = caps, Nouns = nouns, Layout = new CsChannelLayout(inputs, outputs), PageCount = 16 };
    }

    /// <summary>The larger board: eight inputs and eight outputs.</summary>
    private static CsTargetInfo Rp2350() => Target(inputs: 8, outputs: 8);

    /// <summary>One table of each kind to fill, sized for a target.</summary>
    private sealed class Config
    {
        public required CsBinding[] Bindings;
        public required string[] Names;
        public required IrCommand[] Ir;
        public required CsMacro[] Macros;
        public required CsAutoTrigger[] Triggers;
        public required CsDisplayPage[] Pages;
        public readonly bool[] AuxOn = new bool[CsLimits.MaxBindings];
        public readonly ushort[] AuxLevel = new ushort[CsLimits.MaxBindings];
    }

    private static CsDeviceTables Tables(CsTargetInfo t, Action<Config> fill)
    {
        var c = new Config
        {
            Bindings = Enumerable.Range(0, t.SlotCount).Select(_ => CsBinding.Cleared()).ToArray(),
            Names = Enumerable.Repeat("", t.SlotCount).ToArray(),
            Ir = Enumerable.Range(0, t.IrCount).Select(_ => new IrCommand()).ToArray(),
            Macros = Enumerable.Range(0, t.MacroCount).Select(_ => new CsMacro()).ToArray(),
            Triggers = Enumerable.Range(0, t.MacroCount).Select(_ => new CsAutoTrigger()).ToArray(),
            Pages = Enumerable.Range(0, t.PageCount).Select(_ => new CsDisplayPage()).ToArray(),
        };
        fill(c);
        return new CsDeviceTables
        {
            Caps = t.Caps, Nouns = t.Nouns, InputCount = t.Layout.InputCount, OutputCount = t.Layout.OutputCount,
            Bindings = c.Bindings, Names = c.Names, IrCommands = t.IrSupported ? c.Ir : null,
            Macros = t.Caps.HasMacros ? c.Macros : null,
            Triggers = t.Caps.HasAutomations ? c.Triggers : null,
            Armed = t.Caps.HasAutomations ? true : null,
            DisplayCfg = t.DisplaySupported ? new CsDisplayCfg() : null,
            DisplayPages = t.DisplaySupported ? c.Pages : null,
            Aux = t.Caps.HasAux ? (c.AuxOn, c.AuxLevel) : null,
        };
    }

    private static CsBinding Pot(int pin, CsNoun noun, int targets = 0, short value = 0) => new()
    {
        Type = CsType.Pot, Noun = (byte)noun, Action = (byte)CsAction.Adjust, Gpio0 = (byte)pin,
        Gpio1 = CsLimits.GpioUnused, Targets = (ushort)targets, Value = value,
    };

    private static CsBinding Button(int pin, CsNoun noun, CsAction action, int targets = 0, short value = 0) => new()
    {
        Type = CsType.Button, Noun = (byte)noun, Action = (byte)action, Gpio0 = (byte)pin,
        Gpio1 = CsLimits.GpioUnused, Targets = (ushort)targets, Value = value,
    };

    /// <summary>A rich config: a volume pot, a delay pot on one output, a gain pot
    /// that matches two, an aux output left on and a button switching it, a remote
    /// button, a macro with a trigger, and two pages.</summary>
    private static CsDeviceTables Rich(CsTargetInfo t) => Tables(t, c =>
    {
        c.Bindings[0] = Pot(26, CsNoun.MasterVolume);
        c.Names[0] = "Volume";
        c.Bindings[1] = Pot(27, CsNoun.OutputDelay, targets: 0b0010, value: 12);
        c.Bindings[1].OnDelay = 15;
        c.Bindings[2] = Pot(28, CsNoun.OutputGain, targets: 0b1100);
        c.Bindings[2].Flags = CsFlags.MatchAbs;
        c.Names[2] = "Subs";
        c.Bindings[5] = new CsBinding
        {
            Type = CsType.AuxPwm, Gpio0 = 10, Gpio1 = CsLimits.GpioUnused, Value = 25 * 256,
            Extras = (byte)CsAuxExtras.BootSaved, BaseBright = 50,
        };
        c.Names[5] = "Amp";
        c.AuxOn[5] = true;
        c.AuxLevel[5] = 40 * 256;
        c.Bindings[6] = Button(11, CsNoun.Aux, CsAction.Toggle, targets: 1 << 5);
        c.Names[9] = "Spare";
        c.Ir[0] = new IrCommand
        {
            Proto = CsIrProto.Nec, Code = 0x00FF10EF, Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Inc,
            Step = 2 * 256,
        };
        c.Macros[1] = new CsMacro { Name = "Movie", StepCount = 2 };
        c.Macros[1].Steps[0] = new CsMacroStep { Noun = (byte)CsNoun.InputSource, Action = (byte)CsAction.Set, Value = 2 };
        c.Macros[1].Steps[1] = new CsMacroStep
        {
            Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Set, Value = CsWire.EncodeValue(-20, CsUnit.Db),
            PreDelay = 50,
        };
        c.Triggers[1] = new CsAutoTrigger { Flags = CsAutoFlags.Enabled | CsAutoFlags.FireAtBoot, HoldOff = 150, Release = 500 };
        c.Triggers[1].Events[0] = new CsAutoTerm
        {
            Noun = (byte)CsNoun.OutputMute, Op = CsAutoOp.Eq, Targets = 0b0011, Value = 1, Flags = CsFlags.RequireAll,
        };
        c.Triggers[1].Conditions[0] = new CsAutoTerm { Noun = (byte)CsNoun.InputSource, Op = CsAutoOp.Ne, Value = 1 };
        c.Pages[0] = new CsDisplayPage { Noun = (byte)CsNoun.MasterVolume, Flags = CsDisplayPageFlags.Active | CsDisplayPageFlags.Bar };
        c.Pages[1] = new CsDisplayPage
        {
            Noun = (byte)CsNoun.OutputGain, Targets = 0b1100, Label = "Sub Trim", Flags = CsDisplayPageFlags.Active,
        };
    });

    // ── File ────────────────────────────────────────────────────────────

    private static DeviceBackupControlSurfaces ThroughTheFile(DeviceBackupControlSurfaces cs) =>
        DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(new DeviceBackupDocument { ControlSurfaces = cs })).ControlSurfaces!;

    [Fact]
    public void ControlSurfacesRoundTripThroughTheFile()
    {
        var t = Target();
        var back = ThroughTheFile(DeviceBackupCsPlan.Capture(Rich(t)));

        Assert.Equal(28, back.CapsVersion);
        Assert.Equal(2, back.InputChannels);
        Assert.True(back.AutomaticRuns);
        Assert.Null(back.Groups);
        Assert.Equal(new[] { 0, 1, 2, 5, 6, 9 }, back.Slots!.Select(s => s.Slot));
        var delay = back.Slots!.Single(s => s.Slot == 1).Control!;
        Assert.Equal((int)CsUnit.MsLog, delay.Unit);
        Assert.Equal(12, delay.Value, 3);
        Assert.Equal(1.5, delay.OnDelaySeconds, 3);
        Assert.Equal(new[] { 1 }, delay.Channels);
        Assert.Null(delay.Target);
        Assert.Null(delay.Pin2);
        Assert.Null(back.Slots!.Single(s => s.Slot == 0).Control!.Channels);
        Assert.Equal(new[] { 2, 3 }, back.Slots!.Single(s => s.Slot == 2).Control!.Channels);
        Assert.Null(back.Slots!.Single(s => s.Slot == 9).Control);
        var aux = back.Slots!.Single(s => s.Slot == 5).Control!;
        Assert.Equal(25, aux.Value, 3);
        Assert.Equal((int)CsUnit.Percent, aux.Unit);
        Assert.True(aux.AuxOn);
        Assert.Equal(40, aux.AuxLevel!.Value, 3);
        Assert.Equal(2, back.IrCommands!.Single().Step);
        Assert.Equal(0x00FF10EFu, back.IrCommands!.Single().Code);
        var macro = back.Macros!.Single();
        Assert.Equal(0.5, macro.Steps![1].DelaySeconds, 3);
        Assert.Equal(1.5, macro.Trigger!.HoldOffSeconds, 3);
        Assert.Equal(5, macro.Trigger.ReleaseSeconds, 3);
        Assert.Equal(new[] { 0, 1 }, macro.Trigger.Events!.Single().Channels);
        Assert.True(macro.Trigger.Events!.Single().RequireAll);
        Assert.True(back.Display!.Pages![0].Bar);
        Assert.Equal("Sub Trim", back.Display.Pages[1].Label);

        // And back onto the same firmware, unchanged and with nothing skipped.
        var plan = DeviceBackupCsPlan.Build(back, t);
        Assert.Empty(plan.Skipped);
        Assert.Empty(DeviceBackupCsPlan.Mismatches(plan, Rich(t)));
        Assert.True(plan.Armed);
        Assert.Equal((true, (ushort)(40 * 256)), Assert.Single(plan.AuxStates).Value);
    }

    /// <summary>A record the device holds with no channels is kept as such, and
    /// said to be left out: the device takes no such record.</summary>
    [Fact]
    public void ARecordWithoutChannelsIsNotRestored()
    {
        var t = Target();
        var back = ThroughTheFile(DeviceBackupCsPlan.Capture(Tables(t, c => c.Bindings[0] = Pot(26, CsNoun.OutputGain))));
        Assert.Empty(back.Slots!.Single().Control!.Channels!);
        var plan = DeviceBackupCsPlan.Build(back, t);
        Assert.False(plan.Bindings![0].IsConfigured);
        Assert.Contains("no channels selected", plan.Skipped.Single());
    }

    // ── Version 1 files ─────────────────────────────────────────────────

    private static DeviceBackupCsSlot Old(int slot, CsType type, CsNoun noun, CsAction action, int target, int flags = 0,
        int index = 0, CsUnit unit = CsUnit.None) => new()
    {
        Slot = slot,
        Control = new()
        {
            Type = (int)type, Pin = slot, Noun = (int)noun, Action = (int)action, Target = target, Flags = flags, Index = index,
            Unit = (int)unit,
        },
    };

    /// <summary>As a version 1 file has it: one target a record, or a group by index
    /// (flag 0x20).</summary>
    private static DeviceBackupControlSurfaces Version1() => ThroughTheFile(new DeviceBackupControlSurfaces
    {
        CapsVersion = 24,
        Slots = new()
        {
            Old(0, CsType.Pot, CsNoun.OutputGain, CsAction.Adjust, 2, unit: CsUnit.Db),
            Old(1, CsType.Led, CsNoun.OutputMute, CsAction.IndEquals, 1, flags: 0xA0),
            Old(2, CsType.Pot, CsNoun.OutputGain, CsAction.Adjust, 0, flags: 0x60, unit: CsUnit.Db),
            Old(3, CsType.Pot, CsNoun.FilterFreq, CsAction.Adjust, 3, flags: 0x20, index: 20, unit: CsUnit.Hz),
            Old(4, CsType.Button, CsNoun.OutputMute, CsAction.Toggle, 6, flags: 0x20),
            Old(5, CsType.LedPwm, CsNoun.Level, CsAction.IndLevel, 9, unit: CsUnit.Db),
            new()
            {
                Slot = 6,
                Control = new() { Type = (int)CsType.AuxOut, Pin = 6, Extras = (int)(CsAuxExtras.BootOn | CsAuxExtras.BootSaved) },
            },
            Old(7, CsType.Button, CsNoun.Aux, CsAction.Toggle, 6),
        },
        Groups = new()
        {
            new() { Slot = 0, Kind = (int)CsTarget.OutputCh, Channels = new() { 2, 3 }, Name = "Subs" },
            new() { Slot = 1, Kind = (int)CsTarget.OutputCh, Channels = new() { 1 }, Name = "One" },
            new() { Slot = 3, Kind = (int)CsTarget.DspCh, Channels = new() { 0, 8, 10 }, Name = "Mains" },
            new() { Slot = 6, Kind = (int)CsTarget.InputCh, Channels = new() { 0 } },
        },
        Macros = new()
        {
            new() { Steps = new() { new() { Noun = (int)CsNoun.OutputMute, Action = (int)CsAction.Toggle, Flags = 0x20, Target = 0 } } },
        },
        Display = new()
        {
            Pages = new()
            {
                new() { Slot = 0, Noun = (int)CsNoun.OutputGain, Target = 0, Grouped = true },
                new() { Slot = 1, Noun = (int)CsNoun.OutputGain, Target = 3 },
            },
        },
    });

    [Fact]
    public void Version1TargetsAndGroupsBecomeChannelSets()
    {
        var plan = DeviceBackupCsPlan.Build(Version1(), Rp2350(), "RP2350");
        var b = plan.Bindings!;

        Assert.Equal(0b0100, b[0].Targets);
        // A group of one: the channel, without the mark a single one may not have.
        Assert.Equal(0b0010, b[1].Targets);
        Assert.Equal(CsFlags.None, b[1].Flags);
        Assert.Equal(0b1100, b[2].Targets);
        Assert.Equal(CsFlags.MatchAbs, b[2].Flags);
        // A band function reads a DSP group; its input has no crossover band.
        Assert.Equal((1 << 8) | (1 << 10), b[3].Targets);
        // An input group never suited an output function.
        Assert.False(b[4].IsConfigured);
        Assert.Equal(1 << 9, b[5].Targets);
        Assert.Equal(1 << 6, b[7].Targets);
        Assert.Equal(0b1100, plan.Macros![0].Steps[0].Targets);
        Assert.Equal(CsFlags.None, plan.Macros[0].Steps[0].Flags);
        // The panel used to draw the group's name; now the page's label does.
        Assert.Equal(0b1100, plan.DisplayPages![0].Targets);
        Assert.Equal("Subs Gain", plan.DisplayPages[0].Label);
        Assert.Equal(0b1000, plan.DisplayPages[1].Targets);
        Assert.Equal("", plan.DisplayPages[1].Label);
        // The state it was saved with stood in the boot fields.
        Assert.True(plan.AuxStates[6].On);

        Assert.Equal(2, plan.Skipped.Count);
        Assert.Contains(plan.Skipped, l => l.Contains("control 4: In 1"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 5 ") && l.Contains("channel group"));
        // Nothing in a file that old says how macros start.
        Assert.Null(plan.Armed);
        Assert.All(plan.Triggers!, x => Assert.False(x.IsConfigured));
    }

    /// <summary>DSP channels count the inputs first, eight on one board and two on
    /// the other: output 2 is 9 there and 3 here.</summary>
    [Fact]
    public void DspChannelsAreRenumberedForTheOtherBoard()
    {
        var old = DeviceBackupCsPlan.Build(Version1(), Target(), "RP2350");
        Assert.Equal(1 << 3, old.Bindings![5].Targets);
        Assert.Equal((1 << 2) | (1 << 4), old.Bindings[3].Targets);

        var backup = ThroughTheFile(DeviceBackupCsPlan.Capture(Tables(Rp2350(), c =>
        {
            c.Bindings[0] = Pot(26, CsNoun.FilterFreq, targets: 0x0900);   // Out 1 and Out 4
            c.Bindings[1] = Pot(27, CsNoun.FilterFreq, targets: 0x1003);   // In 1, In 2 and Out 5
            c.Bindings[2] = Pot(28, CsNoun.Preamp, targets: 0x0080);       // In 8
        })));
        Assert.Equal(8, backup.InputChannels);
        var here = DeviceBackupCsPlan.Build(backup, Target());
        Assert.Equal(0b10_0100, here.Bindings![0].Targets);
        Assert.Equal(0b00_0011, here.Bindings[1].Targets);
        Assert.False(here.Bindings[2].IsConfigured);
        Assert.Contains(here.Skipped, l => l.Contains("control 2: Out 5"));
        Assert.Contains(here.Skipped, l => l.Contains("control 3 (In 8 not available"));

        // And the other way.
        var small = DeviceBackupCsPlan.Capture(Tables(Target(), c => c.Bindings[0] = Pot(26, CsNoun.FilterFreq, targets: 0b10_0101)));
        Assert.Equal(0x0901, DeviceBackupCsPlan.Build(ThroughTheFile(small), Rp2350()).Bindings![0].Targets);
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
                WifiEnabled = true, Ssid = "Home",
                Control = new DeviceBackupWifiControl { Udp = true, Port = 5000, TokenSet = true },
                Sources = new() { Row(WirelessSources.Bluetooth, 0x0D), Row(WirelessSources.AirPlay, 0), Row(WirelessSources.Vban, 0x09) },
                VbanStreamName = "Stage left",
            },
        };
        var back = DeviceBackupJson.Deserialize(DeviceBackupJson.Serialize(doc));

        var uart = back.ControlInterfaces!.Uart!.ToConfig(null)!;
        Assert.True(uart.Enabled && uart.NotifyEnable);
        Assert.Equal(115200u, uart.Baud);
        Assert.Equal((byte)0x42, back.ControlInterfaces.I2c!.ToConfig(null)!.Address);
        var w = back.Wireless!;
        Assert.Equal("Home", w.Ssid);
        Assert.Equal(WifiControlConfig.UdpBit, w.Control!.BitsOver(0));
        Assert.Equal(5000, w.Control.Port);
        Assert.Equal(new DeviceBackupSourceBits[] { new(0, 0x0D, 0xFF), new(1, 0, 0xFF), new(2, 0x09, 0xFF) }, w.SourcesToRestore);
        Assert.Equal("Stage left", w.VbanStreamName);
    }

    [Fact]
    public void SectionsLoadWithUnknownAndMissingProperties()
    {
        var json = JsonNode.Parse(DeviceBackupJson.Serialize(new DeviceBackupDocument
        {
            ControlSurfaces = new DeviceBackupControlSurfaces { Slots = new() { new() { Slot = 0, Name = "A" } } },
            Wireless = new DeviceBackupWireless { Ssid = "Home" },
        }))!.AsObject();
        json["controlSurfaces"]!["futureTable"] = new JsonArray(1, 2);
        json["controlSurfaces"]!["slots"]![0]!["futureField"] = "x";
        json["wireless"]!["futureRadio"] = new JsonObject { ["on"] = true };
        json["controlInterfaces"] = new JsonObject { ["can"] = new JsonObject() };

        var back = DeviceBackupJson.Deserialize(json.ToJsonString());
        Assert.Equal("A", back.ControlSurfaces!.Slots!.Single().Name);
        Assert.Null(back.ControlSurfaces.Macros);
        Assert.Equal("Home", back.Wireless!.Ssid);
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
        var plan = DeviceBackupCsPlan.Build(new DeviceBackupControlSurfaces(), Target());
        Assert.Null(plan.Bindings);
        Assert.Null(plan.Names);
        Assert.Null(plan.IrCommands);
        Assert.Null(plan.Macros);
        Assert.Null(plan.Triggers);
        Assert.Null(plan.Armed);
        Assert.Null(plan.DisplayPages);
        Assert.Empty(plan.Skipped);
    }

    // ── Control Surfaces onto other firmware ────────────────────────────

    [Fact]
    public void WhatTheFirmwareCannotHoldIsLeftOutAndNamed()
    {
        var backup = DeviceBackupCsPlan.Capture(Rich(Target()));
        // No display or aux types, and no macros.
        var plan = DeviceBackupCsPlan.Build(backup, Target(typeCount: 8, macros: 0, steps: 0));

        Assert.Equal(CsType.Pot, plan.Bindings![0].Type);
        Assert.Equal(15, plan.Bindings[1].OnDelay);
        Assert.False(plan.Bindings[5].IsConfigured);
        Assert.False(plan.Bindings[6].IsConfigured);
        Assert.Empty(plan.AuxStates);
        // Names stay, even on a slot whose control was skipped.
        Assert.Equal("Amp", plan.Names![5]);
        Assert.Equal("Spare", plan.Names[9]);
        Assert.Null(plan.Macros);
        Assert.Null(plan.DisplayPages);

        Assert.Contains(plan.Skipped, l => l.Contains("aux output 6 \"Amp\"") && l.Contains("not supported by this firmware"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 7") && l.Contains("(slot 6)"));
        Assert.Contains(plan.Skipped, l => l == "Control Surfaces, automations (not supported by this firmware)");
        Assert.Contains(plan.Skipped, l => l.Contains("display pages"));
        Assert.All(plan.Skipped, l => Assert.DoesNotContain("—", l));
    }

    /// <summary>Caps 27 has the records but no triggers: the macro stays, to be run
    /// by hand.</summary>
    [Fact]
    public void ATriggerIsNamedWhereMacrosOnlyRunByHand()
    {
        var plan = DeviceBackupCsPlan.Build(DeviceBackupCsPlan.Capture(Rich(Target())), Target(27));
        Assert.Equal(2, plan.Macros![1].StepCount);
        Assert.Null(plan.Triggers);
        Assert.Null(plan.Armed);
        Assert.Equal("Control Surfaces, triggers and conditions of automation 2 (not supported by this firmware)",
            plan.Skipped.Single());
    }

    /// <summary>Without one of its terms a trigger would start the macro at other
    /// times, so it goes whole.</summary>
    [Fact]
    public void ATriggerIsRestoredWholeOrNotAtAll()
    {
        var fewerInputs = Target();
        fewerInputs.Nouns[(int)CsNoun.InputSource]!.EnumCount = 1;
        var backup = DeviceBackupCsPlan.Capture(Rich(Target()));
        backup.Macros!.Single().Steps!.RemoveAt(0);
        var plan = DeviceBackupCsPlan.Build(backup, fewerInputs);
        Assert.Equal(1, plan.Macros![1].StepCount);
        Assert.False(plan.Triggers![1].IsConfigured);
        Assert.Contains("a value it compares with", plan.Skipped.Single());

        // Nor does it stay behind for a macro none of whose actions survive.
        backup = DeviceBackupCsPlan.Capture(Rich(Target()));
        backup.Macros!.Single().Steps!.RemoveAt(1);
        plan = DeviceBackupCsPlan.Build(backup, fewerInputs);
        Assert.False(plan.Triggers![1].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("none of its actions are restored"));
    }

    [Fact]
    public void LimitsAreClampedAndTheOverflowReported()
    {
        var mute = new CsMacroStep { Noun = (byte)CsNoun.UserMute, Action = (byte)CsAction.Toggle };
        var backup = DeviceBackupCsPlan.Capture(Tables(Target(), c =>
        {
            for (int s = 0; s < 16; s++) c.Bindings[s] = Button(s, CsNoun.UserMute, CsAction.Toggle);
            c.Macros[0] = new CsMacro { Name = "Long", StepCount = 8 };
            for (int s = 0; s < 8; s++) c.Macros[0].Steps[s] = mute.Clone();
            c.Macros[7] = new CsMacro { Name = "Last", StepCount = 1 };
            c.Macros[7].Steps[0] = mute.Clone();
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target(slots: 12, macros: 4, steps: 6));

        Assert.Equal(12, plan.Bindings!.Length);
        Assert.All(plan.Bindings, b => Assert.True(b.IsConfigured));
        Assert.Equal(4, plan.Skipped.Count(l => l.Contains("this firmware has 12 control slots")));
        Assert.Equal(6, plan.Macros![0].StepCount);
        Assert.Equal(2, plan.Skipped.Count(l => l.Contains("automation 1 \"Long\"") && l.Contains("runs 6 actions")));
        Assert.Contains(plan.Skipped, l => l.Contains("automation 8 \"Last\"") && l.Contains("holds 4 automations"));
    }

    [Fact]
    public void ChannelsTheTargetLacksAreLeftOut()
    {
        var backup = DeviceBackupCsPlan.Capture(Tables(Rp2350(), c =>
        {
            c.Bindings[0] = Pot(26, CsNoun.OutputGain, targets: 1 << 6);
            c.Bindings[1] = Pot(27, CsNoun.OutputGain, targets: 0b1100_0011);
            c.Bindings[2] = Pot(28, CsNoun.OutputGain, targets: 0b1000_0001);
            c.Bindings[2].Flags = CsFlags.MatchAbs;
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target());

        Assert.False(plan.Bindings![0].IsConfigured);
        Assert.Equal(0b0011, plan.Bindings[1].Targets);
        // One is left, and on one the device refuses the mark.
        Assert.Equal(0b0001, plan.Bindings[2].Targets);
        Assert.Equal(CsFlags.None, plan.Bindings[2].Flags);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1 (Out 7 not available on this device)"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 2: Out 7, Out 8 (not available on this device)"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 3: Out 8 (not"));
    }

    [Fact]
    public void ADelayInEightEightMsRestoresOntoTheLogUnit()
    {
        var backup = DeviceBackupCsPlan.Capture(Tables(Target(delayUnit: CsUnit.Ms), c =>
        {
            c.Bindings[0] = Button(4, CsNoun.OutputDelay, CsAction.Inc, targets: 1);
            c.Bindings[0].Step = CsWire.EncodeValue(0.5, CsUnit.Ms);
            c.Bindings[1] = Button(5, CsNoun.OutputDelay, CsAction.Set, targets: 1, value: CsWire.EncodeValue(20.4, CsUnit.Ms));
        }));
        var plan = DeviceBackupCsPlan.Build(backup, Target());

        Assert.True(plan.Bindings![0].IsConfigured);
        Assert.Equal(0, plan.Bindings[0].Step);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("step size"));
        Assert.Equal((short)20, plan.Bindings[1].Value);
    }

    [Fact]
    public void AUnitChangeOrAMissingNounSkipsTheControl()
    {
        var backup = DeviceBackupCsPlan.Capture(Tables(Target(), c =>
        {
            c.Bindings[0] = Pot(26, CsNoun.OutputDelay, targets: 1);
            c.Bindings[1] = Button(4, CsNoun.InputSource, CsAction.Set, value: 2);
        }));
        var other = Target(delayUnit: CsUnit.Percent);
        // This target offers two input sources.
        other.Nouns[(int)CsNoun.InputSource]!.EnumCount = 2;
        var plan = DeviceBackupCsPlan.Build(backup, other);

        Assert.False(plan.Bindings![0].IsConfigured);
        Assert.False(plan.Bindings[1].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("control 1") && l.Contains("different unit"));
        Assert.Contains(plan.Skipped, l => l.Contains("control 2") && l.Contains("not offered"));

        var noNoun = DeviceBackupCsPlan.Build(backup, Target(nounCount: 40));
        Assert.Contains(noNoun.Skipped, l => l.Contains("control 1") && l.Contains("not available on this firmware"));
    }

    [Fact]
    public void AuxControlsNeedTheirAuxOutputRestored()
    {
        var t = Target();
        var backup = DeviceBackupCsPlan.Capture(Tables(t, c =>
        {
            c.Bindings[3] = Button(11, CsNoun.Aux, CsAction.Toggle, targets: 1 << 9);   // slot 10 is restored below
            c.Bindings[4] = Button(12, CsNoun.AuxLevel, CsAction.Inc, targets: 1 << 9); // needs a dimmable one
            c.Bindings[9] = new CsBinding { Type = CsType.AuxOut, Gpio0 = 20, Gpio1 = CsLimits.GpioUnused };
        }));
        var plan = DeviceBackupCsPlan.Build(backup, t);

        Assert.True(plan.Bindings![3].IsConfigured);
        Assert.False(plan.Bindings[4].IsConfigured);
        Assert.Contains(plan.Skipped, l => l.Contains("control 5") && l.Contains("slot 10"));
        Assert.Empty(plan.AuxStates);   // it comes up in its fixed state

        // Aux outputs go first, then the other containers, then the rest.
        var order = DeviceBackupCsPlan.BindingWriteOrder(plan.Bindings);
        Assert.Equal(9, order[0]);
    }

    /// <summary>A slot giving up its type, pins or gesture goes first; one that only
    /// does something else is written over, and an aux output is never cleared just
    /// to be edited, which would lose what it is doing.</summary>
    [Fact]
    public void OnlySlotsThatGiveSomethingUpAreClearedFirst()
    {
        var moved = Button(4, CsNoun.UserMute, CsAction.Toggle);
        var movedTo = moved.Clone();
        movedTo.Event = 1;
        var aux = new CsBinding { Type = CsType.AuxOut, Gpio0 = 20, Gpio1 = CsLimits.GpioUnused };
        var auxEdited = aux.Clone();
        auxEdited.OffDelay = 50;
        var current = new[]
        {
            Pot(26, CsNoun.MasterVolume), Pot(27, CsNoun.MasterVolume), CsBinding.Cleared(), Pot(28, CsNoun.MasterVolume), moved, aux,
        };
        var planned = new[]
        {
            Pot(26, CsNoun.OutputGain, targets: 1), Pot(28, CsNoun.MasterVolume), Pot(27, CsNoun.MasterVolume),
            CsBinding.Cleared(), movedTo, auxEdited,
        };
        Assert.Equal(new[] { 1, 3, 4 }, DeviceBackupCsPlan.SlotsToClear(current, planned));
    }

    [Fact]
    public void ReadBackMatchingThePlanReportsNothingAndEachDifferenceByName()
    {
        var t = Target();
        var plan = DeviceBackupCsPlan.Build(DeviceBackupCsPlan.Capture(Rich(t)), t);

        var rich = Rich(t);
        var after = Tables(t, c =>
        {
            rich.Bindings.ToArray().CopyTo(c.Bindings, 0);
            rich.Names.ToArray().CopyTo(c.Names, 0);
            rich.IrCommands!.ToArray().CopyTo(c.Ir, 0);
            rich.Macros!.ToArray().CopyTo(c.Macros, 0);
            rich.DisplayPages!.ToArray().CopyTo(c.Pages, 0);
            c.Bindings[0] = CsBinding.Cleared();     // the device dropped a control
            c.Names[2] = "Mute all";                 // holds another name
            c.Pages[1].Targets = 0b0100;             // fewer channels, and no trigger
        });
        var differ = DeviceBackupCsPlan.Mismatches(plan, after);
        Assert.Equal(new[]
        {
            plan.SlotLabels[0], "the name of control 3 \"Subs\"", "the triggers and conditions of automation 2", "display page 2",
        }, differ);
    }

    [Fact]
    public void NamesArePlannedAsTheDeviceWillHoldThem()
    {
        var cs = new DeviceBackupControlSurfaces
        {
            Slots = new() { new() { Slot = 0, Name = new string('x', 40) } },
            Display = new() { Pages = new() { new() { Noun = (int)CsNoun.MasterVolume, Label = new string('y', 40) } } },
        };
        var plan = DeviceBackupCsPlan.Build(cs, Target());
        Assert.Equal(31, plan.Names![0].Length);
        Assert.Equal(CsLimits.PageLabelBytes, plan.DisplayPages![0].Label.Length);
    }

    [Fact]
    public void ADisplaySettingTheFileLeavesOutKeepsTheDevicesValue()
    {
        var t = Target();
        var current = new CsDisplayCfg { Mode = CsDisplayMode.CycleAll, Brightness = 40, Dwell = 30 };
        var withCurrent = new CsTargetInfo { Caps = t.Caps, Nouns = t.Nouns, Layout = t.Layout, PageCount = 16, CurrentDisplayCfg = current };
        var cs = new DeviceBackupControlSurfaces { Display = new DeviceBackupCsDisplay { Brightness = 200 } };

        var cfg = DeviceBackupCsPlan.Build(cs, withCurrent).DisplayCfg!;
        Assert.Equal((byte)200, cfg.Brightness);
        Assert.Equal(CsDisplayMode.CycleAll, cfg.Mode);
        Assert.Equal(current.Dwell, cfg.Dwell);
        Assert.Equal((byte)40, current.Brightness);   // the device's own copy is not changed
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

    private static DeviceBackupWirelessSource Row(int source, int settings) => new() { Source = source, Settings = settings };

    private const WirelessSourceCaps Plain = WirelessSourceCaps.Built | WirelessSourceCaps.AutoSwitch | WirelessSourceCaps.Input;

    /// <summary>A target with the three sources, each with the given settings.</summary>
    private static WirelessSources Sources(byte bluetooth = 0, byte airPlay = 0, byte vban = 0,
        WirelessSourceLive bluetoothLive = WirelessSourceLive.None, WirelessSourceCaps vbanCaps = Plain) => new()
    {
        Rows = new WirelessSourceRow[]
        {
            new(0, bluetooth, bluetooth, Plain | WirelessSourceCaps.ScanModes, bluetoothLive),
            new(1, airPlay, airPlay, Plain, WirelessSourceLive.None),
            new(2, vban, vban, vbanCaps, WirelessSourceLive.None),
        },
    };

    private static DeviceBackupWirelessTarget Radio(bool join = false, bool token = true) => new()
    {
        RadioPresent = true,
        WifiSupported = true,
        WifiEnabled = join,
        Control = new WifiControlConfig(0, (byte)(token ? 0x01 : 0), 0, WifiControlConfig.DefaultPort),
        Sources = Sources(),
        VbanName = new VbanStreamName("", "", false),
    };

    private static DeviceBackupWireless Everything() => new()
    {
        WifiEnabled = true, Ssid = "Home",
        Control = new DeviceBackupWifiControl { Udp = true, Port = 5000 },
        Sources = new() { Row(0, 0x05), Row(1, 0x01), Row(2, 0x09) },
        VbanStreamName = "Mixer",
    };

    private static IEnumerable<(int, byte)> SourceWrites(IEnumerable<DeviceBackupWirelessWrite> writes) =>
        writes.Where(w => w.Kind == DeviceBackupWirelessWriteKind.Source).Select(w => (w.Source, w.Settings));

    [Fact]
    public void OverUsbEveryDifferingSettingIsWrittenTheStreamNameFirst()
    {
        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(Everything(), Radio(), DeviceBackupLink.Usb, skipped);

        Assert.Empty(skipped);
        Assert.Equal(new[]
        {
            DeviceBackupWirelessWriteKind.VbanName, DeviceBackupWirelessWriteKind.Source, DeviceBackupWirelessWriteKind.Source,
            DeviceBackupWirelessWriteKind.Source, DeviceBackupWirelessWriteKind.WifiEnabled, DeviceBackupWirelessWriteKind.Control,
        }, writes.Select(w => w.Kind));
        Assert.Equal("Mixer", writes[0].Name);
        Assert.Equal(new[] { (0, (byte)0x05), (1, (byte)0x01), (2, (byte)0x09) }, SourceWrites(writes));
        Assert.Equal((ushort)5000, writes.Single(w => w.Kind == DeviceBackupWirelessWriteKind.Control).Port);
    }

    [Theory]
    [InlineData(DeviceBackupLink.Wifi)]
    [InlineData(DeviceBackupLink.Hub)]
    public void OverTheNetworkNothingIsWrittenAndEachChangeIsNamedOnce(DeviceBackupLink link)
    {
        var skipped = new List<string>();
        var backup = Everything();
        backup.Sources![1]!.Settings = 0;   // and one to turn off
        var target = Radio() with { Sources = Sources(airPlay: 0x01) };
        Assert.Empty(DeviceBackupWirelessPlan.Build(backup, target, link, skipped, DeviceBackupWirelessPart.Inputs));
        Assert.Empty(DeviceBackupWirelessPlan.Build(backup, target, link, skipped, DeviceBackupWirelessPart.Network));

        foreach (var start in new[]
                 {
                     "VBAN stream name (", "Bluetooth input settings (", "AirPlay input settings (", "VBAN input settings (",
                     "\"Connect to this Wi-Fi network\" switched on (", "Settings for control over Wi-Fi and Bluetooth (",
                 })
            Assert.Single(skipped, l => l.StartsWith(start));
        Assert.Equal(6, skipped.Count);
        Assert.All(skipped, l => Assert.Contains("restore over USB", l));
    }

    [Fact]
    public void SettingsThatAlreadyMatchAreNotWrittenOrReported()
    {
        var same = new DeviceBackupWireless { WifiEnabled = true, Sources = new() { Row(0, 0x07), Row(1, 0) }, VbanStreamName = "" };
        foreach (var link in new[] { DeviceBackupLink.Usb, DeviceBackupLink.Wifi })
        {
            var skipped = new List<string>();
            Assert.Empty(DeviceBackupWirelessPlan.Build(same, Radio(join: true) with { Sources = Sources(bluetooth: 0x07) }, link, skipped));
            Assert.Empty(skipped);
        }
    }

    [Fact]
    public void ControlIsNotSwitchedOnWithoutAToken()
    {
        var skipped = new List<string>();
        var backup = new DeviceBackupWireless { Control = new DeviceBackupWifiControl { Udp = true, Ble = true } };
        var writes = DeviceBackupWirelessPlan.Build(backup, Radio(token: false), DeviceBackupLink.Usb, skipped);

        Assert.Empty(writes);
        Assert.Contains(skipped, l => l.Contains("over Wi-Fi") && l.Contains("no access key"));
        Assert.Contains(skipped, l => l.Contains("over Bluetooth") && l.Contains("no access key"));
    }

    [Fact]
    public void ABoardWithoutARadioSaysSoOnceOrNotAtAll()
    {
        var none = new DeviceBackupWirelessTarget { RadioPresent = false };
        var skipped = new List<string>();
        DeviceBackupWirelessPlan.Build(Everything(), none, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Inputs);
        DeviceBackupWirelessPlan.Build(Everything(), none, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Network);
        Assert.Single(skipped);

        // A radio as it comes: open mode on, everything else off.
        skipped.Clear();
        var off = new DeviceBackupWireless
        {
            WifiEnabled = false, Sources = new() { Row(0, 0x0E), Row(1, 0), Row(2, 0) }, VbanStreamName = "",
            Control = new DeviceBackupWifiControl { Udp = false, Ble = false, OpenMode = true, Port = 0 },
        };
        Assert.Empty(DeviceBackupWirelessPlan.Build(off, none, DeviceBackupLink.Usb, skipped));
        Assert.Empty(skipped);
    }

    [Fact]
    public void WhatTheFirmwareDoesNotTakeIsLeftOutAndNamed()
    {
        var target = Radio() with { Sources = Sources(vbanCaps: WirelessSourceCaps.None) };
        var backup = new DeviceBackupWireless
        {
            // Discoverable is no AirPlay setting, and there is no fourth source.
            Sources = new() { Row(0, 0x41), Row(1, 0x0B), Row(2, 0x01), Row(3, 0x01), Row(4, 0) },
            VbanStreamName = "Mixer",
        };
        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(backup, target, DeviceBackupLink.Usb, skipped);
        Assert.Equal(new[] { (0, (byte)0x01), (1, (byte)0x09) }, SourceWrites(writes));
        Assert.DoesNotContain(writes, w => w.Kind == DeviceBackupWirelessWriteKind.VbanName);
        Assert.Equal(new[]
        {
            "VBAN stream name (this firmware has no VBAN input)",
            "Bluetooth input settings that this firmware does not know were left out",
            "AirPlay input settings that this firmware does not know were left out",
            "VBAN input (not included in this firmware)",
            "Wireless source 3 input (not included in this firmware)",
        }, skipped);

        skipped.Clear();
        var noSwitch = new WirelessSources { Rows = new WirelessSourceRow[] { new(0, 0, 0, WirelessSourceCaps.Built, WirelessSourceLive.None) } };
        writes = DeviceBackupWirelessPlan.Build(new DeviceBackupWireless { Sources = new() { Row(0, 0x09) } },
            Radio() with { Sources = noSwitch }, DeviceBackupLink.Usb, skipped);
        Assert.Equal(new[] { (0, (byte)0x01) }, SourceWrites(writes));
        Assert.Equal("Switching to Bluetooth automatically (not supported by this firmware)", skipped.Single());
    }

    /// <summary>The device keeps the input in use switched on, so turning it off
    /// waits until the presets have moved the input; everything else goes first.</summary>
    [Theory]
    [InlineData(WirelessSourceLive.IsInput)]
    [InlineData(WirelessSourceLive.SessionWaiting)]
    public void TurningOffTheInputInUseWaitsForTheLastPart(WirelessSourceLive live)
    {
        var target = Radio() with { Sources = Sources(bluetooth: 0x07, airPlay: 0x01, bluetoothLive: live) };
        var backup = new DeviceBackupWireless { Sources = new() { Row(0, 0x06), Row(1, 0), Row(2, 0x01) } };
        var skipped = new List<string>();

        var inputs = DeviceBackupWirelessPlan.Build(backup, target, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Inputs);
        Assert.Equal(new[] { (1, (byte)0), (2, (byte)0x01) }, SourceWrites(inputs));

        // The last part reads the device again: only the Bluetooth row still differs.
        var later = target with { Sources = Sources(bluetooth: 0x07, vban: 0x01) };
        var network = DeviceBackupWirelessPlan.Build(backup, later, DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Network);
        Assert.Equal(new[] { (0, (byte)0x06) }, SourceWrites(network));
        Assert.Empty(skipped);
    }

    /// <summary>A setting the first part could not write is not tried, or
    /// reported, again.</summary>
    [Fact]
    public void TheLastPartOnlyTurnsInputsOff()
    {
        var skipped = new List<string>();
        var backup = Everything();
        backup.Sources!.Add(Row(3, 0x01));
        var network = DeviceBackupWirelessPlan.Build(backup, Radio(), DeviceBackupLink.Usb, skipped, DeviceBackupWirelessPart.Network);
        Assert.Equal(new[] { DeviceBackupWirelessWriteKind.WifiEnabled, DeviceBackupWirelessWriteKind.Control }, network.Select(w => w.Kind));
        Assert.Empty(skipped);
    }

    [Fact]
    public void SourcesThatWouldNotReadAreNotWrittenBlind()
    {
        var skipped = new List<string>();
        var backup = new DeviceBackupWireless { Sources = new() { Row(0, 0x01), Row(1, 0) } };
        Assert.Empty(DeviceBackupWirelessPlan.Build(backup, Radio() with { Sources = null }, DeviceBackupLink.Usb, skipped));
        Assert.StartsWith("Bluetooth input settings (", skipped.Single());
    }

    /// <summary>A file from 1.1.7 beta 3: separate Bluetooth and AirPlay
    /// switches, and a Wi-Fi country the device no longer takes.</summary>
    [Fact]
    public void AFileFromBeforeTheSourceListStillRestores()
    {
        var json = JsonNode.Parse(DeviceBackupJson.Serialize(new DeviceBackupDocument { Wireless = new DeviceBackupWireless() }))!.AsObject();
        json["wireless"] = JsonNode.Parse("""
            {"wifiEnabled":false,"country":"GB","airPlayEnabled":true,
             "bluetooth":{"sink":true,"discoverable":false,"connectable":true,"autoSwitch":true}}
            """);
        var wireless = DeviceBackupJson.Deserialize(json.ToJsonString()).Wireless!;
        Assert.Equal(new DeviceBackupSourceBits[] { new(0, 0x0D, 0x0F), new(1, 0x01, 0x01) }, wireless.SourcesToRestore);

        // AirPlay's auto switch, which that file knew nothing of, stays as the device has it.
        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(wireless, Radio() with { Sources = Sources(airPlay: 0x08) }, DeviceBackupLink.Usb, skipped);
        Assert.Equal(new[] { (0, (byte)0x0D), (1, (byte)0x09) }, SourceWrites(writes));
        Assert.Equal(2, writes.Count);
        Assert.Empty(skipped);

        // With both, the source list is the newer word.
        wireless.Sources = new() { Row(0, 0x01), null, Row(0, 0x03) };
        Assert.Equal(new DeviceBackupSourceBits[] { new(0, 0x03, 0xFF), new(1, 0x01, 0x01) }, wireless.SourcesToRestore);
    }

    [Fact]
    public void ARadioSettingTheFileLeavesOutKeepsTheDevicesValue()
    {
        var target = Radio() with
        {
            Sources = Sources(bluetooth: 0x06),
            Control = new WifiControlConfig(WifiControlConfig.BleBit, 0x01, 6000, 6000),
        };
        var backup = new DeviceBackupWireless
        {
            Bluetooth = new DeviceBackupBluetooth { Sink = true },
            Control = new DeviceBackupWifiControl { Udp = true },
        };
        var writes = DeviceBackupWirelessPlan.Build(backup, target, DeviceBackupLink.Usb, new List<string>());

        Assert.Equal(new[] { (0, (byte)0x07) }, SourceWrites(writes));
        var control = writes.Single(w => w.Kind == DeviceBackupWirelessWriteKind.Control);
        Assert.Equal((byte)(WifiControlConfig.UdpBit | WifiControlConfig.BleBit), control.ControlBits);
        Assert.Equal((ushort)6000, control.Port);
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
    }
}
