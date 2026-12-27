using System.Globalization;

namespace DSPiConsole.Core.Models;

/// <summary>
/// The main output switch and count (firmware 1.1.7, after the Mac's
/// OutputBlock.swift). Slots 0..Count-1 run while the switch is on; RP2040 has
/// the count only. The device accepts a change at once and makes it a little
/// later, under a fade: a slot's pins are free only once it has stopped.
/// </summary>
public readonly record struct OutputBlock(bool On, int Count)
{
    public const byte OffBit = 0x80;

    /// <summary>The wiring record's byte, read as the device does: a count of 0 or
    /// past the board means every slot, and the switch bit means nothing on a
    /// board without a switch.</summary>
    public static OutputBlock FromRaw(byte raw, int slots, bool hasSwitch)
    {
        int n = raw & 0x07;
        return new OutputBlock(!hasSwitch || (raw & OffBit) == 0, n >= 1 && n <= slots ? n : slots);
    }

    /// <summary>Whether a slot (from 0) runs and holds its pins.</summary>
    public bool Uses(int slot) => On && slot >= 0 && slot < Count;

    /// <summary>Why the device plays nothing, or will at a high rate, while the main
    /// outputs are off. Silent is false when it is only a limit to know about.</summary>
    public static (string Text, bool Silent)? NothingPlays(OutputBlock block, bool adatSupported, bool adatOn, uint sampleRateHz)
    {
        if (block.On) return null;
        if (!adatSupported) return ("The main outputs are off, so nothing plays.", true);
        if (!adatOn) return ("The main outputs and ADAT are both off, so nothing plays.", true);
        if (sampleRateHz > 48000)
        {
            string khz = (sampleRateHz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            return ($"Only ADAT is on, and it pauses above 48 kHz, so nothing plays at {khz} kHz.", true);
        }
        return ("Only ADAT is on. It pauses above 48 kHz, so nothing plays at 88.2 or 96 kHz.", false);
    }

    /// <summary>The message for a refused switch or count, naming pins and their holders.</summary>
    public static string RefusalMessage(byte status, OutputBlock target, bool enabling, IReadOnlyList<OutputStartProblem> problems)
    {
        string what = enabling ? "enable the main outputs" : $"use {target.Count} output{(target.Count == 1 ? "" : "s")}";
        switch (status)
        {
            case PinIO.PinConfigWiredOnly: return "Main outputs not changed: available over USB only";
            case PinIO.PinConfigInvalidOutput: return "This device doesn't support that number of outputs";
            case PinIO.NoAnswer: return "Main outputs not changed: the device did not answer";
        }
        if (problems.Count > 0) return $"Can't {what}. " + string.Join("; ", problems.Select(p => p.Named));
        return status switch
        {
            PinIO.PinConfigPinInUse => $"Can't {what}: a pin it needs is in use",
            PinIO.PinConfigInvalidPin => $"Can't {what}: the pins of an output are invalid",
            PinIO.PinConfigOutputActive => $"Can't {what}: a PWM output needs an output latency of 3 ms or more, at a sample rate PWM supports",
            _ => $"Can't {what}: the device refused the change",
        };
    }
}

/// <summary>One reason the device would refuse to start output slots.</summary>
/// <param name="Slot">From 0; null for something all the starting slots share.</param>
/// <param name="Pin">The pin in question, for a link to the control that holds it.</param>
public readonly record struct OutputStartProblem(int? Slot, string Text, byte? Pin = null)
{
    /// <summary>With the output named, for a message that covers several of them.</summary>
    public string Named => Slot is int s ? $"{PinIO.SlotName(s)}: {Text}" : Text;
}

/// <summary>What decides whether output slots can start: the stored settings of
/// every slot and the board's claim list.</summary>
public sealed record OutputStartContext(
    OutputBlock Before, byte[] Types, byte[] Pins, byte[] PinsR,
    IReadOnlyList<PinClaim> Claims, PinNaming Naming,
    IReadOnlyList<byte> ClockPins, bool I2sInputOn, bool LatencyBarsPwm)
{
    private bool IsPwm(int s) => Types[s] == PinIO.OutputTypePwm;
    private byte[] PinsOf(int s) => IsPwm(s) ? [Pins[s], PinsR[s]] : [Pins[s]];

    private string? Holder(byte pin, Func<PinClaim, bool> own)
    {
        var names = Claims.Where(c => c.Active && c.Gpio == pin && !own(c))
            .Select(c => PinOwners.Name(c, Naming)).Distinct().ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>Why the device would refuse <paramref name="target"/>. It checks the
    /// starting slots as one unit, each other included.</summary>
    public IReadOnlyList<OutputStartProblem> Problems(OutputBlock target)
    {
        var starting = Enumerable.Range(0, Types.Length).Where(s => target.Uses(s) && !Before.Uses(s)).ToList();
        var problems = new List<OutputStartProblem>();
        if (starting.Count == 0) return problems;

        for (int n = 0; n < starting.Count; n++)
        {
            int slot = starting[n];
            var earlier = starting.Take(n).ToList();
            foreach (var pin in PinsOf(slot))
            {
                if (Holder(pin, c => c.IsOwnedBy(PinFunction.Output, slot)) is { } who)
                    problems.Add(new(slot, $"GPIO {pin} is held by {who}", pin));
                else if (earlier.FindIndex(s => PinsOf(s).Contains(pin)) is >= 0 and var i)
                    problems.Add(new(slot, $"GPIO {pin} is also set on {PinIO.SlotName(earlier[i])}"));
            }
            if (IsPwm(slot) && PwmProblem(slot, target, earlier) is { } text) problems.Add(new(slot, text));
        }

        // The first I2S slot brings the clock pair up, unless something runs it already.
        bool runs = I2sInputOn || Enumerable.Range(0, Types.Length).Any(s => Before.Uses(s) && Types[s] == PinIO.OutputTypeI2s);
        if (!runs && starting.Any(s => Types[s] == PinIO.OutputTypeI2s))
        {
            foreach (var pin in ClockPins)
            {
                if (Holder(pin, c => c.Function == PinFunction.I2sClock) is { } who)
                    problems.Add(new(null, $"I2S clock pin GPIO {pin} is held by {who}", pin));
                else if (starting.FindIndex(s => PinsOf(s).Contains(pin)) is >= 0 and var i)
                    problems.Add(new(null, $"I2S clock pin GPIO {pin} is also set on {PinIO.SlotName(starting[i])}"));
            }
        }
        return problems;
    }

    /// <summary>The rules only a PWM slot has: a legal pair, a PWM slice of its own,
    /// and a latency PWM can run at.</summary>
    private string? PwmProblem(int slot, OutputBlock target, List<int> earlier)
    {
        byte l = Pins[slot], r = PinsR[slot];
        if (!PinIO.PwmPinsPair(l, r)) return $"GPIO {l} and GPIO {r} are not a PWM pair";
        int slice = PinIO.PwmSlice(l);
        // Two outputs on one slice are named only when they share no pin, which is reported already.
        for (int s = 0; s < Types.Length; s++)
        {
            if (s == slot || !IsPwm(s) || !target.Uses(s) || !(Before.Uses(s) || earlier.Contains(s))) continue;
            if (PinsOf(s).Contains(l) || PinsOf(s).Contains(r)) continue;
            if (PinIO.PwmSlice(Pins[s]) == slice) return $"GPIO {l}/{r} use the same PWM hardware as {PinIO.SlotName(s)}";
        }
        foreach (var c in Claims)
        {
            if (!c.Active || c.Function != PinFunction.ControlSurface || c.Gpio == l || c.Gpio == r) continue;
            if ((CsType)c.CsType is CsType.LedPwm or CsType.AuxPwm && PinIO.PwmSlice(c.Gpio) == slice)
                return $"GPIO {l}/{r} use the same PWM hardware as {PinOwners.Name(c, Naming)} on GPIO {c.Gpio}";
        }
        return LatencyBarsPwm ? "PWM needs an output latency of 3 ms or more" : null;
    }
}
