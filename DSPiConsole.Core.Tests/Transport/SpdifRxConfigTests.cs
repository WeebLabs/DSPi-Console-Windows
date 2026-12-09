using DSPiConsole.Core.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>INPUT.SPDIF_RX_CONFIG is [limit, block on, block count, GPIO x4]
/// (firmware vc_page_input.c), not the 1.1.6 [count, mask, pins].</summary>
public class SpdifRxConfigTests
{
    private static DspDevice Device(byte[] reply)
    {
        var t = new FakeTransport();
        var d = new DspDevice(t);
        t.Connect(new DSPiDeviceInfo("TEST", "DSPi"));
        t.OnIn = (request, _, length) => request == VC.INPUT.SPDIF_RX_CONFIG.Number
            ? (LinkStatus.Ok, reply.Take(length).ToArray())
            : (LinkStatus.Ok, new byte[length]);
        return d;
    }

    [Fact]
    public void PinsStartAtTheFourthByte()
    {
        var cfg = Device([4, 1, 3, 5, 9, 10, 11]).GetSpdifInputConfig();
        Assert.NotNull(cfg);
        Assert.Equal(4, cfg.Limit);
        Assert.Equal(new byte[] { 5, 9, 10, 11 }, cfg.Pins);
        Assert.True(cfg.Enabled);
        Assert.Equal(3, cfg.Count);
    }

    [Fact]
    public void TheBlockSwitchAndCountAreReadApart()
    {
        var cfg = Device([4, 0, 4, 5, 9, 10, 11]).GetSpdifInputConfig();
        Assert.False(cfg!.Enabled);
        Assert.Equal(4, cfg.Count);
    }

    [Fact]
    public void AShortBuildAnswersFewerPins()
    {
        var cfg = Device([3, 1, 9, 5, 9, 10]).GetSpdifInputConfig();
        Assert.Equal(3, cfg!.Limit);
        Assert.Equal(3, cfg.Count);   // clamped to the limit
        Assert.Equal(new byte[] { 5, 9, 10 }, cfg.Pins);
    }
}
