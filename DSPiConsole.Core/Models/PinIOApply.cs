namespace DSPiConsole.Core.Models;

// Applying many pin settings at once. Ported from the Mac's PinIOApply.swift.
//
// Firmware 1.1.7 lets a function hold its pins only while it is in use
// (pin_availability_query_spec.md 4.6). A pin SET on a function that is off
// is a store that cannot conflict; switching a function on, or moving one that
// runs, is checked against every other active claim. A sequence of plain SETs
// in the old order (types, then pins, then enables) is refused part-way, so the
// document apply, Settings Revert and Reset Pins all go through this routine:
//
//   1. release   switch off what is off in the target or about to move
//   2. store     write the pins of everything now off
//   3. move      move the functions that stay on, repeating while any move lands,
//                and break a swap through a temporary pin
//   4. start     switch things on again, checking every answer
//
// It works from the device's answers. The one pin rule it copies is the PWM
// pair (PinIO.PwmPinsPair), to track the right pin a left-pin SET moves.
// Input blocks (S/PDIF, I2S, ADAT) hold their pins while on, selected or not,
// so the input source itself never needs a pin; it only steps aside when the
// target switches its block off.

/// <summary>The byte constants PinIOApply needs, copied from the Mac's Constants.swift.</summary>
public static class PinIO
{
    /// <summary>What an output slot is called: by its two channels, as on its card.</summary>
    public static string SlotName(int slot) => $"OUT {slot * 2 + 1}/{slot * 2 + 2}";

    // Output slot types.
    public const byte OutputTypeSpdif = 0;
    public const byte OutputTypeI2s = 1;
    /// <summary>Two pins per slot, the A and B outputs of one hardware PWM slice.</summary>
    public const byte OutputTypePwm = 2;

    // Input sources.
    public const int InputSourceUsb = 0;
    public const int InputSourceSpdif = 1;
    public const int InputSourceI2s = 2;
    public const int InputSourceAdat = 3;
    public const int InputSourceSpdif2 = 4;
    public const int InputSourceSpdif3 = 5;
    public const int InputSourceSpdif4 = 6;

    // I2S clocks.
    public const byte ClockModeMaster = 0;
    public const byte ClockModeSlave = 1;
    public const byte ClockPinModeUnified = 0;
    public const byte ClockPinModeSplit = 1;

    /// <summary>The ADAT input ships with no pin assigned.</summary>
    public const byte AdatInputPinUnset = 0xFF;

    // PWM output levels.
    public const byte PwmLevelLow = 0;
    public const byte PwmLevelMedium = 1;
    public const byte PwmLevelHigh = 2;

    // PIN_CONFIG_* status bytes.
    public const byte PinConfigSuccess = 0x00;
    public const byte PinConfigInvalidPin = 0x01;
    public const byte PinConfigPinInUse = 0x02;
    public const byte PinConfigInvalidOutput = 0x03;
    public const byte PinConfigOutputActive = 0x04;
    public const byte PinConfigInvalidParam = 0x05;
    /// <summary>Console only, never on the wire: refused over this link (a wired-only SET over Wi-Fi).</summary>
    public const byte PinConfigWiredOnly = 0xFE;
    /// <summary>No answer from the device.</summary>
    public const byte NoAnswer = 0xFF;

    /// <summary>The PWM slice a GPIO belongs to.</summary>
    public static int PwmSlice(byte gpio) =>
        gpio < 32 ? (gpio >> 1) & 7 : 8 + ((gpio >> 1) & 3);

    /// <summary>Whether two pins are the A and B channels of one PWM slice.</summary>
    public static bool PwmPinsPair(byte a, byte b) =>
        a != b && PwmSlice(a) == PwmSlice(b) && (a & 1) != (b & 1);

    /// <summary>The GPIOs set in a 64-bit pin mask, lowest first.</summary>
    public static IEnumerable<byte> PinsIn(ulong mask)
    {
        for (int i = 0; i < 64; i++)
            if ((mask & (1UL << i)) != 0) yield return (byte)i;
    }
}

/// <summary>A hardware IO configuration. As a target, null means "leave it as it is";
/// as the current state, null means "this board does not have it".</summary>
public sealed class PinIOConfig : IEquatable<PinIOConfig>
{
    public byte[]? SlotTypes { get; set; }
    /// <summary>By slot: the data pin, which is also a PWM slot's left pin.</summary>
    public byte[]? OutputPins { get; set; }
    /// <summary>By slot: the PWM right pin, stored for every slot type.</summary>
    public byte[]? OutputPinsR { get; set; }
    public byte[]? PwmLevels { get; set; }
    /// <summary>The main output switch; null on a board without one.</summary>
    public bool? OutputsOn { get; set; }
    /// <summary>How many slots run while the switch is on. The rest hold no pin
    /// and only store what they are sent.</summary>
    public int? OutputCount { get; set; }
    /// <summary>Index 0 the master or unified pair, 1 the slave pair.</summary>
    public byte[]? BckPins { get; set; }
    public byte? ClockPinMode { get; set; }
    public byte? ClockMode { get; set; }
    public bool? MckEnabled { get; set; }
    public byte? MckPin { get; set; }
    public int? MckMultiplier { get; set; }
    public byte[]? SpdifPins { get; set; }
    /// <summary>The S/PDIF input block: a switch and a count. While on, inputs
    /// 0..count-1 hold their pins whether or not one is selected.</summary>
    public bool? SpdifEnabled { get; set; }
    public int? SpdifCount { get; set; }
    /// <summary>The I2S input block switch. While on it holds the clock pair and the
    /// data pins of the counted pairs, selected or not.</summary>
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

    /// <summary>A deep copy: the arrays are copied too.</summary>
    public PinIOConfig Clone()
    {
        var c = (PinIOConfig)MemberwiseClone();
        c.SlotTypes = (byte[]?)SlotTypes?.Clone();
        c.OutputPins = (byte[]?)OutputPins?.Clone();
        c.OutputPinsR = (byte[]?)OutputPinsR?.Clone();
        c.PwmLevels = (byte[]?)PwmLevels?.Clone();
        c.BckPins = (byte[]?)BckPins?.Clone();
        c.SpdifPins = (byte[]?)SpdifPins?.Clone();
        c.I2sRxPins = (byte[]?)I2sRxPins?.Clone();
        return c;
    }

    private static bool Seq(byte[]? a, byte[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    public bool Equals(PinIOConfig? o) =>
        o is not null
        && Seq(SlotTypes, o.SlotTypes) && Seq(OutputPins, o.OutputPins) && Seq(OutputPinsR, o.OutputPinsR)
        && Seq(PwmLevels, o.PwmLevels) && Seq(BckPins, o.BckPins)
        && OutputsOn == o.OutputsOn && OutputCount == o.OutputCount
        && ClockPinMode == o.ClockPinMode && ClockMode == o.ClockMode
        && MckEnabled == o.MckEnabled && MckPin == o.MckPin && MckMultiplier == o.MckMultiplier
        && Seq(SpdifPins, o.SpdifPins) && SpdifEnabled == o.SpdifEnabled && SpdifCount == o.SpdifCount
        && I2sEnabled == o.I2sEnabled && I2sChannels == o.I2sChannels && Seq(I2sRxPins, o.I2sRxPins)
        && I2sRate == o.I2sRate && InputSource == o.InputSource
        && AdatPin == o.AdatPin && AdatEnabled == o.AdatEnabled
        && AdatInPin == o.AdatInPin && AdatInClockMode == o.AdatInClockMode && AdatInEnabled == o.AdatInEnabled;

    public override bool Equals(object? obj) => Equals(obj as PinIOConfig);

    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var a in new[] { SlotTypes, OutputPins, OutputPinsR, PwmLevels, BckPins, SpdifPins, I2sRxPins })
        {
            h.Add(a?.Length ?? -1);
            if (a is not null) foreach (var b in a) h.Add(b);
        }
        h.Add(ClockPinMode); h.Add(ClockMode); h.Add(MckEnabled); h.Add(MckPin); h.Add(MckMultiplier);
        h.Add(SpdifEnabled); h.Add(SpdifCount); h.Add(I2sEnabled); h.Add(I2sChannels); h.Add(I2sRate);
        h.Add(InputSource); h.Add(AdatPin); h.Add(AdatEnabled); h.Add(AdatInPin); h.Add(AdatInClockMode);
        h.Add(AdatInEnabled); h.Add(OutputsOn); h.Add(OutputCount);
        return h.ToHashCode();
    }
}

/// <summary>One SET the routine can issue.</summary>
public abstract record PinIOOp
{
    private PinIOOp() { }

    public sealed record SlotType(int Slot, byte Type) : PinIOOp;
    public sealed record OutputPin(int Index, byte Pin) : PinIOOp;
    public sealed record OutputPinR(int Index, byte Pin) : PinIOOp;
    public sealed record PwmLevel(int Index, byte Level) : PinIOOp;
    public sealed record OutputsEnable(bool On) : PinIOOp;
    public sealed record OutputCount(int Count) : PinIOOp;
    public sealed record BckPin(int Role, byte Pin) : PinIOOp;
    public sealed record ClockPinMode(byte Mode) : PinIOOp;
    public sealed record ClockMode(byte Mode) : PinIOOp;
    public sealed record MckEnable(bool On) : PinIOOp;
    public sealed record MckPin(byte Pin) : PinIOOp;
    public sealed record MckMultiplier(int Multiplier) : PinIOOp;
    public sealed record SpdifPin(int Index, byte Pin) : PinIOOp;
    public sealed record SpdifEnable(bool On) : PinIOOp;
    public sealed record SpdifCount(int Count) : PinIOOp;
    public sealed record I2sEnable(bool On) : PinIOOp;
    public sealed record I2sChannels(int Channels) : PinIOOp;
    public sealed record I2sRxPin(int Pair, byte Pin) : PinIOOp;
    public sealed record I2sRate(uint Rate) : PinIOOp;
    public sealed record InputSource(int Source) : PinIOOp;
    public sealed record AdatPin(byte Pin) : PinIOOp;
    public sealed record AdatEnable(bool On) : PinIOOp;
    public sealed record AdatInPin(byte Pin) : PinIOOp;
    public sealed record AdatInClockMode(byte Mode) : PinIOOp;
    public sealed record AdatInEnable(bool On) : PinIOOp;

    /// <summary>The function whose own pins never stand in the way of this op:
    /// one pin of it, so a block switch (which starts several) has none.</summary>
    public (PinFunction Function, int Index)? PinOwner => this switch
    {
        SlotType o => (PinFunction.Output, o.Slot),
        OutputPin o => (PinFunction.Output, o.Index),
        OutputPinR o => (PinFunction.Output, o.Index),
        BckPin o => (PinFunction.I2sClock, o.Role),
        MckEnable or MckPin => (PinFunction.Mck, 0),
        SpdifPin o => (PinFunction.SpdifRx, o.Index),
        I2sRxPin o => (PinFunction.I2sRx, o.Pair),
        AdatPin or AdatEnable => (PinFunction.AdatTx, 0),
        AdatInPin or AdatInEnable => (PinFunction.AdatRx, 0),
        _ => null,
    };
}

/// <summary>What the routine needs from a device. Statuses are PIN_CONFIG_* bytes
/// (PinIO.PinConfig*), 0xFF when there was no answer.</summary>
public interface IPinIODevice
{
    byte Perform(PinIOOp op);

    /// <summary>After an accepted SET the device applies on its main loop (an output
    /// type, switch or count, the input source, the I2S clock mode): wait (bounded) until it
    /// reads back. The firmware compares later SETs with the live value, so
    /// the routine must not go on while the switch is still queued.</summary>
    bool WaitForApply(PinIOOp op);

    /// <summary>The fresh free mask of an output pin index, for choosing a temporary pin.</summary>
    ulong? FreeMaskForOutput(int outputIndex);
    ulong? FreeMaskForSpdifInput(int spdifInput);
    ulong? FreeMaskForI2sPair(int i2sPair);

    /// <summary>Every GPIO with any claim, active or stored.</summary>
    IReadOnlySet<byte>? ClaimedPins();

    /// <summary>Who holds <paramref name="pins"/>, for the report of a refused <paramref name="op"/>.</summary>
    string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins);
}

public sealed class PinIOApply
{
    private readonly IPinIODevice _device;
    private readonly PinIOConfig _cur;
    private readonly PinIOConfig _orig;
    private readonly PinIOConfig _tgt;
    private readonly List<string> _problems = [];
    private readonly List<string> _notes = [];

    public IReadOnlyList<string> Problems => _problems;
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>Abort when this returns false (a device switch mid-apply).</summary>
    public Func<bool> StillCurrent { get; set; } = () => true;

    public PinIOApply(IPinIODevice device, PinIOConfig current, PinIOConfig target)
    {
        _device = device;
        _cur = current.Clone();
        _orig = current.Clone();
        var t = target.Clone();
        string? kept = null;
        // A target that leaves the source alone keeps the block of the source
        // that is playing, as the firmware's own restores do, rather than
        // knocking the device back to USB.
        if (t.InputSource is null && current.InputSource is int src)
        {
            if (src == PinIO.InputSourceI2s && t.I2sEnabled == false)
            {
                t.I2sEnabled = true; kept = "The I2S input";
            }
            else if (src == PinIO.InputSourceAdat && t.AdatInEnabled == false)
            {
                t.AdatInEnabled = true; kept = "The ADAT input";
            }
            else if (src is PinIO.InputSourceSpdif or PinIO.InputSourceSpdif2 or PinIO.InputSourceSpdif3 or PinIO.InputSourceSpdif4)
            {
                int i = src == PinIO.InputSourceSpdif ? 0 : src - PinIO.InputSourceSpdif2 + 1;
                if (t.SpdifEnabled == false) { t.SpdifEnabled = true; kept = "The S/PDIF input"; }
                if (t.SpdifCount is int n && n <= i) { t.SpdifCount = i + 1; kept = $"S/PDIF input {i + 1}"; }
            }
        }
        _tgt = t;
        if (kept is not null) _notes.Add($"{kept} stayed on because it is the input source");
    }

    // Naming

    private static string Name(PinIOOp op) => op switch
    {
        PinIOOp.SlotType(var s, var t) => t == PinIO.OutputTypePwm ? $"{PinIO.SlotName(s)} switch to PWM" : $"{PinIO.SlotName(s)} type",
        PinIOOp.OutputPin(var i, _) => $"{PinIO.SlotName(i)} GPIO",
        PinIOOp.OutputPinR(var i, _) => $"{PinIO.SlotName(i)} PWM right GPIO",
        PinIOOp.PwmLevel(var i, _) => $"{PinIO.SlotName(i)} PWM level",
        PinIOOp.OutputsEnable => "Main outputs",
        PinIOOp.OutputCount => "Main output count",
        PinIOOp.BckPin(var r, _) => r == 0 ? "I2S BCK pin" : "I2S slave BCK pin",
        PinIOOp.ClockPinMode => "I2S clock pin mode",
        PinIOOp.ClockMode => "I2S clock mode",
        PinIOOp.MckEnable => "MCK enable",
        PinIOOp.MckPin => "MCK pin",
        PinIOOp.MckMultiplier => "MCK multiplier",
        PinIOOp.SpdifPin(var i, _) => i == 0 ? "S/PDIF RX pin" : $"S/PDIF {i + 1} RX pin",
        PinIOOp.SpdifEnable => "S/PDIF input",
        PinIOOp.SpdifCount => "S/PDIF input count",
        PinIOOp.I2sEnable => "I2S input",
        PinIOOp.I2sChannels => "I2S input channels",
        PinIOOp.I2sRxPin(var p, _) => $"I2S serial data {p + 1} pin",
        PinIOOp.I2sRate => "I2S input rate",
        PinIOOp.InputSource => "Input source",
        PinIOOp.AdatPin => "ADAT output pin",
        PinIOOp.AdatEnable => "ADAT output enable",
        PinIOOp.AdatInPin => "ADAT input pin",
        PinIOOp.AdatInClockMode => "ADAT input clock mode",
        PinIOOp.AdatInEnable => "ADAT input enable",
        _ => op.GetType().Name,
    };

    private static string Describe(byte status, PinIOOp op)
    {
        if (op is PinIOOp.SlotType { Type: PinIO.OutputTypePwm })
        {
            switch (status)
            {
                case PinIO.PinConfigOutputActive: return "needs an output latency of 3 ms or more at a rate PWM supports";
                case PinIO.PinConfigInvalidPin: return "its two pins are not one PWM slice";
            }
        }
        if (op is PinIOOp.OutputsEnable or PinIOOp.OutputCount)
        {
            switch (status)
            {
                case PinIO.PinConfigOutputActive: return "a PWM output needs an output latency of 3 ms or more at a rate PWM supports";
                case PinIO.PinConfigInvalidPin: return "an output that would start has invalid pins";
            }
        }
        if (op is PinIOOp.OutputPinR && status == PinIO.PinConfigInvalidPin) return "not the PWM partner of the left pin";
        return status switch
        {
            PinIO.PinConfigInvalidPin => "invalid pin",
            PinIO.PinConfigPinInUse => "pin already in use",
            PinIO.PinConfigInvalidOutput => "not available on this device",
            PinIO.PinConfigOutputActive => "busy, switch it off first",
            PinIO.PinConfigInvalidParam => "invalid value",
            PinIO.PinConfigWiredOnly => "available over USB only",
            _ => $"status 0x{status:X2}",
        };
    }

    // State

    /// <summary>Issue <paramref name="op"/>; on success record it in the current state.
    /// Reports a refusal unless <paramref name="quiet"/>.</summary>
    private bool Send(PinIOOp op, bool quiet = false)
    {
        byte status = _device.Perform(op);
        if (status != PinIO.PinConfigSuccess)
        {
            if (!quiet)
            {
                string text = status switch
                {
                    PinIO.NoAnswer => $"{Name(op)} not changed: the device did not answer",
                    PinIO.PinConfigWiredOnly => $"{Name(op)} not changed: available over USB only",
                    _ => $"{Name(op)} rejected by the device ({Describe(status, op)})",
                };
                if (status == PinIO.PinConfigPinInUse && _device.ConflictText(op, PinsNeeded(op)) is string who)
                    text += $": {who}";
                _problems.Add(text);
            }
            return false;
        }
        if (IsDeferred(op) && !_device.WaitForApply(op))
        {
            _problems.Add($"{Name(op)} did not take effect on the device in time");
            return false;
        }
        Apply(op);
        return true;
    }

    /// <summary>SETs the device only queues; see <see cref="IPinIODevice.WaitForApply"/>.</summary>
    public static bool IsDeferred(PinIOOp op) =>
        op is PinIOOp.SlotType or PinIOOp.OutputsEnable or PinIOOp.OutputCount or PinIOOp.InputSource or PinIOOp.ClockMode;

    private static byte Next(byte p) => unchecked((byte)(p + 1));

    private static byte? At(byte[]? a, int i) => a is not null && i >= 0 && i < a.Length ? a[i] : null;

    /// <summary>The pins <paramref name="op"/> would take, from the routine's own view of the device.</summary>
    private List<byte> PinsNeeded(PinIOOp op)
    {
        int pair = ActiveClockPair;
        List<byte> clock = _cur.BckPins is { } b ? [b[pair], Next(b[pair])] : [];
        switch (op)
        {
            case PinIOOp.OutputPin(_, var p): return [p];
            case PinIOOp.SpdifPin(_, var p): return [p];
            case PinIOOp.I2sRxPin(_, var p): return [p];
            case PinIOOp.MckPin(var p): return [p];
            case PinIOOp.AdatPin(var p): return [p];
            case PinIOOp.AdatInPin(var p): return p == PinIO.AdatInputPinUnset ? [] : [p];
            case PinIOOp.OutputPinR(_, var p): return [p];
            case PinIOOp.BckPin(_, var p): return [p, Next(p)];
            case PinIOOp.SlotType(var s, PinIO.OutputTypePwm):
            {
                var list = new List<byte>();
                if (At(_cur.OutputPins, s) is byte l) list.Add(l);
                if (At(_cur.OutputPinsR, s) is byte r) list.Add(r);
                return list;
            }
            case PinIOOp.OutputsEnable(var on): return on ? StartPins(0, _cur.OutputCount ?? SlotCount, clock) : [];
            case PinIOOp.OutputCount(var n0):
            {
                int have = _cur.OutputCount ?? SlotCount;
                return _cur.OutputsOn != false && n0 > have ? StartPins(have, n0, clock) : [];
            }
            case PinIOOp.MckEnable: return _cur.MckPin is byte m ? [m] : [];
            case PinIOOp.SpdifEnable: return SpdifPins(0, _cur.SpdifCount ?? 1);
            case PinIOOp.SpdifCount(var n):
            {
                int have = _cur.SpdifCount ?? 1;
                return _cur.SpdifEnabled == true && n > have ? SpdifPins(have, n) : [];
            }
            case PinIOOp.I2sEnable:
            {
                var data = _cur.I2sRxPins?.Take((_cur.I2sChannels ?? 2) / 2).ToList() ?? [];
                return AnyI2sSlot ? data : [.. clock, .. data];
            }
            case PinIOOp.AdatEnable: return _cur.AdatPin is byte a ? [a] : [];
            case PinIOOp.AdatInEnable: return _cur.AdatInPin is byte ai ? [ai] : [];
            case PinIOOp.SlotType or PinIOOp.ClockMode or PinIOOp.ClockPinMode: return clock;
            case PinIOOp.I2sChannels(var n2):   // the pairs already running hold their own pins
                return _cur.I2sRxPins?.Take(Math.Max(0, n2 / 2)).Skip((_cur.I2sChannels ?? 2) / 2).ToList() ?? [];
            default: return [];
        }
    }

    /// <summary>The pins slots <paramref name="from"/> up to <paramref name="to"/> take when they
    /// start, with the clock pair if they bring it up.</summary>
    private List<byte> StartPins(int from, int to, List<byte> clock)
    {
        if (_cur.SlotTypes is not { } types || _cur.OutputPins is not { } left) return [];
        var pins = new List<byte>();
        bool i2s = false;
        for (int s = from; s < to && s < types.Length && s < left.Length; s++)
        {
            pins.Add(left[s]);
            if (types[s] == PinIO.OutputTypePwm && At(_cur.OutputPinsR, s) is byte r) pins.Add(r);
            i2s |= types[s] == PinIO.OutputTypeI2s;
        }
        if (i2s && !AnyI2sSlot && !I2sBlockOn) pins.AddRange(clock);
        return pins;
    }

    private List<byte> SpdifPins(int from, int to)
    {
        if (_cur.SpdifPins is not { } pins) return [];
        var list = new List<byte>();
        for (int i = from; i < to; i++)
            if (i < pins.Length) list.Add(pins[i]);
        return list;
    }

    private void Apply(PinIOOp op)
    {
        var c = _cur;
        switch (op)
        {
            case PinIOOp.SlotType(var s, var t): if (c.SlotTypes is not null) c.SlotTypes[s] = t; break;
            case PinIOOp.OutputPin(var i, var p):
                if (c.OutputPins is not null) c.OutputPins[i] = p;
                // The device moves the right pin to the new pin's partner when the pair breaks.
                if (c.OutputPinsR is not null && !PinIO.PwmPinsPair(p, c.OutputPinsR[i]))
                    c.OutputPinsR[i] = (byte)(p ^ 1);
                break;
            case PinIOOp.OutputPinR(var i, var p): if (c.OutputPinsR is not null) c.OutputPinsR[i] = p; break;
            case PinIOOp.PwmLevel(var i, var l): if (c.PwmLevels is not null) c.PwmLevels[i] = l; break;
            case PinIOOp.OutputsEnable(var e): c.OutputsOn = e; break;
            case PinIOOp.OutputCount(var n): c.OutputCount = n; break;
            case PinIOOp.BckPin(var r, var p): if (c.BckPins is not null) c.BckPins[r] = p; break;
            case PinIOOp.ClockPinMode(var m): c.ClockPinMode = m; break;
            case PinIOOp.ClockMode(var m): c.ClockMode = m; break;
            case PinIOOp.MckEnable(var e): c.MckEnabled = e; break;
            case PinIOOp.MckPin(var p): c.MckPin = p; break;
            case PinIOOp.MckMultiplier(var m): c.MckMultiplier = m; break;
            case PinIOOp.SpdifPin(var i, var p): if (c.SpdifPins is not null) c.SpdifPins[i] = p; break;
            case PinIOOp.SpdifEnable(var e): c.SpdifEnabled = e; break;
            case PinIOOp.SpdifCount(var n): c.SpdifCount = n; break;
            case PinIOOp.I2sEnable(var e): c.I2sEnabled = e; break;
            case PinIOOp.I2sChannels(var ch): c.I2sChannels = ch; break;
            case PinIOOp.I2sRxPin(var i, var p): if (c.I2sRxPins is not null) c.I2sRxPins[i] = p; break;
            case PinIOOp.I2sRate(var r): c.I2sRate = r; break;
            case PinIOOp.InputSource(var s): c.InputSource = s; break;
            case PinIOOp.AdatPin(var p): c.AdatPin = p; break;
            case PinIOOp.AdatEnable(var e): c.AdatEnabled = e; break;
            case PinIOOp.AdatInPin(var p): c.AdatInPin = p; break;
            case PinIOOp.AdatInClockMode(var m): c.AdatInClockMode = m; break;
            case PinIOOp.AdatInEnable(var e): c.AdatInEnabled = e; break;
        }
    }

    /// <summary>A target value that differs from the current one.</summary>
    private static T? Change<T>(T? t, T? c) where T : struct, IEquatable<T> =>
        t is T tv && c is T cv && !tv.Equals(cv) ? tv : null;

    private static T? Element<T>(T[]? t, T[]? c, int i) where T : struct, IEquatable<T> =>
        t is not null && c is not null && i < t.Length && i < c.Length && !t[i].Equals(c[i]) ? t[i] : null;

    private int SlotCount => _cur.SlotTypes?.Length ?? _cur.OutputPins?.Length ?? 0;
    /// <summary>A slot not in use holds no pin and only stores what it is sent.</summary>
    private bool SlotInUse(int s) => _cur.OutputsOn != false && s < (_cur.OutputCount ?? SlotCount);
    private bool AnyI2sSlot
    {
        get
        {
            if (_cur.SlotTypes is not { } types) return false;
            for (int s = 0; s < types.Length; s++)
                if (types[s] == PinIO.OutputTypeI2s && SlotInUse(s)) return true;
            return false;
        }
    }
    private bool I2sBlockOn => _cur.I2sEnabled == true;

    /// <summary>The clock pair the running clocks use (firmware outputs_clock_pair).</summary>
    private int ActiveClockPair =>
        _cur.ClockPinMode == PinIO.ClockPinModeSplit && _cur.ClockMode == PinIO.ClockModeSlave ? 1 : 0;

    private bool BckInUse(int role) => (AnyI2sSlot || I2sBlockOn) && role == ActiveClockPair;
    private bool I2sPairInUse(int p) => I2sBlockOn && p < (_cur.I2sChannels ?? 2) / 2;
    private bool SpdifInUse(int i) => _cur.SpdifEnabled == true && i < (_cur.SpdifCount ?? 1);

    /// <summary>Whether a slot's left or right pin changes in this apply.</summary>
    private bool SlotPinsMove(int s) =>
        Element(_tgt.OutputPins, _cur.OutputPins, s) is not null || Element(_tgt.OutputPinsR, _cur.OutputPinsR, s) is not null;

    // Run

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

    /// <summary>Slots switched to S/PDIF only so their pins could move, with the type they had.</summary>
    private readonly Dictionary<int, byte> _parkedSlots = [];

    /// <summary>Whether <paramref name="source"/> can be selected with the input blocks in
    /// <paramref name="c"/>. The device refuses a source whose block is off (VC_ERR_STATE),
    /// and refuses to switch off or cut the block of the active or pending source.</summary>
    private static bool SourceUsable(int source, PinIOConfig c)
    {
        switch (source)
        {
            case PinIO.InputSourceUsb: return true;
            case PinIO.InputSourceAdat: return c.AdatInEnabled == true;
            case PinIO.InputSourceI2s: return c.I2sEnabled == true;
            case PinIO.InputSourceSpdif: return c.SpdifEnabled ?? true;
            case PinIO.InputSourceSpdif2 or PinIO.InputSourceSpdif3 or PinIO.InputSourceSpdif4:
                int i = source - PinIO.InputSourceSpdif2 + 1;
                return c.SpdifEnabled == true && i < (c.SpdifCount ?? 1);
            default: return true;
        }
    }

    /// <summary>The source the device should end on.</summary>
    private int? FinalSource => _tgt.InputSource ?? _orig.InputSource;

    private void Release()
    {
        // The source steps aside first when its input block is about to be
        // switched off or cut below it. A block that stays on holds its pins
        // whether selected or not, so nothing else needs it to move.
        if (_cur.InputSource is int src)
        {
            var after = _cur.Clone();
            if (_tgt.AdatInEnabled == false) after.AdatInEnabled = false;
            if (_tgt.I2sEnabled == false) after.I2sEnabled = false;
            if (_tgt.SpdifEnabled == false) after.SpdifEnabled = false;
            if (_tgt.SpdifCount is int n0 && after.SpdifCount is int c0 && n0 < c0) after.SpdifCount = n0;
            if (!SourceUsable(src, after))
            {
                int interim = FinalSource is int f && SourceUsable(f, after) ? f : PinIO.InputSourceUsb;
                Send(new PinIOOp.InputSource(interim));
            }
        }
        // Input blocks and counts that end off or smaller.
        if (Change(_tgt.SpdifCount, _cur.SpdifCount) is int n1 && n1 < _cur.SpdifCount!.Value) Send(new PinIOOp.SpdifCount(n1));
        if (_cur.SpdifEnabled == true && _tgt.SpdifEnabled == false) Send(new PinIOOp.SpdifEnable(false));
        if (_cur.I2sEnabled == true && _tgt.I2sEnabled == false) Send(new PinIOOp.I2sEnable(false));
        if (Change(_tgt.I2sChannels, _cur.I2sChannels) is int n2 && n2 < _cur.I2sChannels!.Value)
            Send(new PinIOOp.I2sChannels(n2));
        // Outputs that end switched off or past a smaller count stop first, so
        // their pins are free for the rest and their own changes are stores.
        if (_cur.OutputsOn == true && _tgt.OutputsOn == false) Send(new PinIOOp.OutputsEnable(false));
        if (Change(_tgt.OutputCount, _cur.OutputCount) is int n3 && n3 < _cur.OutputCount!.Value) Send(new PinIOOp.OutputCount(n3));
        // Slots that end as another type go through S/PDIF.
        if (_cur.SlotTypes is { } t1)
        {
            var types = (byte[])t1.Clone();
            for (int s = 0; s < types.Length; s++)
                if (SlotInUse(s) && types[s] != PinIO.OutputTypeSpdif && Element(_tgt.SlotTypes, _cur.SlotTypes, s) is not null)
                    Send(new PinIOOp.SlotType(s, PinIO.OutputTypeSpdif));
        }
        // A PWM pair moves as S/PDIF and switches back at start, so no
        // half-moved pair is ever checked as a running unit.
        if (_cur.SlotTypes is { } t2)
        {
            int count = t2.Length;
            for (int s = 0; s < count; s++)
            {
                if (!(SlotInUse(s) && _cur.SlotTypes![s] == PinIO.OutputTypePwm && SlotPinsMove(s))) continue;
                if (Send(new PinIOOp.SlotType(s, PinIO.OutputTypeSpdif), quiet: true)) _parkedSlots[s] = PinIO.OutputTypePwm;
                else _problems.Add($"{PinIO.SlotName(s)} could not be switched to S/PDIF to move its PWM pins");
            }
        }
        // The pair the I2S outputs run on cannot move under them
        // (VC_ERR_STATE), so they are parked on S/PDIF until start.
        int pair = ActiveClockPair;
        if (AnyI2sSlot && Element(_tgt.BckPins, _cur.BckPins, pair) is not null && _cur.SlotTypes is { } t3)
        {
            var types = (byte[])t3.Clone();
            for (int s = 0; s < types.Length; s++)
            {
                if (!SlotInUse(s) || types[s] != PinIO.OutputTypeI2s) continue;
                if (Send(new PinIOOp.SlotType(s, PinIO.OutputTypeSpdif), quiet: true)) _parkedSlots[s] = PinIO.OutputTypeI2s;
                else _problems.Add($"{PinIO.SlotName(s)} type could not be switched to S/PDIF to move the clock pins");
            }
        }
        // Enables that end off. MCK also stops to move its pin; the others
        // move while running.
        if (_cur.MckEnabled == true && (_tgt.MckEnabled == false || Change(_tgt.MckPin, _cur.MckPin) is not null))
            Send(new PinIOOp.MckEnable(false));
        if (_cur.AdatEnabled == true && _tgt.AdatEnabled == false) Send(new PinIOOp.AdatEnable(false));
        if (_cur.AdatInEnabled == true && _tgt.AdatInEnabled == false) Send(new PinIOOp.AdatInEnable(false));
    }

    private void Store()
    {
        // The type first: a slot stored as PWM has its pin checked as a pair.
        if (_cur.SlotTypes is { } slots)
        {
            for (int s = 0; s < slots.Length; s++)
            {
                if (SlotInUse(s)) continue;
                if (Element(_tgt.SlotTypes, _cur.SlotTypes, s) is byte type) Send(new PinIOOp.SlotType(s, type));
                if (Element(_tgt.OutputPins, _cur.OutputPins, s) is byte p) Send(new PinIOOp.OutputPin(s, p));
            }
        }
        for (int role = 0; role < 2; role++)
        {
            if (BckInUse(role)) continue;
            if (Element(_tgt.BckPins, _cur.BckPins, role) is byte p) Send(new PinIOOp.BckPin(role, p));
        }
        if (_cur.MckEnabled != true && Change(_tgt.MckPin, _cur.MckPin) is byte mp) Send(new PinIOOp.MckPin(mp));
        if (_cur.SpdifPins is { } sp)
        {
            for (int i = 0; i < sp.Length; i++)
            {
                if (SpdifInUse(i)) continue;
                if (Element(_tgt.SpdifPins, _cur.SpdifPins, i) is byte p) Send(new PinIOOp.SpdifPin(i, p));
            }
        }
        if (_cur.I2sRxPins is { } rx)
        {
            for (int p = 0; p < rx.Length; p++)
            {
                if (I2sPairInUse(p)) continue;
                if (Element(_tgt.I2sRxPins, _cur.I2sRxPins, p) is byte g) Send(new PinIOOp.I2sRxPin(p, g));
            }
        }
        if (_cur.AdatEnabled != true && Change(_tgt.AdatPin, _cur.AdatPin) is byte ap) Send(new PinIOOp.AdatPin(ap));
        if (_cur.AdatInEnabled != true && Change(_tgt.AdatInPin, _cur.AdatInPin) is byte aip)
            Send(new PinIOOp.AdatInPin(aip));
    }

    /// <summary>A pending move of a function that stays in use.</summary>
    private enum MoverKind { Output, Spdif, I2sRx, Bck, AdatTx, AdatRx }

    private readonly record struct Mover(MoverKind Kind, int Index = 0)
    {
        public bool IsInput => Kind is MoverKind.Spdif or MoverKind.I2sRx or MoverKind.AdatRx;
    }

    private static byte? PinOf(Mover m, PinIOConfig c) => m.Kind switch
    {
        MoverKind.Output => At(c.OutputPins, m.Index),
        MoverKind.Spdif => At(c.SpdifPins, m.Index),
        MoverKind.I2sRx => At(c.I2sRxPins, m.Index),
        MoverKind.Bck => At(c.BckPins, m.Index),
        MoverKind.AdatTx => c.AdatPin,
        MoverKind.AdatRx => c.AdatInPin,
        _ => null,
    };

    private static PinIOOp OpFor(Mover m, byte p) => m.Kind switch
    {
        MoverKind.Output => new PinIOOp.OutputPin(m.Index, p),
        MoverKind.Spdif => new PinIOOp.SpdifPin(m.Index, p),
        MoverKind.I2sRx => new PinIOOp.I2sRxPin(m.Index, p),
        MoverKind.Bck => new PinIOOp.BckPin(m.Index, p),
        MoverKind.AdatTx => new PinIOOp.AdatPin(p),
        _ => new PinIOOp.AdatInPin(p),
    };

    private List<Mover> PendingMoves()
    {
        var all = new List<Mover>();
        for (int i = 0; i < (_cur.OutputPins?.Length ?? 0); i++) if (SlotInUse(i)) all.Add(new(MoverKind.Output, i));
        if (_cur.SpdifPins is { } sp)
            for (int i = 0; i < sp.Length; i++) if (SpdifInUse(i)) all.Add(new(MoverKind.Spdif, i));
        if (_cur.I2sRxPins is { } rx)
            for (int p = 0; p < rx.Length; p++) if (I2sPairInUse(p)) all.Add(new(MoverKind.I2sRx, p));
        for (int r = 0; r < 2; r++) if (BckInUse(r)) all.Add(new(MoverKind.Bck, r));
        if (_cur.AdatEnabled == true) all.Add(new(MoverKind.AdatTx));
        if (_cur.AdatInEnabled == true) all.Add(new(MoverKind.AdatRx));
        return all.Where(m =>
        {
            if (PinOf(m, _tgt) is not byte want || PinOf(m, _cur) is not byte have) return false;
            return want != have && !(m.Kind == MoverKind.AdatRx && want == PinIO.AdatInputPinUnset);
        }).ToList();
    }

    /// <summary>Attempt every pending move, quietly, until a pass makes no progress.</summary>
    private List<Mover> SettleMoves()
    {
        var pending = PendingMoves();
        bool progress = true;
        while (progress && pending.Count > 0 && StillCurrent())
        {
            progress = false;
            foreach (var m in pending)
            {
                if (PinOf(m, _tgt) is not byte want) continue;
                if (Send(OpFor(m, want), quiet: true)) progress = true;
            }
            pending = PendingMoves();
        }
        return pending;
    }

    private void Move()
    {
        var left = SettleMoves();
        // What remains is either a swap (each wants a pin another holds) or a
        // real refusal. Break swaps through a temporary pin.
        int attempts = 0;
        while (left.Count > 0 && attempts < left.Count && StillCurrent())
        {
            attempts += 1;
            if (SwapBreak(left) is not { } pick) break;
            var (m, temp) = pick;
            byte original = PinOf(m, _cur)!.Value;
            if (!Send(OpFor(m, temp), quiet: true)) break;
            int before = left.Count;
            left = SettleMoves();
            if (left.Count < before && !left.Contains(m))
            {
                _notes.Add($"{MoverName(m)} was routed through GPIO {temp} briefly to swap pins");
            }
            else if (PinOf(m, _cur) == temp)
            {
                // Nothing moved into its old pin: put it back.
                if (!Send(OpFor(m, original), quiet: true))
                    _problems.Add($"{MoverName(m)} was left on GPIO {temp} after a failed swap; set it by hand");
                break;
            }
        }
        foreach (var m in PendingMoves())
        {
            if (PinOf(m, _tgt) is not byte want) continue;
            bool swap = Blocking(m) is not null;
            // One last attempt, reported, so the message carries the reason.
            if (!Send(OpFor(m, want)) && swap)
                _notes.Add($"{MoverName(m)} could not swap pins automatically; move it by hand");
        }
    }

    private static string MoverName(Mover m) => m.Kind switch
    {
        MoverKind.Output => PinIO.SlotName(m.Index),
        MoverKind.Spdif => m.Index == 0 ? "S/PDIF input" : $"S/PDIF input {m.Index + 1}",
        MoverKind.I2sRx => $"I2S serial data {m.Index + 1}",
        MoverKind.Bck => "I2S clock pins",
        MoverKind.AdatTx => "ADAT output",
        _ => "ADAT input",
    };

    /// <summary>Every pin a mover occupies: the clock pair is BCK and LRCLK (BCK + 1).</summary>
    private static List<byte> HeldPins(Mover m, PinIOConfig c)
    {
        if (PinOf(m, c) is not byte p) return [];
        return m.Kind == MoverKind.Bck ? [p, Next(p)] : [p];
    }

    /// <summary>The pending mover holding a pin <paramref name="m"/> wants, if any. Counts the
    /// LRCLK pin, so a swap with the clock pair (now held whenever the I2S input
    /// block is on) is seen and broken through a temporary pin.</summary>
    private Mover? Blocking(Mover m)
    {
        var want = HeldPins(m, _tgt);
        if (want.Count == 0) return null;
        foreach (var o in PendingMoves())
            if (o != m && HeldPins(o, _cur).Intersect(want).Any()) return o;
        return null;
    }

    /// <summary>Choose who moves to a temporary pin, and which pin. An input in the
    /// swap goes first, since an input pin drives nothing. An output only
    /// takes a pin no function claims at all, active or stored, and that no
    /// target of this apply wants.</summary>
    private (Mover, byte)? SwapBreak(List<Mover> left)
    {
        // Members of a swap: each is blocked by another pending mover.
        var members = left.Where(m => Blocking(m) is not null && m.Kind != MoverKind.Bck).ToList();
        if (members.Count == 0) return null;
        var targets = new HashSet<byte>();
        foreach (var m in PendingMoves()) if (PinOf(m, _tgt) is byte p) targets.Add(p);
        foreach (var p in new[] { _tgt.MckPin, _tgt.AdatPin, _tgt.AdatInPin }) if (p is byte b) targets.Add(b);
        targets.UnionWith(_tgt.OutputPins ?? []);
        targets.UnionWith(_tgt.OutputPinsR ?? []);
        targets.UnionWith(_tgt.SpdifPins ?? []);
        targets.UnionWith(_tgt.I2sRxPins ?? []);
        if (_tgt.BckPins is { } bck) foreach (var b in bck) { targets.Add(b); targets.Add(Next(b)); }
        var ordered = members.Where(m => m.IsInput).Concat(members.Where(m => !m.IsInput));
        var claimed = _device.ClaimedPins();
        foreach (var m in ordered)
        {
            ulong? mask = m.Kind switch
            {
                MoverKind.Output => _device.FreeMaskForOutput(m.Index),
                MoverKind.Spdif => _device.FreeMaskForSpdifInput(m.Index),
                MoverKind.I2sRx => _device.FreeMaskForI2sPair(m.Index),
                _ => null,
            };
            if (mask is not ulong mk) continue;
            foreach (var p in PinIO.PinsIn(mk))
            {
                if (targets.Contains(p)) continue;
                if (!m.IsInput && (claimed is null || claimed.Contains(p))) continue;
                return (m, p);
            }
        }
        return null;
    }

    private void Start()
    {
        // Clocks: pin mode, then clock mode, then the slots and the input.
        if (Change(_tgt.ClockPinMode, _cur.ClockPinMode) is byte cpm) Send(new PinIOOp.ClockPinMode(cpm));
        if (Change(_tgt.ClockMode, _cur.ClockMode) is byte cm) Send(new PinIOOp.ClockMode(cm));
        // Clock pins of a pair that came out of use above, now that the mode settled.
        for (int role = 0; role < 2; role++)
        {
            if (BckInUse(role)) continue;
            if (Element(_tgt.BckPins, _cur.BckPins, role) is byte p) Send(new PinIOOp.BckPin(role, p));
        }
        // Right pins after the left pins settled (each must pair with its left pin),
        // then types: a PWM switch claims both pins as one unit.
        if (_tgt.OutputPinsR is { } pinsR && _cur.OutputPinsR is { } haveLive)
        {
            var have = (byte[])haveLive.Clone();
            for (int s = 0; s < pinsR.Length; s++)
            {
                if (s >= have.Length) continue;
                // A moved left pin may have dragged the right one; resend rather than trust the model.
                // An unchanged right pin that no longer pairs with the moved left pin is
                // stale: the device's dragged partner stands.
                bool leftMoved = Element(_cur.OutputPins, _orig.OutputPins, s) is not null;
                bool pairs = _cur.OutputPins is { } op ? s < op.Length && PinIO.PwmPinsPair(op[s], pinsR[s]) : true;
                bool stale = !pairs && pinsR[s] == At(_orig.OutputPinsR, s);
                if ((pinsR[s] != have[s] || leftMoved) && !stale)
                    Send(new PinIOOp.OutputPinR(s, pinsR[s]));
            }
        }
        if (_cur.SlotTypes is { } typesLive)
        {
            var types = (byte[])typesLive.Clone();
            for (int s = 0; s < types.Length; s++)
            {
                byte? tgtType = At(_tgt.SlotTypes, s);
                byte want = tgtType ?? (_parkedSlots.TryGetValue(s, out var parked) ? parked : types[s]);
                if (want != PinIO.OutputTypeSpdif && _cur.SlotTypes![s] != want) Send(new PinIOOp.SlotType(s, want));
            }
        }
        if (_tgt.PwmLevels is { } levels && _cur.PwmLevels is { } haveLevelsLive)
        {
            var haveLevels = (byte[])haveLevelsLive.Clone();
            for (int s = 0; s < levels.Length; s++)
                if (s < haveLevels.Length && levels[s] != haveLevels[s])
                    Send(new PinIOOp.PwmLevel(s, levels[s]));
        }
        // The slots that start do so as one unit, with their settings stored above.
        // While the switch is off the count is a plain store, so it goes first.
        if (Change(_tgt.OutputCount, _cur.OutputCount) is int slotsUp) Send(new PinIOOp.OutputCount(slotsUp));
        if (_tgt.OutputsOn == true && _cur.OutputsOn == false) Send(new PinIOOp.OutputsEnable(true));
        if (Change(_tgt.I2sChannels, _cur.I2sChannels) is int ch && ch > _cur.I2sChannels!.Value) Send(new PinIOOp.I2sChannels(ch));
        if (Change(_tgt.I2sRate, _cur.I2sRate) is uint rate) Send(new PinIOOp.I2sRate(rate));
        if (Change(_tgt.MckMultiplier, _cur.MckMultiplier) is int mult) Send(new PinIOOp.MckMultiplier(mult));

        // Enables, back to the target or to how they were. Their pins were
        // stored above, so a refusal here means another function holds one.
        // A count raise goes before its block switch: while the block is off it
        // is a plain store, and the switch then claims every input as one unit.
        if ((_tgt.MckEnabled ?? _orig.MckEnabled) == true && _cur.MckEnabled == false) Send(new PinIOOp.MckEnable(true));
        if (Change(_tgt.SpdifCount, _cur.SpdifCount) is int n && n > _cur.SpdifCount!.Value) Send(new PinIOOp.SpdifCount(n));
        if ((_tgt.SpdifEnabled ?? _orig.SpdifEnabled) == true && _cur.SpdifEnabled == false) Send(new PinIOOp.SpdifEnable(true));
        if ((_tgt.I2sEnabled ?? _orig.I2sEnabled) == true && _cur.I2sEnabled == false) Send(new PinIOOp.I2sEnable(true));
        if (Change(_tgt.AdatInClockMode, _cur.AdatInClockMode) is byte aicm) Send(new PinIOOp.AdatInClockMode(aicm));
        if ((_tgt.AdatEnabled ?? _orig.AdatEnabled) == true && _cur.AdatEnabled == false) Send(new PinIOOp.AdatEnable(true));
        if ((_tgt.AdatInEnabled ?? _orig.AdatInEnabled) == true && _cur.AdatInEnabled == false) Send(new PinIOOp.AdatInEnable(true));
        // The source last: its input is running again by now. A source whose
        // input the target leaves off cannot come back; say where it stayed.
        if (FinalSource is int src && _cur.InputSource is int now && now != src)
        {
            if (SourceUsable(src, _cur))
                Send(new PinIOOp.InputSource(src));
            else
                _notes.Add($"The input source stayed on {(now == PinIO.InputSourceUsb ? "USB" : $"source {now}")} because its input is now switched off");
        }
    }
}
