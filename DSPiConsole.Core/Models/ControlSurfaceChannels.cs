using System.Numerics;

namespace DSPiConsole.Core.Models;

/// <summary>The settings a channel link can share (firmware LINK_SET_*).</summary>
[Flags]
public enum CsLinkSettings : byte { None = 0, Eq = 0x01, Crossover = 0x02, Gain = 0x04, Mute = 0x08, Delay = 0x10 }

/// <summary>A channel link as Control Surfaces needs it: the DSP channels that move
/// together, for which settings, and on which EQ bands.</summary>
public sealed record CsChannelLink(ushort DspChannels, string Name, CsLinkSettings Settings, ushort EqBands = 0xFFFF)
{
    public bool Shares(CsLinkSettings setting, int band) =>
        (Settings & setting) != 0 && (setting != CsLinkSettings.Eq || (EqBands & (1 << band)) != 0);
}

/// <summary>Which channels a control surface record may name, and how they read on
/// screen. Masks are in the noun's own target space, exactly as they go on the
/// wire: an output noun counts outputs from bit 0, a DSP noun counts the inputs
/// first and then the outputs. After the macOS Console's CsChannelLayout.</summary>
public sealed class CsChannelLayout
{
    public CsChannelLayout(int inputCount, int outputCount)
    {
        InputCount = inputCount;
        OutputCount = outputCount;
    }

    public int InputCount { get; }
    public int OutputCount { get; }

    /// <summary>The preset's channel links and each output's limiter group (0 for
    /// none): channels that share the setting a function changes are one choice.</summary>
    public IReadOnlyList<CsChannelLink> Links { get; init; } = Array.Empty<CsChannelLink>();
    public IReadOnlyList<int> LimiterGroups { get; init; } = Array.Empty<int>();

    public const int PeqBandCount = 10;
    public const int FirstCrossoverBand = 20;
    public const int CrossoverBandCount = 4;

    public static bool IsCrossover(int band) =>
        band is >= FirstCrossoverBand and < FirstCrossoverBand + CrossoverBandCount;

    private static readonly int[] AllBands = Enumerable.Range(0, PeqBandCount)
        .Concat(Enumerable.Range(FirstCrossoverBand, CrossoverBandCount)).ToArray();

    // ── Target masks ──

    /// <summary>Set bits, ascending.</summary>
    public static List<int> List(ushort targets)
    {
        var list = new List<int>();
        for (int i = 0; i < 16; i++)
            if ((targets & (1 << i)) != 0) list.Add(i);
        return list;
    }

    public static ushort Mask(IEnumerable<int> targets)
    {
        int mask = 0;
        foreach (int t in targets)
            if (t is >= 0 and < 16) mask |= 1 << t;
        return (ushort)mask;
    }

    public static ushort Bit(int target) => target is >= 0 and < 16 ? (ushort)(1 << target) : (ushort)0;

    public static int Count(ushort targets) => BitOperations.PopCount(targets);

    // ── Target space ──

    /// <summary>Targets this device has for <paramref name="nd"/>, never more than
    /// the mask can hold.</summary>
    public int TargetCount(CsNounDesc nd)
    {
        if (!nd.IsTargeted) return 0;
        int count = Math.Min((int)nd.TargetCount, 16);
        return nd.TargetKind switch
        {
            CsTarget.InputCh => Math.Min(count, InputCount),
            CsTarget.OutputCh => Math.Min(count, OutputCount),
            CsTarget.Aux => count,
            _ => Math.Min(count, InputCount + OutputCount),
        };
    }

    /// <summary>The DSP channel (inputs first, then outputs) behind a target, or
    /// null for an auxiliary output, which is not a channel.</summary>
    public int? DspChannel(int target, CsNounDesc nd) => nd.TargetKind switch
    {
        CsTarget.None or CsTarget.Aux => null,
        CsTarget.OutputCh => target + InputCount,
        _ => target,
    };

    // ── Validity ──

    /// <summary>PEQ bands fit every channel; crossover bands only outputs, and only
    /// for filter frequency and bypass.</summary>
    private bool BandValid(int noun, int band, int dspChannel) =>
        band is >= 0 and < PeqBandCount
        || IsCrossover(band) && dspChannel >= InputCount
           && noun is (int)CsNoun.FilterFreq or (int)CsNoun.FilterBypass;

    /// <summary>Targets the picker offers. <paramref name="band"/> matters only to a
    /// filter noun.</summary>
    public List<int> Choices(CsNounDesc nd, int noun, int band) =>
        Enumerable.Range(0, TargetCount(nd)).Where(t => !nd.HasBand || BandValid(noun, band, t)).ToList();

    /// <summary>Bands valid on every selected channel, so choosing one never drops
    /// any. With nothing selected, every band some channel could take.</summary>
    public List<int> Bands(CsNounDesc nd, int noun, ushort targets)
    {
        if (!nd.HasBand) return new List<int>();
        var selected = List(targets);
        return (selected.Count == 0
            ? AllBands.Where(b => Enumerable.Range(0, TargetCount(nd)).Any(t => BandValid(noun, b, t)))
            : AllBands.Where(b => selected.All(t => BandValid(noun, b, t)))).ToList();
    }

    /// <summary>Why a record with these targets would be refused, or null.</summary>
    public string? Problem(ushort targets, CsNounDesc nd, int noun, int band)
    {
        if (!nd.IsTargeted) return null;
        bool aux = nd.TargetKind == CsTarget.Aux;
        if (targets == 0) return aux ? "Choose an auxiliary output" : "Choose at least one channel";
        if (aux && Count(targets) > 1) return "Choose a single auxiliary output";
        return (targets & ~Mask(Choices(nd, noun, band))) == 0 ? null : "A selected channel does not fit this function";
    }

    /// <summary>True when a selected input is what keeps the crossover bands off the
    /// band list.</summary>
    public bool InputsHideCrossover(ushort targets, CsNounDesc nd, int noun) =>
        nd.HasBand && BandValid(noun, FirstCrossoverBand, InputCount) && List(targets).Any(t => t < InputCount);

    // ── Linked channels ──

    /// <summary>Channels one choice stands for, as targets of the function's own
    /// kind. The name is the link's, empty when the user gave none.</summary>
    public readonly record struct LinkedTargets(ushort Targets, string Name);

    private static CsLinkSettings LinkSetting(int noun, int band) => (CsNoun)noun switch
    {
        CsNoun.Preamp or CsNoun.OutputGain => CsLinkSettings.Gain,
        CsNoun.OutputMute => CsLinkSettings.Mute,
        CsNoun.OutputDelay => CsLinkSettings.Delay,
        CsNoun.FilterFreq or CsNoun.FilterGain or CsNoun.FilterQ or CsNoun.FilterType or CsNoun.FilterBypass =>
            IsCrossover(band) ? CsLinkSettings.Crossover : CsLinkSettings.Eq,
        _ => CsLinkSettings.None,
    };

    /// <summary>The targets that share what this function changes, two or more to a
    /// group.</summary>
    public List<LinkedTargets> Linked(CsNounDesc nd, int noun, int band)
    {
        ushort offered = Mask(Choices(nd, noun, band));
        var groups = new List<LinkedTargets>();
        if (LinkSetting(noun, band) is var setting && setting != CsLinkSettings.None)
        {
            // Targets that number outputs from zero sit below the DSP channels by
            // the input count.
            int shift = nd.TargetKind == CsTarget.OutputCh ? InputCount : 0;
            foreach (var link in Links)
                if (link.Shares(setting, band))
                    groups.Add(new((ushort)((link.DspChannels >> shift) & offered), link.Name));
        }
        else if ((CsNoun)noun is CsNoun.Limiter or CsNoun.LimiterThreshold or CsNoun.LimiterRelease)
        {
            for (int g = 1; g <= LimiterLimits.LinkGroupMax; g++)
            {
                var outputs = Enumerable.Range(0, LimiterGroups.Count).Where(o => LimiterGroups[o] == g);
                groups.Add(new((ushort)(Mask(outputs) & offered), $"Limiter {LimiterLimits.LinkGroupName(g)}"));
            }
        }
        groups.RemoveAll(l => Count(l.Targets) < 2);
        return groups;
    }

    /// <summary><paramref name="targets"/> with the rest of every link it touches:
    /// the channels that move.</summary>
    public ushort Moved(ushort targets, CsNounDesc nd, int noun, int band)
    {
        ushort moved = targets;
        foreach (var link in Linked(nd, noun, band))
            if ((link.Targets & targets) != 0) moved |= link.Targets;
        return moved;
    }

    /// <summary>True when everything selected is one link.</summary>
    public bool IsOneLink(ushort targets, CsNounDesc nd, int noun, int band) =>
        targets != 0 && Linked(nd, noun, band).Any(l => (targets & ~l.Targets) == 0);

    // ── Changing the function ──

    /// <summary>The selection after a record's function changes: what still fits, a
    /// band that fits it, and the old targets that were dropped. A null
    /// <paramref name="old"/> is a new record.</summary>
    public (ushort Targets, byte Band, List<int> Dropped) Retarget(
        ushort targets, int band, CsNounDesc? old, CsNounDesc nd, int noun)
    {
        bool oldAux = old?.TargetKind == CsTarget.Aux, newAux = nd.TargetKind == CsTarget.Aux;
        int kept = 0;
        var dropped = new List<int>();
        if (!nd.IsTargeted) return (0, 0, dropped);
        if (old is { IsTargeted: true })
        {
            foreach (int t in List(targets))
            {
                int moved = -1;
                if (oldAux || newAux)
                    moved = oldAux && newAux ? t : -1;
                else if (DspChannel(t, old) is { } ch)
                    moved = nd.TargetKind == CsTarget.OutputCh ? ch - InputCount : ch;
                if (moved >= 0 && moved < TargetCount(nd)) kept |= 1 << moved;
                else dropped.Add(t);
            }
        }
        // A record new to channels starts on the first one, like every other
        // field's default.
        else if (TargetCount(nd) > 0)
        {
            kept = Moved(1, nd, noun, 0);
        }
        if (!nd.HasBand) return ((ushort)kept, 0, dropped);
        var bands = Bands(nd, noun, (ushort)kept);
        return ((ushort)kept, (byte)(bands.Contains(band) ? band : bands.FirstOrDefault()), dropped);
    }

    // ── Text ──

    /// <summary>Longest list of names a closed picker shows whole; beyond it, a
    /// count.</summary>
    private const int SummaryLimit = 28;

    /// <summary>Short text for a closed picker and for summaries: names while they
    /// fit, "All Outputs" for a whole set, else a count (<see cref="CollapsedNames"/>
    /// has the list). Linked channels read as their link.</summary>
    public string Summary(ushort selected, CsNounDesc nd, int noun, int band, Func<int, string> name)
    {
        ushort targets = Moved(selected, nd, noun, band);
        var list = List(targets);
        if (nd.TargetKind == CsTarget.Aux)
            return list.Count == 0 ? "No Auxiliary Output" : string.Join(", ", list.Select(name));
        if (list.Count == 0) return "No Channels";
        if (list.Count > 1)
        {
            var channels = Enumerable.Range(0, TargetCount(nd)).ToList();
            bool all = targets == Mask(channels);
            if (nd.TargetKind == CsTarget.InputCh) { if (all) return "All Inputs"; }
            else if (nd.TargetKind == CsTarget.OutputCh) { if (all) return "All Outputs"; }
            else if (all) return "All Channels";
            else if (targets == Mask(channels.Where(c => c < InputCount))) return "All Inputs";
            else if (targets == Mask(channels.Where(c => c >= InputCount))) return "All Outputs";
        }
        var links = Linked(nd, noun, band).Where(l => l.Name.Length > 0 && (l.Targets & targets) != 0).ToList();
        var items = new List<string>();
        foreach (int t in list)
        {
            int i = links.FindIndex(l => (l.Targets & Bit(t)) != 0);
            if (i < 0) items.Add(name(t));
            else if (List(links[i].Targets)[0] == t) items.Add(links[i].Name);
        }
        string names = string.Join(", ", items);
        return items.Count == 1 || items.Count <= 3 && names.Length <= SummaryLimit
            ? names : $"{list.Count} Channels";
    }

    /// <summary>The channel names when <see cref="Summary"/> shows a count or a
    /// link's name instead, else null.</summary>
    public string? CollapsedNames(ushort selected, CsNounDesc nd, int noun, int band, Func<int, string> name)
    {
        var list = List(Moved(selected, nd, noun, band));
        if (nd.TargetKind == CsTarget.Aux || list.Count == 0) return null;
        string names = string.Join(", ", list.Select(name));
        string summary = Summary(selected, nd, noun, band, name);
        return summary == names || summary.StartsWith("All ", StringComparison.Ordinal) ? null : names;
    }
}

/// <summary>The words a display draws for a page's function.</summary>
public static class CsPageLabel
{
    /// <summary>The firmware's short noun names, indexed by CsNoun
    /// (<c>control_surfaces_display.c</c>).</summary>
    private static readonly string[] NounLabels =
    {
        "Volume", "Max Volume", "Mute", "Loudness", "Crossfeed", "Leveller", "Preset", "Input", "Clip", "EQ Bypass",
        "LG Sync", "XF Preset", "XF ITD", "Lev Amount", "Lev Speed", "Lev Look", "Preamp", "Gain", "Mute", "Enable",
        "Freq", "Flt Gain", "Q", "Flt Type", "Flt Byp", "Generator", "DAC Mute", "Clip", "Level", "SPDIF Lock",
        "Rate", "USB Stream", "ADAT Out", "LG Source", "LG Muted", "Upmix", "Centre Md", "Surr Mode", "Upmix Str", "Centre Wid",
        "Presence", "PsyBass", "PB Cutoff", "PB Harm", "PB Drive", "PB Char", "PB Orig", "Delay", "Reload", "Ref SPL",
        "Loud Amt", "In Level", "Macro", "CPU", "Page", "Edit", "Value", "Subharm", "Sub 24-36", "Sub 36-56",
        "LF Boost", "Sub 56-80", "Sub Select", "Sub Depth", "Sub Hold", "Sub Ceil", "Sub Link", "Sub Solo", "Aux", "Aux",
        "Tube", "Tube Drive", "Tube Type", "Tube Mix", "Limiter", "Lim Thr", "Lim Rel", "Lim Link", "Lim GR", "Save",
        "Latency", "BT Play", "BT Pause", "BT Stop", "BT Next", "BT Prev", "BT Toggle", "BT Title", "BT Artist", "BT Album",
        "BT Playing", "BT Progress", "Now Playing", "BT Track", "Wi-Fi", "IP Address", "Wi-Fi Signal", "Wi-Fi Link", "Wi-Fi Enable", "Bluetooth",
        "AirPlay", "Bluetooth", "BT Bitrate", "BT Signal", "BT Buffer", "AirPlay", "AirPlay Bitrate", "SPDIF Format", "BT Link", "Previous",
        "Automations", "Tone", "Bass", "Treble", "Tilt", "Tone Mode",
    };

    public static int Count => NounLabels.Length;

    public static string NounLabel(int noun) =>
        noun >= 0 && noun < NounLabels.Length ? NounLabels[noun] : "?";

    /// <summary>False for the text pages whose own content fills the title row.</summary>
    public static bool DrawsTitle(int noun) =>
        noun is not ((int)CsNoun.BtNowPlaying or (int)CsNoun.BtTrack or (int)CsNoun.WifiStatus);

    /// <summary>The title the device draws while a page has no label of its own.
    /// <paramref name="columns"/> is the panel's row width: a list too long for it
    /// becomes a count.</summary>
    public static string Automatic(CsDisplayPage page, CsNounDesc? nd, CsChannelLayout layout, int columns,
                                   Func<int, string> auxName)
    {
        string text = NounLabel(page.Noun);
        var list = CsChannelLayout.List(page.Targets);
        if (nd is not { IsTargeted: true } || list.Count == 0) return text;
        int first = list[0];
        if (nd.TargetKind == CsTarget.Aux)
            return (auxName(first) is { Length: > 0 } name ? name : $"{text} {first + 1}")
                 + (page.Noun == (int)CsNoun.AuxLevel ? " Level" : "");
        if (nd.HasBand)
            text = (page.Index >= CsChannelLayout.FirstCrossoverBand
                ? $"X{page.Index - CsChannelLayout.FirstCrossoverBand + 1} " : $"B{page.Index + 1} ") + text;

        // DSP channels are named as the inputs or outputs they are; a mixed set is
        // counted.
        bool dsp = nd.TargetKind is not (CsTarget.InputCh or CsTarget.OutputCh);
        bool isOut = dsp ? first >= layout.InputCount : nd.TargetKind == CsTarget.OutputCh;
        int offset = dsp && isOut ? layout.InputCount : 0;
        int total = layout.TargetCount(nd);
        string prefix = isOut ? "Out" : "In";
        int sideCount = !dsp ? total : isOut ? total - layout.InputCount : Math.Min(layout.InputCount, total);
        string channels = prefix + string.Join(",", list.Select(t => t - offset + 1));
        if (dsp && list.Count > 1 && list.Count == total) channels = "All Ch";
        else if (dsp && !isOut && list.Any(t => t >= layout.InputCount)) channels = $"{list.Count} ch";
        else if (list.Count > 1 && list.Count == sideCount) channels = $"All {prefix}";
        else if (list.Count > 2 && list[^1] - first == list.Count - 1)
            channels = $"{prefix}{first - offset + 1}-{list[^1] - offset + 1}";
        string label = $"{channels} {text}";
        return list.Count > 1 && label.Length > columns ? $"{list.Count} ch {text}" : label;
    }
}
