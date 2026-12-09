using System;
using System.Collections.Generic;
using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>Upmixer v2 (wire V35, RP2350): two profiles share one engine and
/// generate seven channels, each routed to outputs in place of the source rows
/// (upmixer_v2_spec.md). After the macOS Console's Constants and ToolParameters.</summary>
public static class Upmix
{
    public const int NumProfiles = 2;
    public const int NumGen = 7;
    public const int BaseSize = 44;
    public const int ExtSize = 36;
    public const int StatusSize = 32;
    public const byte RouteInvert = 0x01;
    /// <summary>active_counts bit k = 2(k+1) active input channels.</summary>
    public const byte CountsMask = 0x0F;
    public const byte DefaultActiveCounts = 0x01;

    public const int GenA = 0, GenB = 1, GenC = 2, GenSA = 3, GenSB = 4, GenBA = 5, GenBB = 6;
    public static readonly string[] GenNames = { "Front A", "Front B", "Centre", "Side A", "Side B", "Back A", "Back B" };
    public static readonly string[] GenShort = { "A′", "B′", "C", "SA", "SB", "BA", "BB" };

    // UpmixStatus parked reasons.
    public const byte ParkedActive = 0, ParkedDisabled = 1, ParkedNoProfile = 2, ParkedRateTooHigh = 3,
        ParkedNoSource = 4, ParkedFading = 5, ParkedNothingRouted = 6;
}

/// <summary>One generated channel's routing (v2 spec 6.1): the outputs it
/// replaces the source rows on, a trim in 0.5 dB steps and a polarity flag.</summary>
public readonly record struct UpmixRoute(ushort OutMask, int TrimQ1, bool Invert)
{
    public float TrimDb => TrimQ1 / 2f;

    public static int Q1FromDb(float db) =>
        Math.Clamp((int)MathF.Round(db * 2), UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1);

    /// <summary>The FX.UPMIX_ROUTE payload.</summary>
    public byte[] ToBytes() => new byte[]
    {
        (byte)(OutMask & 0xFF), (byte)(OutMask >> 8),
        unchecked((byte)(sbyte)Math.Clamp(TrimQ1, sbyte.MinValue, sbyte.MaxValue)),
        Invert ? Upmix.RouteInvert : (byte)0,
    };

    public static UpmixRoute FromBytes(ReadOnlySpan<byte> d) =>
        new((ushort)(d[0] | d[1] << 8), (sbyte)d[2], (d[3] & Upmix.RouteInvert) != 0);
}

/// <summary>
/// One complete upmixer profile: the v1 parameters (FX.UPMIX_CONFIG, 44 bytes)
/// plus the v2 sources, activation counts, back-pair offset and routes
/// (FX.UPMIX_CONFIG_EXT, 36 bytes). Defaults are the firmware's. Immutable;
/// edit with <c>with</c> and <see cref="WithRoute"/>.
/// </summary>
public sealed record UpmixProfile
{
    public bool Enabled { get; init; }
    public int CenterMode { get; init; } = (int)UpmixCenterMode.Adaptive;
    public int SurroundMode { get; init; } = (int)UpmixSurroundMode.Adaptive;
    public float StrengthPct { get; init; } = UpmixLimits.StrengthDefaultPct;
    public float CenterWidthPct { get; init; } = UpmixLimits.WidthDefaultPct;
    public float ThresholdPct { get; init; } = UpmixLimits.ThresholdDefaultPct;
    public float AttackMs { get; init; } = UpmixLimits.AttackDefaultMs;
    public float ReleaseMs { get; init; } = UpmixLimits.ReleaseDefaultMs;
    public float DetectorHpfHz { get; init; } = UpmixLimits.DetHpfDefaultHz;
    public float SurroundDelayMs { get; init; } = UpmixLimits.SurDelayDefaultMs;
    public float SurroundHpfHz { get; init; } = UpmixLimits.SurHpfDefaultHz;
    public float SurroundLpfHz { get; init; } = UpmixLimits.SurLpfDefaultHz;
    public float DecorrPct { get; init; } = UpmixLimits.DecorrDefaultPct;
    /// <summary>Presence bell gain; the device stores it in 0.5 dB steps.</summary>
    public float PresenceDb { get; init; } = UpmixLimits.PresenceDefaultDb;
    /// <summary>Input channels playing the roles of L (A) and R (B).</summary>
    public int SrcA { get; init; }
    public int SrcB { get; init; } = 1;
    /// <summary>Bit k = this profile serves 2(k+1) active input channels.</summary>
    public byte ActiveCounts { get; init; } = Upmix.DefaultActiveCounts;
    public float BackOffsetMs { get; init; } = UpmixLimits.BackOffsetDefaultMs;
    public UpmixRoute[] Routes { get; init; } = new UpmixRoute[Upmix.NumGen];

    public static UpmixProfile Defaults => new();

    public bool Equals(UpmixProfile? o) =>
        o is not null && Enabled == o.Enabled && CenterMode == o.CenterMode && SurroundMode == o.SurroundMode
        && StrengthPct == o.StrengthPct && CenterWidthPct == o.CenterWidthPct && ThresholdPct == o.ThresholdPct
        && AttackMs == o.AttackMs && ReleaseMs == o.ReleaseMs && DetectorHpfHz == o.DetectorHpfHz
        && SurroundDelayMs == o.SurroundDelayMs && SurroundHpfHz == o.SurroundHpfHz && SurroundLpfHz == o.SurroundLpfHz
        && DecorrPct == o.DecorrPct && PresenceDb == o.PresenceDb && SrcA == o.SrcA && SrcB == o.SrcB
        && ActiveCounts == o.ActiveCounts && BackOffsetMs == o.BackOffsetMs && Routes.AsSpan().SequenceEqual(o.Routes);

    public override int GetHashCode() => HashCode.Combine(Enabled, CenterMode, SurroundMode, StrengthPct, SrcA, SrcB, ActiveCounts);

    /// <summary>A copy with route <paramref name="g"/> replaced (the array is copied).</summary>
    public UpmixProfile WithRoute(int g, UpmixRoute route)
    {
        var r = (UpmixRoute[])Routes.Clone();
        r[g] = route;
        return this with { Routes = r };
    }

    /// <summary>A copy whose routes keep only outputs below <paramref name="outputs"/>.</summary>
    public UpmixProfile MaskedTo(int outputs)
    {
        ushort m = (ushort)((1 << Math.Clamp(outputs, 0, 16)) - 1);
        return this with { Routes = Routes.Select(r => r with { OutMask = (ushort)(r.OutMask & m) }).ToArray() };
    }

    /// <summary>Outputs any generated channel is routed to.</summary>
    public ushort RoutedMask
    {
        get { ushort m = 0; foreach (var r in Routes) m |= r.OutMask; return m; }
    }

    /// <summary>Whether this profile serves <paramref name="inputCount"/> active inputs.</summary>
    public bool Serves(int inputCount) =>
        inputCount is >= 2 and <= 8 && inputCount % 2 == 0 && (ActiveCounts & (1 << (inputCount / 2 - 1))) != 0;

    /// <summary>Bytes 0..43 (FX.UPMIX_CONFIG and the bulk base section).</summary>
    public byte[] BaseBytes()
    {
        var b = new byte[Upmix.BaseSize];
        b[0] = (byte)(Enabled ? 1 : 0);
        b[1] = (byte)Math.Clamp(CenterMode, 0, 255);
        b[2] = (byte)Math.Clamp(SurroundMode, 0, 255);
        b[3] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(PresenceDb * 2f), -24, 24));
        float[] f = { StrengthPct, CenterWidthPct, ThresholdPct, AttackMs, ReleaseMs,
                      DetectorHpfHz, SurroundDelayMs, SurroundHpfHz, SurroundLpfHz, DecorrPct };
        for (int i = 0; i < f.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(4 + 4 * i), f[i]);
        return b;
    }

    /// <summary>Bytes 44..79 (FX.UPMIX_CONFIG_EXT and the bulk v2 section).</summary>
    public byte[] ExtBytes()
    {
        var b = new byte[Upmix.ExtSize];
        b[0] = (byte)Math.Clamp(SrcA, 0, 255);
        b[1] = (byte)Math.Clamp(SrcB, 0, 255);
        b[2] = (byte)(ActiveCounts & Upmix.CountsMask);
        BitConverter.TryWriteBytes(b.AsSpan(4), BackOffsetMs);
        for (int g = 0; g < Upmix.NumGen; g++) Routes[g].ToBytes().CopyTo(b, 8 + 4 * g);
        return b;
    }

    /// <summary>This profile with bytes 0..43 read from <paramref name="offset"/>; null when short.</summary>
    public UpmixProfile? WithBase(ReadOnlySpan<byte> d, int offset = 0)
    {
        if (d.Length < offset + Upmix.BaseSize) return null;
        var b = d.Slice(offset, Upmix.BaseSize).ToArray();
        float F(int i) => BitConverter.ToSingle(b, 4 + 4 * i);
        return this with
        {
            Enabled = b[0] != 0, CenterMode = b[1], SurroundMode = b[2], PresenceDb = (sbyte)b[3] / 2f,
            StrengthPct = F(0), CenterWidthPct = F(1), ThresholdPct = F(2), AttackMs = F(3), ReleaseMs = F(4),
            DetectorHpfHz = F(5), SurroundDelayMs = F(6), SurroundHpfHz = F(7), SurroundLpfHz = F(8), DecorrPct = F(9),
        };
    }

    /// <summary>This profile with bytes 44..79 read from <paramref name="offset"/>; null when short.</summary>
    public UpmixProfile? WithExt(ReadOnlySpan<byte> d, int offset = 0)
    {
        if (d.Length < offset + Upmix.ExtSize) return null;
        var b = d.Slice(offset, Upmix.ExtSize).ToArray();
        var routes = new UpmixRoute[Upmix.NumGen];
        for (int g = 0; g < Upmix.NumGen; g++) routes[g] = UpmixRoute.FromBytes(b.AsSpan(8 + 4 * g, 4));
        return this with
        {
            SrcA = b[0], SrcB = b[1], ActiveCounts = (byte)(b[2] & Upmix.CountsMask),
            BackOffsetMs = BitConverter.ToSingle(b, 4), Routes = routes,
        };
    }

    /// <summary>Both profiles from the bulk image: profile 0's base is the v1
    /// section; the v2 section holds profile 0's extension, then profile 1's
    /// base and extension (36 + 44 + 36 = 116 bytes).</summary>
    public static UpmixProfile[]? FromBulk(ReadOnlySpan<byte> base0, ReadOnlySpan<byte> v2)
    {
        if (Defaults.WithBase(base0) is not { } p0b || p0b.WithExt(v2) is not { } p0) return null;
        if (Defaults.WithBase(v2, Upmix.ExtSize) is not { } p1b
            || p1b.WithExt(v2, Upmix.ExtSize + Upmix.BaseSize) is not { } p1) return null;
        return new[] { p0, p1 };
    }

    /// <summary>One crosspoint as the v1 migration sees it.</summary>
    public readonly record struct MigrationCrosspoint(int Input, int Output, bool Enabled, float GainDb, bool Invert);

    /// <summary>Routes for a profile that came from a v1 configuration, derived
    /// from its matrix as the firmware derives them for an old slot (v2 spec
    /// 8.1): an output fed by exactly one of rows 0-4 gets that row's generated
    /// channel, with the crosspoint's gain as trim and its phase as polarity.
    /// Outputs fed by several of those rows stay on the matrix. The largest gain
    /// wins when a row feeds several outputs. Only enabled outputs take part
    /// (firmware upmix.c skips disabled ones); <paramref name="outputEnabled"/>
    /// null treats every output as enabled.</summary>
    public static UpmixRoute[] MigratedRoutes(IEnumerable<MigrationCrosspoint> matrix, int outputs,
        Func<int, bool>? outputEnabled = null)
    {
        var all = matrix.ToList();
        var routes = new UpmixRoute[Upmix.NumGen];
        var best = Enumerable.Repeat(float.NegativeInfinity, Upmix.NumGen).ToArray();
        for (int o = 0; o < Math.Min(outputs, 16); o++)
        {
            if (outputEnabled != null && !outputEnabled(o)) continue;
            var feeds = all.FindAll(c => c.Output == o && c.Input < 5 && c.Enabled && c.GainDb > -120);
            if (feeds.Count != 1) continue;
            var cp = feeds[0];
            int g = cp.Input;
            var r = routes[g] with { OutMask = (ushort)(routes[g].OutMask | (1 << o)) };
            if (cp.GainDb > best[g])
            {
                best[g] = cp.GainDb;
                r = r with { TrimQ1 = UpmixRoute.Q1FromDb(cp.GainDb), Invert = cp.Invert };
            }
            routes[g] = r;
        }
        return routes;
    }
}

/// <summary>FX.UPMIX_STATUS (v2 spec 7.4), 32 bytes. Fixed-point wire fields
/// are decoded to floats.</summary>
public sealed record UpmixStatus
{
    public const int WireSize = Upmix.StatusSize;

    public bool Active { get; init; }
    public byte ParkedReason { get; init; } = Upmix.ParkedDisabled;
    public float Correlation { get; init; }    // [-1, +1]
    public float Balance { get; init; }        // 0 centred .. 1 one-sided
    public float CenterGain { get; init; }     // 0..1
    public float LsGain { get; init; }
    public float RsGain { get; init; }
    /// <summary>Profile running, fading or about to run; null for none.</summary>
    public int? ActiveProfile { get; init; }
    /// <summary>Bit g: generated channel g passed 0 dBFS before its trim in the last second.</summary>
    public byte GenClip { get; init; }
    /// <summary>Peak per generated channel, 0..1 (1 = 0 dBFS).</summary>
    public float[] GenPeak { get; init; } = new float[Upmix.NumGen];

    public static UpmixStatus? FromBytes(ReadOnlySpan<byte> d)
    {
        if (d.Length < WireSize) return null;
        var b = d.ToArray();
        ushort U16(int o) => (ushort)(b[o] | b[o + 1] << 8);
        var peaks = new float[Upmix.NumGen];
        for (int g = 0; g < Upmix.NumGen; g++) peaks[g] = U16(18 + 2 * g) / 32767f;
        return new UpmixStatus
        {
            Active = b[0] != 0,
            ParkedReason = b[1],
            Correlation = (short)U16(2) / 16384f,
            Balance = (short)U16(4) / 16384f,
            CenterGain = U16(6) / 32767f,
            LsGain = U16(8) / 32767f,
            RsGain = U16(10) / 32767f,
            ActiveProfile = b[16] == 0xFF ? null : b[16],
            GenClip = b[17],
            GenPeak = peaks,
        };
    }
}

/// <summary>Engine rules shared by the view model and the window.</summary>
public static class UpmixRules
{
    /// <summary>The profile that runs for <paramref name="inputCount"/> active
    /// inputs (spec 3.2): the lowest enabled one that serves the count, has a
    /// route and whose sources exist. Null when the engine parks.</summary>
    public static int? RunningProfile(IReadOnlyList<UpmixProfile> profiles, int inputCount)
    {
        for (int p = 0; p < profiles.Count; p++)
        {
            var pr = profiles[p];
            if (!pr.Enabled || !pr.Serves(inputCount)) continue;
            return pr.RoutedMask != 0 && pr.SrcA < inputCount && pr.SrcB < inputCount ? p : null;
        }
        return null;
    }

    /// <summary>Both profiles on and claiming a common input count: profile 1
    /// never runs for that count.</summary>
    public static bool CountsOverlap(IReadOnlyList<UpmixProfile> profiles) =>
        profiles.Count >= 2 && profiles[0].Enabled && profiles[1].Enabled
        && (profiles[0].ActiveCounts & profiles[1].ActiveCounts) != 0;

    /// <summary>"2/4 ch" style text for an active-counts mask.</summary>
    public static string CountsText(byte mask)
    {
        var counts = Enumerable.Range(0, 4).Where(k => (mask & (1 << k)) != 0).Select(k => (2 * (k + 1)).ToString()).ToList();
        return counts.Count == 0 ? "none" : string.Join("/", counts) + " ch";
    }
}
