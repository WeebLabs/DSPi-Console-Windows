using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class SpatialModelsTests
{
    [Fact]
    public void ConfigRoundTrips()
    {
        var c = new SpatialConfig { Enabled = true, Mode = SpatialLimits.ModeXtc, PairMask = 0x05, WidthPct = 160, SpanDeg = 20, AttenDb = 6, MidPct = 40, TrimDb = -3 };
        var d = c.ToBytes();
        Assert.Equal(SpatialLimits.ConfigSize, d.Length);
        Assert.Equal(c, SpatialConfig.FromBytes(d));
        var at = new byte[40];
        d.CopyTo(at, 8);
        Assert.Equal(c, SpatialConfig.FromBytes(at, 8));
        Assert.Null(SpatialConfig.FromBytes(new byte[31]));
    }

    [Fact]
    public void UnknownModeReadsAsWidthOff()
    {
        var d = new SpatialConfig { Enabled = true }.ToBytes();
        d[1] = 7;
        var c = SpatialConfig.FromBytes(d)!;
        Assert.False(c.Enabled);
        Assert.Equal(SpatialLimits.ModeWidth, c.Mode);
    }

    [Fact]
    public void BoostEstimate()
    {
        Assert.Equal(0f, new SpatialConfig { WidthPct = 80, BassWidthPct = 90 }.WorstBoostDb, 3);
        Assert.Equal(6.02f, new SpatialConfig { WidthPct = 200, BassWidthPct = 150 }.WorstBoostDb, 2);
        // XTC: 3 dB attenuation, g = 0.708 -> 1/(1-g) = 3.42 -> 10.7 dB, less 2 dB trim.
        Assert.Equal(8.68f, new SpatialConfig { Mode = SpatialLimits.ModeXtc, AttenDb = 3, TrimDb = -2 }.WorstBoostDb, 1);
    }

    [Fact]
    public void StartingPointsSetOnlyTheirMode()
    {
        var start = new SpatialConfig { SpanDeg = 25 };
        var wide = SpatialStartingPoint.WidthPoints[2].ApplyTo(start);
        Assert.Equal(170, wide.WidthPct);
        Assert.Equal(25, wide.SpanDeg);
        Assert.True(SpatialStartingPoint.WidthPoints[2].Matches(wide));
        var tri = SpatialStartingPoint.XtcPoints[2].ApplyTo(wide);
        Assert.Equal(SpatialLimits.ModeXtc, tri.Mode);
        Assert.Equal(170, tri.WidthPct);
        Assert.False(SpatialStartingPoint.WidthPoints[2].Matches(tri));
    }
}
