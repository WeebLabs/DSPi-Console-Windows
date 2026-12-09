using System;
using System.Linq;
using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class UpmixV2ModelsTests
{
    private static UpmixProfile Sample() => UpmixProfile.Defaults
        .WithRoute(Upmix.GenC, new UpmixRoute(0b0100, -6, false))
        .WithRoute(Upmix.GenBB, new UpmixRoute(0x8001, 12, true)) with
        {
            Enabled = true, CenterMode = 2, SurroundMode = 1, PresenceDb = -3.5f, StrengthPct = 80,
            SrcA = 2, SrcB = 3, ActiveCounts = 0b0101, BackOffsetMs = 4.5f,
        };

    [Fact]
    public void BaseAndExtRoundTrip()
    {
        var p = Sample();
        var back = UpmixProfile.Defaults.WithBase(p.BaseBytes())!.WithExt(p.ExtBytes())!;
        Assert.Equal(p, back);
        Assert.Equal(Upmix.BaseSize, p.BaseBytes().Length);
        Assert.Equal(Upmix.ExtSize, p.ExtBytes().Length);
        // Route layout: mask LE, trim as int8, invert flag.
        var ext = p.ExtBytes();
        int o = 8 + 4 * Upmix.GenBB;
        Assert.Equal(new byte[] { 0x01, 0x80, 12, Upmix.RouteInvert }, ext[o..(o + 4)]);
        Assert.Equal(unchecked((byte)-7), p.BaseBytes()[3]);   // presence in 0.5 dB steps
    }

    [Fact]
    public void BulkLayoutIsExt0Base1Ext1()
    {
        var p0 = Sample();
        var p1 = UpmixProfile.Defaults with { Enabled = true, SrcA = 4, SrcB = 5, ActiveCounts = 0b0100 };
        var v2 = p0.ExtBytes().Concat(p1.BaseBytes()).Concat(p1.ExtBytes()).ToArray();
        Assert.Equal(116, v2.Length);
        var both = UpmixProfile.FromBulk(p0.BaseBytes(), v2)!;
        Assert.Equal(p0, both[0]);
        Assert.Equal(p1, both[1]);
    }

    [Fact]
    public void RunningProfileNeedsServedCountRoutesAndSources()
    {
        var routed = UpmixProfile.Defaults.WithRoute(Upmix.GenC, new UpmixRoute(1, 0, false)) with { Enabled = true };
        var none = new[] { routed with { Enabled = false }, UpmixProfile.Defaults };
        Assert.Null(UpmixRules.RunningProfile(none, 2));
        Assert.Equal(0, UpmixRules.RunningProfile(new[] { routed, UpmixProfile.Defaults }, 2));
        Assert.Null(UpmixRules.RunningProfile(new[] { routed, UpmixProfile.Defaults }, 4));   // counts 2 only
        // Lowest enabled serving profile wins, even when it then parks.
        var p0 = UpmixProfile.Defaults with { Enabled = true, ActiveCounts = 0b0010 };       // 4 ch, no routes
        var p1 = routed with { ActiveCounts = 0b0010 };
        Assert.Null(UpmixRules.RunningProfile(new[] { p0, p1 }, 4));
        Assert.True(UpmixRules.CountsOverlap(new[] { p0, p1 }));
        // Sources beyond the input count park the engine.
        Assert.Null(UpmixRules.RunningProfile(new[] { routed with { SrcB = 5 }, UpmixProfile.Defaults }, 2));
        Assert.Equal("2/6 ch", UpmixRules.CountsText(0b0101));
        Assert.Equal("none", UpmixRules.CountsText(0));
    }

    [Fact]
    public void MigrationTakesSoleFeedsOnly()
    {
        var m = new[]
        {
            new UpmixProfile.MigrationCrosspoint(0, 0, true, 0, false),     // L -> out 0 alone
            new UpmixProfile.MigrationCrosspoint(2, 2, true, -3, true),     // C -> out 2 alone
            new UpmixProfile.MigrationCrosspoint(2, 3, true, 1, false),     // C -> out 3 alone, louder
            new UpmixProfile.MigrationCrosspoint(0, 4, true, 0, false),     // out 4 fed by two rows
            new UpmixProfile.MigrationCrosspoint(1, 4, true, 0, false),
            new UpmixProfile.MigrationCrosspoint(3, 5, false, 0, false),    // disabled
        };
        var r = UpmixProfile.MigratedRoutes(m, 8);
        Assert.Equal(1, r[Upmix.GenA].OutMask);
        Assert.Equal(0b1100, r[Upmix.GenC].OutMask);
        Assert.Equal(2, r[Upmix.GenC].TrimQ1);          // the +1 dB feed won
        Assert.False(r[Upmix.GenC].Invert);
        Assert.Equal(0, r[Upmix.GenB].OutMask);
        Assert.Equal(0, r[Upmix.GenSA].OutMask);

        // A disabled output takes no route and cannot win the trim (upmix.c).
        var off = UpmixProfile.MigratedRoutes(m, 8, o => o != 3);
        Assert.Equal(0b0100, off[Upmix.GenC].OutMask);
        Assert.NotEqual(2, off[Upmix.GenC].TrimQ1);
    }

    [Fact]
    public void StatusDecodes32Bytes()
    {
        var d = new byte[32];
        d[0] = 1; d[1] = Upmix.ParkedActive;
        BitConverter.TryWriteBytes(d.AsSpan(2), (short)-8192);
        BitConverter.TryWriteBytes(d.AsSpan(6), (ushort)32767);
        d[16] = 1; d[17] = 0b100;
        BitConverter.TryWriteBytes(d.AsSpan(18 + 2 * Upmix.GenC), (ushort)16384);
        var s = UpmixStatus.FromBytes(d)!;
        Assert.True(s.Active);
        Assert.Equal(-0.5f, s.Correlation, 3);
        Assert.Equal(1f, s.CenterGain, 3);
        Assert.Equal(1, s.ActiveProfile);
        Assert.Equal(0b100, s.GenClip);
        Assert.Equal(0.5f, s.GenPeak[Upmix.GenC], 2);
        d[16] = 0xFF;
        Assert.Null(UpmixStatus.FromBytes(d)!.ActiveProfile);
        Assert.Null(UpmixStatus.FromBytes(new byte[16]));
    }
}
