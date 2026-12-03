using DSPiConsole.Core.Link;
using DSPiConsole.Core.Link.Hub;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Core.Tests.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using FakeTransport = DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests.FakeTransport;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>
/// Legacy device (1.1.6 or older) gating, USB-only firmware update, and
/// remote DSPi Link update blocking.
/// </summary>
public sealed class LegacyFirmwareUpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dspi-legacy-" + Guid.NewGuid().ToString("N"));
    private readonly LinkHub _hub;
    private static readonly DSPiDeviceInfo Board = new("E46058388B1A2E2C", "path");
    private static readonly FirmwareVersion OldFirmware = new(1, 1, 6, 0);
    private static readonly byte[] PagedPlatform = { 1, 1, 0x17, 9, 1, 7, 2 };

    public LegacyFirmwareUpdateTests()
    {
        Directory.CreateDirectory(_dir);
        _hub = new LinkHub(LinkPolicy.Embedded!, new LinkAuthStore(Path.Combine(_dir, "auth.json")), new DeviceRegistry(null));
    }

    public void Dispose()
    {
        _hub.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void LegacyDeviceDoesNotAttachToHubOrRaiseConnected()
    {
        var usb = new FakeTransport { ProtocolState = ProtocolState.Legacy(OldFirmware) };
        using var local = new HubLocalTransport(usb, _hub)
        {
            IdentityRetryDelays = new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(10) }
        };
        var connected = new TaskCompletionSource<DSPiDeviceInfo>();
        local.Connected += (_, d) => connected.TrySetResult(d);

        usb.Connect(Board);

        Assert.False(connected.Task.Wait(150), "a legacy device must never attach as connected");
        Assert.False(local.IsConnected);
        Assert.False(_hub.IsDeviceAttached);
        Assert.Empty(_hub.Registry.Devices);
    }

    [Fact]
    public void UnsupportedDeviceDoesNotAttachToHubOrRaiseConnected()
    {
        var usb = new FakeTransport { ProtocolState = ProtocolState.Unsupported(2) };
        using var local = new HubLocalTransport(usb, _hub)
        {
            IdentityRetryDelays = new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(10) }
        };
        var connected = new TaskCompletionSource<DSPiDeviceInfo>();
        local.Connected += (_, d) => connected.TrySetResult(d);

        usb.Connect(Board);

        Assert.False(connected.Task.Wait(150), "an unsupported device must never attach as connected");
        Assert.False(local.IsConnected);
        Assert.False(_hub.IsDeviceAttached);
    }

    [Fact]
    public void PagedDeviceReadsIdentityViaPagedCommands()
    {
        var usb = new FakeTransport { ProtocolState = ProtocolState.Paged(1, 0) };
        usb.OnIn = (request, value, length) =>
        {
            if (request == VC.SYS.PLATFORM.Number) return (LinkStatus.Ok, PagedPlatform);
            if (request == VC.SYS.DEVICE_NAME.Number) return (LinkStatus.Error, Array.Empty<byte>());
            return (LinkStatus.VcUnknown, Array.Empty<byte>());
        };
        using var local = new HubLocalTransport(usb, _hub)
        {
            IdentityRetryDelays = new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(10) }
        };
        var connected = new TaskCompletionSource<DSPiDeviceInfo>();
        local.Connected += (_, d) => connected.TrySetResult(d);

        usb.Connect(Board);

        Assert.True(connected.Task.Wait(3000), "paged device should attach");
        Assert.True(local.IsConnected);
        Assert.True(_hub.IsDeviceAttached);
        Assert.Contains(usb.Ins, i => i.Request == VC.SYS.PLATFORM.Number && i.Index == VC.SYS.PLATFORM.UsbIndex);
        Assert.DoesNotContain(usb.Ins, i => i.Request == LegacyOpcode.GetPlatform && i.Index == 2);
        var d = Assert.Single(_hub.Registry.Devices);
        Assert.Equal("1.1.7", d.Info.Firmware);
        Assert.Equal(2, d.Info.FirmwareBeta);
    }

    [Fact]
    public void DspDeviceDoesNotAttachWhenProtocolIsLegacy()
    {
        var transport = new FakeTransport();
        using var device = new DspDevice(transport);
        bool connectedEvent = false;
        device.DeviceConnected += (_, _) => connectedEvent = true;

        transport.SetProtocolState(ProtocolState.Legacy(OldFirmware));
        transport.Connect(Board);

        Assert.False(device.IsConnected);
        Assert.False(connectedEvent);
        Assert.Equal(ProtocolState.Legacy(OldFirmware), device.ProtocolState);
    }

    [Fact]
    public void LegacyBoardGetsOnlyOldBootloaderRequestWithoutLock()
    {
        var transport = new FakeTransport
        {
            ProtocolState = ProtocolState.Legacy(OldFirmware),
            LegacyBootloaderStatus = LinkStatus.Error, // 1.1.6 STALLs 0xF0 right before rebooting
        };
        using var device = new DspDevice(transport);

        Assert.True(device.EnterBootloaderMode());
        Assert.Equal(1, transport.LegacyBootloaderCalls);
        Assert.Empty(transport.LockRequests);
        Assert.Empty(transport.Outs);
    }

    [Fact]
    public void PagedBoardGetsPagedBootloaderCommandWithLock()
    {
        var transport = new FakeTransport { ProtocolState = ProtocolState.Paged(1, 0) };
        using var device = new DspDevice(transport);
        transport.Connect(Board);

        Assert.True(device.EnterBootloaderMode());
        Assert.Equal(0, transport.LegacyBootloaderCalls);
        Assert.Contains(LinkLockFlow.InstallingFirmware.Reason, transport.LockRequests);
        Assert.Contains(transport.Outs, o => o.Request == VC.SYS.ENTER_BOOTLOADER.Number && o.Index == VC.SYS.ENTER_BOOTLOADER.UsbIndex);
    }

    [Fact]
    public void RemoteBoardIsNeverSentToBootloader()
    {
        var transport = new FakeTransport { ProtocolState = ProtocolState.Paged(1, 0) };
        using var device = new DspDevice(transport);
        var remote = new DSPiDeviceInfo("AAAA", "link://hub-1/0")
        {
            Kind = DeviceLinkKind.Remote,
            HubId = "hub-1",
            HubName = "Studio",
        };
        transport.Connect(remote);

        Assert.True(device.IsRemote);
        Assert.False(device.EnterBootloaderMode());
        Assert.Equal(0, transport.LegacyBootloaderCalls);
        Assert.Empty(transport.LockRequests);
        Assert.Empty(transport.Outs);
    }

    [Fact]
    public void UsbTransportRefusesLegacyBootloaderUnlessLegacy()
    {
        using var usb = new UsbTransport();
        Assert.NotEqual(LinkStatus.Ok, usb.EnterLegacyBootloader());
    }

    [Fact]
    public void NetworkTransportNeverSendsLegacyBootloader()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dspi-net-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hub = new FakeLinkHub();
            using var client = new LinkClient(hub.OpenAsync);
            using IDspTransport transport = new NetworkTransport(
                client,
                "hub-1",
                "Studio",
                new LinkTokenStore(Path.Combine(dir, "tokens.json")),
                "Tester");
            Assert.Equal(LinkStatus.Unsupported, transport.EnterLegacyBootloader());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void DspDeviceGetPlatformInfoUsesPagedCommandWhenPaged()
    {
        var transport = new FakeTransport { ProtocolState = ProtocolState.Paged(1, 0) };
        transport.OnIn = (request, value, length) =>
            request == VC.SYS.PLATFORM.Number ? (LinkStatus.Ok, PagedPlatform) : (LinkStatus.VcUnknown, Array.Empty<byte>());
        using var device = new DspDevice(transport);
        transport.Connect(Board);

        var info = device.GetPlatformInfo();

        Assert.NotNull(info);
        Assert.Equal("RP2350", info!.Value.Platform);
        Assert.Equal(new FirmwareVersion(1, 1, 7, 2), info.Value.Version);
        Assert.Contains(transport.Ins, i => i.Request == VC.SYS.PLATFORM.Number && i.Index == VC.SYS.PLATFORM.UsbIndex);
        Assert.DoesNotContain(transport.Ins, i => i.Request == LegacyOpcode.GetPlatform && i.Index == 2);
    }
}
