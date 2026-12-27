using DSPiConsole.Core.Link;
using DSPiConsole.Core.Tests.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>This PC's Wi-Fi links as routes of the composite: listing, picking,
/// the move to USB in place, the automatic connect of a known board, and one
/// controller at a time. Port of the composite half of the Mac's
/// WiFiFailoverTests and WiFiControlHolderTests (the Mac runs these through
/// its LinkHub; here the composite does the hub's part).</summary>
public class CompositeWifiTests : IDisposable
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, "Bench PC");
    private static readonly WifiClientIdentity Them = new(new byte[] { 2, 2, 2, 2, 2, 2, 2, 2 }, "Studio Mac");
    private const string Host = "192.0.2.10";
    private const string HubId = "6f1a2b3c-4d5e-4f60-8a9b-0c1d2e3f4a5b";

    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _board;
    private readonly string _recordsPath = Path.Combine(Path.GetTempPath(), $"dspi-cw-{Guid.NewGuid():N}.json");
    private readonly string _linkTokensPath = Path.Combine(Path.GetTempPath(), $"dspi-cw-{Guid.NewGuid():N}.dat");
    private readonly WifiDeviceRecords _records;
    private readonly HashSet<string> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly FakeTransport _local = new();
    private readonly WifiLinkCoordinator _wifi;
    private readonly CompositeTransport _composite;
    private readonly DspDevice _device;
    private readonly List<string> _log = new();
    private readonly List<LinkChangeNotice> _notices = new();
    private int _bulkInvalidated;
    /// <summary>What <see cref="Seen"/> reports counts as answered just now,
    /// which starts the automatic connect.</summary>
    private volatile bool _answering;
    private volatile bool _installing;
    private readonly FakeLinkHub _hub = new();
    private int _hubSessions;
    private const string HubSerial = "FEDCBA9876543210";

    private DSPiDeviceInfo UsbBoard => new(_board.Serial, $"vid_2E8B&pid_FEAA#{_board.Serial}");
    private static readonly DSPiDeviceInfo OtherUsbBoard = new("E46058388B1A2E2C", "vid_2E8B&pid_FEAA#E46058388B1A2E2C");

    public CompositeWifiTests()
    {
        _board = new WifiFakeDevice(_clock);
        _records = new WifiDeviceRecords(_recordsPath);
        var token = _board.Token.ToArray();   // this PC's copy, set at adoption
        _wifi = new WifiLinkCoordinator(_records, s => _tokens.Contains(s), Me.ClientId, (serial, host, port, open) =>
            new WifiTransport(serial, host, port, _ => open ? new byte[WifiWire.TokenLength] : token, Me,
                new UdpControlTuning { TelemetryEnabled = false, BusyRetryDelay = TimeSpan.Zero }, _board.Factory, _clock),
            now: () => _answering ? TimeSpan.Zero : TimeSpan.FromHours(1));
        _local.Expected = new ExpectedReturn(installing: () => _installing);
        var linkTokens = new LinkTokenStore(_linkTokensPath);
        _composite = new CompositeTransport(_local, linkTokens, (id, hub) =>
        {
            Interlocked.Increment(ref _hubSessions);
            return new NetworkTransport(new LinkClient(_hub.OpenAsync, "1.1.6"), id, hub.Name, linkTokens, "PC")
                { BackgroundWait = TimeSpan.FromSeconds(3) };
        })
        {
            ConnectWindow = TimeSpan.FromMilliseconds(1500),   // roomy: the suite runs in parallel
            WifiRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        _composite.AttachWifi(_wifi);
        _composite.LinkNoticePosted += (_, n) => { lock (_notices) _notices.Add(n); };
        _device = new DspDevice(_composite);
        _device.DeviceConnected += (_, _) => { lock (_log) _log.Add("connected:" + _device.SelectedDeviceInfo?.Kind); };
        _device.DeviceDisconnected += (_, _) => { lock (_log) _log.Add("disconnected"); };
        _device.BulkInvalidated += (_, _) => Interlocked.Increment(ref _bulkInvalidated);
    }

    public void Dispose()
    {
        _device.Dispose();
        _wifi.Dispose();
        _hub.DisposeAsync().AsTask().Wait(2000);
        foreach (var p in new[] { _recordsPath, _linkTokensPath })
            try { File.Delete(p); } catch { }
    }

    private string[] Events() { lock (_log) return _log.ToArray(); }

    /// <summary>Adopted here: a token and a record.</summary>
    private void Adopt()
    {
        _tokens.Add(_board.Serial);
        _records.Save(new WifiDeviceRecord { Serial = _board.Serial, LastHost = Host, Port = WifiTuning.DefaultPort, AdoptedAt = DateTimeOffset.UtcNow });
    }

    /// <summary>A discovery round that saw the board, free or held.</summary>
    private void Seen(WifiHolder? holder = null, bool open = false) =>
        _wifi.Update(new[]
        {
            new WifiDiscoveredDevice("sn:" + _board.Serial, _board.Serial, null, Host, WifiTuning.DefaultPort, "Bench DSPi",
                1, null, null, null, !open, null, new HashSet<WifiAdvertSource> { WifiAdvertSource.Discover }, TimeSpan.Zero,
                new WifiControlAdvert(open, holder)),
        });

    private static WifiHolder HeldByThem => new(Them.ClientId, Them.Name);

    /// <summary>The board on USB, adopted and seen over Wi-Fi.</summary>
    private void OnUsbWithWifi()
    {
        Adopt();
        Seen();
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        Assert.True(_device.IsLocalUsb);
    }

    private void Unplug()
    {
        _local.List();
        _local.Drop();
    }

    private WifiTransport OtherController()
    {
        var t = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Them,
            new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
        t.Connect();
        Assert.True(t.IsConnected);
        return t;
    }

    private static async Task Until(Func<bool> condition, int ms = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting.");
            await Task.Delay(10);
        }
    }

    // ── The list ──

    [Fact]
    public void AnAdoptedDeviceIsListedOnceAndUsbWins()
    {
        Adopt();
        Seen();
        _local.List(OtherUsbBoard);
        var list = _composite.AvailableDevices;
        Assert.Equal(2, list.Count);
        Assert.Equal(DeviceLinkKind.Usb, list[0].Kind);
        var wifi = list[1];
        Assert.Equal((DeviceLinkKind.Wifi, _board.Serial, "Bench DSPi"), (wifi.Kind, wifi.Serial, wifi.DisplayName));
        Assert.Equal("Connect over Wi-Fi", wifi.RouteLabel);
        Assert.Null(wifi.InUseBy);

        // Plugged in here too: one entry, by USB.
        _local.List(OtherUsbBoard, UsbBoard);
        Assert.Equal(new[] { DeviceLinkKind.Usb, DeviceLinkKind.Usb }, _composite.AvailableDevices.Select(d => d.Kind));
        Assert.Empty(_composite.RoutesFor(_board.Serial));
        // Nothing was sent to it: paths start only when needed.
        Assert.Empty(_board.Log);
    }

    [Fact]
    public void ADeviceWithNoTokenIsNeverContacted()
    {
        Seen();
        Assert.Empty(_composite.AvailableDevices);
        Assert.Null(_wifi.PathFor(_board.Serial));
        Assert.Empty(_board.Log);
    }

    [Fact]
    public void AnOpenModeDeviceIsListedWithNoTokenAndAClosedOneIsNot()
    {
        _board.Open = true;
        Seen(open: true);
        var entry = Assert.Single(_composite.AvailableDevices);
        Assert.Equal(DeviceLinkKind.Wifi, entry.Kind);
        _composite.SelectDevice(entry);
        Assert.True(_device.IsConnected);

        Seen(open: false);
        // An open path in use outlives its advert.
        Assert.NotNull(_wifi.PathFor(_board.Serial));
    }

    // ── Picking ──

    [Fact]
    public void PickingAWifiDeviceConnectsOverWifi()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.True(_device.IsConnected);
        Assert.True(_device.IsOverWifi);
        Assert.False(_device.IsLocalUsb);
        Assert.False(_device.IsRemote);
        Assert.True(_composite.IsWifiActive);
        Assert.False(_composite.IsRemoteActive);
        Assert.Equal(Host, _composite.WifiHost);
        Assert.Equal(WifiLiveness.Online, _composite.WifiLiveness);
        Assert.Equal("Bench DSPi", _device.SelectedDeviceInfo!.DisplayName);
        Assert.Equal(new[] { "connected:Wifi" }, Events());
        // Wired-only and USB-only requests never leave this PC.
        Assert.Equal(LinkStatus.Unsupported, _composite.EnterLegacyBootloader());
        Assert.False(_device.CanEnterBootloader);
        Assert.False(_device.RtaBandsAllUsable);
    }

    [Fact]
    public void PickingUsbReleasesWifiWithBye()
    {
        Adopt();
        Seen();
        _local.List(OtherUsbBoard);
        _composite.SelectDevice(_composite.AvailableDevices.Single(d => d.Kind == DeviceLinkKind.Wifi));
        Assert.True(_composite.IsWifiActive);
        _composite.SelectDevice(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.False(_composite.IsWifiActive);
        Assert.Single(_board.Requests(WifiPacketType.Bye));
        Assert.Null(_board.HolderPort);
        Assert.Equal(new[] { "connected:Wifi", "disconnected", "connected:Usb" }, Events());
    }

    [Fact]
    public void QuitReleasesTheHeldDevice()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        _composite.ReleaseWifiForQuit();
        Assert.Single(_board.Requests(WifiPacketType.Bye));
        Assert.Null(_board.HolderPort);
    }

    // ── USB ──

    /// <summary>A board that leaves USB has almost always lost power, so
    /// nothing is sent to it over Wi-Fi.</summary>
    [Fact]
    public void UnpluggingIsAnOrdinaryDisconnect()
    {
        OnUsbWithWifi();
        Unplug();
        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.Empty(_board.Log);
        Assert.Null(_composite.WifiConflict);
        Assert.Empty(_notices);
        Assert.Equal(DeviceLinkKind.Wifi, Assert.Single(_composite.AvailableDevices).Kind);
    }

    [Fact]
    public void ABoardHeldOverWifiMovesToUsbInPlace()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        ulong generation = _composite.Generation;
        int resyncs = _bulkInvalidated;

        _local.List(UsbBoard);
        _local.Connect(UsbBoard);

        Assert.False(_composite.IsWifiActive);
        Assert.True(_device.IsLocalUsb);
        Assert.Equal(new[] { "connected:Wifi" }, Events());
        Assert.Equal(generation, _composite.Generation);
        Assert.Equal(resyncs + 1, _bulkInvalidated);   // the view model re-reads the board
        Assert.Single(_board.Requests(WifiPacketType.Bye));
        Assert.Null(_board.HolderPort);
        Assert.Equal(LinkChangeNotice.BackOnUsb, Assert.Single(_notices));
        Assert.Equal(DeviceLinkKind.Usb, Assert.Single(_composite.AvailableDevices).Kind);
    }

    /// <summary>Letting a link go never waits for whoever is being told it
    /// connected: that one may in turn be waiting for the caller's USB board.</summary>
    [Fact]
    public async Task LettingALinkGoDoesNotWaitForItsConnectedHandlers()
    {
        using var path = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Me,
            new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
        var log = new List<string>();
        using var inHandler = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        path.Connected += (_, _) => { inHandler.Set(); finish.Wait(5000); lock (log) log.Add("connected"); };
        path.Disconnected += (_, _) => { lock (log) log.Add("disconnected"); };
        var connect = Task.Run(path.Connect);
        Assert.True(inHandler.Wait(5000));

        var bye = Task.Run(() => path.Bye());
        Assert.Same(bye, await Task.WhenAny(bye, Task.Delay(2000)));
        Assert.False(path.IsConnected);
        finish.Set();
        await connect;
        Assert.Equal(new[] { "connected", "disconnected" }, log);
    }

    [Fact]
    public void APickOverWifiOutlastsAnotherUsbBoard()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.True(_device.IsOverWifi);
        Assert.Equal(new[] { "connected:Wifi" }, Events());
    }

    [Fact]
    public void AUsbBoardTakesOverFromAPickThatDidNotConnect()
    {
        Adopt();
        Seen();
        _board.Token = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.False(_device.IsConnected);
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.True(_device.IsLocalUsb);
        Assert.True(_device.IsConnected);
    }

    [Theory]
    [InlineData("silent")]
    [InlineData("given up")]
    [InlineData("taken")]
    public void ALostWifiBoardGivesWayToTheOneOpenOnUsb(string how)
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.True(_device.IsOverWifi);

        if (how == "taken")
        {
            var other = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Them,
                new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
            other.Link.TakeControl();
            other.Connect();
            other.Bye();   // so that it adds nothing to the log below
        }
        else if (how == "silent")
        {
            _board.Silent = true;
            _clock.AdvanceMs(30_000);
        }
        else _composite.MarkDisconnected();

        Assert.True(_device.IsLocalUsb);
        Assert.True(_device.IsConnected);
        Assert.Equal(new[] { "connected:Wifi", "disconnected", "connected:Usb" }, Events());
        Assert.Equal(how == "taken", _composite.WifiConflict != null);

        // The lost board is left alone from then on.
        _board.Silent = false;
        Thread.Sleep(50);
        int asked = _board.Log.Count;
        _clock.AdvanceMs(30_000);
        Thread.Sleep(50);
        Assert.Equal(asked, _board.Log.Count);
        Assert.True(_device.IsLocalUsb);
    }

    [Fact]
    public void ALostWifiBoardKeepsTheChoiceWhileABoardIsAwaited()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        _local.Expected!.Expect(_board.Serial);
        _local.Expected.Scanned(open: OtherUsbBoard.Serial, dropped: null);
        _board.Silent = true;
        _clock.AdvanceMs(30_000);
        Assert.False(_device.IsConnected);
        Assert.False(_device.IsLocalUsb);
    }

    /// <summary>While a restarted board is awaited, a hub's lone device is not
    /// picked on its own; the end of the wait gives it its chance.</summary>
    [Fact]
    public async Task NoHubDeviceIsPickedWhileABoardIsAwaited()
    {
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        _composite.UpdateHubs(new[] { HubWith(LinkAuthMode.None, HubSerial) });
        _local.Expected!.Expect(_board.Serial);
        _local.Expected.Scanned(open: null, dropped: _board.Serial);
        Unplug();
        _local.Vanish();   // as UsbTransport.ScanDevices does
        Assert.Equal(0, Volatile.Read(ref _hubSessions));

        _local.Expected.End();
        await Until(() => _composite.IsRemoteActive);
    }

    [Fact]
    public void PickingADeviceEndsTheWait()
    {
        Adopt();
        Seen();
        _local.Expected!.Expect("E46058388B1A2E2C");
        _local.Expected.Scanned(open: null, dropped: null);
        Assert.NotNull(_local.Expected.Awaited);
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.Null(_local.Expected.Awaited);
    }

    // ── Automatic connect ──

    [Fact]
    public async Task ABoardThatAnswersIsConnectedWhenNothingIsAttached()
    {
        Adopt();
        _answering = true;
        Seen();
        await Until(() => _device.IsConnected);
        Assert.True(_device.IsOverWifi);
        Assert.Equal(new[] { "connected:Wifi" }, Events());
        Assert.Equal(_board.Serial, _composite.LastAttachedSerial);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task ABoardThatLeftUsbComesBackWhenItAnswers()
    {
        OnUsbWithWifi();
        Unplug();
        _answering = true;
        Seen();
        await Until(() => _device.IsConnected);
        Assert.Equal(new[] { "connected:Usb", "disconnected", "connected:Wifi" }, Events());
    }

    /// <summary>A USB board, a holder, an install, or another board expected
    /// back each keep the network quiet.</summary>
    [Theory]
    [InlineData("usb")]
    [InlineData("held")]
    [InlineData("install")]
    [InlineData("awaited")]
    [InlineData("open")]
    public void NothingIsContactedWhile(string reason)
    {
        _answering = true;
        if (reason == "open") _board.Open = true;
        else Adopt();
        if (reason == "usb") _local.List(OtherUsbBoard);
        _installing = reason == "install";
        if (reason == "awaited")
        {
            _local.Expected!.Expect(OtherUsbBoard.Serial);
            _local.Expected.Scanned(open: null, dropped: OtherUsbBoard.Serial);
        }
        Seen(reason == "held" ? HeldByThem : null, open: reason == "open");
        Thread.Sleep(100);
        Assert.Empty(_board.Log);
        Assert.Null(_composite.WifiConflict);
        Assert.False(_device.IsConnected);
    }

    [Fact]
    public async Task ALastAttachedOpenBoardIsConnected()
    {
        _composite.LastAttachedSerial = _board.Serial;
        _board.Open = true;
        _answering = true;
        Seen(open: true);
        await Until(() => _device.IsConnected);
    }

    [Fact]
    public async Task AFailedAutomaticConnectIsSilentAndRests()
    {
        Adopt();
        _board.Token = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };
        _answering = true;
        Seen();
        await Until(() => _wifi.PathFor(_board.Serial)!.AccessProblem != null);
        await Task.Delay(50);
        int sent = _board.Log.Count;
        Seen();
        await Task.Delay(100);
        Assert.Equal(sent, _board.Log.Count);
        Assert.Null(_composite.ErrorMessage);
        Assert.Null(_composite.WifiAccessProblem);
        Assert.Empty(Events());
    }

    [Fact]
    public async Task AnyUsbBoardTakesOverFromAnAutomaticConnect()
    {
        Adopt();
        _answering = true;
        Seen();
        await Until(() => _device.IsConnected);
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.True(_device.IsLocalUsb);
        Assert.Equal(new[] { "connected:Wifi", "disconnected", "connected:Usb" }, Events());
        Assert.Single(_board.Requests(WifiPacketType.Bye));
    }

    // ── One controller at a time ──

    [Fact]
    public void PickingAHeldDeviceShowsInUseAndKeepsTheCurrentOne()
    {
        var other = OtherController();
        Adopt();
        Seen(HeldByThem);
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        int sent = _board.Log.Count;

        _composite.SelectDevice(_composite.AvailableDevices.Single(d => d.Kind == DeviceLinkKind.Wifi));

        Assert.Equal(sent, _board.Log.Count);
        Assert.NotNull(_composite.WifiConflict);
        Assert.True(_device.IsLocalUsb);
        Assert.Equal(new[] { "connected:Usb" }, Events());
        Assert.True(other.IsConnected);
    }

    [Fact]
    public void TakeControlConnectsAndClearsThePrompt()
    {
        var other = OtherController();
        Adopt();
        Seen(HeldByThem);
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.NotNull(_composite.WifiConflict);

        _composite.TakeWifiControl(_board.Serial);

        Assert.Null(_composite.WifiConflict);
        Assert.True(_device.IsConnected);
        Assert.True(_composite.IsWifiActive);
        Assert.Equal("Bench PC", _board.HolderName);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, other.AccessProblem!.Kind);
        Assert.Null(_composite.AvailableDevices.Single().InUseBy);
    }

    [Fact]
    public void TakenIsTerminalAndShownUntilSomeoneActs()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.True(_device.IsConnected);

        var other = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Them,
            new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
        other.Link.TakeControl();
        other.Connect();

        Assert.False(_device.IsConnected);
        var conflict = _composite.WifiConflict!;
        Assert.Equal(WifiAccessProblemKind.ControlTaken, conflict.Problem.Kind);
        Assert.Equal("Disconnected from Living Room because Studio Mac took control.", conflict.Message("Living Room"));
        // Nothing reconnects on a timer.
        _composite.MarkDisconnected();
        _clock.AdvanceMs(30_000);
        Thread.Sleep(50);
        Assert.False(_device.IsConnected);
        Assert.Equal("Studio Mac", _board.HolderName);

        // USB clears it.
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        Assert.Null(_composite.WifiConflict);
        Assert.True(_device.IsLocalUsb);
        Assert.True(_device.IsConnected);
    }

    [Fact]
    public void TheDeviceRefusingThisPcIsShownWithItsMessage()
    {
        Adopt();
        Seen();
        _board.Token = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };   // re-adopted elsewhere
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.False(_device.IsConnected);
        Assert.Equal(WifiAccessProblemKind.TokenRejected, _composite.WifiAccessProblem!.Kind);
        Assert.Equal(WifiAccessProblem.TokenRejected.UserMessage, _composite.ErrorMessage);
        Assert.Null(_composite.WifiConflict);
    }

    // ── Routes ──

    [Fact]
    public void WifiRanksBeforeAHubButAHeldWifiRouteRanksAfterIt()
    {
        Adopt();
        Seen();
        _composite.UpdateHubs(new[]
        {
            new LinkHubRecord(HubId, "Studio Mac", LinkHubKind.Console, LinkAuthMode.Pin, 1, new[] { _board.Serial },
                new LinkEndpoint("studio.local")),
        });
        var routes = _composite.RoutesFor(_board.Serial);
        Assert.Equal(new[] { DeviceLinkKind.Wifi, DeviceLinkKind.Remote }, routes.Select(r => r.Kind));
        Assert.Equal(new[] { "Connect over Wi-Fi", "Connect through Studio Mac" }, routes.Select(r => r.RouteLabel));
        Assert.Equal(DeviceLinkKind.Wifi, Assert.Single(_composite.AvailableDevices).Kind);

        // Another controller holds it: the hub route is used silently instead of a takeover.
        Seen(HeldByThem);
        routes = _composite.RoutesFor(_board.Serial);
        Assert.Equal(new[] { DeviceLinkKind.Remote, DeviceLinkKind.Wifi }, routes.Select(r => r.Kind));
        Assert.Equal("Studio Mac", routes[1].InUseBy);
        Assert.Equal(DeviceLinkKind.Remote, Assert.Single(_composite.AvailableDevices).Kind);
    }

    // ── Audit fixes ──

    private static LinkHubRecord HubWith(LinkAuthMode auth, params string[] serials) =>
        new(HubId, "Studio Mac", LinkHubKind.Console, auth, serials.Length, serials, new LinkEndpoint("studio.local"));

    [Fact]
    public void TakeControlWithNoPathSaysTheDeviceIsUnreachable()
    {
        _composite.TakeWifiControl("9999888877776666");
        Assert.Equal(CompositeTransport.WifiUnreachableMessage, _composite.ErrorMessage);
    }

    /// <summary>The path in use dropped by the coordinator (it went quiet and
    /// moved) is followed onto its replacement.</summary>
    [Fact]
    public async Task ThePathInUseIsFollowedOntoItsReplacement()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        Assert.True(_device.IsConnected);
        var first = _wifi.PathFor(_board.Serial)!;
        _board.Silent = true;
        _clock.AdvanceMs(11_000);
        await Until(() => first.Liveness == WifiLiveness.Offline);
        _board.Silent = false;

        _wifi.Update(new[]
        {
            new WifiDiscoveredDevice("sn:" + _board.Serial, _board.Serial, null, "192.0.2.20", WifiTuning.DefaultPort, "Bench DSPi",
                1, null, null, null, true, null, new HashSet<WifiAdvertSource> { WifiAdvertSource.Discover }, TimeSpan.Zero,
                new WifiControlAdvert(false, null)),
        });

        await Until(() => _composite.WifiHost == "192.0.2.20" && _device.IsConnected);
        Assert.True(_device.IsOverWifi);
    }

    /// <summary>The device takes only the new token, so the link on the old one
    /// is replaced at once.</summary>
    [Fact]
    public async Task ANewTokenReplacesTheLinkInUse()
    {
        Adopt();
        Seen();
        _composite.SelectDevice(_composite.AvailableDevices.Single());
        var first = _wifi.PathFor(_board.Serial)!;
        _wifi.TokenChanged(_board.Serial);
        Assert.NotSame(first, _wifi.PathFor(_board.Serial));
        await Until(() => _device.IsConnected && _wifi.PathFor(_board.Serial)!.IsConnected);
        Assert.True(_device.IsOverWifi);
    }

    /// <summary>A device driven through a hub is listed by that route even
    /// though its Wi-Fi route ranks first.</summary>
    [Fact]
    public async Task ADeviceDrivenThroughAHubIsListedByThatRoute()
    {
        Adopt();
        Seen();
        _composite.UpdateHubs(new[] { HubWith(LinkAuthMode.Pin, _board.Serial) });
        var routes = _composite.RoutesFor(_board.Serial);
        Assert.Equal(DeviceLinkKind.Wifi, routes[0].Kind);
        _composite.SelectDevice(routes[1]);
        Assert.True(_composite.IsRemoteActive);
        await Until(() => _composite.AvailableDevices.Single().Kind == DeviceLinkKind.Remote);
    }
}
