using DSPiConsole.Core.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>Bluetooth as a link of the composite beside USB and Wi-Fi, with a
/// simulated radio: when the radio is used at all, finding devices, the
/// automatic connect, and the moves between the links. Port of the coordinator
/// and hub halves of the Mac's BLEControlTests.</summary>
public class CompositeBleTests : IDisposable
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, "Bench PC");
    private static readonly WifiClientIdentity Them = new(new byte[] { 2, 2, 2, 2, 2, 2, 2, 2 }, "Studio Mac");
    private const string Host = "192.0.2.10";

    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _board;
    private readonly BleFakeCentral _radio;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dspi-ble-{Guid.NewGuid():N}");
    private readonly WifiDeviceRecords _wifiRecords;
    private readonly BleDeviceRecords _records;
    private readonly HashSet<string> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private byte[] _token;
    private readonly FakeTransport _local = new();
    private readonly WifiLinkCoordinator _wifi;
    private readonly BleLinkCoordinator _ble;
    private readonly CompositeTransport _composite;
    private readonly DspDevice _device;
    private readonly List<string> _log = new();
    private readonly List<LinkChangeNotice> _notices = new();
    private int _bulkInvalidated, _centralsMade;
    private volatile bool _answering;

    private DSPiDeviceInfo UsbBoard => new(_board.Serial, $"vid_2E8B&pid_FEAA#{_board.Serial}");

    public CompositeBleTests()
    {
        Directory.CreateDirectory(_dir);
        _board = new WifiFakeDevice(_clock);
        _radio = new BleFakeCentral(_board);
        _token = _board.Token.ToArray();
        _wifiRecords = new WifiDeviceRecords(Path.Combine(_dir, "wifi.json"));
        _records = new BleDeviceRecords(Path.Combine(_dir, "ble.json"));
        _wifi = new WifiLinkCoordinator(_wifiRecords, s => _tokens.Contains(s), Me.ClientId, (serial, host, port, open) =>
            new WifiTransport(serial, host, port, _ => open ? new byte[WifiWire.TokenLength] : _token, Me,
                new UdpControlTuning { TelemetryEnabled = false, BusyRetryDelay = TimeSpan.Zero }, _board.Factory, _clock),
            now: () => _answering ? TimeSpan.Zero : TimeSpan.FromHours(1));
        _ble = new BleLinkCoordinator(_records, _ => _token, s => _tokens.Contains(s), Me,
            () => { _centralsMade++; return _radio; }, BleTuning.Link with { TelemetryEnabled = false }, _clock);
        _composite = new CompositeTransport(_local, new LinkTokenStore(Path.Combine(_dir, "link.dat")),
            (_, _) => throw new InvalidOperationException("no hubs here"))
        {
            ConnectWindow = TimeSpan.FromMilliseconds(1500), BluetoothConnectWindow = TimeSpan.FromMilliseconds(1500),
            WifiRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        _composite.AttachWifi(_wifi);
        _composite.AttachBluetooth(_ble);
        _composite.LinkNoticePosted += (_, n) => { lock (_notices) _notices.Add(n); };
        _device = new DspDevice(_composite);
        _device.DeviceConnected += (_, _) => { lock (_log) _log.Add("connected:" + _device.SelectedDeviceInfo?.Kind); };
        _device.DeviceDisconnected += (_, _) => { lock (_log) _log.Add("disconnected"); };
        _device.BulkInvalidated += (_, _) => Interlocked.Increment(ref _bulkInvalidated);
        _ble.Start();
    }

    public void Dispose()
    {
        _device.Dispose();
        _wifi.Dispose();
        _ble.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string[] Events() { lock (_log) return _log.ToArray(); }
    private string[] Notices() { lock (_notices) return _notices.Select(n => n.Text).ToArray(); }

    private void OnBluetooth(bool open = false)
    {
        if (!open) _tokens.Add(_board.Serial);
        _board.Open = open;
        _records.Save(new BleDeviceRecord
        {
            Serial = _board.Serial, Address = BleDeviceRecord.Format(BleFakeCentral.Address), Name = "Bench DSPi", ControlOn = true, OpenMode = open,
        });
    }

    private void OnWifi()
    {
        _tokens.Add(_board.Serial);
        _wifiRecords.Save(new WifiDeviceRecord { Serial = _board.Serial, LastHost = Host, Port = WifiTuning.DefaultPort, AdoptedAt = DateTimeOffset.UtcNow });
    }

    /// <summary>A discovery round that heard the board on the network.</summary>
    private void WifiAnswers(WifiHolder? holder = null)
    {
        _answering = true;
        _wifi.Update(new[]
        {
            new WifiDiscoveredDevice("sn:" + _board.Serial, _board.Serial, null, Host, WifiTuning.DefaultPort, "Bench DSPi",
                1, null, null, null, true, null, new HashSet<WifiAdvertSource> { WifiAdvertSource.Discover }, TimeSpan.Zero,
                new WifiControlAdvert(false, holder)),
        });
    }

    private void WifiQuiet()
    {
        _answering = false;
        _board.Silent = true;
        _wifi.Update(Array.Empty<WifiDiscoveredDevice>());
    }

    private static async Task Until(Func<bool> condition, string what, int ms = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting: " + what);
            await Task.Delay(10);
        }
    }

    private bool Over(DeviceLinkKind kind) => _device.IsConnected && _device.SelectedDeviceInfo?.Kind == kind;

    private async Task ConnectOverBluetooth()
    {
        OnBluetooth();
        _radio.Advertise();
        await Until(() => Over(DeviceLinkKind.Bluetooth), "a connect over Bluetooth");
    }

    private async Task ConnectOverWifi()
    {
        OnWifi();
        WifiAnswers();
        await Until(() => Over(DeviceLinkKind.Wifi), "a connect over Wi-Fi");
    }

    // ── When the radio is used ──

    [Fact]
    public void TheRadioIsLeftAloneUntilADeviceNeedsIt()
    {
        Assert.Equal(0, _centralsMade);
        // On, but with a token this PC does not hold, and then off.
        _records.Save(new BleDeviceRecord { Serial = _board.Serial, Address = BleDeviceRecord.Format(BleFakeCentral.Address), ControlOn = true });
        Assert.Equal(0, _centralsMade);
        Assert.Equal(BleAvailability.Unknown, _ble.Availability);
        _records.Remove(_board.Serial);

        OnBluetooth();
        Assert.Equal(1, _centralsMade);
        Assert.True(_radio.Scanning);
        _records.NoteRead(new BleDeviceRecord { Serial = _board.Serial, ControlOn = false });
        Assert.True(_radio.Disposed);
        Assert.Null(_ble.PathFor(_board.Serial));
        // The address is kept for when it is switched on again.
        Assert.Equal(BleFakeCentral.Address, _records.RecordFor(_board.Serial)!.AddressValue);
    }

    [Theory]
    [InlineData(BleAvailability.None)]
    [InlineData(BleAvailability.Off)]
    [InlineData(BleAvailability.Denied)]
    [InlineData(BleAvailability.Unknown)]
    public async Task WithNoUsableRadioNothingRunsAndTheOtherLinksWork(BleAvailability availability)
    {
        _radio.Become(availability);
        OnBluetooth();
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal((0, 0, 1), (_radio.ScanStarts, _radio.Connections, _radio.Refreshes));
        Assert.Empty(_ble.Reachable);
        Assert.Equal(availability, _ble.Availability);

        await ConnectOverWifi();
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        await Until(() => Over(DeviceLinkKind.Usb), "USB");
    }

    [Fact]
    public async Task TheRadioComingOnIsNoticedAndGoingOffDropsTheLink()
    {
        _radio.Become(BleAvailability.Off);
        OnBluetooth();
        Assert.False(_radio.Scanning);
        _radio.Become(BleAvailability.On);
        Assert.True(_radio.Scanning);
        _radio.Advertise();
        await Until(() => Over(DeviceLinkKind.Bluetooth), "a connect");
        _radio.Become(BleAvailability.Off);
        await Until(() => !_device.IsConnected, "the drop");
        Assert.False(_radio.Scanning);
        Assert.Empty(_ble.Reachable);
    }

    [Fact]
    public async Task ListeningGoesInRoundsAndRestsWhileConnected()
    {
        OnBluetooth();
        Assert.True(_radio.Scanning);
        _clock.Advance(BleTuning.ScanOn + TimeSpan.FromMilliseconds(1));
        Assert.False(_radio.Scanning);
        _clock.Advance(BleTuning.ScanOff);
        Assert.True(_radio.Scanning);
        _radio.Advertise();
        await Until(() => Over(DeviceLinkKind.Bluetooth), "a connect");
        int starts = _radio.ScanStarts;
        await Until(() => !_radio.Scanning, "the rest");
        for (int i = 0; i < 60; i++) _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(starts, _radio.ScanStarts);
        Assert.True(Over(DeviceLinkKind.Bluetooth));   // held by the keepalive
        Assert.True(_board.HeldOverBle);
    }

    // ── Finding devices ──

    [Fact]
    public void ADeviceOnBluetoothOnlyIsListedWhileItIsHeard()
    {
        OnBluetooth();
        Assert.Empty(_composite.AvailableDevices);
        _board.DropRequest = _ => true;
        _radio.Advertise();
        var entry = Assert.Single(_composite.AvailableDevices);
        Assert.Equal((DeviceLinkKind.Bluetooth, "Bench DSPi", "Connect over Bluetooth"), (entry.Kind, entry.RemoteName, entry.RouteLabel));
    }

    [Fact]
    public async Task AnUnknownAdvertiserIsAskedOnceWhoItIs()
    {
        // Bluetooth control on and a token here, but no address yet.
        _tokens.Add(_board.Serial);
        _records.Save(new BleDeviceRecord { Serial = _board.Serial, ControlOn = true });
        _radio.Advertise();
        await Until(() => _records.RecordFor(_board.Serial)?.AddressValue == BleFakeCentral.Address, "its address");
        Assert.Equal(1, _board.Count(WifiPacketType.Discover));
        Assert.All(_board.Requests(WifiPacketType.Discover), r => Assert.All(r.Request.Token, b => Assert.Equal(0, b)));
        Assert.Equal(0, _board.Claims);
    }

    [Fact]
    public async Task ANeighboursDeviceIsAskedOnceAndLeftAlone()
    {
        _tokens.Add("E46058388B1A2E2C");
        _records.Save(new BleDeviceRecord { Serial = "E46058388B1A2E2C", ControlOn = true });
        _radio.Advertise();
        await Until(() => _board.Count(WifiPacketType.Discover) == 1 && !_radio.Connected, "the question");
        for (int i = 0; i < 40; i++) { _clock.Advance(TimeSpan.FromSeconds(10)); _radio.Advertise(); }
        await Task.Delay(50);
        Assert.Equal(1, _radio.Connections);
        Assert.Null(_records.RecordFor(_board.Serial));
        Assert.Empty(_composite.AvailableDevices);
    }

    [Fact]
    public async Task AnOpenDeviceNobodySetUpHereIsOfferedButNotTaken()
    {
        _board.Open = true;
        _tokens.Add("E46058388B1A2E2C");
        _records.Save(new BleDeviceRecord { Serial = "E46058388B1A2E2C", ControlOn = true });
        _radio.Advertise();
        await Until(() => _ble.PathFor(_board.Serial) != null, "its path");
        await Until(() => !_radio.Connected, "the end of the question");
        _clock.Advance(TimeSpan.FromSeconds(16));
        _radio.Advertise();
        await Task.Delay(50);
        Assert.False(_device.IsConnected);
        Assert.Equal(DeviceLinkKind.Bluetooth, Assert.Single(_composite.AvailableDevices).Kind);
        _composite.SelectDevice(_composite.AvailableDevices[0]);
        await Until(() => Over(DeviceLinkKind.Bluetooth), "the pick");
    }

    // ── Refusals ──

    [Fact]
    public async Task ARefusedTokenIsSaidOnceAndNotRetried()
    {
        _token = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };
        OnBluetooth();
        _radio.Advertise();
        await Until(() => _ble.PathFor(_board.Serial)!.AccessProblem != null && !_radio.Connected, "the refusal");
        Assert.Equal(WifiAccessProblemKind.TokenRejected, _ble.PathFor(_board.Serial)!.AccessProblem!.Kind);
        int connections = _radio.Connections;
        for (int i = 0; i < 40; i++) { _clock.Advance(TimeSpan.FromSeconds(10)); _radio.Advertise(); }
        await Task.Delay(50);
        Assert.Equal(connections, _radio.Connections);
        Assert.Empty(_composite.AvailableDevices);

        // A new token replaces the path, and the device is found again.
        _token = _board.Token.ToArray();
        _ble.TokenChanged(_board.Serial);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _radio.Advertise();
        await Until(() => Over(DeviceLinkKind.Bluetooth), "a connect with the new token");
    }

    [Fact]
    public async Task ADeviceSomeoneElseHoldsIsMarkedAndTakenOnlyOnRequest()
    {
        var other = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Them,
            new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
        other.Connect();
        Assert.True(other.IsConnected);

        OnBluetooth();
        _radio.Advertise();
        await Until(() => _composite.AvailableDevices.Count == 1 && _composite.AvailableDevices[0].InUseBy != null, "the mark");
        Assert.False(_device.IsConnected);
        Assert.Equal("Studio Mac", _composite.AvailableDevices[0].InUseBy);
        Assert.False(_radio.Connected);   // a refused link does not keep the device's one connection
        Assert.Equal(0, _board.Takeovers);

        _composite.SelectDevice(_composite.AvailableDevices[0]);
        await Until(() => _composite.WifiConflict != null, "the conflict");
        Assert.Equal(0, _board.Takeovers);
        _composite.TakeWifiControl(_board.Serial);
        await Until(() => Over(DeviceLinkKind.Bluetooth), "the take");
        Assert.Equal(1, _board.Takeovers);
        Assert.False(other.IsConnected);
        other.Dispose();
    }

    // ── Reconnecting ──

    [Fact]
    public async Task ADropIsShownAtOnceAndTheNextAdvertisementReconnects()
    {
        await ConnectOverBluetooth();
        _radio.InRange = false;
        _radio.Drop();
        await Until(() => !_device.IsConnected, "the drop");
        Assert.Equal(new[] { "connected:Bluetooth", "disconnected" }, Events());
        int connections = _radio.Connections;
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(connections, _radio.Connections);   // nothing is tried blindly
        _radio.InRange = true;
        await Until(() => { _clock.Advance(TimeSpan.FromSeconds(1)); _radio.Advertise(); return Over(DeviceLinkKind.Bluetooth); }, "the return");
    }

    [Fact]
    public async Task AFailedConnectIsNotRepeatedAtEveryAdvertisement()
    {
        OnBluetooth();
        _board.DropRequest = _ => true;   // connects, and never answers
        _radio.Advertise();
        await Until(() => _radio.Connections == 1, "the attempt");
        await Until(() => !_radio.Connected, "its end");
        for (int i = 0; i < 10; i++) { _clock.Advance(TimeSpan.FromSeconds(2)); _radio.Advertise(); await Task.Delay(5); }
        Assert.Equal(1, _radio.Connections);
    }

    [Fact]
    public async Task QuitSaysByeOverBluetooth()
    {
        await ConnectOverBluetooth();
        _composite.ReleaseWifiForQuit();
        Assert.Equal(1, _board.Releases);
        _radio.Advertise();
        await Task.Delay(50);
        Assert.False(_radio.Connected);
    }

    // ── Moves ──

    [Fact]
    public async Task WifiLostContinuesOverBluetoothAndTheGapIsShown()
    {
        OnBluetooth();
        await ConnectOverWifi();
        _radio.Advertise();
        WifiQuiet();
        _clock.Advance(TimeSpan.FromSeconds(11));
        await Until(() => Over(DeviceLinkKind.Bluetooth), "the move");
        await Until(() => Notices().Length == 1, "the notice");
        // Nothing can be changed in the gap, so no change is lost in it.
        Assert.Equal(new[] { "connected:Wifi", "disconnected", "connected:Bluetooth" }, Events());
        Assert.Equal(LinkChangeNotice.WifiToBluetooth.Text, Notices()[0]);
        Assert.Equal(0, _board.Takeovers);
        Assert.True(_board.HeldOverBle);
    }

    /// <summary>However long the other link takes, the device shows as
    /// disconnected for all of it: a write then is refused, not swallowed.</summary>
    [Fact]
    public async Task WhileTheOtherLinkIsTriedTheDeviceIsShownDisconnected()
    {
        OnBluetooth();
        await ConnectOverWifi();
        _radio.Advertise();
        _board.DropRequest = _ => true;   // connects over Bluetooth, and does not answer yet
        WifiQuiet();
        _clock.Advance(TimeSpan.FromSeconds(11));
        await Until(() => _radio.Connections == 1, "the attempt");
        Assert.False(_device.IsConnected);
        Assert.Equal(LinkStatus.NoDevice, WriteGain(1, 5));
        Assert.Equal("Lost contact with the device over Wi-Fi. Trying Bluetooth instead.", _composite.ErrorMessage);
        await Until(() => !_radio.Connected, "its end");
        Assert.False(_device.IsConnected);
        Assert.Empty(Notices());
    }

    [Fact]
    public async Task BluetoothDroppingDuringTheMoveToWifiIsShown()
    {
        OnWifi();
        _board.Silent = true;
        await ConnectOverBluetooth();
        _board.Silent = false;
        _board.DropRequest = _ => true;
        WifiAnswers();
        await Until(() => _wifi.PathFor(_board.Serial)!.Link.Engine.DatagramsSent > 0, "the attempt");
        _radio.Drop();
        await Until(() => !_device.IsConnected, "the drop");
        _board.DropRequest = null;
        _clock.AdvanceMs(500);   // the resend
        await Until(() => Over(DeviceLinkKind.Wifi), "Wi-Fi");
        Assert.Equal(new[] { "connected:Bluetooth", "disconnected", "connected:Wifi" }, Events());
    }

    /// <summary>What refused this PC over Bluetooth has let go since: Wi-Fi
    /// having connected shows that, so Bluetooth can stand in again.</summary>
    [Fact]
    public async Task AnOldRefusalOverBluetoothDoesNotStopItFromTakingOver()
    {
        var other = new WifiTransport(_board.Serial, Host, WifiTuning.DefaultPort, _ => _board.Token, Them,
            new UdpControlTuning { TelemetryEnabled = false }, _board.Factory, _clock);
        other.Connect();
        OnBluetooth();
        _radio.Advertise();
        await Until(() => _composite.AvailableDevices.Count == 1, "the entry");
        _composite.SelectDevice(_composite.AvailableDevices[0]);
        await Until(() => _composite.WifiConflict != null, "the refusal");
        other.Dispose();

        OnWifi();
        WifiAnswers();
        _composite.SelectDevice(_composite.AvailableDevices[0]);
        await Until(() => Over(DeviceLinkKind.Wifi), "Wi-Fi");
        Assert.Null(_composite.WifiConflict);
        Assert.Null(_ble.PathFor(_board.Serial)!.AccessProblem);

        _radio.Advertise();
        WifiQuiet();
        _clock.Advance(TimeSpan.FromSeconds(11));
        await Until(() => Over(DeviceLinkKind.Bluetooth), "Bluetooth taking over");
    }

    [Fact]
    public async Task WifiLostWithBluetoothOutOfRangeDisconnectsAndBluetoothTakesOverLater()
    {
        OnBluetooth();
        await ConnectOverWifi();
        _radio.InRange = false;
        WifiQuiet();
        _clock.Advance(TimeSpan.FromSeconds(30));
        await Until(() => !_device.IsConnected, "the drop");
        _radio.InRange = true;
        await Until(() => { _clock.Advance(TimeSpan.FromSeconds(1)); _radio.Advertise(); return Over(DeviceLinkKind.Bluetooth); }, "the takeover");
    }

    [Fact]
    public async Task WifiAnsweringTakesOverFromBluetoothInPlace()
    {
        OnWifi();
        _board.Silent = true;
        await ConnectOverBluetooth();
        _board.Silent = false;
        WifiAnswers();
        await Until(() => Over(DeviceLinkKind.Wifi), "the move");
        await Until(() => Notices().Length == 1, "the notice");
        Assert.Equal(LinkChangeNotice.BackOnWifi.Text, Notices()[0]);
        Assert.Equal(new[] { "connected:Bluetooth" }, Events());
        await Until(() => !_radio.Connected, "Bluetooth let go");
        Assert.False(_board.HeldOverBle);
        Assert.NotNull(_board.HolderPort);
        Assert.Equal((0, 0), (_board.Takeovers, _board.InUseAnswers));
    }

    [Fact]
    public async Task WritesDuringAMoveAllArriveOnce()
    {
        OnWifi();
        _board.Silent = true;
        await ConnectOverBluetooth();
        _board.Silent = false;
        var gain = VC.ROUTE.OUTPUT_GAIN;
        var results = new List<LinkStatus>();
        bool stop = false;
        var writer = Task.Run(() =>
        {
            for (int i = 0; !Volatile.Read(ref stop); i++)
                results.Add(_composite.ControlOutAndWait(gain.Number, 1, gain.WIndex(0), BitConverter.GetBytes(i)));
        });
        await Task.Delay(20);
        WifiAnswers();
        await Until(() => Over(DeviceLinkKind.Wifi) && !_radio.Connected, "the move");
        await Task.Delay(20);
        Volatile.Write(ref stop, true);
        await writer;
        Assert.All(results, r => Assert.Equal(LinkStatus.Ok, r));
        var values = _board.SetsRun.Where(s => s.Command == gain).Select(s => BitConverter.ToInt32(s.Payload)).ToList();
        Assert.Equal(Enumerable.Range(0, results.Count), values);
    }

    private LinkStatus WriteGain(ushort output, int value) => _composite.ControlOutAndWait(
        VC.ROUTE.OUTPUT_GAIN.Number, output, VC.ROUTE.OUTPUT_GAIN.WIndex(0), BitConverter.GetBytes(value));

    /// <summary>A slider sends each step from its own thread. The move fails
    /// all those waiting together, and they are sent again in any order: the
    /// board must end on the newest, for each control.</summary>
    [Fact]
    public async Task ADragAcrossAMoveEndsOnItsNewestValue()
    {
        OnWifi();
        _board.Silent = true;
        await ConnectOverBluetooth();
        _board.Silent = false;
        var hold = new ManualResetEventSlim();
        var paused = new ManualResetEventSlim();
        _board.DropRequest = q =>
        {
            if (q.Type != WifiPacketType.Hello) return false;
            paused.Set();   // Wi-Fi is being tried: the writes below wait
            return !hold.IsSet;
        };
        WifiAnswers();
        Assert.True(paused.Wait(5000));

        const int steps = 24;
        var writers = new List<Task<LinkStatus>>();
        for (int i = 1; i <= steps; i++)
            foreach (ushort output in new ushort[] { 1, 2 })
            {
                int value = i * 10 + output;
                var started = new ManualResetEventSlim();
                writers.Add(Task.Factory.StartNew(() => { started.Set(); return WriteGain(output, value); }, TaskCreationOptions.LongRunning));
                started.Wait();
                await Task.Delay(1);   // in the order they were made
            }
        // Not a plain value, so each one goes, in order.
        var latencies = new byte[] { 1, 2, 3, 1, 2, 3 };
        foreach (byte latency in latencies)
        {
            writers.Add(Task.Factory.StartNew(() => _composite.ControlOutAndWait(VC.OUTPUT.LATENCY.Number, 0,
                VC.OUTPUT.LATENCY.WIndex(0), new[] { latency }), TaskCreationOptions.LongRunning));
            await Task.Delay(20);
        }
        hold.Set();
        await Until(() => { _clock.AdvanceMs(20); return Over(DeviceLinkKind.Wifi); }, "the move");
        Assert.All(await Task.WhenAll(writers), r => Assert.Equal(LinkStatus.Ok, r));

        var run = _board.SetsRun.Where(s => s.Command == VC.ROUTE.OUTPUT_GAIN)
            .Select(s => (WValue: s.Value, Value: BitConverter.ToInt32(s.Payload))).ToList();
        foreach (ushort output in new ushort[] { 1, 2 })
        {
            var values = run.Where(r => r.WValue == output).Select(r => r.Value).ToList();
            Assert.Equal(steps * 10 + output, values[^1]);
            Assert.Equal(values.Order(), values);
        }
        Assert.Equal(latencies, _board.SetsRun.Where(s => s.Command == VC.OUTPUT.LATENCY).Select(s => s.Payload[0]));
        Assert.Equal(new[] { "connected:Bluetooth" }, Events());
    }

    [Fact]
    public async Task AFailedMoveToWifiStaysOnBluetoothAndWaits()
    {
        OnWifi();
        _board.Silent = true;
        await ConnectOverBluetooth();
        WifiAnswers();   // heard in the round, but its control port does not answer
        await Until(() => _wifi.PathFor(_board.Serial)!.Link.Engine.IsRunning, "the attempt");
        // Held back during it, not lost.
        var write = Task.Run(() => _composite.ControlOutAndWait(VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), new byte[4]));
        await Until(() => write.IsCompleted, "a write over Bluetooth again");
        Assert.Equal(LinkStatus.Ok, await write);
        Assert.True(Over(DeviceLinkKind.Bluetooth));
        int sent = _wifi.PathFor(_board.Serial)!.Link.Engine.DatagramsSent;
        WifiAnswers();
        await Task.Delay(50);
        Assert.Equal(sent, _wifi.PathFor(_board.Serial)!.Link.Engine.DatagramsSent);   // cooling down
        Assert.Equal(new[] { "connected:Bluetooth" }, Events());
        Assert.Empty(Notices());
    }

    [Fact]
    public async Task BluetoothLostContinuesOverWifiWhenItAnswers()
    {
        await ConnectOverBluetooth();
        _board.Silent = true;
        OnWifi();
        WifiAnswers();
        await Task.Delay(50);
        _board.Silent = false;
        _radio.InRange = false;
        _radio.Drop();
        await Until(() => Over(DeviceLinkKind.Wifi), "Wi-Fi");
    }

    /// <summary>Plugged in while the connection over Bluetooth is still being
    /// announced (its commands are being read): neither waits for the other,
    /// and what the view model hears last is USB.</summary>
    [Fact]
    public async Task UsbPluggedInWhileBluetoothConnectsTakesOver()
    {
        OnBluetooth();
        int unanswered = 0;
        _board.DropRequest = q => _composite.IsWifiActive && Interlocked.Increment(ref unanswered) > 0;
        _radio.Advertise();
        await Until(() => Volatile.Read(ref unanswered) > 0, "the first read");
        Assert.False(_device.IsConnected);

        _local.List(UsbBoard);
        var plugged = Task.Run(() => _local.Connect(UsbBoard));
        Assert.Same(plugged, await Task.WhenAny(plugged, Task.Delay(5000)));
        await Until(() => Over(DeviceLinkKind.Usb), "USB");
        Assert.Single(Events());
        Assert.Equal(DeviceLinkKind.Usb, _device.SelectedDeviceInfo!.Kind);
    }

    [Fact]
    public async Task UsbTakesOverFromBluetoothInPlace()
    {
        await ConnectOverBluetooth();
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        await Until(() => Over(DeviceLinkKind.Usb), "USB");
        Assert.Equal(new[] { "connected:Bluetooth" }, Events());
        await Until(() => !_radio.Connected, "Bluetooth let go");
        Assert.Contains(LinkChangeNotice.BackOnUsb.Text, Notices());
        Assert.Equal(DeviceLinkKind.Usb, Assert.Single(_composite.AvailableDevices).Kind);
    }

    [Fact]
    public async Task UnpluggedUsbIsFoundAgainOverBluetooth()
    {
        OnBluetooth();
        _local.List(UsbBoard);
        _local.Connect(UsbBoard);
        _radio.Advertise();
        Assert.True(Over(DeviceLinkKind.Usb));
        _local.List();
        _local.Drop();
        await Until(() => !_device.IsConnected, "the unplug");
        await Until(() => { _clock.Advance(TimeSpan.FromSeconds(1)); _radio.Advertise(); return Over(DeviceLinkKind.Bluetooth); }, "the reconnect");
    }

    [Fact]
    public async Task ADeviceOnBothLinksIsListedOnceAndAPickTriesBoth()
    {
        OnBluetooth();
        OnWifi();
        _board.DropRequest = r => true;
        _radio.Advertise();
        WifiAnswers();
        await Until(() => !_radio.Connected && _radio.Connections == 1, "the automatic attempts end", 8000);
        var entry = Assert.Single(_composite.AvailableDevices);
        Assert.Equal(DeviceLinkKind.Wifi, entry.Kind);
        await Task.Delay(1700);

        _board.DropRequest = null;
        _board.Silent = true;   // Wi-Fi answers discovery only
        _clock.Advance(TimeSpan.FromSeconds(16));
        _radio.Advertise();
        var pick = Task.Run(() => _composite.SelectDevice(entry));
        await Until(() => { _clock.AdvanceMs(100); return Over(DeviceLinkKind.Bluetooth); }, "the pick over Bluetooth", 8000);
        await pick;
    }

    // ── Records and the log ──

    [Fact]
    public async Task TheLogHoldsNoTokenAndNoAddress()
    {
        var path = Path.Combine(_dir, "link.log");
        LinkLog.Path = path;
        try
        {
            await ConnectOverBluetooth();
            _radio.Drop();
            await Until(() => !_device.IsConnected, "the drop");
            _token = new byte[] { 0x9A, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA1, 0xA2 };
            _ble.TokenChanged(_board.Serial);
            _clock.Advance(TimeSpan.FromSeconds(16));
            _radio.Advertise();
            await Until(() => _ble.PathFor(_board.Serial)!.AccessProblem != null, "the refusal");
        }
        finally { LinkLog.Path = null; }
        var text = File.ReadAllText(path).Replace("-", "").Replace(":", "").Replace(" ", "");
        Assert.Contains("bluetooth", text);
        foreach (var secret in new[] { _token, _board.Token, Convert.FromHexString(BleDeviceRecord.Format(BleFakeCentral.Address)) })
            Assert.DoesNotContain(Convert.ToHexString(secret), text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnAddressBelongsToOneDevice()
    {
        OnBluetooth();
        _records.Save(new BleDeviceRecord { Serial = "E46058388B1A2E2C", Address = BleDeviceRecord.Format(BleFakeCentral.Address), ControlOn = true });
        Assert.Null(_records.RecordFor(_board.Serial)!.Address);
        var again = new BleDeviceRecords(Path.Combine(_dir, "ble.json"));
        Assert.Equal("E46058388B1A2E2C", again.RecordAt(BleFakeCentral.Address)!.Serial);
        Assert.Equal("Bench DSPi", again.RecordFor(_board.Serial)!.Name);
    }
}
