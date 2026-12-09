using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

/// <summary>The noun catalogue against descriptors read from a caps v24 radio
/// build (the macOS Console's fixture: RP2040 Pico W bench unit, firmware
/// e8a1eae), and the older tables derived from it.</summary>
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

    private static CsNounDesc?[] V23Radio => V24Radio.Take((int)CsNoun.BtPlayPause + 1).ToArray();
    private static CsNounDesc?[] V23NoRadio => V24NoRadio.Take((int)CsNoun.BtPlayPause + 1).ToArray();
    private static CsNounDesc?[] V22 => V24Radio.Take((int)CsNoun.OutputLatency + 1).ToArray();

    private static readonly ushort MacroStepMask = (ushort)(
        (1 << (int)CsAction.Set) | (1 << (int)CsAction.Toggle) | (1 << (int)CsAction.Inc)
        | (1 << (int)CsAction.Dec) | (1 << (int)CsAction.Trigger));

    /// <summary>Every action mask a picker filters with: each component type, and a macro step.</summary>
    private static IEnumerable<ushort> PickerMasks => Caps.Types.Select(t => t.Actions).Append(MacroStepMask);

    private static ushort Bit(CsAction a) => (ushort)(1 << (int)a);

    // The rules as they stood before caps v24, to show older tables are unaffected.
    /// <summary>The pre-v24 page rule, less the trigger-only nouns now hidden on every version.</summary>
    private static List<int> OldDisplayPageNouns(CsNounDesc?[] d) =>
        Enumerable.Range(0, d.Length).Where(n =>
            d[n]!.Actions != 0 && d[n]!.Actions != Bit(CsAction.Trigger)
            && n is not ((int)CsNoun.DisplayPage or (int)CsNoun.DisplayEdit or (int)CsNoun.PageValue)).ToList();

    private static List<int> OldBindable(CsNounDesc?[] d, ushort mask) =>
        Enumerable.Range(0, d.Length).Where(n => (d[n]!.Actions & mask) != 0).ToList();

    private static bool OldBar(int n, CsNounDesc?[] d) =>
        n < d.Length && d[n]!.Kind == CsKind.Continuous && d[n]!.Max > d[n]!.Min;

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
        Assert.Equal(Bluetooth.OrderBy(n => n), bt.Nouns.Select(n => (int)n).OrderBy(n => n));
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
        Assert.Equal("8", CsNounInfo.EnumLabel((int)CsNoun.InputSource, 8));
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
        // Hidden on every caps version, the v22 table included.
        Assert.DoesNotContain((int)CsNoun.PresetSave, CsNounInfo.DisplayPageNouns(V22));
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
        Assert.False(CsNounInfo.HasTextPages(V23Radio));
    }

    /// <summary>Firmware rule: a bar needs a numeric span, and Now Playing borrows the track progress.</summary>
    [Fact]
    public void BarOnlyOnProgressAndNowPlaying()
    {
        var d = V24Radio;
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.BtProgress, d, barSupported: true));
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.BtNowPlaying, d, barSupported: true));
        Assert.Equal((int)CsNoun.BtProgress, CsNounInfo.BarNoun((int)CsNoun.BtNowPlaying, d));
        foreach (var n in new[] { CsNoun.BtTitle, CsNoun.BtArtist, CsNoun.BtAlbum, CsNoun.BtTrack,
                                  CsNoun.BtPlaying, CsNoun.BtPlay })
            Assert.False(CsNounInfo.BarAllowed((int)n, d, barSupported: true), $"noun {n}");
        Assert.False(CsNounInfo.BarAllowed((int)CsNoun.BtNowPlaying, d, barSupported: false));
        Assert.True(CsNounInfo.BarAllowed((int)CsNoun.UserVolume, d, barSupported: true));
        Assert.False(CsNounInfo.BarAllowed((int)CsNoun.BtNowPlaying, V24NoRadio, barSupported: true));
    }

    [Fact]
    public void OlderAndNonRadioTablesBehaveAsBefore()
    {
        var tables = new (string Label, CsNounDesc?[] D)[]
        {
            ("v22", V22), ("v23 radio", V23Radio), ("v23 no radio", V23NoRadio), ("v24 no radio", V24NoRadio),
        };
        foreach (var (label, d) in tables)
        {
            Assert.True(OldDisplayPageNouns(d).SequenceEqual(CsNounInfo.DisplayPageNouns(d)), label);
            foreach (ushort mask in PickerMasks)
                Assert.True(OldBindable(d, mask).SequenceEqual(CsNounInfo.BindableNouns(d, mask)), $"{label} 0x{mask:X}");
            for (int n = 0; n < d.Length; n++)
                Assert.True(OldBar(n, d) == CsNounInfo.BarAllowed(n, d, barSupported: true), $"{label} noun {n}");
        }
        // Without the radio no Bluetooth item reaches any picker.
        foreach (var d in new[] { V23NoRadio, V24NoRadio })
        {
            Assert.Empty(CsNounInfo.DisplayPageNouns(d).Intersect(Bluetooth));
            foreach (ushort mask in PickerMasks)
                Assert.Empty(CsNounInfo.BindableNouns(d, mask).Intersect(Bluetooth));
        }
        Assert.All(CsNounInfo.DisplayPageNouns(V22), n => Assert.True(n < (int)CsNoun.BtPlay));
    }

    [Fact]
    public void TransportTriggersNameTheirCommand()
    {
        Assert.Equal(new[] { "Play", "Pause", "Stop", "Next Track", "Previous Track", "Play/Pause" },
                     Triggers.Select(CsNounInfo.BtTransportCommand));
        Assert.Null(CsNounInfo.BtTransportCommand((int)CsNoun.BtTitle));
        Assert.Null(CsNounInfo.BtTransportCommand((int)CsNoun.PresetSave));
    }

    /// <summary>Byte 10 is the text scroll step (caps v24); byte 11 stays reserved.</summary>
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

        // The GET response carries it behind the 4-byte limits header.
        var get = new byte[CsDisplayCfg.GetWireSize];
        get[0] = 16; get[1] = 9;
        Array.Copy(Convert.FromHexString("01023200140080036400" + "1900"), 0, get, 4, 12);
        Assert.Equal(25, CsDisplayCfgRead.FromBytes(get)!.Cfg.ScrollStep);

        // A ScrollStep change alone is a config change.
        var stepped = cfg.Clone();
        stepped.ScrollStep = 40;
        Assert.False(stepped.WireEquals(cfg));
    }

    /// <summary>Before caps v24 the byte was reserved and a set one is refused, so
    /// it goes out as 0; from v24 it goes back as read.</summary>
    [Fact]
    public void ScrollStepIsZeroedOnlyForPreV24Writes()
    {
        var cfg = CsDisplayCfg.FromBytes(Convert.FromHexString("01023200140080036400" + "1900"))!;
        var v23 = cfg.ForCapsVersion(23);
        Assert.Equal(0, v23.ToBytes()[10]);
        Assert.Equal(cfg.ToBytes().Take(10), v23.ToBytes().Take(10));
        Assert.Equal(25, cfg.ScrollStep);   // the caller's copy is untouched
        Assert.Same(cfg, cfg.ForCapsVersion(24));
        Assert.Equal(25, cfg.ForCapsVersion(25).ToBytes()[10]);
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
