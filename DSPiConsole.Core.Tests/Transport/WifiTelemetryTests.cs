using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>RADIO.TELEMETRY: the subscribe payload, the sequencer and epochs,
/// serving display reads from pushes, and the fall back to polling when the
/// pushes stop. Port of the Mac's WiFiTelemetryTests.</summary>
public class WifiTelemetryTests
{
    private static readonly WifiClientIdentity Me = new(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, "Bench PC");
    private readonly ManualWifiClock _clock = new();
    private readonly WifiFakeDevice _device;

    public WifiTelemetryTests() => _device = new WifiFakeDevice(_clock);

    private (UdpControlLink Link, WifiTelemetry Telemetry) Held(UdpControlTuning? tuning = null)
    {
        var link = new UdpControlLink("h", 1, _device.Token, Me, tuning ?? new UdpControlTuning(), _device.Factory, _clock);
        var tel = new WifiTelemetry(link, () => 1, _clock) { AutoEvaluate = false };
        link.OnTelemetry = tel.Receive;
        link.OnClaim = tel.Claimed;
        link.Start();
        link.Send(WifiPacketType.Hello);
        Assert.True(link.HoldsControl);
        return (link, tel);
    }

    private static byte[] Levels(byte fill) => Enumerable.Repeat(fill, 39).ToArray();

    /// <summary>A read of LEVELS, then the capability read and the subscription.</summary>
    private static void Subscribe(WifiTelemetry tel)
    {
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        tel.Evaluate();   // SYS.PAGE_COMMANDS for the RADIO page
        tel.Evaluate();   // the SET, then the GET for the epoch
        Assert.NotNull(tel.Active);
    }

    [Fact]
    public void SubscribePayload()
    {
        var s = new WifiTelemetry.Subscription(60, 0x0186, 0x0003, 0x0108, 4);
        Assert.Equal(new byte[] { 60, 0, 0x86, 0x01, 3, 0, 0x08, 0x01, 4, 0 }, s.Encode());
        Assert.Equal(new byte[10], WifiTelemetry.Subscription.Off.Encode());
    }

    [Fact]
    public void Sequencer()
    {
        var s = new WifiTelemetry.Sequencer();
        Assert.True(s.Accept(5));
        Assert.False(s.Accept(5));
        Assert.False(s.Accept(4));
        Assert.True(s.Accept(6));
        Assert.True(s.Restarted(0));
        Assert.False(s.Restarted(7));
        // Wrap: 0xFFFF then 0 is in order.
        var w = new WifiTelemetry.Sequencer();
        Assert.True(w.Accept(0xFFFF));
        Assert.True(w.Accept(0));
        Assert.False(w.Accept(0xFFFE));
    }

    [Fact]
    public void SectionTableMatchesTheFirmware()
    {
        Assert.Equal(1, WifiTelemetry.SectionOf[VC.MEAS.LEVELS]);
        Assert.Equal(2, WifiTelemetry.SectionOf[VC.MEAS.RTA_BANDS]);
        Assert.Equal(3, WifiTelemetry.SectionOf[VC.MEAS.RTA_STATUS]);
        Assert.Equal(4, WifiTelemetry.SectionOf[VC.DYN.LIMITER_METERS]);
        Assert.Equal(5, WifiTelemetry.SectionOf[VC.FX.SUBHARM_METER]);
        Assert.Equal(6, WifiTelemetry.SectionOf[VC.FX.UPMIX_STATUS]);
        Assert.Equal(7, WifiTelemetry.SectionOf[VC.SYS.SYSTEM_STATUS]);
        Assert.Equal(8, WifiTelemetry.SectionOf[VC.MEAS.SIGGEN_STATUS]);
        // ctrl_wire.h CW_TS_CMD_*.
        Assert.Equal(0x0910, VC.MEAS.LEVELS.Id);
        Assert.Equal(0x0923, VC.MEAS.RTA_BANDS.Id);
        Assert.Equal(0x0140, VC.SYS.SYSTEM_STATUS.Id);
        Assert.Equal(0x0D47, VC.RADIO.TELEMETRY.Id);
    }

    [Fact]
    public void SubscribesWithWhatTheDisplayReadsAndServesPushes()
    {
        var (_, tel) = Held();
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        Assert.Null(tel.Serve(VC.MEAS.RTA_BANDS, 1, 82));
        Assert.Null(tel.Serve(VC.SYS.SYSTEM_STATUS, 0, 16));
        tel.Evaluate();
        tel.Evaluate();
        var sub = _device.Subscription!.Value;
        Assert.Equal(60, sub.IntervalMs);
        Assert.Equal((1 << 1) | (1 << 2) | (1 << 7), sub.SectionMask);
        Assert.Equal(1 << 1, sub.RtaChannelMask);
        Assert.Equal(1 << 7, sub.SlowMask);
        Assert.Equal(4, sub.SlowDivider);
        Assert.Equal(WifiTelemetry.EpochKind.Known, tel.EpochState);
        Assert.Equal(_device.Epoch, tel.Epoch);

        var band = new byte[82];
        band[1] = 1;
        _device.SendTelemetry(0, 1,
            new WifiTelemetrySection(1, Levels(0x11)),
            new WifiTelemetrySection(2, band),
            new WifiTelemetrySection(7, new byte[16]));
        int levelsPolled = _device.Count(VC.MEAS.LEVELS);
        Assert.Equal(Levels(0x11), tel.Serve(VC.MEAS.LEVELS, 0, 0));
        Assert.Equal(band, tel.Serve(VC.MEAS.RTA_BANDS, 1, 82));
        Assert.Null(tel.Serve(VC.MEAS.RTA_BANDS, 0, 82));   // another channel: not pushed
        Assert.Equal(new byte[16], tel.Serve(VC.SYS.SYSTEM_STATUS, 0, 16));
        Assert.Equal(levelsPolled, _device.Count(VC.MEAS.LEVELS));
        Assert.Equal(3, tel.Counters.Served);
        Assert.True(tel.IsFlowing);
    }

    [Fact]
    public void ServedReplyIsCutToTheLengthAsked()
    {
        var (_, tel) = Held();
        Subscribe(tel);
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(1, Levels(0x22)));
        Assert.Equal(Levels(0x22)[..10], tel.Serve(VC.MEAS.LEVELS, 0, 10));
    }

    [Fact]
    public void FallsBackToPollingWhenPushesStopAndRecovers()
    {
        var (_, tel) = Held();
        Subscribe(tel);
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(1, Levels(1)));
        Assert.NotNull(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        _clock.AdvanceMs(999);
        Assert.NotNull(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        _clock.AdvanceMs(1);
        // A second with no push: the read goes to the device again.
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        Assert.False(tel.IsFlowing);
        tel.Evaluate();
        Assert.Equal(1, tel.Counters.Stalls);
        Assert.Null(tel.Active);
        // After the backoff it subscribes again; pushes serve the reads once more.
        _clock.AdvanceMs(500);
        tel.Serve(VC.MEAS.LEVELS, 0, 0);
        tel.Evaluate();
        Assert.NotNull(tel.Active);
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(1, Levels(2)));
        Assert.Equal(Levels(2), tel.Serve(VC.MEAS.LEVELS, 0, 0));
    }

    [Fact]
    public void OutOfOrderAndDuplicateDatagramsAreDropped()
    {
        var (_, tel) = Held();
        Subscribe(tel);
        var first = new WifiTelemetryPacket(5, 0, 0, 1, _device.Epoch, new[] { new WifiTelemetrySection(1, Levels(5)) });
        var older = first with { Seq = 4, Sections = new[] { new WifiTelemetrySection(1, Levels(4)) } };
        tel.Receive(first);
        tel.Receive(first);
        tel.Receive(older);
        Assert.Equal(Levels(5), tel.Serve(VC.MEAS.LEVELS, 0, 0));
        Assert.Equal(2, tel.Counters.Stale);
    }

    [Fact]
    public void ADatagramOfAnotherEpochIsDropped()
    {
        var (_, tel) = Held();
        Subscribe(tel);
        tel.Receive(new WifiTelemetryPacket(0, 0, 0, 1, (byte)(_device.Epoch - 1), new[] { new WifiTelemetrySection(1, Levels(9)) }));
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        Assert.Equal(1, tel.Counters.OtherEpoch);
    }

    [Fact]
    public void PushesBeforeTheSubscriptionIsAnsweredAreDropped()
    {
        var (_, tel) = Held();
        tel.Receive(new WifiTelemetryPacket(0, 0, 0, 1, 1, new[] { new WifiTelemetrySection(1, Levels(9)) }));
        Assert.Equal(1, tel.Counters.OtherEpoch);
        Assert.Equal(0, tel.Counters.Pushes);
    }

    [Fact]
    public void IdleAnalyserDropsTheBandCopies()
    {
        var (_, tel) = Held();
        tel.Serve(VC.MEAS.RTA_BANDS, 0, 82);
        tel.Serve(VC.MEAS.RTA_STATUS, 0, 24);
        tel.Evaluate();
        tel.Evaluate();
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(2, new byte[82]), new WifiTelemetrySection(3, new byte[24]));
        Assert.NotNull(tel.Serve(VC.MEAS.RTA_BANDS, 0, 82));
        // The analyser went idle: section 3 with no section 2 in the refresh.
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(3, new byte[24]));
        Assert.Null(tel.Serve(VC.MEAS.RTA_BANDS, 0, 82));
        Assert.NotNull(tel.Serve(VC.MEAS.RTA_STATUS, 0, 24));
    }

    [Fact]
    public void DeviceWithoutTheCommandKeepsPolling()
    {
        _device.TelemetrySupported = false;
        var (_, tel) = Held();
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        tel.Evaluate();
        tel.Evaluate();
        Assert.Null(tel.Active);
        Assert.Equal(0, _device.Requests(WifiPacketType.Set).Count(r => r.Command == VC.RADIO.TELEMETRY));
    }

    [Fact]
    public void ResubscribesAfterANewClaim()
    {
        var (_, tel) = Held();
        Subscribe(tel);
        // The device counted us as a new holder: no subscription there any more.
        tel.Claimed();
        Assert.Null(tel.Active);
        tel.Serve(VC.MEAS.LEVELS, 0, 0);
        tel.Evaluate();
        Assert.NotNull(tel.Active);
    }

    [Fact]
    public void NothingIsServedWhenNotHolding()
    {
        var (link, tel) = Held();
        Subscribe(tel);
        _device.SendTelemetry(0, 1, new WifiTelemetrySection(1, Levels(1)));
        link.Stop();
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
    }

    [Fact]
    public void TelemetryOffInTuningPollsAsBefore()
    {
        var (_, tel) = Held(new UdpControlTuning { TelemetryEnabled = false });
        Assert.Null(tel.Serve(VC.MEAS.LEVELS, 0, 0));
        tel.Evaluate();
        Assert.Null(tel.Active);
        Assert.Equal(0, _device.Count(VC.SYS.PAGE_COMMANDS));
    }

    [Fact]
    public void PushesKeepTheLinkOnline()
    {
        var (link, tel) = Held();
        Subscribe(tel);
        for (int i = 0; i < 100; i++)
        {
            _clock.AdvanceMs(60);
            _device.SendTelemetry(0, 1, new WifiTelemetrySection(1, Levels(1)));
        }
        Assert.Equal(WifiLiveness.Online, link.Liveness);
    }
}
