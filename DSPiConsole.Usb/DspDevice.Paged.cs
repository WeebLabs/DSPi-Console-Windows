using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>
/// The paged vendor protocol of firmware 1.1.7 (client guide sections 2-4): GET and
/// SET by <see cref="VendorCommand"/>, checked locally against the registry and the
/// board's own command list, with the guide's retry rules. Every new call site uses
/// these; the 8-bit opcode helpers above are what P2 of the 1.1.7 port retires.
/// </summary>
public partial class DspDevice
{
    /// <summary>Which protocol the selected board speaks (see <see cref="IDspTransport.Protocol"/>).</summary>
    public VendorProtocolState Protocol => _transport.Protocol;

    private readonly object _commandsLock = new();
    private VendorCommandSet? _commands;
    private ulong _commandsGeneration;

    /// <summary>The commands the connected board implements, once read at connect
    /// (<see cref="LoadCommands"/>); null before that or after the board changed.</summary>
    public VendorCommandSet? Commands
    {
        get
        {
            lock (_commandsLock)
                return _commands != null && _commandsGeneration == _transport.Generation ? _commands : null;
        }
    }

    /// <summary>Retries of a request the board answered VC_ERR_BUSY (two quick
    /// FILTER.BAND writes, a queued Control Surfaces edit, the bulk buffer held).</summary>
    internal int BusyRetries { get; set; } = 3;
    internal TimeSpan BusyRetryDelay { get; set; } = TimeSpan.FromMilliseconds(2);

    /// <summary>Retries of a GET that timed out: a write that saves to flash or
    /// restarts the outputs makes the board miss requests for tens of milliseconds
    /// (guide section 4). Only reads are retried; a timed-out write may have run,
    /// so it is confirmed by reading it back instead.</summary>
    internal int TimeoutRetries { get; set; } = 3;
    internal TimeSpan TimeoutRetryDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Reads SYS.PAGE_LIST and one SYS.PAGE_COMMANDS per page: what this board
    /// implements. Features are gated on it, never on the firmware version.
    /// False when the board is not paged or the list could not be read.
    /// </summary>
    public bool LoadCommands()
    {
        ulong generation = _transport.Generation;
        lock (_commandsLock) _commands = null;
        if (Protocol != VendorProtocolState.Paged) return false;

        if (Get(VC.SYS.PAGE_LIST, 0, 64, out var list) != LinkStatus.Ok) return false;
        var pages = new List<(byte, byte, byte[]?)>();
        foreach (var (page, revision) in VendorCommandSet.ParsePageList(list))
        {
            var status = Get(VC.SYS.PAGE_COMMANDS, page, VendorCommandSet.BitmapLength, out var bitmap);
            pages.Add((page, revision, status == LinkStatus.Ok ? bitmap : null));
        }
        var set = VendorCommandSet.From(pages);
        lock (_commandsLock)
        {
            if (_transport.Generation != generation) return false;   // the board changed meanwhile
            _commands = set;
            _commandsGeneration = generation;
        }
        return true;
    }

    /// <summary>Whether the board has this command in this direction. Before the
    /// board's list is read, the registry's answer.</summary>
    public bool Implements(VendorCommand command, bool get)
    {
        if (Commands is { } set) return set.Implements(command, get);
        var info = VendorCommandRegistry.Info(command);
        return info != null && (get ? info.HasGet : info.HasSet);
    }

    /// <summary>
    /// A paged GET. The reply may be shorter than <paramref name="length"/> for a
    /// variable-length command. Refused locally (nothing sent) when the board is
    /// not paged, the command has no GET, or the board does not implement it.
    /// </summary>
    public LinkStatus Get(VendorCommand command, ushort wValue, int length, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (Precheck(command, get: true, payloadLength: 0) is { } refused) return refused;
        for (int attempt = 0; ; attempt++)
        {
            var status = _transport.ControlIn(command.Number, wValue, command.WIndex(VendorIndex), length, out data);
            if (status == LinkStatus.VcBusy && attempt < BusyRetries) { Pause(BusyRetryDelay); continue; }
            if (status == LinkStatus.Timeout && attempt < TimeoutRetries) { Pause(TimeoutRetryDelay); continue; }
            return status;
        }
    }

    /// <summary>A paged GET of the registry's reply length (256, the protocol's
    /// largest reply, for a variable-length command). Null on any failure or an
    /// empty reply.</summary>
    public byte[]? GetBytes(VendorCommand command, ushort wValue = 0, int? length = null)
    {
        int n = length ?? VendorCommandRegistry.Info(command)?.GetLength.Bytes ?? MaxGetReply;
        return Get(command, wValue, n, out var data) == LinkStatus.Ok && data.Length > 0 ? data : null;
    }

    private const int MaxGetReply = 256;

    /// <summary>
    /// A paged SET; a zero-length payload is an action. The status is the board's
    /// verdict: OK (applied, or queued for a DEFERRED command, so read it back),
    /// a VC_ERR_* refusal, or a link failure. Refused locally (nothing sent) when
    /// the board is not paged, the command has no SET, the payload length is not
    /// one the registry allows, or the board does not implement it.
    /// </summary>
    public LinkStatus Set(VendorCommand command, ushort wValue = 0, ReadOnlySpan<byte> payload = default)
    {
        if (Precheck(command, get: false, payload.Length) is { } refused) return refused;
        for (int attempt = 0; ; attempt++)
        {
            var status = _transport.ControlOut(command.Number, wValue, command.WIndex(VendorIndex), payload);
            if (status == LinkStatus.VcBusy && attempt < BusyRetries) { Pause(BusyRetryDelay); continue; }
            return status;
        }
    }

    private LinkStatus? Precheck(VendorCommand command, bool get, int payloadLength)
    {
        switch (Protocol)
        {
            case VendorProtocolState.Paged: break;
            case VendorProtocolState.Unknown: return LinkStatus.NoDevice;
            default: return LinkStatus.Unsupported;
        }
        if (command.Page == 0) return LinkStatus.VcUnknown;

        if (VendorCommandRegistry.Info(command) is { } info)
        {
            if (get ? !info.HasGet : !info.HasSet) return LinkStatus.VcDirection;
            // A BULK command's SET bounds are its own (the chunked session), not the registry's.
            if (!get && !info.Flags.HasFlag(VendorCommandFlags.Bulk)
                && (payloadLength < info.SetMin || payloadLength > info.SetMax))
                return LinkStatus.VcLength;
        }
        if (Commands is { } set && !set.Implements(command, get)) return LinkStatus.VcUnknown;
        return null;
    }

    private static void Pause(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero) Thread.Sleep(delay);
    }
}
