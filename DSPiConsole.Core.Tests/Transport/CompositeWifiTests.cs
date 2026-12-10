using DSPiConsole.Core.Link;
using DSPiConsole.Core.Tests.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>This PC's Wi-Fi links as routes of the composite: listing, picking,
/// failover from USB with the view model kept connected, the return to USB,
/// and one controller at a time. Port of the composite half of the Mac's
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
                new UdpControlTuning { TelemetryEnabled = false, BusyRetryDelay = TimeSpan.Zero }, _board.Factory, _clock));
        var linkTokens = new LinkTokenStore(_linkTokensPath);
        _composite = new CompositeTransport(_local, linkTokens, (id, hub) =>
        {
            Interlocked.Increment(ref _hubSessions);
            return new NetworkTransport(new LinkClient(_hub.OpenAsync, "1.1.6"), id, hub.Name, linkTokens, "PC")
                { BackgroundWait = TimeSpan.FromSeconds(3) };
        })
        {
            FailoverWindow = TimeSpan.FromMilliseconds(1500),   // roomy: the suite runs in parallel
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
        Assert.Equal("via Wi-Fi", wifi.RouteLabel);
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

    // ── Failover ──

    [Fact]
    public async Task UsbUnplugContinuesOverWifiWithNoDisconnect()
    {
        OnUsbWithWifi();
        ulong generation = _composite.Generation;
        int resyncs = _bulkInvalidated;

        Unplug();
        Assert.True(_composite.IsConnected);   // held while the path is tried
        // The switch, then the notice and the re-read.
        await Until(() => _composite.IsWifiActive && Volatile.Read(ref _bulkInvalidated) > resyncs);

        Assert.Equal(new[] { "connected:Usb" }, Events());
        Assert.True(_device.IsConnected);
        Assert.True(_device.IsOverWifi);
        Assert.Equal(_board.Serial, _device.SelectedDeviceInfo!.Serial);
        Assert.Equal(generation, _composite.Generation);
        Assert.Equal(LinkChangeNotice.FailedOverToWifi, Assert.Single(_notices));
        Assert.Equal(resyncs + 1, _bulkInvalidated);   // the view model re-reads the board
        Assert.Equal(DeviceLinkKind.Wifi, Assert.Single(_composite.AvailableDevices).Kind);
        // Commands now go over Wi-Fi.
        Assert.Equal(LinkStatus.Ok, _composite.ControlOut(VC.ROUTE.MASTER_VOLUME.Number, 0, VC.ROUTE.MASTER_VOLUME.WIndex(2), new byte[4]));
        Assert.Single(_board.SetsRun);
    }

    [Fact]
    public async Task UsbReturningTakesBackAndSaysBye()
    {
        OnUsbWithWifi();
        Unplug();
        await Until(() => _composite.IsWifiActive && Volatile.Read(ref _bulkInvalidated) == 1);
        int resyncs = _bulkInvalidated;

        _local.List(UsbBoard);
        _local.Connect(UsbBoard);

        Assert.False(_composite.IsWifiActive);
        Assert.True(_device.IsLocalUsb);
        Assert.Equal(new[] { "connected:Usb" }, Events());
        Assert.Equal(resyncs + 1, _bulkInvalidated);
        Assert.Single(_board.Requests(WifiPacketType.Bye));
        Assert.Null(_board.HolderPort);
        Assert.Equal(new[] { LinkChangeNotice.FailedOverToWifi, LinkChangeNotice.BackOnUsb }, _notices);
        Assert.Equal(DeviceLinkKind.Usb, Assert.Single(_composite.AvailableDevices).Kind);
    }

    [Fact]
    public async Task AFailoverTheDeviceDoesNotAnswerIsAnOrdinaryDisconnect()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        await Until(() => Events().Contains("disconnected"));
        Assert.False(_composite.IsWifiActive);
        Assert.False(_device.IsConnected);
        Assert.Equal(CompositeTransport.FailoverFailedMessage, _composite.ErrorMessage);
        Assert.Equal(CompositeTransport.FailoverFailedMessage, _device.ErrorMessage);
        Assert.Empty(_notices);
    }

    /// <summary>USB opened another board while the failover held the view
    /// model: once the failover gives up, that board is the one connected.</summary>
    [Fact]
    public async Task AFailedFailoverFallsBackToTheBoardUsbOpenedMeanwhile()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.Equal(new[] { "connected:Usb" }, Events());
        await Until(() => Events().Length == 3);
        Assert.Equal(new[] { "connected:Usb", "disconnected", "connected:Usb" }, Events());
        Assert.Equal(OtherUsbBoard.Serial, _device.SelectedDeviceInfo!.Serial);
        Assert.True(_device.IsConnected);
    }

    [Fact]
    public void WithNoWifiPathUsbDropsAtOnce()
    {
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        Unplug();
        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.False(_composite.IsFailingOver);
    }

    [Fact]
    public void ASwitchBetweenUsbBoardsIsNotAFailover()
    {
        OnUsbWithWifi();
        _local.List(UsbBoard, OtherUsbBoard);
        _composite.SelectDevice(OtherUsbBoard);
        _local.Drop();   // the old board closes for the switch
        Assert.False(_composite.IsFailingOver);
        _local.Connect(OtherUsbBoard);
        Assert.Equal(new[] { "connected:Usb", "disconnected", "connected:Usb" }, Events());
        Assert.Empty(_board.Log);
    }

    // ── One controller at a time ──

    [Fact]
    public void FailoverWhileAnotherControllerHoldsTheDeviceShowsInUseAndDoesNotContactIt()
    {
        var other = OtherController();
        OnUsbWithWifi();
        Seen(HeldByThem);
        int sent = _board.Log.Count;

        Unplug();

        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.Equal(sent, _board.Log.Count);
        var conflict = _composite.WifiConflict!;
        Assert.Equal(WifiAccessProblemKind.InUse, conflict.Problem.Kind);
        Assert.Equal("Living Room is in use by Studio Mac.", conflict.Message("Living Room"));
        Assert.Equal("This DSPi is in use by Studio Mac.", conflict.Message(null));
        Assert.Equal("Disconnects Studio Mac and controls this DSPi from this PC.", conflict.TakeControlHelp);
        // Listed, marked, for Take Control.
        var entry = Assert.Single(_composite.AvailableDevices);
        Assert.Equal((DeviceLinkKind.Wifi, "Studio Mac"), (entry.Kind, entry.InUseBy));
        Assert.True(other.IsConnected);
    }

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
        Assert.Equal("The device rejected this PC's access token. Connect it over USB to set it up again.", _composite.ErrorMessage);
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
        Assert.Equal(new[] { "via Wi-Fi", "via Studio Mac" }, routes.Select(r => r.RouteLabel));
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

    /// <summary>USB's own rescan clears its selection while the board is tried
    /// over Wi-Fi: a hub's lone device must not be picked on its own meanwhile.</summary>
    [Fact]
    public async Task NoHubDeviceIsAutoSelectedDuringAFailover()
    {
        OnUsbWithWifi();
        _composite.UpdateHubs(new[] { HubWith(LinkAuthMode.None, HubSerial) });
        _local.List();
        _local.Drop();
        _local.Vanish();   // as UsbTransport.ScanDevices does
        await Until(() => _composite.IsWifiActive && Volatile.Read(ref _bulkInvalidated) > 0);
        Assert.Equal(0, Volatile.Read(ref _hubSessions));
        Assert.False(_composite.IsRemoteActive);
        Assert.Equal(new[] { "connected:Usb" }, Events());
        Assert.True(_device.IsOverWifi);
    }

    /// <summary>A failover that fails ends in a plain disconnect with nothing
    /// half-attached: the auto-select runs again, and (as on the Mac) stays
    /// off while the board is listed over Wi-Fi and being tried again.</summary>
    [Fact]
    public async Task AFailedFailoverSettlesWithNoHubDeviceAttached()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        _composite.UpdateHubs(new[] { HubWith(LinkAuthMode.None, HubSerial) });
        _local.List();
        _local.Drop();
        _local.Vanish();
        await Until(() => Events().Contains("disconnected"));
        Assert.False(_composite.IsFailingOver);
        Assert.False(_composite.IsRemoteActive);
        Assert.False(_composite.IsWifiActive);
        Assert.Equal(0, Volatile.Read(ref _hubSessions));
        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.Equal(CompositeTransport.FailoverFailedMessage, _device.ErrorMessage);
        Assert.Contains(_composite.AvailableDevices, d => d.Kind == DeviceLinkKind.Wifi && d.Serial == _board.Serial);
    }

    /// <summary>Picking the board USB opened on its own during a failover: the
    /// view model sees the old board's disconnect, then the new board.</summary>
    [Fact]
    public void PickingAnotherUsbBoardDuringAFailoverDisconnectsThenConnects()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        Assert.True(_composite.IsFailingOver);
        _local.List(OtherUsbBoard);
        _local.Connect(OtherUsbBoard);
        Assert.Equal(new[] { "connected:Usb" }, Events());   // held back by the failover

        _composite.SelectDevice(OtherUsbBoard);

        Assert.False(_composite.IsFailingOver);
        Assert.Equal(new[] { "connected:Usb", "disconnected", "connected:Usb" }, Events());
        Assert.Equal(OtherUsbBoard.Serial, _device.SelectedDeviceInfo!.Serial);
        Assert.True(_device.IsConnected);
    }

    /// <summary>Picking a held Wi-Fi device during a failover: the dropped
    /// board's disconnect is seen, and the held device is not contacted.</summary>
    [Fact]
    public void PickingAHeldDeviceDuringAFailoverEndsInADisconnect()
    {
        const string Second = "1111222233334444";
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        _tokens.Add(Second);
        _records.Save(new WifiDeviceRecord { Serial = Second, LastHost = "192.0.2.11", Port = WifiTuning.DefaultPort, AdoptedAt = DateTimeOffset.UtcNow });
        _wifi.Update(new[]
        {
            new WifiDiscoveredDevice("sn:" + Second, Second, null, "192.0.2.11", WifiTuning.DefaultPort, "Kitchen",
                1, null, null, null, true, null, new HashSet<WifiAdvertSource> { WifiAdvertSource.Discover }, TimeSpan.Zero,
                new WifiControlAdvert(false, HeldByThem)),
        });

        _composite.SelectDevice(_composite.AvailableDevices.Single(d => d.Serial == Second));

        Assert.False(_composite.IsFailingOver);
        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.False(_device.IsConnected);
        Assert.Equal(Second, _composite.WifiConflict!.Serial);
    }

    /// <summary>Take Control with no path for the device: disconnect seen, an
    /// error shown, nothing left "connected".</summary>
    [Fact]
    public void TakeControlWithThePathGoneDuringAFailoverDisconnects()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        _composite.TakeWifiControl("9999888877776666");
        Assert.Equal(new[] { "connected:Usb", "disconnected" }, Events());
        Assert.Equal(CompositeTransport.WifiUnreachableMessage, _composite.ErrorMessage);
    }

    /// <summary>After a failover the device did not answer, the board is tried
    /// again (the Mac's startWiFiRetry), on whichever path the coordinator
    /// has for it, here one at a new address.</summary>
    [Fact]
    public async Task AFailedFailoverKeepsTryingAndConnectsOnTheReplacementPath()
    {
        OnUsbWithWifi();
        _board.Silent = true;
        Unplug();
        await Until(() => Events().Contains("disconnected"));
        Assert.Equal(_board.Serial, _composite.WifiRetrySerial);
        var first = _wifi.PathFor(_board.Serial);

        // Back on the network at a new address.
        _wifi.Update(new[]
        {
            new WifiDiscoveredDevice("sn:" + _board.Serial, _board.Serial, null, "192.0.2.20", WifiTuning.DefaultPort, "Bench DSPi",
                1, null, null, null, true, null, new HashSet<WifiAdvertSource> { WifiAdvertSource.Discover }, TimeSpan.Zero,
                new WifiControlAdvert(false, null)),
        });
        Assert.NotSame(first, _wifi.PathFor(_board.Serial));
        _board.Silent = false;

        await Until(() => _device.IsConnected);
        Assert.True(_device.IsOverWifi);
        Assert.Equal("192.0.2.20", _composite.WifiHost);
        Assert.Equal(new[] { "connected:Usb", "disconnected", "connected:Wifi" }, Events());
        Assert.Null(_composite.WifiRetrySerial);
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
