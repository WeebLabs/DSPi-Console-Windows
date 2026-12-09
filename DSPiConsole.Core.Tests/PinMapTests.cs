using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests;

/// <summary>The pin map store against a scripted board (port of the Mac's
/// PinMapTests).</summary>
public class PinMapTests
{
    private static readonly PinMapShape Shape = new(PinOutputs: 5, SpdifInputs: 4, I2sPairs: 4, CsTypes: [1, 3]);

    /// <summary>Answers the pin map commands from a scripted state.</summary>
    private sealed class Board
    {
        private readonly object _lock = new();
        private uint _pinGen = 5;
        public uint PinGen { get { lock (_lock) return _pinGen; } set { lock (_lock) _pinGen = value; } }
        public ulong Connection = 1;
        public LinkStatus? RefuseAll;
        public volatile bool ClaimsBusy;
        /// <summary>Bump the generation after this many availability reads (once).</summary>
        public int? BumpAfterAvailReads;
        private readonly List<VendorCommand> _reads = new();

        private static byte[] Le(ulong v, int n) => Enumerable.Range(0, n).Select(i => (byte)(v >> (8 * i))).ToArray();
        private static bool IsAvail(VendorCommand c) => VendorCommandRegistry.Info(c)?.Name.EndsWith("PIN_AVAIL") == true;

        public int AvailReads { get { lock (_lock) return _reads.Count(IsAvail); } }

        public LinkStatus Read(VendorCommand cmd, ushort wValue, int length, out byte[] data)
        {
            data = [];
            lock (_lock) _reads.Add(cmd);
            if (RefuseAll is { } r) return r;
            uint g = PinGen;
            if (cmd == VC.SYS.PIN_STATE) { data = [.. Le(g, 4), 30, 1, 0, 0, .. Le(0x3C7F_FFFF, 8), .. Le(0, 8)]; return LinkStatus.Ok; }
            if (cmd == VC.SYS.PIN_CLAIMS)
            {
                if (ClaimsBusy) return LinkStatus.VcBusy;
                data = [.. Le(g, 4), 1, 0, 0, 0, 6, 1, 0, 0];
                return LinkStatus.Ok;
            }
            if (cmd == VC.CS.BINDING_PIN_AVAIL) { data = [0, 0, 1, 1, .. Le(g, 4), .. Le(0xFF, 8), .. Le(0x0F, 8), .. new byte[56]]; return LinkStatus.Ok; }
            if (!IsAvail(cmd)) return LinkStatus.VcUnknown;
            lock (_lock)
                if (BumpAfterAvailReads is int n && _reads.Count(IsAvail) == n) { BumpAfterAvailReads = null; _pinGen = g + 1; }
            byte roles = (byte)(cmd == VC.XPORT.UART_PIN_AVAIL || cmd == VC.XPORT.I2C_PIN_AVAIL ? 2 : 1);
            var bytes = new List<byte> { 0, 0, roles, roles };
            bytes.AddRange(Le(g, 4));
            for (int i = 0; i < roles * roles; i++) { bytes.AddRange(Le(0xFF, 8)); bytes.AddRange(Le(0xF0, 8)); }
            data = bytes.ToArray();
            return LinkStatus.Ok;
        }
    }

    private static PinMap Map(Board b) => new(b.Read, () => Volatile.Read(ref b.Connection))
    {
        BusyRetryDelay = TimeSpan.FromMilliseconds(10),
        TransientRetryDelay = TimeSpan.FromMilliseconds(10),
    };

    private static async Task Until(Func<bool> cond, int ms = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond())
        {
            if (DateTime.UtcNow > end) Assert.Fail("Timed out waiting.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AnUnwatchedRefreshReadsStateAndClaimsOnly()
    {
        var b = new Board();
        var map = Map(b);
        map.UpdateShape(Shape);
        map.RequestRefresh(force: true);
        await Until(() => map.Snapshot.State != null);
        Assert.Equal(PinMapSupport.Supported, map.Snapshot.Support);
        Assert.Equal(5u, map.Snapshot.PinGeneration);
        Assert.Single(map.Snapshot.Claims);
        Assert.Equal(0, b.AvailReads);
        Assert.Empty(map.Snapshot.Avail);
    }

    [Fact]
    public async Task WatchingSweepsEveryKey()
    {
        var b = new Board();
        var map = Map(b);
        map.Watch(Shape);
        await Until(() => map.Snapshot.SweptGeneration != null);
        Assert.Equal(Shape.Keys.Count(), map.Snapshot.Avail.Count);
        Assert.Equal([4, 5, 6, 7], map.Snapshot[PinAvailKey.Output(4)]!.FreePins());
        Assert.Equal(2, map.Snapshot[PinAvailKey.Uart]!.GroupCount);

        // Same generation, not forced: nothing is read again.
        int before = b.AvailReads;
        map.RequestRefresh();
        await map.IdleAsync();
        Assert.Equal(before, b.AvailReads);
    }

    [Fact]
    public async Task AGenerationMovingMidSweepRereads()
    {
        var b = new Board { BumpAfterAvailReads = 3 };
        var map = Map(b);
        map.Watch(Shape);
        await Until(() => map.Snapshot.SweptGeneration == 6);
        Assert.Equal(6u, map.Snapshot.PinGeneration);
        Assert.All(map.Snapshot.Avail.Values, a => Assert.Equal(6u, a.Generation));
    }

    [Theory]
    [InlineData(LinkStatus.VcUnknown, PinMapSupport.Absent)]
    [InlineData(LinkStatus.Denied, PinMapSupport.Denied)]
    [InlineData(LinkStatus.Error, PinMapSupport.Failed)]
    public async Task ARefusedStateRead(LinkStatus refusal, PinMapSupport support)
    {
        var b = new Board { RefuseAll = refusal };
        var map = Map(b);
        var raised = 0;
        map.Changed += (_, _) => Interlocked.Increment(ref raised);
        map.RequestRefresh(force: true);
        await Until(() => map.Snapshot.Support != PinMapSupport.Unknown);
        Assert.Equal(support, map.Snapshot.Support);
        Assert.NotNull(map.Snapshot.UnavailableReason);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref raised)); // a retry finding the same answer raises nothing
    }

    /// <summary>A lock held by another session keeps the old data and reads
    /// once, not once per command.</summary>
    [Fact]
    public async Task LockedKeepsOldDataAndStopsEarly()
    {
        var b = new Board();
        var map = Map(b);
        map.Watch(Shape);
        await Until(() => map.Snapshot.SweptGeneration != null);
        var old = map.Snapshot;
        b.RefuseAll = LinkStatus.Locked;
        int before = b.AvailReads;
        map.RequestRefresh(force: true);
        await Task.Delay(150);
        Assert.Same(old, map.Snapshot);
        Assert.Equal(before, b.AvailReads);
    }

    [Fact]
    public async Task BusyClaimsDoNotFailTheSnapshot()
    {
        var b = new Board { ClaimsBusy = true };
        var map = Map(b);
        map.Watch(Shape);
        await Until(() => map.Snapshot.SweptGeneration != null);
        Assert.Equal(Shape.Keys.Count(), map.Snapshot.Avail.Count);
        b.ClaimsBusy = false;
        await Until(() => map.Snapshot.Claims.Count == 1);
    }

    [Fact]
    public async Task ACsSlotFetchesEveryType()
    {
        var b = new Board();
        var map = Map(b);
        map.WatchCs(2, Shape);
        await Until(() => map.Snapshot.Cs.Count == 2);
        Assert.Equal([0, 1, 2, 3], map.Snapshot.CsAvail(2, 3)!.FreePins());
        Assert.Empty(map.Snapshot.Avail);
    }

    [Fact]
    public async Task AConnectionChangeDropsTheResult()
    {
        var b = new Board();
        var map = Map(b);
        map.RequestRefresh(force: true);
        Volatile.Write(ref b.Connection, 2);
        await map.IdleAsync();
        Assert.Null(map.Snapshot.State);
    }

    [Fact]
    public async Task ResetDropsEverything()
    {
        var b = new Board();
        var map = Map(b);
        map.RequestRefresh(force: true);
        await Until(() => map.Snapshot.State != null);
        PinMapSnapshot? last = null;
        map.Changed += (_, s) => last = s;
        map.Reset();
        Assert.Same(PinMapSnapshot.Empty, map.Snapshot);
        Assert.Same(PinMapSnapshot.Empty, last);
    }
}
