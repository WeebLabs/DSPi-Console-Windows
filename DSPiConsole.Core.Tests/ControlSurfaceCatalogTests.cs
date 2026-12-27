using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

/// <summary>The noun catalogue against descriptors read from a caps v24 radio
/// build (the macOS Console's fixture: RP2040 Pico W bench unit, firmware
/// e8a1eae); v1.1.7 appended to the table and renumbered nothing.</summary>
public class ControlSurfaceCatalogTests
{
    private const string CapsHex = "18100b5e00000000bc02010040000100010001010200020000050100000d0100bc02010000000200000001000000010010080808";

    private static readonly string[] NounHex =
    {
        "00002f0c00c4000001000000", "00002f0c0081000001000000", "010070030000000000000000", "010070030000000000000000",
        "010070030000000000000000", "010070030000000000000000", "020a2e010000000000000001", "02072e010000000000000001",
        "010080010000000000000000", "010070030000000000000000", "010070030000000000000000", "02042e010000000000000000",
        "010070030000000000000000", "00002f0c0000006404000000", "02032e010000000000000000", "010070030000000000000000",
        "00002f0c00e8001801010200", "00002f0c00c4000c01020400", "010070030000000000020400", "010070030000000000020400",
        "00002f0c1400204e02040601", "00002f0c00e8001801040601", "00002f0c1a00000a03040601", "020b2e010000000000040601",
        "010070030000000000040601", "010070030000000000000000", "010080000000000000000000", "010000010000000000030600",
        "0000000c00c4000001030600", "010000010000000000000000", "020300010000000000000000", "010000010000000000000000",
        "010000000000000000000000", "010000010000000000000000", "010000010000000000000000", "010000000000000000000000",
        "020300000000000000000000", "020300000000000000000000", "000000000000006404000000", "000000000000006404000000",
        "0000000000f4000c01000000", "010070030000000000000000", "00002f0c1e002c0102000000", "00002f0c00e8000c01000000",
        "00002f0c0000001201000000", "00002f0c0000006404000000", "00002f0c00c4000001000000", "00002f0c0000001505020400",
        "010080000000000000000000", "00002f0c0028006401000000", "00002f0c0000007f04000000", "0000000c00c4000001000000",
        "020820010000000000000000", "0000000c0000006404000000", "02102e010000000000000000", "010070030000000000000000",
        "02011e000000000000000000", "010070030000000000000000", "00002f0c00e2000c01000000", "00002f0c00e2000c01000000",
        "00002f0c0000000601000000", "00002f0c00e2000c01000000", "02032e010000000000000000", "00002f0c0000006404000000",
        "00002f0c0032007f05000000", "00002f0c00d8000001000000", "010070030000000000000000", "010070030000000000000000",
        "010070030000000000051000", "00002f0c0000006404051000", "010070030000000000000000", "00002f0c00e2001801000000",
        "02112e010000000000000000", "00002f0c0000006404000000", "010070030000000000020400", "00002f0c00e2000001020400",
        "00002f0c0a00e80306020400", "02052e010000000000020400", "0000000c0000001e01020400", "010080000000000000000000",
        "02072e010000000000000001", "010080000000000000000000", "010080000000000000000000", "010080000000000000000000",
        "010080000000000000000000", "010080000000000000000000", "010080000000000000000000", "030000000000000000000002",
        "030000000000000000000002", "030000000000000000000002", "010000010000000000000000", "0000000c0000006404000000",
        "030000000000000000000002", "030000000000000000000002",
    };

    private static readonly int[] Bluetooth = Enumerable.Range((int)CsNoun.BtPlay, 13).ToArray();
    private static readonly int[] Triggers = Enumerable.Range((int)CsNoun.BtPlay, 6).ToArray();
    private static readonly int[] TextNouns =
    {
        (int)CsNoun.BtTitle, (int)CsNoun.BtArtist, (int)CsNoun.BtAlbum,
        (int)CsNoun.BtNowPlaying, (int)CsNoun.BtTrack,
    };

    private static CsCapsHeader Caps => CsCapsHeader.FromBytes(Convert.FromHexString(CapsHex))!;

    private static CsNounDesc?[] V24Radio =>
        NounHex.Select(h => CsNounDesc.FromBytes(Convert.FromHexString(h))).ToArray();

    /// <summary>A build without the radio serves the same rows with no actions and no display flag.</summary>
    private static CsNounDesc?[] V24NoRadio
    {
        get
        {
            var d = V24Radio;
            foreach (int n in Bluetooth) { d[n]!.Actions = 0; d[n]!.DFlags &= unchecked((byte)~CsLimits.NdfDisplay); }
            return d;
        }
    }

    private static readonly ushort MacroStepMask = (ushort)(
        (1 << (int)CsAction.Set) | (1 << (int)CsAction.Toggle) | (1 << (int)CsAction.Inc)
        | (1 << (int)CsAction.Dec) | (1 << (int)CsAction.Trigger));

    /// <summary>Every action mask a picker filters with: each component type, and a macro step.</summary>
    private static IEnumerable<ushort> PickerMasks => Caps.Types.Select(t => t.Actions).Append(MacroStepMask);

    private static ushort Bit(CsAction a) => (ushort)(1 << (int)a);

    [Fact]
    public void FixtureIsCapsV24AndNumberingMatchesFirmware()
    {
        Assert.Equal(24, Caps.CapsVersion);
        Assert.Equal(94, Caps.NounCount);
        Assert.Equal(94, V24Radio.Length);
        Assert.All(V24Radio, Assert.NotNull);
        Assert.Equal(3, (int)CsKind.Text);
        Assert.Equal(0x02, CsLimits.NdfDisplay);
        Assert.Equal(Enumerable.Range(81, 13), new[]
        {
            CsNoun.BtPlay, CsNoun.BtPause, CsNoun.BtStop, CsNoun.BtNext, CsNoun.BtPrev, CsNoun.BtPlayPause,
            CsNoun.BtTitle, CsNoun.BtArtist, CsNoun.BtAlbum, CsNoun.BtPlaying, CsNoun.BtProgress,
            CsNoun.BtNowPlaying, CsNoun.BtTrack,
        }.Select(n => (int)n));
    }

    [Fact]
    public void EveryNounThroughV24IsNamedAndFiledOnce()
    {
        for (int n = 0; n < V24Radio.Length; n++)
        {
            foreach (var type in new[] { CsType.Button, CsType.Led, CsType.None })
            {
                string name = CsNounInfo.Name(n, type);
                Assert.False(name.StartsWith("Noun "), $"noun {n} has no name");
                Assert.DoesNotContain('—', name);
            }
            Assert.Single(CsNounInfo.Categories, c => c.Nouns.Contains((CsNoun)n));
        }
        var bt = CsNounInfo.Categories.Single(c => c.Title == "Bluetooth");
        Assert.Equal(Bluetooth, bt.Nouns.Select(n => (int)n).Where(n => n < V24Radio.Length).OrderBy(n => n));
        Assert.Equal("Bluetooth Playing State", CsNounInfo.Name(CsNoun.BtPlaying));
        Assert.Equal("Bluetooth Next Track", CsNounInfo.Name(CsNoun.BtNext));
        // Inside its submenu the family name is dropped.
        Assert.Equal("Next Track", CsNounInfo.MenuLabel((int)CsNoun.BtNext, CsType.Button, bt));
        Assert.Equal("Now Playing", CsNounInfo.MenuLabel((int)CsNoun.BtNowPlaying, CsType.None, bt));
        Assert.Equal("Bluetooth Title", CsNounInfo.MenuLabel((int)CsNoun.BtTitle, CsType.None, null));
    }

    [Fact]
    public void InputSourceReachesBluetooth()
    {
        Assert.Equal("Bluetooth", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 7));
        Assert.Equal("S/PDIF 4", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 6));
        Assert.Equal("VBAN", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 9));
        Assert.Equal("10", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 10));
    }

    /// <summary>Trigger-only nouns have no value to show, so the page picker drops them.</summary>
    [Fact]
    public void TriggerOnlyNounsAreNotPages()
    {
        var d = V24Radio;
        var pages = CsNounInfo.DisplayPageNouns(d).ToHashSet();
        var hidden = Enumerable.Range(0, d.Length).Where(n => d[n]!.IsDisplayable && !pages.Contains(n));
        Assert.Equal(new[]
        {
            (int)CsNoun.DacMuteTest, (int)CsNoun.PresetReload, (int)CsNoun.DisplayPage,
            (int)CsNoun.DisplayEdit, (int)CsNoun.PageValue, (int)CsNoun.PresetSave,
        }.Concat(Triggers), hidden);
        // Clipping clears by trigger but also lights an LED, so it stays a page.
        Assert.Equal(Bit(CsAction.Trigger) | Bit(CsAction.IndEquals), d[(int)CsNoun.Clip]!.Actions);
        Assert.Contains((int)CsNoun.Clip, pages);
    }

    /// <summary>A page stored before the rule keeps its noun: the picker caption still names it.</summary>
    [Fact]
    public void StoredTriggerPageStillReadsByName()
    {
        Assert.Equal("Save Preset", CsNounInfo.DisplayPageNounLabel((int)CsNoun.PresetSave));
        Assert.Equal("Bluetooth Play", CsNounInfo.DisplayPageNounLabel((int)CsNoun.BtPlay));
        Assert.Equal("Filter Freq", CsNounInfo.DisplayPageNounLabel((int)CsNoun.FilterFreq));
        Assert.DoesNotContain((int)CsNoun.BtPlay, CsNounInfo.DisplayPageNouns(V24Radio));
    }

    [Fact]
    public void TextNounsDecodeAsDisplayOnly()
    {
        var d = V24Radio;
        foreach (int n in TextNouns)
        {
            Assert.Equal(CsKind.Text, d[n]!.Kind);
            Assert.Equal(0, d[n]!.Actions);
            Assert.True(d[n]!.IsDisplayable, $"noun {n}");
            Assert.False(d[n]!.IsBindable, $"noun {n}");
        }
        // Text stays out of the value editors even if a firmware ever gave it actions.
        Assert.False(new CsNounDesc { Kind = CsKind.Text, Actions = Bit(CsAction.Trigger) }.IsBindable);
        Assert.True(d[(int)CsNoun.BtPlaying]!.IsBindable);
        Assert.True(d[(int)CsNoun.BtProgress]!.IsBindable);
    }

    [Fact]
    public void BindingIndicatorAndMacroPickersNeverOfferTextNouns()
    {
        var d = V24Radio;
        foreach (ushort mask in PickerMasks)
            Assert.Empty(CsNounInfo.BindableNouns(d, mask).Intersect(TextNouns));
        var types = Caps.Types;
        var button = CsNounInfo.BindableNouns(d, types[(int)CsType.Button].Actions);
        Assert.All(Triggers, n => Assert.Contains(n, button));
        Assert.Contains((int)CsNoun.BtPlaying, CsNounInfo.BindableNouns(d, types[(int)CsType.Led].Actions));
        Assert.Contains((int)CsNoun.BtProgress, CsNounInfo.BindableNouns(d, types[(int)CsType.LedPwm].Actions));
    }

    [Fact]
    public void DisplayPagePickerOffersBluetoothItems()
    {
        var pages = CsNounInfo.DisplayPageNouns(V24Radio);
        Assert.All(Enumerable.Range((int)CsNoun.BtTitle, 7), n => Assert.Contains(n, pages));
        Assert.DoesNotContain((int)CsNoun.DisplayPage, pages);
        Assert.DoesNotContain((int)CsNoun.DisplayEdit, pages);
        Assert.DoesNotContain((int)CsNoun.PageValue, pages);
        Assert.True(CsNounInfo.HasTextPages(V24Radio));
        Assert.False(CsNounInfo.HasTextPages(V24NoRadio));
    }

    /// <summary>Firmware rule: a bar needs a numeric span, and Now Playing borrows the track progress.</summary>
    [Fact]
    public void BarOnlyOnProgressAndNowPlaying()
    {
        var d = V24Radio;
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.BtProgress, d));
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.BtNowPlaying, d));
        Assert.Equal((int)CsNoun.BtProgress, CsNounInfo.BarNoun((int)CsNoun.BtNowPlaying, d));
        foreach (var n in new[] { CsNoun.BtTitle, CsNoun.BtArtist, CsNoun.BtAlbum, CsNoun.BtTrack,
                                  CsNoun.BtPlaying, CsNoun.BtPlay })
            Assert.False(CsNounInfo.BarAllowed((int)n, d), $"noun {n}");
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.UserVolume, d));
        Assert.False(CsNounInfo.BarAllowed((int)CsNoun.BtNowPlaying, V24NoRadio));
    }

    [Fact]
    public void WithoutTheRadioNoBluetoothItemReachesAPicker()
    {
        var d = V24NoRadio;
        Assert.Empty(CsNounInfo.DisplayPageNouns(d).Intersect(Bluetooth));
        Assert.Empty(CsNounInfo.WatchableNouns(d).Intersect(Bluetooth));
        foreach (ushort mask in PickerMasks)
            Assert.Empty(CsNounInfo.BindableNouns(d, mask).Intersect(Bluetooth));
    }

    [Fact]
    public void TransportTriggersNameTheirCommand()
    {
        Assert.Equal(new[] { "Play", "Pause", "Stop", "Next Track", "Previous Track", "Play/Pause" },
                     Triggers.Select(CsNounInfo.BtTransportCommand));
        Assert.Null(CsNounInfo.BtTransportCommand((int)CsNoun.BtTitle));
        Assert.Null(CsNounInfo.BtTransportCommand((int)CsNoun.PresetSave));
    }

    /// <summary>Byte 10 is the text scroll step ; byte 11 stays reserved.</summary>
    [Fact]
    public void DisplayCfgCarriesScrollStepThroughARewrite()
    {
        var raw = Convert.FromHexString("01023200140080036400" + "1900");
        var cfg = CsDisplayCfg.FromBytes(raw)!;
        Assert.Equal(25, cfg.ScrollStep);
        var next = cfg.Clone();
        next.Brightness = 200;   // an unrelated edit must keep the other host's value
        Assert.Equal(25, next.ToBytes()[10]);
        Assert.Equal(0, next.ToBytes()[11]);
        Assert.False(next.WireEquals(cfg));
        raw[11] = 0x7F;
        Assert.Equal(0, CsDisplayCfg.FromBytes(raw)!.ToBytes()[11]);
        Assert.Equal(0, new CsDisplayCfg().ToBytes()[10]);

        // A ScrollStep change alone is a config change.
        var stepped = cfg.Clone();
        stepped.ScrollStep = 40;
        Assert.False(stepped.WireEquals(cfg));
    }

    [Fact]
    public void ScrollStepChoicesAndLabels()
    {
        Assert.All(CsDisplayCfg.ScrollStepChoices, s => Assert.True(s == 0 || s is >= 10 and <= 250));
        Assert.Equal("Default (350 ms)", CsDisplayCfg.ScrollStepLabel(0));
        Assert.Equal("100 ms", CsDisplayCfg.ScrollStepLabel(10));
        Assert.Equal("370 ms", CsDisplayCfg.ScrollStepLabel(37));
        Assert.Equal("1 s", CsDisplayCfg.ScrollStepLabel(100));
        Assert.Equal("1.5 s", CsDisplayCfg.ScrollStepLabel(150));
        Assert.Equal("2.5 s", CsDisplayCfg.ScrollStepLabel(250));
        foreach (byte s in CsDisplayCfg.ScrollStepChoices)
            Assert.DoesNotContain('—', CsDisplayCfg.ScrollStepLabel(s));
    }
}
