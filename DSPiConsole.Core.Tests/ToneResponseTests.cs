using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>The tone curve against what the firmware's own tone_design() gives
/// from its host build, as in the macOS Console's ToneTests.</summary>
public class ToneResponseTests
{
    private static readonly double[] Hz = { 20, 60, 150, 630, 2000, 5000, 10000, 20000 };

    private const ToneMode S = ToneMode.Standard, Q33 = ToneMode.Quad33, Q34 = ToneMode.Quad34;

    public static TheoryData<double, ToneMode, float, float, float, double, double[]> Firmware => new()
    {
        { 44100, S, 6, 0, 0, -5.991, new[] { 0.000, -0.603, -4.785, -5.986, -5.991, -5.991, -5.991, -5.991 } },
        { 48000, S, 0, 6, 0, -6.000, new[] { -6.000, -6.000, -6.000, -5.994, -5.414, -1.137, -0.055, 0.000 } },
        { 96000, S, -9, 12, 0, -11.992, new[] { -20.978, -20.012, -13.881, -11.983, -10.584, -2.617, -0.200, 0.000 } },
        { 44100, S, 0, 0, -12, -11.889, new[] { 0.000, -3.770, -6.803, -11.865, -15.947, -19.003, -21.452, -23.749 } },
        { 48000, S, 6, 0, 3, -3.464, new[] { 0.000, -0.576, -3.027, -3.373, -2.433, -1.681, -1.063, -0.492 } },
        { 48000, S, -4.5f, -7, 5, -0.472, new[] { -9.775, -7.948, -3.603, -0.507, -0.199, -2.467, -3.364, -3.606 } },
        { 96000, S, 12, -12, 12, -2.302, new[] { 0.000, -1.390, -3.952, -2.495, -0.989, -2.376, -3.418, -3.805 } },
        { 44100, S, 3, 3, -1.5f, -4.446, new[] { 0.000, -0.674, -3.167, -4.441, -4.449, -3.066, -2.691, -2.616 } },
        { 44100, Q33, 6, 0, 0, -6.757, new[] { -0.049, -1.707, -4.873, -7.003, -6.925, -6.807, -6.782, -6.776 } },
        { 48000, Q33, -4, 8, 0, -8.439, new[] { -12.874, -11.816, -9.826, -7.980, -5.326, -1.916, -0.467, 0.000 } },
        { 48000, Q33, 12, 12, 0, -13.860, new[] { -0.967, -3.295, -8.766, -14.076, -11.032, -5.402, -1.748, 0.000 } },
        { 96000, Q33, 2.5f, -9.3f, 0, -2.870, new[] { -0.061, -0.630, -1.919, -3.413, -6.544, -10.416, -12.065, -12.644 } },
        { 48000, Q33, -12, -12, 0, -0.490, new[] { -13.818, -10.984, -5.491, -0.002, -3.966, -9.609, -12.592, -13.788 } },
        { 44100, Q34, 3, 0, 0, -11.814, new[] { -0.006, -7.810, -10.823, -11.739, -11.946, -11.974, -11.978, -11.979 } },
        { 48000, Q34, 9, 0, 3, -13.828, new[] { -2.789, -4.286, -11.209, -13.958, -12.259, -11.292, -11.087, -11.036 } },
        { 48000, Q34, -3, 0, 0, -0.102, new[] { -5.261, -4.281, -2.026, -0.271, -0.048, -0.008, -0.002, 0.000 } },
        { 96000, Q34, -9, 0, -2, 0.000, new[] { -4.416, -3.934, -2.890, -1.334, -1.418, -2.128, -2.337, -2.398 } },
        { 48000, Q34, 0, 0, -3, -3.014, new[] { -0.437, 0.000, -0.412, -2.199, -4.546, -5.494, -5.680, -5.726 } },
        { 48000, Q34, 4.5f, 0, 1.4f, -11.731, new[] { -0.020, -7.200, -11.287, -11.853, -10.887, -10.649, -10.610, -10.600 } },
    };

    [Theory, MemberData(nameof(Firmware))]
    public void MatchesTheFirmware(double rate, ToneMode mode, float bass, float treble, float tilt, double level, double[] want)
    {
        var r = new ToneResponse(mode, bass, treble, tilt, rate);
        Assert.InRange(r.LevelDb, level - 0.005, level + 0.005);
        for (int i = 0; i < Hz.Length; i++) Assert.InRange(r.DbAt(Hz[i]), want[i] - 0.005, want[i] + 0.005);
    }

    [Theory]
    [InlineData(ToneMode.Standard)]
    [InlineData(ToneMode.Quad33)]
    [InlineData(ToneMode.Quad34)]
    public void NothingRisesAboveZeroAndFlatIsFlat(ToneMode mode)
    {
        for (float a = -12; a <= 12; a += 3)
            for (float b = -12; b <= 12; b += 3)
                Assert.All(new ToneResponse(mode, a, b, b / 4, 44100).Curve(61), p => Assert.True(p.Db <= 0.05f, $"{a} {b} at {p.Freq}"));
        Assert.All(new ToneResponse(mode, 0, 0, 0, 0).Curve(), p => Assert.Equal(0, p.Db, 6));
    }

    [Fact]
    public void AModeIgnoresTheKnobItLacksAndStopsAtItsOwnRange()
    {
        static (float, float)[] C(ToneMode mode, float bass, float treble, float tilt) => new ToneResponse(mode, bass, treble, tilt, 48000).Curve(9);
        Assert.Equal(C(ToneMode.Quad33, 4, -3, 0), C(ToneMode.Quad33, 4, -3, 9));
        Assert.Equal(C(ToneMode.Quad34, 3, 0, -2), C(ToneMode.Quad34, 3, 7, -2));
        Assert.Equal(C(ToneMode.Quad34, 9, 0, -3), C(ToneMode.Quad34, 12, 0, -12));
    }

    [Fact]
    public void BassSwitchPositionsHaveNames()
    {
        for (int i = 0; i < ToneModes.BassPositions.Count; i++)
            Assert.Equal(i, ToneModes.BassPosition(ToneModes.BassPositions[i].Value));
        Assert.Equal("Step 300 Hz", ToneModes.BassName(-9));
        Assert.Equal("Lift +9 dB", ToneModes.BassName(12));
        Assert.Null(ToneModes.BassPosition(5));
        Assert.Equal("Lift +3 dB to Lift +6 dB", ToneModes.BassName(5));
    }
}
