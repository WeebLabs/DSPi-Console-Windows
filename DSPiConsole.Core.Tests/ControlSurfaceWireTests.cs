using System.Text;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>The Control Surfaces records byte for byte, as firmware v1.1.7 lays them
/// out (the CS page's revision 4). After the macOS Console's
/// ControlSurfacesWireTests.</summary>
public class ControlSurfaceWireTests
{
    private static string Hex(byte[] b) => string.Join(" ", b.Select(x => x.ToString("x2")));
    private static byte[] Run(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => (byte)i).ToArray();

    private static void AssertBinding(string hex, CsBinding b)
    {
        Assert.Equal(hex, Hex(b.ToBytes()));
        Assert.True(CsBinding.FromBytes(b.ToBytes())!.WireEquals(b));
    }

    // ── Bindings ──

    [Fact]
    public void BindingExamples()
    {
        AssertBinding("04 01 01 08 1b 1c 00 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Encoder, Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Step, Flags = CsFlags.Accel,
            Gpio0 = 27, Gpio1 = 28, Step = CsWire.EncodeStep(1, CsUnit.Db),
        });
        AssertBinding("05 03 08 00 14 ff 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Led, Noun = (byte)CsNoun.Loudness, Action = (byte)CsAction.IndEquals, Gpio0 = 20, Value = 1,
        });
        // A pot on output 4's sub crossover: DSP channel 12 on the larger board.
        AssertBinding("03 14 00 00 1a ff 00 10 00 14 00 00 00 00 00 00 28 00 c8 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Pot, Noun = (byte)CsNoun.FilterFreq, Action = (byte)CsAction.Adjust, Gpio0 = 26,
            Targets = 0x1000, Index = 20, RangeMin = 40, RangeMax = 200,
        });
        // An amplifier trigger: ten minutes of silence before the pin drops.
        AssertBinding("05 33 0a 00 16 ff 00 00 00 00 00 00 00 ce 00 00 00 00 00 00 00 00 70 17", new CsBinding
        {
            Type = CsType.Led, Noun = (byte)CsNoun.InputLevelMax, Action = (byte)CsAction.IndAbove, Gpio0 = 22,
            Value = CsWire.EncodeValue(-50, CsUnit.Db), OffDelay = 6000,
        });
        // Outputs 2 and 11: both bytes of the set, low byte first.
        AssertBinding("04 11 01 00 0e 0f 02 04 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Encoder, Noun = (byte)CsNoun.OutputGain, Action = (byte)CsAction.Step, Gpio0 = 14, Gpio1 = 15,
            Targets = 0x0402, Step = CsWire.EncodeStep(1, CsUnit.Db),
        });
        AssertBinding("08 00 00 00 02 03 00 00 00 06 00 00 00 00 00 00 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Display, Gpio0 = 2, Gpio1 = 3, Index = (byte)CsDisplayModel.Ssd1306_128x64,
        });
        // A button on the aux output in slot 2, and a relay that is on when low.
        AssertBinding("01 44 04 00 10 ff 02 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.Button, Noun = (byte)CsNoun.Aux, Action = (byte)CsAction.Toggle, Gpio0 = 16, Targets = 1 << 1,
        });
        AssertBinding("09 00 00 01 15 ff 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00", new CsBinding
        {
            Type = CsType.AuxOut, Flags = CsFlags.Invert, Gpio0 = 21,
        });
    }

    /// <summary>Every field of every channel record at its own offset, each byte distinct.</summary>
    [Fact]
    public void RecordOffsets()
    {
        var b = CsBinding.FromBytes(Run(1, 24))!;
        Assert.Equal(1, (int)b.Type);
        Assert.Equal(new[] { 2, 3, 4, 5, 6 }, new[] { b.Noun, b.Action, (int)b.Flags, b.Gpio0, b.Gpio1 });
        Assert.Equal(0x0807, b.Targets);
        Assert.Equal(new[] { 9, 10, 11, 12 }, new int[] { b.Event, b.Index, b.BaseBright, b.Extras });
        Assert.Equal(new[] { 0x0E0D, 0x100F, 0x1211, 0x1413 }, new int[] { b.Value, b.Step, b.RangeMin, b.RangeMax });
        Assert.Equal(new[] { 0x1615, 0x1817 }, new int[] { b.OnDelay, b.OffDelay });
        Assert.Equal(Run(1, 24), b.ToBytes());

        var c = IrCommand.FromBytes(Run(1, 16))!;
        Assert.Equal(new[] { 1, 2, 3, 4 }, new[] { c.Noun, c.Action, (int)c.Flags, c.Index });
        Assert.Equal(new[] { 0x0605, 0x0807, 0x0A09 }, new int[] { c.Targets, c.Value, c.Step });
        Assert.Equal(11, (int)c.Proto);
        Assert.Equal(0x100F0E0Du, c.Code);
        Assert.Equal(Run(1, 11).Append((byte)0).Concat(Run(13, 16)), c.ToBytes());   // byte 11 is reserved

        var s = CsMacroStep.FromBytes(Run(1, 12))!;
        Assert.Equal(new[] { 1, 2, 3, 4 }, new[] { s.Noun, s.Action, (int)s.Flags, s.Index });
        Assert.Equal(new[] { 0x0605, 0x0807, 0x0A09, 0x0C0B }, new int[] { s.Targets, s.Value, s.Step, s.PreDelay });
        Assert.Equal(Run(1, 12), s.ToBytes());

        var p = new CsDisplayPage { Noun = 1, Index = 2, Targets = 0x0403, Flags = (CsDisplayPageFlags)5, Label = "ABCDEFGHIJKLMNOPQR" };
        Assert.Equal(Run(1, 5).Concat(Run('A', 'R')).Append((byte)0), p.ToBytes());
        Assert.True(CsDisplayPage.FromBytes(p.ToBytes())!.WireEquals(p));
    }

    [Fact]
    public void ShortRecordsAreRefused()
    {
        Assert.Null(CsBinding.FromBytes(new byte[CsBinding.WireSize - 1]));
        Assert.Null(IrCommand.FromBytes(new byte[IrCommand.WireSize - 1]));
        Assert.Null(CsMacro.FromBytes(new byte[CsMacro.WireSize - 1]));
        Assert.Null(CsAutoTrigger.FromBytes(new byte[CsAutoTrigger.WireSize - 1]));
        Assert.Null(CsDisplayPage.FromBytes(new byte[4]));   // a page of older firmware
        Assert.Null(CsExtStatusPacket.FromBytes(new byte[CsExtStatusPacket.WireSize - 1]));
    }

    // ── Remote commands ──

    [Fact]
    public void IrCommandExamples()
    {
        var up = new IrCommand
        {
            Noun = (byte)CsNoun.UserVolume, Action = (byte)CsAction.Inc, Flags = CsFlags.Repeat, Step = 256,
            Proto = CsIrProto.Nec, Code = 0xE718FF00,
        };
        Assert.Equal("00 02 10 00 00 00 00 00 00 01 01 00 00 ff 18 e7", Hex(up.ToBytes()));
        var two = up.Clone();
        two.Noun = (byte)CsNoun.OutputGain;
        two.Targets = 0b110;
        Assert.Equal("11 02 10 00 06 00 00 00 00 01 01 00 00 ff 18 e7", Hex(two.ToBytes()));
        Assert.True(IrCommand.FromBytes(two.ToBytes())!.WireEquals(two));
        Assert.False(two.WireEquals(up));
    }

    // ── Caps ──

    private static byte[] CapsRecord(byte version, int types, params byte[] tail) =>
        new byte[] { version, 16, (byte)types, 107 }
            .Concat(Enumerable.Range(0, types).SelectMany(_ => new byte[] { 0xBC, 0x02, 1, 0 })).Concat(tail).ToArray();

    [Fact]
    public void CapsTail()
    {
        var caps = CsCapsHeader.FromBytes(CapsRecord(27, 11, 16, 7, 8))!;
        Assert.Equal(107, caps.NounCount);
        Assert.Equal(new byte[] { 16, 7, 8 }, new[] { caps.MaxIrCommands, caps.MaxMacros, caps.MaxMacroSteps });
        Assert.True(caps.Supported);
        Assert.True(caps.HasMacros);
        Assert.False(caps.HasAutomations);
        Assert.True(CsCapsHeader.FromBytes(CapsRecord(28, 11, 16, 8, 8))!.HasAutomations);
        // Earlier layouts are not read at all, however much of them would parse.
        Assert.False(CsCapsHeader.FromBytes(CapsRecord(26, 11, 16, 8, 8, 8))!.Supported);
        var old = CsCapsHeader.FromBytes(CapsRecord(2, 7))!;
        Assert.Equal(new byte[] { 0, 0, 0 }, new[] { old.MaxIrCommands, old.MaxMacros, old.MaxMacroSteps });
    }

    // ── Macros ──

    [Fact]
    public void MacroSteps()
    {
        var st = new CsMacroStep
        {
            Noun = (byte)CsNoun.OutputMute, Action = (byte)CsAction.Set, Targets = 0b101, Value = 1, PreDelaySeconds = 1.5,
        };
        Assert.Equal(150, st.PreDelay);
        Assert.Equal("12 05 00 00 05 00 01 00 00 00 96 00", Hex(st.ToBytes()));
        Assert.Equal(new byte[12], new CsMacroStep().ToBytes());
        Assert.False(new CsMacroStep().IsConfigured);
    }

    /// <summary>A header is the name and the count; the steps are written one by one.</summary>
    [Fact]
    public void MacroHeaderAndRecord()
    {
        var head = new CsMacro { Name = "Movie", StepCount = 3 }.HeaderToBytes();
        Assert.Equal(36, head.Length);
        Assert.Equal("Movie", Encoding.UTF8.GetString(head, 0, 5));
        Assert.Equal(new byte[] { 0, 3, 0, 0, 0 }, new[] { head[5], head[32], head[33], head[34], head[35] });
        var cut = new CsMacro { Name = new string('x', 60) }.HeaderToBytes();
        Assert.Equal(new byte[] { (byte)'x', 0, 0 }, cut[30..33]);

        var d = new byte[CsMacro.WireSize];
        "Night"u8.CopyTo(d);
        d[32] = 2;
        var s0 = new CsMacroStep { Noun = (byte)CsNoun.InputSource, Action = (byte)CsAction.Set, Value = 1 };
        var s1 = new CsMacroStep { Noun = (byte)CsNoun.Preset, Action = (byte)CsAction.Set, Value = 2, PreDelay = 50 };
        s0.ToBytes().CopyTo(d, 36);
        s1.ToBytes().CopyTo(d, 48);
        var macro = CsMacro.FromBytes(d)!;
        Assert.Equal(("Night", 2), (macro.Name, (int)macro.StepCount));
        Assert.True(macro.Steps[0].WireEquals(s0));
        Assert.True(macro.Steps[1].WireEquals(s1));
        Assert.False(macro.Steps[2].IsConfigured);
    }

    [Fact]
    public void ExtStatus()
    {
        var st = CsExtStatusPacket.FromBytes(new byte[] { 8, 7, 3, 1, 0, 0, 0, 0, 0, CsStatus.InvalidStep, 0, 0 })!;
        Assert.Equal(new byte[] { 8, 7, 3, 1 }, new[] { st.MaxMacros, st.MaxMacroSteps, st.MacroRunning, st.MacroStep });
        Assert.True(st.IsMacroRunning);
        Assert.Equal(CsStatus.InvalidStep, st.MacroHealth(5));
        Assert.False(CsExtStatusPacket.FromBytes(new byte[] { 8, 8, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0 })!.IsMacroRunning);
    }

    // ── Triggers ──

    [Fact]
    public void AutoTriggerOffsets()
    {
        var t = CsAutoTrigger.FromBytes(Run(1, 54))!;
        Assert.Equal(1, (int)t.Flags);
        Assert.Equal(new[] { 0x0403, 0x0605 }, new int[] { t.HoldOff, t.Release });
        Assert.Equal(new[] { 7, 15, 23 }, t.Events.Select(e => (int)e.Noun));
        Assert.Equal(new[] { 31, 39, 47 }, t.Conditions.Select(e => (int)e.Noun));
        var e0 = t.Events[0];
        Assert.Equal(new[] { 8, 9, 10, 0x0C0B, 0x0E0D }, new[] { (int)e0.Op, (int)e0.Flags, e0.Index, e0.Targets, e0.Value });
        var back = t.ToBytes();
        Assert.Equal(0, back[1]);   // reserved
        back[1] = 2;
        Assert.Equal(Run(1, 54), back);
        Assert.False(new CsAutoTrigger().IsConfigured);
    }

    [Fact]
    public void AutoStatus()
    {
        var s = CsAutoStatusPacket.FromBytes(new byte[] { 3, 3, 0b10, 0xFF, 1, 2, 4, 5 }.Concat(Run(8, 23)).ToArray())!;
        Assert.False(s.Armed);
        Assert.True(s.BootWindow);
        Assert.Equal(new byte[] { 0xFF, 1, 2, 4, 5 }, new[] { s.Running, s.PendingMask, s.TrippedMask, s.LastFired, s.LastEvent });
        Assert.Equal(Run(8, 15), s.Status);
        Assert.Equal(Run(16, 23), s.FireCount);
    }

    // ── Display ──

    [Fact]
    public void DisplayConfig()
    {
        var cfg = new CsDisplayCfg
        {
            Mode = CsDisplayMode.CycleSelected, HomePage = 2, Dwell = 50, OverlayHold = 20, Brightness = 128,
            Flags = CsDisplayCfgFlags.OverlayAny | CsDisplayCfgFlags.EditGated, EditTimeout = 100,
        };
        Assert.Equal("01 02 32 00 14 00 80 03 64 00 00 00", Hex(cfg.ToBytes()));
        Assert.True(CsDisplayCfg.FromBytes(cfg.ToBytes())!.WireEquals(cfg));
    }

    [Fact]
    public void DisplayPages()
    {
        var page = new CsDisplayPage
        {
            Noun = (byte)CsNoun.OutputGain, Targets = 0b100, Flags = CsDisplayPageFlags.Active | CsDisplayPageFlags.Large,
            Label = "Sub Trim",
        };
        Assert.Equal("11 00 04 00 05 53 75 62 20 54 72 69 6d 00 00 00 00 00 00 00 00 00 00 00", Hex(page.ToBytes()));
        Assert.Equal(new byte[24], new CsDisplayPage().ToBytes());

        // A label is cut to 18 bytes between characters, and the last byte stays NUL.
        var cut = new CsDisplayPage { Label = new string('x', 30) }.ToBytes();
        Assert.Equal(new byte[] { (byte)'x', 0 }, cut[22..]);
        Assert.Equal("abcdefghijklmnopq", ChannelNameLimit.Fit("abcdefghijklmnopq\u00E9", CsLimits.PageLabelBytes));
        Assert.Equal("abcdefghijklmnop\u00E9", ChannelNameLimit.Fit("abcdefghijklmnop\u00E9z", CsLimits.PageLabelBytes));
    }

    [Fact]
    public void OnlyTheWirelessSwitchesNeedUsb() =>
        Assert.Equal(new[] { 99, 100 }, Enumerable.Range(0, 128).Where(CsNounInfo.UsbOnly));

    /// <summary>One poll of the last slot has to say which kind of record it was for.</summary>
    [Fact]
    public void DeferredResultTagsDoNotCollide()
    {
        var tags = Enumerable.Range(0, CsLimits.MaxBindings)
            .Concat(Enumerable.Range(0, CsLimits.MaxDisplayPages).Select(i => CsLimits.LastSlotDisplayFlag | i))
            .Concat(Enumerable.Range(0, CsLimits.MaxMacros).Select(i => CsLimits.LastSlotMacroFlag | i))
            .Concat(Enumerable.Range(0, CsLimits.MaxMacros).Select(i => CsLimits.LastSlotAutoFlag | i))
            .Concat(Enumerable.Range(0, CsLimits.MaxIrCommands).Select(i => CsLimits.LastSlotIrFlag | i)).ToList();
        Assert.Equal(tags.Count, tags.Distinct().Count());
    }
}
