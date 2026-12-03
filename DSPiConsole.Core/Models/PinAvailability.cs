using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace DSPiConsole.Core.Models;

/// <summary>
/// Role a GPIO serves in Pin Overview and conflict grouping.
/// </summary>
public enum PinRole
{
    Output,   // audio output: I2S/SPDIF data, PDM, ADAT out
    Clock,    // BCK, LRCLK, MCK
    Input,    // audio input: S/PDIF RX, I2S RX, ADAT in
    Control,  // control interfaces & control surfaces: UART, I2C, buttons/encoders
    Utility,  // DAC mute and other board utility signals
}

/// <summary>
/// Wire-stable pin function IDs (<c>vendor/vc_pins.h</c>).
/// </summary>
public enum PinFunction : byte
{
    Output = 1,         // index = output slot (or PDM index)
    Pdm = 2,
    I2sClock = 3,       // index 0 = master/unified pair, 1 = slave pair; role 1 = LRCLK
    Mck = 4,
    AdatTx = 5,
    AdatRx = 6,
    SpdifRx = 7,        // index = S/PDIF input
    I2sRx = 8,          // index = stereo pair
    DacMute = 9,
    UartCtrl = 10,      // role 0 = TX, 1 = RX
    I2cCtrl = 11,       // role 0 = SDA, 1 = SCL
    ControlSurface = 12 // index = binding slot
}

public static class PinFunctionExtensions
{
    /// <summary>Overview role bucket for a <see cref="PinFunction"/>.</summary>
    public static PinRole Role(this PinFunction fn) => fn switch
    {
        PinFunction.Output or PinFunction.Pdm or PinFunction.AdatTx => PinRole.Output,
        PinFunction.I2sClock or PinFunction.Mck => PinRole.Clock,
        PinFunction.AdatRx or PinFunction.SpdifRx or PinFunction.I2sRx => PinRole.Input,
        PinFunction.UartCtrl or PinFunction.I2cCtrl or PinFunction.ControlSurface => PinRole.Control,
        _ => PinRole.Utility,
    };
}

/// <summary>
/// Flag bits in a pin availability reply header.
/// </summary>
[Flags]
public enum PinAvailFlags : byte
{
    None = 0,
    /// <summary>Function is currently in use, live or pending. For CS: slot binding is active.</summary>
    InUse = 0x01,
    /// <summary>Role 0 implies a second pin at +1 (I2S clock pair: LRCLK = BCK + 1).</summary>
    PairPlusOne = 0x02,
    /// <summary>No pin assigned. For CS: slot's current type is not the type queried.</summary>
    Unassigned = 0x04,
    /// <summary>Current pins are all free, so a start would not be refused on pins.</summary>
    StartOk = 0x08,
}

/// <summary>
/// Bitmasks of valid and currently free GPIOs for one (group, role) slot.
/// </summary>
public readonly record struct PinMaskPair(ulong Valid, ulong Free);

/// <summary>
/// Decoded reply of a <c>*_PIN_AVAIL</c> or <c>CS.BINDING_PIN_AVAIL</c> query.
/// </summary>
public sealed class PinAvailability
{
    public const int HeaderSize = 8;
    public const int CsReplySize = 80;
    public const int MaxReplySize = 80;

    public const byte VcErrBusyStatus = 0x17;
    public const byte VcErrStateStatus = 0x18;

    public byte Status { get; }
    public PinAvailFlags Flags { get; }
    public uint Generation { get; }
    public IReadOnlyList<IReadOnlyList<PinMaskPair>> Masks { get; }
    /// <summary>Pins held only by other button bindings (Control Surfaces only).</summary>
    public ulong Shareable { get; }

    public int GroupCount => Masks.Count;
    public int RoleCount => Masks.Count > 0 ? Masks[0].Count : 0;

    public PinAvailability(
        byte status,
        PinAvailFlags flags,
        uint generation,
        IReadOnlyList<IReadOnlyList<PinMaskPair>> masks,
        ulong shareable = 0)
    {
        Status = status;
        Flags = flags;
        Generation = generation;
        Masks = masks;
        Shareable = shareable;
    }

    public static PinAvailability? Decode(ReadOnlySpan<byte> data) => Decode(data, csLayout: false);

    public static PinAvailability? DecodeCs(ReadOnlySpan<byte> data) => Decode(data, csLayout: true);

    private static PinAvailability? Decode(ReadOnlySpan<byte> data, bool csLayout)
    {
        if (data.Length < HeaderSize) return null;
        int groups = data[2];
        int roles = data[3];
        if (groups < 1 || groups > 2 || roles > 2) return null;
        if (csLayout)
        {
            if (data.Length < CsReplySize) return null;
        }
        else
        {
            if (roles < 1 || data.Length < HeaderSize + 16 * groups * roles) return null;
        }

        int stride = csLayout ? 2 : roles;
        var masks = new PinMaskPair[groups][];
        for (int g = 0; g < groups; g++)
        {
            var row = new PinMaskPair[roles];
            for (int r = 0; r < roles; r++)
            {
                int o = HeaderSize + 16 * (g * stride + r);
                row[r] = new PinMaskPair(
                    BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o, 8)),
                    BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 8, 8)));
            }
            masks[g] = row;
        }

        ulong shareable = csLayout ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(72, 8)) : 0;
        return new PinAvailability(
            data[0],
            (PinAvailFlags)data[1],
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)),
            masks,
            shareable);
    }

    private PinMaskPair? Mask(int group, int role) =>
        group >= 0 && group < Masks.Count && role >= 0 && role < Masks[group].Count
            ? Masks[group][role]
            : null;

    public bool IsValid(byte pin, int role = 0)
    {
        if (pin >= 64) return false;
        ulong bit = 1UL << pin;
        foreach (var row in Masks)
        {
            if (role >= 0 && role < row.Count && (row[role].Valid & bit) != 0) return true;
        }
        return false;
    }

    public bool IsFree(byte pin, int role = 0)
    {
        if (pin >= 64) return false;
        ulong bit = 1UL << pin;
        foreach (var row in Masks)
        {
            if (role >= 0 && role < row.Count && (row[role].Free & bit) != 0) return true;
        }
        return false;
    }

    public bool IsShareable(byte pin) => pin < 64 && (Shareable & (1UL << pin)) != 0;

    public int? GroupOf(byte pin, int role)
    {
        if (pin >= 64) return null;
        ulong bit = 1UL << pin;
        for (int g = 0; g < Masks.Count; g++)
        {
            if (Mask(g, role) is { } m && (m.Valid & bit) != 0) return g;
        }
        return null;
    }

    public IReadOnlyList<byte> ValidPins(int role = 0)
    {
        ulong mask = 0;
        foreach (var row in Masks)
        {
            if (role >= 0 && role < row.Count) mask |= row[role].Valid;
        }
        return PinsInMask(mask);
    }

    public IReadOnlyList<byte> FreePins(int role = 0)
    {
        ulong mask = 0;
        foreach (var row in Masks)
        {
            if (role >= 0 && role < row.Count) mask |= row[role].Free;
        }
        return PinsInMask(mask);
    }

    public IReadOnlyList<byte> FreePins(int role, int group) =>
        PinsInMask(Mask(group, role)?.Free ?? 0);

    public bool PairValid(byte a, byte b)
    {
        if (a >= 64 || b >= 64) return false;
        ulong bitA = 1UL << a;
        ulong bitB = 1UL << b;
        foreach (var row in Masks)
        {
            if (row.Count >= 2 && (row[0].Valid & bitA) != 0 && (row[1].Valid & bitB) != 0) return true;
        }
        return false;
    }

    public static IReadOnlyList<byte> PinsInMask(ulong mask)
    {
        var list = new List<byte>();
        for (int i = 0; i < 64; i++)
        {
            if ((mask & (1UL << i)) != 0) list.Add((byte)i);
        }
        return list;
    }
}

/// <summary>
/// Decoded <c>SYS.PIN_STATE</c> (24-byte reply).
/// </summary>
public sealed record PinStateReply(
    uint Generation,
    byte GpioCount,
    byte ClaimCount,
    ushort Substituted,
    ulong GpioMask)
{
    public const int WireSize = 24;

    public static PinStateReply? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < WireSize) return null;
        return new PinStateReply(
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)),
            data[4],
            data[5],
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)),
            BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(8, 8)));
    }

    public IReadOnlyList<PinFunction> SubstitutedFunctions
    {
        get
        {
            var list = new List<PinFunction>();
            foreach (PinFunction fn in Enum.GetValues<PinFunction>())
            {
                if ((Substituted & (1 << (byte)fn)) != 0) list.Add(fn);
            }
            return list;
        }
    }

    public IReadOnlyList<byte> Gpios => PinAvailability.PinsInMask(GpioMask);
}

/// <summary>
/// One entry of <c>SYS.PIN_CLAIMS</c>. Distinguishes a <b>Held pin</b> (actively claimed by an
/// enabled function) from a <b>Stored pin</b> (remembered by a disabled function without claiming it).
/// </summary>
public readonly record struct PinClaim(
    byte Gpio,
    byte FunctionId,
    byte Index,
    bool IsHeld,
    byte Role,
    byte CsType)
{
    public bool IsStored => !IsHeld;
    public PinFunction? Function => Enum.IsDefined(typeof(PinFunction), FunctionId) ? (PinFunction)FunctionId : null;

    public bool IsOwnedBy(PinFunction function, int index) =>
        FunctionId == (byte)function && Index == index;
}

/// <summary>
/// Decoded <c>SYS.PIN_CLAIMS</c> reply.
/// </summary>
public sealed record PinClaimsReply(uint Generation, IReadOnlyList<PinClaim> Claims)
{
    public const int RequestSize = 256;

    public static PinClaimsReply? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return null;
        int n = data[4];
        if (data.Length < 8 + 4 * n) return null;

        var claims = new PinClaim[n];
        for (int i = 0; i < n; i++)
        {
            int o = 8 + 4 * i;
            byte meta = data[o + 3];
            claims[i] = new PinClaim(
                Gpio: data[o],
                FunctionId: data[o + 1],
                Index: data[o + 2],
                IsHeld: (meta & 3) == 0,
                Role: (byte)((meta >> 2) & 3),
                CsType: (byte)(meta >> 4));
        }

        return new PinClaimsReply(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)), claims);
    }
}
