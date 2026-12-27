using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>The main output switch and count, after the Mac's OutputBlockTests.</summary>
public class OutputBlockTests
{
    private static readonly byte Pwm = PinIO.OutputTypePwm, I2s = PinIO.OutputTypeI2s;

    [Theory]
    [InlineData(0x02, 4, true, true, 2)]
    [InlineData(0x83, 4, true, false, 3)]
    [InlineData(0x00, 4, true, true, 4)]    // a record from before the setting
    [InlineData(0x07, 4, true, true, 4)]    // past the board
    [InlineData(0x83, 2, false, true, 2)]   // RP2040 has no switch
    public void ByteDecodes(byte raw, int slots, bool hasSwitch, bool on, int count) =>
        Assert.Equal(new OutputBlock(on, count), OutputBlock.FromRaw(raw, slots, hasSwitch));

    [Fact]
    public void UsesCountedSlotsWhileOn()
    {
        var b = new OutputBlock(true, 2);
        Assert.True(b.Uses(1));
        Assert.False(b.Uses(2));
        Assert.False((b with { On = false }).Uses(0));
    }

    private static PinClaim Claim(byte pin, PinFunction f, int index = 0, CsType type = 0) =>
        new(pin, (byte)f, (byte)index, true, 0, (byte)type);

    private static OutputStartContext Context(bool on = true, int count = 4, params PinClaim[] claims) => new(
        new OutputBlock(on, count), [0, 0, 0, 0], [6, 7, 8, 9], [7, 6, 9, 8], claims, new PinNaming(), [14, 15], false, false);

    private static string[] Texts(OutputStartContext c, int count, bool on = true) =>
        c.Problems(new OutputBlock(on, count)).Select(p => p.Named).ToArray();

    [Fact]
    public void ProblemsNamePinAndHolder()
    {
        var c = Context(count: 2, claims: [Claim(6, PinFunction.Output), Claim(7, PinFunction.Output, 1), Claim(8, PinFunction.AdatTx), Claim(9, PinFunction.UartCtrl)]);
        Assert.Equal(["Output 3: GPIO 8 is held by ADAT Output"], Texts(c, 3));
        Assert.Equal(2, Texts(c, 4).Length);
        Assert.Empty(Texts(c, 1));              // lowering is never refused
        Assert.Empty(Texts(c, 4, on: false));   // nothing starts
    }

    /// <summary>Two slots that start together are checked against each other.</summary>
    [Fact]
    public void StartingSlotsAreOneUnit()
    {
        var c = Context(on: false) with { Pins = [6, 6, 8, 9] };
        Assert.Equal(["Output 2: GPIO 6 is also set on Output 1"], Texts(c, 4));
        Assert.Empty(Texts(c, 1));
    }

    [Fact]
    public void ClockPairIsCheckedWhenASlotBringsItUp()
    {
        var c = Context(on: false, claims: Claim(15, PinFunction.ControlSurface, 2)) with { Types = [I2s, 0, 0, 0] };
        Assert.Equal(["I2S clock pin GPIO 15 is held by Control Surface 3"], Texts(c, 1));
        Assert.Empty(Texts(c with { I2sInputOn = true }, 1));   // the I2S input runs the pair already
        Assert.Equal(["I2S clock pin GPIO 14 is also set on Output 2"], Texts(c with { Claims = [], Pins = [6, 14, 8, 9] }, 2));
    }

    [Fact]
    public void PwmRules()
    {
        var c = Context(on: false) with { Types = [Pwm, Pwm, 0, 0] };
        // Factory pins: 6/7 and 7/6 are the same pair.
        Assert.Empty(Texts(c, 1));
        Assert.NotEmpty(Texts(c, 2));
        Assert.Empty(Texts(c with { Pins = [6, 8, 8, 9], PinsR = [7, 9, 9, 8] }, 2));
        c = c with { Pins = [6, 22, 8, 9], PinsR = [7, 23, 9, 8] };
        Assert.Equal(["Output 2: GPIO 22/23 use the same PWM hardware as Output 1"], Texts(c, 2));
        Assert.Equal(["Output 1: GPIO 6/7 use the same PWM hardware as Control Surface 1 on GPIO 22"],
            Texts(c with { Claims = [Claim(22, PinFunction.ControlSurface, 0, CsType.LedPwm)] }, 1));
        Assert.Equal(["Output 1: PWM needs an output latency of 3 ms or more"], Texts(c with { LatencyBarsPwm = true }, 1));
    }

    [Fact]
    public void RefusalMessages()
    {
        var two = new OutputBlock(true, 2);
        var held = Context(on: false, count: 2, claims: Claim(6, PinFunction.AdatTx)).Problems(two);
        Assert.Equal("Can't enable the main outputs. Output 1: GPIO 6 is held by ADAT Output",
            OutputBlock.RefusalMessage(PinIO.PinConfigPinInUse, two, true, held));
        Assert.Equal("Can't use 3 outputs: a pin it needs is in use",
            OutputBlock.RefusalMessage(PinIO.PinConfigPinInUse, two with { Count = 3 }, false, []));
        Assert.Contains("3 ms", OutputBlock.RefusalMessage(PinIO.PinConfigOutputActive, two, true, []));
        Assert.Contains("did not answer", OutputBlock.RefusalMessage(PinIO.NoAnswer, two, true, held));
    }

    [Fact]
    public void NoticeWhenNothingPlays()
    {
        var off = new OutputBlock(false, 4);
        Assert.Null(OutputBlock.NothingPlays(off with { On = true }, true, false, 96000));
        Assert.True(OutputBlock.NothingPlays(off, true, false, 48000)!.Value.Silent);
        Assert.False(OutputBlock.NothingPlays(off, true, true, 48000)!.Value.Silent);
        var high = OutputBlock.NothingPlays(off, true, true, 88200)!.Value;
        Assert.True(high.Silent);
        Assert.Contains("88.2 kHz", high.Text);
    }
}
