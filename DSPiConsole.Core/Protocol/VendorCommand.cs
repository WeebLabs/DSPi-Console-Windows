using System.Collections.Frozen;

namespace DSPiConsole.Core.Protocol;

/// <summary>
/// One paged vendor command, addressed by its 16-bit ID <c>(page &lt;&lt; 8) | command</c>.
/// On USB the page travels in the high byte of wIndex and the command number in bRequest.
/// </summary>
public readonly record struct VendorCommand(ushort Id)
{
    public byte Page => (byte)(Id >> 8);
    public byte Number => (byte)(Id & 0xFF);
    public ushort UsbIndex => (ushort)((Page << 8) | 2);

    public override string ToString() =>
        VendorCommandRegistry.Info(this)?.QualifiedName ?? $"0x{Id:X4}";
}

/// <summary>What <c>wValue</c> addresses for a command. <see cref="None"/> commands require wValue 0.</summary>
public enum VendorAddressKind
{
    None,
    Channel,
    Input,
    Output,
    OutputAll,
    Slot,
    PinOutput,
    Preset,
    ChannelBand,
    InputOutput,
    Source,
    SpdifRx,
    I2sPair,
    Role,
    CsSlot,
    /// <summary><c>(type &lt;&lt; 8) | slot</c>: one Control Surfaces binding slot asked about one type.</summary>
    CsSlotType,
    CsSub,
    CsGroup,
    CsMacro,
    CsMacroStep,
    CsPage,
    CsNoun,
    Page,
    PageCommand,
    Offset,
    Index,
}

public static class VendorAddressKindExtensions
{
    private static readonly (VendorAddressKind Kind, string Wire)[] Map =
    [
        (VendorAddressKind.None, "NONE"),
        (VendorAddressKind.Channel, "CHANNEL"),
        (VendorAddressKind.Input, "INPUT"),
        (VendorAddressKind.Output, "OUTPUT"),
        (VendorAddressKind.OutputAll, "OUTPUT_ALL"),
        (VendorAddressKind.Slot, "SLOT"),
        (VendorAddressKind.PinOutput, "PIN_OUTPUT"),
        (VendorAddressKind.Preset, "PRESET"),
        (VendorAddressKind.ChannelBand, "CH_BAND"),
        (VendorAddressKind.InputOutput, "IN_OUT"),
        (VendorAddressKind.Source, "SOURCE"),
        (VendorAddressKind.SpdifRx, "SPDIF_RX"),
        (VendorAddressKind.I2sPair, "I2S_PAIR"),
        (VendorAddressKind.Role, "ROLE"),
        (VendorAddressKind.CsSlot, "CS_SLOT"),
        (VendorAddressKind.CsSlotType, "CS_SLOT_TYPE"),
        (VendorAddressKind.CsSub, "CS_SUB"),
        (VendorAddressKind.CsGroup, "CS_GROUP"),
        (VendorAddressKind.CsMacro, "CS_MACRO"),
        (VendorAddressKind.CsMacroStep, "CS_MACRO_STEP"),
        (VendorAddressKind.CsPage, "CS_PAGE"),
        (VendorAddressKind.CsNoun, "CS_NOUN"),
        (VendorAddressKind.Page, "PAGE"),
        (VendorAddressKind.PageCommand, "PAGE_CMD"),
        (VendorAddressKind.Offset, "OFFSET"),
        (VendorAddressKind.Index, "INDEX"),
    ];

    private static readonly FrozenDictionary<VendorAddressKind, string> ToWire =
        Map.ToFrozenDictionary(x => x.Kind, x => x.Wire);

    private static readonly FrozenDictionary<string, VendorAddressKind> FromWire =
        Map.ToFrozenDictionary(x => x.Wire, x => x.Kind, StringComparer.Ordinal);

    public static string ToWireName(this VendorAddressKind kind) =>
        ToWire.TryGetValue(kind, out var wire)
            ? wire
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown VendorAddressKind.");

    public static bool TryParseWireName(string wireName, out VendorAddressKind kind) =>
        FromWire.TryGetValue(wireName, out kind);
}

/// <summary>
/// Registry flags. <see cref="Deferred"/> means an ACK only says "queued":
/// the main loop applies the write a moment later, so confirm by reading it back.
/// </summary>
[Flags]
public enum VendorCommandFlags : byte
{
    None       = 0,
    UsbOnly    = 1 << 0,
    SetUsbOnly = 1 << 1,
    Bulk       = 1 << 2,
    Deferred   = 1 << 3,
    Flash      = 1 << 4,
    Restart    = 1 << 5,
    Keepalive  = 1 << 6,
}

public static class VendorCommandFlagsExtensions
{
    public static readonly IReadOnlyList<(string WireName, VendorCommandFlags Flag)> RegistryNames =
    [
        ("USB_ONLY", VendorCommandFlags.UsbOnly),
        ("SET_USB_ONLY", VendorCommandFlags.SetUsbOnly),
        ("BULK", VendorCommandFlags.Bulk),
        ("DEFERRED", VendorCommandFlags.Deferred),
        ("FLASH", VendorCommandFlags.Flash),
        ("RESTART", VendorCommandFlags.Restart),
        ("KEEPALIVE", VendorCommandFlags.Keepalive),
    ];

    private static readonly FrozenDictionary<string, VendorCommandFlags> FromWire =
        RegistryNames.ToFrozenDictionary(x => x.WireName, x => x.Flag, StringComparer.Ordinal);

    public static bool TryParseWireName(string wireName, out VendorCommandFlags flag) =>
        FromWire.TryGetValue(wireName, out flag);
}

public enum VendorReplyLengthKind
{
    None,
    Fixed,
    Variable,
}

/// <summary>Length of a command's GET reply.</summary>
public readonly record struct VendorReplyLength(VendorReplyLengthKind Kind, int Length = 0)
{
    public static VendorReplyLength None => new(VendorReplyLengthKind.None);
    public static VendorReplyLength Fixed(int length) => new(VendorReplyLengthKind.Fixed, length);
    public static VendorReplyLength Variable => new(VendorReplyLengthKind.Variable);
}

/// <summary>Everything the registry says about one command.</summary>
public sealed record VendorCommandInfo(
    VendorCommand Command,
    string PageName,
    string Name,
    bool HasGet,
    bool HasSet,
    VendorAddressKind Address,
    VendorReplyLength GetLength,
    int SetMin,
    int SetMax,
    VendorCommandFlags Flags,
    string? Build)
{
    public string QualifiedName => $"{PageName}.{Name}";
}

/// <summary>One page of the registry.</summary>
public sealed record VendorPageInfo(byte Number, string Name, int Revision);

public static partial class VendorCommandRegistry
{
    private static class Lookup
    {
        internal static readonly FrozenDictionary<ushort, VendorCommandInfo> ById =
            All.ToFrozenDictionary(c => c.Command.Id);
    }

    public static VendorCommandInfo? Info(VendorCommand command) =>
        Lookup.ById.GetValueOrDefault(command.Id);
}
