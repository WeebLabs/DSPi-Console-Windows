using System;
using System.Collections.Generic;
using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>
/// Board capability context used to format pin owner names consistently.
/// </summary>
public readonly record struct PinNamingOptions(
    bool MultiSpdif = false,
    int SpdifInputCount = 1,
    int I2sMaxPairs = 1,
    Func<int, string?>? CsNameLookup = null)
{
    public static PinNamingOptions Default => new(false, 1, 1, null);
}

/// <summary>
/// How a pin picker treats a <b>Held pin</b> owned by another function.
/// </summary>
public enum PinPickerMode
{
    /// <summary>The function is in use (or will be once applied): Held pins are shown disabled.</summary>
    Claim,
    /// <summary>The function is off: any valid pin can be stored as a Stored pin, with Held pins marked.</summary>
    Store,
}

/// <summary>
/// One row in a pin picker dropdown.
/// </summary>
public readonly record struct PinChoice(byte Pin, bool Enabled, string? Note);

/// <summary>
/// Display entry for Pin Overview, covering both <b>Held pin</b> and <b>Stored pin</b> claims.
/// </summary>
public readonly record struct PinDisplayClaim(string Name, PinRole Role, bool IsHeld, PinFunction? Function, byte Index)
{
    public bool IsStored => !IsHeld;
}

/// <summary>
/// Naming, conflict-reason, and picker-choice helpers over a <see cref="PinMapSnapshot"/>.
/// </summary>
public static class PinOwnership
{
    public static string OwnerName(PinClaim claim, PinNamingOptions opts)
    {
        int i = claim.Index;
        if (claim.Function is not { } fn) return $"Function {claim.FunctionId}";
        return fn switch
        {
            PinFunction.Output => $"Output {i + 1}",
            PinFunction.Pdm => "Subwoofer",
            PinFunction.I2sClock => i == 0
                ? (claim.Role == 1 ? "I2S LRCLK" : "I2S BCK")
                : (claim.Role == 1 ? "I2S Slave LRCLK" : "I2S Slave BCK"),
            PinFunction.Mck => "I2S MCK",
            PinFunction.AdatTx => "ADAT Output",
            PinFunction.AdatRx => "ADAT Input",
            PinFunction.SpdifRx => opts.MultiSpdif && opts.SpdifInputCount > 1 ? $"S/PDIF {i + 1} RX" : "S/PDIF RX",
            PinFunction.I2sRx => opts.I2sMaxPairs > 1 ? $"I2S RX {i + 1}" : "I2S RX",
            PinFunction.DacMute => "DAC Mute",
            PinFunction.UartCtrl => "UART Control",
            PinFunction.I2cCtrl => "I2C Control",
            PinFunction.ControlSurface => opts.CsNameLookup?.Invoke(i) is { Length: > 0 } csName
                ? csName
                : $"Control Surface {i + 1}",
            _ => $"Function {claim.FunctionId}",
        };
    }

    /// <summary>
    /// Names of active <b>Held pin</b> owners of <paramref name="pin"/>, excluding
    /// <paramref name="excludeFunction"/> at <paramref name="excludeIndex"/>.
    /// Returns null if no other function holds it (a <b>Stored pin</b> blocks nothing).
    /// </summary>
    public static string? HeldOwnerLabel(
        PinMapSnapshot snapshot,
        byte pin,
        PinNamingOptions opts,
        PinFunction? excludeFunction = null,
        int excludeIndex = 0)
    {
        var names = new List<string>();
        foreach (var claim in snapshot.ClaimsOn(pin))
        {
            if (!claim.IsHeld) continue;
            if (excludeFunction is { } ex && claim.IsOwnedBy(ex, excludeIndex)) continue;
            string name = OwnerName(claim, opts);
            if (!names.Contains(name)) names.Add(name);
        }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>
    /// Non-empty reason why <paramref name="pin"/> is outside a function's free mask.
    /// </summary>
    public static string BlockReason(
        PinMapSnapshot snapshot,
        byte pin,
        PinAvailability avail,
        PinFunction function,
        PinNamingOptions opts,
        int index = 0)
    {
        if (HeldOwnerLabel(snapshot, pin, opts, function, index) is { } owner) return owner;
        if (avail.Flags.HasFlag(PinAvailFlags.PairPlusOne) && pin < 63 &&
            HeldOwnerLabel(snapshot, (byte)(pin + 1), opts, function, index) is { } pairOwner)
        {
            return $"GPIO {pin + 1}: {pairOwner}";
        }
        return function switch
        {
            PinFunction.I2cCtrl => "I2C bus in use",
            PinFunction.ControlSurface => "in use",
            _ => "unavailable",
        };
    }

    public static IReadOnlyList<PinChoice> BuildChoices(
        PinAvailability? avail,
        PinMapSnapshot snapshot,
        PinPickerMode mode,
        PinFunction function,
        PinNamingOptions opts,
        int index = 0,
        int role = 0,
        int? group = null,
        byte? current = null,
        ulong extraFree = 0)
    {
        if (avail == null)
        {
            return current is { } cur && cur != 0xFF
                ? new[] { new PinChoice(cur, Enabled: true, Note: null) }
                : Array.Empty<PinChoice>();
        }

        IReadOnlyList<byte> valid = group is { } g && g >= 0 && g < avail.GroupCount && role >= 0 && role < avail.RoleCount
            ? PinAvailability.PinsInMask(avail.Masks[g][role].Valid)
            : avail.ValidPins(role);

        var rows = new List<PinChoice>(valid.Count + 1);
        foreach (byte pin in valid)
        {
            bool free = avail.IsFree(pin, role) || (pin < 64 && (extraFree & (1UL << pin)) != 0);
            if (free)
            {
                rows.Add(new PinChoice(pin, Enabled: true, Note: null));
                continue;
            }

            string reason = BlockReason(snapshot, pin, avail, function, opts, index);
            if (mode == PinPickerMode.Claim)
            {
                rows.Add(new PinChoice(pin, Enabled: current.HasValue && pin == current.Value, Note: reason));
            }
            else
            {
                rows.Add(new PinChoice(pin, Enabled: true, Note: $"held by {reason}"));
            }
        }

        if (current is { } curPin && curPin != 0xFF && !rows.Any(r => r.Pin == curPin))
        {
            rows.Add(new PinChoice(curPin, Enabled: true, Note: "not valid here"));
            rows.Sort((a, b) => a.Pin.CompareTo(b.Pin));
        }

        return rows;
    }

    /// <summary>
    /// All claims on <paramref name="pin"/> for Pin Overview, with <b>Held pin</b> claims before <b>Stored pin</b> claims.
    /// </summary>
    public static IReadOnlyList<PinDisplayClaim> ClaimsForDisplay(
        PinMapSnapshot snapshot,
        byte pin,
        PinNamingOptions opts) =>
        snapshot.ClaimsOn(pin)
            .OrderByDescending(c => c.IsHeld)
            .Select(c => new PinDisplayClaim(
                OwnerName(c, opts),
                c.Function?.Role() ?? PinRole.Utility,
                c.IsHeld,
                c.Function,
                c.Index))
            .ToList();

    /// <summary>
    /// Formats a conflict description for a refused write (<c>VC_ERR_PIN_IN_USE</c>).
    /// </summary>
    public static string? DescribePinConflict(
        IReadOnlyList<PinClaim> claims,
        PinNamingOptions opts,
        PinFunction? function,
        int index,
        IReadOnlyList<byte> pins)
    {
        var parts = new List<string>();
        foreach (byte pin in pins)
        {
            var owners = new List<string>();
            foreach (var c in claims)
            {
                if (c.Gpio != pin || !c.IsHeld) continue;
                if (function is { } fn && c.IsOwnedBy(fn, index)) continue;
                string name = OwnerName(c, opts);
                if (!owners.Contains(name)) owners.Add(name);
            }
            if (owners.Count > 0)
            {
                parts.Add($"GPIO {pin} is held by {string.Join(", ", owners)}");
            }
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    public static string? UnavailableReason(PinMapSupport support) => support switch
    {
        PinMapSupport.Absent => "Update the firmware to change pins",
        PinMapSupport.Denied => "Pin changes need an admin session on this DSPi Link hub",
        PinMapSupport.Failed => "The device did not report its pins; reconnect to try again",
        _ => null,
    };

    public static string FunctionTitle(PinFunction fn) => fn switch
    {
        PinFunction.Output => "outputs",
        PinFunction.Pdm => "subwoofer",
        PinFunction.I2sClock => "I2S clocks",
        PinFunction.Mck => "MCK",
        PinFunction.AdatTx => "ADAT output",
        PinFunction.AdatRx => "ADAT input",
        PinFunction.SpdifRx => "S/PDIF inputs",
        PinFunction.I2sRx => "I2S inputs",
        PinFunction.DacMute => "DAC mute",
        PinFunction.UartCtrl => "UART control",
        PinFunction.I2cCtrl => "I2C control",
        PinFunction.ControlSurface => "control surfaces",
        _ => $"function {(byte)fn}",
    };

    public static string? FormatSubstitutedNotice(PinStateReply state)
    {
        var fns = state.SubstitutedFunctions;
        if (fns.Count == 0) return null;
        return "Pins changed on load: " + string.Join(", ", fns.Select(FunctionTitle));
    }
}
