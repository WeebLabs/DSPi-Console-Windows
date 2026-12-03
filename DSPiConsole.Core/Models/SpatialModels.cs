using System;

namespace DSPiConsole.Core.Models;

/// <summary>Stereo Spatializer processing mode (wire V36, FX 0x08B0-0x08BA).</summary>
public static class SpatialMode
{
    public const byte Width = 0;
    public const byte Xtc = 1;
}

/// <summary>Stereo Spatializer parameter ranges and firmware defaults.</summary>
public static class SpatialLimits
{
    public const byte DefaultPairs = 0x01;

    public const float WidthMinPct = 0f, WidthMaxPct = 200f, DefaultWidthPct = 125f;
    public const float BassWidthMinPct = 0f, BassWidthMaxPct = 200f, DefaultBassWidthPct = 150f;
    public const float ShelfMinHz = 100f, ShelfMaxHz = 1500f, DefaultShelfHz = 700f;
    public const float SpanMinDeg = 5f, SpanMaxDeg = 30f, DefaultSpanDeg = 10f;
    public const float AttenMinDb = 2.5f, AttenMaxDb = 20f, DefaultAttenDb = 3f;
    public const float MidMinPct = 0f, MidMaxPct = 100f, DefaultMidPct = 100f;
    public const float TrimMinDb = -12f, TrimMaxDb = 0f, DefaultTrimDb = 0f;
}

/// <summary>
/// 32-byte SpatialConfigPacket (FX.SPATIAL_CONFIG 0x08B0), byte-identical to the
/// WireSpatialParams bulk section at offset 6252 (wire V36+).
/// </summary>
public sealed class SpatialConfig : IEquatable<SpatialConfig>
{
    public const int WireSize = 32;

    public bool Enabled;
    public byte Mode = SpatialMode.Width;
    public byte PairMask = SpatialLimits.DefaultPairs;
    public float WidthPct = SpatialLimits.DefaultWidthPct;
    public float BassWidthPct = SpatialLimits.DefaultBassWidthPct;
    public float ShelfHz = SpatialLimits.DefaultShelfHz;
    public float SpanDeg = SpatialLimits.DefaultSpanDeg;
    public float AttenDb = SpatialLimits.DefaultAttenDb;
    public float MidPct = SpatialLimits.DefaultMidPct;
    public float TrimDb = SpatialLimits.DefaultTrimDb;

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = (byte)(Enabled ? 1 : 0);
        b[1] = Mode;
        b[2] = PairMask;
        BitConverter.GetBytes(WidthPct).CopyTo(b, 4);
        BitConverter.GetBytes(BassWidthPct).CopyTo(b, 8);
        BitConverter.GetBytes(ShelfHz).CopyTo(b, 12);
        BitConverter.GetBytes(SpanDeg).CopyTo(b, 16);
        BitConverter.GetBytes(AttenDb).CopyTo(b, 20);
        BitConverter.GetBytes(MidPct).CopyTo(b, 24);
        BitConverter.GetBytes(TrimDb).CopyTo(b, 28);
        return b;
    }

    /// <summary>Decodes a 32-byte packet at <paramref name="offset"/>; an unknown mode
    /// from newer firmware reads as Width with the stage off.</summary>
    public static SpatialConfig? FromBytes(byte[] d, int offset = 0)
    {
        if (d == null || d.Length < offset + WireSize) return null;
        byte rawMode = d[offset + 1];
        bool knownMode = rawMode <= SpatialMode.Xtc;
        return new SpatialConfig
        {
            Enabled = d[offset + 0] != 0 && knownMode,
            Mode = knownMode ? rawMode : SpatialMode.Width,
            PairMask = d[offset + 2],
            WidthPct = BitConverter.ToSingle(d, offset + 4),
            BassWidthPct = BitConverter.ToSingle(d, offset + 8),
            ShelfHz = BitConverter.ToSingle(d, offset + 12),
            SpanDeg = BitConverter.ToSingle(d, offset + 16),
            AttenDb = BitConverter.ToSingle(d, offset + 20),
            MidPct = BitConverter.ToSingle(d, offset + 24),
            TrimDb = BitConverter.ToSingle(d, offset + 28),
        };
    }

    public SpatialConfig Clone() => (SpatialConfig)MemberwiseClone();

    public bool Equals(SpatialConfig? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Enabled == other.Enabled
            && Mode == other.Mode
            && PairMask == other.PairMask
            && WidthPct == other.WidthPct
            && BassWidthPct == other.BassWidthPct
            && ShelfHz == other.ShelfHz
            && SpanDeg == other.SpanDeg
            && AttenDb == other.AttenDb
            && MidPct == other.MidPct
            && TrimDb == other.TrimDb;
    }

    public override bool Equals(object? obj) => obj is SpatialConfig other && Equals(other);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Enabled);
        h.Add(Mode);
        h.Add(PairMask);
        h.Add(WidthPct);
        h.Add(BassWidthPct);
        h.Add(ShelfHz);
        h.Add(SpanDeg);
        h.Add(AttenDb);
        h.Add(MidPct);
        h.Add(TrimDb);
        return h.ToHashCode();
    }
}
