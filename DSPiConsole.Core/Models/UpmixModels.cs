using System;

namespace DSPiConsole.Core.Models;

/// <summary>Centre-engine mode (upmixer_spec.md section 1). Off (wire V27+) was
/// appended as 2 rather than renumbered, so it sits last while the surround enum
/// puts its Off first; with Off the centre is silent and L/R stay bit-exact.</summary>
public enum UpmixCenterMode : byte { Passive = 0, Adaptive = 1, Off = 2 }

/// <summary>Surround-engine mode. Off removes rows 3-4 from the mix entirely.</summary>
public enum UpmixSurroundMode : byte { Off = 0, Passive = 1, Adaptive = 2 }

/// <summary>Param ids for REQ_UPMIX_SET/GET_PARAM (wValue). Every value travels
/// as a 4-byte float, including the enable and mode params.</summary>
public static class UpmixParam
{
    public const ushort Enabled = 0;
    public const ushort CenterMode = 1;
    public const ushort SurroundMode = 2;
    public const ushort Strength = 3;
    public const ushort CenterWidth = 4;
    public const ushort Threshold = 5;
    public const ushort Attack = 6;
    public const ushort Release = 7;
    public const ushort DetectorHpf = 8;
    public const ushort SurroundDelay = 9;
    public const ushort SurroundHpf = 10;
    public const ushort SurroundLpf = 11;
    public const ushort Decorr = 12;
    public const ushort Presence = 13;
    public const ushort SrcA = 14;
    public const ushort SrcB = 15;
    public const ushort ActiveCounts = 16;
    public const ushort BackOffset = 17;
}

/// <summary>Parked reasons reported by FX.UPMIX_STATUS (v2 spec §7.4).</summary>
public static class UpmixParkedReason
{
    public const byte Active = 0;
    public const byte Disabled = 1;
    /// <summary>v2: no enabled profile serves the active input count (v1: input not stereo).</summary>
    public const byte NoProfile = 2;
    public const byte RateTooHigh = 3;
    public const byte NoSource = 4;
    public const byte Fading = 5;
    public const byte NothingRouted = 6;
}

/// <summary>Stereo upmixer parameter ranges and defaults (spec section 4).
/// The firmware clamps out-of-range values when computing coefficients.</summary>
public static class UpmixLimits
{
    public const float StrengthMinPct = 0f, StrengthMaxPct = 100f, StrengthDefaultPct = 100f;
    public const float WidthMinPct = 0f, WidthMaxPct = 100f, WidthDefaultPct = 25f;
    public const float ThresholdMinPct = 0f, ThresholdMaxPct = 95f, ThresholdDefaultPct = 30f;
    public const float AttackMinMs = 1f, AttackMaxMs = 500f, AttackDefaultMs = 10f;
    public const float ReleaseMinMs = 5f, ReleaseMaxMs = 2000f, ReleaseDefaultMs = 100f;
    public const float DetHpfMinHz = 20f, DetHpfMaxHz = 1000f, DetHpfDefaultHz = 200f;
    public const float SurDelayMinMs = 0f, SurDelayMaxMs = 20f, SurDelayDefaultMs = 12f;
    public const float SurHpfMinHz = 20f, SurHpfMaxHz = 2000f, SurHpfDefaultHz = 300f;
    public const float SurLpfMinHz = 1000f, SurLpfMaxHz = 20000f, SurLpfDefaultHz = 7000f;
    public const float DecorrMinPct = 0f, DecorrMaxPct = 100f, DecorrDefaultPct = 90f;
    public const float PresenceMinDb = -12f, PresenceMaxDb = 12f, PresenceDefaultDb = 0f;

    public const int NumProfiles = 2;
    public const int NumGen = 7;
    public const int GenA = 0, GenB = 1, GenC = 2, GenSA = 3, GenSB = 4, GenBA = 5, GenBB = 6;
    public static readonly string[] GenNames = { "Front A", "Front B", "Centre", "Side A", "Side B", "Back A", "Back B" };
    public static readonly string[] GenShortNames = { "A′", "B′", "C", "SA", "SB", "BA", "BB" };

    public const int TrimMinQ1 = -80;
    public const int TrimMaxQ1 = 12;
    public const byte RouteInvertFlag = 0x01;
    public const byte CountsMask = 0x0F;
    public const byte DefaultActiveCounts = 0x01;
    public const float BackOffsetMinMs = 0f, BackOffsetMaxMs = 10f, DefaultBackOffsetMs = 2f;
}

/// <summary>
/// The 44-byte UpmixConfigPacket (REQ_UPMIX_SET/GET_CONFIG 0x4A/0x4B), byte-identical
/// to the WireUpmixParams bulk section at offset 5900 (wire V25+). presence_q1 at
/// offset 3 carries the presence bell gain in 0.5 dB steps; exposed here as plain dB.
/// V27 widened center_mode to 0-2 without changing the layout.
/// </summary>
public sealed class UpmixConfig
{
    public const int WireSize = 44;

    public bool Enabled;
    public byte CenterMode = (byte)UpmixCenterMode.Adaptive;
    public byte SurroundMode = (byte)UpmixSurroundMode.Adaptive;
    public float PresenceDb = UpmixLimits.PresenceDefaultDb;
    public float StrengthPct = UpmixLimits.StrengthDefaultPct;
    public float CenterWidthPct = UpmixLimits.WidthDefaultPct;
    public float CorrThresholdPct = UpmixLimits.ThresholdDefaultPct;
    public float AttackMs = UpmixLimits.AttackDefaultMs;
    public float ReleaseMs = UpmixLimits.ReleaseDefaultMs;
    public float DetectorHpfHz = UpmixLimits.DetHpfDefaultHz;
    public float SurroundDelayMs = UpmixLimits.SurDelayDefaultMs;
    public float SurroundHpfHz = UpmixLimits.SurHpfDefaultHz;
    public float SurroundLpfHz = UpmixLimits.SurLpfDefaultHz;
    public float DecorrPct = UpmixLimits.DecorrDefaultPct;

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = (byte)(Enabled ? 1 : 0);
        b[1] = CenterMode;
        b[2] = SurroundMode;
        b[3] = unchecked((byte)(sbyte)Math.Clamp(
            (int)MathF.Round(PresenceDb * 2f), -24, 24));
        BitConverter.GetBytes(StrengthPct).CopyTo(b, 4);
        BitConverter.GetBytes(CenterWidthPct).CopyTo(b, 8);
        BitConverter.GetBytes(CorrThresholdPct).CopyTo(b, 12);
        BitConverter.GetBytes(AttackMs).CopyTo(b, 16);
        BitConverter.GetBytes(ReleaseMs).CopyTo(b, 20);
        BitConverter.GetBytes(DetectorHpfHz).CopyTo(b, 24);
        BitConverter.GetBytes(SurroundDelayMs).CopyTo(b, 28);
        BitConverter.GetBytes(SurroundHpfHz).CopyTo(b, 32);
        BitConverter.GetBytes(SurroundLpfHz).CopyTo(b, 36);
        BitConverter.GetBytes(DecorrPct).CopyTo(b, 40);
        return b;
    }

    public static UpmixConfig? FromBytes(byte[] d, int offset = 0)
    {
        if (d == null || d.Length < offset + WireSize) return null;
        return new UpmixConfig
        {
            Enabled = d[offset + 0] != 0,
            CenterMode = d[offset + 1],
            SurroundMode = d[offset + 2],
            PresenceDb = (sbyte)d[offset + 3] / 2f,
            StrengthPct = BitConverter.ToSingle(d, offset + 4),
            CenterWidthPct = BitConverter.ToSingle(d, offset + 8),
            CorrThresholdPct = BitConverter.ToSingle(d, offset + 12),
            AttackMs = BitConverter.ToSingle(d, offset + 16),
            ReleaseMs = BitConverter.ToSingle(d, offset + 20),
            DetectorHpfHz = BitConverter.ToSingle(d, offset + 24),
            SurroundDelayMs = BitConverter.ToSingle(d, offset + 28),
            SurroundHpfHz = BitConverter.ToSingle(d, offset + 32),
            SurroundLpfHz = BitConverter.ToSingle(d, offset + 36),
            DecorrPct = BitConverter.ToSingle(d, offset + 40),
        };
    }
}

/// <summary>The 32-byte UpmixStatus telemetry packet (FX.UPMIX_STATUS 0x0881, v2 spec §7.4).
/// Fixed-point wire fields are decoded to floats.</summary>
public sealed class UpmixStatus
{
    public const int WireSize = 32;

    public bool Active;
    public byte ParkedReason;    // UpmixParkedReason.*
    public float Correlation;    // [-1, +1]; zero in passive centre mode
    public float Balance;        // 0 = centred, 1 = fully one-sided
    public float CenterGain;     // [0, 1] live extraction gain
    public float LsGain;         // [0, 1]
    public float RsGain;         // [0, 1]
    public int? ActiveProfile;   // 0..1 when running/fading, null when 0xFF
    public byte GenClip;         // bit g: generated channel g clipped pre-trim
    public float[] GenPeak = new float[UpmixLimits.NumGen];

    public static UpmixStatus? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var peaks = new float[UpmixLimits.NumGen];
        for (int g = 0; g < UpmixLimits.NumGen; g++)
            peaks[g] = BitConverter.ToUInt16(d, 18 + 2 * g) / 32767f;
        return new UpmixStatus
        {
            Active = d[0] != 0,
            ParkedReason = d[1],
            Correlation = BitConverter.ToInt16(d, 2) / 16384f,
            Balance = BitConverter.ToInt16(d, 4) / 16384f,
            CenterGain = BitConverter.ToUInt16(d, 6) / 32767f,
            LsGain = BitConverter.ToUInt16(d, 8) / 32767f,
            RsGain = BitConverter.ToUInt16(d, 10) / 32767f,
            ActiveProfile = d[16] == 0xFF ? null : d[16],
            GenClip = d[17],
            GenPeak = peaks,
        };
    }
}

/// <summary>One generated channel's routing (v2 spec §6.1): the outputs it replaces the
/// source rows on, a trim in 0.5 dB steps and a polarity flag.</summary>
public readonly record struct UpmixRoute(ushort OutMask, int TrimQ1, bool Invert)
{
    public const int WireSize = 4;

    public float TrimDb => TrimQ1 / 2f;

    public static int Q1FromDb(float db) =>
        Math.Clamp((int)MathF.Round(db * 2f), UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1);

    public byte[] ToBytes() => new[]
    {
        (byte)(OutMask & 0xFF),
        (byte)(OutMask >> 8),
        unchecked((byte)(sbyte)Math.Clamp(TrimQ1, UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1)),
        Invert ? UpmixLimits.RouteInvertFlag : (byte)0,
    };
}

/// <summary>One crosspoint as the v1 upmixer migration sees it.</summary>
public readonly record struct UpmixMigrationCrosspoint(int Input, int Output, bool Enabled, float GainDb, bool Invert);

/// <summary>One complete upmixer v2 profile: the v1 parameters plus the v2 sources,
/// activation counts, back-pair offset and 7 generated-channel routes.</summary>
public sealed class UpmixProfile : IEquatable<UpmixProfile>
{
    public const int BaseWireSize = 44;
    public const int ExtWireSize = 36;
    public const int WireV2SectionSize = ExtWireSize * 2 + BaseWireSize; // 116 bytes

    public bool Enabled;
    public byte CenterMode = (byte)UpmixCenterMode.Adaptive;
    public byte SurroundMode = (byte)UpmixSurroundMode.Adaptive;
    public float StrengthPct = UpmixLimits.StrengthDefaultPct;
    public float CenterWidthPct = UpmixLimits.WidthDefaultPct;
    public float CorrThresholdPct = UpmixLimits.ThresholdDefaultPct;
    public float AttackMs = UpmixLimits.AttackDefaultMs;
    public float ReleaseMs = UpmixLimits.ReleaseDefaultMs;
    public float DetectorHpfHz = UpmixLimits.DetHpfDefaultHz;
    public float SurroundDelayMs = UpmixLimits.SurDelayDefaultMs;
    public float SurroundHpfHz = UpmixLimits.SurHpfDefaultHz;
    public float SurroundLpfHz = UpmixLimits.SurLpfDefaultHz;
    public float DecorrPct = UpmixLimits.DecorrDefaultPct;
    public float PresenceDb = UpmixLimits.PresenceDefaultDb;
    public int SrcA = 0;
    public int SrcB = 1;
    public byte ActiveCounts = UpmixLimits.DefaultActiveCounts;
    public float BackOffsetMs = UpmixLimits.DefaultBackOffsetMs;
    public UpmixRoute[] Routes = new UpmixRoute[UpmixLimits.NumGen];

    /// <summary>Outputs any generated channel is routed to.</summary>
    public ushort RoutedMask
    {
        get
        {
            ushort m = 0;
            for (int g = 0; g < Routes.Length; g++) m |= Routes[g].OutMask;
            return m;
        }
    }

    /// <summary>Whether this profile serves <paramref name="inputCount"/> active input channels.</summary>
    public bool Serves(int inputCount)
    {
        if (inputCount < 2 || inputCount > 8 || (inputCount & 1) != 0) return false;
        return (ActiveCounts & (1 << ((inputCount / 2) - 1))) != 0;
    }

    /// <summary>Bytes 0..43 (FX.UPMIX_CONFIG and the bulk base section).</summary>
    public byte[] BaseToBytes()
    {
        var b = new byte[BaseWireSize];
        b[0] = (byte)(Enabled ? 1 : 0);
        b[1] = CenterMode;
        b[2] = SurroundMode;
        b[3] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(PresenceDb * 2f), -24, 24));
        BitConverter.GetBytes(StrengthPct).CopyTo(b, 4);
        BitConverter.GetBytes(CenterWidthPct).CopyTo(b, 8);
        BitConverter.GetBytes(CorrThresholdPct).CopyTo(b, 12);
        BitConverter.GetBytes(AttackMs).CopyTo(b, 16);
        BitConverter.GetBytes(ReleaseMs).CopyTo(b, 20);
        BitConverter.GetBytes(DetectorHpfHz).CopyTo(b, 24);
        BitConverter.GetBytes(SurroundDelayMs).CopyTo(b, 28);
        BitConverter.GetBytes(SurroundHpfHz).CopyTo(b, 32);
        BitConverter.GetBytes(SurroundLpfHz).CopyTo(b, 36);
        BitConverter.GetBytes(DecorrPct).CopyTo(b, 40);
        return b;
    }

    /// <summary>Bytes 44..79 (FX.UPMIX_CONFIG_EXT and the bulk v2 section).</summary>
    public byte[] ExtToBytes()
    {
        var b = new byte[ExtWireSize];
        b[0] = (byte)Math.Clamp(SrcA, 0, 255);
        b[1] = (byte)Math.Clamp(SrcB, 0, 255);
        b[2] = (byte)(ActiveCounts & UpmixLimits.CountsMask);
        BitConverter.GetBytes(BackOffsetMs).CopyTo(b, 4);
        int count = Math.Min(Routes.Length, UpmixLimits.NumGen);
        for (int g = 0; g < count; g++)
        {
            var r = Routes[g];
            int o = 8 + 4 * g;
            b[o] = (byte)(r.OutMask & 0xFF);
            b[o + 1] = (byte)(r.OutMask >> 8);
            b[o + 2] = unchecked((byte)(sbyte)Math.Clamp(r.TrimQ1, UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1));
            b[o + 3] = r.Invert ? UpmixLimits.RouteInvertFlag : (byte)0;
        }
        return b;
    }

    public void DecodeBase(byte[] d, int offset = 0)
    {
        if (d == null || d.Length < offset + BaseWireSize) return;
        Enabled = d[offset + 0] != 0;
        CenterMode = d[offset + 1];
        SurroundMode = d[offset + 2];
        PresenceDb = (sbyte)d[offset + 3] / 2f;
        StrengthPct = BitConverter.ToSingle(d, offset + 4);
        CenterWidthPct = BitConverter.ToSingle(d, offset + 8);
        CorrThresholdPct = BitConverter.ToSingle(d, offset + 12);
        AttackMs = BitConverter.ToSingle(d, offset + 16);
        ReleaseMs = BitConverter.ToSingle(d, offset + 20);
        DetectorHpfHz = BitConverter.ToSingle(d, offset + 24);
        SurroundDelayMs = BitConverter.ToSingle(d, offset + 28);
        SurroundHpfHz = BitConverter.ToSingle(d, offset + 32);
        SurroundLpfHz = BitConverter.ToSingle(d, offset + 36);
        DecorrPct = BitConverter.ToSingle(d, offset + 40);
    }

    public void DecodeExt(byte[] d, int offset = 0)
    {
        if (d == null || d.Length < offset + ExtWireSize) return;
        SrcA = d[offset + 0];
        SrcB = d[offset + 1];
        ActiveCounts = (byte)(d[offset + 2] & UpmixLimits.CountsMask);
        BackOffsetMs = BitConverter.ToSingle(d, offset + 4);
        if (Routes.Length != UpmixLimits.NumGen)
            Routes = new UpmixRoute[UpmixLimits.NumGen];
        for (int g = 0; g < UpmixLimits.NumGen; g++)
        {
            int o = offset + 8 + 4 * g;
            Routes[g] = new UpmixRoute(
                (ushort)(d[o] | (d[o + 1] << 8)),
                (sbyte)d[o + 2],
                (d[o + 3] & UpmixLimits.RouteInvertFlag) != 0);
        }
    }

    /// <summary>Routes for a profile that came from a v1 configuration, derived from its
    /// matrix as the firmware derives them for an old slot (v2 spec §8.1).</summary>
    public static UpmixRoute[] MigratedRoutes(IEnumerable<UpmixMigrationCrosspoint> matrix, int outputs)
    {
        var routes = new UpmixRoute[UpmixLimits.NumGen];
        var bestGain = Enumerable.Repeat(float.NegativeInfinity, UpmixLimits.NumGen).ToArray();
        var list = matrix as IList<UpmixMigrationCrosspoint> ?? matrix.ToList();
        int limit = Math.Min(outputs, 16);
        for (int outCh = 0; outCh < limit; outCh++)
        {
            UpmixMigrationCrosspoint? single = null;
            int feedCount = 0;
            foreach (var cp in list)
            {
                if (cp.Output == outCh && cp.Input >= 0 && cp.Input < 5 && cp.Enabled && cp.GainDb > -120f)
                {
                    single = cp;
                    feedCount++;
                    if (feedCount > 1) break;
                }
            }
            if (feedCount != 1 || single is not { } match) continue;
            int g = match.Input;
            var cur = routes[g];
            ushort mask = (ushort)(cur.OutMask | (1 << outCh));
            if (match.GainDb > bestGain[g])
            {
                bestGain[g] = match.GainDb;
                routes[g] = new UpmixRoute(mask, UpmixRoute.Q1FromDb(match.GainDb), match.Invert);
            }
            else
            {
                routes[g] = cur with { OutMask = mask };
            }
        }
        return routes;
    }

    public UpmixProfile Clone()
    {
        var copy = (UpmixProfile)MemberwiseClone();
        copy.Routes = (UpmixRoute[])Routes.Clone();
        return copy;
    }

    public bool Equals(UpmixProfile? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Enabled == other.Enabled
            && CenterMode == other.CenterMode
            && SurroundMode == other.SurroundMode
            && StrengthPct == other.StrengthPct
            && CenterWidthPct == other.CenterWidthPct
            && CorrThresholdPct == other.CorrThresholdPct
            && AttackMs == other.AttackMs
            && ReleaseMs == other.ReleaseMs
            && DetectorHpfHz == other.DetectorHpfHz
            && SurroundDelayMs == other.SurroundDelayMs
            && SurroundHpfHz == other.SurroundHpfHz
            && SurroundLpfHz == other.SurroundLpfHz
            && DecorrPct == other.DecorrPct
            && PresenceDb == other.PresenceDb
            && SrcA == other.SrcA
            && SrcB == other.SrcB
            && ActiveCounts == other.ActiveCounts
            && BackOffsetMs == other.BackOffsetMs
            && Routes.SequenceEqual(other.Routes);
    }

    public override bool Equals(object? obj) => obj is UpmixProfile other && Equals(other);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Enabled);
        h.Add(CenterMode);
        h.Add(SurroundMode);
        h.Add(PresenceDb);
        h.Add(SrcA);
        h.Add(SrcB);
        h.Add(ActiveCounts);
        h.Add(BackOffsetMs);
        foreach (var r in Routes) h.Add(r);
        return h.ToHashCode();
    }
}
