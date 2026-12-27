using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>Which channels each function takes, what survives a change of
/// function, and how a selection reads. After the macOS Console's
/// ControlSurfaceChannelsTests.</summary>
public class ControlSurfaceChannelsTests
{
    private static readonly CsChannelLayout Rp2350 = new(8, 8);
    private static readonly CsChannelLayout Rp2040 = new(2, 4);

    private static CsNounDesc Noun(CsTarget kind, int count) =>
        new() { Actions = 0x0FFF, TargetKind = kind, TargetCount = (byte)count };

    private static readonly CsNounDesc Input = Noun(CsTarget.InputCh, 8), Output = Noun(CsTarget.OutputCh, 8),
        Dsp = Noun(CsTarget.DspCh, 16), Band = Noun(CsTarget.DspBand, 16), Aux = Noun(CsTarget.Aux, 16),
        Plain = new() { Actions = 0x0FFF };

    private static string C(int i) => $"C{i}";

    // ── Options ──

    [Fact]
    public void ChoicesPerFunction()
    {
        Assert.Equal(Enumerable.Range(0, 8), Rp2350.Choices(Input, (int)CsNoun.Preamp, 0));
        Assert.Equal(Enumerable.Range(0, 8), Rp2350.Choices(Output, (int)CsNoun.OutputGain, 0));
        Assert.Equal(Enumerable.Range(0, 16), Rp2350.Choices(Dsp, (int)CsNoun.Level, 0));
        Assert.Empty(Rp2350.Choices(Plain, (int)CsNoun.MasterVolume, 0));
        Assert.Equal(Enumerable.Range(0, 4), Rp2040.Choices(Noun(CsTarget.OutputCh, 4), (int)CsNoun.OutputGain, 0));
        Assert.Equal(Enumerable.Range(0, 6), Rp2040.Choices(Noun(CsTarget.DspCh, 6), (int)CsNoun.Level, 0));
        // The descriptor's own count still limits the list.
        Assert.Equal(new[] { 0, 1, 2 }, Rp2350.Choices(Noun(CsTarget.OutputCh, 3), (int)CsNoun.OutputGain, 0));
    }

    /// <summary>An RP2350's outputs are DSP bits 8 to 15, an RP2040's 2 to 5.</summary>
    [Fact]
    public void ChoicesPerBand()
    {
        Assert.Equal(Enumerable.Range(0, 16), Rp2350.Choices(Band, (int)CsNoun.FilterFreq, 9));
        Assert.Equal(Enumerable.Range(8, 8), Rp2350.Choices(Band, (int)CsNoun.FilterFreq, 20));
        Assert.Equal(Enumerable.Range(8, 8), Rp2350.Choices(Band, (int)CsNoun.FilterBypass, 23));
        Assert.Empty(Rp2350.Choices(Band, (int)CsNoun.FilterQ, 20));
        Assert.Empty(Rp2350.Choices(Band, (int)CsNoun.FilterFreq, 12));
        Assert.Equal(new[] { 2, 3, 4, 5 }, Rp2040.Choices(Noun(CsTarget.DspBand, 6), (int)CsNoun.FilterFreq, 21));
    }

    [Fact]
    public void BandsAreValidOnEverySelectedChannel()
    {
        var peq = Enumerable.Range(0, 10).ToList();
        var all = peq.Concat(new[] { 20, 21, 22, 23 }).ToList();
        Assert.Equal(all, Rp2350.Bands(Band, (int)CsNoun.FilterFreq, 0x0300));
        Assert.Equal(peq, Rp2350.Bands(Band, (int)CsNoun.FilterFreq, 0x0301));
        Assert.Equal(peq, Rp2350.Bands(Band, (int)CsNoun.FilterQ, 0x0300));
        Assert.Equal(all, Rp2350.Bands(Band, (int)CsNoun.FilterFreq, 0));
        Assert.Empty(Rp2350.Bands(Output, (int)CsNoun.OutputGain, 1));
    }

    [Fact]
    public void Problems()
    {
        Assert.Null(Rp2350.Problem(0, Plain, (int)CsNoun.MasterVolume, 0));
        Assert.Null(Rp2350.Problem(0xFF, Output, (int)CsNoun.OutputGain, 0));
        Assert.Equal("Choose at least one channel", Rp2350.Problem(0, Output, (int)CsNoun.OutputGain, 0));
        Assert.NotNull(Rp2350.Problem(0x0100, Output, (int)CsNoun.OutputGain, 0));
        Assert.NotNull(Rp2350.Problem(0x0101, Band, (int)CsNoun.FilterFreq, 20));
        Assert.Null(Rp2350.Problem(0x10, Aux, (int)CsNoun.Aux, 0));
        Assert.Equal("Choose a single auxiliary output", Rp2350.Problem(0x11, Aux, (int)CsNoun.Aux, 0));
        Assert.Equal("Choose an auxiliary output", Rp2350.Problem(0, Aux, (int)CsNoun.Aux, 0));
    }

    // ── Changing the function ──

    [Fact]
    public void AFunctionChangeKeepsWhatFits()
    {
        static (ushort Targets, byte Band, List<int> Dropped) Change(int targets, CsNounDesc? old, CsNounDesc to, CsNoun noun) =>
            Rp2350.Retarget((ushort)targets, 0, old, to, (int)noun);

        // The same space, and output numbering against combined numbering both ways.
        Assert.Equal(0b1010, Change(0b1010, Output, Output, CsNoun.OutputMute).Targets);
        Assert.Equal(0x0300, Change(0b11, Output, Dsp, CsNoun.Level).Targets);
        Assert.Equal(0b11, Change(0b11, Input, Dsp, CsNoun.Level).Targets);
        var toOutput = Change(0x0303, Dsp, Output, CsNoun.OutputGain);
        Assert.Equal(0b11, toOutput.Targets);
        Assert.Equal(new[] { 0, 1 }, toOutput.Dropped);
        var toInput = Change(0x0303, Dsp, Input, CsNoun.Preamp);
        Assert.Equal(0b11, toInput.Targets);
        Assert.Equal(new[] { 8, 9 }, toInput.Dropped);
        // Input 1 is not output 1: nothing carries over, and nothing is guessed.
        var none = Change(0b1, Input, Output, CsNoun.OutputGain);
        Assert.Equal(0, none.Targets);
        Assert.Equal(new[] { 0 }, none.Dropped);
        // From a function with no channels, and on a new record, start on the first.
        Assert.Equal(1, Change(0, Plain, Output, CsNoun.OutputGain).Targets);
        Assert.Equal(1, Change(0, null, Output, CsNoun.OutputGain).Targets);
        Assert.Equal(0, Change(0b111, Output, Plain, CsNoun.MasterVolume).Targets);
        // An aux slot number is never a channel number.
        Assert.Equal(0, Change(0b100, Aux, Output, CsNoun.OutputGain).Targets);
        Assert.Equal(0b100, Change(0b100, Aux, Aux, CsNoun.AuxLevel).Targets);
    }

    [Fact]
    public void TheSmallerBoardsOutputsStartAtDspChannelTwo()
    {
        var six = Noun(CsTarget.DspCh, 6);
        Assert.Equal(0b10_0100, Rp2040.Retarget(0b1001, 0, Noun(CsTarget.OutputCh, 4), six, (int)CsNoun.Level).Targets);
        Assert.Equal(0b1001, Rp2040.Retarget(0b10_0100, 0, six, Noun(CsTarget.OutputCh, 4), (int)CsNoun.OutputGain).Targets);
    }

    [Fact]
    public void AFunctionChangeMovesABandThatNoLongerFits()
    {
        Assert.Equal(21, Rp2350.Retarget(0x0300, 21, Band, Band, (int)CsNoun.FilterBypass).Band);
        var moved = Rp2350.Retarget(0x0300, 21, Band, Band, (int)CsNoun.FilterQ);
        Assert.Equal(0x0300, moved.Targets);
        Assert.Equal(0, moved.Band);
        Assert.Empty(moved.Dropped);
    }

    // ── Linked channels ──

    /// <summary>Channels linked for what the function changes are one choice; the
    /// link counts DSP channels, an output function outputs.</summary>
    [Fact]
    public void LinkedChannelsAreOneChoice()
    {
        var layout = new CsChannelLayout(8, 8)
        {
            Links = new[] { new CsChannelLink(0x0600, "Mains", CsLinkSettings.Gain | CsLinkSettings.Eq, EqBands: 0b11) },
            LimiterGroups = new[] { 0, 0, 2, 2, 0, 0, 0, 1 },
        };
        var gain = Assert.Single(layout.Linked(Output, (int)CsNoun.OutputGain, 0));
        Assert.Equal((0b0110, "Mains"), (gain.Targets, gain.Name));
        Assert.Empty(layout.Linked(Output, (int)CsNoun.OutputMute, 0));
        Assert.Equal(0x0600, Assert.Single(layout.Linked(Band, (int)CsNoun.FilterGain, 1)).Targets);
        Assert.Empty(layout.Linked(Band, (int)CsNoun.FilterGain, 2));
        Assert.Empty(layout.Linked(Band, (int)CsNoun.FilterFreq, 20));
        // A limiter group of one links nothing.
        Assert.Equal(0b1100, Assert.Single(layout.Linked(Output, (int)CsNoun.LimiterThreshold, 0)).Targets);

        Assert.Equal(0b0111, layout.Moved(0b0011, Output, (int)CsNoun.OutputGain, 0));
        Assert.True(layout.IsOneLink(0b0110, Output, (int)CsNoun.OutputGain, 0));
        Assert.True(layout.IsOneLink(0b0010, Output, (int)CsNoun.OutputGain, 0));
        Assert.False(layout.IsOneLink(0b0111, Output, (int)CsNoun.OutputGain, 0));
        Assert.Equal("Mains", layout.Summary(0b0010, Output, (int)CsNoun.OutputGain, 0, C));
    }

    // ── Text ──

    [Fact]
    public void Summaries()
    {
        static string Of(int targets, CsNounDesc nd) => Rp2350.Summary((ushort)targets, nd, 0, 0, C);
        Assert.Equal("No Channels", Of(0, Output));
        Assert.Equal("C2", Of(0b100, Output));
        Assert.Equal("C0, C1, C2", Of(0b111, Output));
        Assert.Equal("4 Channels", Of(0b1111, Output));
        Assert.Equal("All Outputs", Of(0xFF, Output));
        Assert.Equal("All Inputs", Of(0xFF, Dsp));
        Assert.Equal("All Outputs", Of(0xFF00, Dsp));
        Assert.Equal("All Channels", Of(0xFFFF, Dsp));
    }

    /// <summary>A count stands in for a list too long to read, and the names stay
    /// available.</summary>
    [Fact]
    public void LongNamesCollapseToACount()
    {
        static string Long(int i) => $"Subwoofer Front {i}";
        Assert.Equal("Subwoofer Front 0", Rp2350.Summary(0b1, Output, 0, 0, Long));
        Assert.Equal("2 Channels", Rp2350.Summary(0b11, Output, 0, 0, Long));
        Assert.Equal("Subwoofer Front 0, Subwoofer Front 1", Rp2350.CollapsedNames(0b11, Output, 0, 0, Long));
        Assert.Null(Rp2350.CollapsedNames(0b1, Output, 0, 0, Long));
        Assert.Null(Rp2350.CollapsedNames(0xFF, Output, 0, 0, Long));
        Assert.Null(Rp2350.CollapsedNames(0, Output, 0, 0, Long));
    }

    [Fact]
    public void TheCrossoverNoteNeedsAnInputAndABandFunction()
    {
        Assert.True(Rp2350.InputsHideCrossover(0x0101, Band, (int)CsNoun.FilterFreq));
        Assert.False(Rp2350.InputsHideCrossover(0x0100, Band, (int)CsNoun.FilterFreq));
        Assert.False(Rp2350.InputsHideCrossover(0x0001, Band, (int)CsNoun.FilterQ));
        Assert.False(Rp2350.InputsHideCrossover(0x0001, Dsp, (int)CsNoun.Level));
    }

    /// <summary>An RP2040's six channels while the platform is still unknown, which
    /// makes the app assume eight inputs.</summary>
    [Fact]
    public void MoreInputsThanChannelsIsHarmless()
    {
        var six = Noun(CsTarget.DspBand, 6);
        Assert.Equal("C0, C1", Rp2350.Summary(0b11, six, (int)CsNoun.FilterFreq, 0, C));
        Assert.Empty(Rp2350.Choices(six, (int)CsNoun.FilterFreq, 20));
        Assert.Equal(new[] { 0, 1 }, Rp2350.Retarget(0b11, 0, six, Output, (int)CsNoun.OutputGain).Dropped);
    }

    [Fact]
    public void PageTitles()
    {
        Assert.Equal(116, CsPageLabel.Count);
        Assert.Equal("Gain", CsPageLabel.NounLabel((int)CsNoun.OutputGain));
        foreach (var n in new[] { CsNoun.BtNowPlaying, CsNoun.BtTrack, CsNoun.WifiStatus })
            Assert.False(CsPageLabel.DrawsTitle((int)n));
        Assert.True(CsPageLabel.DrawsTitle((int)CsNoun.OutputGain));
    }
}
