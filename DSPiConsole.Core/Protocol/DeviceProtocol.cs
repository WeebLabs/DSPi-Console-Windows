using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Protocol;

/// <summary>Paged vendor protocol major/minor reported by <c>SYS.PROTOCOL_INFO</c>.</summary>
public readonly record struct ProtocolVersion(byte Major, byte Minor);

public enum ProtocolStateKind
{
    Unprobed,
    Legacy,
    Paged,
    Unsupported,
}

/// <summary>What the Console knows about a board's vendor protocol.</summary>
public readonly record struct ProtocolState
{
    public ProtocolStateKind Kind { get; }
    public FirmwareVersion? LegacyFirmware { get; }
    public ProtocolVersion? Version { get; }
    public byte? UnsupportedMajor { get; }

    private ProtocolState(
        ProtocolStateKind kind,
        FirmwareVersion? legacyFirmware,
        ProtocolVersion? version,
        byte? unsupportedMajor)
    {
        Kind = kind;
        LegacyFirmware = legacyFirmware;
        Version = version;
        UnsupportedMajor = unsupportedMajor;
    }

    public static ProtocolState Unprobed => new(ProtocolStateKind.Unprobed, null, null, null);
    public static ProtocolState Legacy(FirmwareVersion firmware) => new(ProtocolStateKind.Legacy, firmware, null, null);
    public static ProtocolState Paged(byte major, byte minor) => new(ProtocolStateKind.Paged, null, new ProtocolVersion(major, minor), null);
    public static ProtocolState Paged(ProtocolVersion version) => new(ProtocolStateKind.Paged, null, version, null);
    public static ProtocolState Unsupported(byte major) => new(ProtocolStateKind.Unsupported, null, null, major);

    public bool IsUnprobed => Kind == ProtocolStateKind.Unprobed;
    public bool IsLegacy => Kind == ProtocolStateKind.Legacy;
    public bool IsPaged => Kind == ProtocolStateKind.Paged;
    public bool IsUnsupported => Kind == ProtocolStateKind.Unsupported;
    public bool IsSettledUnattachable => Kind is ProtocolStateKind.Legacy or ProtocolStateKind.Unsupported;
}

/// <summary>The pre-paged 1.1.6 opcodes a legacy device may still receive.</summary>
public static class LegacyOpcode
{
    public const byte GetPlatform = 0x7F;
    public const byte EnterBootloader = 0xF0;
}

public enum ProtocolProbeOutcomeKind
{
    Paged,
    Unsupported,
    Legacy,
    NotReady,
}

public readonly record struct ProtocolProbeOutcome
{
    public ProtocolProbeOutcomeKind Kind { get; }
    public ProtocolVersion? Version { get; }
    public byte? UnsupportedMajor { get; }
    public byte[]? LegacyPlatformReply { get; }

    private ProtocolProbeOutcome(
        ProtocolProbeOutcomeKind kind,
        ProtocolVersion? version,
        byte? unsupportedMajor,
        byte[]? legacyPlatformReply)
    {
        Kind = kind;
        Version = version;
        UnsupportedMajor = unsupportedMajor;
        LegacyPlatformReply = legacyPlatformReply;
    }

    public static ProtocolProbeOutcome Paged(byte major, byte minor) =>
        new(ProtocolProbeOutcomeKind.Paged, new ProtocolVersion(major, minor), null, null);

    public static ProtocolProbeOutcome Unsupported(byte major) =>
        new(ProtocolProbeOutcomeKind.Unsupported, null, major, null);

    public static ProtocolProbeOutcome Legacy(byte[] platformReply) =>
        new(ProtocolProbeOutcomeKind.Legacy, null, null, platformReply);

    public static ProtocolProbeOutcome NotReady =>
        new(ProtocolProbeOutcomeKind.NotReady, null, null, null);
}

/// <summary>
/// Probes a newly opened connection with <c>SYS.PROTOCOL_INFO</c> and, only on
/// STALL, falls back to <c>0x7F</c> (<c>GET_PLATFORM</c>) to classify the board
/// as a Paged device, Legacy device, Unsupported major, or NotReady.
/// </summary>
public static class ProtocolProbe
{
    private static ReadOnlySpan<byte> Magic => "DSPi"u8;
    public const ushort ReplyLength = 16;

    public static ProtocolProbeOutcome Run(Func<byte, ushort, ushort, (LinkStatus Status, byte[] Data)> get)
    {
        var probe = VC.SYS.PROTOCOL_INFO;
        var (status, data) = get(probe.Number, probe.UsbIndex, ReplyLength);
        if (status == LinkStatus.Ok)
        {
            if (data.Length < 6 || !data.AsSpan(0, 4).SequenceEqual(Magic))
                return ProtocolProbeOutcome.NotReady;
            byte major = data[4];
            byte minor = data[5];
            return major == VendorProtocolVersion.Major
                ? ProtocolProbeOutcome.Paged(major, minor)
                : ProtocolProbeOutcome.Unsupported(major);
        }

        if (status != LinkStatus.Error)
            return ProtocolProbeOutcome.NotReady;

        // Only a STALL reaches the old 1.1.6 GET_PLATFORM opcode; a valid
        // platform reply classifies the board as a Legacy device.
        var (legacyStatus, reply) = get(LegacyOpcode.GetPlatform, 2, 7);
        if (legacyStatus != LinkStatus.Ok || FirmwareVersion.FromPlatformReply(reply) is null)
            return ProtocolProbeOutcome.NotReady;
        return ProtocolProbeOutcome.Legacy(reply);
    }
}

/// <summary>
/// Per-connection Safety gate: blocks any opcode not permitted in the
/// connection's current Unprobed, Legacy device, or Paged device state.
/// </summary>
public static class ProtocolGate
{
    public static bool Admits(byte request, ushort index, bool isGet, ProtocolState state)
    {
        byte page = (byte)(index >> 8);
        var probe = VC.SYS.PROTOCOL_INFO;
        if (isGet && page == probe.Page && request == probe.Number) return true;
        if (page != 0) return state.IsPaged;

        return state.Kind switch
        {
            ProtocolStateKind.Unprobed => isGet && request == LegacyOpcode.GetPlatform,
            ProtocolStateKind.Legacy => isGet && (request == LegacyOpcode.GetPlatform || request == LegacyOpcode.EnterBootloader),
            ProtocolStateKind.Paged or ProtocolStateKind.Unsupported => false,
            _ => false,
        };
    }

    public static LinkStatus Refusal(ProtocolState state) => state.Kind switch
    {
        ProtocolStateKind.Paged => LinkStatus.VcUnknown,
        ProtocolStateKind.Legacy or ProtocolStateKind.Unsupported => LinkStatus.Unsupported,
        ProtocolStateKind.Unprobed => LinkStatus.NoDevice,
        _ => LinkStatus.NoDevice,
    };
}

/// <summary>
/// Which commands the connected board's firmware implements, from
/// <c>SYS.PAGE_COMMANDS</c> (64 bytes per page: GET bitmap, then SET bitmap;
/// command <c>n</c> has bit <c>n &amp; 7</c> of byte <c>n &gt;&gt; 3</c>).
/// </summary>
public sealed class DeviceCommandSet
{
    private readonly Dictionary<byte, byte[]> _bitmaps = new();
    private readonly HashSet<byte> _absentPages = new();

    public void Record(byte page, ReadOnlySpan<byte> bitmap)
    {
        if (bitmap.Length < 64) return;
        _bitmaps[page] = bitmap[..64].ToArray();
    }

    public void RecordAbsent(byte page) => _absentPages.Add(page);

    public bool? Implements(VendorCommand command, bool set = false)
    {
        if (_absentPages.Contains(command.Page)) return false;
        if (!_bitmaps.TryGetValue(command.Page, out var map)) return null;
        int n = command.Number;
        return (map[(set ? 32 : 0) + (n >> 3)] & (1 << (n & 7))) != 0;
    }

    public static DeviceCommandSet Read(Func<ushort, (LinkStatus Status, byte[] Data)> getPageCommands)
    {
        var set = new DeviceCommandSet();
        foreach (var page in VendorCommandRegistry.Pages)
        {
            var (status, data) = getPageCommands(page.Number);
            if (status == LinkStatus.Ok)
                set.Record(page.Number, data);
            else if (status is LinkStatus.VcAddress or LinkStatus.VcUnknown)
                set.RecordAbsent(page.Number);
        }
        return set;
    }
}

/// <summary>
/// <c>SYS.LAST_RESULT</c>, read straight after a STALL to learn why a request
/// was refused. The record is shared by every USB program on the device, so it
/// is trusted only when it names the request just sent.
/// </summary>
public static class VendorLastResult
{
    public const ushort ReplyLength = 8;

    /// <summary>
    /// Decodes a <c>SYS.LAST_RESULT</c> reply into a <c>VC_ERR_*</c>
    /// <see cref="LinkStatus"/>, or <see cref="LinkStatus.Error"/> when the
    /// record is short or describes some other request.
    /// </summary>
    public static LinkStatus Decode(ReadOnlySpan<byte> reply, byte request, ushort index, ushort value, bool isGet)
    {
        if (reply.Length < 6) return LinkStatus.Error;
        ushort id = (ushort)(reply[0] | (reply[1] << 8));
        ushort recordedValue = (ushort)(reply[4] | (reply[5] << 8));
        ushort expectedId = (ushort)((index & 0xFF00) | request);
        byte expectedDir = (byte)(isGet ? 1 : 0);
        var status = (LinkStatus)reply[3];
        if (id != expectedId || reply[2] != expectedDir || recordedValue != value || !status.IsVendorResult())
            return LinkStatus.Error;
        return status;
    }
}
