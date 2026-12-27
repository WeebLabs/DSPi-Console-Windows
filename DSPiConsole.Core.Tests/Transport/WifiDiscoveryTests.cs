using System.Net;
using System.Text;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>Directed broadcasts, the DISCOVER round, merging DISCOVER and
/// DNS-SD sightings, expiry, and the client identity. Port of the Mac's
/// WiFiDiscoveryTests and the identity half of WiFiControlHolderTests.</summary>
public class WifiDiscoveryTests
{
    private const string Serial = "0123456789ABCDEF";

    private static uint Ip(string s) => WifiBroadcast.ParseIPv4(s)!.Value;

    private static WifiInterfaceRecord If(string addr, string mask, bool up = true, bool loop = false, bool p2p = false) =>
        new("en0", up, loop, p2p, Ip(addr), Ip(mask));

    // ── Broadcasts ──

    [Fact]
    public void ComputedBroadcastForA24() =>
        Assert.Equal(new[] { "192.168.1.255" }, WifiBroadcast.DirectedBroadcasts(new[] { If("192.168.1.20", "255.255.255.0") }));

    [Fact]
    public void SkippedInterfaces()
    {
        var list = WifiBroadcast.DirectedBroadcasts(new[]
        {
            If("10.0.0.5", "255.255.255.0", up: false),
            If("127.0.0.1", "255.0.0.0", loop: true),
            If("10.8.0.2", "255.255.255.0", p2p: true),
            If("10.9.0.2", "255.255.255.254"),
            If("10.9.0.3", "255.255.255.255"),
            If("172.16.4.9", "255.255.0.0"),
            If("172.16.9.9", "255.255.0.0"),   // same broadcast: listed once
        });
        Assert.Equal(new[] { "172.16.255.255" }, list);
    }

    [Fact]
    public void SystemInterfacesReadWithoutThrowing() => Assert.NotNull(WifiBroadcast.SystemInterfaces());

    [Fact]
    public void ParseIPv4()
    {
        Assert.Equal(0xC0A80114u, WifiBroadcast.ParseIPv4("192.168.1.20"));
        Assert.Null(WifiBroadcast.ParseIPv4("dspi.local"));
        Assert.Null(WifiBroadcast.ParseIPv4("1.2.3.256"));
        Assert.Equal("10.1.2.3", WifiBroadcast.Dotted(0x0A010203));
    }

    // ── The round ──

    private sealed class FakeDiscoverSocket : IWifiDiscoverSocket
    {
        public readonly List<(byte[] Data, IPEndPoint To)> Sent = new();
        public Action<byte[], string>? Handler;
        public bool Disposed;
        public void StartReceiving(Action<byte[], string> handler) => Handler = handler;
        public void Send(byte[] datagram, IPEndPoint destination) => Sent.Add((datagram, destination));
        public void Dispose() => Disposed = true;
    }

    private static byte[] Reply(string serial, string name = "DSPi-Test", byte holderFlags = 0) =>
        WifiWireTests.DiscoverReply(Payload97(serial, name, holderFlags));

    private static byte[] Payload97(string serial, string name, byte holderFlags)
    {
        var p = WifiWireTests.DiscoverPayload(97, serial: Encoding.ASCII.GetBytes(serial), name: name);
        for (int i = 64; i < 97; i++) p[i] = 0;
        p[64] = holderFlags;
        if ((holderFlags & 2) != 0) Encoding.UTF8.GetBytes("Studio Mac").CopyTo(p, 73);
        return p;
    }

    [Fact]
    public void RoundSendsToLimitedDirectedAndKnownAddresses()
    {
        var dests = WifiDiscoverRound.Destinations(new[] { "192.168.1.255", "10.0.0.255" },
            new[] { new WifiAddress("192.168.1.30", 43715), new WifiAddress("10.0.0.255", 43715), new WifiAddress("dspi.local", 43715) });
        Assert.Equal(new[] { "255.255.255.255", "192.168.1.255", "10.0.0.255", "192.168.1.30", "dspi.local" }, dests.Select(d => d.Host));
        var clock = new ManualWifiClock();
        var socket = new FakeDiscoverSocket();
        IReadOnlyList<WifiAdvert>? got = null;
        var round = new WifiDiscoverRound(socket, dests, TimeSpan.FromSeconds(1), 0x5150, r => got = r, clock);
        round.Start();
        // A host name is skipped: it would need a blocking lookup.
        Assert.Equal(4, socket.Sent.Count);
        Assert.All(socket.Sent, s => Assert.Equal(WifiWire.DiscoverRequest(0x5150), s.Data));
        Assert.Equal(IPAddress.Broadcast, socket.Sent[0].To.Address);
        socket.Handler!(Reply(Serial), "192.168.1.30");
        socket.Handler!(Reply(Serial, "Again"), "192.168.1.30");   // same source: the first wins
        socket.Handler!(new byte[] { 1, 2, 3 }, "192.168.1.31");    // garbage
        Assert.Null(got);
        clock.AdvanceMs(1000);
        var advert = Assert.Single(got!);
        Assert.Equal("DSPi-Test", advert.Name);
        Assert.Equal(Serial, advert.Serial);
        Assert.True(socket.Disposed);
        // Late replies after the end are ignored.
        socket.Handler!(Reply("FEDCBA9876543210"), "192.168.1.40");
        Assert.Single(got!);
    }

    [Fact]
    public void CoordinatorPublishesRoundResultsWithTheHolderAndStops()
    {
        var clock = new ManualWifiClock();
        var sockets = new List<FakeDiscoverSocket>();
        var discovery = new WifiDiscovery(() => { var s = new FakeDiscoverSocket(); sockets.Add(s); return s; },
            () => new[] { If("192.168.1.20", "255.255.255.0") }, null, clock);
        IReadOnlyList<WifiDiscoveredDevice>? published = null;
        discovery.DevicesChanged += (_, d) => published = d;
        discovery.Start();
        Assert.Single(sockets);
        sockets[0].Handler!(Reply(Serial, holderFlags: 2), "192.168.1.30");
        var device = Assert.Single(published!);   // as it arrives, not at the end of the round
        clock.AdvanceMs(1000);
        Assert.Equal($"sn:{Serial}", device.Id);
        Assert.Equal("192.168.1.30", device.Host);
        Assert.Equal("Studio Mac", device.Holder!.Name);
        Assert.Equal(1, discovery.RoundsCompleted);
        // The next round 5 s after the first.
        clock.AdvanceMs(4000);
        Assert.Equal(2, sockets.Count);
        discovery.Stop();
        Assert.Empty(published!);
        Assert.True(sockets[1].Disposed);
    }

    [Fact]
    public void RoundsRunEverySecondWhileFast()
    {
        var clock = new ManualWifiClock();
        int rounds = 0;
        using var discovery = new WifiDiscovery(() => { rounds++; return new FakeDiscoverSocket(); }, () => Array.Empty<WifiInterfaceRecord>(), null, clock);
        discovery.Start();
        clock.AdvanceMs(1000);
        Assert.Equal(1, rounds);
        discovery.FastRounds = true;   // one at once, then each second
        Assert.Equal(2, rounds);
        clock.AdvanceMs(1000);
        clock.AdvanceMs(1000);
        Assert.Equal(4, rounds);
        discovery.FastRounds = false;
        clock.AdvanceMs(1000);   // already booked
        clock.AdvanceMs(4000);
        Assert.Equal(5, rounds);
        clock.AdvanceMs(1000);
        Assert.Equal(6, rounds);
    }

    [Fact]
    public async Task ANewDnsSdAdvertStartsARound()
    {
        var dns = new FakeDns();
        const string full = "DSPi-0001._dspi._udp.local";
        dns.Services[full] = new DnsSdService(full, "dspi-0001.local.", 43715,
            new Dictionary<string, string> { ["wire"] = "1", ["sn"] = Serial }, new[] { IPAddress.Parse("192.0.2.10") }, 3);
        var clock = new ManualWifiClock();
        int rounds = 0;
        using var discovery = new WifiDiscovery(() => { Interlocked.Increment(ref rounds); return new FakeDiscoverSocket(); },
            () => Array.Empty<WifiInterfaceRecord>(), dns, clock);
        discovery.Start();
        clock.AdvanceMs(1000);
        Assert.Equal(1, rounds);
        dns.Announce(full);
        for (int i = 0; i < 100 && Volatile.Read(ref rounds) < 2; i++) await Task.Delay(10);
        Assert.Equal(2, rounds);
    }

    // ── Merging ──

    private static WifiAdvert Discover(string host, string? serial, string? mac = "02:00:00:00:00:01", string? name = "DSPi") =>
        new(WifiAdvertSource.Discover, serial, mac, host, 43715, 1, null, 1, 1, name, true, null, null);

    private static WifiAdvert DnsSd(string host, string? serial, string instance = "DSPi-0001") =>
        new(WifiAdvertSource.DnsSd, serial, null, host, 43715, 1, null, 1, 1, null, null, instance, null);

    private static IReadOnlyList<WifiDiscoveredDevice> Merge(params (WifiAdvert A, double T)[] s) =>
        WifiDiscoveryMerger.Merge(s.Select(x => new WifiSighting(x.A, TimeSpan.FromSeconds(x.T))).ToList());

    [Fact]
    public void DiscoverAndDnsSdWithSerialMerge()
    {
        var d = Assert.Single(Merge((Discover("192.0.2.10", Serial), 1), (DnsSd("192.0.2.11", Serial), 2)));
        Assert.Equal($"sn:{Serial}", d.Id);
        Assert.Equal("192.0.2.11", d.Host);   // freshest address
        Assert.Equal("DSPi", d.Name);          // DISCOVER's name
        Assert.Equal("DSPi-0001", d.DnsSdInstance);
        Assert.Equal(2, d.Sources.Count);
    }

    [Fact]
    public void DnsSdWithoutSerialJoinsByHost()
    {
        var d = Assert.Single(Merge((Discover("192.0.2.10", null), 1), (DnsSd("192.0.2.10", null), 1)));
        Assert.Equal("mac:02:00:00:00:00:01", d.Id);
    }

    [Fact]
    public void DnsSdWithoutSerialOnOtherHostStaysApart() =>
        Assert.Equal(2, Merge((Discover("192.0.2.10", null), 1), (DnsSd("192.0.2.11", null), 1)).Count);

    [Fact]
    public void TwoDevicesStayDistinct() =>
        Assert.Equal(2, Merge((Discover("192.0.2.10", Serial), 1), (Discover("192.0.2.11", "FEDCBA9876543210", "02:00:00:00:00:02"), 1)).Count);

    [Fact]
    public void SerialWinsOverMacAsKey()
    {
        // Same MAC, two serials: two devices (serials decide on their own).
        Assert.Equal(2, Merge((Discover("192.0.2.10", Serial), 1), (Discover("192.0.2.11", "FEDCBA9876543210"), 1)).Count);
    }

    [Fact]
    public void DnsSdOnlyDeviceIsNamedByItsInstance()
    {
        var d = Assert.Single(Merge((DnsSd("192.0.2.10", null, "Living Room"), 1)));
        Assert.Equal("Living Room", d.Name);
        Assert.Equal("host:192.0.2.10", d.Id);
    }

    // ── Expiry ──

    [Fact]
    public void DiscoverSightingExpiresAfterMissedRounds()
    {
        var table = new WifiSightingTable();
        table.ApplyRound(new[] { Discover("192.0.2.10", Serial) }, TimeSpan.FromSeconds(0));
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(5));
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(10));
        Assert.Single(table.Devices);
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(15));
        Assert.Empty(table.Devices);
    }

    /// <summary>Rounds a second apart: three misses alone say little.</summary>
    [Fact]
    public void QuickMissesDoNotExpireASightingBefore10Seconds()
    {
        var table = new WifiSightingTable();
        table.ApplyRound(new[] { Discover("192.0.2.10", Serial) }, TimeSpan.Zero);
        for (int s = 1; s < 10; s++) table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(s));
        Assert.Single(table.Devices);
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(10));
        Assert.Empty(table.Devices);
    }

    [Fact]
    public void DiscoverSightingExpiresByAge()
    {
        var table = new WifiSightingTable();
        table.ApplyRound(new[] { Discover("192.0.2.10", Serial) }, TimeSpan.Zero);
        table.Expire(TimeSpan.FromSeconds(29));
        Assert.Single(table.Devices);
        table.Expire(TimeSpan.FromSeconds(30));
        Assert.Empty(table.Devices);
    }

    [Fact]
    public void ReplyResetsMissedRounds()
    {
        var table = new WifiSightingTable();
        table.ApplyRound(new[] { Discover("192.0.2.10", Serial) }, TimeSpan.Zero);
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(5));
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(10));
        table.ApplyRound(new[] { Discover("192.0.2.10", Serial) }, TimeSpan.FromSeconds(15));
        table.ApplyRound(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(20));
        Assert.Single(table.Devices);
    }

    [Fact]
    public void DnsSdWithdrawal()
    {
        var table = new WifiSightingTable();
        table.SetDnsSd(new[] { DnsSd("192.0.2.10", Serial) }, TimeSpan.Zero);
        Assert.Single(table.Devices);
        table.SetDnsSd(Array.Empty<WifiAdvert>(), TimeSpan.FromSeconds(1));
        Assert.Empty(table.Devices);
    }

    // ── DNS-SD browse ──

    private sealed class FakeDns : IDnsSdBrowser
    {
        public readonly Dictionary<string, DnsSdService> Services = new();
        public string? Type;
        public event EventHandler<string>? Found;
        public event EventHandler<string>? Lost;
        public void Start(string serviceType) => Type = serviceType;
        public void Stop() => Type = null;
        public Task<DnsSdService?> ResolveAsync(string instance, TimeSpan timeout)
        {
            lock (Services) return Task.FromResult(Services.GetValueOrDefault(instance));
        }
        public void Announce(string instance) => Found?.Invoke(this, instance);
        public void Goodbye(string instance) => Lost?.Invoke(this, instance);
        public void Dispose() { }
    }

    [Fact]
    public async Task DnsSdBrowseResolvesToIPv4AndWithdraws()
    {
        var dns = new FakeDns();
        const string full = "DSPi-0001._dspi._udp.local";
        dns.Services[full] = new DnsSdService(full, "dspi-0001.local.", 43715,
            new Dictionary<string, string> { ["wire"] = "1", ["sn"] = Serial, ["plat"] = "rp2040" },
            new[] { IPAddress.Parse("fe80::1"), IPAddress.Parse("192.0.2.10") }, 3);
        var browser = new WifiDnsSdBrowser(dns);
        IReadOnlyList<WifiAdvert>? seen = null;
        browser.Changed += (_, a) => seen = a;
        browser.Start();
        Assert.Equal("_dspi._udp", dns.Type);
        dns.Announce(full);
        for (int i = 0; i < 100 && seen == null; i++) await Task.Delay(10);
        var advert = Assert.Single(seen!);
        Assert.Equal("192.0.2.10", advert.Host);
        Assert.Equal(Serial, advert.Serial);
        Assert.Equal("DSPi-0001", advert.Instance);
        dns.Goodbye(full);
        Assert.Empty(seen!);
    }

    // ── Client identity ──

    [Fact]
    public void ClientIdIsMadeOnceAndKept()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dspi-wifi-id-{Guid.NewGuid():N}.txt");
        try
        {
            var first = new WifiClientIdStore(path).Load();
            Assert.Equal(8, first.Length);
            Assert.Contains(first, b => b != 0);
            Assert.Equal(first, new WifiClientIdStore(path).Load());
            // A damaged or all-zero value is replaced.
            File.WriteAllText(path, "0000000000000000");
            var fresh = new WifiClientIdStore(path).Load();
            Assert.Contains(fresh, b => b != 0);
            File.WriteAllText(path, "zz");
            Assert.Equal(8, new WifiClientIdStore(path).Load().Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PcNameIsTheMachineNameCut()
    {
        Assert.Equal(WifiWire.TruncatedName(Environment.MachineName, 24), WifiClientIdentity.PcName());
        Assert.Equal("Studio", WifiClientIdentity.PcName("  Studio  "));
        Assert.Equal("PC", WifiClientIdentity.PcName(" "));
    }
}
