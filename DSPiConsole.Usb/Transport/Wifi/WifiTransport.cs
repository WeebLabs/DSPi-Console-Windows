using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// An <see cref="IDspTransport"/> over one Wi-Fi device: this PC's own UDP
/// control link to it (<see cref="WifiDeviceLink"/>), for driving the board
/// directly rather than through a hub. The probe is SYS.PROTOCOL_INFO, as
/// over USB; ControlOut and ControlIn become SET and GET with the page from
/// wIndex's high byte; wired-only requests are refused here with VC_ERR_BLOCKED,
/// as the firmware would; display reads are answered from telemetry pushes or
/// sent once on the disposable lane. Firmware install stays USB only.
///
/// Connected means the identity was read and the link is online or degraded.
/// Another controller holding the device is reported through
/// <see cref="HolderConflict"/>: IN_USE ("in use by"), and TAKEN ("taken by"),
/// which is terminal: nothing reconnects until a person calls
/// <see cref="TakeControl"/> or <see cref="PrepareToConnect"/>.
/// Port of the macOS Console's WiFiDeviceTransport.
/// </summary>
public sealed class WifiTransport : IDspTransport
{
    /// <summary>The firmware's PARAM_SRC_UDP: a write that arrived over UDP.</summary>
    public const byte ParamSourceUdp = 10;
    public const byte ParamSourceBulkSet = 2;

    private readonly Func<string, byte[]?> _tokenProvider;
    private readonly object _lock = new();
    private readonly object _exclusive = new();
    private readonly object _raiseLock = new();
    private byte[]? _token;
    private bool _identified;
    private bool _markedDown;
    private bool _raisedConnected;
    private bool _wanted;
    private int _connecting;
    private VendorProtocolState _protocol = VendorProtocolState.Unknown;
    private VendorProtocolInfo? _protocolInfo;
    private string? _identifyError;

    public WifiDeviceLink Link { get; }
    public string Serial { get; }
    public DSPiDeviceInfo Device { get; }

    /// <param name="tokenProvider">The access token for a serial; null or
    /// all-zero for a device in open mode. Asked on every connect.</param>
    public WifiTransport(string serial, string host, ushort port, Func<string, byte[]?> tokenProvider,
        WifiClientIdentity? identity = null, UdpControlTuning? tuning = null,
        WifiSocketFactory? socketFactory = null, IWifiClock? clock = null)
    {
        Serial = serial;
        _tokenProvider = tokenProvider;
        _token = tokenProvider(serial);
        Link = new WifiDeviceLink(serial, host, port, _token, identity ?? WifiClientIdentity.Current(), tuning, socketFactory, clock);
        Device = new DSPiDeviceInfo(serial, $"wifi://{host}:{port}") { Kind = DeviceLinkKind.Wifi };
        Link.NotificationReceived = OnNotification;
        Link.Engine.LivenessChanged += OnLivenessChanged;
        Link.Engine.AccessProblemChanged += OnAccessProblemChanged;
    }

    // ── Wi-Fi specifics ──

    public string Host => Link.Host;
    public ushort Port => Link.Port;
    /// <summary>"host:port", for the tooltip "Reached over Wi-Fi (ip)".</summary>
    public string Endpoint => $"{Link.Host}:{Link.Port}";
    public WifiLiveness Liveness => Link.Liveness;
    public WifiAccessProblem? AccessProblem => Link.AccessProblem;
    /// <summary>The board's command set from its own SYS.PAGE_COMMANDS, read once per link.</summary>
    public VendorCommandSet? Capabilities => Link.Capabilities;

    /// <summary>Online, degraded (4 s silent) or offline (10 s, or refused). Any thread.</summary>
    public event EventHandler<WifiLiveness>? LivenessChanged;
    /// <summary>The access problem changed (null: cleared). Any thread.</summary>
    public event EventHandler<WifiAccessProblem?>? AccessProblemChanged;
    /// <summary>Another controller holds the device: IN_USE, or TAKEN (terminal). Any thread.</summary>
    public event EventHandler<WifiAccessProblem>? HolderConflict;

    /// <summary>Take Control: the next HELLO carries the take flag, and the
    /// transport connects again. Never called on a timer.</summary>
    public void TakeControl()
    {
        Link.TakeControl();
        _ = Task.Run(() => Connect());
    }

    /// <summary>A person picked the device again: clears an IN_USE or TAKEN so
    /// one plain HELLO may go out, and connects.</summary>
    public void PrepareToConnect()
    {
        Link.PrepareToConnect();
        _ = Task.Run(() => Connect());
    }

    /// <summary>Says BYE (when this PC holds control) and stops all traffic.
    /// For quit, device switch, USB takeover and Wi-Fi control turned off.</summary>
    public void Bye()
    {
        lock (_lock) _wanted = false;
        Link.WantsNotifications = false;
        Link.Release();
        RefreshConnected();
    }

    // ── IDspTransport ──

    public ushort Session => UsbTransport.LocalSession;
    public ulong Generation => Link.Generation;

    public bool IsConnected
    {
        get
        {
            lock (_lock)
                return _wanted && _identified && !_markedDown && Link.Liveness is WifiLiveness.Online or WifiLiveness.Degraded;
        }
    }

    public string? ErrorMessage
    {
        get
        {
            if (Link.AccessProblem is { } p) return p.UserMessage;
            lock (_lock) return _identifyError;
        }
    }

    public DSPiDeviceInfo? SelectedDevice => Device;
    public IReadOnlyList<DSPiDeviceInfo> AvailableDevices => new[] { Device };
    public VendorProtocolState Protocol { get { lock (_lock) return _protocol; } }
    public VendorProtocolInfo? ProtocolInfo { get { lock (_lock) return _protocolInfo; } }

    public event EventHandler<DSPiDeviceInfo>? Connected;
    public event EventHandler? Disconnected;
    /// <summary>Never raised: the list is this one device.</summary>
    public event EventHandler? AvailableDevicesChanged { add { } remove { } }
    public event EventHandler? ErrorMessageChanged;
    /// <summary>Never raised: the selection is this one device.</summary>
    public event EventHandler? SelectedDeviceChanged { add { } remove { } }
    public event EventHandler<LinkNotification>? NotificationReceived;

    public void Start() => _ = Task.Run(() => Connect());

    public void Stop() => Bye();

    /// <summary>Blocks until the identity read ends.</summary>
    public void SelectDevice(DSPiDeviceInfo device) => Connect();

    public void Reconnect()
    {
        Link.Stop();
        Connect();
    }

    public void Disconnect() => Bye();

    /// <summary>Starts the link, reads the identity and asks for notifications.
    /// Blocks; one at a time (a second caller returns at once).</summary>
    public void Connect()
    {
        if (Interlocked.Exchange(ref _connecting, 1) == 1) return;
        try
        {
            lock (_lock)
            {
                // Not connected now: the identity is read again before Connected
                // may be raised, so a HELLO answered during the read cannot
                // report connected on the strength of an earlier identity.
                if (!(_wanted && _identified && !_markedDown && Link.Liveness is WifiLiveness.Online or WifiLiveness.Degraded))
                    _identified = false;
                _wanted = true;
                _markedDown = false;
            }
            var token = _tokenProvider(Serial);
            bool tokenChanged;
            lock (_lock)
            {
                tokenChanged = !(token ?? Array.Empty<byte>()).AsSpan().SequenceEqual(_token ?? Array.Empty<byte>());
                _token = token;
            }
            if (tokenChanged) Link.Reset(token);
            Link.Start();
            Link.WantsNotifications = true;
            var result = Link.ReadIdentity();
            bool errorChanged;
            lock (_lock)
            {
                var before = _identifyError;
                if (result.Identity is { } id)
                {
                    _protocol = VendorProtocolState.Paged;
                    _protocolInfo = id.Protocol;
                    _identified = true;
                    _identifyError = null;
                }
                else if (result.Error == WifiIdentifyError.UnsupportedProtocol)
                {
                    // Like USB: connected so the firmware banner can say so; nothing is sent to it.
                    _protocol = VendorProtocolState.Unsupported;
                    _protocolInfo = result.Protocol;
                    _identified = true;
                    _identifyError = null;
                }
                else
                {
                    _identified = false;
                    _identifyError = result.Error switch
                    {
                        WifiIdentifyError.SerialMismatch => "A different DSPi answered at this address.",
                        WifiIdentifyError.NotDspi => "The device at this address is not a DSPi.",
                        _ => null,
                    };
                }
                errorChanged = before != _identifyError;
            }
            if (errorChanged) ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
            if (result.Identity != null) Link.PrepareCapabilities();
        }
        finally
        {
            Volatile.Write(ref _connecting, 0);
        }
        RefreshConnected();
    }

    /// <summary>Raises Connected or Disconnected when <see cref="IsConnected"/> changed.</summary>
    private void RefreshConnected()
    {
        lock (_raiseLock)
        {
            bool now = IsConnected;
            if (now == _raisedConnected) return;
            _raisedConnected = now;
            if (now) Connected?.Invoke(this, Device);
            else Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnLivenessChanged(object? sender, WifiLiveness liveness)
    {
        LivenessChanged?.Invoke(this, liveness);
        bool reidentify;
        lock (_lock)
            reidentify = liveness == WifiLiveness.Online && _wanted && !_identified && Link.AccessProblem == null
                && Volatile.Read(ref _connecting) == 0;
        // A device that did not answer the identity read came back: read it now.
        if (reidentify) _ = Task.Run(() => Connect());
        else RefreshConnected();
    }

    private void OnAccessProblemChanged(object? sender, WifiAccessProblem? problem)
    {
        AccessProblemChanged?.Invoke(this, problem);
        ErrorMessageChanged?.Invoke(this, EventArgs.Empty);
        if (problem is { IsHeldElsewhere: true }) HolderConflict?.Invoke(this, problem);
        RefreshConnected();
    }

    private void OnNotification(byte[] packet)
    {
        try { NotificationReceived?.Invoke(this, new LinkNotification(packet, AttributedOrigin(packet, Session), DateTime.Now)); }
        catch (Exception ex) { LinkLog.Write($"wifi: notification handler threw {ex.GetType().Name}"); }
    }

    /// <summary>Over Wi-Fi our own writes are tagged UDP (or bulk SET); HOST_SET
    /// there means a USB host, not us. Offsets as <see cref="LinkNotifyAttribution"/>.</summary>
    public static ushort AttributedOrigin(ReadOnlySpan<byte> packet, ushort session)
    {
        if (packet.Length < 5) return LinkNotification.Unattributed;
        int offset = packet[1] switch
        {
            0x02 or 0x0C => 8,
            0x03 => 4,
            0x0D => 16,
            0x0F or 0x10 => 5,
            _ => -1,
        };
        if (offset < 0 || packet.Length <= offset) return LinkNotification.Unattributed;
        return packet[offset] is ParamSourceUdp or ParamSourceBulkSet ? session : LinkNotification.Unattributed;
    }

    // ── Transfers ──

    public LinkStatus ControlOut(byte request, ushort value, ushort index, ReadOnlySpan<byte> data)
    {
        if (VendorGate.Refusal(Protocol, isGet: false, request, index) is { } refused) return refused;
        var r = Link.Execute(new LinkCmdRequest(0, 0, LinkDirection.Set, request, value, index, payload: data.ToArray()));
        return r.Status;
    }

    public LinkStatus ControlIn(byte request, ushort value, ushort index, int length, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (VendorGate.Refusal(Protocol, isGet: true, request, index) is { } refused) return refused;
        var req = new LinkCmdRequest(0, 0, LinkDirection.Get, request, value, index, (ushort)Math.Clamp(length, 0, ushort.MaxValue));
        var command = new VendorCommand(VendorGate.CommandId(request, index));
        var r = WifiPollClass.IsDisplayTelemetry(command) ? Link.ExecutePoll(req) : Link.Execute(req);
        if (r.Status != LinkStatus.Ok) return r.Status;
        data = r.Payload.Length > length ? r.Payload[..length] : r.Payload;
        return LinkStatus.Ok;
    }

    /// <summary>Over UDP a chunk session survives other requests between
    /// chunks, so this only keeps exclusive bodies from interleaving each other.</summary>
    public T Exclusive<T>(Func<T> body)
    {
        lock (_exclusive) return body();
    }

    public byte[]? ReadBulkParams() =>
        Protocol == VendorProtocolState.Paged ? Link.ReadAllParams() : null;

    /// <summary>The caller gave up on the link: report it down, then connect
    /// again (unless the device refused this PC, which waits for a person).</summary>
    public void MarkDisconnected()
    {
        lock (_lock) _markedDown = true;
        RefreshConnected();
        if (Link.AccessProblem?.IsTerminal == true) return;
        _ = Task.Run(() => Connect());
    }

    public void Dispose()
    {
        Link.Engine.LivenessChanged -= OnLivenessChanged;
        Link.Engine.AccessProblemChanged -= OnAccessProblemChanged;
        Bye();
        Link.Dispose();
    }
}
