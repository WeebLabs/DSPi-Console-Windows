using DSPiConsole.Core.Link;
using Xunit;

namespace DSPiConsole.Core.Tests.Link;

public class LinkStatusTests
{
    [Theory]
    [InlineData(0x10, LinkStatus.VcUnknown)]
    [InlineData(0x11, LinkStatus.VcDirection)]
    [InlineData(0x12, LinkStatus.VcLength)]
    [InlineData(0x13, LinkStatus.VcAddress)]
    [InlineData(0x14, LinkStatus.VcValue)]
    [InlineData(0x15, LinkStatus.VcUnsupported)]
    [InlineData(0x16, LinkStatus.VcBlocked)]
    [InlineData(0x17, LinkStatus.VcBusy)]
    [InlineData(0x18, LinkStatus.VcState)]
    [InlineData(0x19, LinkStatus.VcPinInvalid)]
    [InlineData(0x1A, LinkStatus.VcPinInUse)]
    public void VendorResultCodes_AreDefinedAndMarkedAsVendorResult(byte raw, LinkStatus expected)
    {
        Assert.Equal(expected, (LinkStatus)raw);
        Assert.True(LinkStatusExtensions.IsDefined(raw));
        Assert.True(expected.IsVendorResult());
    }

    [Theory]
    [InlineData(LinkStatus.Ok)]
    [InlineData(LinkStatus.Error)]
    [InlineData(LinkStatus.Timeout)]
    [InlineData(LinkStatus.NoDevice)]
    [InlineData(LinkStatus.Unsupported)]
    public void NonVendorStatuses_AreNotVendorResult(LinkStatus status)
    {
        Assert.False(status.IsVendorResult());
    }

    [Fact]
    public void IsRetryable_IncludesVcBusy_ExcludesTimeout()
    {
        Assert.True(LinkStatus.VcBusy.IsRetryable());
        Assert.True(LinkStatus.Busy.IsRetryable());
        Assert.True(LinkStatus.BulkLocked.IsRetryable());
        Assert.True(LinkStatus.CrcError.IsRetryable());
        Assert.True(LinkStatus.RateLimited.IsRetryable());
        Assert.False(LinkStatus.Timeout.IsRetryable());
        Assert.False(LinkStatus.VcAddress.IsRetryable());
    }
}
