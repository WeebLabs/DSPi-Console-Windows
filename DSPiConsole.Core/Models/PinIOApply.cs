using System;
using System.Collections.Generic;
using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>
/// Hardware IO configuration snapshot for <see cref="PinIOApply"/>.
/// As a target, null means "leave as is"; as current, null means "board lacks it".
/// </summary>
public sealed class PinIOConfig
{
    public const int InputSourceUsb = 0;
    public const int InputSourceSpdif = 1;
    public const int InputSourceI2s = 2;
    public const int InputSourceAdat = 3;
    public const int InputSourceSpdif2 = 4;
    public const int InputSourceSpdif3 = 5;
    public const int InputSourceSpdif4 = 6;

    public const byte ClockModeMaster = 0;
    public const byte ClockModeSlave = 1;
    public const byte ClockPinModeUnified = 0;
    public const byte ClockPinModeSplit = 1;
    public const byte AdatInputPinUnset = 0xFF;

    public byte[]? SlotTypes { get; set; }
    /// <summary>By <c>OUTPUT.PIN</c> index: slots first, then PDM.</summary>
    public byte[]? OutputPins { get; set; }
    public bool? PdmEnabled { get; set; }
    /// <summary>Index 0: master/unified pair; index 1: slave pair.</summary>
    public byte[]? BckPins { get; set; }
    public byte? ClockPinMode { get; set; }
    public byte? ClockMode { get; set; }
    public bool? MckEnabled { get; set; }
    public byte? MckPin { get; set; }
    public int? MckMultiplier { get; set; }
    public byte[]? SpdifPins { get; set; }
    public bool? SpdifEnabled { get; set; }
    public int? SpdifCount { get; set; }
    public bool? I2sEnabled { get; set; }
    public int? I2sChannels { get; set; }
    public byte[]? I2sRxPins { get; set; }
    public uint? I2sRate { get; set; }
    public int? InputSource { get; set; }
    public byte? AdatPin { get; set; }
    public bool? AdatEnabled { get; set; }
    public byte? AdatInPin { get; set; }
    public byte? AdatInClockMode { get; set; }
    public bool? AdatInEnabled { get; set; }

    public PinIOConfig Clone() => new()
    {
        SlotTypes = SlotTypes?.ToArray(),
        OutputPins = OutputPins?.ToArray(),
        PdmEnabled = PdmEnabled,
        BckPins = BckPins?.ToArray(),
        ClockPinMode = ClockPinMode,
        ClockMode = ClockMode,
        MckEnabled = MckEnabled,
        MckPin = MckPin,
        MckMultiplier = MckMultiplier,
        SpdifPins = SpdifPins?.ToArray(),
        SpdifEnabled = SpdifEnabled,
        SpdifCount = SpdifCount,
        I2sEnabled = I2sEnabled,
        I2sChannels = I2sChannels,
        I2sRxPins = I2sRxPins?.ToArray(),
        I2sRate = I2sRate,
        InputSource = InputSource,
        AdatPin = AdatPin,
        AdatEnabled = AdatEnabled,
        AdatInPin = AdatInPin,
        AdatInClockMode = AdatInClockMode,
        AdatInEnabled = AdatInEnabled,
    };
}

public enum PinIOOpKind
{
    SlotType,
    OutputPin,
    PdmEnable,
    BckPin,
    ClockPinMode,
    ClockMode,
    MckEnable,
    MckPin,
    MckMultiplier,
    SpdifPin,
    SpdifEnable,
    SpdifCount,
    I2sEnable,
    I2sChannels,
    I2sRxPin,
    I2sRate,
    InputSource,
    AdatPin,
    AdatEnable,
    AdatInPin,
    AdatInClockMode,
    AdatInEnable,
}

public readonly record struct PinIOOp(
    PinIOOpKind Kind,
    int Index = 0,
    byte ByteArg = 0,
    bool BoolArg = false,
    int IntArg = 0,
    uint UintArg = 0)
{
    public static PinIOOp SlotType(int slot, byte type) => new(PinIOOpKind.SlotType, Index: slot, ByteArg: type);
    public static PinIOOp OutputPin(int index, byte pin) => new(PinIOOpKind.OutputPin, Index: index, ByteArg: pin);
    public static PinIOOp PdmEnable(bool on) => new(PinIOOpKind.PdmEnable, BoolArg: on);
    public static PinIOOp BckPin(int role, byte pin) => new(PinIOOpKind.BckPin, Index: role, ByteArg: pin);
    public static PinIOOp ClockPinMode(byte mode) => new(PinIOOpKind.ClockPinMode, ByteArg: mode);
    public static PinIOOp ClockMode(byte mode) => new(PinIOOpKind.ClockMode, ByteArg: mode);
    public static PinIOOp MckEnable(bool on) => new(PinIOOpKind.MckEnable, BoolArg: on);
    public static PinIOOp MckPin(byte pin) => new(PinIOOpKind.MckPin, ByteArg: pin);
    public static PinIOOp MckMultiplier(int mult) => new(PinIOOpKind.MckMultiplier, IntArg: mult);
    public static PinIOOp SpdifPin(int index, byte pin) => new(PinIOOpKind.SpdifPin, Index: index, ByteArg: pin);
    public static PinIOOp SpdifEnable(bool on) => new(PinIOOpKind.SpdifEnable, BoolArg: on);
    public static PinIOOp SpdifCount(int count) => new(PinIOOpKind.SpdifCount, IntArg: count);
    public static PinIOOp I2sEnable(bool on) => new(PinIOOpKind.I2sEnable, BoolArg: on);
    public static PinIOOp I2sChannels(int ch) => new(PinIOOpKind.I2sChannels, IntArg: ch);
    public static PinIOOp I2sRxPin(int pair, byte pin) => new(PinIOOpKind.I2sRxPin, Index: pair, ByteArg: pin);
    public static PinIOOp I2sRate(uint rate) => new(PinIOOpKind.I2sRate, UintArg: rate);
    public static PinIOOp InputSource(int source) => new(PinIOOpKind.InputSource, IntArg: source);
    public static PinIOOp AdatPin(byte pin) => new(PinIOOpKind.AdatPin, ByteArg: pin);
    public static PinIOOp AdatEnable(bool on) => new(PinIOOpKind.AdatEnable, BoolArg: on);
    public static PinIOOp AdatInPin(byte pin) => new(PinIOOpKind.AdatInPin, ByteArg: pin);
    public static PinIOOp AdatInClockMode(byte mode) => new(PinIOOpKind.AdatInClockMode, ByteArg: mode);
    public static PinIOOp AdatInEnable(bool on) => new(PinIOOpKind.AdatInEnable, BoolArg: on);
}

public interface IPinIODevice
{
    byte Perform(PinIOOp op);
    bool WaitForApply(PinIOOp op);
    bool WaitForPdmStop();
    ulong? FreeMaskForOutput(int outputIndex);
    ulong? FreeMaskForSpdif(int spdifInput);
    ulong? FreeMaskForI2sPair(int i2sPair);
    IReadOnlySet<byte>? ClaimedPins();
    string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins);
}

/// <summary>
/// 4-phase conflict-free pin apply:
/// 1. Release — switch off functions ending off or needing to move.
/// 2. Store   — write pins for functions that are currently off (Stored pins).
/// 3. Move    — iteratively move running functions, breaking swap cycles via a temporary pin.
/// 4. Start   — switch functions back on and restore deferred modes/source.
/// </summary>
public sealed class PinIOApply
{
    public const byte StatusSuccess = 0x00;
    public const byte StatusInvalidPin = 0x01;
    public const byte StatusPinInUse = 0x02;
    public const byte StatusInvalidOutput = 0x03;
    public const byte StatusOutputActive = 0x04;
    public const byte StatusInvalidParam = 0x05;

    private readonly IPinIODevice _device;
    private readonly PinIOConfig _cur;
    private readonly PinIOConfig _orig;
    private readonly PinIOConfig _tgt;
    private readonly bool _restoreRefusedPdm;
    private readonly List<int> _parkedSlots = new();
    private byte? _pdmPinBefore;

    public List<string> Problems { get; } = new();
    public List<string> Notes { get; } = new();
    public Func<bool> StillCurrent { get; set; } = () => true;

    public PinIOApply(
        IPinIODevice device,
        PinIOConfig current,
        PinIOConfig target,
        bool restoreRefusedPdm = false)
    {
        _device = device;
        _cur = current.Clone();
        _orig = current.Clone();
        var t = target.Clone();
        string? kept = null;

        if (t.InputSource == null && current.InputSource is { } src)
        {
            if (src == PinIOConfig.InputSourceI2s && t.I2sEnabled == false)
            {
                t.I2sEnabled = true;
                kept = "The I2S input";
            }
            else if (src == PinIOConfig.InputSourceAdat && t.AdatInEnabled == false)
            {
                t.AdatInEnabled = true;
                kept = "The ADAT input";
            }
            else if (src is PinIOConfig.InputSourceSpdif or PinIOConfig.InputSourceSpdif2 or PinIOConfig.InputSourceSpdif3 or PinIOConfig.InputSourceSpdif4)
            {
                int i = src == PinIOConfig.InputSourceSpdif ? 0 : src - PinIOConfig.InputSourceSpdif2 + 1;
                if (t.SpdifEnabled == false)
                {
                    t.SpdifEnabled = true;
                    kept = "The S/PDIF input";
                }
                if (t.SpdifCount is { } n && n <= i)
                {
                    t.SpdifCount = i + 1;
                    kept = $"S/PDIF input {i + 1}";
                }
            }
        }

        _tgt = t;
        _restoreRefusedPdm = restoreRefusedPdm;
        if (kept != null) Notes.Add($"{kept} stayed on because it is the input source");
    }

    public static bool IsDeferred(PinIOOp op) =>
        op.Kind is PinIOOpKind.SlotType or PinIOOpKind.InputSource or PinIOOpKind.ClockMode;

    public void Run()
    {
        Release();
        if (!StillCurrent()) return;
        Store();
        if (!StillCurrent()) return;
        Move();
        if (!StillCurrent()) return;
        Start();
    }

    private string OpName(PinIOOp op) => op.Kind switch
    {
        PinIOOpKind.SlotType => $"Output {op.Index + 1} type",
        PinIOOpKind.OutputPin => op.Index == (_cur.OutputPins?.Length ?? 0) - 1
            ? "Subwoofer GPIO"
            : $"Output {op.Index + 1} GPIO",
        PinIOOpKind.PdmEnable => "Subwoofer output",
        PinIOOpKind.BckPin => op.Index == 0 ? "I2S BCK pin" : "I2S slave BCK pin",
        PinIOOpKind.ClockPinMode => "I2S clock pin mode",
        PinIOOpKind.ClockMode => "I2S clock mode",
        PinIOOpKind.MckEnable => "MCK enable",
        PinIOOpKind.MckPin => "MCK pin",
        PinIOOpKind.MckMultiplier => "MCK multiplier",
        PinIOOpKind.SpdifPin => op.Index == 0 ? "S/PDIF RX pin" : $"S/PDIF {op.Index + 1} RX pin",
        PinIOOpKind.SpdifEnable => "S/PDIF input",
        PinIOOpKind.SpdifCount => "S/PDIF input count",
        PinIOOpKind.I2sEnable => "I2S input",
        PinIOOpKind.I2sChannels => "I2S input channels",
        PinIOOpKind.I2sRxPin => $"I2S serial data {op.Index + 1} pin",
        PinIOOpKind.I2sRate => "I2S input rate",
        PinIOOpKind.InputSource => "Input source",
        PinIOOpKind.AdatPin => "ADAT output pin",
        PinIOOpKind.AdatEnable => "ADAT output enable",
        PinIOOpKind.AdatInPin => "ADAT input pin",
        PinIOOpKind.AdatInClockMode => "ADAT input clock mode",
        PinIOOpKind.AdatInEnable => "ADAT input enable",
        _ => op.Kind.ToString(),
    };

    private static string Describe(byte status) => status switch
    {
        StatusInvalidPin => "invalid pin",
        StatusPinInUse => "pin already in use",
        StatusInvalidOutput => "not available on this device",
        StatusOutputActive => "busy, switch it off first",
        StatusInvalidParam => "invalid value",
        0xFF => "no answer from the device",
        _ => $"status 0x{status:X2}",
    };

    private bool Send(PinIOOp op, bool quiet = false)
    {
        byte status = _device.Perform(op);
        if (status != StatusSuccess)
        {
            if (!quiet)
            {
                string text = $"{OpName(op)} rejected by the device ({Describe(status)})";
                if (status == StatusPinInUse && _device.ConflictText(op, PinsNeeded(op)) is { } who)
                    text += $": {who}";
                Problems.Add(text);
            }
            return false;
        }
        if (IsDeferred(op) && !_device.WaitForApply(op))
        {
            Problems.Add($"{OpName(op)} did not take effect on the device in time");
            return false;
        }
        Apply(op);
        return true;
    }

    private IReadOnlyList<byte> PinsNeeded(PinIOOp op)
    {
        int pair = ActiveClockPair;
        var clock = _cur.BckPins != null && pair < _cur.BckPins.Length
            ? new[] { _cur.BckPins[pair], (byte)(_cur.BckPins[pair] + 1) }
            : Array.Empty<byte>();
        return op.Kind switch
        {
            PinIOOpKind.OutputPin or PinIOOpKind.SpdifPin or PinIOOpKind.I2sRxPin or
                PinIOOpKind.MckPin or PinIOOpKind.AdatPin or PinIOOpKind.AdatInPin => new[] { op.ByteArg },
            PinIOOpKind.BckPin => new[] { op.ByteArg, (byte)(op.ByteArg + 1) },
            PinIOOpKind.PdmEnable => _cur.OutputPins != null ? new[] { _cur.OutputPins[PdmIndex] } : Array.Empty<byte>(),
            PinIOOpKind.MckEnable => _cur.MckPin is { } mp ? new[] { mp } : Array.Empty<byte>(),
            PinIOOpKind.SpdifEnable => SpdifPins(0, _cur.SpdifCount ?? 1),
            PinIOOpKind.SpdifCount => _cur.SpdifEnabled == true && op.IntArg > (_cur.SpdifCount ?? 1)
                ? SpdifPins(_cur.SpdifCount ?? 1, op.IntArg)
                : Array.Empty<byte>(),
            PinIOOpKind.I2sEnable => (AnyI2sSlot ? Enumerable.Empty<byte>() : clock)
                .Concat(_cur.I2sRxPins?.Take((_cur.I2sChannels ?? 2) / 2) ?? Enumerable.Empty<byte>()).ToArray(),
            PinIOOpKind.AdatEnable => _cur.AdatPin is { } ap ? new[] { ap } : Array.Empty<byte>(),
            PinIOOpKind.AdatInEnable => _cur.AdatInPin is { } aip ? new[] { aip } : Array.Empty<byte>(),
            PinIOOpKind.SlotType or PinIOOpKind.ClockMode or PinIOOpKind.ClockPinMode => clock,
            PinIOOpKind.I2sChannels => _cur.I2sRxPins?.Take(op.IntArg / 2).ToArray() ?? Array.Empty<byte>(),
            _ => Array.Empty<byte>(),
        };
    }

    private byte[] SpdifPins(int start, int end)
    {
        if (_cur.SpdifPins == null) return Array.Empty<byte>();
        var list = new List<byte>();
        for (int i = start; i < end && i < _cur.SpdifPins.Length; i++) list.Add(_cur.SpdifPins[i]);
        return list.ToArray();
    }

    private void Apply(PinIOOp op)
    {
        switch (op.Kind)
        {
            case PinIOOpKind.SlotType: _cur.SlotTypes![op.Index] = op.ByteArg; break;
            case PinIOOpKind.OutputPin: _cur.OutputPins![op.Index] = op.ByteArg; break;
            case PinIOOpKind.PdmEnable: _cur.PdmEnabled = op.BoolArg; break;
            case PinIOOpKind.BckPin: _cur.BckPins![op.Index] = op.ByteArg; break;
            case PinIOOpKind.ClockPinMode: _cur.ClockPinMode = op.ByteArg; break;
            case PinIOOpKind.ClockMode: _cur.ClockMode = op.ByteArg; break;
            case PinIOOpKind.MckEnable: _cur.MckEnabled = op.BoolArg; break;
            case PinIOOpKind.MckPin: _cur.MckPin = op.ByteArg; break;
            case PinIOOpKind.MckMultiplier: _cur.MckMultiplier = op.IntArg; break;
            case PinIOOpKind.SpdifPin: _cur.SpdifPins![op.Index] = op.ByteArg; break;
            case PinIOOpKind.SpdifEnable: _cur.SpdifEnabled = op.BoolArg; break;
            case PinIOOpKind.SpdifCount: _cur.SpdifCount = op.IntArg; break;
            case PinIOOpKind.I2sEnable: _cur.I2sEnabled = op.BoolArg; break;
            case PinIOOpKind.I2sChannels: _cur.I2sChannels = op.IntArg; break;
            case PinIOOpKind.I2sRxPin: _cur.I2sRxPins![op.Index] = op.ByteArg; break;
            case PinIOOpKind.I2sRate: _cur.I2sRate = op.UintArg; break;
            case PinIOOpKind.InputSource: _cur.InputSource = op.IntArg; break;
            case PinIOOpKind.AdatPin: _cur.AdatPin = op.ByteArg; break;
            case PinIOOpKind.AdatEnable: _cur.AdatEnabled = op.BoolArg; break;
            case PinIOOpKind.AdatInPin: _cur.AdatInPin = op.ByteArg; break;
            case PinIOOpKind.AdatInClockMode: _cur.AdatInClockMode = op.ByteArg; break;
            case PinIOOpKind.AdatInEnable: _cur.AdatInEnabled = op.BoolArg; break;
        }
    }

    private static T? Change<T>(T? t, T? c) where T : struct, IEquatable<T> =>
        t.HasValue && c.HasValue && !t.Value.Equals(c.Value) ? t.Value : null;

    private static byte? Element(byte[]? t, byte[]? c, int i) =>
        t != null && c != null && i < t.Length && i < c.Length && t[i] != c[i] ? t[i] : null;

    private bool AnyI2sSlot => _cur.SlotTypes?.Contains((byte)1) == true;
    private bool I2sBlockOn => _cur.I2sEnabled == true;
    private int ActiveClockPair =>
        _cur.ClockPinMode == PinIOConfig.ClockPinModeSplit && _cur.ClockMode == PinIOConfig.ClockModeSlave ? 1 : 0;
    private bool BckInUse(int role) => (AnyI2sSlot || I2sBlockOn) && role == ActiveClockPair;
    private bool I2sPairInUse(int p) => I2sBlockOn && p < (_cur.I2sChannels ?? 2) / 2;
    private bool SpdifInUse(int i) => _cur.SpdifEnabled == true && i < (_cur.SpdifCount ?? 1);
    private int PdmIndex => Math.Max(0, (_cur.OutputPins?.Length ?? 1) - 1);
    private int? FinalSource => _tgt.InputSource ?? _orig.InputSource;

    private static bool SourceUsable(int source, PinIOConfig c) => source switch
    {
        PinIOConfig.InputSourceUsb => true,
        PinIOConfig.InputSourceAdat => c.AdatInEnabled == true,
        PinIOConfig.InputSourceI2s => c.I2sEnabled == true,
        PinIOConfig.InputSourceSpdif => c.SpdifEnabled ?? true,
        PinIOConfig.InputSourceSpdif2 or PinIOConfig.InputSourceSpdif3 or PinIOConfig.InputSourceSpdif4 =>
            c.SpdifEnabled == true && (source - PinIOConfig.InputSourceSpdif2 + 1) < (c.SpdifCount ?? 1),
        _ => true,
    };

    private void Release()
    {
        if (_cur.InputSource is { } src)
        {
            var after = _cur.Clone();
            if (_tgt.AdatInEnabled == false) after.AdatInEnabled = false;
            if (_tgt.I2sEnabled == false) after.I2sEnabled = false;
            if (_tgt.SpdifEnabled == false) after.SpdifEnabled = false;
            if (_tgt.SpdifCount is { } n && after.SpdifCount is { } c && n < c) after.SpdifCount = n;
            if (!SourceUsable(src, after))
            {
                int interim = FinalSource is { } fs && SourceUsable(fs, after) ? fs : PinIOConfig.InputSourceUsb;
                Send(PinIOOp.InputSource(interim));
            }
        }

        if (Change(_tgt.SpdifCount, _cur.SpdifCount) is { } sn && sn < _cur.SpdifCount!.Value) Send(PinIOOp.SpdifCount(sn));
        if (_cur.SpdifEnabled == true && _tgt.SpdifEnabled == false) Send(PinIOOp.SpdifEnable(false));
        if (_cur.I2sEnabled == true && _tgt.I2sEnabled == false) Send(PinIOOp.I2sEnable(false));
        if (Change(_tgt.I2sChannels, _cur.I2sChannels) is { } ch && ch < _cur.I2sChannels!.Value) Send(PinIOOp.I2sChannels(ch));

        if (_cur.SlotTypes is { } types)
        {
            for (int s = 0; s < types.Length; s++)
            {
                if (types[s] == 1 && Element(_tgt.SlotTypes, _cur.SlotTypes, s) == 0)
                    Send(PinIOOp.SlotType(s, 0));
            }
        }

        int pair = ActiveClockPair;
        if (AnyI2sSlot && Element(_tgt.BckPins, _cur.BckPins, pair) != null && _cur.SlotTypes != null)
        {
            for (int s = 0; s < _cur.SlotTypes.Length; s++)
            {
                if (_cur.SlotTypes[s] != 1) continue;
                if (Send(PinIOOp.SlotType(s, 0), quiet: true)) _parkedSlots.Add(s);
                else Problems.Add($"Output {s + 1} type could not be switched to S/PDIF to move the clock pins");
            }
        }

        if (_cur.MckEnabled == true && (_tgt.MckEnabled == false || Change(_tgt.MckPin, _cur.MckPin) != null))
            Send(PinIOOp.MckEnable(false));
        if (_cur.AdatEnabled == true && _tgt.AdatEnabled == false) Send(PinIOOp.AdatEnable(false));
        if (_cur.AdatInEnabled == true && _tgt.AdatInEnabled == false) Send(PinIOOp.AdatInEnable(false));

        if (_cur.PdmEnabled == true && _cur.OutputPins != null)
        {
            bool moving = Element(_tgt.OutputPins, _cur.OutputPins, PdmIndex) != null;
            if (_tgt.PdmEnabled == false || moving)
            {
                if (Send(PinIOOp.PdmEnable(false)))
                {
                    if (moving) _pdmPinBefore = _cur.OutputPins[PdmIndex];
                    if (!_device.WaitForPdmStop()) Notes.Add("The subwoofer output was slow to stop");
                }
            }
        }
    }

    private void Store()
    {
        if (_cur.PdmEnabled != true && Element(_tgt.OutputPins, _cur.OutputPins, PdmIndex) is { } pdmPin)
            Send(PinIOOp.OutputPin(PdmIndex, pdmPin));

        for (int role = 0; role < 2; role++)
        {
            if (!BckInUse(role) && Element(_tgt.BckPins, _cur.BckPins, role) is { } bp)
                Send(PinIOOp.BckPin(role, bp));
        }

        if (_cur.MckEnabled != true && Change(_tgt.MckPin, _cur.MckPin) is { } mp)
            Send(PinIOOp.MckPin(mp));

        if (_cur.SpdifPins != null)
        {
            for (int i = 0; i < _cur.SpdifPins.Length; i++)
            {
                if (!SpdifInUse(i) && Element(_tgt.SpdifPins, _cur.SpdifPins, i) is { } sp)
                    Send(PinIOOp.SpdifPin(i, sp));
            }
        }

        if (_cur.I2sRxPins != null)
        {
            for (int p = 0; p < _cur.I2sRxPins.Length; p++)
            {
                if (!I2sPairInUse(p) && Element(_tgt.I2sRxPins, _cur.I2sRxPins, p) is { } ip)
                    Send(PinIOOp.I2sRxPin(p, ip));
            }
        }

        if (_cur.AdatEnabled != true && Change(_tgt.AdatPin, _cur.AdatPin) is { } ap)
            Send(PinIOOp.AdatPin(ap));

        if (_cur.AdatInEnabled != true && Change(_tgt.AdatInPin, _cur.AdatInPin) is { } aip && aip != PinIOConfig.AdatInputPinUnset)
            Send(PinIOOp.AdatInPin(aip));
    }

    private enum MoverKind { Output, Spdif, I2sRx, Bck, AdatTx, AdatRx }

    private readonly record struct Mover(MoverKind Kind, int Index = 0)
    {
        public bool IsInput => Kind is MoverKind.Spdif or MoverKind.I2sRx or MoverKind.AdatRx;
    }

    private byte? PinOf(Mover m, PinIOConfig c) => m.Kind switch
    {
        MoverKind.Output => c.OutputPins != null && m.Index < c.OutputPins.Length ? c.OutputPins[m.Index] : null,
        MoverKind.Spdif => c.SpdifPins != null && m.Index < c.SpdifPins.Length ? c.SpdifPins[m.Index] : null,
        MoverKind.I2sRx => c.I2sRxPins != null && m.Index < c.I2sRxPins.Length ? c.I2sRxPins[m.Index] : null,
        MoverKind.Bck => c.BckPins != null && m.Index < c.BckPins.Length ? c.BckPins[m.Index] : null,
        MoverKind.AdatTx => c.AdatPin,
        MoverKind.AdatRx => c.AdatInPin,
        _ => null,
    };

    private static PinIOOp OpOf(Mover m, byte p) => m.Kind switch
    {
        MoverKind.Output => PinIOOp.OutputPin(m.Index, p),
        MoverKind.Spdif => PinIOOp.SpdifPin(m.Index, p),
        MoverKind.I2sRx => PinIOOp.I2sRxPin(m.Index, p),
        MoverKind.Bck => PinIOOp.BckPin(m.Index, p),
        MoverKind.AdatTx => PinIOOp.AdatPin(p),
        MoverKind.AdatRx => PinIOOp.AdatInPin(p),
        _ => throw new ArgumentOutOfRangeException(nameof(m)),
    };

    private List<Mover> PendingMoves()
    {
        var all = new List<Mover>();
        int slots = Math.Max(0, (_cur.OutputPins?.Length ?? 0) - 1);
        for (int s = 0; s < slots; s++) all.Add(new Mover(MoverKind.Output, s));
        if (_cur.PdmEnabled == true) all.Add(new Mover(MoverKind.Output, PdmIndex));
        if (_cur.SpdifPins != null)
        {
            for (int i = 0; i < _cur.SpdifPins.Length; i++)
                if (SpdifInUse(i)) all.Add(new Mover(MoverKind.Spdif, i));
        }
        if (_cur.I2sRxPins != null)
        {
            for (int p = 0; p < _cur.I2sRxPins.Length; p++)
                if (I2sPairInUse(p)) all.Add(new Mover(MoverKind.I2sRx, p));
        }
        for (int r = 0; r < 2; r++)
            if (BckInUse(r)) all.Add(new Mover(MoverKind.Bck, r));
        if (_cur.AdatEnabled == true) all.Add(new Mover(MoverKind.AdatTx));
        if (_cur.AdatInEnabled == true) all.Add(new Mover(MoverKind.AdatRx));

        return all.Where(m =>
        {
            byte? want = PinOf(m, _tgt);
            byte? have = PinOf(m, _cur);
            if (!want.HasValue || !have.HasValue) return false;
            return want.Value != have.Value && !(m.Kind == MoverKind.AdatRx && want.Value == PinIOConfig.AdatInputPinUnset);
        }).ToList();
    }

    private List<Mover> SettleMoves()
    {
        var pending = PendingMoves();
        bool progress = true;
        while (progress && pending.Count > 0 && StillCurrent())
        {
            progress = false;
            foreach (var m in pending)
            {
                if (PinOf(m, _tgt) is not { } want) continue;
                if (Send(OpOf(m, want), quiet: true)) progress = true;
            }
            pending = PendingMoves();
        }
        return pending;
    }

    private IEnumerable<byte> HeldPinsOf(Mover m, PinIOConfig c)
    {
        if (PinOf(m, c) is not { } p) return Array.Empty<byte>();
        return m.Kind == MoverKind.Bck ? new[] { p, (byte)(p + 1) } : new[] { p };
    }

    private Mover? BlockingMover(Mover m, IReadOnlyList<Mover> all)
    {
        var wanted = m.Kind == MoverKind.Bck && PinOf(m, _tgt) is { } bp
            ? new[] { bp, (byte)(bp + 1) }
            : (PinOf(m, _tgt) is { } p ? new[] { p } : Array.Empty<byte>());
        foreach (var other in all)
        {
            if (other == m) continue;
            if (HeldPinsOf(other, _cur).Any(hp => wanted.Contains(hp))) return other;
        }
        return null;
    }

    private (Mover, byte)? SwapBreak(IReadOnlyList<Mover> left)
    {
        var members = left.Where(m => m.Kind != MoverKind.Bck && BlockingMover(m, left) != null).ToList();
        if (members.Count == 0) return null;

        var targets = new HashSet<byte>();
        foreach (var m in PendingMoves())
            if (PinOf(m, _tgt) is { } mp) targets.Add(mp);
        if (_tgt.MckPin is { } mckP) targets.Add(mckP);
        if (_tgt.AdatPin is { } aP) targets.Add(aP);
        if (_tgt.AdatInPin is { } aiP) targets.Add(aiP);
        if (_tgt.OutputPins != null) foreach (var p in _tgt.OutputPins) targets.Add(p);
        if (_tgt.SpdifPins != null) foreach (var p in _tgt.SpdifPins) targets.Add(p);
        if (_tgt.I2sRxPins != null) foreach (var p in _tgt.I2sRxPins) targets.Add(p);
        if (_tgt.BckPins != null)
        {
            foreach (var p in _tgt.BckPins)
            {
                targets.Add(p);
                targets.Add((byte)(p + 1));
            }
        }

        var ordered = members.Where(m => m.IsInput).Concat(members.Where(m => !m.IsInput));
        var claimed = _device.ClaimedPins();
        foreach (var m in ordered)
        {
            ulong? mask = m.Kind switch
            {
                MoverKind.Output => _device.FreeMaskForOutput(m.Index),
                MoverKind.Spdif => _device.FreeMaskForSpdif(m.Index),
                MoverKind.I2sRx => _device.FreeMaskForI2sPair(m.Index),
                _ => null,
            };
            if (mask is not { } free) continue;
            foreach (byte p in PinAvailability.PinsInMask(free))
            {
                if (targets.Contains(p)) continue;
                if (!m.IsInput && (claimed == null || claimed.Contains(p))) continue;
                return (m, p);
            }
        }
        return null;
    }

    private void Move()
    {
        var left = SettleMoves();
        int attempts = 0;
        while (left.Count > 0 && attempts < left.Count && StillCurrent())
        {
            attempts++;
            if (SwapBreak(left) is not { } brk) break;
            var (m, temp) = brk;
            byte original = PinOf(m, _cur)!.Value;
            if (!Send(OpOf(m, temp), quiet: true)) break;

            int before = left.Count;
            left = SettleMoves();
            if (left.Count < before && !left.Contains(m))
            {
                Notes.Add($"{MoverName(m)} was routed through GPIO {temp} briefly to swap pins");
            }
            else if (PinOf(m, _cur) == temp)
            {
                if (!Send(OpOf(m, original), quiet: true))
                    Problems.Add($"{MoverName(m)} was left on GPIO {temp} after a failed swap; set it by hand");
                break;
            }
        }

        var remaining = PendingMoves();
        foreach (var m in remaining)
        {
            if (PinOf(m, _tgt) is not { } want) continue;
            bool swap = BlockingMover(m, remaining) != null;
            if (!Send(OpOf(m, want)) && swap)
                Notes.Add($"{MoverName(m)} could not swap pins automatically; move it by hand");
        }
    }

    private string MoverName(Mover m) => m.Kind switch
    {
        MoverKind.Output => m.Index == PdmIndex ? "Subwoofer" : $"Output {m.Index + 1}",
        MoverKind.Spdif => m.Index == 0 ? "S/PDIF input" : $"S/PDIF input {m.Index + 1}",
        MoverKind.I2sRx => $"I2S serial data {m.Index + 1}",
        MoverKind.Bck => "I2S clock pins",
        MoverKind.AdatTx => "ADAT output",
        MoverKind.AdatRx => "ADAT input",
        _ => m.Kind.ToString(),
    };

    private void Start()
    {
        if (Change(_tgt.ClockPinMode, _cur.ClockPinMode) is { } cpm) Send(PinIOOp.ClockPinMode(cpm));
        if (Change(_tgt.ClockMode, _cur.ClockMode) is { } cm) Send(PinIOOp.ClockMode(cm));

        for (int role = 0; role < 2; role++)
        {
            if (!BckInUse(role) && Element(_tgt.BckPins, _cur.BckPins, role) is { } bp)
                Send(PinIOOp.BckPin(role, bp));
        }

        if (_cur.SlotTypes is { } types)
        {
            for (int s = 0; s < types.Length; s++)
            {
                byte want = _tgt.SlotTypes != null
                    ? (s < _tgt.SlotTypes.Length ? _tgt.SlotTypes[s] : types[s])
                    : (_parkedSlots.Contains(s) ? (byte)1 : types[s]);
                if (want == 1 && types[s] != 1) Send(PinIOOp.SlotType(s, 1));
            }
        }

        if (Change(_tgt.I2sChannels, _cur.I2sChannels) is { } ch && ch > _cur.I2sChannels!.Value)
            Send(PinIOOp.I2sChannels(ch));
        if (Change(_tgt.I2sRate, _cur.I2sRate) is { } rate) Send(PinIOOp.I2sRate(rate));
        if (Change(_tgt.MckMultiplier, _cur.MckMultiplier) is { } mult) Send(PinIOOp.MckMultiplier(mult));

        if ((_tgt.MckEnabled ?? _orig.MckEnabled) == true && _cur.MckEnabled == false) Send(PinIOOp.MckEnable(true));
        if (Change(_tgt.SpdifCount, _cur.SpdifCount) is { } sc && sc > _cur.SpdifCount!.Value) Send(PinIOOp.SpdifCount(sc));
        if ((_tgt.SpdifEnabled ?? _orig.SpdifEnabled) == true && _cur.SpdifEnabled == false) Send(PinIOOp.SpdifEnable(true));
        if ((_tgt.I2sEnabled ?? _orig.I2sEnabled) == true && _cur.I2sEnabled == false) Send(PinIOOp.I2sEnable(true));
        if (Change(_tgt.AdatInClockMode, _cur.AdatInClockMode) is { } acm) Send(PinIOOp.AdatInClockMode(acm));
        if ((_tgt.AdatEnabled ?? _orig.AdatEnabled) == true && _cur.AdatEnabled == false) Send(PinIOOp.AdatEnable(true));
        if ((_tgt.AdatInEnabled ?? _orig.AdatInEnabled) == true && _cur.AdatInEnabled == false) Send(PinIOOp.AdatInEnable(true));

        if (FinalSource is { } src && _cur.InputSource is { } now && now != src)
        {
            if (SourceUsable(src, _cur))
            {
                Send(PinIOOp.InputSource(src));
            }
            else
            {
                Notes.Add($"The input source stayed on {(now == PinIOConfig.InputSourceUsb ? "USB" : $"source {now}")} because its input is now switched off");
            }
        }

        if ((_tgt.PdmEnabled ?? _orig.PdmEnabled) == true && _cur.PdmEnabled == false)
        {
            if (!Send(PinIOOp.PdmEnable(true)) && _restoreRefusedPdm && _pdmPinBefore is { } old)
            {
                if (_device.WaitForPdmStop() && Send(PinIOOp.OutputPin(PdmIndex, old), quiet: true) && Send(PinIOOp.PdmEnable(true), quiet: true))
                {
                    Notes.Add($"The subwoofer stayed on GPIO {old}");
                }
                else
                {
                    Problems.Add("The subwoofer output could not be restarted; check its pin");
                }
            }
        }
    }
}
