using DSPiConsole.Core.Models;
using static DSPiConsole.Core.Models.PinIO;

namespace DSPiConsole.Core.Tests;

/// <summary>A device that follows the 1.1.7 pin rules closely enough to show order
/// bugs: a function holds its pins only while in use, a store never conflicts,
/// a start or a move of a running function does. Input blocks hold their pins
/// while on, selected or not, and the source switch needs no pin. RP2350 shape: four slots,
/// each with a stored right pin that a PWM slot claims along with its data pin.
/// Ported from the Mac's FakePinDevice (PinIOApplyTests.swift).</summary>
internal sealed class FakePinDevice : IPinIODevice
{
    public PinIOConfig C;
    /// <summary>True: a switch to PWM is refused with VC_ERR_STATE (a sub-3 ms latency).</summary>
    public bool PwmBarred;
    /// <summary>Ops answered INVALID_PIN whatever the state.</summary>
    public List<PinIOOp> Refuse = [];
    /// <summary>Pins reported as claimed by something outside this model.</summary>
    public HashSet<byte> ForeignClaims = [];
    public List<PinIOOp> Log { get; } = [];
    /// <summary>Output type, input source and clock mode switches are only queued, as
    /// on the device: they land when the caller waits for them.</summary>
    private readonly List<PinIOOp> _pending = [];
    /// <summary>False: a queued switch never lands (a wedged main loop).</summary>
    public bool AppliesQueued = true;

    public static readonly HashSet<byte> Valid =
        [.. Enumerable.Range(0, 23).Select(i => (byte)i), 26, 27, 28, 29];

    public FakePinDevice(PinIOConfig c) { C = c.Clone(); }

    private bool Used(int s) => C.OutputsOn != false && s < C.OutputCount!.Value;
    private bool AnyI2s => Enumerable.Range(0, 4).Any(s => Used(s) && C.SlotTypes![s] == 1);
    private int Pair => C.ClockPinMode == ClockPinModeSplit && C.ClockMode == ClockModeSlave ? 1 : 0;
    private bool ClocksRun => AnyI2s || C.I2sEnabled == true;
    private bool SpdifHeld(int i) => C.SpdifEnabled == true && i < C.SpdifCount!.Value;
    private int? SpdifSourceIndex => C.InputSource!.Value switch
    {
        InputSourceSpdif => 0,
        >= InputSourceSpdif2 and <= InputSourceSpdif4 => C.InputSource!.Value - InputSourceSpdif2 + 1,
        _ => null,
    };

    private static byte Plus1(byte p) => (byte)(p + 1);

    /// <summary>Active claims as (owner, pin).</summary>
    public List<(string Owner, byte Pin)> Active()
    {
        var o = new List<(string, byte)>();
        for (int i = 0; i < C.OutputPins!.Length; i++)
        {
            if (!Used(i)) continue;
            o.Add(($"out{i}", C.OutputPins[i]));
            if (C.SlotTypes![i] == OutputTypePwm) o.Add(($"out{i}", C.OutputPinsR![i]));
        }
        if (ClocksRun) { var b = C.BckPins![Pair]; o.Add(($"bck{Pair}", b)); o.Add(($"bck{Pair}", Plus1(b))); }
        if (C.MckEnabled == true) o.Add(("mck", C.MckPin!.Value));
        for (int i = 0; i < C.SpdifPins!.Length; i++) if (SpdifHeld(i)) o.Add(($"spdif{i}", C.SpdifPins[i]));
        if (C.I2sEnabled == true)
            for (int p = 0; p < C.I2sChannels!.Value / 2; p++) o.Add(($"i2s{p}", C.I2sRxPins![p]));
        if (C.AdatEnabled == true) o.Add(("adat", C.AdatPin!.Value));
        if (C.AdatInEnabled == true) o.Add(("adatIn", C.AdatInPin!.Value));
        return o;
    }

    private bool Held(byte pin, string me, string? owner = null) =>
        ForeignClaims.Contains(pin) || Active().Any(a => a.Pin == pin && a.Owner != me && (owner is null || a.Owner == owner));

    /// <summary>A claim-mode check of <paramref name="pins"/> for <paramref name="me"/>.</summary>
    private byte Claim(IEnumerable<byte> pins, string me)
    {
        var list = pins.ToList();
        if (!list.All(Valid.Contains)) return PinConfigInvalidPin;
        return list.Any(p => Held(p, me)) ? PinConfigPinInUse : PinConfigSuccess;
    }

    private static byte Store(IEnumerable<byte> pins) =>
        pins.All(Valid.Contains) ? PinConfigSuccess : PinConfigInvalidPin;

    public byte Perform(PinIOOp op)
    {
        Log.Add(op);
        if (Refuse.Contains(op)) return PinConfigInvalidPin;
        // The firmware compares a queued kind with the LIVE value: a SET equal
        // to it answers OK and changes nothing, leaving any queued switch.
        switch (op)
        {
            case PinIOOp.SlotType(var slot, var t) when t == C.SlotTypes![slot]: return 0;
            case PinIOOp.OutputsEnable(var on) when on == C.OutputsOn: return 0;
            case PinIOOp.OutputCount(var n) when n == C.OutputCount: return 0;
            case PinIOOp.InputSource(var src) when src == C.InputSource: return 0;
        }
        byte s = Verdict(op);
        if (s != PinConfigSuccess) return s;
        if (PinIOApply.IsDeferred(op)) _pending.Add(op); else Commit(op);
        return s;
    }

    public bool WaitForApply(PinIOOp op)
    {
        if (!AppliesQueued) return false;
        int i = _pending.IndexOf(op);
        if (i >= 0) { var p = _pending[i]; _pending.RemoveAt(i); Commit(p); }
        return true;
    }

    private byte Verdict(PinIOOp op)
    {
        switch (op)
        {
            case PinIOOp.OutputPin(var i, var p):
                if (!Used(i)) return Store([p]);
                if (C.SlotTypes![i] != OutputTypePwm) return Claim([p], $"out{i}");
                return Claim([p, Partner(p, C.OutputPinsR![i])], $"out{i}");
            case PinIOOp.OutputPinR(var i, var p):
                if (p == C.OutputPinsR![i]) return 0;
                if (!PwmPinsPair(C.OutputPins![i], p)) return PinConfigInvalidPin;
                return Used(i) && C.SlotTypes![i] == OutputTypePwm ? Claim([p], $"out{i}") : Store([p]);
            case PinIOOp.OutputsEnable(var on): return on ? StartSlots(true, C.OutputCount!.Value) : (byte)0;
            case PinIOOp.OutputCount(var n): return n is < 1 or > 4 ? PinConfigInvalidParam : StartSlots(C.OutputsOn!.Value, n);
            case PinIOOp.SlotType(var s, _) when !Used(s): return 0;
            case PinIOOp.PwmLevel(_, var l): return l <= PwmLevelHigh ? (byte)0 : PinConfigInvalidParam;
            case PinIOOp.SlotType(var s, OutputTypePwm):
            {
                if (PwmBarred) return PinConfigOutputActive;
                byte l = C.OutputPins![s], r = C.OutputPinsR![s];
                if (!PwmPinsPair(l, r)) return PinConfigInvalidPin;
                return Claim([l, r], $"out{s}");
            }
            case PinIOOp.BckPin(var r, var p):
                if (AnyI2s && r == Pair) return PinConfigOutputActive;
                return ClocksRun && r == Pair ? Claim([p, Plus1(p)], $"bck{r}") : Store([p, Plus1(p)]);
            case PinIOOp.SlotType(_, var t):
            {
                if (!(t == 1 && !ClocksRun)) return PinConfigSuccess;
                var b = C.BckPins![Pair];
                return Claim([b, Plus1(b)], $"bck{Pair}");
            }
            case PinIOOp.InputSource(var s):
                // No pin check; a source whose block is off is VC_ERR_STATE.
                return s switch
                {
                    InputSourceI2s => C.I2sEnabled == true ? (byte)0 : PinConfigOutputActive,
                    InputSourceAdat => C.AdatInEnabled == true ? (byte)0 : PinConfigOutputActive,
                    InputSourceSpdif => SpdifHeld(0) ? (byte)0 : PinConfigOutputActive,
                    >= InputSourceSpdif2 and <= InputSourceSpdif4 =>
                        SpdifHeld(s - InputSourceSpdif2 + 1) ? (byte)0 : PinConfigOutputActive,
                    _ => 0,
                };
            case PinIOOp.MckEnable(var on): return on ? Claim([C.MckPin!.Value], "mck") : (byte)0;
            case PinIOOp.MckPin(var p): return C.MckEnabled == true ? PinConfigOutputActive : Store([p]);
            case PinIOOp.SpdifPin(var i, var p): return SpdifHeld(i) ? Claim([p], $"spdif{i}") : Store([p]);
            case PinIOOp.SpdifEnable(var on):
                if (!on) return SpdifSourceIndex is not null ? PinConfigOutputActive : (byte)0;
                return ClaimSpdif(0, C.SpdifCount!.Value);
            case PinIOOp.SpdifCount(var n):
                if (n < 1 || n > 4) return PinConfigInvalidParam;
                if (SpdifSourceIndex is int src && src >= n) return PinConfigOutputActive;
                return C.SpdifEnabled == true && n > C.SpdifCount!.Value ? ClaimSpdif(C.SpdifCount!.Value, n) : (byte)0;
            case PinIOOp.I2sEnable(var on):
                if (!on) return C.InputSource == InputSourceI2s ? PinConfigOutputActive : (byte)0;
                for (int p = 0; p < C.I2sChannels!.Value / 2; p++)
                    if (Claim([C.I2sRxPins![p]], $"i2s{p}") != 0) return PinConfigPinInUse;
                return ClocksRun ? PinConfigSuccess : Claim([C.BckPins![Pair], Plus1(C.BckPins![Pair])], $"bck{Pair}");
            case PinIOOp.I2sRxPin(var p, var g):
            {
                bool inUse = C.I2sEnabled == true && p < C.I2sChannels!.Value / 2;
                return inUse ? Claim([g], $"i2s{p}") : Store([g]);
            }
            case PinIOOp.I2sChannels(var n):
                if (!(C.I2sEnabled == true && n > C.I2sChannels!.Value)) return 0;
                for (int p = C.I2sChannels!.Value / 2; p < n / 2; p++)
                    if (Claim([C.I2sRxPins![p]], $"i2s{p}") != 0) return PinConfigPinInUse;
                return 0;
            case PinIOOp.AdatPin(var p): return C.AdatEnabled == true ? Claim([p], "adat") : Store([p]);
            case PinIOOp.AdatEnable(var on): return on ? Claim([C.AdatPin!.Value], "adat") : (byte)0;
            case PinIOOp.AdatInPin(AdatInputPinUnset): return C.AdatInEnabled == true ? PinConfigOutputActive : PinConfigSuccess;
            case PinIOOp.AdatInPin(var p): return C.AdatInEnabled == true ? Claim([p], "adatIn") : Store([p]);
            case PinIOOp.AdatInEnable(var on):
                if (!on) return C.InputSource == InputSourceAdat ? PinConfigOutputActive : (byte)0;
                return Claim([C.AdatInPin!.Value], "adatIn");
            default: return 0;   // clock pin mode, clock mode, MCK multiplier, I2S rate, ADAT input clock mode
        }
    }

    /// <summary>Every slot that would start, claimed as one unit with the clock pair it brings up.</summary>
    private byte StartSlots(bool on, int count)
    {
        var starting = Enumerable.Range(0, 4).Where(s => on && s < count && !Used(s)).ToList();
        var pins = new List<byte>();
        foreach (var s in starting)
        {
            pins.Add(C.OutputPins![s]);
            if (C.SlotTypes![s] != OutputTypePwm) continue;
            if (PwmBarred) return PinConfigOutputActive;
            if (!PwmPinsPair(C.OutputPins[s], C.OutputPinsR![s])) return PinConfigInvalidPin;
            pins.Add(C.OutputPinsR[s]);
        }
        if (!ClocksRun && starting.Any(s => C.SlotTypes![s] == 1)) pins.AddRange([C.BckPins![Pair], Plus1(C.BckPins[Pair])]);
        return pins.Distinct().Count() == pins.Count ? Claim(pins, "starting") : PinConfigPinInUse;
    }

    /// <summary>Inputs in [from, to) claimed as one unit: all or nothing.</summary>
    private byte ClaimSpdif(int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            var s = Claim([C.SpdifPins![i]], $"spdif{i}");
            if (s != 0) return s;
        }
        return 0;
    }

    private void Commit(PinIOOp op)
    {
        switch (op)
        {
            case PinIOOp.SlotType(var s, var t): C.SlotTypes![s] = t; break;
            case PinIOOp.OutputPin(var i, var p):
                C.OutputPins![i] = p;
                C.OutputPinsR![i] = Partner(p, C.OutputPinsR[i]);
                break;
            case PinIOOp.OutputPinR(var i, var p): C.OutputPinsR![i] = p; break;
            case PinIOOp.PwmLevel(var i, var l): C.PwmLevels![i] = l; break;
            case PinIOOp.OutputsEnable(var e): C.OutputsOn = e; break;
            case PinIOOp.OutputCount(var n): C.OutputCount = n; break;
            case PinIOOp.BckPin(var r, var p): C.BckPins![r] = p; break;
            case PinIOOp.ClockPinMode(var m): C.ClockPinMode = m; break;
            case PinIOOp.ClockMode(var m): C.ClockMode = m; break;
            case PinIOOp.MckEnable(var e): C.MckEnabled = e; break;
            case PinIOOp.MckPin(var p): C.MckPin = p; break;
            case PinIOOp.MckMultiplier(var m): C.MckMultiplier = m; break;
            case PinIOOp.SpdifPin(var i, var p): C.SpdifPins![i] = p; break;
            case PinIOOp.SpdifEnable(var e): C.SpdifEnabled = e; break;
            case PinIOOp.SpdifCount(var n): C.SpdifCount = n; break;
            case PinIOOp.I2sEnable(var e): C.I2sEnabled = e; break;
            case PinIOOp.I2sChannels(var n): C.I2sChannels = n; break;
            case PinIOOp.I2sRxPin(var i, var p): C.I2sRxPins![i] = p; break;
            case PinIOOp.I2sRate(var r): C.I2sRate = r; break;
            case PinIOOp.InputSource(var s): C.InputSource = s; break;
            case PinIOOp.AdatPin(var p): C.AdatPin = p; break;
            case PinIOOp.AdatEnable(var e): C.AdatEnabled = e; break;
            case PinIOOp.AdatInPin(var p): C.AdatInPin = p; break;
            case PinIOOp.AdatInClockMode(var m): C.AdatInClockMode = m; break;
            case PinIOOp.AdatInEnable(var e): C.AdatInEnabled = e; break;
        }
    }

    /// <summary>Firmware pin_pwm_partner: keep a right pin that still pairs, else the other channel.</summary>
    private static byte Partner(byte l, byte r) => PwmPinsPair(l, r) ? r : (byte)(l ^ 1);

    private ulong FreeMask(string me) =>
        Valid.Where(p => !Held(p, me)).Aggregate(0UL, (m, p) => m | (1UL << p));

    public ulong? FreeMaskForOutput(int outputIndex) => FreeMask($"out{outputIndex}");
    public ulong? FreeMaskForSpdifInput(int spdifInput) => FreeMask($"spdif{spdifInput}");
    public ulong? FreeMaskForI2sPair(int i2sPair) => FreeMask($"i2s{i2sPair}");

    /// <summary>Active claims plus every stored pin of a function that is off.</summary>
    public IReadOnlySet<byte>? ClaimedPins()
    {
        var s = new HashSet<byte>(Active().Select(a => a.Pin));
        s.UnionWith(ForeignClaims);
        s.UnionWith(C.OutputPins!);
        s.UnionWith(C.OutputPinsR!);
        foreach (var b in C.BckPins!) { s.Add(b); s.Add(Plus1(b)); }
        s.Add(C.MckPin!.Value);
        s.UnionWith(C.SpdifPins!);
        s.UnionWith(C.I2sRxPins!);
        s.Add(C.AdatPin!.Value);
        if (C.AdatInPin!.Value != AdatInputPinUnset) s.Add(C.AdatInPin.Value);
        return s;
    }

    public string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins) => "held";
}

/// <summary>The multi-pin apply routine against a fake device. Ported from the Mac's
/// PinIOApplyTests; no device needed.</summary>
public class PinIOApplyTests
{
    /// <summary>A quiet RP2350: four S/PDIF slots on 6-9 with the default right pins, clocks idle.</summary>
    private static PinIOConfig Base() => new()
    {
        SlotTypes = [0, 0, 0, 0], OutputPins = [6, 7, 8, 9], OutputPinsR = [7, 6, 9, 8],
        PwmLevels = [2, 2, 2, 2], OutputsOn = true, OutputCount = 4,
        BckPins = [14, 26], ClockPinMode = ClockPinModeUnified, ClockMode = ClockModeMaster,
        MckEnabled = false, MckPin = 13, MckMultiplier = 0,
        SpdifPins = [5, 20, 21, 22], SpdifEnabled = true, SpdifCount = 1, I2sEnabled = false,
        I2sChannels = 2, I2sRxPins = [1, 2, 3, 4], I2sRate = 48000, InputSource = InputSourceUsb,
        AdatPin = 12, AdatEnabled = false, AdatInPin = AdatInputPinUnset, AdatInClockMode = 0, AdatInEnabled = false,
    };

    private static PinIOApply Apply(FakePinDevice dev, PinIOConfig target)
    {
        var r = new PinIOApply(dev, dev.C, target);
        r.Run();
        return r;
    }

    private static int First(FakePinDevice dev, PinIOOp op) => dev.Log.IndexOf(op);
    private static int Last(FakePinDevice dev, PinIOOp op) => dev.Log.LastIndexOf(op);

    /// <summary>Asserts both ops were logged and <paramref name="a"/> came first.</summary>
    private static void AssertBefore(int a, int b)
    {
        Assert.True(a >= 0, "first op not logged");
        Assert.True(b >= 0, "second op not logged");
        Assert.True(a < b, $"expected {a} < {b}");
    }

    /// <summary>The old order set the slot type first, which start-checks the OLD
    /// clock pair; here the pair is stored before the slot goes to I2S.</summary>
    [Fact]
    public void ClockPinsBeforeSlotType()
    {
        var cur = Base();
        cur.SpdifCount = 2;
        cur.SpdifPins = [5, 14, 21, 22];          // S/PDIF 2 holds GPIO 14
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SlotTypes = [1, 0, 0, 0];
        tgt.BckPins = [16, 26];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([16, 26], dev.C.BckPins);
        Assert.Equal([1, 0, 0, 0], dev.C.SlotTypes);
        AssertBefore(First(dev, new PinIOOp.BckPin(0, 16)), First(dev, new PinIOOp.SlotType(0, 1)));
    }

    /// <summary>The device takes "no pin" only while the input is off.</summary>
    [Fact]
    public void AnAdatInputGoesBackToNoPin()
    {
        var cur = Base();
        (cur.AdatInPin, cur.AdatInEnabled) = (20, true);
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        (tgt.AdatInPin, tgt.AdatInEnabled) = (AdatInputPinUnset, false);
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.Equal(AdatInputPinUnset, dev.C.AdatInPin);
        AssertBefore(First(dev, new PinIOOp.AdatInEnable(false)), First(dev, new PinIOOp.AdatInPin(AdatInputPinUnset)));
    }

    /// <summary>Moving the clock pair the I2S outputs run on parks them on S/PDIF.</summary>
    [Fact]
    public void ClockPinChangeWhileSlotsStayI2S()
    {
        var cur = Base();
        cur.SlotTypes = [1, 1, 0, 0];
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.BckPins = [16, 26];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([16, 26], dev.C.BckPins);
        Assert.Equal([1, 1, 0, 0], dev.C.SlotTypes);
    }

    /// <summary>The I2S block switches on once its data pins are in place, then the
    /// source follows.</summary>
    [Fact]
    public void SourceAfterRxPins()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifPins = [19, 20, 21, 22];          // S/PDIF 1 leaves GPIO 5
        tgt.I2sRxPins = [5, 2, 3, 4];              // I2S data takes it
        tgt.I2sEnabled = true;
        tgt.InputSource = InputSourceI2s;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.True(dev.C.I2sEnabled);
        Assert.Equal(InputSourceI2s, dev.C.InputSource);
        AssertBefore(First(dev, new PinIOOp.I2sEnable(true)), First(dev, new PinIOOp.InputSource(InputSourceI2s)));
        Assert.Equal((byte)5, dev.C.I2sRxPins![0]);
        Assert.Equal((byte)19, dev.C.SpdifPins![0]);
    }

    /// <summary>Two running outputs swapping pins go through an unclaimed temp pin.</summary>
    [Fact]
    public void OutputSwapRoutesThroughUnclaimedPin()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputPins = [7, 6, 8, 9];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([7, 6, 8, 9], dev.C.OutputPins);
        Assert.Single(r.Notes);
        // The temp pin had no claim of any kind, stored ones included.
        var temps = dev.Log.OfType<PinIOOp.OutputPin>().Select(o => o.Pin).Where(p => p != 6 && p != 7).ToList();
        Assert.Single(temps);
        Assert.DoesNotContain(temps[0], new FakePinDevice(cur).ClaimedPins()!);
    }

    /// <summary>An input in the swap takes the temp pin, since it drives nothing.</summary>
    [Fact]
    public void SwapWithInputMovesTheInput()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputPins = [5, 7, 8, 9];
        tgt.SpdifPins = [6, 20, 21, 22];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal((byte)5, dev.C.OutputPins![0]);
        Assert.Equal((byte)6, dev.C.SpdifPins![0]);
        // Only the input visited a pin outside the two being swapped.
        var detours = dev.Log.Where(op => op switch
        {
            PinIOOp.SpdifPin(0, var p) => p != 5 && p != 6,
            PinIOOp.OutputPin(0, var p) => p != 5 && p != 6,
            _ => false,
        }).ToList();
        Assert.Single(detours);   // one visit to the temp pin
        Assert.All(detours, d => Assert.IsType<PinIOOp.SpdifPin>(d));
    }

    /// <summary>No unclaimed pin for an output-only swap: nothing moves, the user is told.</summary>
    [Fact]
    public void SwapWithNoEligiblePinStops()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        dev.ForeignClaims = [.. FakePinDevice.Valid.Except([(byte)6, (byte)7])];
        var tgt = cur.Clone();
        tgt.OutputPins = [7, 6, 8, 9];
        var r = Apply(dev, tgt);
        Assert.Equal([6, 7, 8, 9], dev.C.OutputPins);
        Assert.NotEmpty(r.Problems);
        Assert.Contains(r.Notes, n => n.Contains("by hand"));
    }

    /// <summary>The second move of a swap is refused: the first goes back.</summary>
    [Fact]
    public void SwapRollsBackWhenTheSecondMoveFails()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        dev.Refuse = [new PinIOOp.OutputPin(1, 6)];
        var tgt = cur.Clone();
        tgt.OutputPins = [7, 6, 8, 9];
        var r = Apply(dev, tgt);
        Assert.Equal([6, 7, 8, 9], dev.C.OutputPins);
        Assert.NotEmpty(r.Problems);
    }

    /// <summary>Slot 1 PWM output on PWM slice 5 (GPIO 10/11), the rest S/PDIF.</summary>
    private static PinIOConfig PwmBase()
    {
        var c = Base();
        c.SlotTypes = [OutputTypePwm, 0, 0, 0];
        c.OutputPins = [10, 7, 8, 9];
        c.OutputPinsR = [11, 6, 9, 8];
        return c;
    }

    /// <summary>The data pin moves first (dragging the right pin), then the switch claims the pair.</summary>
    [Fact]
    public void PwmSwitchMovesPinsThenClaimsPair()
    {
        var dev = new FakePinDevice(Base());
        var tgt = Base();
        tgt.SlotTypes = [OutputTypePwm, 0, 0, 0];
        tgt.OutputPins = [10, 7, 8, 9];
        tgt.OutputPinsR = [11, 6, 9, 8];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([OutputTypePwm, 0, 0, 0], dev.C.SlotTypes);
        Assert.Equal([10, 7, 8, 9], dev.C.OutputPins);
        Assert.Equal([11, 6, 9, 8], dev.C.OutputPinsR);
        AssertBefore(First(dev, new PinIOOp.OutputPin(0, 10)), First(dev, new PinIOOp.SlotType(0, OutputTypePwm)));
    }

    /// <summary>The default right pin of slot 1 is slot 2's live data pin: the switch is refused.</summary>
    [Fact]
    public void PwmSwitchRefusedOnHeldRightPin()
    {
        var dev = new FakePinDevice(Base());
        var tgt = Base();
        tgt.SlotTypes = [OutputTypePwm, 0, 0, 0];
        var r = Apply(dev, tgt);
        Assert.Equal([0, 0, 0, 0], dev.C.SlotTypes);
        Assert.True(r.Problems.Any(p => p.StartsWith("Output 1 switch to PWM rejected by the device (pin already in use)")),
            string.Join(" | ", r.Problems));
    }

    /// <summary>A latency below 3 ms bars PWM (VC_ERR_STATE); the reason names the latency.</summary>
    [Fact]
    public void PwmSwitchRefusedByLatency()
    {
        var dev = new FakePinDevice(Base()) { PwmBarred = true };
        var tgt = Base();
        tgt.SlotTypes = [OutputTypePwm, 0, 0, 0];
        tgt.OutputPins = [10, 7, 8, 9];
        tgt.OutputPinsR = [11, 6, 9, 8];
        var r = Apply(dev, tgt);
        Assert.Equal([0, 0, 0, 0], dev.C.SlotTypes);
        Assert.Contains(r.Problems, p => p.Contains("output latency of 3 ms"));
    }

    /// <summary>Moving a running PWM pair parks the slot on S/PDIF and switches it back after.</summary>
    [Fact]
    public void PwmPairMoveParksAndRestores()
    {
        var dev = new FakePinDevice(PwmBase());
        var tgt = PwmBase();
        tgt.OutputPins = [18, 7, 8, 9];
        tgt.OutputPinsR = [19, 6, 9, 8];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([OutputTypePwm, 0, 0, 0], dev.C.SlotTypes);
        Assert.Equal((byte)18, dev.C.OutputPins![0]);
        Assert.Equal((byte)19, dev.C.OutputPinsR![0]);
        int park = First(dev, new PinIOOp.SlotType(0, OutputTypeSpdif));
        AssertBefore(park, First(dev, new PinIOOp.OutputPin(0, 18)));
        AssertBefore(First(dev, new PinIOOp.OutputPin(0, 18)), Last(dev, new PinIOOp.SlotType(0, OutputTypePwm)));
    }

    /// <summary>Swapping the pair's channels (right pin to the even GPIO) is a right-pin move only.</summary>
    [Fact]
    public void PwmChannelSwap()
    {
        var dev = new FakePinDevice(PwmBase());
        var tgt = PwmBase();
        tgt.OutputPins = [11, 7, 8, 9];
        tgt.OutputPinsR = [10, 6, 9, 8];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([OutputTypePwm, 0, 0, 0], dev.C.SlotTypes);
        Assert.Equal((byte)11, dev.C.OutputPins![0]);
        Assert.Equal((byte)10, dev.C.OutputPinsR![0]);
    }

    /// <summary>A right pin outside the left pin's slice is refused with its own reason.</summary>
    [Fact]
    public void RightPinThatDoesNotPairIsReported()
    {
        var dev = new FakePinDevice(Base());
        var tgt = Base();
        tgt.OutputPinsR = [18, 6, 9, 8];
        var r = Apply(dev, tgt);
        Assert.Equal((byte)7, dev.C.OutputPinsR![0]);
        Assert.Contains(r.Problems, p => p.Contains("not the PWM partner of the left pin"));
    }

    /// <summary>Levels apply after the types; a level past High is refused.</summary>
    [Fact]
    public void PwmLevels()
    {
        var dev = new FakePinDevice(PwmBase());
        var tgt = PwmBase();
        tgt.PwmLevels = [PwmLevelLow, 2, 3, 2];
        var r = Apply(dev, tgt);
        Assert.Equal([PwmLevelLow, 2, 2, 2], dev.C.PwmLevels);
        Assert.Single(r.Problems);
        Assert.True(r.Problems[0].StartsWith("Output 3 PWM level rejected by the device (invalid value)"),
            string.Join(" | ", r.Problems));
    }

    /// <summary>Cutting the count below the input that is the source: the source steps
    /// aside first.</summary>
    [Fact]
    public void SourceStepsAsideBeforeItsInputIsCut()
    {
        var cur = Base();
        cur.SpdifCount = 2;
        cur.InputSource = InputSourceSpdif2;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifCount = 1;
        tgt.InputSource = InputSourceSpdif;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal(InputSourceSpdif, dev.C.InputSource);
        Assert.Equal(1, dev.C.SpdifCount);
    }

    /// <summary>Switching a whole block off under the source: it steps aside to the
    /// target source first, here I2S, whose block the target turns on, so
    /// it goes via USB and ends on I2S.</summary>
    [Fact]
    public void SourceLeavesABlockThatGoesOff()
    {
        var cur = Base();
        cur.InputSource = InputSourceSpdif;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifEnabled = false;
        tgt.I2sEnabled = true;
        tgt.InputSource = InputSourceI2s;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.False(dev.C.SpdifEnabled);
        Assert.Equal(InputSourceI2s, dev.C.InputSource);
        Assert.Equal(new PinIOOp.InputSource(InputSourceUsb), dev.Log.First());
    }

    /// <summary>A source switch into a block that is already on needs no pin at all,
    /// even while another function sits on a pin the block does not use.</summary>
    [Fact]
    public void SourceSwitchIntoAnOnBlockNeedsNoPins()
    {
        var cur = Base();
        cur.I2sEnabled = true;
        cur.SpdifCount = 3;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.InputSource = InputSourceSpdif3;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal([new PinIOOp.InputSource(InputSourceSpdif3)], dev.Log);
    }

    /// <summary>The I2S block claims its clock pair even with no I2S output: a held
    /// BCK pin refuses the switch and the source stays where it was.</summary>
    [Fact]
    public void I2SBlockOnRefusedOnHeldClockPin()
    {
        var cur = Base();
        cur.OutputPins = [6, 15, 8, 9];             // Output 2 sits on LRCLK
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.I2sEnabled = true;
        tgt.InputSource = InputSourceI2s;
        var r = Apply(dev, tgt);
        Assert.False(dev.C.I2sEnabled);
        Assert.Equal(InputSourceUsb, dev.C.InputSource);
        Assert.Contains(r.Problems, p => p.StartsWith("I2S input rejected"));
        Assert.Contains(r.Notes, n => n.Contains("stayed on USB"));
    }

    /// <summary>A count raise claims every new input as one unit: one held pin and the
    /// count stays where it was.</summary>
    [Fact]
    public void SpdifCountRaiseIsAllOrNothing()
    {
        var cur = Base();
        cur.SpdifPins = [5, 20, 7, 22];            // input 3 on Output 2's pin
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifCount = 4;
        var r = Apply(dev, tgt);
        Assert.Equal(1, dev.C.SpdifCount);
        Assert.Contains(r.Problems, p => p.StartsWith("S/PDIF input count rejected"));
    }

    /// <summary>While the block is off its count and pins are plain stores; the switch
    /// then claims them all at once.</summary>
    [Fact]
    public void SpdifCountAndPinsStoreWhileOffThenSwitchOn()
    {
        var cur = Base();
        cur.SpdifEnabled = false;
        cur.SpdifPins = [5, 6, 21, 22];            // input 2 stored on Output 1's pin
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifEnabled = true;
        tgt.SpdifCount = 2;
        tgt.SpdifPins = [5, 19, 21, 22];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.True(dev.C.SpdifEnabled);
        Assert.Equal(2, dev.C.SpdifCount);
        Assert.Equal((byte)19, dev.C.SpdifPins![1]);
        AssertBefore(First(dev, new PinIOOp.SpdifCount(2)), First(dev, new PinIOOp.SpdifEnable(true)));
    }

    /// <summary>A queued switch that never lands is reported, and the routine does not
    /// carry on as if it had.</summary>
    [Fact]
    public void QueuedSwitchThatNeverLandsIsReported()
    {
        var cur = Base();
        cur.SlotTypes = [1, 1, 0, 0];
        var dev = new FakePinDevice(cur) { AppliesQueued = false };
        var tgt = cur.Clone();
        tgt.BckPins = [16, 26];
        var r = Apply(dev, tgt);
        Assert.Contains(r.Problems, p => p.Contains("did not take effect"));
        Assert.Equal((byte)14, dev.C.BckPins![0]);   // the pair could not move under running clocks
    }

    /// <summary>With the I2S block on (not selected, no I2S output) the clock pair is in
    /// use, so an output swapping onto LRCLK while the pair moves onto the
    /// output's pin is broken through a temporary pin.</summary>
    [Fact]
    public void SwapWithClockPairWhileI2SBlockOn()
    {
        var cur = Base();
        cur.I2sEnabled = true;
        cur.OutputPins = [16, 7, 8, 9];
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.BckPins = [16, 26];
        tgt.OutputPins = [15, 7, 8, 9];
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal((byte)16, dev.C.BckPins![0]);
        Assert.Equal((byte)15, dev.C.OutputPins![0]);
    }

    /// <summary>A target that leaves the source alone keeps the playing input's block,
    /// as the firmware's restores do: the count is not cut below it.</summary>
    [Fact]
    public void LiveSourceKeepsItsBlock()
    {
        var cur = Base();
        cur.SpdifCount = 2;
        cur.InputSource = InputSourceSpdif2;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifCount = 1;
        tgt.InputSource = null;                     // Settings Revert leaves the source alone
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Equal(InputSourceSpdif2, dev.C.InputSource);
        Assert.Equal(2, dev.C.SpdifCount);
        Assert.Contains(r.Notes, n => n.Contains("S/PDIF input 2 stayed on"));
    }

    /// <summary>The same for an I2S source whose block the target switches off.</summary>
    [Fact]
    public void LiveI2SSourceKeepsItsBlock()
    {
        var cur = Base();
        cur.I2sEnabled = true;
        cur.InputSource = InputSourceI2s;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.I2sEnabled = false;
        tgt.InputSource = null;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.True(dev.C.I2sEnabled);
        Assert.Equal(InputSourceI2s, dev.C.InputSource);
    }

    /// <summary>A function that is off stores a held pin; enabling it there is refused and reported.</summary>
    [Fact]
    public void EnableOnHeldPinIsReported()
    {
        var cur = Base();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.MckEnabled = true;
        tgt.MckPin = 6;                             // Output 1 holds it
        var r = Apply(dev, tgt);
        Assert.Equal((byte)6, dev.C.MckPin);        // stored
        Assert.False(dev.C.MckEnabled);
        Assert.Contains(r.Problems, p => p.StartsWith("MCK enable"));
    }

    // Small checks of the port itself (not in the Swift tests).

    [Fact]
    public void CloneIsDeep()
    {
        var a = Base();
        var b = a.Clone();
        Assert.Equal(a, b);
        b.OutputPins![0] = 30;
        Assert.Equal((byte)6, a.OutputPins![0]);
        Assert.NotEqual(a, b);
    }

    // ── Main output switch and count ──

    /// <summary>Lowering the count frees pins before anything wants them, here for ADAT
    /// and for a PWM pair on slot 1's factory pins.</summary>
    [Fact]
    public void LowerCountFreesPinsFirst()
    {
        var cur = Base();
        cur.AdatEnabled = true;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputCount = 1;
        tgt.SlotTypes = [OutputTypePwm, 0, 0, 0];
        tgt.AdatPin = 8;
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.Equal(new PinIOOp.OutputCount(1), dev.Log[0]);
        Assert.Equal(OutputTypePwm, dev.C.SlotTypes![0]);
        Assert.Equal((byte)8, dev.C.AdatPin);
    }

    /// <summary>ADAT takes output 1's pin: the outputs go off first, and nothing visits a spare pin.</summary>
    [Fact]
    public void AdatTakesAMainOutputPin()
    {
        var dev = new FakePinDevice(Base());
        var tgt = Base();
        tgt.OutputsOn = false;
        tgt.AdatPin = 6;
        tgt.AdatEnabled = true;
        var r = Apply(dev, tgt);
        Assert.Empty(r.Problems);
        Assert.Empty(r.Notes);
        Assert.Equal([new PinIOOp.OutputsEnable(false), new PinIOOp.AdatPin(6), new PinIOOp.AdatEnable(true)], dev.Log);
    }

    /// <summary>And back: ADAT leaves the pin before the outputs start on it.</summary>
    [Fact]
    public void OutputsStartAfterAdatLeavesTheirPin()
    {
        var cur = Base();
        cur.OutputsOn = false;
        cur.AdatPin = 6;
        cur.AdatEnabled = true;
        var dev = new FakePinDevice(cur);
        var tgt = Base();
        tgt.AdatEnabled = true;
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.True(dev.C.OutputsOn);
        Assert.Equal((byte)12, dev.C.AdatPin);
        AssertBefore(First(dev, new PinIOOp.AdatPin(12)), First(dev, new PinIOOp.OutputsEnable(true)));
    }

    /// <summary>A raise is refused until the new slots' pins have moved, so types and pins are stored first.</summary>
    [Fact]
    public void RaiseStoresTheNewSlotsFirst()
    {
        var cur = Base();
        cur.OutputCount = 2;
        cur.OutputPins = [6, 7, 5, 5];              // 3 and 4 stored on S/PDIF 1's pin
        var dev = new FakePinDevice(cur);
        var tgt = Base();
        tgt.SlotTypes = [0, 0, OutputTypePwm, 1];
        tgt.OutputPins = [6, 7, 18, 9];
        tgt.OutputPinsR = [7, 6, 19, 8];
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.Equal(tgt, dev.C);
        Assert.DoesNotContain(new PinIOOp.SlotType(2, OutputTypeSpdif), dev.Log);   // a stopped slot is not parked
        Assert.Equal(new PinIOOp.OutputCount(4), dev.Log[^1]);
    }

    /// <summary>While off the count is a plain store, and the switch then claims every slot at once.</summary>
    [Fact]
    public void CountBeforeSwitchingOn()
    {
        var cur = Base();
        cur.OutputsOn = false;
        cur.OutputCount = 1;
        var dev = new FakePinDevice(cur);
        Assert.Empty(Apply(dev, Base()).Problems);
        Assert.Equal([new PinIOOp.OutputCount(4), new PinIOOp.OutputsEnable(true)], dev.Log);
    }

    /// <summary>A target without the two settings (an older file) leaves them alone and
    /// stores the pins of the slots that are not in use, held or not.</summary>
    [Fact]
    public void TargetWithoutTheSettingsKeepsThem()
    {
        var cur = Base();
        cur.OutputsOn = false;
        cur.OutputCount = 2;
        cur.AdatPin = 8;
        cur.AdatEnabled = true;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputsOn = null;
        tgt.OutputCount = null;
        tgt.OutputPins = [8, 7, 6, 9];
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.Equal([8, 7, 6, 9], dev.C.OutputPins);
        Assert.False(dev.C.OutputsOn);
        Assert.Equal(2, dev.C.OutputCount);
    }

    /// <summary>The I2S clock pins are locked only while an I2S output runs.</summary>
    [Fact]
    public void ClockPinsMoveUnderAStoppedI2SOutput()
    {
        var cur = Base();
        cur.OutputCount = 2;
        cur.SlotTypes = [0, 0, 1, 0];
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.BckPins = [16, 26];
        Assert.Empty(Apply(dev, tgt).Problems);
        Assert.Equal([new PinIOOp.BckPin(0, 16)], dev.Log);
    }

    /// <summary>Refusals: a held pin changes nothing, a barred PWM output names the latency.</summary>
    [Fact]
    public void RefusedStartIsReported()
    {
        var cur = Base();
        cur.OutputsOn = false;
        var dev = new FakePinDevice(cur) { ForeignClaims = [9] };
        var r = Apply(dev, Base());
        Assert.False(dev.C.OutputsOn);
        Assert.Equal(["Main outputs rejected by the device (pin already in use): held"], r.Problems);

        cur.OutputsOn = true;
        cur.OutputCount = 1;
        cur.SlotTypes = [0, OutputTypePwm, 0, 0];
        cur.OutputPins = [6, 18, 8, 9];
        cur.OutputPinsR = [7, 19, 9, 8];
        var barred = new FakePinDevice(cur) { PwmBarred = true };
        var tgt = cur.Clone();
        tgt.OutputCount = 2;
        var p = Apply(barred, tgt).Problems;
        Assert.Equal(1, barred.C.OutputCount);
        Assert.Contains("output latency of 3 ms", p[0]);
    }

    /// <summary>A refusal names who holds the pins, never the function being changed itself.</summary>
    [Fact]
    public void ARefusedOpKnowsItsOwnPins()
    {
        Assert.Equal((PinFunction.Output, 1), new PinIOOp.SlotType(1, OutputTypePwm).PinOwner);
        Assert.Equal((PinFunction.I2sClock, 1), new PinIOOp.BckPin(1, 26).PinOwner);
        Assert.Equal((PinFunction.AdatRx, 0), new PinIOOp.AdatInEnable(true).PinOwner);
        Assert.Null(new PinIOOp.OutputsEnable(true).PinOwner);
        // A slot's data pin and its PWM pair are one owner.
        var pair = new PinClaim(6, (byte)PinFunction.PwmOut, 1, true, 0, 0);
        Assert.True(pair.IsOwnedBy(PinFunction.Output, 1));
        Assert.False(pair.IsOwnedBy(PinFunction.Output, 0));
    }

    [Fact]
    public void PwmPairRule()
    {
        Assert.True(PwmPinsPair(10, 11));
        Assert.True(PwmPinsPair(11, 10));
        Assert.False(PwmPinsPair(10, 10));
        Assert.False(PwmPinsPair(11, 12));
        Assert.False(PwmPinsPair(6, 22));   // slice 3 vs slice 3, both even
        Assert.Equal(PwmSlice(6), PwmSlice(22));
    }
}

/// <summary>Bench checks of the multi-pin apply routine on a real board, ported in
/// name from the Mac's PinIOApplyBenchTests. They need a live DSPi and an
/// IPinIODevice adapter over the app's view model, which this test project does
/// not have yet, so they are skipped here.</summary>
public class PinIOApplyBenchTests
{
    private const string NeedsBoard =
        "Bench: needs a live DSPi and an IPinIODevice adapter over the view model (not in the Windows app yet).";

    /// <summary>Slot 1 running I2S, then the clock pair moved under it. The routine
    /// parks the slot on S/PDIF, waits for that switch to land, moves the pair
    /// and brings the slot back to I2S.</summary>
    [Fact(Skip = NeedsBoard)]
    public void ClockPairMovesUnderRunningI2S() { }

    /// <summary>Outputs 1 and 2 swap pins: an output-only swap, broken through a pin
    /// nothing claims, then swapped back.</summary>
    [Fact(Skip = NeedsBoard)]
    public void OutputSwapThroughFreePin() { }

    /// <summary>How long the device takes to apply a DAC mute config, against the
    /// 150 ms the app waits before it reads the config back.</summary>
    [Fact(Skip = NeedsBoard)]
    public void DacMuteApplyTime() { }
}
