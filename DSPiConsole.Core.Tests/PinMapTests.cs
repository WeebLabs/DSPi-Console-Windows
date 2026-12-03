using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using Xunit;

namespace DSPiConsole.Core.Tests;

public sealed class PinMapTests
{
    private sealed class FakePinTransport : IPinMapTransport
    {
        private readonly object _lock = new();
        private uint _pinGen = 5;

        public ulong Generation { get; set; } = 1;
        public LinkStatus? RefuseAll { get; set; }
        public bool ClaimsBusy { get; set; }
        public int? BumpAfterAvailReads { get; set; }
        public List<VendorCommand> Reads { get; } = new();

        public uint PinGen
        {
            get { lock (_lock) return _pinGen; }
            set { lock (_lock) _pinGen = value; }
        }

        public int AvailReadCount()
        {
            lock (_lock)
                return Reads.Count(c => VendorCommandRegistry.Info(c)?.Name.EndsWith("PIN_AVAIL") == true);
        }

        private static byte[] Le(ulong v, int n)
        {
            var b = new byte[n];
            for (int i = 0; i < n; i++) b[i] = (byte)((v >> (8 * i)) & 0xFF);
            return b;
        }

        public LinkStatus ControlIn(VendorCommand command, ushort value, int length, out byte[] data)
        {
            lock (_lock) Reads.Add(command);
            if (RefuseAll is { } refused)
            {
                data = Array.Empty<byte>();
                return refused;
            }

            uint g = PinGen;
            if (command == VC.SYS.PIN_STATE)
            {
                data = new byte[24];
                Le(g, 4).CopyTo(data, 0);
                data[4] = 30;
                data[5] = 1;
                Le(0x3C7F_FFFF, 8).CopyTo(data, 8);
                return LinkStatus.Ok;
            }

            if (command == VC.SYS.PIN_CLAIMS)
            {
                if (ClaimsBusy)
                {
                    data = Array.Empty<byte>();
                    return LinkStatus.VcBusy;
                }
                data = new byte[12];
                Le(g, 4).CopyTo(data, 0);
                data[4] = 1;
                data[8] = 6;
                data[9] = 1;
                data[10] = 0;
                data[11] = 0;
                return LinkStatus.Ok;
            }

            if (command == VC.CS.BINDING_PIN_AVAIL)
            {
                data = new byte[80];
                data[2] = 1;
                data[3] = 1;
                Le(g, 4).CopyTo(data, 4);
                Le(0xFF, 8).CopyTo(data, 8);
                Le(0x0F, 8).CopyTo(data, 16);
                return LinkStatus.Ok;
            }

            if (VendorCommandRegistry.Info(command)?.Name.EndsWith("PIN_AVAIL") == true)
            {
                int availReads = AvailReadCount();
                if (BumpAfterAvailReads is { } n && availReads == n)
                {
                    BumpAfterAvailReads = null;
                    PinGen = g + 1;
                }
                byte roles = (command == VC.XPORT.UART_PIN_AVAIL || command == VC.XPORT.I2C_PIN_AVAIL) ? (byte)2 : (byte)1;
                byte groups = roles;
                data = new byte[8 + 16 * groups * roles];
                data[2] = groups;
                data[3] = roles;
                Le(g, 4).CopyTo(data, 4);
                for (int i = 0; i < groups * roles; i++)
                {
                    int o = 8 + 16 * i;
                    Le(0xFF, 8).CopyTo(data, o);
                    Le(0xF0, 8).CopyTo(data, o + 8);
                }
                return LinkStatus.Ok;
            }

            data = Array.Empty<byte>();
            return LinkStatus.VcUnknown;
        }
    }

    private static readonly PinMapShape TestShape = new(
        PinOutputs: 5,
        SpdifInputs: 4,
        I2sPairs: 4,
        CsTypes: new[] { 1, 3 });

    [Fact]
    public async Task UnwatchedRefreshReadsStateAndClaimsOnly()
    {
        var t = new FakePinTransport();
        var map = new PinMapStore(t);
        map.UpdateShape(TestShape);
        await map.RefreshNowAsync(force: true);

        Assert.Equal(PinMapSupport.Supported, map.Snapshot.Support);
        Assert.Equal(5u, map.Snapshot.PinGeneration);
        Assert.Single(map.Snapshot.Claims);
        Assert.Equal(0, t.AvailReadCount());
        Assert.Empty(map.Snapshot.Avail);
    }

    [Fact]
    public async Task WatchSweepsEveryKey()
    {
        var t = new FakePinTransport();
        var map = new PinMapStore(t);
        await map.WatchAndRefreshAsync(TestShape);

        Assert.Equal(TestShape.Keys.Count, map.Snapshot.Avail.Count);
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, map.Snapshot.Avail[PinAvailKey.Output(4)].FreePins());
        Assert.Equal(2, map.Snapshot.Avail[PinAvailKey.Uart].GroupCount);

        int before = t.AvailReadCount();
        await map.RefreshNowAsync(force: false);
        Assert.Equal(before, t.AvailReadCount());
    }

    [Fact]
    public async Task GenerationMovingMidSweepRereads()
    {
        var t = new FakePinTransport { BumpAfterAvailReads = 3 };
        var map = new PinMapStore(t);
        await map.WatchAndRefreshAsync(TestShape);

        Assert.Equal(6u, map.Snapshot.SweptGeneration);
        Assert.Equal(6u, map.Snapshot.PinGeneration);
        Assert.All(map.Snapshot.Avail.Values, a => Assert.Equal(6u, a.Generation));
    }

    [Fact]
    public async Task AbsentAndDeniedAreClassified()
    {
        var t = new FakePinTransport { RefuseAll = LinkStatus.VcUnknown };
        var map = new PinMapStore(t);
        await map.RefreshNowAsync(force: true);
        Assert.Equal(PinMapSupport.Absent, map.Snapshot.Support);

        var d = new FakePinTransport { RefuseAll = LinkStatus.Denied };
        var dm = new PinMapStore(d);
        await dm.RefreshNowAsync(force: true);
        Assert.Equal(PinMapSupport.Denied, dm.Snapshot.Support);
    }

    [Fact]
    public async Task LockedKeepsOldDataAndStopsEarly()
    {
        var t = new FakePinTransport();
        var map = new PinMapStore(t);
        await map.WatchAndRefreshAsync(TestShape);
        var old = map.Snapshot;

        t.RefuseAll = LinkStatus.Locked;
        int readsBefore = t.AvailReadCount();
        await map.RefreshNowAsync(force: true);

        Assert.Equal(old, map.Snapshot);
        Assert.Equal(readsBefore, t.AvailReadCount());
    }

    [Fact]
    public async Task ClaimsBusyDoesNotFailSnapshotAndRetries()
    {
        var t = new FakePinTransport { ClaimsBusy = true };
        var map = new PinMapStore(t);
        await map.WatchAndRefreshAsync(TestShape);

        Assert.Equal(TestShape.Keys.Count, map.Snapshot.Avail.Count);
        Assert.Empty(map.Snapshot.Claims);

        t.ClaimsBusy = false;
        await map.RefreshNowAsync(force: true);
        Assert.Single(map.Snapshot.Claims);
    }

    [Fact]
    public async Task CsSlotFetchesEveryTypeWithoutSweepingOtherFunctions()
    {
        var t = new FakePinTransport();
        var map = new PinMapStore(t);
        await map.WatchCsAndRefreshAsync(slot: 2, TestShape);

        Assert.Equal(2, map.Snapshot.Cs.Count);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, map.Snapshot.Cs[new CsAvailKey(2, 3)].FreePins());
        Assert.Empty(map.Snapshot.Avail);
    }

    [Fact]
    public async Task ConnectionGenerationChangeDropsResult()
    {
        var t = new FakePinTransport { Generation = 1 };
        var map = new PinMapStore(t);
        map.ResetForConnection(generation: 1);
        t.Generation = 2;
        await map.RefreshNowAsync(force: true, expectedGeneration: 1);
        Assert.Null(map.Snapshot.State);
    }
}
