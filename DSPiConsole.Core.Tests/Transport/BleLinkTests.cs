using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The fragments of the firmware's ble_control_spec.md, and the packet
/// engine and device link over a simulated Bluetooth connection. Port of the
/// engine half of the Mac's BLEControlTests and of BLEWriteLagTests.</summary>
public class BleLinkTests
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 }, "Console");

    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _board;
    private readonly BleFakeCentral _central;

    public BleLinkTests()
    {
        _board = new WifiFakeDevice(_clock);
        _central = new BleFakeCentral(_board);
    }

    private UdpControlLink Engine(UdpControlTuning? tuning = null) => new(
        () => new BleCarrier(() => _central.Connection(BleFakeCentral.Address)), _board.Token, Me, tuning ?? BleTuning.Link, _clock);

    private WifiDeviceLink Device(byte[]? token = null) => new(_board.Serial, new UdpControlLink(
        () => new BleCarrier(() => _central.Connection(BleFakeCentral.Address)), token ?? _board.Token, Me,
        BleTuning.Link with { TelemetryEnabled = false }, _clock), _clock);

    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    // ── Fragments (spec 9.6 to 9.8) ──

    [Fact]
    public void ARequestIsOneFragmentAtTheFullMtuAndTwoAtTheSmallest()
    {
        var request = Hex("A5 02 01 00 00 00 00 00 00 00 00 00 20 00 00 00 00 01 07 00");
        Assert.Equal(new[] { Hex("C0 A5 02 01 00 00 00 00 00 00 00 00 00 20 00 00 00 00 01 07 00") }, BleWire.Fragments(request, BleWire.FragmentData(247)));
        var two = BleWire.Fragments(request, BleWire.FragmentData(23));
        Assert.Equal(2, two.Count);
        Assert.Equal(20, two[0].Length);
        Assert.Equal(0x80, two[0][0]);
        Assert.Equal(Hex("41 00"), two[1]);
    }

    [Fact]
    public void AHelloIsThreeWritesAtTheSmallestMtu()
    {
        var hello = new WifiRequest(WifiPacketType.Hello, 2, new byte[8], 0, 0, 0, 33, Me.HelloPayload(take: false)).Encode();
        var f = BleWire.Fragments(hello, BleWire.FragmentData(23));
        Assert.Equal(Hex("80 A5 20 02 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 21"), f[0]);
        Assert.Equal(Hex("01 00 11 22 33 44 55 66 77 88 43 6F 6E 73 6F 6C 65 00 00 00"), f[1]);
        Assert.Equal(Hex("42 000000000000000000000000000000"), f[2]);
    }

    [Theory]
    [InlineData(23, new byte[] { 0x80, 1, 2, 3, 4, 0x45 })]
    [InlineData(247, new byte[] { 0xC0 })]
    public void AReplyIsPutBackTogether(int mtu, byte[] headers)
    {
        var message = Enumerable.Range(0, 105).Select(i => (byte)i).ToArray();
        var fragments = BleWire.Fragments(message, BleWire.FragmentData(mtu));
        Assert.Equal(headers, fragments.Select(f => f[0]));
        var r = new BleReassembler();
        foreach (var f in fragments.SkipLast(1)) Assert.Null(r.Add(f));
        Assert.Equal(message, r.Add(fragments[^1]));
    }

    [Fact]
    public void AGapOrAnOversizeMessageIsDiscardedAndTheNextOneIsRead()
    {
        var message = Enumerable.Range(0, 60).Select(i => (byte)i).ToArray();
        var f = BleWire.Fragments(message, 19);
        var r = new BleReassembler();
        r.Add(f[0]);
        Assert.Null(r.Add(f[2]));
        Assert.Null(r.Add(f[3]));
        // A first fragment cuts off whatever was being gathered.
        r.Add(f[0]);
        foreach (var x in f.SkipLast(1)) Assert.Null(r.Add(x));
        Assert.Equal(message, r.Add(f[^1]));

        foreach (var x in BleWire.Fragments(new byte[BleWire.MaxMessage + 1], 19)) Assert.Null(r.Add(x));
        Assert.Null(r.Add(Array.Empty<byte>()));
        Assert.Equal(new byte[] { 9 }, r.Add(new byte[] { 0xC0, 9 }));
    }

    [Fact]
    public void AnOversizeRequestIsNotSent()
    {
        var carrier = new BleCarrier(() => _central.Connection(BleFakeCentral.Address));
        carrier.Open(() => { }, _ => { }, _ => { });
        carrier.Send(new byte[BleWire.MaxMessage + 1]);
        Assert.Empty(_central.Written);
    }

    // ── The engine ──

    [Theory]
    [InlineData(23)]
    [InlineData(100)]
    [InlineData(247)]
    public void RequestsWorkAtAnyMtu(int mtu)
    {
        _central.Mtu = mtu;
        using var link = Engine();
        link.Start();
        var r = link.RoundTrip(WifiPacketType.Get, VC.SYS.SERIAL.Number, wIndex: VC.SYS.SERIAL.WIndex(0), wLength: 16);
        Assert.Equal(_board.Serial, System.Text.Encoding.ASCII.GetString(r.Reply!.Payload));
        Assert.True(link.HoldsControl);
        Assert.Equal(1, _board.Count(WifiPacketType.Hello));
    }

    [Fact]
    public void OneRequestIsInFlightAtATimePollsIncluded()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        int before = _board.Log.Count;
        _central.HoldReplies = true;
        var answers = new List<string>();
        void Ask(string name, UdpDelivery d) => link.Send(WifiPacketType.Get, VC.SYS.SERIAL.Number, 0, VC.SYS.SERIAL.WIndex(0), 16,
            delivery: d, completion: r => { if (r.HasReply) answers.Add(name); });
        Ask("a", UdpDelivery.Reliable);
        Ask("poll", UdpDelivery.Disposable);
        Ask("b", UdpDelivery.Reliable);
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(before + i, _board.Log.Count);
            _central.Deliver();
            _clock.AdvanceMs(20);
        }
        Assert.Equal(new[] { "a", "b", "poll" }, answers);
    }

    [Fact]
    public void ALostWriteIsSentAgainUnderTheSameSeq()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        int lost = 0;
        _central.DropWrite = _ => lost++ == 0;
        UdpControlResult? result = null;
        link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[4], completion: r => result = r);
        Assert.Null(result);
        _clock.AdvanceMs(900);
        Assert.Null(result);
        _clock.AdvanceMs(200);
        Assert.Equal(0, result!.Value.Reply!.Status);
        Assert.Equal(2, result.Value.Reply.Sends);
        Assert.Single(_board.SetsRun);
        Assert.Equal(_central.Written[^1], _central.Written[^2]);
    }

    [Fact]
    public void ALostReplyDoesNotRunTheWriteTwice()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        int lost = 0;
        _board.DropReply = _ => lost++ == 0;
        UdpControlResult? result = null;
        link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[4], completion: r => result = r);
        _clock.AdvanceMs(1100);
        Assert.True(result!.Value.HasReply);
        Assert.Single(_board.SetsRun);
    }

    [Fact]
    public void ADropFailsEverythingAtOnceAndNoRequestReconnects()
    {
        using var link = Engine();
        var liveness = new List<WifiLiveness>();
        link.LivenessChanged += (_, l) => liveness.Add(l);
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        Assert.Equal(WifiLiveness.Online, link.Liveness);
        _central.HoldReplies = true;
        UdpControlResult? waiting = null;
        link.Send(WifiPacketType.Get, VC.SYS.SERIAL.Number, 0, VC.SYS.SERIAL.WIndex(0), 16, completion: r => waiting = r);
        _central.Drop();
        Assert.Equal(LinkStatus.NoDevice, waiting!.Value.Failure);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        Assert.False(link.HasCarrier);
        _central.Deliver();   // late, from the lost connection
        Assert.Equal(LinkStatus.NoDevice, link.RoundTrip(WifiPacketType.Get, 0).Failure);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, _central.Connections);

        _central.HoldReplies = false;
        Assert.True(link.Start(again: true));
        Assert.True(link.RoundTrip(WifiPacketType.Hello).HasReply);
        Assert.Equal(2, _central.Connections);
    }

    [Fact]
    public void ASilentDeviceIsLetGo()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        _board.DropRequest = _ => true;
        _clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        Assert.False(_central.Connected);
    }

    [Fact]
    public async Task AByeIsConfirmedBeforeTheDisconnect()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        await link.Stop();
        Assert.Equal(1, _board.Releases);
        Assert.True(_central.Confirmed[^1]);
        Assert.DoesNotContain(true, _central.Confirmed.SkipLast(1));
        Assert.False(_central.Connected);
    }

    [Fact]
    public void AHungConnectNeverBlocksStop()
    {
        _central.Hangs = true;
        using var link = Engine();
        link.Start();
        UdpControlResult? r = null;
        link.Send(WifiPacketType.Hello, completion: x => r = x);
        Assert.Null(r);
        Assert.True(link.Stop().IsCompleted);
        Assert.Equal(LinkStatus.NoDevice, r!.Value.Failure);
    }

    // ── The device link ──

    [Fact]
    public void BulkMovesIn256BytePieces()
    {
        using var link = Device();
        link.Start();
        var blob = link.Execute(new LinkCmdRequest(1, 1, LinkDirection.Get, VC.STORE.ALL_PARAMS.Number, 0, VC.STORE.ALL_PARAMS.WIndex(0), 0));
        Assert.Equal(LinkStatus.Ok, blob.Status);
        Assert.Equal(_board.Blob, blob.Payload);
        Assert.All(_board.Requests(WifiPacketType.Get).Where(r => r.Command == VC.STORE.ALL_PARAMS_CHUNK), r => Assert.True(r.Request.WLength <= 256));

        var set = link.Execute(new LinkCmdRequest(2, 1, LinkDirection.Set, VC.STORE.ALL_PARAMS.Number, 0, VC.STORE.ALL_PARAMS.WIndex(0), 0, _board.Blob));
        Assert.Equal(LinkStatus.Ok, set.Status);
        Assert.Equal(_board.Blob, _board.AppliedBlob);
        Assert.All(_central.Written, f => Assert.True(f.Length <= 244));
    }

    [Fact]
    public void MetersArePushedFourTimesASecond()
    {
        using var link = Engine();
        var meters = new WifiTelemetry(link, () => 1, _clock) { AutoEvaluate = false };
        link.OnTelemetry = meters.Receive;
        link.OnClaim = meters.Claimed;
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        Assert.Null(meters.Serve(VC.MEAS.LEVELS, 0, 0));
        for (int i = 0; i < 4; i++) { meters.Evaluate(); _clock.AdvanceMs(20); }
        Assert.Equal(250, _board.Subscription!.Value.IntervalMs);
        var levels = Enumerable.Repeat((byte)0x11, 39).ToArray();
        _central.Mtu = 23;   // in fragments
        _board.SendTelemetry(0, 1, new WifiTelemetrySection(1, levels));
        Assert.Equal(levels, meters.Serve(VC.MEAS.LEVELS, 0, 0));
    }

    [Fact]
    public void ARefusedTokenEndsTheConnection()
    {
        using var link = Device(token: new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 });
        link.Start();
        var r = link.Execute(new LinkCmdRequest(1, 1, LinkDirection.Get, VC.SYS.SERIAL.Number, 0, VC.SYS.SERIAL.WIndex(0), 16));
        Assert.Equal(LinkStatus.NoDevice, r.Status);
        Assert.Equal(WifiAccessProblemKind.TokenRejected, link.Engine.AccessProblem!.Kind);
        Assert.False(_central.Connected);
    }

    /// <summary>A drag: each write takes a round trip, and the ones queued
    /// meanwhile collapse to the newest, so the last value lands within two.</summary>
    [Fact]
    public void ADragReachesItsLastValueWithinTwoRoundTrips()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        _central.HoldReplies = true;
        for (byte v = 1; v <= 50; v++)
            link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[] { v, 0, 0, 0 });
        _central.Deliver();
        _central.Deliver();
        Assert.Equal(new byte[] { 1, 50 }, _board.SetsRun.Select(s => s.Payload[0]));
    }

    /// <summary>The meters still move during it: a poll that has waited its
    /// deadline goes between two writes.</summary>
    [Fact]
    public void APollIsNotStarvedByADrag()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        _central.HoldReplies = true;
        bool polled = false;
        link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[4]);
        link.Send(WifiPacketType.Get, VC.SYS.SERIAL.Number, 0, VC.SYS.SERIAL.WIndex(0), 16, delivery: UdpDelivery.Disposable,
            completion: r => polled = r.HasReply);
        for (int i = 0; i < 12 && !polled; i++)
        {
            link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[] { (byte)i, 0, 0, 0 });
            _clock.AdvanceMs(60);
            _central.Deliver();
        }
        Assert.True(polled);
    }

    [Fact]
    public void APauseHoldsWritesAndAResumeSendsThem()
    {
        using var link = Engine();
        link.Start();
        link.RoundTrip(WifiPacketType.Hello);
        link.Pause(TimeSpan.FromSeconds(1));
        UdpControlResult? r = null;
        link.Send(WifiPacketType.Set, VC.ROUTE.OUTPUT_GAIN.Number, 1, VC.ROUTE.OUTPUT_GAIN.WIndex(0), 4, new byte[4], completion: x => r = x);
        Assert.Null(r);
        Assert.Empty(_board.SetsRun);
        link.Resume();
        Assert.True(r!.Value.HasReply);
        Assert.Single(_board.SetsRun);
    }
}
