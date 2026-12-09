using DSPiConsole.Core.Link;
using DSPiConsole.Core.Link.Hub;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>
/// A board on firmware 1.1.6 or older is found but never connected: only its
/// probed version is known, and the updater restarts it with the old request
/// (plan D1, P3). A paged board this build can't speak is left alone entirely.
/// </summary>
public class LegacyBoardTests
{
    private static readonly DSPiDeviceInfo Board = new("E46058388B1A2E2C", "path");
    /// <summary>The old GET_PLATFORM reply of an RP2350 on 1.1.6 final.</summary>
    private static readonly byte[] Platform116 = { 1, 1, 0x16, 9, 1, 6, 0 };

    private static (DspDevice Device, FakeTransport Transport) Make(VendorProtocolState protocol)
    {
        var t = new FakeTransport { Protocol = protocol, LegacyPlatformReply = protocol == VendorProtocolState.Legacy ? Platform116 : null };
        var d = new DspDevice(t);
        t.Connect(Board);
        return (d, t);
    }

    [Fact]
    public void ALegacyBoardIsFoundButNotConnected()
    {
        var (d, t) = Make(VendorProtocolState.Legacy);
        Assert.False(d.IsConnected);
        Assert.True(d.IsLegacyBoard);
        Assert.Equal(new FirmwareVersion(1, 1, 6), d.LegacyFirmwareVersion);
        Assert.True(d.CanEnterBootloader);
        // Nothing was asked of it: not even the command list.
        Assert.Empty(t.Ins);
        Assert.Empty(t.Outs);
    }

    [Fact]
    public void ALegacyBoardRestartsWithTheOldRequest()
    {
        var (d, t) = Make(VendorProtocolState.Legacy);
        Assert.True(d.EnterBootloaderMode());
        Assert.Equal(1, t.LegacyBootloaderRequests);
        Assert.Empty(t.Outs);
    }

    [Fact]
    public void APagedBoardRestartsWithSysEnterBootloader()
    {
        var (d, t) = Make(VendorProtocolState.Paged);
        Assert.True(d.IsConnected);
        Assert.False(d.IsLegacyBoard);
        Assert.True(d.CanEnterBootloader);
        Assert.True(d.EnterBootloaderMode());
        Assert.Equal(0, t.LegacyBootloaderRequests);
        var (request, _, index, data) = Assert.Single(t.Outs);
        Assert.Equal(VC.SYS.ENTER_BOOTLOADER.Number, request);
        Assert.Equal(VC.SYS.ENTER_BOOTLOADER.WIndex(2), index);
        Assert.Empty(data);
    }

    [Fact]
    public void AnUnsupportedBoardGetsNothing()
    {
        var (d, t) = Make(VendorProtocolState.Unsupported);
        Assert.False(d.IsConnected);
        Assert.True(d.IsUnsupportedBoard);
        Assert.Null(d.LegacyFirmwareVersion);
        Assert.False(d.CanEnterBootloader);
        Assert.False(d.EnterBootloaderMode());
        Assert.Empty(t.Outs);
        Assert.Equal(0, t.LegacyBootloaderRequests);
    }

    [Fact]
    public void TheLegacyStateClearsWithTheBoard()
    {
        var (d, t) = Make(VendorProtocolState.Legacy);
        t.Drop();
        Assert.False(d.IsLegacyBoard);
        Assert.Null(d.LegacyFirmwareVersion);
        Assert.False(d.CanEnterBootloader);

        // The same port, now flashed to 1.1.7: an ordinary connect.
        t.Protocol = VendorProtocolState.Paged;
        t.Connect(Board);
        Assert.True(d.IsConnected);
        Assert.False(d.IsLegacyBoard);
    }

    [Fact]
    public void ARemoteBoardIsNeverSentToItsBootloader()
    {
        var t = new FakeTransport { Protocol = VendorProtocolState.Paged };
        var d = new DspDevice(t);
        t.Connect(Board with { Kind = DeviceLinkKind.Remote });
        Assert.True(d.IsConnected);
        Assert.False(d.CanEnterBootloader);
        Assert.False(d.EnterBootloaderMode());
        Assert.Empty(t.Outs);
    }

    [Fact]
    public void TheHubNeverAttachesALegacyBoard()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dspi-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var usb = new FakeTransport { Protocol = VendorProtocolState.Legacy, LegacyPlatformReply = Platform116 };
        using var hub = new LinkHub(LinkPolicy.Embedded!, new LinkAuthStore(Path.Combine(dir, "auth.json")), new DeviceRegistry(null));
        using var local = new HubLocalTransport(usb, hub) { IdentityRetryDelays = new[] { TimeSpan.Zero } };
        try
        {
            var connected = new TaskCompletionSource<bool>();
            local.Connected += (_, _) => connected.TrySetResult(true);
            usb.Connect(Board);
            Assert.True(connected.Task.Wait(3000), "never told the facade");
            Assert.False(hub.IsDeviceAttached);
            Assert.Empty(usb.Ins);
            Assert.Equal(Platform116, local.LegacyPlatformReply);
            Assert.Equal(LinkStatus.Ok, local.EnterLegacyBootloader());
            Assert.Equal(1, usb.LegacyBootloaderRequests);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
