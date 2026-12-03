using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// Byte-exact wire-format tests for Stereo Upmixer v2 (upmixer_spec.md, wire V35/V36).
/// </summary>
public class UpmixerWireTests
{
    [Fact]
    public void ParamIdsMatchSpec()
    {
        Assert.Equal(0, UpmixParam.Enabled);
        Assert.Equal(1, UpmixParam.CenterMode);
        Assert.Equal(2, UpmixParam.SurroundMode);
        Assert.Equal(3, UpmixParam.Strength);
        Assert.Equal(4, UpmixParam.CenterWidth);
        Assert.Equal(5, UpmixParam.Threshold);
        Assert.Equal(6, UpmixParam.Attack);
        Assert.Equal(7, UpmixParam.Release);
        Assert.Equal(8, UpmixParam.DetectorHpf);
        Assert.Equal(9, UpmixParam.SurroundDelay);
        Assert.Equal(10, UpmixParam.SurroundHpf);
        Assert.Equal(11, UpmixParam.SurroundLpf);
        Assert.Equal(12, UpmixParam.Decorr);
        Assert.Equal(13, UpmixParam.Presence);
        Assert.Equal(14, UpmixParam.SrcA);
        Assert.Equal(15, UpmixParam.SrcB);
        Assert.Equal(16, UpmixParam.ActiveCounts);
        Assert.Equal(17, UpmixParam.BackOffset);
    }

    [Fact]
    public void ParkedReasonsMatchSpec()
    {
        Assert.Equal(0, UpmixParkedReason.Active);
        Assert.Equal(1, UpmixParkedReason.Disabled);
        Assert.Equal(2, UpmixParkedReason.NoProfile);
        Assert.Equal(3, UpmixParkedReason.RateTooHigh);
        Assert.Equal(4, UpmixParkedReason.NoSource);
        Assert.Equal(5, UpmixParkedReason.Fading);
        Assert.Equal(6, UpmixParkedReason.NothingRouted);
    }

    [Fact]
    public void BasePacketRoundTrips()
    {
        var p = new UpmixProfile
        {
            Enabled = true,
            CenterMode = (byte)UpmixCenterMode.Adaptive,
            SurroundMode = (byte)UpmixSurroundMode.Passive,
            PresenceDb = -3.5f,
            StrengthPct = 80f,
            CenterWidthPct = 40f,
            CorrThresholdPct = 25f,
            AttackMs = 15f,
            ReleaseMs = 150f,
            DetectorHpfHz = 250f,
            SurroundDelayMs = 10f,
            SurroundHpfHz = 350f,
            SurroundLpfHz = 8000f,
            DecorrPct = 75f,
        };

        var bytes = p.BaseToBytes();
        Assert.Equal(UpmixProfile.BaseWireSize, bytes.Length);
        Assert.Equal(44, bytes.Length);
        Assert.Equal(1, bytes[0]);
        Assert.Equal(1, bytes[1]);
        Assert.Equal(1, bytes[2]);
        Assert.Equal(unchecked((byte)(sbyte)(-7)), bytes[3]);

        var decoded = new UpmixProfile();
        decoded.DecodeBase(bytes);
        Assert.Equal(p, decoded);
    }

    [Fact]
    public void ExtPacketRoundTrips()
    {
        var p = new UpmixProfile
        {
            SrcA = 2,
            SrcB = 3,
            ActiveCounts = 0x05, // 2 ch and 6 ch
            BackOffsetMs = 4.5f,
        };
        p.Routes[UpmixLimits.GenA] = new UpmixRoute(0x0001, 0, false);
        p.Routes[UpmixLimits.GenC] = new UpmixRoute(0x0004, -6, true);
        p.Routes[UpmixLimits.GenBB] = new UpmixRoute(0x0180, 12, false);

        var bytes = p.ExtToBytes();
        Assert.Equal(UpmixProfile.ExtWireSize, bytes.Length);
        Assert.Equal(36, bytes.Length);
        Assert.Equal(2, bytes[0]);
        Assert.Equal(3, bytes[1]);
        Assert.Equal(0x05, bytes[2]);
        Assert.Equal(4.5f, BitConverter.ToSingle(bytes, 4));
        // Route C at offset 8 + 4*2 = 16
        Assert.Equal(0x04, bytes[16]);
        Assert.Equal(0x00, bytes[17]);
        Assert.Equal(unchecked((byte)(sbyte)(-6)), bytes[18]);
        Assert.Equal(UpmixLimits.RouteInvertFlag, bytes[19]);

        var decoded = new UpmixProfile();
        decoded.DecodeExt(bytes);
        Assert.Equal(p, decoded);
    }

    [Fact]
    public void RoutePacketEncodesAndClampsTrim()
    {
        Assert.Equal(12, UpmixRoute.Q1FromDb(10f));
        Assert.Equal(-80, UpmixRoute.Q1FromDb(-50f));
        Assert.Equal(-5, UpmixRoute.Q1FromDb(-2.5f));

        var route = new UpmixRoute(0x0006, -5, true);
        Assert.Equal(-2.5f, route.TrimDb);
        var pkt = route.ToBytes();
        Assert.Equal(new byte[] { 0x06, 0x00, unchecked((byte)(sbyte)(-5)), 0x01 }, pkt);
    }

    [Fact]
    public void ServesMatchesEvenInputCountsInMask()
    {
        var p = new UpmixProfile { ActiveCounts = 0x05 }; // bit 0 (2 ch) and bit 2 (6 ch)
        Assert.True(p.Serves(2));
        Assert.False(p.Serves(4));
        Assert.True(p.Serves(6));
        Assert.False(p.Serves(8));
        Assert.False(p.Serves(1));
        Assert.False(p.Serves(10));
    }

    [Fact]
    public void StatusV2Decodes32Bytes()
    {
        var d = new byte[32];
        d[0] = 1;
        d[1] = UpmixParkedReason.Active;
        BitConverter.GetBytes((short)-16384).CopyTo(d, 2);
        BitConverter.GetBytes((ushort)16384).CopyTo(d, 4);
        BitConverter.GetBytes((ushort)32767).CopyTo(d, 6);
        BitConverter.GetBytes((ushort)16383).CopyTo(d, 8);
        BitConverter.GetBytes((ushort)0).CopyTo(d, 10);
        d[16] = 1;    // activeProfile = 1
        d[17] = 0x04; // genClip bit 2 (Centre)
        BitConverter.GetBytes((ushort)32767).CopyTo(d, 18 + 2 * UpmixLimits.GenC);

        var st = UpmixStatus.FromBytes(d);
        Assert.NotNull(st);
        Assert.True(st!.Active);
        Assert.Equal(UpmixParkedReason.Active, st.ParkedReason);
        Assert.Equal(-1.0f, st.Correlation, 3);
        Assert.Equal(1.0f, st.Balance, 3);
        Assert.Equal(1.0f, st.CenterGain, 3);
        Assert.Equal(0.5f, st.LsGain, 2);
        Assert.Equal(1, st.ActiveProfile);
        Assert.Equal(0x04, st.GenClip);
        Assert.Equal(7, st.GenPeak.Length);
        Assert.Equal(1.0f, st.GenPeak[UpmixLimits.GenC], 3);

        // 0xFF means no active profile
        d[16] = 0xFF;
        var stNone = UpmixStatus.FromBytes(d);
        Assert.Null(stNone!.ActiveProfile);
    }

    [Fact]
    public void MigratedRoutesDeriveFromSingleFeedMatrixOutputs()
    {
        var matrix = new[]
        {
            new UpmixMigrationCrosspoint(0, 0, true, 0f, false),    // A -> out 0
            new UpmixMigrationCrosspoint(1, 1, true, 0f, false),    // B -> out 1
            new UpmixMigrationCrosspoint(2, 2, true, -3f, false),   // C -> out 2
            new UpmixMigrationCrosspoint(3, 4, true, -2f, true),    // SA -> out 4, inv
            new UpmixMigrationCrosspoint(0, 3, true, 0f, false),    // sub <- L+R: stays on matrix
            new UpmixMigrationCrosspoint(1, 3, true, 0f, false),
            new UpmixMigrationCrosspoint(4, 5, false, 0f, false),   // disabled crosspoint
            new UpmixMigrationCrosspoint(2, 6, true, -6f, false),   // C again, lower gain
        };

        var r = UpmixProfile.MigratedRoutes(matrix, outputs: 9);
        Assert.Equal(new UpmixRoute(0x0001, 0, false), r[UpmixLimits.GenA]);
        Assert.Equal((ushort)0x0002, r[UpmixLimits.GenB].OutMask);
        Assert.Equal(new UpmixRoute(0x0044, -6, false), r[UpmixLimits.GenC]); // -3 dB (q1=-6) wins over -6 dB
        Assert.Equal(new UpmixRoute(0x0010, -4, true), r[UpmixLimits.GenSA]);
        Assert.Equal((ushort)0, r[UpmixLimits.GenSB].OutMask);
        Assert.Equal(0, r.Aggregate(0, (acc, x) => acc | x.OutMask) & 0x08);
    }
}
