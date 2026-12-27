using DSPiConsole.Core.Models;
using S = DSPiConsole.Core.Models.CsLinkSettings;

namespace DSPiConsole.Core.Tests;

/// <summary>Channel links: the record, the one-link rule and what a write to a linked
/// channel does. After the Mac's ChannelLinksTests, whose rules mirror the firmware's.</summary>
public class ChannelLinksTests
{
    private static ushort Mask(params int[] c) => CsChannelLayout.Mask(c);

    private static ChannelLink Link(int[] channels, S settings, S keep = 0, ushort bands = ChannelLink.AllBands, string name = "") => new()
    {
        Channels = Mask(channels), Settings = settings, Keep = keep,
        EqBands = (settings & S.Eq) != 0 ? bands : (ushort)0, Name = name,
    };

    private static ChannelLinkTable Table(params ChannelLink[] links) => new(links);

    [Fact]
    public void WireRoundTrip()
    {
        var l = Link([8, 9], S.Eq | S.Gain | S.Mute, S.Gain, 0x0005, "Woofers");
        var wire = l.Encode();
        Assert.Equal([0x00, 0x03, 0x0D, 0x04, 0x05, 0x00, 0, 0], wire.Take(8));
        Assert.Equal(ChannelLink.Size, wire.Length);
        Assert.Equal(l, ChannelLink.Decode(wire));
        Assert.Null(ChannelLink.Decode(new byte[23]));
        var raw = new byte[ChannelLinkTable.Count * ChannelLink.Size];
        wire.CopyTo(raw, 3 * ChannelLink.Size);
        Assert.Equal(ChannelLinkTable.Empty.With(3, l), ChannelLinkTable.Decode(raw));
    }

    [Fact]
    public void ButtonLabelIsTheLinksNameOrHowManyChannelsAreLinked()
    {
        var plain = Table(Link([0, 1], S.Gain), Link([8, 9, 10], S.Mute, name: "Woofers"), Link([12, 13], S.Gain, name: "  "));
        Assert.Equal("Link", plain.ButtonLabel(3));
        Assert.Equal("Linked (2ch)", plain.ButtonLabel(1));
        Assert.Equal("Woofers", plain.ButtonLabel(9));
        Assert.Equal("Linked (2ch)", plain.ButtonLabel(12));
        // In two links, no one name says it all; a shared partner counts once.
        var two = Table(Link([8, 9], S.Gain, name: "Pair"), Link([8, 9, 10], S.Mute, name: "Trio"));
        Assert.Equal("Linked (3ch)", two.ButtonLabel(8));
        Assert.Equal("Trio", two.ButtonLabel(10));
    }

    [Fact]
    public void ButtonLabelNeverPassesTwelveCharacters()
    {
        string Named(string name) => Table(Link([0, 1], S.Gain, name: name)).ButtonLabel(0);
        Assert.Equal("Living Rooms", Named("Living Rooms"));
        // Longer names come from the Mac app or an earlier version.
        Assert.Equal("Main speake…", Named("Main speakers 1"));
        Assert.Equal("Living Room…", Named("Living Room L+R"));
        Assert.Equal("Linked 16ch", Table(new ChannelLink { Channels = 0xFFFF, Settings = S.Gain }).ButtonLabel(0));
        Assert.Equal(12, Table(Link([0, 1, 2, 3, 4, 5, 6, 7, 8], S.Gain)).ButtonLabel(0).Length);
    }

    [Fact]
    public void NameIsCutToFitWithItsTerminator()
    {
        var wire = Link([0, 1], S.Gain, name: "Überlange Bezeichnung").Encode();
        Assert.Equal(ChannelLink.Size, wire.Length);
        Assert.Equal(0, wire[^1]);
        Assert.Equal("Überlange Beze", ChannelLink.Decode(wire)!.Name);
        Assert.Equal("aaaaaaaaaaaaa", ChannelLink.CutName("aaaaaaaaaaaaa😀"));
    }

    [Fact]
    public void TheTwoHiddenBandsFollowTheShownOnes()
    {
        var l = Link([0, 1], S.Eq).WithBand(3, false);
        Assert.Equal(0x03F7, l.EqBands);
        l = l.WithBand(3, true);
        Assert.Equal(ChannelLink.AllBands, l.EqBands);
        for (int b = 0; b < 10; b++) l = l.WithBand(b, false);
        Assert.Equal((S)0, l.Settings & S.Eq);
    }

    [Fact]
    public void TidyDropsWhatCannotBeStored()
    {
        var l = Link([0, 1], S.Mute, S.Gain | S.Delay).Tidy();
        Assert.Equal((S)0, l.Keep);
        Assert.Equal(ChannelLink.None, (l with { Channels = 1 }).Tidy());
    }

    [Fact]
    public void PlacingMovesSettingsOffTheOtherLink()
    {
        var t = Table(Link([8, 9], S.Eq | S.Gain, S.Gain, name: "Woofers"));
        var all = Link([8, 9, 10, 11], S.Gain, S.Gain);
        Assert.Equal(S.Gain, t.Conflicts(all, 1).Settings);
        var next = t.Placing(all, 1);
        Assert.Equal(S.Eq, next[0].Settings);
        Assert.Equal((S)0, next[0].Keep);
        Assert.Equal(all, next[1]);
        Assert.Empty(next.Conflicts(next[0], 0).Links);
    }

    [Fact]
    public void BandsClashOneByOne()
    {
        var t = Table(Link([0, 1], S.Eq, bands: 0x003));
        Assert.Empty(t.Conflicts(Link([1, 2], S.Eq, bands: 0x00C), 1).Links);
        Assert.Equal(S.Eq, t.Conflicts(Link([1, 2], S.Eq, bands: 0x006), 1).Settings);
        Assert.Equal(0x001, t.Placing(Link([1, 2], S.Eq, bands: 0x006), 1)[0].EqBands);
        Assert.Equal(0b11, t.Members(0, S.Eq, 1));
        Assert.Equal(0b01, t.Members(0, S.Eq, 2));
    }

    [Fact]
    public void StartingSettingsAvoidWhatIsTaken()
    {
        Assert.Equal(Link([0, 1], S.Eq | S.Gain, S.Gain), ChannelLinkTable.Empty.Starting(0b11, true));
        var l = Table(Link([8, 9], S.Gain, S.Gain)).Starting(Mask(9, 10), false);
        Assert.Equal(S.Eq | S.Crossover | S.Mute, l.Settings);
        Assert.Equal((S)0, l.Keep);
    }

    /// <summary>The device refuses a record that claims a setting another link still
    /// holds, so replay the writes against that rule.</summary>
    [Fact]
    public void WriteOrderNeverClashes()
    {
        var a = Link([0, 1], S.Eq | S.Gain, S.Gain);
        var b = Link([2, 3], S.Eq | S.Gain, S.Gain);
        ChannelLinkTable[] tables =
        [
            ChannelLinkTable.Empty, Table(a, b), Table(b, a),
            Table(Link([0, 1], S.Eq), Link([0, 1, 2, 3], S.Gain)),
            Table(Link([0, 1, 2, 3], S.Gain), Link([0, 1], S.Eq), Link([2, 3], S.Eq)),
            Table(Link([0, 1], S.Eq, bands: 0x00F), Link([0, 1], S.Eq, bands: 0x0F0)),
            Table(Link([0, 1], S.Eq, bands: 0x0F0), Link([0, 1], S.Eq, bands: 0x00F)),
        ];
        foreach (var from in tables)
            foreach (var to in tables)
            {
                var device = from;
                foreach (var (i, l) in ChannelLinkTable.Writes(from, to))
                {
                    Assert.True(!l.IsActive || device.Conflicts(l, i).Links.Count == 0);
                    device = device.With(i, l);
                }
                Assert.Equal(to, device);

                // Sent whole, it lands whatever the device held.
                device = from;
                foreach (var (i, l) in ChannelLinkTable.AllWrites(to))
                {
                    Assert.True(!l.IsActive || device.Conflicts(l, i).Links.Count == 0);
                    device = device.With(i, l);
                }
                Assert.Equal(to, device);
            }
        // A rename does not clear the link first.
        Assert.Single(ChannelLinkTable.Writes(Table(a), Table(a with { Name = "Mains" })));
    }

    [Fact]
    public void KeepingDifferencesStopsAtTheFirstLimit()
    {
        var t = Table(Link([8, 9], S.Gain, S.Gain));
        var now = new Dictionary<int, float> { [8] = 0, [9] = 9 };
        Assert.Equal(new() { [8] = 2, [9] = 11 }, t.Resolve(8, S.Gain, 2, -60, 12, c => now[c]));
        Assert.Equal(new() { [8] = 3, [9] = 12 }, t.Resolve(8, S.Gain, 6, -60, 12, c => now[c]));
        Assert.Equal(new() { [8] = 6, [9] = 6 }, Table(Link([8, 9], S.Gain)).Resolve(8, S.Gain, 6, -60, 12, c => now[c]));
        Assert.Equal(new() { [3] = 6 }, t.Resolve(3, S.Gain, 6, -60, 12, _ => 0));
    }

    [Fact]
    public void AMemberBeyondTheLimitDoesNotJump()
    {
        var t = Table(Link([8, 9], S.Gain, S.Gain));
        var now = new Dictionary<int, float> { [8] = 0, [9] = 20 };
        Assert.Equal(new() { [8] = 0, [9] = 20 }, t.Resolve(8, S.Gain, 3, -60, 12, c => now[c]));
        Assert.Equal(new() { [8] = -3, [9] = 17 }, t.Resolve(8, S.Gain, -3, -60, 12, c => now[c]));
    }

    [Fact]
    public void AdoptingStoredPairs()
    {
        var device = Table(Link([0, 1], S.Eq | S.Gain, S.Gain));
        var all = device.Adopting(0b0011, 8, _ => true);
        Assert.Equal([0b0011, 0b1100], all.Active.Select(i => (int)all[i].Channels));
        Assert.Empty(device.Adopting(0, 8, _ => true).Active);
        Assert.Equal(device, device.Adopting(0b0011, 8, _ => false));   // a pair whose EQ differs stays unlinked
        var named = device.With(0, device[0] with { Name = "Mains" });
        Assert.Equal(named, named.Adopting(0, 8, _ => true));           // a link the user named is theirs
        Assert.Single(ChannelLinkTable.Empty.Adopting(0xFF, 2, _ => true).Active);
    }

    [Fact]
    public void SettingLists()
    {
        Assert.Equal("EQ, crossover and gain", ChannelLink.SettingList(S.Eq | S.Crossover | S.Gain, false));
        Assert.Equal("preamp", ChannelLink.SettingList(S.Gain, true));
    }
}
