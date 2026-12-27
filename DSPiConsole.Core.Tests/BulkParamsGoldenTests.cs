using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// A real STORE.ALL_PARAMS image: dspi-link's device capture, read from an RP2350
/// board on wire format 42 with every setting but the master volume at its default.
/// </summary>
public class BulkParamsGoldenTests
{
    internal static byte[] Image() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkFixtures", "device", "bulk_v42.bin"));

    private static BulkParams Golden()
    {
        var blob = Image();
        Assert.Equal(BulkParamsParser.PacketSize, blob.Length);
        return BulkParamsParser.Parse(blob) ?? throw new Xunit.Sdk.XunitException("the golden image did not parse");
    }

    [Fact]
    public void TheHeaderIsTheRp2350Shape()
    {
        var bp = Golden();
        Assert.Equal(42, bp.FormatVersion);
        Assert.Equal(1, bp.PlatformId);
        Assert.Equal(16, bp.NumChannels);
        Assert.Equal(8, bp.NumInputChannels);
        Assert.Equal(8, bp.NumOutputChannels);
        Assert.Equal(12, bp.MaxBands);
        Assert.Equal(5692, bp.PayloadLength);
    }

    [Fact]
    public void RoutingAndVolumeAreTheBoards()
    {
        var bp = Golden();
        Assert.Equal(-20f, bp.MasterVolumeDb);
        Assert.Equal(0f, bp.UserVolumeDb);
        Assert.False(bp.UserMute);
        Assert.Equal(0, bp.InputSource);
        for (int o = 0; o < 8; o++)
        {
            Assert.Equal(0f, bp.Outputs[o].gain);
            Assert.False(bp.Outputs[o].muted);
            Assert.Equal(o < 2, bp.Outputs[o].enabled);
            for (int i = 0; i < 8; i++) Assert.Equal(i == o && o < 2, bp.Crosspoints[i, o].enabled);
        }
    }

    [Fact]
    public void WiringIsTheBoards()
    {
        var bp = Golden();
        Assert.Equal(new byte[] { 6, 7, 8, 9 }, bp.Pins);
        Assert.Equal(new byte[] { 7, 6, 9, 8 }, bp.PinsR);
        Assert.Equal(new byte[] { 2, 2, 2, 2 }, bp.PwmLevels);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bp.OutputSlotTypes);
        Assert.Equal((14, 13, false), (bp.BckPin, bp.MckPin, bp.MckEnabled));
        Assert.Equal((0, 26), (bp.I2sClockPinMode, bp.I2sBckPinSlave));
        Assert.Equal(5, bp.SpdifRxPin);
        Assert.Equal(new byte[] { 20, 21, 22 }, bp.SpdifRxPinExt);
        Assert.Equal(1, bp.SpdifRxCount);
        Assert.Equal(0, bp.SpdifRxEnabledExt);
        Assert.Equal(1, bp.InputEnableMask);   // S/PDIF alone
        Assert.Equal((1, 2, 1), (bp.I2sRxPin, bp.I2sInputChannels, bp.I2sInputRateEncoded));
        Assert.Equal(new byte[] { 2, 3, 4 }, bp.I2sRxPinExt);
        Assert.Equal(12, bp.AdatPin);
        Assert.False(bp.AdatEnabled);
        Assert.Equal(0xFF, bp.AdatInputPin);
        Assert.False(bp.AdatInputEnabled);
        Assert.Equal(4, bp.OutputSlotCount);
        Assert.False(bp.OutputsSwitchedOff);
        Assert.Equal(0, bp.PresetRecall);
    }

    [Fact]
    public void ChannelNamesAreReadForAllSixteen()
    {
        var bp = Golden();
        Assert.Equal("USB 1", bp.ChannelNames[0]);
        Assert.Equal("USB 8", bp.ChannelNames[7]);
        Assert.Equal("SPDIF 1 L", bp.ChannelNames[8]);
        Assert.Equal("SPDIF 4 R", bp.ChannelNames[15]);
    }

    /// <summary>Each processor's defaults land in its own fields, so a section
    /// read a few bytes off would show here.</summary>
    [Fact]
    public void ProcessorSectionsReadAsTheirDefaults()
    {
        var bp = Golden();
        Assert.Equal((87f, 100f, (ushort)0xFFFF), (bp.LoudnessRefSpl, bp.LoudnessIntensityPct, bp.LoudnessOutputMask));
        Assert.Equal((700f, 4.5f), (bp.CrossfeedFreq, bp.CrossfeedFeedDb));
        Assert.Equal((50f, 15f, -96f), (bp.LevellerAmount, bp.LevellerMaxGainDb, bp.LevellerGateDb));
        Assert.Equal((80f, 6f, 50f), (bp.PsybassCutoffHz, bp.PsybassDriveDb, bp.PsybassCharacterPct));
        Assert.Equal((-30f, 100f, 150f), (bp.SubharmTopDb, bp.SubharmSelectDepthPct, bp.SubharmSelectHoldMs));
        Assert.Equal((-12f, 95f, 100f), (bp.TubeDriveDb, bp.TubeXfmrResHz, bp.TubeMixPct));
        Assert.All(bp.Limiter, l => Assert.Equal(new LimiterOutputSettings { ThresholdDb = -1f, ReleaseMs = 100f }, l));
        Assert.Equal((1, 1, 1), (bp.DecodeEnabled, bp.DecodeDrcMode, bp.DecodeDialnormMode));
        Assert.True(bp.LgSoundSyncEnabled);
        Assert.Equal(1000f, bp.Eq[15, 11].Frequency);
        Assert.Equal(1000f, bp.Xover[15, 3].Frequency);
        Assert.Equal(0f, bp.Xover[0, 0].Gain);
        Assert.Equal(1, bp.Tone[0]);
    }
}
