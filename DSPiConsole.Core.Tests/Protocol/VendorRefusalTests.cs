using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb;
using FakeTransport = DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests.FakeTransport;

namespace DSPiConsole.Core.Tests.Protocol;

/// <summary>
/// Refused write and Transport error classification, notice posting, and reason formatting.
/// </summary>
[CollectionDefinition("DeviceRefusalNotice", DisableParallelization = true)]
public sealed class DeviceRefusalNoticeCollection { }

[Collection("DeviceRefusalNotice")]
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

    [Theory]
    [InlineData(LinkStatus.VcUnknown)]
    [InlineData(LinkStatus.VcDirection)]
    [InlineData(LinkStatus.VcLength)]
    [InlineData(LinkStatus.VcAddress)]
    [InlineData(LinkStatus.VcValue)]
    [InlineData(LinkStatus.VcUnsupported)]
    [InlineData(LinkStatus.VcBlocked)]
    [InlineData(LinkStatus.VcBusy)]
    [InlineData(LinkStatus.VcState)]
    [InlineData(LinkStatus.VcPinInvalid)]
    [InlineData(LinkStatus.VcPinInUse)]
    [InlineData(LinkStatus.Denied)]
    [InlineData(LinkStatus.Unsupported)]
    [InlineData(LinkStatus.TooLarge)]
    [InlineData(LinkStatus.Oversize)]
    [InlineData(LinkStatus.RateLimited)]
    [InlineData(LinkStatus.Busy)]
    [InlineData(LinkStatus.BulkLocked)]
    [InlineData(LinkStatus.Blocked)]
    public void RefusedWriteStatusesAreNotTransportErrorsAndUseRefusedMessage(LinkStatus status)
    {
        var refusal = new VendorRefusal(VC.ROUTE.OUTPUT_ENABLE, 1, status);
        Assert.True(refusal.IsReportable);
        Assert.False(refusal.IsTransportError);
        Assert.StartsWith("Device refused a change: ", refusal.Message);
    }

    [Theory]
    [InlineData(LinkStatus.Timeout)]
    [InlineData(LinkStatus.CrcError)]
    [InlineData(LinkStatus.FrameError)]
    [InlineData(LinkStatus.BadFrame)]
    [InlineData(LinkStatus.Error)]
    public void TransportErrorStatusesAreDistinguishedFromRefusedWrites(LinkStatus status)
    {
        var refusal = new VendorRefusal(VC.ROUTE.OUTPUT_ENABLE, 1, status);
        Assert.True(refusal.IsReportable);
        Assert.True(refusal.IsTransportError);
        Assert.StartsWith("Transport error: ", refusal.Message);
        Assert.DoesNotContain("Device refused", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refused", refusal.Reason, StringComparison.OrdinalIgnoreCase);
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
