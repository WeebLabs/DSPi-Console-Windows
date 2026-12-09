using System;
using System.Collections.Generic;

namespace DSPiConsole.Core.Models;

/// <summary>
/// Stereo Spatializer (firmware 1.1.7, wire V36, FX 0xB0-0xBA, both chips).
/// One global configuration runs on the output pairs in its pair mask, after
/// the matrix and before crossfeed. Two modes: Width (mid/side with a bass
/// shelf) and Crosstalk Cancellation for loudspeakers. After the macOS
/// Console's SpatialConfig and SpatializerView.
/// </summary>
public static class SpatialLimits
{
    public const int ModeWidth = 0;
    public const int ModeXtc = 1;
    public const int ConfigSize = 32;

    public const float WidthMin = 0, WidthMax = 200;
    public const float ShelfMin = 100, ShelfMax = 1500;
    public const float SpanMin = 5, SpanMax = 30;
    public const float AttenMin = 2.5f, AttenMax = 20;
    public const float MidMin = 0, MidMax = 100;
    public const float TrimMin = -12, TrimMax = 0;

    public const byte DefaultPairs = 0x01;
    public const float DefaultWidth = 125, DefaultBassWidth = 150, DefaultShelf = 700;
    public const float DefaultSpan = 10, DefaultAtten = 3, DefaultMid = 100, DefaultTrim = 0;
}

/// <summary>The 32-byte FX.SPATIAL_CONFIG section: enabled, mode, pair mask,
/// a reserved byte, then seven float32 parameters.</summary>
public sealed record SpatialConfig
{
    public bool Enabled { get; init; }
    public int Mode { get; init; } = SpatialLimits.ModeWidth;
    /// <summary>Bit p runs the stage on output pair p (outputs 2p / 2p+1).</summary>
    public byte PairMask { get; init; } = SpatialLimits.DefaultPairs;
    public float WidthPct { get; init; } = SpatialLimits.DefaultWidth;
    public float BassWidthPct { get; init; } = SpatialLimits.DefaultBassWidth;
    public float ShelfHz { get; init; } = SpatialLimits.DefaultShelf;
    public float SpanDeg { get; init; } = SpatialLimits.DefaultSpan;
    public float AttenDb { get; init; } = SpatialLimits.DefaultAtten;
    public float MidPct { get; init; } = SpatialLimits.DefaultMid;
    public float TrimDb { get; init; } = SpatialLimits.DefaultTrim;

    public static readonly SpatialConfig Defaults = new();

    public bool IsXtc => Mode == SpatialLimits.ModeXtc;

    public byte[] ToBytes()
    {
        var d = new byte[SpatialLimits.ConfigSize];
        d[0] = (byte)(Enabled ? 1 : 0);
        d[1] = (byte)Math.Clamp(Mode, 0, 255);
        d[2] = PairMask;
        float[] f = { WidthPct, BassWidthPct, ShelfHz, SpanDeg, AttenDb, MidPct, TrimDb };
        for (int i = 0; i < f.Length; i++) BitConverter.TryWriteBytes(d.AsSpan(4 + 4 * i), f[i]);
        return d;
    }

    /// <summary>Decode a section at <paramref name="offset"/>. An unknown mode
    /// from newer firmware reads as Width with the stage off (spec 4).</summary>
    public static SpatialConfig? FromBytes(ReadOnlySpan<byte> d, int offset = 0)
    {
        if (d.Length < offset + SpatialLimits.ConfigSize) return null;
        var b = d.Slice(offset, SpatialLimits.ConfigSize).ToArray();
        int mode = b[1];
        float F(int i) => BitConverter.ToSingle(b, 4 + 4 * i);
        return new SpatialConfig
        {
            Enabled = b[0] != 0 && mode <= SpatialLimits.ModeXtc,
            Mode = mode <= SpatialLimits.ModeXtc ? mode : SpatialLimits.ModeWidth,
            PairMask = b[2],
            WidthPct = F(0), BassWidthPct = F(1), ShelfHz = F(2), SpanDeg = F(3),
            AttenDb = F(4), MidPct = F(5), TrimDb = F(6),
        };
    }

    /// <summary>Worst-case steady-state boost of the stage (spec 5), trim included.</summary>
    public float WorstBoostDb
    {
        get
        {
            float boost;
            if (IsXtc)
            {
                float g = MathF.Pow(10, -AttenDb / 20);
                boost = 20 * MathF.Log10(1 / (1 - Math.Min(g, 0.75f)));
            }
            else boost = 20 * MathF.Log10(Math.Max(1, Math.Max(WidthPct, BassWidthPct) / 100));
            return boost + TrimDb;
        }
    }
}

/// <summary>One click to a sensible setting for a listening situation. Each
/// sets every parameter of its mode and leaves the other mode's alone.</summary>
public sealed record SpatialStartingPoint(string Name, string Detail, int Mode,
    float Width = SpatialLimits.DefaultWidth, float BassWidth = SpatialLimits.DefaultBassWidth,
    float Shelf = SpatialLimits.DefaultShelf, float Span = SpatialLimits.DefaultSpan,
    float Atten = SpatialLimits.DefaultAtten, float Mid = SpatialLimits.DefaultMid)
{
    public SpatialConfig ApplyTo(SpatialConfig c) => Mode == SpatialLimits.ModeWidth
        ? c with { Mode = Mode, WidthPct = Width, BassWidthPct = BassWidth, ShelfHz = Shelf }
        : c with { Mode = Mode, SpanDeg = Span, AttenDb = Atten, MidPct = Mid };

    public bool Matches(SpatialConfig c) => c.Mode == Mode && (Mode == SpatialLimits.ModeWidth
        ? Near(c.WidthPct, Width) && Near(c.BassWidthPct, BassWidth) && Near(c.ShelfHz, Shelf)
        : Near(c.SpanDeg, Span) && Near(c.AttenDb, Atten) && Near(c.MidPct, Mid));

    private static bool Near(float a, float b) => Math.Abs(a - b) < 0.05f;

    public static readonly IReadOnlyList<SpatialStartingPoint> WidthPoints = new[]
    {
        new SpatialStartingPoint("Subtle", "A touch wider, with Gerzon's bass lift", SpatialLimits.ModeWidth, Width: 115, BassWidth: 135),
        new SpatialStartingPoint("Wide", "The default: wider image, fuller bass spread", SpatialLimits.ModeWidth, Width: 125, BassWidth: 150),
        new SpatialStartingPoint("Extra wide", "Well past the speakers; check mono-heavy material", SpatialLimits.ModeWidth, Width: 170, BassWidth: 190),
        new SpatialStartingPoint("Narrow", "Pulls a hard-panned mix toward the middle", SpatialLimits.ModeWidth, Width: 70, BassWidth: 80),
    };

    public static readonly IReadOnlyList<SpatialStartingPoint> XtcPoints = new[]
    {
        new SpatialStartingPoint("Desktop pair", "Speakers about ±10° from you, the RACE layout", SpatialLimits.ModeXtc, Span: 10, Atten: 3, Mid: 100),
        new SpatialStartingPoint("Close pair", "Laptop or soundbar drivers, about ±5°", SpatialLimits.ModeXtc, Span: 5, Atten: 3, Mid: 100),
        new SpatialStartingPoint("Stereo triangle", "A standard ±30° setup; the centre kept clean", SpatialLimits.ModeXtc, Span: 30, Atten: 4, Mid: 50),
    };
}
