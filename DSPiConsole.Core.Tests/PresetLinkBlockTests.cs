using System.Text.Json;
using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class PresetLinkBlockTests
{
    private const int Inputs = 8, Outputs = 8;
    private static readonly bool[] NoPairs = new bool[4];

    private static ChannelLink Link(CsLinkSettings settings, params int[] channels) => new()
    {
        Channels = channels.Aggregate((ushort)0, (m, c) => (ushort)(m | CsChannelLayout.Bit(c))),
        Settings = settings,
        EqBands = settings.HasFlag(CsLinkSettings.Eq) ? ChannelLink.AllBands : (ushort)0,
    };

    [Fact]
    public void ALinkSurvivesTheFile()
    {
        var link = Link(ChannelLink.OutputSettings, 8, 9) with { Keep = CsLinkSettings.Delay, Name = "Front", EqBands = 0b101 };
        string json = JsonSerializer.Serialize(PresetLinkBlock.From(link, Inputs));
        Assert.Equal(link, JsonSerializer.Deserialize<PresetLinkBlock>(json)!.ToLink(Inputs, Outputs));
    }

    [Fact]
    public void OutputsKeepTheirPlaceOnADeviceWithOtherInputs()
    {
        var block = PresetLinkBlock.From(Link(CsLinkSettings.Gain, 8, 11), Inputs);
        Assert.Equal([0, 3], block.Outputs);
        Assert.Equal([2, 5], block.ToLink(inputCount: 2, outputCount: 4).List);
    }

    [Fact]
    public void ALinkLeftWithOneChannelIsDropped()
    {
        var block = PresetLinkBlock.From(Link(CsLinkSettings.Gain, 8, 15), Inputs);
        Assert.False(block.ToLink(2, 4).IsActive);
        Assert.Empty(PresetLinkBlock.Table([block], NoPairs, 2, 4, null).Active);
    }

    [Fact]
    public void AnInputLinkCarriesOnlyWhatInputsShare()
    {
        var block = new PresetLinkBlock { Inputs = [0, 1], Mute = true, Delay = true, Gain = true, KeepDelayDifferences = true };
        var link = block.ToLink(Inputs, Outputs);
        Assert.Equal(CsLinkSettings.Gain, link.Settings);
        Assert.Equal((CsLinkSettings)0, link.Keep);
    }

    [Fact]
    public void OfTwoLinksThatClashTheFirstWins()
    {
        var table = PresetLinkBlock.Table(
            [new() { Outputs = [0, 1], Gain = true }, new() { Outputs = [1, 2], Gain = true, Mute = true }], NoPairs, Inputs, Outputs, null);
        Assert.Equal([8, 9], table[Assert.Single(table.Active)].List);
    }

    [Fact]
    public void AnOlderFilesPairsBecomeLinksBesideTheOutputLinksAlreadyThere()
    {
        var current = ChannelLinkTable.Empty.With(0, Link(CsLinkSettings.Eq, 2, 3)).With(1, Link(CsLinkSettings.Gain, 8, 9));
        var table = PresetLinkBlock.Table(null, [true, false, false, false], Inputs, Outputs, current);
        Assert.Equal(new[] { "0,1", "8,9" }, table.Active.Select(i => string.Join(",", table[i].List)).Order());
    }

    [Fact]
    public void ARestoredOlderFileKeepsNoLinkOfTheDevices()
    {
        var table = PresetLinkBlock.Table(null, [true, false, false, false], Inputs, Outputs, null);
        Assert.Equal([0, 1], table[Assert.Single(table.Active)].List);
    }

    [Fact]
    public void ADamagedFileIsRead()
    {
        var block = new PresetLinkBlock { Name = null!, Inputs = null!, Outputs = [-1, 0, 99, 1], EqBands = [-3, 40, 2], Eq = true };
        var link = block.ToLink(Inputs, Outputs);
        Assert.Equal([8, 9], link.List);
        Assert.Equal(1 << 2, link.EqBands);
    }
}
