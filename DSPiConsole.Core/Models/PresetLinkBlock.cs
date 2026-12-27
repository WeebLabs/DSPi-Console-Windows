namespace DSPiConsole.Core.Models;

/// <summary>One channel link in a preset file, the same in both apps. Channels are 0-based
/// per side, and exactly one of <see cref="Inputs"/> and <see cref="Outputs"/> is filled.</summary>
public sealed class PresetLinkBlock
{
    public string Name { get; set; } = "";
    public List<int> Inputs { get; set; } = new();
    public List<int> Outputs { get; set; } = new();
    public bool Eq { get; set; }
    /// <summary>Linked EQ bands, 0-based; empty without <see cref="Eq"/>.</summary>
    public List<int> EqBands { get; set; } = new();
    public bool Crossover { get; set; }
    public bool Gain { get; set; }
    public bool Mute { get; set; }
    public bool Delay { get; set; }
    public bool KeepGainDifferences { get; set; }
    public bool KeepDelayDifferences { get; set; }

    public static PresetLinkBlock From(ChannelLink link, int inputCount) => new()
    {
        Name = link.Name,
        Inputs = link.List.Where(c => c < inputCount).ToList(),
        Outputs = link.List.Where(c => c >= inputCount).Select(c => c - inputCount).ToList(),
        Eq = link.Settings.HasFlag(CsLinkSettings.Eq),
        EqBands = CsChannelLayout.List(link.EqBands),
        Crossover = link.Settings.HasFlag(CsLinkSettings.Crossover),
        Gain = link.Settings.HasFlag(CsLinkSettings.Gain),
        Mute = link.Settings.HasFlag(CsLinkSettings.Mute),
        Delay = link.Settings.HasFlag(CsLinkSettings.Delay),
        KeepGainDifferences = link.Keep.HasFlag(CsLinkSettings.Gain),
        KeepDelayDifferences = link.Keep.HasFlag(CsLinkSettings.Delay),
    };

    /// <summary>The link on a device with these channels, empty when fewer than two remain.</summary>
    public ChannelLink ToLink(int inputCount, int outputCount)
    {
        var inputs = (Inputs ?? []).Where(c => c >= 0 && c < inputCount).ToList();
        var channels = inputs.Count > 0 ? inputs
            : (Outputs ?? []).Where(c => c >= 0 && c < outputCount).Select(c => c + inputCount).ToList();
        var settings = (Eq ? CsLinkSettings.Eq : 0) | (Crossover ? CsLinkSettings.Crossover : 0) | (Gain ? CsLinkSettings.Gain : 0)
            | (Mute ? CsLinkSettings.Mute : 0) | (Delay ? CsLinkSettings.Delay : 0);
        return new ChannelLink
        {
            Name = ChannelLink.CutName(Name ?? ""),
            Channels = channels.Aggregate((ushort)0, (m, c) => (ushort)(m | CsChannelLayout.Bit(c))),
            Settings = inputs.Count > 0 ? settings & ChannelLink.InputSettings : settings,
            Keep = (KeepGainDifferences ? CsLinkSettings.Gain : 0) | (KeepDelayDifferences ? CsLinkSettings.Delay : 0),
            EqBands = (ushort)((EqBands ?? []).Where(b => b is >= 0 and < 16).Aggregate(0, (m, b) => m | 1 << b) & ChannelLink.AllBands),
        }.Tidy();
    }

    /// <summary>The links a file describes, for a device with these channels. A file without
    /// <paramref name="blocks"/> knows only input pairs, so the output links of
    /// <paramref name="current"/> stay; without it there are none.</summary>
    public static ChannelLinkTable Table(IEnumerable<PresetLinkBlock>? blocks, bool[] pairs, int inputCount, int outputCount, ChannelLinkTable? current)
    {
        var table = ChannelLinkTable.Empty;
        if (blocks == null)
        {
            if (current != null)
                foreach (int i in current.Active.Where(i => current[i].List.All(c => c >= inputCount)))
                    table = table.With(i, current[i]);
            for (int pair = 0; pair < pairs.Length && 2 * pair + 1 < inputCount; pair++)
                if (pairs[pair] && table.FreeIndex is int free)
                    table = table.With(free, table.Starting((ushort)(3 << (2 * pair)), input: true));
            return table;
        }
        foreach (var block in blocks)
        {
            var link = block.ToLink(inputCount, outputCount);
            if (link.IsActive && table.FreeIndex is int free && table.Conflicts(link, free).Links.Count == 0)
                table = table.With(free, link);
        }
        return table;
    }
}
