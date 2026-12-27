using System.Buffers.Binary;
using System.Numerics;

namespace DSPiConsole.Core.Models;

// Replies of the pin availability GETs, SYS.PIN_STATE and SYS.PIN_CLAIMS
// (firmware pin_availability_query_spec.md, section 8). The board owns every
// pin rule; these types only decode what it reports and name who holds a pin.

/// <summary>Wire-stable pin function IDs (spec 4.1). 2 is retired (the removed
/// PDM output) and never reused.</summary>
public enum PinFunction : byte
{
    /// <summary>Index: output slot.</summary>
    Output = 1,
    /// <summary>Index 0: master or unified pair, 1: slave pair. Role 1 is LRCLK.</summary>
    I2sClock = 3,
    Mck = 4,
    AdatTx = 5,
    AdatRx = 6,
    /// <summary>Index: S/PDIF input.</summary>
    SpdifRx = 7,
    /// <summary>Index: stereo pair.</summary>
    I2sRx = 8,
    DacMute = 9,
    /// <summary>Role 0 TX, 1 RX.</summary>
    UartCtrl = 10,
    /// <summary>Role 0 SDA, 1 SCL.</summary>
    I2cCtrl = 11,
    /// <summary>Index: binding slot.</summary>
    ControlSurface = 12,
    /// <summary>Index: output slot. Role 0 left, 1 right (one PWM slice).</summary>
    PwmOut = 13,
    /// <summary>The wireless module of a Pico 2 W (GPIO 23, 24, 25 and 29). Role: the order in that list.</summary>
    Radio = 14,
}

/// <summary>What a claimed GPIO is doing. The Pin Overview colours and orders by
/// this.</summary>
public enum PinCategory
{
    /// <summary>An audio output: I2S/S/PDIF data, ADAT out, PWM.</summary>
    Output,
    /// <summary>BCK, LRCLK, MCK: timing rather than audio.</summary>
    Clock,
    /// <summary>An audio input: S/PDIF RX, I2S RX, ADAT in.</summary>
    Input,
    /// <summary>Something driving the device: control surfaces, UART, I2C.</summary>
    Control,
    /// <summary>Everything else, e.g. the DAC mute line.</summary>
    Utility,
}

public static class PinFunctions
{
    public static readonly PinFunction[] All = Enum.GetValues<PinFunction>();

    public static PinCategory Category(this PinFunction function) => function switch
    {
        PinFunction.Output or PinFunction.PwmOut or PinFunction.AdatTx => PinCategory.Output,
        PinFunction.I2sClock or PinFunction.Mck => PinCategory.Clock,
        PinFunction.AdatRx or PinFunction.SpdifRx or PinFunction.I2sRx => PinCategory.Input,
        PinFunction.UartCtrl or PinFunction.I2cCtrl or PinFunction.ControlSurface => PinCategory.Control,
        _ => PinCategory.Utility,
    };

    /// <summary>The plural title "Pins changed on load" lists.</summary>
    public static string Title(this PinFunction function) => function switch
    {
        PinFunction.Output => "outputs",
        PinFunction.PwmOut => "PWM outputs",
        PinFunction.I2sClock => "I2S clocks",
        PinFunction.Mck => "MCK",
        PinFunction.AdatTx => "ADAT output",
        PinFunction.AdatRx => "ADAT input",
        PinFunction.SpdifRx => "S/PDIF inputs",
        PinFunction.I2sRx => "I2S inputs",
        PinFunction.DacMute => "DAC mute",
        PinFunction.Radio => "the wireless radio",
        PinFunction.UartCtrl => "UART control",
        PinFunction.I2cCtrl => "I2C control",
        PinFunction.ControlSurface => "control surfaces",
        _ => $"function {(byte)function}",
    };
}

/// <summary>Flag bits of an availability reply header (spec 8.2).</summary>
[Flags]
public enum PinAvailFlags : byte
{
    None = 0,
    /// <summary>The function is in use, live or pending. For a CS reply: the
    /// slot's binding is active.</summary>
    InUse = 0x01,
    /// <summary>Role 0 implies a second pin at +1 (the I2S clock pair: LRCLK = BCK + 1).</summary>
    PairPlusOne = 0x02,
    /// <summary>No pin assigned. For a CS reply: the slot's current type is not
    /// the type asked about.</summary>
    Unassigned = 0x04,
    /// <summary>The current pins are all free: a start would not be refused on pins.</summary>
    StartOk = 0x08,
}

/// <summary>One role's masks: <see cref="Valid"/> the GPIOs the function could
/// ever use, <see cref="Free"/> the subset no other function claims now.</summary>
public readonly record struct PinMaskPair(ulong Valid, ulong Free);

/// <summary>One availability reply. <see cref="Status"/> is a VC_ERR code (0x18
/// STATE: refused whatever pin; 0x17 BUSY: retry), or a CS_STATUS code for
/// Control Surfaces.</summary>
public sealed record PinAvailability(byte Status, PinAvailFlags Flags, uint Generation,
    IReadOnlyList<IReadOnlyList<PinMaskPair>> Masks, ulong Shareable = 0)
{
    public const int HeaderSize = 8;
    /// <summary>CS.BINDING_PIN_AVAIL is always this long: four mask pairs laid
    /// out for G = 2, R = 2, then the button-shareable mask.</summary>
    public const int CsReplySize = 80;
    /// <summary>Large enough for any reply (XPORT 72, CS 80).</summary>
    public const int MaxReplySize = 80;

    /// <summary>VC_ERR_STATE: the SET would be refused whatever pin is sent.</summary>
    public const byte StatusState = 0x18;
    /// <summary>VC_ERR_BUSY: the answer could not be computed now.</summary>
    public const byte StatusBusy = 0x17;

    public int GroupCount => Masks.Count;
    public int RoleCount => Masks.Count > 0 ? Masks[0].Count : 0;
    public bool InUse => Flags.HasFlag(PinAvailFlags.InUse);
    public bool StartOk => Flags.HasFlag(PinAvailFlags.StartOk);

    /// <summary>A non-CS reply; its length is checked against the header's own
    /// group and role counts. Null when malformed.</summary>
    public static PinAvailability? Decode(ReadOnlySpan<byte> data) => Decode(data, cs: false);

    /// <summary>A CS.BINDING_PIN_AVAIL reply. Null when malformed.</summary>
    public static PinAvailability? DecodeCs(ReadOnlySpan<byte> data) => Decode(data, cs: true);

    private static PinAvailability? Decode(ReadOnlySpan<byte> d, bool cs)
    {
        if (d.Length < HeaderSize) return null;
        int groups = d[2], roles = d[3];
        if (groups is < 1 or > 2 || roles > 2) return null;
        if (cs) { if (d.Length < CsReplySize) return null; }
        else if (roles < 1 || d.Length < HeaderSize + 16 * groups * roles) return null;
        // The CS layout always reserves two roles per group.
        int stride = cs ? 2 : roles;
        var masks = new List<IReadOnlyList<PinMaskPair>>(groups);
        for (int g = 0; g < groups; g++)
        {
            var row = new PinMaskPair[roles];
            for (int r = 0; r < roles; r++)
            {
                int o = HeaderSize + 16 * (g * stride + r);
                row[r] = new PinMaskPair(BinaryPrimitives.ReadUInt64LittleEndian(d[o..]),
                                         BinaryPrimitives.ReadUInt64LittleEndian(d[(o + 8)..]));
            }
            masks.Add(row);
        }
        return new PinAvailability(d[0], (PinAvailFlags)d[1], BinaryPrimitives.ReadUInt32LittleEndian(d[4..]), masks,
            cs ? BinaryPrimitives.ReadUInt64LittleEndian(d[72..]) : 0);
    }

    private static bool Has(ulong mask, int pin) => pin is >= 0 and < 64 && (mask & (1UL << pin)) != 0;

    private ulong Union(int role, bool free)
    {
        ulong m = 0;
        foreach (var row in Masks)
            if (role >= 0 && role < row.Count) m |= free ? row[role].Free : row[role].Valid;
        return m;
    }

    public bool IsValid(int pin, int role = 0) => Has(Union(role, free: false), pin);
    public bool IsFree(int pin, int role = 0) => Has(Union(role, free: true), pin);
    public bool IsShareable(int pin) => Has(Shareable, pin);

    /// <summary>The group whose <paramref name="role"/> mask holds the pin as
    /// valid, or null.</summary>
    public int? GroupOf(int pin, int role)
    {
        for (int g = 0; g < Masks.Count; g++)
            if (role < Masks[g].Count && Has(Masks[g][role].Valid, pin)) return g;
        return null;
    }

    /// <summary>Valid pins for a role, in pin order, across groups (or in one group).</summary>
    public IReadOnlyList<byte> ValidPins(int role = 0, int? group = null) =>
        PinMasks.Pins(group is int g && g < Masks.Count && role < Masks[g].Count ? Masks[g][role].Valid : Union(role, free: false));

    /// <summary>Free pins for a role, in pin order, across groups (or in one group).</summary>
    public IReadOnlyList<byte> FreePins(int role = 0, int? group = null) =>
        PinMasks.Pins(group is int g && g < Masks.Count && role < Masks[g].Count ? Masks[g][role].Free : Union(role, free: true));

    /// <summary>Whether <paramref name="a"/> (role 0) and <paramref name="b"/>
    /// (role 1) are both valid in one group.</summary>
    public bool PairValid(int a, int b)
    {
        foreach (var row in Masks)
            if (row.Count >= 2 && Has(row[0].Valid, a) && Has(row[1].Valid, b)) return true;
        return false;
    }
}

public static class PinMasks
{
    /// <summary>The GPIOs set in a mask, in pin order.</summary>
    public static IReadOnlyList<byte> Pins(ulong mask)
    {
        var pins = new List<byte>(BitOperations.PopCount(mask));
        for (int i = 0; i < 64; i++)
            if ((mask & (1UL << i)) != 0) pins.Add((byte)i);
        return pins;
    }
}

/// <summary>SYS.PIN_STATE (24 bytes, spec 8.3).</summary>
public sealed record PinStateReply(uint Generation, byte GpioCount, byte ClaimCount, ushort Substituted, ulong GpioMask)
{
    public const int Size = 24;

    public static PinStateReply? Decode(ReadOnlySpan<byte> d) =>
        d.Length < Size ? null
        : new PinStateReply(BinaryPrimitives.ReadUInt32LittleEndian(d), d[4], d[5],
            BinaryPrimitives.ReadUInt16LittleEndian(d[6..]), BinaryPrimitives.ReadUInt64LittleEndian(d[8..]));

    /// <summary>The functions the last restore moved off their stored pins or
    /// switched off (bit n for function n).</summary>
    public IReadOnlyList<PinFunction> SubstitutedFunctions =>
        PinFunctions.All.Where(f => (Substituted & (1 << (byte)f)) != 0).ToArray();

    public IReadOnlyList<byte> Gpios => PinMasks.Pins(GpioMask);
}

/// <summary>One entry of SYS.PIN_CLAIMS (spec 8.4). For display only: which pins
/// a function may take always comes from its availability reply.</summary>
public readonly record struct PinClaim(byte Gpio, byte FunctionId, byte Index, bool Active, byte Role, byte CsType)
{
    /// <summary>Null for an ID this build doesn't know (it still lists).</summary>
    public PinFunction? Function => Enum.IsDefined((PinFunction)FunctionId) ? (PinFunction)FunctionId : null;

    /// <summary>Whether this claim belongs to <paramref name="function"/> at
    /// <paramref name="index"/>. A slot's data pin and its PWM pair are one
    /// owner, as the board judges them.</summary>
    public bool IsOwnedBy(PinFunction function, int index)
    {
        if (Index != index) return false;
        static bool Slot(byte f) => f is (byte)PinFunction.Output or (byte)PinFunction.PwmOut;
        return Slot((byte)function) ? Slot(FunctionId) : FunctionId == (byte)function;
    }
}

public sealed record PinClaimsReply(uint Generation, IReadOnlyList<PinClaim> Claims)
{
    /// <summary>VC_REPLY_MAX; the reply is shorter when there are fewer claims.</summary>
    public const int RequestSize = 256;

    public static PinClaimsReply? Decode(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8) return null;
        int n = d[4];
        if (d.Length < 8 + 4 * n) return null;
        var claims = new PinClaim[n];
        for (int i = 0; i < n; i++)
        {
            int o = 8 + 4 * i;
            byte meta = d[o + 3];
            claims[i] = new PinClaim(d[o], d[o + 1], d[o + 2], (meta & 3) == 0, (byte)((meta >> 2) & 3), (byte)(meta >> 4));
        }
        return new PinClaimsReply(BinaryPrimitives.ReadUInt32LittleEndian(d), claims);
    }
}

/// <summary>Board facts the owner names depend on.</summary>
/// <param name="ControlNames">The user's names for the controls, by slot; empty for none.</param>
public readonly record struct PinNaming(int SpdifInputs = 1, int I2sMaxPairs = 1, IReadOnlyList<string>? ControlNames = null);

/// <summary>How a picker treats pins another function holds.</summary>
public enum PinPickerMode
{
    /// <summary>The function is in use (or will be once applied): held pins are
    /// listed disabled.</summary>
    Claim,
    /// <summary>The function is off: any valid pin can be stored, held ones are marked.</summary>
    Store,
}

/// <summary>One row of a pin picker. <see cref="Note"/> names who holds the pin
/// or why it is unavailable; null for a free pin.</summary>
public readonly record struct PinChoice(byte Pin, bool Enabled, string? Note);

/// <summary>Owner names and picker rows over the board's claim list.</summary>
public static class PinOwners
{
    /// <summary>The name pickers and messages use for a claim's owner.</summary>
    public static string Name(PinClaim claim, PinNaming naming)
    {
        int i = claim.Index;
        return claim.Function switch
        {
            PinFunction.Output => $"Output {i + 1}",
            PinFunction.PwmOut => claim.Role == 1 ? $"Output {i + 1} PWM R" : $"Output {i + 1} PWM L",
            PinFunction.I2sClock => (i == 0, claim.Role == 1) switch
            {
                (true, false) => "I2S BCK",
                (true, true) => "I2S LRCLK",
                (false, false) => "I2S Slave BCK",
                (false, true) => "I2S Slave LRCLK",
            },
            PinFunction.Mck => "I2S MCK",
            PinFunction.AdatTx => "ADAT Output",
            PinFunction.AdatRx => "ADAT Input",
            PinFunction.SpdifRx => naming.SpdifInputs > 1 ? $"S/PDIF {i + 1} RX" : "S/PDIF RX",
            PinFunction.I2sRx => naming.I2sMaxPairs > 1 ? $"I2S RX {i + 1}" : "I2S RX",
            PinFunction.DacMute => "DAC Mute",
            PinFunction.Radio => "Wireless Radio",
            PinFunction.UartCtrl => claim.Role == 1 ? "UART RX" : "UART TX",
            PinFunction.I2cCtrl => claim.Role == 1 ? "I2C SCL" : "I2C SDA",
            PinFunction.ControlSurface when i < naming.ControlNames?.Count && !string.IsNullOrWhiteSpace(naming.ControlNames[i]) =>
                naming.ControlNames[i].Trim(),
            PinFunction.ControlSurface => $"Control Surface {i + 1}",
            _ => $"Function {claim.FunctionId}",
        };
    }

    /// <summary>Active owners of <paramref name="pin"/>, other than
    /// <paramref name="function"/> at <paramref name="index"/>, joined for
    /// display; null when no other function holds it.</summary>
    public static string? Owner(IReadOnlyList<PinClaim> claims, int pin, PinNaming naming,
        PinFunction? function = null, int index = 0)
    {
        var names = new List<string>();
        foreach (var c in claims)
        {
            if (c.Gpio != pin || !c.Active) continue;
            if (function is { } f && c.IsOwnedBy(f, index)) continue;
            var name = Name(c, naming);
            if (!names.Contains(name)) names.Add(name);
        }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>Why a pin is outside a function's free mask, never empty: its own
    /// owners, then those of pin + 1 for a function whose role 0 implies a
    /// second pin, then a reason for blocks that hold no pin.</summary>
    public static string BlockReason(IReadOnlyList<PinClaim> claims, int pin, PinAvailability avail,
        PinFunction function, int index, PinNaming naming)
    {
        if (Owner(claims, pin, naming, function, index) is { } owner) return owner;
        if (avail.Flags.HasFlag(PinAvailFlags.PairPlusOne) && pin < 63
            && Owner(claims, pin + 1, naming, function, index) is { } next)
            return $"GPIO {pin + 1}: {next}";
        return function switch
        {
            PinFunction.I2cCtrl => "I2C bus in use",
            PinFunction.ControlSurface => "in use",
            _ => "unavailable",
        };
    }

    /// <summary>
    /// Rows for a pin picker. <paramref name="role"/> and <paramref name="group"/>
    /// pick the mask of a multi-pin function (group null: every group).
    /// <paramref name="extraFree"/> adds pins the caller may also take (a CS
    /// button's shareable pins). The current pin is always listed: with no
    /// reply as the only row, outside the valid mask as "not valid here".
    /// </summary>
    public static IReadOnlyList<PinChoice> Choices(PinAvailability? avail, IReadOnlyList<PinClaim> claims,
        PinPickerMode mode, PinFunction function, int index, int? current, PinNaming naming,
        int role = 0, int? group = null, ulong extraFree = 0)
    {
        bool hasCurrent = current is >= 0 and < 0xFF;
        if (avail == null)
            return hasCurrent ? new[] { new PinChoice((byte)current!.Value, true, null) } : Array.Empty<PinChoice>();
        var rows = new List<PinChoice>();
        foreach (var pin in avail.ValidPins(role, group))
        {
            bool free = avail.IsFree(pin, role) || (extraFree & (1UL << pin)) != 0;
            if (free) { rows.Add(new PinChoice(pin, true, null)); continue; }
            var reason = BlockReason(claims, pin, avail, function, index, naming);
            rows.Add(mode == PinPickerMode.Claim
                ? new PinChoice(pin, pin == current, reason)
                : new PinChoice(pin, true, "held by " + reason));
        }
        if (hasCurrent && rows.All(r => r.Pin != current))
        {
            rows.Add(new PinChoice((byte)current!.Value, true, "not valid here"));
            rows.Sort((a, b) => a.Pin.CompareTo(b.Pin));
        }
        return rows;
    }

    /// <summary>"GPIO n is held by X; GPIO m is held by Y" for a start refused
    /// with VC_ERR_PIN_IN_USE, from a fresh claim list; null when none of
    /// <paramref name="pins"/> is held by another function.</summary>
    public static string? DescribeConflict(IReadOnlyList<PinClaim> claims, IEnumerable<int> pins, PinNaming naming,
        PinFunction? function = null, int index = 0)
    {
        var parts = new List<string>();
        foreach (var pin in pins)
            if (Owner(claims, pin, naming, function, index) is { } owner)
                parts.Add($"GPIO {pin} is held by {owner}");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}
