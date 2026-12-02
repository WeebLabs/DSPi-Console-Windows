using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb;
using FakeTransport = DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests.FakeTransport;

namespace DSPiConsole.Core.Tests.Protocol;

/// <summary>
/// Refused write classification, notice posting, and reason formatting.
/// </summary>
public sealed class VendorRefusalTests
{
    [Fact]
    public void EveryFinalRefusalIsReportableExceptOkNoDeviceAndLocked()
    {
        static VendorRefusal R(LinkStatus s) => new(VC.ROUTE.OUTPUT_ENABLE, 0, s);

        Assert.False(R(LinkStatus.Ok).IsReportable);
        Assert.False(R(LinkStatus.NoDevice).IsReportable);
        Assert.False(R(LinkStatus.Locked).IsReportable);

        foreach (var s in new[]
        {
            LinkStatus.VcUnknown, LinkStatus.VcDirection, LinkStatus.VcLength,
            LinkStatus.VcAddress, LinkStatus.VcValue, LinkStatus.VcUnsupported,
            LinkStatus.VcBlocked, LinkStatus.VcBusy, LinkStatus.VcState,
            LinkStatus.VcPinInvalid, LinkStatus.VcPinInUse,
            LinkStatus.Error, LinkStatus.Busy, LinkStatus.Blocked,
            LinkStatus.BulkLocked, LinkStatus.CrcError, LinkStatus.Oversize,
            LinkStatus.FrameError, LinkStatus.Denied, LinkStatus.Timeout,
            LinkStatus.TooLarge, LinkStatus.RateLimited, LinkStatus.Unsupported,
            LinkStatus.BadFrame,
        })
        {
            Assert.True(R(s).IsReportable, $"{s} should be reportable");
        }
    }

    [Fact]
    public void FormatsMessageAndDetailWithCommandAndReason()
    {
        var refusal = new VendorRefusal(VC.ROUTE.OUTPUT_ENABLE, 3, LinkStatus.VcState);
        Assert.Equal("Device refused a change: not allowed in the current state", refusal.Message);
        Assert.Contains("ROUTE.OUTPUT_ENABLE", refusal.Detail);
        Assert.Contains("3", refusal.Detail);
        Assert.Contains("not allowed in the current state", refusal.Detail);
    }

    [Fact]
    public void DspDevicePostsNoticeWhenWriteIsRefusedAndStaysQuietOnOkOrNoDevice()
    {
        var transport = new FakeTransport();
        transport.Connect(new DSPiDeviceInfo("AAAA", "path"));
        using var device = new DspDevice(transport);

        var seen = new List<VendorRefusal>();
        void Handler(object? _, VendorRefusal r) => seen.Add(r);
        DeviceRefusalNotice.Posted += Handler;
        try
        {
            transport.OnOut = (_, _, _, _) => LinkStatus.Ok;
            Assert.True(device.Send(VC.ROUTE.OUTPUT_ENABLE, 3, new byte[] { 1 }));
            Assert.Empty(seen);

            transport.OnOut = (_, _, _, _) => LinkStatus.NoDevice;
            Assert.False(device.Send(VC.ROUTE.OUTPUT_ENABLE, 3, new byte[] { 1 }));
            Assert.Empty(seen);

            transport.OnOut = (_, _, _, _) => LinkStatus.Locked;
            Assert.False(device.Send(VC.ROUTE.OUTPUT_ENABLE, 3, new byte[] { 1 }));
            Assert.Empty(seen);

            transport.OnOut = (_, _, _, _) => LinkStatus.VcState;
            Assert.False(device.Send(VC.ROUTE.OUTPUT_ENABLE, 3, new byte[] { 1 }));
            var refusal = Assert.Single(seen);
            Assert.Equal(VC.ROUTE.OUTPUT_ENABLE, refusal.Command);
            Assert.Equal((ushort)3, refusal.Value);
            Assert.Equal(LinkStatus.VcState, refusal.Status);
        }
        finally
        {
            DeviceRefusalNotice.Posted -= Handler;
        }
    }
}
