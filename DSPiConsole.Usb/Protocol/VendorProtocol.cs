using DSPiConsole.Core.Link;

namespace DSPiConsole.Usb.Protocol;

/// <summary>
/// Which vendor protocol the open board speaks, decided by the probe (firmware
/// client guide section 2). Nothing but the probe may reach a board until this is
/// known: firmware 1.1.6 ignores the page byte, so a paged request would run
/// whatever 1.1.6 opcode shares its number (factory reset, preset save, load and
/// delete among them).
/// </summary>
public enum VendorProtocolState
{
    /// <summary>Not probed yet, or the probe has not answered.</summary>
    Unknown,
    /// <summary>Firmware 1.1.6 or older: the probe STALLed and the old
    /// GET_PLATFORM answered. Only that and the old ENTER_BOOTLOADER may be sent.</summary>
    Legacy,
    /// <summary>The paged protocol, at the major this build speaks.</summary>
    Paged,
    /// <summary>A paged board at a different protocol major: this Console is too
    /// old for it, and sends it nothing.</summary>
    Unsupported,
}

/// <summary>The 16-byte SYS.PROTOCOL_INFO reply (commands.md section 6.1).</summary>
public readonly record struct VendorProtocolInfo(byte Major, byte Minor, byte PageCount, byte Flags, ushort MaxSetPayload, ushort MaxGetReply)
{
    public const int Length = 16;

    /// <summary>The reply, when it starts with the "DSPi" magic.</summary>
    public static VendorProtocolInfo? TryParse(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 12 || reply[0] != (byte)'D' || reply[1] != (byte)'S' || reply[2] != (byte)'P' || reply[3] != (byte)'i')
            return null;
        return new VendorProtocolInfo(reply[4], reply[5], reply[6], reply[7],
            BitConverter.ToUInt16(reply[8..10]), BitConverter.ToUInt16(reply[10..12]));
    }

    /// <summary>This build can drive the board.</summary>
    public bool IsSupported => Major == VendorProtocolVersion.Major;
}

/// <summary>
/// The 8-byte SYS.LAST_RESULT record: why the last request on this transport was
/// refused. The record is shared by every USB program on the device, so trust it
/// only when it names the request that was refused (<see cref="Matches"/>).
/// </summary>
public readonly record struct VendorLastResult(ushort CommandId, bool IsGet, byte Code, ushort WValue)
{
    public const int Length = 8;

    public static VendorLastResult? TryParse(ReadOnlySpan<byte> reply) =>
        reply.Length < 6 ? null : new VendorLastResult(BitConverter.ToUInt16(reply[0..2]), reply[2] == 1, reply[3], BitConverter.ToUInt16(reply[4..6]));

    public bool Matches(ushort commandId, bool isGet, ushort wValue) =>
        CommandId == commandId && IsGet == isGet && WValue == wValue;
}

/// <summary>
/// The rules of the probe-then-gate model, kept free of USB so they can be tested:
/// what may reach a board in each <see cref="VendorProtocolState"/>, and how a
/// STALL is explained.
/// </summary>
public static class VendorGate
{
    /// <summary>The 1.1.6 GET_PLATFORM, IN, 7 bytes: a legacy board's version.</summary>
    public const byte LegacyGetPlatform = 0x7F;
    /// <summary>The 1.1.6 ENTER_BOOTLOADER, a write-as-read IN of 1 byte.</summary>
    public const byte LegacyEnterBootloader = 0xF0;
    public const int LegacyPlatformLength = 7;

    /// <summary>The 16-bit command ID a USB request addresses: its page from the
    /// wIndex high byte and its number from bRequest.</summary>
    public static ushort CommandId(byte request, ushort wIndex) => (ushort)((wIndex & 0xFF00) | request);

    /// <summary>
    /// Why a request must not reach the board, or null when it may go. A refusal
    /// here sends nothing:
    /// <list type="bullet">
    /// <item>Unknown: nothing goes until the probe has answered (NO_DEVICE).</item>
    /// <item>Legacy: only the old GET_PLATFORM and ENTER_BOOTLOADER, on page 0 (UNSUPPORTED, as a hub answers for a legacy board, spec 1.3 7.4).</item>
    /// <item>Unsupported: nothing (UNSUPPORTED).</item>
    /// <item>Paged: a page-0 request is refused locally (VC_ERR_UNKNOWN), as the board itself would. Page 0 has no commands.</item>
    /// </list>
    /// </summary>
    public static LinkStatus? Refusal(VendorProtocolState state, bool isGet, byte request, ushort wIndex)
    {
        byte page = (byte)(wIndex >> 8);
        return state switch
        {
            VendorProtocolState.Paged => page == 0 ? LinkStatus.VcUnknown : null,
            VendorProtocolState.Legacy =>
                isGet && page == 0 && request is LegacyGetPlatform or LegacyEnterBootloader ? null : LinkStatus.Unsupported,
            VendorProtocolState.Unsupported => LinkStatus.Unsupported,
            _ => LinkStatus.NoDevice,
        };
    }

    /// <summary>
    /// The status a STALLed request reports: the board's own reason when its
    /// SYS.LAST_RESULT names this request, else ERROR (an unexplained STALL,
    /// spec 1.3 9.1). A code this build doesn't know (a newer firmware's) is
    /// ERROR too, so it can't alias a Link status or reach a client undefined.
    /// </summary>
    public static LinkStatus Explain(VendorLastResult? record, byte request, ushort wIndex, bool isGet, ushort wValue)
    {
        if (record is not { } r || !r.Matches(CommandId(request, wIndex), isGet, wValue))
            return LinkStatus.Error;
        var status = (LinkStatus)r.Code;
        return status.IsDeviceRefusal() ? status : LinkStatus.Error;
    }
}

/// <summary>
/// The commands a board implements, from SYS.PAGE_LIST and one SYS.PAGE_COMMANDS
/// per page (client guide section 2). Features are gated on this, never on the
/// firmware version: RP2040 has no ADAT or upmixer commands, release builds no
/// DIAG page. Whether a radio is fitted is RADIO.PRESENCE, not the page list:
/// a radio build lists the RADIO page on a board without one.
/// </summary>
public sealed class VendorCommandSet
{
    public const int BitmapLength = 64;

    // A listed page whose bitmap could not be read has a null bitmap: its
    // commands are unknown, not absent (see Lookup).
    private readonly Dictionary<byte, (int Revision, byte[]? Bitmap)> _pages;

    private VendorCommandSet(Dictionary<byte, (int, byte[]?)> pages) => _pages = pages;

    /// <summary>The page list reply: <c>{page, revision}</c> pairs.</summary>
    public static IReadOnlyList<(byte Page, byte Revision)> ParsePageList(ReadOnlySpan<byte> reply)
    {
        var pages = new List<(byte, byte)>();
        for (int i = 0; i + 1 < reply.Length; i += 2)
            if (reply[i] != 0) pages.Add((reply[i], reply[i + 1]));
        return pages;
    }

    /// <summary>Builds the set from each page's revision and 64-byte bitmap
    /// (GET bits in bytes 0-31, SET bits in bytes 32-63). A page whose bitmap is
    /// missing or short (the read failed) stays listed with its commands
    /// unknown, so one failed read doesn't switch off a whole page.</summary>
    public static VendorCommandSet From(IEnumerable<(byte Page, byte Revision, byte[]? Bitmap)> pages)
    {
        var map = new Dictionary<byte, (int, byte[]?)>();
        foreach (var (page, revision, bitmap) in pages)
            map[page] = (revision, bitmap is { Length: >= BitmapLength } ? bitmap : null);
        return new VendorCommandSet(map);
    }

    /// <summary>Pages listed whose bitmap could not be read.</summary>
    public IEnumerable<byte> UnreadPages => _pages.Where(p => p.Value.Bitmap == null).Select(p => p.Key);

    public bool HasPage(byte page) => _pages.ContainsKey(page);

    public int? PageRevision(byte page) => _pages.TryGetValue(page, out var p) ? p.Revision : null;

    public IEnumerable<byte> Pages => _pages.Keys;

    /// <summary>Whether the board has the command in this direction: false for
    /// a page it doesn't list, null for a listed page whose bitmap is unread.</summary>
    public bool? Lookup(VendorCommand command, bool get)
    {
        if (!_pages.TryGetValue(command.Page, out var p)) return false;
        if (p.Bitmap == null) return null;
        int n = command.Number;
        int index = (get ? 0 : 32) + (n >> 3);
        return (p.Bitmap[index] & (1 << (n & 7))) != 0;
    }

    /// <summary><see cref="Lookup"/>, with an unread page's commands falling
    /// back to the registry's directions.</summary>
    public bool Implements(VendorCommand command, bool get) =>
        Lookup(command, get) ?? (VendorCommandRegistry.Info(command) is { } info && (get ? info.HasGet : info.HasSet));

    /// <summary>The command has a GET or a SET on this board.</summary>
    public bool Implements(VendorCommand command) => Implements(command, get: true) || Implements(command, get: false);
}
