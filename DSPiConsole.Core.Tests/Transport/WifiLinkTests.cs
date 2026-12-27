using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The UDP engine against the in-memory fake device, on a hand-moved
/// clock: the resend schedule, the disposable lane, the access refusals, the
/// one-controller rule and liveness. Port of the Mac's WiFiTransportTests,
/// WiFiDeliveryTests and the engine half of WiFiControlHolderTests.</summary>
public class WifiLinkTests
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, "Bench PC");
    private static readonly WifiClientIdentity Them = new(new byte[] { 2, 2, 2, 2, 2, 2, 2, 2 }, "Studio Mac");

    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _device;

    public WifiLinkTests() => _device = new WifiFakeDevice(_clock);

    private UdpControlLink Link(WifiClientIdentity? identity = null, byte[]? token = null)
    {
        var link = new UdpControlLink("192.0.2.10", WifiTuning.DefaultPort, token ?? _device.Token, identity ?? Me,
            new UdpControlTuning { TelemetryEnabled = false }, _device.Factory, _clock);
        link.Start();
        return link;
    }

    private static readonly VendorCommand Volume = VC.ROUTE.MASTER_VOLUME;

    private static List<UdpControlResult> Results(out Action<UdpControlResult> sink)
    {
        var list = new List<UdpControlResult>();
        sink = r => { lock (list) list.Add(r); };
        return list;
    }

    private static void Get(UdpControlLink link, VendorCommand cmd, Action<UdpControlResult> done, UdpDelivery delivery = UdpDelivery.Reliable) =>
        link.Send(WifiPacketType.Get, cmd.Number, 0, WifiWire.WireIndex(cmd.WIndex(2)), 8, null, delivery, done);

    private static void Set(UdpControlLink link, VendorCommand cmd, byte[] payload, Action<UdpControlResult> done) =>
        link.Send(WifiPacketType.Set, cmd.Number, 0, WifiWire.WireIndex(cmd.WIndex(2)), (ushort)payload.Length, payload, completion: done);

    // ── Reliable lane ──

    [Fact]
    public void FirstRequestIsPrecededByHelloWithIdentity()
    {
        var link = Link();
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Single(results);
        Assert.True(results[0].HasReply);
        var hello = Assert.Single(_device.Requests(WifiPacketType.Hello));
        Assert.Equal(WifiWire.HelloPayload(Me.ClientId, Me.Name, false), hello.Request.Payload);
        // The page rides in wIndex's high byte; USB's interface number is not sent.
        Assert.Equal(Volume.Page << 8, _device.Log[1].Request.WIndex);
        Assert.Equal(Volume.Number, _device.Log[1].Request.BRequest);
        Assert.True(link.HoldsControl);
        Assert.Equal("Bench PC", _device.HolderName);
        Assert.Equal(WifiLiveness.Online, link.Liveness);
    }

    [Fact]
    public void LostRequestIsResentOnTheSameSeqWithIdenticalBytesOnSchedule()
    {
        var link = Link();
        Get(link, VC.SYS.PROTOCOL_INFO, _ => { });   // HELLO first, answered
        int sends = 0;
        _device.DropRequest = q => q.Type == WifiPacketType.Set && ++sends < 3;
        var results = Results(out var done);
        Set(link, Volume, new byte[] { 1, 2, 3, 4 }, done);
        Assert.Single(_device.Requests(WifiPacketType.Set));
        _clock.AdvanceMs(149);
        Assert.Single(_device.Requests(WifiPacketType.Set));
        _clock.AdvanceMs(1);
        Assert.Equal(2, _device.Count(WifiPacketType.Set));
        _clock.AdvanceMs(299);
        Assert.Equal(2, _device.Count(WifiPacketType.Set));
        _clock.AdvanceMs(1);
        var sets = _device.Requests(WifiPacketType.Set).ToList();
        Assert.Equal(3, sets.Count);
        Assert.All(sets, s => Assert.Equal(sets[0].Raw, s.Raw));
        Assert.Equal(3, Assert.Single(results).Reply!.Sends);
        Assert.Single(_device.SetsRun);
    }

    [Fact]
    public void LostSetReplyIsAnsweredByDedupeWithoutRerunning()
    {
        var link = Link();
        int replies = 0;
        _device.DropReply = q => q.Type == WifiPacketType.Set && ++replies == 1;
        var results = Results(out var done);
        Set(link, Volume, new byte[] { 1, 2, 3, 4 }, done);
        _clock.AdvanceMs(150);
        Assert.Equal(0, Assert.Single(results).Reply!.Status);
        Assert.Equal(2, _device.Count(WifiPacketType.Set));
        Assert.Single(_device.SetsRun);
    }

    [Fact]
    public void TimeoutAfterFourSends()
    {
        var link = Link();
        Get(link, VC.SYS.PROTOCOL_INFO, _ => { });
        _device.Silent = true;
        var results = Results(out var done);
        Set(link, Volume, new byte[] { 1 }, done);
        _clock.AdvanceMs(150 + 300 + 600 + 1199);
        Assert.Empty(results);
        Assert.Equal(4, _device.Count(WifiPacketType.Set));
        _clock.AdvanceMs(1);
        Assert.Equal(LinkStatus.Timeout, Assert.Single(results).Failure);
        Assert.Equal(4, _device.Count(WifiPacketType.Set));
    }

    [Fact]
    public void OneRequestInFlight()
    {
        var link = Link();
        Get(link, VC.SYS.PROTOCOL_INFO, _ => { });
        _device.DropRequest = q => q.Type == WifiPacketType.Set && q.PayloadBytes[0] == 1;
        Set(link, Volume, new byte[] { 1 }, _ => { });
        Set(link, Volume, new byte[] { 2 }, _ => { });
        Assert.Equal(1, _device.Count(WifiPacketType.Set));
        _clock.AdvanceMs(2250);
        // The first gave up after four sends; only then did the second go.
        Assert.Equal(5, _device.Count(WifiPacketType.Set));
        Assert.Equal(2, _device.Requests(WifiPacketType.Set).Last().Request.PayloadBytes[0]);
    }

    [Fact]
    public void OnlyTheNewestWaitingWriteOfAValueIsSent()
    {
        var link = Link();
        Get(link, VC.SYS.PROTOCOL_INFO, _ => { });
        _device.Silent = true;
        var results = Results(out var done);
        Set(link, Volume, new byte[] { 1, 0, 0, 0 }, done);   // on the wire
        Set(link, Volume, new byte[] { 2, 0, 0, 0 }, done);
        Set(link, VC.ROUTE.USER_VOLUME, new byte[] { 9, 0, 0, 0 }, done);
        Set(link, Volume, new byte[] { 3, 0, 0, 0 }, done);
        Set(link, VC.STORE.PRESET_SAVE, new byte[] { 0 }, done);
        Set(link, Volume, new byte[] { 4, 0, 0, 0 }, done);
        _device.Silent = false;
        _clock.AdvanceMs(150);
        Assert.Equal(6, results.Count);
        Assert.All(results, r => Assert.True(r.HasReply));
        Assert.Equal(new[] { 1, 9, 3, 0, 4 }, _device.SetsRun.Select(s => (int)s.Payload[0]));
    }

    [Fact]
    public void StartingSeqIsRandomPerInstance()
    {
        var seqs = Enumerable.Range(0, 8).Select(_ =>
        {
            var link = Link(new WifiClientIdentity(Me.ClientId, "x"));
            Get(link, Volume, _ => { });
            var s = _device.Log.Last().Request.Seq;
            link.Stop();
            return s;
        }).ToHashSet();
        Assert.True(seqs.Count > 1);
    }

    // ── Disposable lane ──

    [Fact]
    public void PollIsSentOnceAndDroppedAtItsDeadline()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.Silent = true;
        var results = Results(out var done);
        Get(link, VC.MEAS.LEVELS, done, UdpDelivery.Disposable);
        _clock.AdvanceMs(199);
        Assert.Empty(results);
        _clock.AdvanceMs(1);
        Assert.Equal(LinkStatus.Timeout, Assert.Single(results).Failure);
        _clock.AdvanceMs(3000);
        Assert.Equal(1, _device.Count(VC.MEAS.LEVELS));
        Assert.Equal(1, link.PollsDropped);
    }

    [Fact]
    public void OnlyPlainGetsAreDisposable()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.Silent = true;
        link.Send(WifiPacketType.Set, Volume.Number, 0, Volume.WIndex(0), 1, new byte[] { 1 }, UdpDelivery.Disposable);
        _clock.AdvanceMs(500);
        Assert.True(_device.Count(WifiPacketType.Set) > 1);
    }

    [Fact]
    public void LateReplyIsNeverTakenForALaterPoll()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        WifiFakeDevice.Received? held = null;
        _device.DropReply = q => q.Command == VC.MEAS.LEVELS && held == null;
        var first = Results(out var d1);
        Get(link, VC.MEAS.LEVELS, d1, UdpDelivery.Disposable);
        held = _device.Log.Last();
        _clock.AdvanceMs(200);
        Assert.Equal(LinkStatus.Timeout, Assert.Single(first).Failure);
        _device.DropReply = q => true;
        var second = Results(out var d2);
        Get(link, VC.MEAS.LEVELS, d2, UdpDelivery.Disposable);
        // The first poll's reply arrives now, late: it matches nothing.
        int staleBefore = link.StaleReplies;
        var late = new WifiReply(WifiPacketType.Get, held!.Request.Seq, 0, new byte[] { 0xEE }).Encode();
        _device.ToHolder(late);
        Assert.Empty(second);
        Assert.Equal(staleBefore + 1, link.StaleReplies);
    }

    [Fact]
    public void PollsKeepFlowingWhileAReliableRequestResends()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.DropRequest = q => q.Type == WifiPacketType.Set;
        var set = Results(out var ds);
        Set(link, Volume, new byte[] { 1 }, ds);
        var polls = Results(out var dp);
        for (int i = 0; i < 5; i++)
        {
            Get(link, VC.MEAS.LEVELS, dp, UdpDelivery.Disposable);
            _clock.AdvanceMs(100);
        }
        Assert.Equal(5, polls.Count(p => p.HasReply));
        Assert.Empty(set);
    }

    [Fact]
    public void PollBeforeHelloIsDroppedAndHelloGoesFirst()
    {
        var link = Link();
        var polls = Results(out var dp);
        Get(link, VC.MEAS.LEVELS, dp, UdpDelivery.Disposable);
        Assert.Equal(LinkStatus.Timeout, Assert.Single(polls).Failure);
        Assert.Equal(WifiPacketType.Hello, Assert.Single(_device.Log).Request.Type);
        Get(link, VC.MEAS.LEVELS, dp, UdpDelivery.Disposable);
        Assert.True(polls[1].HasReply);
    }

    [Fact]
    public void DroppedPollsAloneNeverMarkTheDeviceOffline()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.DropReply = q => q.Command == VC.MEAS.LEVELS;
        for (int i = 0; i < 30; i++)
        {
            Get(link, VC.MEAS.LEVELS, _ => { }, UdpDelivery.Disposable);
            _clock.AdvanceMs(250);
            // A reliable read now and then, answered, as the view model's other reads.
            if (i % 8 == 0) Get(link, Volume, _ => { });
        }
        Assert.Equal(WifiLiveness.Online, link.Liveness);
    }

    // ── Liveness ──

    [Fact]
    public void LivenessDegradesGoesOfflineAndRecovers()
    {
        var link = Link();
        var seen = new List<WifiLiveness>();
        link.LivenessChanged += (_, l) => seen.Add(l);
        Get(link, Volume, _ => { });
        Assert.Equal(WifiLiveness.Online, link.Liveness);
        _clock.AdvanceMs(4000);
        Assert.Equal(WifiLiveness.Degraded, link.Liveness);
        _clock.AdvanceMs(6000);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        Get(link, Volume, _ => { });
        Assert.Equal(WifiLiveness.Online, link.Liveness);
        Assert.Equal(new[] { WifiLiveness.Online, WifiLiveness.Degraded, WifiLiveness.Offline, WifiLiveness.Online }, seen);
    }

    [Fact]
    public void NeverAnsweredGoesOfflineAfterTheOfflineTime()
    {
        _device.Silent = true;
        var link = Link();
        Assert.Equal(WifiLiveness.Idle, link.Liveness);
        _clock.AdvanceMs(10_000);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
    }

    // ── Access ──

    [Fact]
    public void AuthGoesOfflineAndStopsSending()
    {
        var link = Link(token: new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 });
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(WifiAccessProblem.TokenRejected, link.AccessProblem);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        Assert.Equal(LinkStatus.NoDevice, results.Last().Failure);
        int sent = _device.Log.Count;
        Get(link, Volume, done);
        _clock.AdvanceMs(5000);
        Assert.Equal(sent, _device.Log.Count);
    }

    [Fact]
    public void OpenModeAcceptsNoTokenAndAuthMeansOpenModeOff()
    {
        _device.Open = true;
        var link = Link(token: Array.Empty<byte>());
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(0, results[0].Reply!.Status);
        Assert.True(link.IsOpenMode);
        _device.Open = false;
        _clock.AdvanceMs(8000);   // past the reclaim time: the next request says HELLO
        Get(link, Volume, done);
        Assert.Equal(WifiAccessProblem.OpenModeOff, link.AccessProblem);
    }

    [Fact]
    public void DisabledMapsToControlDisabledAndRecovers()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.Enabled = false;
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(WifiAccessProblem.ControlDisabled, link.AccessProblem);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        Assert.Equal(WifiAccessStatus.Disabled, results[0].Reply!.Status);
        // Not terminal: it keeps sending, and recovers when control comes back.
        _device.Enabled = true;
        Get(link, Volume, done);
        Assert.Null(link.AccessProblem);
        Assert.Equal(WifiLiveness.Online, link.Liveness);
    }

    // ── One controller ──

    [Fact]
    public void SecondControllerIsRefusedWithTheHoldersNameAndThenSendsNothing()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        var problems = new List<WifiAccessProblem?>();
        other.AccessProblemChanged += (_, p) => problems.Add(p);
        var results = Results(out var done);
        Get(other, Volume, done);
        Assert.Equal(WifiAccessProblem.InUse("Bench PC"), other.AccessProblem);
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(results).Failure);
        Assert.Single(problems);
        int otherPort = _device.Log.Last().ClientPort;
        int sent = _device.Log.Count(r => r.ClientPort == otherPort);
        Get(other, Volume, done);
        _clock.AdvanceMs(5000);
        Assert.Equal(sent, _device.Log.Count(r => r.ClientPort == otherPort));
        Assert.Equal(LinkStatus.NoDevice, results.Last().Failure);
        Assert.Equal(1, _device.InUseAnswers);
        Assert.Equal("Bench PC", _device.HolderName);
        Assert.False(other.HoldsControl);
    }

    [Fact]
    public void TakeControlDisplacesAndTheNoticeEndsTheOldHolder()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        Get(other, Volume, _ => { });
        Assert.True(other.AccessProblem!.IsHeldElsewhere);
        other.TakeControl();
        Assert.Null(other.AccessProblem);
        var results = Results(out var done);
        Get(other, Volume, done);
        Assert.True(results[0].HasReply);
        Assert.Equal(1, _device.Takeovers);
        Assert.Equal("Studio Mac", _device.HolderName);
        Assert.Equal(1, _device.Requests(WifiPacketType.Hello).Last().Request.PayloadBytes[32]);
        // The notice reached the old holder: terminal, named.
        Assert.Equal(WifiAccessProblem.ControlTaken("Studio Mac"), mine.AccessProblem);
        Assert.True(mine.AccessProblem!.IsTerminal);
        Assert.False(mine.HoldsControl);
        int myPort = _device.Log[0].ClientPort;
        int before = _device.Log.Count;
        var late = Results(out var done2);
        Get(mine, Volume, done2);
        _clock.AdvanceMs(20_000);
        Assert.DoesNotContain(_device.Log.Skip(before), r => r.ClientPort == myPort);
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(late).Failure);
    }

    [Fact]
    public void LostNoticeIsCaughtByTheNextInUseReply()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        _device.DropNotices = true;
        other.TakeControl();
        Get(other, Volume, _ => { });
        Assert.Equal("Studio Mac", _device.HolderName);
        Assert.Null(mine.AccessProblem);
        // Our next request meets IN_USE; having held control, that means taken.
        var results = Results(out var done);
        Get(mine, Volume, done);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, mine.AccessProblem!.Kind);
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(results).Failure);
    }

    [Fact]
    public void TwoTakeoversInQuickSuccession()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        other.TakeControl();
        Get(other, Volume, _ => { });
        mine.TakeControl();
        Get(mine, Volume, _ => { });
        Assert.Equal("Bench PC", _device.HolderName);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, other.AccessProblem!.Kind);
        Assert.Equal("Bench PC", other.AccessProblem.HolderName);
        Assert.Null(mine.AccessProblem);
        Assert.Equal(2, _device.Takeovers);
    }

    [Fact]
    public void SameInstallReclaimsSilentlyFromANewSocket()
    {
        var first = Link();
        Get(first, Volume, _ => { });
        // The app restarts: a new socket, the same client ID. The old one never said BYE.
        var second = Link();
        var results = Results(out var done);
        Get(second, Volume, done);
        Assert.True(results[0].HasReply);
        Assert.Equal(0, results[0].Reply!.Status);
        Assert.Null(second.AccessProblem);
        Assert.Equal(0, _device.Takeovers);
        Assert.Equal(0, _device.InUseAnswers);
    }

    [Fact]
    public void SleepPastTheLapseReclaimsWhenFree()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _clock.AdvanceMs(12_000);
        int hellos = _device.Count(WifiPacketType.Hello);
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(hellos + 1, _device.Count(WifiPacketType.Hello));
        Assert.Equal(0, results[0].Reply!.Status);
        Assert.True(link.HoldsControl);
    }

    [Fact]
    public void SleepPastTheLapseFindsItHeldAndStaysKicked()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _clock.AdvanceMs(12_000);
        var other = Link(Them);
        Get(other, Volume, _ => { });
        Assert.True(other.HoldsControl);
        Get(link, Volume, _ => { });
        Assert.Equal(WifiAccessProblem.ControlTaken("Studio Mac"), link.AccessProblem);
    }

    [Fact]
    public void StopSaysByeSoTheNextConsoleNeedsNoPrompt()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        link.Stop();
        Assert.Single(_device.Requests(WifiPacketType.Bye));
        Assert.Equal(1, _device.Releases);
        Assert.Null(_device.HolderPort);
        Assert.Equal(WifiLiveness.Idle, link.Liveness);
        var other = Link(Them);
        Get(other, Volume, _ => { });
        Assert.Null(other.AccessProblem);
    }

    [Fact]
    public void RefusedClientSaysNoBye()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        Get(other, Volume, _ => { });
        other.Stop();
        Assert.Empty(_device.Requests(WifiPacketType.Bye));
        Assert.Equal("Bench PC", _device.HolderName);
    }

    [Fact]
    public void PrepareToConnectAllowsOneMorePlainHello()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var other = Link(Them);
        Get(other, Volume, _ => { });
        Assert.Equal(WifiAccessProblemKind.InUse, other.AccessProblem!.Kind);
        mine.Stop();   // the holder leaves
        other.PrepareToConnect();
        var results = Results(out var done);
        Get(other, Volume, done);
        Assert.Equal(0, results[0].Reply!.Status);
        Assert.Equal(0, _device.Requests(WifiPacketType.Hello).Last().Request.PayloadBytes[32]);
    }

    [Fact]
    public void FirmwareWithoutTheRuleKeepsWorking()
    {
        // No identity: no HELLO first, as a client from before the rule.
        var link = new UdpControlLink("h", 1, _device.Token, null, new UdpControlTuning { TelemetryEnabled = false }, _device.Factory, _clock);
        link.Start();
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(0, results[0].Reply!.Status);
        Assert.Empty(_device.Requests(WifiPacketType.Hello));
    }

    // ── Notifications ──

    [Fact]
    public void NotificationsArriveOnlyAsV2Packets()
    {
        var link = Link();
        var packets = new List<byte[]>();
        link.OnNotification = p => packets.Add(p);
        Get(link, Volume, _ => { });
        _device.SendNotification(new byte[] { 0x02, 0x02, 0, 0, 0, 0, 0, 0, 10 });
        _device.SendNotification(new byte[] { 0x01, 0x02 });
        Assert.Single(packets);
        Assert.Equal(0x02, packets[0][0]);
    }

    // ── Audit fixes ──

    [Fact]
    public void DisabledHelloFailsTheGuardedRequestAndDoesNotFlood()
    {
        _device.Enabled = false;
        var link = Link();
        var first = Results(out var d1);
        var second = Results(out var d2);
        Get(link, Volume, d1);
        Set(link, Volume, new byte[] { 1 }, d2);
        // One HELLO, answered DISABLED; neither request went out, both answered.
        Assert.Equal(1, _device.Count(WifiPacketType.Hello));
        Assert.Equal(0, _device.Count(Volume));
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(first).Failure);
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(second).Failure);
        Assert.Equal(WifiAccessProblem.ControlDisabled, link.AccessProblem);
        Assert.Equal(WifiLiveness.Offline, link.Liveness);
        // Within the backoff a request fails at once with nothing sent.
        _clock.AdvanceMs(1000);
        var third = Results(out var d3);
        Get(link, Volume, d3);
        Assert.Equal(LinkStatus.NoDevice, Assert.Single(third).Failure);
        Assert.Equal(1, _device.Count(WifiPacketType.Hello));
        // Nothing went out on its own meanwhile either.
        _clock.AdvanceMs(10_000);
        Assert.Equal(1, _device.Log.Count);
        // Control comes back: the next request says HELLO and gets through.
        _device.Enabled = true;
        var fourth = Results(out var d4);
        Get(link, Volume, d4);
        Assert.Equal(0, Assert.Single(fourth).Reply!.Status);
        Assert.Null(link.AccessProblem);
        Assert.Equal(WifiLiveness.Online, link.Liveness);
        Assert.True(link.HoldsControl);
    }

    [Fact]
    public void DisabledToARequestSaysHelloAgainNext()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.Enabled = false;
        Get(link, Volume, _ => { });
        Assert.False(link.HoldsControl);
        _device.Enabled = true;
        int hellos = _device.Count(WifiPacketType.Hello);
        Get(link, Volume, _ => { });
        Assert.Equal(hellos + 1, _device.Count(WifiPacketType.Hello));
    }

    [Fact]
    public void ARoundTripThatGaveUpIsNeverSentLate()
    {
        var link = Link();
        Get(link, Volume, _ => { });
        _device.Silent = true;
        // Something ahead of it in flight; the hand-moved clock never resends it on its own.
        Get(link, VC.SYS.PROTOCOL_INFO, _ => { });
        var result = link.RoundTrip(WifiPacketType.Set, Volume.Number, 0, WifiWire.WireIndex(Volume.WIndex(0)), 1,
            new byte[] { 0x77 }, UdpDelivery.Reliable, TimeSpan.FromMilliseconds(50));
        Assert.Equal(LinkStatus.Timeout, result.Failure);
        _device.Silent = false;
        _clock.AdvanceMs(5000);
        Assert.Equal(0, _device.Count(WifiPacketType.Set));
    }

    [Fact]
    public void TakeControlPressedWhileThePlainHelloIsOutStillTakes()
    {
        var mine = Link();
        Get(mine, Volume, _ => { });
        var clients = new List<WifiFakeDevice.Client>();
        WifiSocketFactory capture = (h, p) => { var c = (WifiFakeDevice.Client)_device.Factory(h, p); clients.Add(c); return c; };
        var other = new UdpControlLink("h", 1, _device.Token, Them, new UdpControlTuning { TelemetryEnabled = false }, capture, _clock);
        other.Start();
        bool held = false;
        _device.DropReply = q => q.Type == WifiPacketType.Hello && !held && (held = true);
        var results = Results(out var done);
        Get(other, Volume, done);
        var hello = _device.Requests(WifiPacketType.Hello).Last().Request;
        Assert.Equal(0, hello.PayloadBytes[32]);
        // The person presses Take Control; then the plain HELLO's IN_USE arrives.
        other.TakeControl();
        var name = new byte[24];
        System.Text.Encoding.UTF8.GetBytes("Bench PC").CopyTo(name, 0);
        Assert.Single(clients).Deliver(new WifiReply(WifiPacketType.Hello, hello.Seq, WifiAccessStatus.InUse, name).Encode());
        Assert.Null(other.AccessProblem);
        Assert.Equal(1, _device.Requests(WifiPacketType.Hello).Last().Request.PayloadBytes[32]);
        Assert.Equal(0, Assert.Single(results).Reply!.Status);
        Assert.Equal("Studio Mac", _device.HolderName);
        Assert.Equal(WifiAccessProblemKind.ControlTaken, mine.AccessProblem!.Kind);
    }

    /// <summary>Answers every request OK on its own "receive" thread, as a real socket does.</summary>
    private sealed class ThreadedEchoSocket : IWifiDatagramSocket
    {
        private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _inbox = new();
        private Thread? _thread;
        public int ReceiveThreadId;
        public void Start(Action<byte[]> handler)
        {
            _thread = new Thread(() =>
            {
                ReceiveThreadId = Environment.CurrentManagedThreadId;
                try
                {
                    foreach (var d in _inbox.GetConsumingEnumerable())
                        if (WifiRequest.TryDecode(d) is { } q)
                            handler(new WifiReply(q.Type, q.Seq, 0, new byte[4]).Encode());
                }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            _thread.Start();
        }
        public void Send(byte[] datagram) { try { _inbox.Add(datagram); } catch (InvalidOperationException) { } }
        public void Dispose() => _inbox.CompleteAdding();
    }

    [Fact]
    public void EventsNeverRunOnTheReceiveThreadSoAHandlerMayBlockOnARequest()
    {
        var socket = new ThreadedEchoSocket();
        var link = new UdpControlLink("192.0.2.10", 1, _device.Token, Me, new UdpControlTuning { TelemetryEnabled = false },
            (_, _) => socket, SystemWifiClock.Instance);
        var handled = new TaskCompletionSource<(int Thread, UdpControlResult Result)>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.LivenessChanged += (_, l) =>
        {
            if (l != WifiLiveness.Online) return;
            // As Connected does: a blocking request from inside the handler.
            var r = link.RoundTrip(WifiPacketType.Get, Volume.Number, 0, WifiWire.WireIndex(Volume.WIndex(0)), 4);
            handled.TrySetResult((Environment.CurrentManagedThreadId, r));
        };
        link.Start();
        Assert.True(link.SendAsync(WifiPacketType.Get, Volume.Number, 0, 0, 4).Wait(5000));
        Assert.True(handled.Task.Wait(5000), "the handler's request never completed");
        var (thread, result) = handled.Task.Result;
        Assert.NotEqual(socket.ReceiveThreadId, thread);
        Assert.True(result.HasReply);
        link.Stop();
    }

    [Fact]
    public void TheSocketFactoryRunsOffTheLock()
    {
        using var release = new ManualResetEventSlim();
        var socket = new ThreadedEchoSocket();
        var link = new UdpControlLink("dspi-0001.local", 1, _device.Token, Me, new UdpControlTuning { TelemetryEnabled = false },
            (_, _) => { release.Wait(5000); return socket; }, SystemWifiClock.Instance);
        var started = Task.Run(() => link.Start());
        Assert.True(started.Wait(2000), "Start waited on the name lookup");
        var pending = link.SendAsync(WifiPacketType.Get, Volume.Number, 0, 0, 4);
        // The lock is free while the factory blocks.
        Assert.True(Task.Run(() => link.Liveness).Wait(2000));
        release.Set();
        Assert.True(pending.Wait(5000));
        Assert.True(pending.Result.HasReply);
        link.Stop();
    }

    [Fact]
    public void AFailedSocketFactoryIsRetriedAndNeverThrows()
    {
        int calls = 0;
        var link = new UdpControlLink("h", 1, _device.Token, Me, new UdpControlTuning { TelemetryEnabled = false },
            (h, p) => ++calls == 1 ? throw new System.Net.Sockets.SocketException() : _device.Factory(h, p), _clock);
        link.Start();
        var results = Results(out var done);
        Get(link, Volume, done);
        Assert.Equal(1, calls);
        // Tried again with the first resend after a second.
        _clock.AdvanceMs(1100);
        Assert.Equal(2, calls);
        Assert.True(Assert.Single(results).HasReply);
    }

    [Fact]
    public void SocketResolvesAnAddressWithoutLookingItUp()
    {
        Assert.Equal(System.Net.IPAddress.Parse("192.0.2.10"), UdpWifiSocket.Resolve("192.0.2.10"));
        Assert.Throws<ArgumentException>(() => new UdpWifiSocket(System.Net.IPAddress.IPv6Loopback, 1));
    }

    [Fact]
    public void EventQueueKeepsOrderOffTheCallersThread()
    {
        var queue = new WifiEventQueue();
        var seen = new List<int>();
        var threads = new HashSet<int>();
        using var done = new ManualResetEventSlim();
        for (int i = 0; i < 100; i++)
        {
            int n = i;
            queue.Post(() => { lock (seen) { seen.Add(n); threads.Add(Environment.CurrentManagedThreadId); } if (n == 99) done.Set(); });
        }
        Assert.True(done.Wait(5000));
        Assert.Equal(Enumerable.Range(0, 100), seen);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, threads);
    }
}
