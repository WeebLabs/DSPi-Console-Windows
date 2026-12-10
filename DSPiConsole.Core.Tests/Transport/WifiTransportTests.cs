using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The IDspTransport over one Wi-Fi device: the probe, the request
/// mapping, wired-only refusals, chunked bulk, attribution and the holder
/// conflicts. Port of the transport half of the Mac's WiFiTransportTests,
/// WiFiCapabilityTests and WiFiControlHolderTests.</summary>
public class WifiTransportTests
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, "Bench PC");
    private static readonly WifiClientIdentity Them = new(new byte[] { 2, 2, 2, 2, 2, 2, 2, 2 }, "Studio Mac");
    private const ushort Iface = 2;

    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _device;

    public WifiTransportTests() => _device = new WifiFakeDevice(_clock);

    private WifiTransport Transport(WifiClientIdentity? identity = null, Func<string, byte[]?>? tokens = null, bool connect = true)
    {
        var t = new WifiTransport(_device.Serial, "192.0.2.10", WifiTuning.DefaultPort, tokens ?? (_ => _device.Token),
            identity ?? Me, new UdpControlTuning { TelemetryEnabled = false, BusyRetryDelay = TimeSpan.Zero }, _device.Factory, _clock);
        if (connect) t.Connect();
        return t;
    }

    [Fact]
    public void ConnectProbesAndReportsConnected()
    {
        var t = Transport(connect: false);
        DSPiDeviceInfo? connected = null;
        t.Connected += (_, d) => connected = d;
        Assert.Equal(VendorProtocolState.Unknown, t.Protocol);
        t.Connect();
        Assert.True(t.IsConnected);
        Assert.Equal(VendorProtocolState.Paged, t.Protocol);
        Assert.Equal(VendorProtocolVersion.Major, t.ProtocolInfo!.Value.Major);
        Assert.Equal(_device.Serial, connected!.Serial);
        Assert.Equal("wifi://192.0.2.10:43715", connected.DevicePath);
        Assert.Equal("192.0.2.10:43715", t.Endpoint);
        Assert.Equal(WifiLiveness.Online, t.Liveness);
        Assert.Equal("Bench DSPi", t.Link.Identity!.BoardName);
        // Capabilities came from the board's own SYS.PAGE_COMMANDS, read once.
        Assert.True(t.Capabilities!.Implements(VC.RADIO.TELEMETRY, get: false));
        int reads = _device.Count(VC.SYS.PAGE_COMMANDS);
        t.Link.PrepareCapabilities();
        Assert.Equal(reads, _device.Count(VC.SYS.PAGE_COMMANDS));
        // The probe is SYS.PROTOCOL_INFO, the first request after HELLO.
        Assert.Equal(VC.SYS.PROTOCOL_INFO, _device.Log.First(r => r.Request.Type == WifiPacketType.Get).Command);
    }

    [Fact]
    public void NothingPagedGoesBeforeTheProbe()
    {
        _device.Silent = true;
        var t = Transport(connect: false);
        Assert.Equal(LinkStatus.NoDevice, t.ControlOut(VC.ROUTE.MASTER_VOLUME.Number, 0, VC.ROUTE.MASTER_VOLUME.WIndex(Iface), new byte[4]));
        Assert.Empty(_device.Log);
    }

    [Fact]
    public void SerialMismatchIsNotConnected()
    {
        _device.Serial = "FEDCBA9876543210";
        var t = new WifiTransport("0123456789ABCDEF", "h", 1, _ => _device.Token, Me,
            new UdpControlTuning { TelemetryEnabled = false }, _device.Factory, _clock);
        t.Connect();
        Assert.False(t.IsConnected);
        Assert.Equal("A different DSPi answered at this address.", t.ErrorMessage);
    }

    [Fact]
    public void ControlInAndOutMapToGetAndSet()
    {
        var t = Transport();
        var cmd = VC.ROUTE.MASTER_VOLUME;
        Assert.Equal(LinkStatus.Ok, t.ControlOut(cmd.Number, 3, cmd.WIndex(Iface), new byte[] { 1, 2, 3, 4 }));
        var set = Assert.Single(_device.SetsRun);
        Assert.Equal((cmd, (ushort)3), (set.Command, set.Value));
        var wire = _device.Requests(WifiPacketType.Set).Last().Request;
        Assert.Equal(cmd.Page << 8, wire.WIndex);
        _device.GetReplies[cmd] = v => new byte[] { 9, 8, 7, 6, 5 };
        Assert.Equal(LinkStatus.Ok, t.ControlIn(cmd.Number, 0, cmd.WIndex(Iface), 4, out var data));
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, data);
    }

    [Fact]
    public void DeviceRefusalsComeBackAsTheirStatus()
    {
        var t = Transport();
        _device.SetStatus[VC.ROUTE.MASTER_VOLUME] = (byte)LinkStatus.VcValue;
        Assert.Equal(LinkStatus.VcValue, t.ControlOut(VC.ROUTE.MASTER_VOLUME.Number, 0, VC.ROUTE.MASTER_VOLUME.WIndex(Iface), new byte[4]));
    }

    [Fact]
    public void EveryWiredOnlyCommandIsRefusedLocallyWithoutADatagram()
    {
        var t = Transport();
        int before = _device.Log.Count;
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasSet && WifiWire.IsRefusedOverWifi(i.Command, isSet: true)))
            Assert.Equal(LinkStatus.VcBlocked, t.ControlOut(info.Command.Number, 0, info.Command.WIndex(Iface), new byte[Math.Max(1, info.SetMin)]));
        Assert.Equal(LinkStatus.VcBlocked, t.ControlIn(VC.MEAS.RTA_BANDS_ALL.Number, 0, VC.MEAS.RTA_BANDS_ALL.WIndex(Iface), 64, out _));
        Assert.Equal(before, _device.Log.Count);
    }

    [Fact]
    public void OutputPinSetsGoToTheDevice()
    {
        var t = Transport();
        foreach (var cmd in new[] { VC.OUTPUT.PIN, VC.OUTPUT.PIN_R, VC.OUTPUT.ADAT_TX_PIN })
            Assert.Equal(LinkStatus.Ok, t.ControlOut(cmd.Number, 0, cmd.WIndex(Iface), new byte[] { 6 }));
        Assert.Equal(3, _device.SetsRun.Count);
    }

    [Fact]
    public void BulkReadInTwelveChunks()
    {
        var t = Transport();
        var blob = t.ReadBulkParams();
        Assert.Equal(_device.Blob, blob);
        Assert.Equal(12, _device.Count(VC.STORE.ALL_PARAMS_CHUNK));
        Assert.All(_device.Requests(WifiPacketType.Get).Where(r => r.Command == VC.STORE.ALL_PARAMS_CHUNK),
            r => Assert.True(r.Request.WLength <= 512));
    }

    [Fact]
    public void BulkReadThroughControlInOfTheWholeBlob()
    {
        var t = Transport();
        Assert.Equal(LinkStatus.Ok, t.ControlIn(VC.STORE.ALL_PARAMS.Number, 0, VC.STORE.ALL_PARAMS.WIndex(Iface), 8192, out var blob));
        Assert.Equal(_device.Blob, blob);
        Assert.Equal(0, _device.Count(VC.STORE.ALL_PARAMS));
    }

    [Fact]
    public void BulkReadRestartsWhenTheFinalReplyIsLost()
    {
        var t = Transport();
        int finals = 0;
        _device.DropReply = q => q.Command == VC.STORE.ALL_PARAMS_CHUNK && q.WValue == 11 * 512 && ++finals == 1;
        byte[]? blob = null;
        var task = Task.Run(() => blob = t.ReadBulkParams());
        // Let the resend of the final chunk go out.
        while (!task.IsCompleted)
        {
            _clock.AdvanceMs(50);
            Thread.Sleep(1);
        }
        Assert.Equal(_device.Blob, blob);
        // 12 chunks, one resend answered VC_ERR_STATE, then 12 again.
        Assert.Equal(25, _device.Count(VC.STORE.ALL_PARAMS_CHUNK));
    }

    [Fact]
    public void BulkReadRetriesABusyChunk()
    {
        var t = Transport();
        _device.BusyChunks = 2;
        Assert.Equal(_device.Blob, t.ReadBulkParams());
        Assert.Equal(14, _device.Count(VC.STORE.ALL_PARAMS_CHUNK));
    }

    [Fact]
    public void BulkSetIsReassembled()
    {
        var t = Transport();
        var blob = WifiFakeDevice.MakeBlob(5920);
        blob[100] = 0x5A;
        Assert.Equal(LinkStatus.Ok, t.ControlOut(VC.STORE.ALL_PARAMS.Number, 0, VC.STORE.ALL_PARAMS.WIndex(Iface), blob));
        Assert.Equal(blob, _device.AppliedBlob);
        Assert.Equal(12, _device.Requests(WifiPacketType.Set).Count(r => r.Command == VC.STORE.ALL_PARAMS_CHUNK));
    }

    [Fact]
    public void NotificationsAreAttributedToOurOwnUdpWrites()
    {
        var t = Transport();
        var seen = new List<LinkNotification>();
        t.NotificationReceived += (_, n) => seen.Add(n);
        // PARAM_CHANGED with source UDP (10) at offset 8: ours.
        _device.SendNotification(new byte[] { 0x02, 0x02, 0, 0, 0, 0, 0, 0, WifiTransport.ParamSourceUdp });
        // Source HOST_SET (1): a USB host, not us.
        _device.SendNotification(new byte[] { 0x02, 0x02, 0, 0, 0, 0, 0, 0, 1 });
        Assert.Equal(2, seen.Count);
        Assert.True(t.IsOwnWrite(seen[0].Origin));
        Assert.False(t.IsOwnWrite(seen[1].Origin));
    }

    [Fact]
    public void InUseIsReportedAsAHolderConflictNamingTheHolder()
    {
        var holder = Transport(Them);
        Assert.True(holder.IsConnected);
        var t = Transport(connect: false);
        WifiAccessProblem? conflict = null;
        t.HolderConflict += (_, p) => conflict = p;
        t.Connect();
        Assert.False(t.IsConnected);
        Assert.Equal(WifiAccessProblemKind.InUse, conflict!.Kind);
        Assert.Equal("Studio Mac", conflict.HolderName);
        Assert.Equal("This DSPi is in use by Studio Mac.", t.ErrorMessage);
        Assert.Equal(WifiLiveness.Offline, t.Liveness);
    }

    [Fact]
    public void TakenIsTerminalAndNothingReconnects()
    {
        var t = Transport();
        bool disconnected = false;
        t.Disconnected += (_, _) => disconnected = true;
        WifiAccessProblem? conflict = null;
        t.HolderConflict += (_, p) => conflict = p;
        var other = Transport(Them, connect: false);
        other.Link.TakeControl();
        other.Connect();
        Assert.True(other.IsConnected);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, conflict!.Kind);
        Assert.Equal("Disconnected because Studio Mac took control of this DSPi.", t.ErrorMessage);
        Assert.True(disconnected);
        int myPort = _device.Log[0].ClientPort;
        int before = _device.Log.Count(r => r.ClientPort == myPort);
        t.MarkDisconnected();
        _clock.AdvanceMs(30_000);
        Thread.Sleep(50);
        Assert.Equal(before, _device.Log.Count(r => r.ClientPort == myPort));
        Assert.Equal(LinkStatus.NoDevice, t.ControlOut(VC.ROUTE.MASTER_VOLUME.Number, 0, VC.ROUTE.MASTER_VOLUME.WIndex(Iface), new byte[4]));
    }

    [Fact]
    public void TakeControlTakesItBack()
    {
        var holder = Transport(Them);
        var t = Transport();
        Assert.False(t.IsConnected);
        bool connected = false;
        t.Connected += (_, _) => connected = true;
        t.Link.TakeControl();
        t.Connect();
        Assert.True(connected);
        Assert.True(t.IsConnected);
        Assert.Equal("Bench PC", _device.HolderName);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, holder.AccessProblem!.Kind);
    }

    [Fact]
    public void ByeReleasesControl()
    {
        var t = Transport();
        bool disconnected = false;
        t.Disconnected += (_, _) => disconnected = true;
        t.Bye();
        Assert.Single(_device.Requests(WifiPacketType.Bye));
        Assert.Null(_device.HolderPort);
        Assert.True(disconnected);
        Assert.False(t.IsConnected);
    }

    [Fact]
    public void OpenModeWorksWithNoToken()
    {
        _device.Open = true;
        var t = Transport(tokens: _ => null);
        Assert.True(t.IsConnected);
        Assert.All(_device.Log, r => Assert.All(r.Request.Token, b => Assert.Equal(0, b)));
    }

    [Fact]
    public void DisplayReadsArePollsSentOnce()
    {
        var t = Transport();
        _device.DropReply = q => q.Command == VC.MEAS.LEVELS;
        LinkStatus status = LinkStatus.Ok;
        var task = Task.Run(() => status = t.ControlIn(VC.MEAS.LEVELS.Number, 0, VC.MEAS.LEVELS.WIndex(Iface), 40, out _));
        while (!task.IsCompleted) { _clock.AdvanceMs(50); Thread.Sleep(1); }
        Assert.Equal(LinkStatus.Timeout, status);
        Assert.Equal(1, _device.Count(VC.MEAS.LEVELS));
    }

    [Fact]
    public void AttributedOriginOffsets()
    {
        Assert.Equal((ushort)1, WifiTransport.AttributedOrigin(new byte[] { 2, 0x03, 0, 0, 2 }, 1));
        Assert.Equal((ushort)0, WifiTransport.AttributedOrigin(new byte[] { 2, 0x03, 0, 0, 1 }, 1));
        Assert.Equal((ushort)1, WifiTransport.AttributedOrigin(new byte[] { 2, 0x10, 0, 0, 0, 10 }, 1));
        Assert.Equal((ushort)0, WifiTransport.AttributedOrigin(new byte[] { 2, 0x55, 0, 0, 10, 10, 10, 10, 10 }, 1));
    }
}
