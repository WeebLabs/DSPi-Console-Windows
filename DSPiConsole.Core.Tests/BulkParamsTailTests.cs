using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// The V42 bulk image (firmware 1.1.7): the section offsets of commands.md
/// 19.3, the fields of each section, and the all-or-nothing version and length
/// check.
/// </summary>
public class BulkParamsTailTests
{
    internal static byte[] Image(byte version = BulkParamsParser.FormatVersion, int length = BulkParamsParser.PacketSize)
    {
        var b = new byte[length];
        b[0] = version;
        b[1] = 1;    // RP2350
        b[2] = 16;
        b[3] = 8;
        b[4] = 8;
        b[5] = 12;
        BitConverter.GetBytes((ushort)BulkParamsParser.PacketSize).CopyTo(b, 6);
        return b;
    }

    private static void Float(byte[] b, int offset, float value) => BitConverter.GetBytes(value).CopyTo(b, offset);

    [Fact]
    public void SectionOffsetsFollowTheFirmwareLayout()
    {
        // (offset, size) in order, as commands.md 19.3 lists them.
        var sections = new (int Offset, int Size)[]
        {
            (BulkParamsParser.OffsetHeader, 16), (BulkParamsParser.OffsetBypass, 4),
            (BulkParamsParser.OffsetLoudness, 12), (BulkParamsParser.OffsetCrossfeed, 16),
            (BulkParamsParser.OffsetCrosspoints, 512), (BulkParamsParser.OffsetOutputs, 96),
            (BulkParamsParser.OffsetDelays, 64), (BulkParamsParser.OffsetPreamp, 32),
            (BulkParamsParser.OffsetEq, 3072), (BulkParamsParser.OffsetCrossover, 512),
            (BulkParamsParser.OffsetChannelNames, 512), (BulkParamsParser.OffsetLeveller, 20),
            (BulkParamsParser.OffsetPsybass, 24), (BulkParamsParser.OffsetSubharm, BulkParamsParser.SubharmSize),
            (BulkParamsParser.OffsetTube, BulkParamsParser.TubeSize), (BulkParamsParser.OffsetSpatial, BulkParamsParser.SpatialSize),
            (BulkParamsParser.OffsetUpmix, BulkParamsParser.UpmixConfigSize), (BulkParamsParser.OffsetUpmix2, BulkParamsParser.Upmix2Size),
            (BulkParamsParser.OffsetLinks, BulkParamsParser.LinksSize), (BulkParamsParser.OffsetTone, BulkParamsParser.ToneSize),
            (BulkParamsParser.OffsetPreset, 4), (BulkParamsParser.OffsetWiring, BulkParamsParser.WiringSize),
            (BulkParamsParser.OffsetInputSource, 4), (BulkParamsParser.OffsetMasterVol, 16),
            (BulkParamsParser.OffsetUserVolume, 16), (BulkParamsParser.OffsetLgSoundSync, 16),
            (BulkParamsParser.OffsetDacHwMute, 16), (BulkParamsParser.OffsetLimiter, BulkParamsParser.LimiterSize),
            (BulkParamsParser.OffsetDecode, BulkParamsParser.DecodeSize),
        };
        int at = 0;
        foreach (var (offset, size) in sections)
        {
            Assert.Equal(at, offset);
            at += size;
        }
        Assert.Equal(5692, at);
        Assert.Equal(BulkParamsParser.PacketSize, at);
        Assert.Equal(BulkParamsParser.PacketSize, Usb.Transport.BulkRead.BlobLength);
    }

    [Fact]
    public void OnlyAWholeV42ImageIsRead()
    {
        Assert.NotNull(BulkParamsParser.Parse(Image()));
        Assert.Null(BulkParamsParser.Parse(Image(32, 6136)));   // 1.1.6
        Assert.Null(BulkParamsParser.Parse(Image(38, 5920)));   // 1.1.7 beta 3
        Assert.Null(BulkParamsParser.Parse(Image(41)));
        Assert.Null(BulkParamsParser.Parse(Image(length: BulkParamsParser.PacketSize - 1)));
    }

    [Fact]
    public void TheHeaderGivesSixteenChannels()
    {
        var p = BulkParamsParser.Parse(Image())!;
        Assert.Equal(42, p.FormatVersion);
        Assert.Equal(16, p.NumChannels);
        Assert.Equal(8, p.NumOutputChannels);
        Assert.Equal(8, p.NumInputChannels);
        Assert.Equal(16, p.Delays.Length);
        Assert.Equal(16, p.ChannelNames.Length);
        Assert.Equal(8, p.Outputs.Length);
        Assert.Equal(8, p.Crosspoints.GetLength(1));
    }

    [Fact]
    public void TheWiringCarriesPwmRightPinsAndLevels()
    {
        var b = Image();
        const int o = BulkParamsParser.OffsetWiring;
        byte[] pins = { 6, 7, 8, 9 }, right = { 0, 0, 20, 0 };
        pins.CopyTo(b, o + BulkParamsParser.Wiring.OutputPins);
        right.CopyTo(b, o + BulkParamsParser.Wiring.OutputPinsR);
        new byte[] { 0, 1, 2, 7 }.CopyTo(b, o + BulkParamsParser.Wiring.PwmLevels);
        var p = BulkParamsParser.Parse(b)!;
        Assert.Equal(4, p.NumPinOutputs);
        Assert.Equal(pins, p.Pins);
        Assert.Equal(right, p.PinsR);
        Assert.Equal(new byte[] { 0, 1, 2, 2 }, p.PwmLevels);   // above 2 applies High
    }

    [Theory]
    [InlineData(0x00, 4, false)]   // every slot
    [InlineData(0x02, 2, false)]
    [InlineData(0x83, 3, true)]
    [InlineData(0x07, 4, false)]   // more than the board has
    public void TheOutputBlockCarriesTheSlotCountAndTheMainSwitch(byte block, int slots, bool off)
    {
        var b = Image();
        b[BulkParamsParser.OffsetWiring + BulkParamsParser.Wiring.OutputBlock] = block;
        var p = BulkParamsParser.Parse(b)!;
        Assert.Equal((slots, off), (p.OutputSlotCount, p.OutputsSwitchedOff));
    }

    [Fact]
    public void TheWiringCarriesTheSpdifCountAndBlockSwitches()
    {
        var b = Image();
        const int o = BulkParamsParser.OffsetWiring;
        b[o + BulkParamsParser.Wiring.SpdifRxPinExt] = 3;
        b[o + BulkParamsParser.Wiring.SpdifRxPinExt + 1] = 4;
        b[o + BulkParamsParser.Wiring.SpdifRxPin4] = 5;
        b[o + BulkParamsParser.Wiring.InputBlocks] = 0x04 | 2;   // S/PDIF on, three blocks
        b[o + BulkParamsParser.Wiring.I2sClockMode] = 1;
        b[o + BulkParamsParser.Wiring.AdatInputPin] = 0xFF;
        b[o + BulkParamsParser.Wiring.AdatInputEnabled] = 1;
        b[o + BulkParamsParser.Wiring.AdatInputClockMode] = 1;
        var p = BulkParamsParser.Parse(b)!;
        Assert.Equal(new byte[] { 3, 4, 5 }, p.SpdifRxPinExt);
        Assert.Equal(3, p.SpdifRxCount);
        Assert.Equal(0b011, p.SpdifRxEnabledExt);    // inputs 2 and 3
        Assert.Equal(1, p.I2sClockMode);
        Assert.Equal(0xFF, p.AdatInputPin);
        Assert.Equal(0x05, p.InputEnableMask);
        Assert.True(p.AdatInputEnabled);
        Assert.Equal(1, p.AdatInputClockMode);
    }

    /// <summary>The crossover section is by output; the parser keeps it by wire channel.</summary>
    [Fact]
    public void CrossoverBandsBelongToTheOutputs()
    {
        var b = Image();
        Float(b, BulkParamsParser.OffsetCrossover + (3 * 4 + 1) * 16 + 4, 2500f);
        var p = BulkParamsParser.Parse(b)!;
        Assert.Equal(2500f, p.Xover[8 + 3, 1].Frequency);
        Assert.Equal(0f, p.Xover[3, 1].Gain);
        Assert.NotEqual(2500f, p.Xover[3, 1].Frequency);
    }

    [Theory]
    [InlineData(1, 0b000)]
    [InlineData(2, 0b001)]
    [InlineData(4, 0b111)]
    public void TheSpdifCountReadsAsTheOldEnableMask(int count, int mask) =>
        Assert.Equal(mask, BulkParamsParser.SpdifExtMaskFromCount(count));

    [Fact]
    public void TheProcessorSectionsAreRead()
    {
        var b = Image();
        int s = BulkParamsParser.OffsetSubharm;
        b[s] = 1;
        BitConverter.GetBytes((ushort)0x0101).CopyTo(b, s + 2);
        Float(b, s + 4, -3f);
        Float(b, s + 8, 2.5f);
        Float(b, s + 12, 4f);
        Float(b, s + 16, -30f);
        Float(b, s + 20, 60f);
        Float(b, s + 24, 200f);
        Float(b, s + 28, -12f);
        b[s + 32] = 2;
        b[s + 33] = 1;

        int t = BulkParamsParser.OffsetTube;
        b[t] = 1;
        b[t + 1] = 12;
        b[t + 2] = 3;
        b[t + 3] = 1;
        BitConverter.GetBytes((ushort)0x0003).CopyTo(b, t + 4);
        Float(b, t + 8, 6f);
        Float(b, t + 40, -2f);

        int l = BulkParamsParser.OffsetLimiter;
        b[l + 12 * 2] = 1;
        b[l + 12 * 2 + 1] = 3;
        Float(b, l + 12 * 2 + 4, -6f);
        Float(b, l + 12 * 2 + 8, 250f);
        b[l + 12 * 3 + 1] = 9;    // out of range: reads as unlinked
        b[l + 12 * 7] = 1;        // the eighth output

        b[BulkParamsParser.OffsetUpmix2] = 0xAB;
        b[BulkParamsParser.OffsetSpatial + 31] = 0xCD;
        b[BulkParamsParser.OffsetDecode] = 1;
        b[BulkParamsParser.OffsetDecode + 1] = 2;
        b[BulkParamsParser.OffsetDecode + 2] = 1;
        b[BulkParamsParser.OffsetLinks + 287] = 0x3C;
        b[BulkParamsParser.OffsetTone + 1] = 2;
        b[BulkParamsParser.OffsetPreset] = 0x05;

        var p = BulkParamsParser.Parse(b)!;

        Assert.True(p.SubharmEnabled);
        Assert.Equal(0x0101, p.SubharmOutputMask);
        Assert.Equal(-3f, p.SubharmLowDb);
        Assert.Equal(-30f, p.SubharmTopDb);
        Assert.Equal(-12f, p.SubharmCeilingDb);
        Assert.Equal(SubharmSelectMode.Sustained, p.SubharmSelectMode);
        Assert.True(p.SubharmLinkPairs);

        Assert.True(p.TubeEnabled);
        Assert.Equal(12, p.TubeType);
        Assert.Equal(3, p.TubeRectifier);
        Assert.Equal(0x0003, p.TubeOutputMask);
        Assert.Equal(6f, p.TubeDriveDb);
        Assert.Equal(-2f, p.TubeTrimDb);

        Assert.Equal(8, p.Limiter.Length);
        Assert.Equal(new LimiterOutputSettings { Enabled = true, LinkGroup = 3, ThresholdDb = -6f, ReleaseMs = 250f }, p.Limiter[2]);
        Assert.Equal(0, p.Limiter[3].LinkGroup);
        Assert.True(p.Limiter[7].Enabled);

        Assert.Equal(BulkParamsParser.Upmix2Size, p.Upmix2.Length);
        Assert.Equal(0xAB, p.Upmix2[0]);
        Assert.Equal(0xCD, p.Spatial[31]);
        Assert.Equal((1, 2, 1), (p.DecodeEnabled, p.DecodeDrcMode, p.DecodeDialnormMode));
        Assert.Equal(0x3C, p.Links[^1]);
        Assert.Equal(2, p.ToneMode);
        Assert.Equal(0x05, p.PresetRecall);
    }
}

/// <summary>The firmware's limiter link-group ganging, as the app mirrors it.</summary>
public class LimiterGangTests
{
    private static List<LimiterOutputSettings> Outputs(int n = 4) =>
        Enumerable.Range(0, n).Select(i => new LimiterOutputSettings { ThresholdDb = -1 - i }).ToList();

    [Fact]
    public void JoiningAGroupAdoptsItsSettingsAndTheFirstKeepsItsOwn()
    {
        var outs = Outputs();
        LimiterGang.SetGroup(1, 2, outs, 4);
        Assert.Equal(-2f, outs[1].ThresholdDb);
        LimiterGang.SetGroup(3, 2, outs, 4);
        Assert.Equal(-2f, outs[3].ThresholdDb);
        Assert.Equal(2, outs[3].LinkGroup);
        LimiterGang.SetGroup(3, 0, outs, 4);
        Assert.Equal(-2f, outs[3].ThresholdDb);
    }

    [Fact]
    public void AnEditReachesTheWholeGroupOnly()
    {
        var outs = Outputs();
        LimiterGang.SetGroup(0, 1, outs, 4);
        LimiterGang.SetGroup(2, 1, outs, 4);
        LimiterGang.Edit(2, outs, 4, o => o with { ReleaseMs = 500 });
        Assert.Equal(500f, outs[0].ReleaseMs);
        Assert.Equal(500f, outs[2].ReleaseMs);
        Assert.Equal(LimiterLimits.DefaultReleaseMs, outs[1].ReleaseMs);
    }

    [Fact]
    public void GangAllCopiesTheLowestMember()
    {
        var outs = Outputs();
        outs[1] = outs[1] with { LinkGroup = 4 };
        outs[3] = outs[3] with { LinkGroup = 4, Enabled = true };
        LimiterGang.GangAll(outs, 4);
        Assert.Equal(-2f, outs[3].ThresholdDb);
        Assert.False(outs[3].Enabled);
        Assert.Equal(-3f, outs[2].ThresholdDb);
    }

    [Fact]
    public void OnlyThePlatformsOutputsTakePart()
    {
        var outs = Outputs();
        outs[3] = outs[3] with { LinkGroup = 1 };
        LimiterGang.SetGroup(0, 1, outs, count: 3);
        Assert.Equal(-1f, outs[0].ThresholdDb);
    }
}

/// <summary>Control-surface nouns through caps v20: every noun the firmware
/// defines has a name and a family in the function menu.</summary>
public class ControlSurfaceNounTests
{
    [Fact]
    public void EveryNounThroughCapsV20IsNamed()
    {
        for (int n = 0; n <= (int)CsNoun.LimiterGr; n++)
        {
            Assert.DoesNotContain("Noun ", CsNounInfo.Name(n));
            Assert.NotNull(CsNounInfo.CategoryOf(n));
        }
        Assert.Equal("Subharm 56-80 Hz Level", CsNounInfo.Name(CsNoun.SubharmTop));
        Assert.Equal("Limiter Gain Reduction", CsNounInfo.Name(CsNoun.LimiterGr));
    }

    [Fact]
    public void AuxOutputsCarryTheirExtrasAndAreMenuFamilies()
    {
        var b = new CsBinding { Type = CsType.AuxPwm, Gpio0 = 14, Value = 12800, Extras = (byte)(CsAuxExtras.BootOn | CsAuxExtras.Linear) };
        var wire = b.ToBytes();
        Assert.Equal(0x05, wire[11]);
        var back = CsBinding.FromBytes(wire)!;
        Assert.True(back.IsAux);
        Assert.Equal(b.Extras, back.Extras);
        Assert.True(back.WireEquals(b));

        var header = new byte[51];
        header[0] = 28; header[1] = 16; header[2] = 11; header[3] = 79;
        Assert.True(CsCapsHeader.FromBytes(header)!.HasAux);
        header[2] = 9;
        Assert.False(CsCapsHeader.FromBytes(header)!.HasAux);

        var aux = CsNounInfo.CategoryOf((int)CsNoun.AuxLevel)!;
        Assert.Equal("Auxiliary Outputs", aux.Title);
        Assert.Equal("Enable/Disable", CsNounInfo.MenuLabel((int)CsNoun.Aux, CsType.Button, aux));
        Assert.Equal("Enabled", CsNounInfo.MenuLabel((int)CsNoun.Aux, CsType.Led, aux));
        Assert.Equal("Level", CsNounInfo.MenuLabel((int)CsNoun.AuxLevel, CsType.Pot, aux));
        Assert.Equal("Clear Clipping", CsNounInfo.Name((int)CsNoun.Clip, CsType.Button));
        Assert.Equal("Clipping", CsNounInfo.Name((int)CsNoun.Clip, CsType.Led));
    }

    [Fact]
    public void NewEnumNounsHaveValueLabels()
    {
        Assert.Equal("Percussive", CsNounInfo.EnumLabel((int)CsNoun.SubharmSelect, 1));
        Assert.Equal("Custom", CsNounInfo.EnumLabel((int)CsNoun.TubeType, 0));
        Assert.Equal("EL34", CsNounInfo.EnumLabel((int)CsNoun.TubeType, 12));
        Assert.Equal("Group 3", CsNounInfo.EnumLabel((int)CsNoun.LimiterLink, 3));
    }

    [Fact]
    public void LogMillisecondsArePlainIntegersSteppedInOctaves()
    {
        Assert.Equal(250, CsWire.EncodeValue(250, CsUnit.MsLog));
        Assert.True(CsWire.UnitStepsInOctaves(CsUnit.MsLog));
        Assert.Equal(1.0 / 12.0, CsWire.DefaultStep(CsUnit.MsLog));
        Assert.Equal("ms", CsWire.UnitSymbol(CsUnit.MsLog));
    }
}
