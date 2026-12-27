using System;
using System.Collections.Generic;
using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>Whose curves the tone knobs follow (firmware TONE_MODE_*). Each
/// mode ignores the knob it lacks and plays a value past its range as the end
/// of it; the device keeps the value itself.</summary>
public enum ToneMode : byte
{
    Standard = 0,
    Quad33 = 1,
    Quad34 = 2,
}

public static class ToneModes
{
    public const float RangeDb = 12;

    /// <summary>As the device's own displays name them.</summary>
    public static string Name(ToneMode mode) => mode switch { ToneMode.Quad33 => "Quad 33", ToneMode.Quad34 => "Quad 34", _ => "Standard" };

    public static float BassRange(ToneMode mode) => mode == ToneMode.Quad34 ? 9 : RangeDb;
    public static float TiltRange(ToneMode mode) => mode == ToneMode.Quad34 ? 3 : RangeDb;

    /// <summary>The original Quad 34's Bass switch. The value is the switch
    /// position, not a level.</summary>
    public static readonly IReadOnlyList<(float Value, string Short, string Name)> BassPositions = new[]
    {
        (-9f, "300", "Step 300 Hz"), (-6f, "170", "Step 170 Hz"), (-3f, "100", "Step 100 Hz"), (0f, "Off", "Off"),
        (3f, "+3", "Lift +3 dB"), (6f, "+6", "Lift +6 dB"), (9f, "+9", "Lift +9 dB"),
    };

    /// <summary>The index of the position a Bass value plays, or null between
    /// two of them, where a knob on the device or another mode can leave it.</summary>
    public static int? BassPosition(float value)
    {
        float v = Math.Clamp(value, -9, 9);
        for (int i = 0; i < BassPositions.Count; i++)
            if (Math.Abs(BassPositions[i].Value - v) < 0.05f) return i;
        return null;
    }

    public static string BassName(float value)
    {
        if (BassPosition(value) is { } at) return BassPositions[at].Name;
        int above = 0;
        while (BassPositions[above].Value <= value) above++;
        return $"{BassPositions[above - 1].Name} to {BassPositions[above].Name}";
    }
}

/// <summary>
/// The response the tone filters give an output. It follows tone_curves() and
/// tone_cut_db() in the firmware's tone.c, so the graph includes the filters'
/// own error.
/// </summary>
public sealed class ToneResponse
{
    /// <summary>One end of the range: its knob's steep shelf and Tilt's gentle
    /// one, in a single filter. Tilt has two steps, with corners in Hz and their
    /// shares of the dB. Product and Sum are the firmware's tone_blend:
    /// corrections for the roots' product and sum.</summary>
    private sealed record End(double ShelfHz, (double, double) Hz, (double, double) Weight, double[] Product, double[] Sum);

    private static readonly End Bass = new(105, (36.5, 246.5), (0.594, 0.544),
        new[] { -1.1513, 0.2680, 2.2405, -0.5671, 0.1362, 0.4654, 0.0235 },
        new[] { -1.0895, 0.9324, 0.9394, -0.0288, 0.1905, 0.2337, -0.5033 });

    private static readonly double[] TrebleProduct = { -0.8826, 0.1623, 2.4518, -0.3320, 0.0548, 0.2788, 0.1214 };
    private static readonly double[] TrebleSum = { -1.0095, 0.9913, 1.0921, -0.1449, 0.1809, 0.2788, -0.5647 };

    /// <summary>Tilt's treble corners sit close enough to the Nyquist limit to
    /// need their own fit per rate.</summary>
    private static End Treble(double fs)
    {
        var (hz, weight) = fs < 46000 ? ((1654.0, 8969.0), (0.560, 0.434))
            : fs < 72000 ? ((1627.0, 8913.0), (0.549, 0.456)) : ((1611.0, 10038.0), (0.540, 0.549));
        return new End(3500, hz, weight, TrebleProduct, TrebleSum);
    }

    /// <summary>(S^2 + n1 S + n0) / (S^2 + d1 S + d0), with S = s / w0 for bass
    /// and w0 / s for treble.</summary>
    private readonly struct Section
    {
        private readonly double _n0, _n1, _d0, _d1, _w0;
        private readonly bool _treble;

        public Section(End end, double b, double t, bool treble, double fs)
        {
            double Warp(double hz) => Math.Tan(Math.PI * hz / fs);
            static double Gain(double db) => Math.Pow(10, db / 40);
            double w0 = Warp(end.ShelfHz);
            double Corner(double hz) => treble ? w0 / Warp(hz) : Warp(hz) / w0;
            double c0 = Corner(end.Hz.Item1), c1 = Corner(end.Hz.Item2);
            double r0 = Gain(t * end.Weight.Item1), r1 = Gain(t * end.Weight.Item2);
            double square = b * b + t * t;
            double u = square > 0 ? b * b / square : 0, w = square > 0 ? b * t / square : 0;
            double Blend(double[] m, double sign)
            {
                double odd = (m[3] + u * m[5]) * b + (m[4] + u * m[6]) * t;
                return Math.Exp(w * (m[0] + u * m[1] + w * m[2] + sign * odd / 12));
            }
            double product = Math.Pow(c0 * c1, 1 - u), sum = Math.Pow(Math.Sqrt(2) / (c0 + c1), u);
            _n0 = product * Gain(b) * r0 * r1 * Blend(end.Product, 1);
            _d0 = product / (Gain(b) * r0 * r1) * Blend(end.Product, -1);
            _n1 = sum * Gain(b / 2) * (c0 * r0 + c1 * r1) * Blend(end.Sum, 1);
            _d1 = sum / Gain(b / 2) * (c0 / r0 + c1 / r1) * Blend(end.Sum, -1);
            _w0 = w0;
            _treble = treble;
        }

        /// <summary>From the logs of n0, n1, d0 and d1.</summary>
        public Section(ReadOnlySpan<double> logs, End end, bool treble, double fs)
        {
            (_n0, _n1, _d0, _d1) = (Math.Exp(logs[0]), Math.Exp(logs[1]), Math.Exp(logs[2]), Math.Exp(logs[3]));
            _w0 = Math.Tan(Math.PI * end.ShelfHz / fs);
            _treble = treble;
        }

        /// <summary>The squared gain at the warped frequency <paramref name="w"/>.</summary>
        public double Power(double w)
        {
            double r = _treble ? _w0 / w : w / _w0, x = r * r;
            return (Square(_n0 - x) + _n1 * _n1 * x) / (Square(_d0 - x) + _d1 * _d1 * x);
        }

        private static double Square(double v) => v * v;
    }

    /// <summary>The firmware's tone_quad_curves(): <paramref name="a"/> and
    /// <paramref name="b"/> are places in the table, 0 to 6.</summary>
    private static (Section, Section) Quad(short[] table, double a, double b, double fs)
    {
        int i = Math.Min(5, (int)a), j = Math.Min(5, (int)b);
        double u = a - i, v = b - j;
        Span<double> logs = stackalloc double[8];
        for (int q = 0; q < 8; q++)
        {
            double At(int row, int column) => table[(row * 7 + column) * 8 + q];
            double lo = At(i, j) + (At(i, j + 1) - At(i, j)) * v;
            double hi = At(i + 1, j) + (At(i + 1, j + 1) - At(i + 1, j)) * v;
            logs[q] = (lo + (hi - lo) * u) / 2048;
        }
        return (new Section(logs[..4], Bass, false, fs), new Section(logs[4..], Treble(fs), true, fs));
    }

    private readonly Section _low, _high;
    private readonly double _sampleRate;

    /// <summary>The level the device takes off so that the loudest frequency
    /// sits at 0 dB.</summary>
    public double LevelDb { get; }

    public ToneResponse(ToneMode mode, float bassDb, float trebleDb, float tiltDb, double sampleRate)
    {
        double fs = _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        double bass = Math.Clamp(bassDb, -ToneModes.BassRange(mode), ToneModes.BassRange(mode)), treble = trebleDb;
        double tilt = Math.Clamp(tiltDb, -ToneModes.TiltRange(mode), ToneModes.TiltRange(mode));
        (_low, _high) = mode switch
        {
            ToneMode.Quad33 => Quad(ToneTables.Quad33, 3 + bass / 4, 3 + treble / 4, fs),
            ToneMode.Quad34 => Quad(ToneTables.Quad34, 3 + bass / 3, 3 + tilt, fs),
            _ => (new Section(Bass, bass, -tilt, false, fs), new Section(Treble(fs), treble, tilt, true, fs)),
        };

        // The device's own search: 20 points up from 20 Hz, and two below for the
        // Quad modes. Then it looks halfway to each neighbour of the highest and
        // fits a parabola over the best three.
        int below = mode == ToneMode.Standard ? 0 : 2;
        var x = new double[20 + below];
        var y = new double[x.Length];
        int top = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double w = Math.Tan(Math.PI * 20 * Math.Pow(1000, (i - below) / 19.0) / fs);
            x[i] = w * w;
            y[i] = Power(x[i]);
            if (y[i] > y[top]) top = i;
        }
        double peak = y[top];
        if (top > 0 && top < y.Length - 1)
        {
            Span<double> z = stackalloc[]
            {
                y[top - 1], Power(Math.Sqrt(x[top - 1] * x[top])), peak, Power(Math.Sqrt(x[top] * x[top + 1])), y[top + 1],
            };
            int m = 1;
            for (int i = 2; i <= 3; i++) if (z[i] > z[m]) m = i;
            double slope = z[m - 1] - z[m + 1], bend = 2 * z[m] - z[m - 1] - z[m + 1];
            peak = z[m] + (bend > 0 ? slope * slope / (8 * bend) : 0);
        }
        LevelDb = peak > 1 ? -10 * Math.Log10(peak) : 0;
    }

    private double Power(double x)
    {
        double w = Math.Sqrt(x);
        return _low.Power(w) * _high.Power(w);
    }

    public double DbAt(double hz)
    {
        double w = Math.Tan(Math.PI * hz / _sampleRate);
        return 10 * Math.Log10(_low.Power(w) * _high.Power(w)) + LevelDb;
    }

    /// <summary>The curve from 20 Hz to 20 kHz, for the graph.</summary>
    public (float Freq, float Db)[] Curve(int points = 121) => Enumerable.Range(0, points)
        .Select(i => 20 * Math.Pow(1000, i / (points - 1.0)))
        .Select(hz => ((float)hz, (float)DbAt(hz))).ToArray();
}
