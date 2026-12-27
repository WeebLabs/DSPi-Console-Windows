using DSPiConsole.Core.Rta;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Link.Hub;

namespace DSPiConsole.Core.Tests.Link.Hub;

/// <summary>A device for hub tests: records every request, answers from a
/// script, and can block or be swapped (a new generation).</summary>
internal sealed class FakeHubDevice : IHubDevice
{
    private readonly object _lock = new();
    private readonly List<LinkCmdRequest> _executed = new();
    public HubDeviceInfo Info { get; set; } = new("E46058388B1A2E2C", 1, "1.1.7", 9, 0, Protocol: new LinkDeviceProtocol(1, 0));
    public ulong Generation { get; set; } = 1;
    public bool IsConnected { get; set; } = true;
    /// <summary>When set, Execute waits on it (to hold the queue).</summary>
    public ManualResetEventSlim? Gate;
    public Func<LinkCmdRequest, LinkCmdResponse>? Answer;
    /// <summary>Runs inside Execute, after recording (a notify racing it).</summary>
    public Action<LinkCmdRequest>? During;

    public IReadOnlyList<LinkCmdRequest> Executed
    {
        get { lock (_lock) return _executed.ToList(); }
    }

    public LinkCmdResponse Execute(LinkCmdRequest request)
    {
        lock (_lock) _executed.Add(request);
        During?.Invoke(request);
        Gate?.Wait(TimeSpan.FromSeconds(10));
        return Answer?.Invoke(request)
               ?? new LinkCmdResponse(request.Tag, LinkStatus.Ok,
                   request.Direction == LinkDirection.Get ? new byte[Math.Min((int)request.WLength, 4)] : Array.Empty<byte>());
    }
}

public class CommandRouterTests
{
    private static readonly LinkPolicy Policy = LinkPolicy.Embedded!;
    private static readonly RouterSession Local = new(LinkSessionIds.Local, LinkRole.Admin, true);
    private static readonly RouterSession Remote = new(2, LinkRole.Control);
    private static readonly RouterSession Other = new(3, LinkRole.Control);
    private static readonly RouterSession Viewer = new(4, LinkRole.Viewer);

    private const ushort UserVolume = 0x0560;      // ROUTE.USER_VOLUME: control
    private const ushort Platform = 0x0120;        // SYS.PLATFORM: read
    private const ushort EnterBootloader = 0x0130; // SYS.ENTER_BOOTLOADER: config

    private static LinkCmdRequest Set(ushort id = UserVolume, ushort value = 0, ushort tag = 1) =>
        new(tag, 0, LinkDirection.Set, unchecked((byte)id), value, (ushort)((id & 0xFF00) | 2), payload: new byte[] { 1, 2, 3, 4 });

    private static LinkCmdRequest Get(ushort id = Platform, ushort tag = 1) =>
        new(tag, 0, LinkDirection.Get, unchecked((byte)id), 0, (ushort)((id & 0xFF00) | 2), 7);

    private static RoutedResult Run(CommandRouter router, LinkCmdRequest request, RouterSession session)
    {
        var done = new TaskCompletionSource<RoutedResult>();
        router.Submit(request, session, r => done.TrySetResult(r));
        Assert.True(done.Task.Wait(5000), "the router never answered");
        return done.Task.Result;
    }

    [Fact]
    public void ASetIsRunAndAttributedToItsSession()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        var r = Run(router, Set(tag: 77), Remote);
        Assert.Equal(LinkStatus.Ok, r.Response.Status);
        Assert.Equal(77, r.Response.Tag);
        Assert.Equal(Remote.Id, r.AttributedTo);
        Assert.Single(device.Executed);
    }

    [Fact]
    public void AGetIsNotAttributed()
    {
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy);
        Assert.Equal(0, Run(router, Get(), Remote).AttributedTo);
    }

    [Fact]
    public void AViewerCantWriteAndControlCantConfigure()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Assert.Equal(LinkStatus.Denied, Run(router, Set(), Viewer).Response.Status);
        Assert.Equal(LinkStatus.Denied, Run(router, Set(EnterBootloader), Remote).Response.Status);
        Assert.Equal(LinkStatus.Ok, Run(router, Get(), Viewer).Response.Status);
        Assert.Single(device.Executed);
    }

    [Fact]
    public void ALockKeepsOtherSessionsOutUntilReleased()
    {
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy);
        Assert.True(router.AcquireLock(Remote.Id, TimeSpan.FromSeconds(10)));
        Assert.False(router.AcquireLock(Other.Id, TimeSpan.FromSeconds(10)));
        Assert.Equal(LinkStatus.Locked, Run(router, Set(), Other).Response.Status);
        // The local UI isn't exempt from locks (spec 7.7).
        Assert.Equal(LinkStatus.Locked, Run(router, Set(), Local).Response.Status);
        Assert.Equal(LinkStatus.Ok, Run(router, Set(), Remote).Response.Status);
        router.ReleaseLock(Remote.Id);
        Assert.Equal(LinkStatus.Ok, Run(router, Set(), Other).Response.Status);
    }

    [Fact]
    public void AnExpiredLockCountsAsReleased()
    {
        var now = DateTime.UtcNow;
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy) { Now = () => now };
        Assert.True(router.AcquireLock(Remote.Id, TimeSpan.FromSeconds(5)));
        now += TimeSpan.FromSeconds(6);
        Assert.Null(router.CurrentLockHolder);
        Assert.Equal(LinkStatus.Ok, Run(router, Set(), Other).Response.Status);
        Assert.True(router.AcquireLock(Other.Id, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AClosedSessionsLockGoesWithIt()
    {
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy);
        router.AcquireLock(Remote.Id, TimeSpan.FromSeconds(30));
        router.SessionDidClose(Remote.Id);
        Assert.Null(router.CurrentLockHolder);
    }

    [Fact]
    public void ARemoteSessionIsCappedInFlightButTheLocalUiIsnt()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        using var router = new CommandRouter(0, device, Policy) { MaxInflightPerSession = 2 };
        var pending = new List<Task<RoutedResult>>();
        for (int i = 0; i < 2; i++)
        {
            var tcs = new TaskCompletionSource<RoutedResult>();
            router.Submit(Set(tag: (ushort)i), Remote, r => tcs.TrySetResult(r));
            pending.Add(tcs.Task);
        }
        // Refused at once, answered in turn after the session's earlier two.
        var third = new TaskCompletionSource<RoutedResult>();
        router.Submit(Set(tag: 9), Remote, r => third.TrySetResult(r));

        var local = new List<Task<RoutedResult>>();
        for (int i = 0; i < 5; i++)
        {
            var tcs = new TaskCompletionSource<RoutedResult>();
            router.Submit(Set(), Local, r => tcs.TrySetResult(r));
            local.Add(tcs.Task);
        }
        Assert.False(third.Task.IsCompleted);
        device.Gate.Set();
        Assert.True(Task.WaitAll(pending.Concat(local).ToArray(), 5000));
        Assert.Equal(LinkStatus.RateLimited, third.Task.Result.Response.Status);
        Assert.All(local, t => Assert.Equal(LinkStatus.Ok, t.Result.Response.Status));
        // The cap counts in flight, not ever: room again once answered.
        Assert.Equal(LinkStatus.Ok, Run(router, Set(), Remote).Response.Status);
    }

    [Fact]
    public void CommandsRunInSubmissionOrderAcrossSessions()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { MaxInflightPerSession = 100 };
        var all = new List<Task>();
        for (ushort i = 0; i < 20; i++)
        {
            var tcs = new TaskCompletionSource();
            router.Submit(Set(value: i), i % 2 == 0 ? Remote : Other, _ => tcs.SetResult());
            all.Add(tcs.Task);
        }
        Assert.True(Task.WaitAll(all.ToArray(), 5000));
        Assert.Equal(Enumerable.Range(0, 20).Select(i => (ushort)i), device.Executed.Select(r => r.WValue));
    }

    [Fact]
    public void AttributionGoesToTheOldestWriterInTheWindow()
    {
        var now = DateTime.UtcNow;
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy) { Now = () => now };
        Run(router, Set(value: 1), Remote);
        Run(router, Set(value: 2), Other);
        Assert.Equal(Remote.Id, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(Other.Id, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
        // An extra notify (a merged repeat the firmware sent twice) is still
        // the last writer's while it's fresh, then nobody's.
        Assert.Equal(Other.Id, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
        now += TimeSpan.FromSeconds(1);
        Assert.Equal(0, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void RepeatedWritesToOneParameterMergeAsTheFirmwareCoalesces()
    {
        var now = DateTime.UtcNow;
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy) { Now = () => now };
        for (int i = 0; i < 5; i++) Run(router, Set(value: 7), Remote);
        Run(router, Set(value: 8), Other);
        // One entry for the five repeats, so the next notify is Other's.
        Assert.Equal(Remote.Id, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(Other.Id, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void AnOldWriterExpires()
    {
        var now = DateTime.UtcNow;
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy) { Now = () => now };
        Run(router, Set(), Remote);
        now += TimeSpan.FromSeconds(1);
        Assert.Equal(0, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void AFailedWriteGivesBackItsAttribution()
    {
        var device = new FakeHubDevice { Answer = r => new LinkCmdResponse(r.Tag, LinkStatus.Error) };
        using var router = new CommandRouter(0, device, Policy);
        var r = Run(router, Set(), Remote);
        Assert.Equal(LinkStatus.Error, r.Response.Status);
        Assert.Equal(0, r.AttributedTo);
        Assert.Equal(0, router.ConsumeAttribution(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void ANotifyArrivingDuringTheWriteIsAttributed()
    {
        var device = new FakeHubDevice();
        ushort seen = 0;
        CommandRouter? router = null;
        device.During = _ => seen = router!.ConsumeAttribution(TimeSpan.FromMilliseconds(500));
        using (router = new CommandRouter(0, device, Policy))
            Run(router, Set(), Remote);
        Assert.Equal(Remote.Id, seen);
    }

    // ── Repeated value writes ──

    private const ushort PresetSave = 0x0210;

    /// <summary>Submits while the device is held on a first read, then lets go
    /// and returns the answers by tag.</summary>
    private static Dictionary<ushort, RoutedResult> Behind(FakeHubDevice device, params (LinkCmdRequest Request, RouterSession Session)[] submitted)
    {
        device.Gate = new ManualResetEventSlim(false);
        using var router = new CommandRouter(0, device, Policy);
        var answers = new System.Collections.Concurrent.ConcurrentDictionary<ushort, RoutedResult>();
        router.Submit(Get(tag: 900), Local, _ => { });
        SpinWait.SpinUntil(() => device.Executed.Count == 1, 5000);
        foreach (var (request, session) in submitted)
            router.Submit(request, session, r => answers[r.Response.Tag] = r);
        device.Gate.Set();
        Assert.True(SpinWait.SpinUntil(() => answers.Count == submitted.Length, 5000));
        return new(answers);
    }

    private static ushort[] TagsRun(FakeHubDevice device) => device.Executed.Skip(1).Select(r => r.Tag).ToArray();

    [Fact]
    public void OnlyTheNewestWaitingWriteOfAValueIsSent()
    {
        var device = new FakeHubDevice
        {
            Answer = r => new LinkCmdResponse(r.Tag, r.Tag == 3 ? LinkStatus.VcValue : LinkStatus.Ok, Array.Empty<byte>()),
        };
        var answers = Behind(device, (Set(tag: 1), Remote), (Set(tag: 2), Remote), (Get(tag: 4), Remote), (Set(tag: 3), Remote));
        Assert.Equal(new ushort[] { 4, 3 }, TagsRun(device));
        // The replaced ones answer as the write that replaced them did, each under its own tag.
        Assert.All(new ushort[] { 1, 2, 3 }, t => Assert.Equal(LinkStatus.VcValue, answers[t].Response.Status));
        Assert.Equal(LinkStatus.Ok, answers[4].Response.Status);
    }

    [Fact]
    public void WritesToOtherAddressesOrFromOtherSessionsAreKept()
    {
        var device = new FakeHubDevice();
        var answers = Behind(device, (Set(tag: 1), Remote), (Set(value: 1, tag: 2), Remote), (Set(tag: 3), Other), (Set(tag: 4), Remote));
        Assert.Equal(new ushort[] { 2, 3, 4 }, TagsRun(device));
        Assert.Equal((0, Remote.Id), (answers[1].AttributedTo, answers[4].AttributedTo));
    }

    /// <summary>A save stores what the writes before it set.</summary>
    [Fact]
    public void AWriteIsNotReplacedAcrossAnotherKindOfWrite()
    {
        var device = new FakeHubDevice();
        Behind(device, (Set(tag: 1), Local), (Set(PresetSave, tag: 2), Local), (Set(tag: 3), Local));
        Assert.Equal(new ushort[] { 1, 2, 3 }, TagsRun(device));
    }

    [Fact]
    public void ReplacedWritesCountInFlightUntilAnswered()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        using var router = new CommandRouter(0, device, Policy) { MaxInflightPerSession = 3 };
        var answers = new System.Collections.Concurrent.ConcurrentQueue<LinkStatus>();
        router.Submit(Get(), Local, _ => { });
        for (ushort i = 0; i < 4; i++) router.Submit(Set(tag: i), Remote, r => answers.Enqueue(r.Response.Status));
        device.Gate.Set();
        Assert.True(SpinWait.SpinUntil(() => answers.Count == 4, 5000));
        Assert.Single(answers, LinkStatus.RateLimited);
        for (ushort i = 0; i < 3; i++) Assert.Equal(LinkStatus.Ok, Run(router, Set(tag: i), Remote).Response.Status);
    }

    [Fact]
    public void ACommandForAReplacedBoardAnswersNoDevice()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        using var router = new CommandRouter(0, device, Policy);
        var first = new TaskCompletionSource<RoutedResult>();
        var queued = new TaskCompletionSource<RoutedResult>();
        router.Submit(Get(), Remote, r => first.TrySetResult(r));
        router.Submit(Set(), Remote, r => queued.TrySetResult(r));
        SpinWait.SpinUntil(() => device.Executed.Count == 1, 5000);
        device.Generation = 2;   // a switch while the first runs
        device.Gate.Set();
        Assert.Equal(LinkStatus.NoDevice, first.Task.Result.Response.Status);
        Assert.Equal(LinkStatus.NoDevice, queued.Task.Result.Response.Status);
        Assert.Single(device.Executed);
    }

    [Fact]
    public void ShutdownAnswersEveryQueuedCommand()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        var router = new CommandRouter(0, device, Policy);
        var results = new List<Task<RoutedResult>>();
        for (int i = 0; i < 4; i++)
        {
            var tcs = new TaskCompletionSource<RoutedResult>();
            router.Submit(Set(value: (ushort)i), Local, r => tcs.TrySetResult(r));
            results.Add(tcs.Task);
        }
        router.Shutdown();
        device.Gate.Set();
        Assert.True(Task.WaitAll(results.ToArray(), 5000));
        Assert.All(results.Skip(1), t => Assert.Equal(LinkStatus.NoDevice, t.Result.Response.Status));
        Assert.Equal(LinkStatus.NoDevice, Run(router, Set(), Local).Response.Status);
        router.Dispose();
    }

    [Fact]
    public void AWedgedDeviceTimesOut()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        using var router = new CommandRouter(0, device, Policy) { CommandTimeout = TimeSpan.FromMilliseconds(100) };
        Assert.Equal(LinkStatus.Timeout, Run(router, Get(), Remote).Response.Status);
        device.Gate.Set();
    }

    // ── Analyser sharing (spec 7.15) ──

    private static LinkCmdRequest RtaBands(ushort tag = 1) => Paged(LinkDirection.Get, RtaWire.Bands, 0, 82) with { Tag = tag };
    /// <summary>MEAS.RTA_START (1), RTA_STOP (0) or RTA_RESET (2), each a SET with no data.</summary>
    private static LinkCmdRequest RtaControl(ushort action) =>
        Paged(LinkDirection.Set, action switch { 1 => RtaWire.Start, 0 => RtaWire.Stop, _ => RtaWire.ResetAverages });
    private static bool IsRtaControl(LinkCmdRequest r) => r.CommandId is RtaWire.Start or RtaWire.Stop or RtaWire.ResetAverages;

    [Fact]
    public void AStopIsSwallowedWhileAnotherSessionWatches()
    {
        var now = DateTime.UtcNow;
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { Now = () => now };
        Run(router, RtaBands(), Remote);
        var stop = Run(router, RtaControl(0), Other);
        Assert.Equal(LinkStatus.Ok, stop.Response.Status);
        Assert.Empty(stop.Response.Payload);
        Assert.DoesNotContain(device.Executed, IsRtaControl);
    }

    [Fact]
    public void AStopReachesTheDeviceOnceNobodyElseWatches()
    {
        var now = DateTime.UtcNow;
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { Now = () => now };
        Run(router, RtaBands(), Remote);
        now += TimeSpan.FromSeconds(6);   // the other watcher went quiet
        Run(router, RtaControl(0), Other);
        Assert.Contains(device.Executed, IsRtaControl);
    }

    [Fact]
    public void ASessionsOwnWatchingDoesntSwallowItsStop()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, RtaBands(), Remote);
        Run(router, RtaControl(0), Remote);
        Assert.Contains(device.Executed, IsRtaControl);
    }

    [Fact]
    public void AnotherSessionsPollCountsAsWatching()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { OtherSessionPolls = (codes, excluding) => excluding != Remote.Id && codes.Contains(RtaWire.Bands) };
        Run(router, RtaControl(0), Other);
        Assert.DoesNotContain(device.Executed, IsRtaControl);
    }

    private static int StopsReachingDevice(FakeHubDevice device) =>
        device.Executed.Count(r => r.CommandId == RtaWire.Stop);

    [Fact]
    public void AStopIsSwallowedJustInsideTheWatchWindow()
    {
        var now = DateTime.UtcNow;
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { Now = () => now };
        Run(router, RtaBands(), Remote);
        now += TimeSpan.FromSeconds(4.9);
        var stop = Run(router, RtaControl(0) with { Tag = 2 }, Other);
        Assert.Equal((ushort)2, stop.Response.Tag);
        Assert.Empty(stop.Response.Payload);
        Assert.Equal(0, StopsReachingDevice(device));
    }

    [Fact]
    public void ABandReadQueuedAheadOfAStopCounts()
    {
        var device = new FakeHubDevice { Gate = new ManualResetEventSlim(false) };
        using var router = new CommandRouter(0, device, Policy);
        var first = new TaskCompletionSource<RoutedResult>();
        var stop = new TaskCompletionSource<RoutedResult>();
        router.Submit(Get(), Local, r => first.TrySetResult(r));   // holds the queue
        router.Submit(RtaBands(), Remote, _ => { });
        router.Submit(RtaControl(0), Other, r => stop.TrySetResult(r));
        device.Gate.Set();
        Assert.True(stop.Task.Wait(5000));
        Assert.Empty(stop.Task.Result.Response.Payload);
        Assert.Equal(0, StopsReachingDevice(device));
    }

    [Fact]
    public void StartBinsAndAllBandsCountAsWatching()
    {
        var now = DateTime.UtcNow;
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { Now = () => now };
        var third = new RouterSession(5, LinkRole.Control);
        var fourth = new RouterSession(6, LinkRole.Control);
        Run(router, RtaControl(1), Remote);
        Run(router, RtaControl(0), Other);
        Run(router, Paged(LinkDirection.Get, RtaWire.Bins, 0, 64), third);
        now += TimeSpan.FromSeconds(6);
        Run(router, Paged(LinkDirection.Get, RtaWire.BandsAll, 0, 64), fourth);
        Run(router, RtaControl(0), Other);
        Assert.Equal(0, StopsReachingDevice(device));
    }

    [Fact]
    public void AClosedSessionStopsWatchingAndNothingIsSent()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, RtaBands(), Remote);
        router.SessionDidClose(Remote.Id);
        Assert.DoesNotContain(device.Executed, IsRtaControl);
        Run(router, RtaControl(0), Other);
        Assert.Equal(1, StopsReachingDevice(device));
    }

    [Fact]
    public void StartAndResetAreAlwaysForwarded()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, RtaBands(), Remote);
        Run(router, RtaControl(1), Other);
        Run(router, RtaControl(2), Other);
        Assert.Equal(new[] { RtaWire.Start, RtaWire.ResetAverages }, device.Executed.Where(IsRtaControl).Select(r => r.CommandId));
    }

    // ── The paged protocol (firmware 1.1.7) ──

    private static LinkCmdRequest Paged(LinkDirection dir, ushort command, ushort value = 0, ushort length = 0, byte[]? payload = null) =>
        new(1, 0, dir, (byte)command, value, (ushort)((command & 0xFF00) | 2), length, payload);

    /// <summary>Spec 1.3: the policy is keyed by command ID, so a paged
    /// request is served to any session its role permits.</summary>
    [Fact]
    public void APagedRequestIsServedByThePolicy()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        var gain = Paged(LinkDirection.Get, 0x0521, 0, 4);
        Assert.Equal(LinkStatus.Ok, Run(router, gain, Local).Response.Status);
        Assert.Equal(LinkStatus.Ok, Run(router, gain, Viewer).Response.Status);
        Assert.Equal(LinkStatus.Denied, Run(router, Paged(LinkDirection.Set, 0x0521, 1, payload: new byte[4]), Viewer).Response.Status);
        Assert.Equal(2, device.Executed.Count);
    }

    /// <summary>A 1.1.6 opcode (page 0) names no command in the table, so it
    /// is config: refused to everyone but an admin.</summary>
    [Fact]
    public void APageZeroRequestIsConfig()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        var legacy = new LinkCmdRequest(1, 0, LinkDirection.Get, 0x50, 9, 2, 24);
        Assert.Equal(LinkStatus.Denied, Run(router, legacy, Remote).Response.Status);
        Assert.Empty(device.Executed);
    }

    [Fact]
    public void APagedSetIsAWriteAndAPagedGetIsNot()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, Paged(LinkDirection.Get, 0x0521, 0, 4), Local);
        Assert.Equal((ushort)0, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
        Run(router, Paged(LinkDirection.Set, 0x0521, 1, payload: new byte[4]), Local);
        Assert.Equal(Local.Id, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void RepeatedPagedWritesMergePerCommandAndAddress()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) ;
        Run(router, Paged(LinkDirection.Set, 0x0521, 1, payload: new byte[4]), Local);
        Run(router, Paged(LinkDirection.Set, 0x0621, 1, payload: new byte[4]), Local);   // same number, another page
        Run(router, Paged(LinkDirection.Set, 0x0521, 1, payload: new byte[4]), Local);   // a repeat: merges
        Run(router, Paged(LinkDirection.Set, 0x0521, 1, payload: new byte[4]), Remote);
        var window = TimeSpan.FromSeconds(1);
        Assert.Equal(new[] { Local.Id, Local.Id, Remote.Id },
            new[] { router.ConsumeAttribution(window), router.ConsumeAttribution(window), router.ConsumeAttribution(window) });
    }

    [Fact]
    public void APagedStopIsSwallowedWhileAnotherSessionWatches()
    {
        var now = DateTime.UtcNow;
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy) { Now = () => now };
        Run(router, Paged(LinkDirection.Get, RtaWire.Bins, 0, 256), Remote);
        var stop = Run(router, Paged(LinkDirection.Set, RtaWire.Stop), Local);
        Assert.Equal(LinkStatus.Ok, stop.Response.Status);
        Assert.Empty(stop.Response.Payload);
        Assert.DoesNotContain(device.Executed, r => CommandRouter.CommandId(r) == RtaWire.Stop);

        now += TimeSpan.FromSeconds(6);   // the other watcher went quiet
        Run(router, Paged(LinkDirection.Set, RtaWire.Stop), Local);
        Assert.Contains(device.Executed, r => CommandRouter.CommandId(r) == RtaWire.Stop);
    }

    [Fact]
    public void PagedAnalyserControlLeavesNoAttributionBehind()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, Paged(LinkDirection.Set, RtaWire.Start), Local);
        Run(router, Paged(LinkDirection.Set, RtaWire.ResetAverages), Local);
        Assert.Equal((ushort)0, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
    }

    /// <summary>START, STOP and reset never notify, so they leave nothing in
    /// the attribution queue for another session's notification to take.</summary>
    [Fact]
    public void AnalyserControlLeavesNoAttributionBehind()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, RtaControl(1), Local);
        Run(router, Set(), Remote);
        Assert.Equal(Remote.Id, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
    }

    /// <summary>The other SETs the firmware documents as silent leave nothing
    /// behind either (OUTPUT.LATENCY, FX.SUBHARM_SOLO, and on the
    /// control-surface page all but the aux state and level).</summary>
    [Theory]
    [InlineData(0x0420)]
    [InlineData(0x082B)]
    [InlineData(0x0A23)]   // CS.BINDING
    [InlineData(0x0A21)]   // CS.SLOT_NAME
    [InlineData(0x0A5A)]   // CS.AUTO_TRIGGER
    [InlineData(0x0A70)]   // CS.DISPLAY_CONFIG
    public void SilentSetsLeaveNoAttributionBehind(ushort id)
    {
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy);
        Run(router, Paged(LinkDirection.Set, id, 0, payload: new byte[1]), Local);
        Assert.Equal((ushort)0, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
    }

    /// <summary>The aux outputs do notify with a source (CS_AUX).</summary>
    [Theory]
    [InlineData(0x0A60)]
    [InlineData(0x0A61)]
    public void AuxSetsAreAttributed(ushort id)
    {
        using var router = new CommandRouter(0, new FakeHubDevice(), Policy);
        Run(router, Paged(LinkDirection.Set, id, 0, payload: new byte[1]), Remote);
        Assert.Equal(Remote.Id, router.ConsumeAttribution(TimeSpan.FromSeconds(1)));
    }

    /// <summary>A control session may write the sound as one bulk image, not the
    /// device part of it (spec 6.3).</summary>
    [Fact]
    public void ABulkWriteOfTheDevicePartIsRefusedBelowAdmin()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        var control = new RouterSession(9, LinkRole.Control);
        var sound = new byte[5692];
        var whole = new byte[5692];
        whole[12] = 1;
        Assert.Equal(LinkStatus.Ok, Run(router, Paged(LinkDirection.Set, 0x0240, 0, payload: sound), control).Response.Status);
        Assert.Equal(LinkStatus.Denied, Run(router, Paged(LinkDirection.Set, 0x0240, 0, payload: whole), control).Response.Status);
        Assert.Equal(LinkStatus.Ok, Run(router, Paged(LinkDirection.Set, 0x0240, 0, payload: whole), Local).Response.Status);
    }

    [Fact]
    public void TheParameterKeyIsTheAddress()
    {
        var a = Paged(LinkDirection.Set, 0x0610, 0x0305, payload: new byte[16]);
        var b = Paged(LinkDirection.Set, 0x0610, 0x0306, payload: new byte[16]);
        Assert.NotEqual(CommandRouter.ParameterKey(a), CommandRouter.ParameterKey(b));
    }

    [Fact]
    public void StatsCountCommandsAndErrors()
    {
        var device = new FakeHubDevice();
        using var router = new CommandRouter(0, device, Policy);
        Run(router, Get(), Remote);
        Run(router, Set(), Viewer);   // denied
        var (cmds, errors, rtt) = router.Stats;
        Assert.Equal(2, cmds);
        Assert.Equal(1, errors);
        Assert.True(rtt >= 0);
    }
}
