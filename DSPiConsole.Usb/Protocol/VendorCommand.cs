namespace DSPiConsole.Usb.Protocol;

// Types for the paged vendor protocol of firmware 1.1.7. The command constants
// and the registry table are generated into VendorCommands.g.cs from
// dspi_commands.json by Tools/VendorProtocol (see README.md here).

/// <summary>
/// One paged vendor command, addressed by its 16-bit ID <c>(page &lt;&lt; 8) | command</c>.
/// On USB the page travels in the high byte of wIndex and the command number in
/// bRequest. Keep commands in this type end to end: an 8-bit opcode variable
/// silently drops the page, and a page-0 request is refused by the firmware
/// (and, on a 1.1.6 board, runs whatever old opcode shares the number).
/// </summary>
public readonly record struct VendorCommand(ushort Id)
{
    public byte Page => (byte)(Id >> 8);
    public byte Number => (byte)Id;

    /// <summary>The USB wIndex for this command on the vendor interface.</summary>
    public ushort WIndex(ushort vendorInterface) => (ushort)((Page << 8) | (vendorInterface & 0xFF));

    /// <summary><c>PAGE.NAME</c> when the registry knows the command, else the hex ID.</summary>
    public override string ToString() =>
        VendorCommandRegistry.Info(this)?.QualifiedName ?? $"0x{Id:X4}";
}

/// <summary>What wValue addresses for a command. <see cref="None"/> commands require wValue 0.</summary>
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
    I2SPair,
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

/// <summary>
/// Registry flags, in the firmware's bit order (the same bits SYS.COMMAND_INFO reports).
/// <see cref="Deferred"/> means an ACK only says "queued": the main loop applies the
/// write a moment later, so confirm by reading it back.
/// </summary>
[Flags]
public enum VendorCommandFlags : byte
{
    None = 0,
    UsbOnly = 1 << 0,
    SetUsbOnly = 1 << 1,
    Bulk = 1 << 2,
    Deferred = 1 << 3,
    Flash = 1 << 4,
    Restart = 1 << 5,
    Keepalive = 1 << 6,
    /// <summary>A SET a wireless source may not send (radio builds answer VC_ERR_BLOCKED).</summary>
    WiredOnly = 1 << 7,
}

/// <summary>Length of a command's GET reply.</summary>
public readonly record struct VendorReplyLength
{
    private const int NoneValue = -1;
    private const int VariableValue = -2;
    private readonly int _value;

    private VendorReplyLength(int value) => _value = value;

    /// <summary>The command has no GET.</summary>
    public static VendorReplyLength None => new(NoneValue);
    /// <summary>The length depends on the platform or the request; see the command's spec.</summary>
    public static VendorReplyLength Variable => new(VariableValue);
    /// <summary>The reply is always exactly this many bytes.</summary>
    public static VendorReplyLength Fixed(int bytes) =>
        bytes >= 0 ? new(bytes) : throw new ArgumentOutOfRangeException(nameof(bytes));

    public bool IsNone => _value == NoneValue;
    public bool IsVariable => _value == VariableValue;
    public bool IsFixed => _value >= 0;
    /// <summary>The fixed length, or null when the reply has no fixed length.</summary>
    public int? Bytes => IsFixed ? _value : null;

    public override string ToString() => IsNone ? "none" : IsVariable ? "var" : _value.ToString();
}

/// <summary>Everything the registry says about one command.</summary>
/// <param name="SetMin">Smallest accepted SET payload. 0 for a zero-length SET and for a command with no SET.</param>
/// <param name="Build">
/// Firmware build condition (<c>PICO_RP2350</c>, <c>DSPI_RADIO</c>, ...), or null when every build has
/// the command. Absent commands are refused with VC_ERR_UNKNOWN: discover them with SYS.PAGE_COMMANDS,
/// never by firmware version.
/// </param>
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

/// <summary>Lookup over the generated registry table.</summary>
public static partial class VendorCommandRegistry
{
    // Built on first use: static field initialisers in two parts of a partial class
    // run in an unspecified order, so this must not read All at type load.
    private static Dictionary<ushort, VendorCommandInfo>? _byId;
    private static Dictionary<ushort, VendorCommandInfo> ById => _byId ??= All.ToDictionary(i => i.Command.Id);

    public static VendorCommandInfo? Info(VendorCommand command) =>
        ById.TryGetValue(command.Id, out var info) ? info : null;

    public static VendorCommandInfo? Info(ushort id) =>
        ById.TryGetValue(id, out var info) ? info : null;
}
