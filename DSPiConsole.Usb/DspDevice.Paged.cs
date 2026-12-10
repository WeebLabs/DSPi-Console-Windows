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

    /// <summary>Waits before each resend of a command answered with a status that
    /// says it did not run (Link spec 8.1: BUSY, BULK_LOCKED, CRC_ERROR,
    /// RATE_LIMITED, VC_ERR_BUSY), three at most.</summary>
    internal TimeSpan[] RetryDelays { get; set; } =
        { TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(120) };

    /// <summary>The wait before the one retry of a timed-out GET (spec 8.1, D6).
    /// A timed-out SET may have run, so it is not resent; the caller confirms it
    /// by reading it back.</summary>
    internal TimeSpan TimeoutRetryDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// FILTER.BAND and FILTER.BAND_BYPASS share one pending slot on the board, which
    /// applies it in a millisecond or two and refuses a second band meanwhile with
    /// VC_ERR_BUSY (migration guide 13.2.7). Such a write is resent every
    /// <see cref="BandRetryDelay"/> for <see cref="BandBusyBudget"/> (the firmware's
    /// own UART/I2C retry gives up after about 50 ms too), then once more for the
    /// same budget after <see cref="BandBusyBackoff"/>, as a flash write can hold
    /// the slot for tens of milliseconds. Writes are already coalesced and
    /// serialised above this (the view model's live and deferred sends under its
    /// filter write gate), so this is the macOS band writer's retry without its queue.
    /// </summary>
    internal TimeSpan BandRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1.5);
    internal TimeSpan BandBusyBudget { get; set; } = TimeSpan.FromMilliseconds(50);
    internal TimeSpan BandBusyBackoff { get; set; } = TimeSpan.FromMilliseconds(200);

    private static bool IsBandWrite(VendorCommand command) =>
        command == VC.FILTER.BAND || command == VC.FILTER.BAND_BYPASS;

    /// <summary>Band records being resent, by band address. A bypass write to the
    /// same band patches the record's bypass byte, so a record still waiting on a
    /// busy slot cannot land after the bypass with a stale flag (the Mac's
    /// BandWriter.writeBypass).</summary>
    private readonly Dictionary<ushort, byte[]> _pendingBandRecords = new();

    /// <summary>Numbers every SET per (command, wValue), so a resend can tell that
    /// a newer write to the same control has gone out since: the old value must
    /// not land after it (spec 8.1).</summary>
    private readonly Dictionary<(ushort Command, ushort WValue), long> _writeSequence = new();

    private long BeginWrite(VendorCommand command, ushort wValue)
    {
        lock (_writeSequence)
        {
            var key = (command.Id, wValue);
            long next = (_writeSequence.TryGetValue(key, out var n) ? n : 0) + 1;
            _writeSequence[key] = next;
            return next;
        }
    }

    private bool IsLatestWrite(VendorCommand command, ushort wValue, long sequence)
    {
        lock (_writeSequence)
            return _writeSequence.TryGetValue((command.Id, wValue), out var n) && n == sequence;
    }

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

    /// <summary>Whether the board has this command in either direction.</summary>
    public bool Implements(VendorCommand command) => Implements(command, get: true) || Implements(command, get: false);

    /// <summary>
    /// A paged GET. The reply may be shorter than <paramref name="length"/> for a
    /// variable-length command. Refused locally (nothing sent) when the board is
    /// not paged, the command has no GET, or the board does not implement it.
    /// </summary>
    public LinkStatus Get(VendorCommand command, ushort wValue, int length, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (Precheck(command, get: true, payloadLength: 0) is { } refused) return refused;
        var status = _transport.ControlIn(command.Number, wValue, command.WIndex(VendorIndex), length, out data);
        foreach (var delay in RetryDelays)
        {
            if (!status.IsRetryable()) break;
            Pause(delay);
            status = _transport.ControlIn(command.Number, wValue, command.WIndex(VendorIndex), length, out data);
        }
        // A read changes nothing, so one that timed out is tried once more.
        if (status == LinkStatus.Timeout)
        {
            Pause(TimeoutRetryDelay);
            status = _transport.ControlIn(command.Number, wValue, command.WIndex(VendorIndex), length, out data);
        }
        return status;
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
    public LinkStatus Set(VendorCommand command, ushort wValue = 0, ReadOnlySpan<byte> payload = default) =>
        Set(command, wValue, payload, wait: false);

    /// <summary>
    /// <see cref="Set"/> for a caller that acts on the status (a setter that
    /// reports a refusal): over DSPi Link, where an ordinary SET is not waited
    /// for, this one waits for the board's answer. The Mac's setAndWait.
    /// </summary>
    public LinkStatus SetAndWait(VendorCommand command, ushort wValue = 0, ReadOnlySpan<byte> payload = default) =>
        Set(command, wValue, payload, wait: true);

    private LinkStatus Set(VendorCommand command, ushort wValue, ReadOnlySpan<byte> payload, bool wait)
    {
        if (Precheck(command, get: false, payload.Length) is { } refused) return refused;
        long sequence = BeginWrite(command, wValue);
        if (IsBandWrite(command)) return SetBand(command, wValue, payload, sequence, wait);
        var status = Send(command, wValue, payload, wait);
        foreach (var delay in RetryDelays)
        {
            if (!status.IsRetryable()) break;
            Pause(delay);
            // A newer write to this control has gone out: it carries the intent.
            if (!IsLatestWrite(command, wValue, sequence)) return LinkStatus.Ok;
            status = Send(command, wValue, payload, wait);
        }
        return status;
    }

    private LinkStatus Send(VendorCommand command, ushort wValue, ReadOnlySpan<byte> payload, bool wait) => wait
        ? _transport.ControlOutAndWait(command.Number, wValue, command.WIndex(VendorIndex), payload)
        : _transport.ControlOut(command.Number, wValue, command.WIndex(VendorIndex), payload);

    /// <summary>A band write, resent on a retryable status within the band budget
    /// (see <see cref="BandRetryDelay"/>).</summary>
    private LinkStatus SetBand(VendorCommand command, ushort wValue, ReadOnlySpan<byte> payload, long sequence, bool wait)
    {
        bool record = command == VC.FILTER.BAND && payload.Length > 1;
        byte[] data = payload.ToArray();
        lock (_pendingBandRecords)
        {
            if (record) _pendingBandRecords[wValue] = data;
            else if (command == VC.FILTER.BAND_BYPASS && data.Length > 0
                     && _pendingBandRecords.TryGetValue(wValue, out var pending))
                pending[1] = data[0];
        }
        try
        {
            bool backedOff = false;
            var window = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                byte[] send;
                lock (_pendingBandRecords) send = (byte[])data.Clone();
                var status = Send(command, wValue, send, wait);
                if (!status.IsRetryable()) return status;
                if (window.Elapsed >= BandBusyBudget)
                {
                    if (backedOff) return status;
                    backedOff = true;
                    Pause(BandBusyBackoff);
                    window.Restart();
                }
                else Pause(BandRetryDelay);
                if (!IsLatestWrite(command, wValue, sequence)) return LinkStatus.Ok;
            }
        }
        finally
        {
            if (record)
                lock (_pendingBandRecords)
                    if (_pendingBandRecords.TryGetValue(wValue, out var mine) && ReferenceEquals(mine, data))
                        _pendingBandRecords.Remove(wValue);
        }
    }

    /// <summary>Tests: a SET the registry refused for its payload length.</summary>
    internal Action<VendorCommand, int>? LengthRefused { get; set; }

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
            {
                LengthRefused?.Invoke(command, payloadLength);
                return LinkStatus.VcLength;
            }
        }
        if (Commands is { } set && !set.Implements(command, get)) return LinkStatus.VcUnknown;
        return null;
    }

    private static void Pause(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        // Thread.Sleep rounds up to the system tick (often 15 ms), which would
        // turn a band's 1.5 ms retry into ten times that: spin short waits.
        if (delay < TimeSpan.FromMilliseconds(5))
        {
            var until = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            var spin = new SpinWait();
            while (System.Diagnostics.Stopwatch.GetTimestamp() < until) spin.SpinOnce(-1);
            return;
        }
        Thread.Sleep(delay);
    }
}

public partial class DspDevice
{
    /// <summary>
    /// A former write-as-read, now a SET, answered the 1.1.6 way: the status
    /// family's byte (legacy_map.json), so existing messages hold. A transfer
    /// failure, or a refusal the family has no byte for, is <paramref name="failure"/>.
    /// </summary>
    private byte Action(VendorCommand command, ushort wValue, ReadOnlySpan<byte> payload,
        LegacyStatusFamily family, byte failure, IReadOnlyDictionary<LinkStatus, byte>? overrides = null) =>
        LegacyStatus.From(SetAndWait(command, wValue, payload), family, failure, overrides);

    private byte Action(VendorCommand command, ushort wValue, byte value,
        LegacyStatusFamily family, byte failure, IReadOnlyDictionary<LinkStatus, byte>? overrides = null) =>
        Action(command, wValue, new[] { value }, family, failure, overrides);

    // ── Telemetry (SYS and INPUT status structs) ──

    public SystemStatusRecord? GetSystemStatus() =>
        GetBytes(VC.SYS.SYSTEM_STATUS) is { } d ? SystemStatusRecord.TryParse(d) : null;

    public UsbAudioStatusRecord? GetUsbAudioStatus() =>
        GetBytes(VC.SYS.USB_AUDIO_STATUS) is { } d ? UsbAudioStatusRecord.TryParse(d) : null;

    public PipelineStatsRecord? GetPipelineStats() =>
        GetBytes(VC.SYS.PIPELINE_STATS) is { } d ? PipelineStatsRecord.TryParse(d) : null;

    public SpdifTxStatsRecord? GetSpdifTxStats() =>
        GetBytes(VC.SYS.SPDIF_TX_STATS) is { } d ? SpdifTxStatsRecord.TryParse(d) : null;

    public InputStatusRecord? GetInputStatus() =>
        GetBytes(VC.INPUT.STATUS) is { } d ? InputStatusRecord.TryParse(d) : null;
}

public partial class DspDevice
{
    // 1.1.6 addressed these parameters by an index in wValue; 1.1.7 gives
    // each its own command (legacy_map.json, the split adapters).

    private static readonly VendorCommand[] UpmixParamCommands =
    [
        VC.FX.UPMIX_ENABLE, VC.FX.UPMIX_CENTER_MODE, VC.FX.UPMIX_SURROUND_MODE, VC.FX.UPMIX_STRENGTH,
        VC.FX.UPMIX_CENTER_WIDTH, VC.FX.UPMIX_THRESHOLD, VC.FX.UPMIX_ATTACK, VC.FX.UPMIX_RELEASE,
        VC.FX.UPMIX_DET_HPF, VC.FX.UPMIX_SUR_DELAY, VC.FX.UPMIX_SUR_HPF, VC.FX.UPMIX_SUR_LPF,
        VC.FX.UPMIX_DECORR, VC.FX.UPMIX_PRESENCE, VC.FX.UPMIX_SOURCE_A, VC.FX.UPMIX_SOURCE_B,
        VC.FX.UPMIX_ACTIVE_COUNTS, VC.FX.UPMIX_BACK_OFFSET,
    ];

    private static readonly VendorCommand[] TubeParamCommands =
    [
        VC.FX.TUBE_ENABLE, VC.FX.TUBE_OUTPUT_MASK, VC.FX.TUBE_TYPE, VC.FX.TUBE_DRIVE, VC.FX.TUBE_BIAS,
        VC.FX.TUBE_ASYM, VC.FX.TUBE_HARDNESS, VC.FX.TUBE_SAG, VC.FX.TUBE_RECTIFIER, VC.FX.TUBE_XFMR_ENABLE,
        VC.FX.TUBE_XFMR_DAMPING, VC.FX.TUBE_XFMR_RES, VC.FX.TUBE_MIX, VC.FX.TUBE_TRIM,
    ];

    private static readonly VendorCommand[] LimiterParamCommands =
    [
        VC.DYN.LIMITER_ENABLE, VC.DYN.LIMITER_THRESHOLD, VC.DYN.LIMITER_RELEASE, VC.DYN.LIMITER_LINK_GROUP,
    ];

    internal static VendorCommand? UpmixParamCommand(int id) => id >= 0 && id < UpmixParamCommands.Length ? UpmixParamCommands[id] : null;
    internal static VendorCommand? TubeParamCommand(int index) => index >= 0 && index < TubeParamCommands.Length ? TubeParamCommands[index] : null;
    internal static VendorCommand? LimiterParamCommand(int index) => index >= 0 && index < LimiterParamCommands.Length ? LimiterParamCommands[index] : null;
}
