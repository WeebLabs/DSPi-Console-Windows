using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public sealed class PinIOApplyTests
{
    private sealed class FakePinDevice : IPinIODevice
    {
        private static readonly HashSet<byte> Valid = new(
            Enumerable.Range(0, 23).Select(i => (byte)i).Concat(new byte[] { 26, 27, 28, 29 }));

        public PinIOConfig C;
        public bool PdmRunning;
        public bool AppliesQueued { get; set; } = true;
        public HashSet<byte> ForeignClaims { get; } = new();
        public List<PinIOOp> Log { get; } = new();
        private readonly List<PinIOOp> _pending = new();

        public FakePinDevice(PinIOConfig initial)
        {
            C = initial.Clone();
            PdmRunning = C.PdmEnabled == true;
        }

        private bool AnyI2S => C.SlotTypes?.Contains((byte)1) == true;
        private int Pair => (C.ClockPinMode == PinIOConfig.ClockPinModeSplit && C.ClockMode == PinIOConfig.ClockModeSlave) ? 1 : 0;
        private bool ClocksRun => AnyI2S || C.I2sEnabled == true;
        private bool SpdifHeld(int i) => C.SpdifEnabled == true && i < (C.SpdifCount ?? 1);

        private int? SpdifSourceIndex => C.InputSource switch
        {
            PinIOConfig.InputSourceSpdif => 0,
            PinIOConfig.InputSourceSpdif2 => 1,
            PinIOConfig.InputSourceSpdif3 => 2,
            PinIOConfig.InputSourceSpdif4 => 3,
            _ => null,
        };

        private List<(string Owner, byte Pin)> ActiveClaims()
        {
            var list = new List<(string, byte)>();
            if (C.OutputPins != null)
            {
                for (int i = 0; i < Math.Min(4, C.OutputPins.Length); i++)
                    list.Add(($"out{i}", C.OutputPins[i]));
                if (C.OutputPins.Length > 4 && (C.PdmEnabled == true || PdmRunning))
                    list.Add(("out4", C.OutputPins[4]));
            }
            if (ClocksRun && C.BckPins != null)
            {
                byte b = C.BckPins[Pair];
                list.Add(($"bck{Pair}", b));
                list.Add(($"bck{Pair}", (byte)(b + 1)));
            }
            if (C.MckEnabled == true && C.MckPin is { } mp) list.Add(("mck", mp));
            if (C.SpdifPins != null)
            {
                for (int i = 0; i < C.SpdifPins.Length; i++)
                    if (SpdifHeld(i)) list.Add(($"spdif{i}", C.SpdifPins[i]));
            }
            if (C.I2sEnabled == true && C.I2sRxPins != null)
            {
                int pairs = (C.I2sChannels ?? 2) / 2;
                for (int p = 0; p < pairs && p < C.I2sRxPins.Length; p++)
                    list.Add(($"i2s{p}", C.I2sRxPins[p]));
            }
            if (C.AdatEnabled == true && C.AdatPin is { } ap) list.Add(("adat", ap));
            if (C.AdatInEnabled == true && C.AdatInPin is { } aip) list.Add(("adatIn", aip));
            return list;
        }

        private bool IsHeld(byte pin, string except) =>
            ForeignClaims.Contains(pin) || ActiveClaims().Any(x => x.Pin == pin && x.Owner != except);

        private byte Claim(string me, params byte[] pins)
        {
            if (pins.Any(p => !Valid.Contains(p))) return PinIOApply.StatusInvalidPin;
            return pins.Any(p => IsHeld(p, me)) ? PinIOApply.StatusPinInUse : PinIOApply.StatusSuccess;
        }

        private static byte Store(params byte[] pins) =>
            pins.All(Valid.Contains) ? PinIOApply.StatusSuccess : PinIOApply.StatusInvalidPin;

        public byte Perform(PinIOOp op)
        {
            Log.Add(op);
            if (op.Kind == PinIOOpKind.SlotType && C.SlotTypes != null && op.ByteArg == C.SlotTypes[op.Index])
                return PinIOApply.StatusSuccess;
            if (op.Kind == PinIOOpKind.InputSource && op.IntArg == C.InputSource)
                return PinIOApply.StatusSuccess;

            byte s = Verdict(op);
            if (s != PinIOApply.StatusSuccess) return s;
            if (PinIOApply.IsDeferred(op)) _pending.Add(op);
            else Commit(op);
            return s;
        }

        public bool WaitForApply(PinIOOp op)
        {
            if (!AppliesQueued) return false;
            int idx = _pending.IndexOf(op);
            if (idx >= 0)
            {
                Commit(_pending[idx]);
                _pending.RemoveAt(idx);
            }
            return true;
        }

        public bool WaitForPdmStop()
        {
            PdmRunning = false;
            return true;
        }

        public ulong? FreeMaskForOutput(int outputIndex) => FreeMask($"out{outputIndex}");
        public ulong? FreeMaskForSpdif(int spdifInput) => FreeMask($"spdif{spdifInput}");
        public ulong? FreeMaskForI2sPair(int i2sPair) => FreeMask($"i2s{i2sPair}");

        private ulong FreeMask(string except)
        {
            ulong m = 0;
            foreach (byte p in Valid)
                if (!IsHeld(p, except)) m |= 1UL << p;
            return m;
        }

        public IReadOnlySet<byte>? ClaimedPins() =>
            new HashSet<byte>(ActiveClaims().Select(x => x.Pin).Concat(ForeignClaims));

        public string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins) => null;

        private byte Verdict(PinIOOp op)
        {
            switch (op.Kind)
            {
                case PinIOOpKind.OutputPin when op.Index == 4:
                    return PdmRunning ? PinIOApply.StatusOutputActive : Store(op.ByteArg);
                case PinIOOpKind.OutputPin:
                    return Claim($"out{op.Index}", op.ByteArg);
                case PinIOOpKind.PdmEnable:
                    return op.BoolArg ? Claim("out4", C.OutputPins![4]) : PinIOApply.StatusSuccess;
                case PinIOOpKind.BckPin:
                    if (AnyI2S && op.Index == Pair) return PinIOApply.StatusOutputActive;
                    return ClocksRun && op.Index == Pair
                        ? Claim($"bck{op.Index}", op.ByteArg, (byte)(op.ByteArg + 1))
                        : Store(op.ByteArg, (byte)(op.ByteArg + 1));
                case PinIOOpKind.SlotType:
                    if (op.ByteArg == 1 && !ClocksRun)
                        return Claim($"bck{Pair}", C.BckPins![Pair], (byte)(C.BckPins[Pair] + 1));
                    return PinIOApply.StatusSuccess;
                case PinIOOpKind.MckEnable:
                    return op.BoolArg ? Claim("mck", C.MckPin!.Value) : PinIOApply.StatusSuccess;
                case PinIOOpKind.MckPin:
                    return C.MckEnabled == true ? PinIOApply.StatusOutputActive : Store(op.ByteArg);
                case PinIOOpKind.SpdifPin:
                    return SpdifHeld(op.Index) ? Claim($"spdif{op.Index}", op.ByteArg) : Store(op.ByteArg);
                case PinIOOpKind.SpdifEnable:
                    if (!op.BoolArg)
                        return SpdifSourceIndex != null ? PinIOApply.StatusOutputActive : PinIOApply.StatusSuccess;
                    return Claim("spdif", Enumerable.Range(0, C.SpdifCount ?? 1).Select(i => C.SpdifPins![i]).ToArray());
                case PinIOOpKind.SpdifCount:
                    int have = C.SpdifCount ?? 1;
                    if (C.SpdifEnabled != true) return PinIOApply.StatusSuccess;
                    if (op.IntArg < have)
                        return SpdifSourceIndex >= op.IntArg ? PinIOApply.StatusOutputActive : PinIOApply.StatusSuccess;
                    if (op.IntArg == have) return PinIOApply.StatusSuccess;
                    return Claim("spdif", Enumerable.Range(have, op.IntArg - have).Select(i => C.SpdifPins![i]).ToArray());
                case PinIOOpKind.I2sEnable:
                    if (!op.BoolArg)
                        return C.InputSource == PinIOConfig.InputSourceI2s ? PinIOApply.StatusOutputActive : PinIOApply.StatusSuccess;
                    var need = new List<byte>();
                    if (!AnyI2S)
                    {
                        need.Add(C.BckPins![Pair]);
                        need.Add((byte)(C.BckPins[Pair] + 1));
                    }
                    for (int p = 0; p < (C.I2sChannels ?? 2) / 2; p++) need.Add(C.I2sRxPins![p]);
                    return Claim("i2s", need.ToArray());
                case PinIOOpKind.I2sRxPin:
                    bool live = C.I2sEnabled == true && op.Index < (C.I2sChannels ?? 2) / 2;
                    return live ? Claim($"i2s{op.Index}", op.ByteArg) : Store(op.ByteArg);
                case PinIOOpKind.AdatPin:
                    return C.AdatEnabled == true ? Claim("adat", op.ByteArg) : Store(op.ByteArg);
                case PinIOOpKind.AdatEnable:
                    return op.BoolArg ? Claim("adat", C.AdatPin!.Value) : PinIOApply.StatusSuccess;
                case PinIOOpKind.AdatInPin:
                    return C.AdatInEnabled == true ? Claim("adatIn", op.ByteArg) : Store(op.ByteArg);
                case PinIOOpKind.AdatInEnable:
                    if (!op.BoolArg)
                        return C.InputSource == PinIOConfig.InputSourceAdat ? PinIOApply.StatusOutputActive : PinIOApply.StatusSuccess;
                    return Claim("adatIn", C.AdatInPin!.Value);
                case PinIOOpKind.InputSource:
                    if (op.IntArg == PinIOConfig.InputSourceI2s && C.I2sEnabled != true) return PinIOApply.StatusOutputActive;
                    if (op.IntArg == PinIOConfig.InputSourceAdat && C.AdatInEnabled != true) return PinIOApply.StatusOutputActive;
                    if (op.IntArg == PinIOConfig.InputSourceSpdif && C.SpdifEnabled != true) return PinIOApply.StatusOutputActive;
                    return PinIOApply.StatusSuccess;
                default:
                    return PinIOApply.StatusSuccess;
            }
        }

        private void Commit(PinIOOp op)
        {
            switch (op.Kind)
            {
                case PinIOOpKind.SlotType: C.SlotTypes![op.Index] = op.ByteArg; break;
                case PinIOOpKind.OutputPin: C.OutputPins![op.Index] = op.ByteArg; break;
                case PinIOOpKind.PdmEnable:
                    C.PdmEnabled = op.BoolArg;
                    if (op.BoolArg) PdmRunning = true;
                    break;
                case PinIOOpKind.BckPin: C.BckPins![op.Index] = op.ByteArg; break;
                case PinIOOpKind.ClockPinMode: C.ClockPinMode = op.ByteArg; break;
                case PinIOOpKind.ClockMode: C.ClockMode = op.ByteArg; break;
                case PinIOOpKind.MckEnable: C.MckEnabled = op.BoolArg; break;
                case PinIOOpKind.MckPin: C.MckPin = op.ByteArg; break;
                case PinIOOpKind.MckMultiplier: C.MckMultiplier = op.IntArg; break;
                case PinIOOpKind.SpdifPin: C.SpdifPins![op.Index] = op.ByteArg; break;
                case PinIOOpKind.SpdifEnable: C.SpdifEnabled = op.BoolArg; break;
                case PinIOOpKind.SpdifCount: C.SpdifCount = op.IntArg; break;
                case PinIOOpKind.I2sEnable: C.I2sEnabled = op.BoolArg; break;
                case PinIOOpKind.I2sChannels: C.I2sChannels = op.IntArg; break;
                case PinIOOpKind.I2sRxPin: C.I2sRxPins![op.Index] = op.ByteArg; break;
                case PinIOOpKind.I2sRate: C.I2sRate = op.UintArg; break;
                case PinIOOpKind.InputSource: C.InputSource = op.IntArg; break;
                case PinIOOpKind.AdatPin: C.AdatPin = op.ByteArg; break;
                case PinIOOpKind.AdatEnable: C.AdatEnabled = op.BoolArg; break;
                case PinIOOpKind.AdatInPin: C.AdatInPin = op.ByteArg; break;
                case PinIOOpKind.AdatInClockMode: C.AdatInClockMode = op.ByteArg; break;
                case PinIOOpKind.AdatInEnable: C.AdatInEnabled = op.BoolArg; break;
            }
        }
    }

    private static PinIOConfig BaseConfig() => new()
    {
        SlotTypes = new byte[] { 0, 0, 0, 0 },
        OutputPins = new byte[] { 6, 7, 8, 9, 10 },
        PdmEnabled = true,
        BckPins = new byte[] { 14, 26 },
        ClockPinMode = 0,
        ClockMode = 0,
        MckEnabled = false,
        MckPin = 13,
        MckMultiplier = 128,
        SpdifPins = new byte[] { 5, 20, 21, 22 },
        SpdifEnabled = true,
        SpdifCount = 1,
        I2sEnabled = false,
        I2sChannels = 2,
        I2sRxPins = new byte[] { 2, 3, 4, 11 },
        I2sRate = 48000,
        InputSource = PinIOConfig.InputSourceUsb,
        AdatPin = 12,
        AdatEnabled = false,
        AdatInPin = 19,
        AdatInClockMode = 0,
        AdatInEnabled = false,
    };

    [Fact]
    public void OutputSwapCycleBreaksViaTemporaryPin()
    {
        var cur = BaseConfig();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputPins = new byte[] { 7, 6, 8, 9, 10 };

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Empty(r.Problems);
        Assert.Equal(new byte[] { 7, 6, 8, 9, 10 }, dev.C.OutputPins);
        Assert.Contains(r.Notes, n => n.Contains("Output 1") && n.Contains("briefly to swap pins"));
    }

    [Fact]
    public void MovingActiveBckParksI2sSlotsOnSpdifAndRestoresThem()
    {
        var cur = BaseConfig();
        cur.SlotTypes = new byte[] { 1, 1, 0, 0 };
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.BckPins = new byte[] { 16, 26 };

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Empty(r.Problems);
        Assert.Equal((byte)16, dev.C.BckPins![0]);
        Assert.Equal(new byte[] { 1, 1, 0, 0 }, dev.C.SlotTypes);
    }

    [Fact]
    public void MovingPdmPinStopsPdmWaitsAndRestoresOnRefusalWhenInteractive()
    {
        var cur = BaseConfig();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.OutputPins = new byte[] { 6, 7, 8, 9, 11 };

        var r = new PinIOApply(dev, cur, tgt, restoreRefusedPdm: true);
        r.Run();
        Assert.Empty(r.Problems);
        Assert.Equal((byte)11, dev.C.OutputPins![4]);
        Assert.True(dev.C.PdmEnabled);

        // Moving onto a held pin (Output 1 holds GPIO 6): restores GPIO 10.
        var dev2 = new FakePinDevice(cur);
        var tgt2 = cur.Clone();
        tgt2.OutputPins = new byte[] { 6, 7, 8, 9, 6 };
        var r2 = new PinIOApply(dev2, cur, tgt2, restoreRefusedPdm: true);
        r2.Run();
        Assert.Equal((byte)10, dev2.C.OutputPins![4]);
        Assert.True(dev2.C.PdmEnabled);
        Assert.Contains(r2.Notes, n => n.Contains("stayed on GPIO 10"));
    }

    [Fact]
    public void SpdifCountAndPinsStoreWhileOffThenSwitchOn()
    {
        var cur = BaseConfig();
        cur.SpdifEnabled = false;
        cur.SpdifPins = new byte[] { 5, 6, 21, 22 };
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.SpdifEnabled = true;
        tgt.SpdifCount = 2;
        tgt.SpdifPins = new byte[] { 5, 19, 21, 22 };

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Empty(r.Problems);
        Assert.True(dev.C.SpdifEnabled);
        Assert.Equal(2, dev.C.SpdifCount);
        Assert.Equal((byte)19, dev.C.SpdifPins![1]);
        int countIdx = dev.Log.FindIndex(o => o.Kind == PinIOOpKind.SpdifCount && o.IntArg == 2);
        int enableIdx = dev.Log.FindIndex(o => o.Kind == PinIOOpKind.SpdifEnable && o.BoolArg);
        Assert.True(countIdx >= 0 && enableIdx > countIdx);
    }

    [Fact]
    public void LiveInputSourceKeepsItsBlockWhenTargetLeavesSourceNull()
    {
        var cur = BaseConfig();
        cur.I2sEnabled = true;
        cur.InputSource = PinIOConfig.InputSourceI2s;
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.I2sEnabled = false;
        tgt.InputSource = null;

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Empty(r.Problems);
        Assert.True(dev.C.I2sEnabled);
        Assert.Equal(PinIOConfig.InputSourceI2s, dev.C.InputSource);
    }

    [Fact]
    public void SwapWithClockPairWhileI2sBlockOnSucceeds()
    {
        var cur = BaseConfig();
        cur.I2sEnabled = true;
        cur.OutputPins = new byte[] { 16, 7, 8, 9, 10 };
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.BckPins = new byte[] { 16, 26 };
        tgt.OutputPins = new byte[] { 15, 7, 8, 9, 10 };

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Empty(r.Problems);
        Assert.Equal((byte)16, dev.C.BckPins![0]);
        Assert.Equal((byte)15, dev.C.OutputPins![0]);
    }

    [Fact]
    public void OffFunctionStoresHeldPinAndReportsEnableRefusal()
    {
        var cur = BaseConfig();
        var dev = new FakePinDevice(cur);
        var tgt = cur.Clone();
        tgt.MckEnabled = true;
        tgt.MckPin = 6; // Output 1 holds GPIO 6

        var r = new PinIOApply(dev, cur, tgt);
        r.Run();

        Assert.Equal((byte)6, dev.C.MckPin);
        Assert.False(dev.C.MckEnabled);
        Assert.Contains(r.Problems, p => p.StartsWith("MCK enable"));
    }
}
