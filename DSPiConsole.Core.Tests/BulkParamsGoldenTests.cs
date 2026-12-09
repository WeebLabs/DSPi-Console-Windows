using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// A real STORE.ALL_PARAMS image, read from an RP2350 board on firmware 1.1.7
/// (beta 3) during the P2 regression pass. Every value asserted here was also
/// read back from the board with its own command, and matched.
/// </summary>
public class BulkParamsGoldenTests
{
    private static BulkParams Golden()
    {
        var blob = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "bulk_v38_rp2350.bin"));
        Assert.Equal(BulkParamsParser.PacketSize, blob.Length);
        return BulkParamsParser.Parse(blob) ?? throw new Xunit.Sdk.XunitException("the golden image did not parse");
    }

    [Fact]
    public void TheHeaderIsTheRp2350Shape()
    {
        var bp = Golden();
        Assert.Equal(38, bp.FormatVersion);
        Assert.Equal(1, bp.PlatformId);
        Assert.Equal(16, bp.NumChannels);
        Assert.Equal(8, bp.NumInputChannels);
        Assert.Equal(8, bp.NumOutputChannels);
        Assert.Equal(12, bp.MaxBands);
        Assert.Equal(5920, bp.PayloadLength);
    }

    [Fact]
    public void RoutingAndVolumeMatchTheBoard()
    {
        var bp = Golden();
        Assert.Equal(-20f, bp.MasterVolumeDb);
        Assert.Equal(1, bp.InputSource);
        for (int o = 0; o < 8; o++)
        {
            Assert.Equal(0f, bp.Outputs[o].gain);
            Assert.Equal(o < 6, bp.Outputs[o].enabled);
        }
    }

    [Fact]
    public void PinsMatchTheBoard()
    {
        var bp = Golden();
        Assert.Equal(new byte[] { 6, 7, 8, 9 }, bp.Pins);
        Assert.Equal(new byte[] { 7, 6, 9, 8 }, bp.PinsR);
        Assert.Equal(new byte[] { 2, 2, 2, 2 }, bp.PwmLevels);
        Assert.Equal(new byte[] { 1, 1, 1, 1 }, bp.OutputSlotTypes);
        Assert.Equal(16, bp.SpdifRxPin);
        Assert.Equal(new byte[] { 20, 21, 22 }, bp.SpdifRxPinExt);
        Assert.Equal(1, bp.SpdifRxCount);
        Assert.Equal(0, bp.SpdifRxEnabledExt);
        Assert.Equal(1, bp.InputEnableMask);
        Assert.Equal(12, bp.AdatPin);
        Assert.False(bp.AdatEnabled);
        Assert.Equal(0xFF, bp.AdatInputPin);   // wire 0, "unset"
        Assert.False(bp.AdatInputEnabled);
    }

    [Fact]
    public void ChannelNamesAreReadForAllSixteen()
    {
        var bp = Golden();
        Assert.Equal("SPDIF L", bp.ChannelNames[0]);
        Assert.Equal("SPDIF R", bp.ChannelNames[7]);
        Assert.Equal("I2S 1 L", bp.ChannelNames[8]);
        Assert.Equal("I2S 4 R", bp.ChannelNames[15]);
    }
}
