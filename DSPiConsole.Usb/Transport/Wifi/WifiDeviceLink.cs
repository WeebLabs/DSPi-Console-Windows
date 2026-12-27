using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>Why reading a Wi-Fi device's identity failed.</summary>
public enum WifiIdentifyError
{
    /// <summary>A read was not answered OK (see the result's status).</summary>
    NoAnswer,
    /// <summary>SYS.PROTOCOL_INFO did not start "DSPi".</summary>
    NotDspi,
    /// <summary>A vendor protocol major this Console does not drive.</summary>
    UnsupportedProtocol,
    /// <summary>The board at this address is not the one expected.</summary>
    SerialMismatch,
    BadPlatformReply,
}

/// <summary>What a Wi-Fi device says it is.</summary>
/// <param name="PlatformReply">The 7-byte SYS.PLATFORM reply.</param>
/// <param name="BoardName">Null when the firmware stores none; empty when unnamed.</param>
public sealed record WifiIdentity(VendorProtocolInfo Protocol, string Serial, byte[] PlatformReply, string? BoardName);

/// <summary>An identity read: the identity, or why not. <see cref="Protocol"/>
/// is set whenever SYS.PROTOCOL_INFO answered with the magic, an unsupported major included.</summary>
public sealed record WifiIdentifyResult(WifiIdentity? Identity, WifiIdentifyError? Error, LinkStatus Status = LinkStatus.Ok,
    VendorProtocolInfo? Protocol = null);

/// <summary>
/// One device over its control port: vendor requests become datagrams,
/// STORE.ALL_PARAMS moves in ALL_PARAMS_CHUNK pieces (512 bytes, or 256 over
/// Bluetooth), wired-only
/// commands are refused locally with VC_ERR_BLOCKED, display polls are
/// answered from telemetry pushes or sent once on the disposable lane, and a
/// keepalive keeps this PC the device's controller. Port of the macOS
/// Console's WiFiDeviceLink (without the hub's HubDevice role, which waits for
/// the Link spec's Wi-Fi branch).
/// </summary>
public sealed class WifiDeviceLink : IDisposable
{
    public string Serial { get; }
    public UdpControlLink Engine { get; }
    public WifiTelemetry Telemetry { get; }
    public UdpControlTuning Tuning => Engine.Tuning;

    private readonly IWifiClock _clock;
    private readonly object _lock = new();
    private ulong _generation;
    private bool _stopped;
    private bool _started;
    private bool _wants;
    private bool _keepaliveOutstanding;
    private IDisposable? _keepalive;
    private WifiIdentity? _identity;
    private (ulong Generation, VendorCommandSet Set)? _commands;
    /// <summary>The last answer of each display poll (see <see cref="UdpControlTuning.PollFloor"/>).</summary>
    private readonly Dictionary<(VendorCommand, ushort, ushort), (TimeSpan At, byte[] Data)> _recentPolls = new();

    public WifiDeviceLink(string serial, string host, ushort port, byte[]? token, WifiClientIdentity? identity = null,
        UdpControlTuning? tuning = null, WifiSocketFactory? socketFactory = null, IWifiClock? clock = null)
        : this(serial, new UdpControlLink(host, port, token, identity, tuning, socketFactory, clock), clock)
    {
    }

    /// <param name="engine">On the same clock.</param>
    public WifiDeviceLink(string serial, UdpControlLink engine, IWifiClock? clock = null)
    {
        Serial = serial;
        _clock = clock ?? SystemWifiClock.Instance;
        Engine = engine;
        Telemetry = new WifiTelemetry(Engine, () => Generation, _clock);
        Engine.OnNotification = packet =>
        {
            Action<byte[]>? handler;
            lock (_lock) handler = _wants ? NotificationReceived : null;
            handler?.Invoke(packet);
        };
        Engine.OnTelemetry = Telemetry.Receive;
        Engine.OnClaim = Telemetry.Claimed;
    }

    /// <summary>v2 notification packets, while <see cref="WantsNotifications"/>. Any thread.</summary>
    public Action<byte[]>? NotificationReceived { get; set; }

    public string Host => Engine.Host;
    public ushort Port => Engine.Port;
    public ulong Generation { get { lock (_lock) return _generation; } }
    public WifiIdentity? Identity { get { lock (_lock) return _identity; } }
    public bool IsIdentified => Identity != null;
    public WifiLiveness Liveness => Engine.Liveness;
    public WifiAccessProblem? AccessProblem => Engine.AccessProblem;
    public bool IsConnected => IsIdentified && Liveness is WifiLiveness.Online or WifiLiveness.Degraded;

    /// <summary>True sends HELLO now and every <see cref="UdpControlTuning.HelloInterval"/>,
    /// which keeps this PC the holder and its notification peer.</summary>
    public bool WantsNotifications
    {
        get { lock (_lock) return _wants; }
        set
        {
            bool changed;
            lock (_lock)
            {
                changed = _wants != value;
                _wants = value;
            }
            if (!changed) return;
            if (value)
            {
                if (!EnsureEngine()) return;
                SendHello();
            }
            UpdateKeepalive();
        }
    }

    // ── Lifecycle ──

    public void Start()
    {
        lock (_lock) { _stopped = false; _started = true; }
        EnsureEngine(again: true);
        UpdateKeepalive();
    }

    public void Stop() => Release();

    /// <summary>Stops all traffic, saying BYE first when this PC holds control.
    /// The task ends once the BYE has left.</summary>
    public Task Release()
    {
        lock (_lock) { _stopped = true; _started = false; _keepaliveOutstanding = false; }
        UpdateKeepalive();
        Telemetry.Reset();
        return Engine.Stop();
    }

    /// <summary>The next connect takes control from whoever holds it.</summary>
    public void TakeControl() => Engine.TakeControl();

    /// <summary>A person picked the device: clear a displacement so one plain HELLO may go out.</summary>
    public void PrepareToConnect() => Engine.PrepareToConnect();

    /// <summary>A new token (re-adoption); clears a token refusal.</summary>
    public void Reset(byte[]? token)
    {
        lock (_lock) { _identity = null; _generation++; _commands = null; }
        Telemetry.Reset();
        Engine.Reset(token);
    }

    public void Dispose()
    {
        Release();
        Telemetry.Dispose();
    }

    /// <summary>Opens the engine unless stopped; each fresh start is a new generation.</summary>
    private bool EnsureEngine(bool again = false)
    {
        lock (_lock) if (_stopped) return false;
        if (Engine.Start(again))
            lock (_lock) { _generation++; _commands = null; _recentPolls.Clear(); }
        return true;
    }

    private void UpdateKeepalive()
    {
        lock (_lock)
        {
            _keepalive?.Dispose();
            _keepalive = null;
            if (_stopped || !(_started || _wants)) return;
            ScheduleKeepaliveLocked();
        }
    }

    private void ScheduleKeepaliveLocked() =>
        _keepalive = _clock.Schedule(Tuning.HelloInterval, () =>
        {
            lock (_lock)
            {
                if (_keepalive == null || _stopped) return;
                ScheduleKeepaliveLocked();
            }
            KeepaliveTick();
        });

    /// <summary>HELLO doubles as the keepalive while notifications are wanted;
    /// otherwise a cheap GET goes out only after a quiet interval.</summary>
    private void KeepaliveTick()
    {
        if (WantsNotifications)
        {
            // Any answered request keeps the hold, and over Bluetooth each one
            // takes a turn on the air: skip it if the next tick is soon enough.
            if (Tuning.OverBluetooth && Engine.TimeSinceLastReply is { } since
                && since + Tuning.HelloInterval < Tuning.ReclaimAfter) return;
            SendHello();
            return;
        }
        if (Engine.TimeSinceLastReply is { } age && age < Tuning.HelloInterval) return;
        lock (_lock)
        {
            if (_keepaliveOutstanding) return;
            _keepaliveOutstanding = true;
        }
        var probe = VC.SYS.PROTOCOL_INFO;
        Engine.Send(WifiPacketType.Get, probe.Number, 0, WifiWire.WireIndex(probe.WIndex(0)), VendorProtocolInfo.Length,
            completion: _ => { lock (_lock) _keepaliveOutstanding = false; });
    }

    private void SendHello() => Engine.Send(WifiPacketType.Hello);

    /// <summary>Probes now: true when the device answered within <paramref name="timeout"/>.</summary>
    public async Task<bool> ProbeAsync(TimeSpan timeout)
    {
        if (!EnsureEngine()) return false;
        var probe = VC.SYS.PROTOCOL_INFO;
        var task = Engine.SendAsync(WifiPacketType.Get, probe.Number, 0, WifiWire.WireIndex(probe.WIndex(0)), VendorProtocolInfo.Length);
        var done = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        return done == task && task.Result.Reply is { } r && !WifiAccessStatus.IsAccess(r.Status);
    }

    // ── Execute ──

    /// <summary>A display poll: answered from the latest telemetry push when
    /// one covers it, else one datagram on the disposable lane, TIMEOUT when
    /// the reply is late or lost. Anything that is not a plain GET runs reliably.</summary>
    public LinkCmdResponse ExecutePoll(LinkCmdRequest request)
    {
        var command = new VendorCommand(request.CommandId);
        if (request.Direction != LinkDirection.Get || WifiWire.IsRefusedOverWifi(command, isSet: false)
            || command == VC.STORE.ALL_PARAMS || command == VC.STORE.ALL_PARAMS_CHUNK)
            return Execute(request);
        bool stopped;
        lock (_lock) stopped = _stopped;
        if (!stopped && Telemetry.Serve(command, request.WValue, request.WLength) is { } pushed)
            return new LinkCmdResponse(request.Tag, LinkStatus.Ok, pushed);
        var key = (command, request.WValue, request.WLength);
        if (Tuning.PollFloor > TimeSpan.Zero)
            lock (_lock)
                if (!stopped && _recentPolls.TryGetValue(key, out var recent) && _clock.Now - recent.At < Tuning.PollFloor)
                    return new LinkCmdResponse(request.Tag, LinkStatus.Ok, recent.Data);
        var answer = Answer(request, RoundTrip(WifiPacketType.Get, request.BRequest, request.WValue, request.WIndex,
            request.WLength, null, UdpDelivery.Disposable));
        if (Tuning.PollFloor > TimeSpan.Zero && answer.Status == LinkStatus.Ok)
            lock (_lock) _recentPolls[key] = (_clock.Now, answer.Payload);
        return answer;
    }

    /// <summary>One vendor request, blocking. A SET answers an empty payload on
    /// success; a GET the device's bytes.</summary>
    public LinkCmdResponse Execute(LinkCmdRequest request)
    {
        var command = new VendorCommand(request.CommandId);
        bool isSet = request.Direction == LinkDirection.Set;
        if (WifiWire.IsRefusedOverWifi(command, isSet))
            return new LinkCmdResponse(request.Tag, LinkStatus.VcBlocked);
        if (command == VC.STORE.ALL_PARAMS || command == VC.STORE.ALL_PARAMS_CHUNK)
        {
            bool whole = command == VC.STORE.ALL_PARAMS;
            int baseOffset = whole ? 0 : request.WValue;
            var (status, data) = isSet
                ? (BulkSet(baseOffset, request.Payload), Array.Empty<byte>())
                : whole
                    ? ReadAllParamsCore(request.WLength == 0 ? BulkRead.SingleShotLength : request.WLength)
                    : BulkGet(baseOffset, request.WLength == 0 ? Tuning.ChunkSize : request.WLength, restartable: false);
            return new LinkCmdResponse(request.Tag, status, status == LinkStatus.Ok ? data : Array.Empty<byte>());
        }
        return Answer(request, RoundTrip(isSet ? WifiPacketType.Set : WifiPacketType.Get, request.BRequest, request.WValue,
            request.WIndex, request.WLength, isSet ? request.Payload : null));
    }

    /// <summary>The whole WireBulkParams blob in chunks, sized by its
    /// own header; null on failure.</summary>
    public byte[]? ReadAllParams()
    {
        var (status, data) = ReadAllParamsCore(ushort.MaxValue);
        return status == LinkStatus.Ok && BulkRead.IsComplete(data) ? data : null;
    }

    /// <summary>The whole blob written in ALL_PARAMS_CHUNK SETs from offset 0.</summary>
    public LinkStatus WriteAllParams(byte[] blob) => blob.Length == 0 ? LinkStatus.Error : BulkSet(0, blob);

    private static LinkCmdResponse Answer(LinkCmdRequest request, UdpControlResult r)
    {
        if (r.Reply is not { } reply) return new LinkCmdResponse(request.Tag, r.Failure);
        var status = WifiWire.LinkStatusOf(reply.Status);
        bool isSet = request.Direction == LinkDirection.Set;
        return new LinkCmdResponse(request.Tag, status, status == LinkStatus.Ok && !isSet ? reply.Payload : Array.Empty<byte>());
    }

    /// <summary>One request, blocking the caller until the engine answers.</summary>
    private UdpControlResult RoundTrip(WifiPacketType type, byte bRequest, ushort wValue, ushort wIndex, ushort wLength,
        byte[]? payload, UdpDelivery delivery = UdpDelivery.Reliable)
    {
        if (!EnsureEngine()) return UdpControlResult.Fail(LinkStatus.NoDevice);
        return Engine.RoundTrip(type, bRequest, wValue, WifiWire.WireIndex(wIndex), wLength, payload, delivery);
    }

    private static bool IsTransient(byte status) =>
        status is (byte)LinkStatus.Busy or (byte)LinkStatus.BulkLocked or (byte)LinkStatus.VcBusy;

    /// <summary>One chunk, retried while the device answers busy.</summary>
    private UdpControlResult Chunk(WifiPacketType type, int offset, int length, byte[]? payload)
    {
        var cmd = VC.STORE.ALL_PARAMS_CHUNK;
        var deadline = _clock.Now + Tuning.BusyRetryWindow;
        while (true)
        {
            var r = RoundTrip(type, cmd.Number, (ushort)offset, cmd.WIndex(0), (ushort)length, payload);
            if (r.Reply is { } reply && IsTransient(reply.Status) && _clock.Now < deadline)
            {
                Thread.Sleep(Tuning.BusyRetryDelay);
                continue;
            }
            return r;
        }
    }

    /// <summary>The whole blob: chunk 0 carries the header, whose payload
    /// length (bytes 6-7) sizes the rest. A lost reply to the final chunk
    /// leaves the device's session closed, so its resend answers VC_ERR_STATE:
    /// the read then starts over from offset 0, at most twice.</summary>
    private (LinkStatus, byte[]) ReadAllParamsCore(int cap)
    {
        for (int restarts = 0; ; restarts++)
        {
            var (status, data, restart) = ReadChunks(0, cap, sizedByHeader: true);
            if (restart && restarts < 2) continue;
            return (status, data);
        }
    }

    private (LinkStatus, byte[]) BulkGet(int baseOffset, int length, bool restartable)
    {
        for (int restarts = 0; ; restarts++)
        {
            var (status, data, restart) = ReadChunks(baseOffset, length, sizedByHeader: false);
            if (restart && restartable && restarts < 2) continue;
            return (status, data);
        }
    }

    private (LinkStatus Status, byte[] Data, bool Restart) ReadChunks(int baseOffset, int length, bool sizedByHeader)
    {
        var output = new List<byte>();
        int total = length;
        while (output.Count < total)
        {
            int want = Math.Min(Tuning.ChunkSize, total - output.Count);
            var r = Chunk(WifiPacketType.Get, baseOffset + output.Count, want, null);
            if (r.Reply is not { } reply) return (r.Failure, Array.Empty<byte>(), false);
            if (SessionLapsed(reply)) return (LinkStatus.VcState, Array.Empty<byte>(), true);
            if (reply.Status != 0) return (WifiWire.LinkStatusOf(reply.Status), Array.Empty<byte>(), false);
            output.AddRange(reply.Payload.Take(want));
            if (sizedByHeader && output.Count >= 16 && total == length)
            {
                int header = BitConverter.ToUInt16(output.ToArray(), 6);
                if (header < 16) return (LinkStatus.Error, Array.Empty<byte>(), false);
                total = Math.Min(header, length);
                continue;
            }
            if (reply.Payload.Length < want) break;
        }
        var data = output.ToArray();
        if (data.Length > total) Array.Resize(ref data, total);
        return (LinkStatus.Ok, data, false);
    }

    /// <summary>The device ends a chunk session after 500 ms without a request
    /// for it. Over Bluetooth a resend, or another caller's turn, can take that
    /// long by itself.</summary>
    private bool SessionLapsed(UdpControlReply reply) =>
        reply.Status == (byte)LinkStatus.VcState && (reply.Sends > 1 || Tuning.OverBluetooth);

    private LinkStatus BulkSet(int baseOffset, byte[] data)
    {
        // Nothing is applied before the last chunk, so a write can start over.
        int restarts = Tuning.OverBluetooth && baseOffset == 0 ? 2 : 0;
        for (int offset = 0; offset < data.Length; offset += Tuning.ChunkSize)
        {
            int n = Math.Min(Tuning.ChunkSize, data.Length - offset);
            var r = Chunk(WifiPacketType.Set, baseOffset + offset, n, data.AsSpan(offset, n).ToArray());
            if (r.Reply is not { } reply) return r.Failure;
            if (SessionLapsed(reply) && restarts-- > 0)
            {
                offset = -Tuning.ChunkSize;
                continue;
            }
            if (reply.Status != 0) return WifiWire.LinkStatusOf(reply.Status);
        }
        return LinkStatus.Ok;
    }

    // ── Identity and capabilities ──

    private LinkStatus Get(VendorCommand cmd, int length, out byte[] data)
    {
        var r = Execute(new LinkCmdRequest(0, 0, LinkDirection.Get, cmd.Number, 0, cmd.WIndex(0), (ushort)length));
        data = r.Payload;
        return r.Status;
    }

    /// <summary>Reads and checks the board's identity, blocking: SYS.PROTOCOL_INFO
    /// first (as the USB probe), then SYS.SERIAL, which must equal
    /// <paramref name="expectedSerial"/> (default <see cref="Serial"/>; empty skips the check),
    /// SYS.PLATFORM and SYS.DEVICE_NAME.</summary>
    public WifiIdentifyResult ReadIdentity(string? expectedSerial = null)
    {
        var status = Get(VC.SYS.PROTOCOL_INFO, VendorProtocolInfo.Length, out var proto);
        if (status != LinkStatus.Ok) return new(null, WifiIdentifyError.NoAnswer, status);
        if (VendorProtocolInfo.TryParse(proto) is not { } info) return new(null, WifiIdentifyError.NotDspi);
        if (!info.IsSupported) return new(null, WifiIdentifyError.UnsupportedProtocol, Protocol: info);

        status = Get(VC.SYS.SERIAL, WifiIdentityField.SerialLength, out var serialBytes);
        if (status != LinkStatus.Ok) return new(null, WifiIdentifyError.NoAnswer, status, info);
        int end = Array.IndexOf(serialBytes, (byte)0);
        var serial = Encoding.ASCII.GetString(serialBytes, 0, end < 0 ? serialBytes.Length : end);
        var expect = expectedSerial ?? Serial;
        if (expect.Length > 0 && serial != expect) return new(null, WifiIdentifyError.SerialMismatch, Protocol: info);

        status = Get(VC.SYS.PLATFORM, 7, out var platform);
        if (status != LinkStatus.Ok) return new(null, WifiIdentifyError.NoAnswer, status, info);
        if (DSPiConsole.Core.Models.FirmwareVersion.FromPlatformReply(platform) == null)
            return new(null, WifiIdentifyError.BadPlatformReply, Protocol: info);

        // A short or failed name read means firmware that stores none; one retry for a transient miss.
        string? name = null;
        for (int i = 0; i < 2 && name == null; i++)
            if (Get(VC.SYS.DEVICE_NAME, 32, out var n) == LinkStatus.Ok && n.Length == 32)
            {
                int z = Array.IndexOf(n, (byte)0);
                name = Encoding.UTF8.GetString(n, 0, z < 0 ? n.Length : z).Trim();
            }

        var identity = new WifiIdentity(info, serial, platform, name);
        lock (_lock) _identity = identity;
        return new(identity, null, Protocol: info);
    }

    /// <summary>The board's command set from its own SYS.PAGE_LIST and
    /// SYS.PAGE_COMMANDS, read once per link generation; null until read or
    /// when the page list did not answer.</summary>
    public VendorCommandSet? Capabilities
    {
        get { lock (_lock) return _commands is { } c && c.Generation == _generation ? c.Set : null; }
    }

    /// <summary>Reads <see cref="Capabilities"/> if this generation has not, blocking.</summary>
    public VendorCommandSet? PrepareCapabilities()
    {
        ulong gen = Generation;
        if (Capabilities is { } known) return known;
        if (Get(VC.SYS.PAGE_LIST, 64, out var list) != LinkStatus.Ok) return null;
        var pages = new List<(byte, byte, byte[]?)>();
        foreach (var (page, revision) in VendorCommandSet.ParsePageList(list))
        {
            var r = Execute(new LinkCmdRequest(0, 0, LinkDirection.Get, VC.SYS.PAGE_COMMANDS.Number, page,
                VC.SYS.PAGE_COMMANDS.WIndex(0), VendorCommandSet.BitmapLength));
            pages.Add((page, revision, r.Status == LinkStatus.Ok ? r.Payload : null));
        }
        var set = VendorCommandSet.From(pages);
        lock (_lock) if (_generation == gen) _commands = (gen, set);
        return set;
    }

    /// <summary>Whether the board implements the command; null before <see cref="PrepareCapabilities"/>.</summary>
    public bool? Implements(VendorCommand command, bool isSet) => Capabilities?.Lookup(command, get: !isSet);
}
