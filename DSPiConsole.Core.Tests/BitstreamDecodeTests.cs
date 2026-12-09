using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class BitstreamDecodeTests
{
    [Fact]
    public void ConfigRoundTripsAndClamps()
    {
        var c = new DecodeConfig(false, BitstreamDecode.DrcHalf, BitstreamDecode.DialnormIgnore);
        Assert.Equal(new byte[] { 0, 2, 0, 0 }, c.ToBytes());
        Assert.Equal(c, DecodeConfig.FromBytes(c.ToBytes()));
        Assert.Equal(new byte[] { 1, 2, 1, 0 }, new DecodeConfig(true, 9, 9).ToBytes());
        // Out-of-range reply fields read as the defaults.
        Assert.Equal(DecodeConfig.Defaults with { Enabled = true }, DecodeConfig.FromBytes(new byte[] { 1, 7, 7, 0 }));
        Assert.Null(DecodeConfig.FromBytes(new byte[] { 1, 1, 1 }));
    }

    [Fact]
    public void BulkIsPlusOneWithAbsentAsDefault()
    {
        Assert.Equal(DecodeConfig.Defaults, DecodeConfig.FromBulk(0, 0, 0));
        Assert.Equal(new DecodeConfig(false, BitstreamDecode.DrcOff, BitstreamDecode.DialnormIgnore), DecodeConfig.FromBulk(1, 1, 1));
        Assert.Equal(new DecodeConfig(true, BitstreamDecode.DrcHalf, BitstreamDecode.DialnormApply), DecodeConfig.FromBulk(2, 3, 2));
        Assert.Equal(DecodeConfig.Defaults, DecodeConfig.FromBulk(5, 9, 9));
    }

    [Fact]
    public void NotifiedFieldsApply()
    {
        var c = DecodeConfig.Defaults;
        Assert.False(c.WithNotified(0, 1)!.Value.Enabled);
        Assert.Equal(BitstreamDecode.DrcHalf, c.WithNotified(1, 3)!.Value.DrcMode);
        Assert.Equal(BitstreamDecode.DialnormIgnore, c.WithNotified(2, 1)!.Value.DialnormMode);
        Assert.Null(c.WithNotified(0, 0));
        Assert.Null(c.WithNotified(1, 4));
    }

    [Fact]
    public void StatusParsesAndDescribes()
    {
        var d = new byte[] { 1, 1, 0, 0x04, 0x00, 0x18, 0x00, 0x06, 0x10, 0x27, 0, 0, 23, 27, 0x17, 3 };
        var s = SpdifBitstreamStatus.FromBytes(d)!;
        Assert.True(s.IsDecoding);
        Assert.Equal((ushort)0x1800, s.BurstLength);
        Assert.Equal((ushort)0x0600, s.BurstPeriod);
        Assert.Equal(10000u, s.BurstCount);
        Assert.Equal("5.1", s.Layout);
        Assert.Equal("AC-3 5.1", s.Badge);
        Assert.Equal(4, s.DialnormDb);
        Assert.Equal("2.1", (s with { AcmodFlags = 0x12 }).Layout);
        Assert.Equal("3/1 + LFE", (s with { AcmodFlags = 0x15 }).Layout);
        Assert.Null(SpdifBitstreamStatus.FromBytes(new byte[15]));
    }

    [Fact]
    public void MuteReasonsAndEventApply()
    {
        var dts = SpdifBitstreamStatus.Idle.Apply(BitstreamDecode.FormatDts, 11, true, 0);
        Assert.Equal("DTS (muted)", dts.Badge);
        Assert.Contains("needs an RP2350", dts.MuteReason(true, false));
        Assert.Contains("switched off", dts.MuteReason(false, true));
        Assert.Contains("does not decode", (dts with { DataType = 12 }).MuteReason(true, true));
        Assert.Null(SpdifBitstreamStatus.Idle.MuteReason(true, true));
        var back = (dts with { Dialnorm = 9, LateBlocks = 2 }).Apply(BitstreamDecode.FormatPcm, 0xFF, false, 0);
        Assert.Equal(0, back.Dialnorm);
        Assert.False(back.IsBitstream);
    }
}
