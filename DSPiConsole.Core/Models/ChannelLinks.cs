using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DSPiConsole.Core.Models;

/// <summary>One LINK.ENTRY record: channels that share chosen settings, so a write to
/// one moves the rest. Channels are the device's own numbering, inputs first.
/// Links are part of the sound a preset stores. After the Mac's ChannelLinks.swift.</summary>
public sealed record ChannelLink
{
    public const int Size = 24, NameBytes = 15;
    /// <summary>The longest name this app takes, so that a link button shows all of it.
    /// The device, and so the Mac app, allows a little more.</summary>
    public const int NameChars = 12;
    public const ushort AllBands = 0x0FFF;
    /// <summary>The bands this app shows; the device has two more.</summary>
    public const int ShownBands = 10;
    private const ushort ShownMask = (1 << ShownBands) - 1;

    public const CsLinkSettings InputSettings = CsLinkSettings.Eq | CsLinkSettings.Gain;
    public const CsLinkSettings OutputSettings = CsLinkSettings.Eq | CsLinkSettings.Crossover | CsLinkSettings.Gain | CsLinkSettings.Mute | CsLinkSettings.Delay;
    /// <summary>These can move together and keep their differences.</summary>
    public const CsLinkSettings Keepable = CsLinkSettings.Gain | CsLinkSettings.Delay;
    public static readonly CsLinkSettings[] Ordered =
        [CsLinkSettings.Eq, CsLinkSettings.Crossover, CsLinkSettings.Gain, CsLinkSettings.Mute, CsLinkSettings.Delay];

    public static readonly ChannelLink None = new();

    public ushort Channels { get; init; }
    public CsLinkSettings Settings { get; init; }
    public CsLinkSettings Keep { get; init; }
    public ushort EqBands { get; init; }
    public string Name { get; init; } = "";

    public bool IsActive => Channels != 0;
    /// <summary>Settings every member holds the same value of.</summary>
    public CsLinkSettings Identical => Settings & ~Keep;
    public List<int> List => CsChannelLayout.List(Channels);
    public int Count => CsChannelLayout.Count(Channels);

    public static ChannelLink? Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length < Size) return null;
        var name = b.Slice(8, 16);
        int end = name.IndexOf((byte)0);
        return new ChannelLink
        {
            Channels = BinaryPrimitives.ReadUInt16LittleEndian(b),
            Settings = (CsLinkSettings)b[2],
            Keep = (CsLinkSettings)b[3],
            EqBands = BinaryPrimitives.ReadUInt16LittleEndian(b[4..]),
            Name = Encoding.UTF8.GetString(end < 0 ? name : name[..end]),
        };
    }

    public byte[] Encode()
    {
        var b = new byte[Size];
        BinaryPrimitives.WriteUInt16LittleEndian(b, Channels);
        b[2] = (byte)Settings;
        b[3] = (byte)Keep;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), EqBands);
        Encoding.UTF8.GetBytes(CutName(Name)).CopyTo(b, 8);
        return b;
    }

    /// <summary>The name shortened to what a record holds, never mid-character.</summary>
    public static string CutName(string name)
    {
        while (Encoding.UTF8.GetByteCount(name) > NameBytes)
            name = name[..^(name.Length > 1 && char.IsLowSurrogate(name[^1]) ? 2 : 1)];
        return name;
    }

    public bool Shares(CsLinkSettings setting, int band = 0) =>
        (Settings & setting) != 0 && (setting != CsLinkSettings.Eq || (EqBands & (1 << band)) != 0);

    /// <summary>One shown band on or off. The two bands the app does not show are
    /// linked only while all the others are.</summary>
    public ChannelLink WithBand(int band, bool on)
    {
        int bands = on ? EqBands | (1 << band) : EqBands & ~(1 << band);
        bands = (bands & ShownMask) == ShownMask ? AllBands : bands & ShownMask;
        return this with { EqBands = (ushort)bands, Settings = bands == 0 ? Settings & ~CsLinkSettings.Eq : Settings | CsLinkSettings.Eq };
    }

    /// <summary>Without what a record may not carry; empty when it shares nothing.</summary>
    public ChannelLink Tidy()
    {
        var bands = (Settings & CsLinkSettings.Eq) != 0 ? EqBands : (ushort)0;
        var settings = bands == 0 ? Settings & ~CsLinkSettings.Eq : Settings;
        if (settings == 0 || Count < 2) return None;
        return this with { EqBands = bands, Settings = settings, Keep = Keep & settings & Keepable };
    }

    public static string SettingName(CsLinkSettings setting, bool input) => setting switch
    {
        CsLinkSettings.Eq => "EQ",
        CsLinkSettings.Crossover => "Crossover",
        CsLinkSettings.Gain => input ? "Preamp" : "Gain",
        CsLinkSettings.Mute => "Mute",
        CsLinkSettings.Delay => "Delay",
        _ => "",
    };

    /// <summary>"EQ, crossover and gain", for a sentence.</summary>
    public static string SettingList(CsLinkSettings settings, bool input) =>
        JoinList(Ordered.Where(s => (settings & s) != 0)
            .Select(s => s == CsLinkSettings.Eq ? "EQ" : SettingName(s, input).ToLowerInvariant()).ToList());

    public static string JoinList(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}

/// <summary>The device's 12 links and the one rule across them: a setting on a
/// channel, or one EQ band on it, belongs to a single link. Immutable.</summary>
public sealed class ChannelLinkTable : IEquatable<ChannelLinkTable>
{
    public const int Count = 12;
    public static readonly ChannelLinkTable Empty = new([]);
    private readonly ChannelLink[] _links;

    public ChannelLinkTable(IEnumerable<ChannelLink> links)
    {
        _links = Enumerable.Repeat(ChannelLink.None, Count).ToArray();
        int i = 0;
        foreach (var link in links.Take(Count)) _links[i++] = link;
    }

    /// <summary>The bulk record's 12 entries.</summary>
    public static ChannelLinkTable Decode(ReadOnlySpan<byte> raw)
    {
        var links = new List<ChannelLink>();
        for (int i = 0; i < Count && raw.Length >= (i + 1) * ChannelLink.Size; i++)
            links.Add(ChannelLink.Decode(raw.Slice(i * ChannelLink.Size, ChannelLink.Size))!);
        return new(links);
    }

    public ChannelLink this[int index] => index is >= 0 and < Count ? _links[index] : ChannelLink.None;

    public ChannelLinkTable With(int index, ChannelLink link)
    {
        var next = new ChannelLinkTable(_links);
        if (index is >= 0 and < Count) next._links[index] = link;
        return next;
    }

    public List<int> Active => Enumerable.Range(0, Count).Where(i => _links[i].IsActive).ToList();
    public int? FreeIndex => Array.FindIndex(_links, l => !l.IsActive) is >= 0 and var i ? i : null;

    public List<int> Holding(int channel) => Active.Where(i => (_links[i].Channels & CsChannelLayout.Bit(channel)) != 0).ToList();

    /// <summary>The link that shares <paramref name="setting"/> on a channel, if any.</summary>
    public ChannelLink? LinkFor(CsLinkSettings setting, int channel, int band = 0) =>
        Array.Find(_links, l => (l.Channels & CsChannelLayout.Bit(channel)) != 0 && l.Shares(setting, band));

    /// <summary>Channels that share <paramref name="setting"/> with a channel, itself included.</summary>
    public ushort Members(int channel, CsLinkSettings setting, int band = 0) =>
        LinkFor(setting, channel, band)?.Channels ?? CsChannelLayout.Bit(channel);

    /// <summary>Every channel linked with a channel in any way.</summary>
    public ushort PartnersOf(int channel) =>
        (ushort)(Holding(channel).Aggregate(0, (m, i) => m | _links[i].Channels) & ~CsChannelLayout.Bit(channel));

    /// <summary>What a channel's link button reads: the name of its link, or how many
    /// channels are linked, this one included. Never longer than
    /// <see cref="ChannelLink.NameChars"/> characters.</summary>
    public string ButtonLabel(int channel)
    {
        var holding = Holding(channel);
        if (holding.Count == 0) return "Link";
        if (holding.Count == 1 && _links[holding[0]].Name.Trim() is { Length: > 0 } name)
        {
            var text = new StringInfo(name);
            return text.LengthInTextElements <= ChannelLink.NameChars ? name
                : text.SubstringByTextElements(0, ChannelLink.NameChars - 1).TrimEnd() + "…";
        }
        int count = CsChannelLayout.Count(PartnersOf(channel)) + 1;
        return count < 10 ? $"Linked ({count}ch)" : $"Linked {count}ch";
    }

    /// <summary>What <paramref name="link"/>, stored at <paramref name="index"/>, would take from the others.</summary>
    public (CsLinkSettings Settings, List<int> Links) Conflicts(ChannelLink link, int index)
    {
        CsLinkSettings settings = 0;
        var owners = new List<int>();
        foreach (int i in Active)
        {
            var other = _links[i];
            if (i == index || (other.Channels & link.Channels) == 0) continue;
            var shared = other.Settings & link.Settings & ~CsLinkSettings.Eq;
            if ((other.EqBands & link.EqBands) != 0) shared |= CsLinkSettings.Eq;
            if (shared != 0) owners.Add(i);
            settings |= shared;
        }
        return (settings, owners);
    }

    /// <summary>The table with a link stored and what it claims taken off the others.</summary>
    public ChannelLinkTable Placing(ChannelLink link, int index)
    {
        var table = this;
        foreach (int i in Conflicts(link, index).Links)
            table = table.With(i, (_links[i] with
            {
                Settings = _links[i].Settings & ~(link.Settings & ~CsLinkSettings.Eq),
                EqBands = (ushort)(_links[i].EqBands & ~link.EqBands),
            }).Tidy());
        return table.With(index, link.Tidy());
    }

    /// <summary>A new link's settings: the usual ones no other link holds on these channels.</summary>
    public ChannelLink Starting(ushort channels, bool input)
    {
        var link = new ChannelLink
        {
            Channels = channels, EqBands = ChannelLink.AllBands, Keep = CsLinkSettings.Gain,
            Settings = input ? ChannelLink.InputSettings : ChannelLink.OutputSettings & ~CsLinkSettings.Delay,
        };
        var taken = Conflicts(link, -1).Settings;
        // With everything taken there is nothing to avoid: the caller asks which to move.
        if (taken == link.Settings) return link;
        var settings = link.Settings & ~taken;
        return link with
        {
            Settings = settings, Keep = link.Keep & settings,
            EqBands = (taken & CsLinkSettings.Eq) != 0 ? (ushort)0 : link.EqBands,
        };
    }

    /// <summary>Where a write of <paramref name="value"/> to a channel puts every member,
    /// as the firmware's links_resolve(): a link that keeps differences stops when its
    /// first member reaches a limit.</summary>
    public Dictionary<int, float> Resolve(int channel, CsLinkSettings setting, float value, float min, float max, Func<int, float> current)
    {
        if (LinkFor(setting, channel) is not { } link) return new() { [channel] = value };
        if ((link.Keep & setting) == 0) return link.List.ToDictionary(c => c, _ => value);
        float asked = value - current(channel), step = asked;
        foreach (int c in link.List)
        {
            step = Math.Min(step, Math.Max(max - current(c), 0));
            step = Math.Max(step, Math.Min(min - current(c), 0));
        }
        return link.List.ToDictionary(c => c, c => c == channel && step == asked ? value : current(c) + step);
    }

    /// <summary>The records to send, in an order the device accepts: whatever gives
    /// settings up goes first, and records that trade settings are cleared before
    /// either claims.</summary>
    public static List<(int Index, ChannelLink Link)> Writes(ChannelLinkTable from, ChannelLinkTable to)
    {
        var changed = Enumerable.Range(0, Count).Where(i => to[i] != from[i]).ToList();
        bool Gives(int i) => !to[i].IsActive || ((to[i].Channels & ~from[i].Channels) == 0
            && (to[i].Settings & ~from[i].Settings) == 0 && (to[i].EqBands & ~from[i].EqBands) == 0);
        var giving = changed.Where(Gives).ToList();
        var claiming = changed.Where(i => !Gives(i)).ToList();
        var writes = new List<(int, ChannelLink)>();
        if (claiming.Count > 1) writes.AddRange(claiming.Where(i => from[i].IsActive).Select(i => (i, ChannelLink.None)));
        writes.AddRange(giving.Concat(claiming).Select(i => (i, to[i])));
        return writes;
    }

    /// <summary>Every record, for when what the device holds is not known for certain.</summary>
    public static List<(int Index, ChannelLink Link)> AllWrites(ChannelLinkTable to) =>
        Enumerable.Range(0, Count).Select(i => (i, ChannelLink.None))
            .Concat(to.Active.Select(i => (i, to[i]))).ToList();

    /// <summary>Input pairs used to be linked by this app and remembered per device; this
    /// moves that choice into the table. A pair that has drifted apart stays unlinked,
    /// so nothing the user hears changes.</summary>
    public ChannelLinkTable Adopting(int pairMask, int inputCount, Func<ChannelLink, bool> matches)
    {
        var table = this;
        for (int pair = 0; pair < inputCount / 2; pair++)
        {
            ushort channels = (ushort)(3 << (2 * pair));
            int existing = Array.FindIndex(table._links, l => l.Channels == channels && l.Name.Length == 0);
            if ((pairMask & (1 << pair)) == 0)
            {
                if (existing >= 0) table = table.With(existing, ChannelLink.None);
            }
            else if (table.PartnersOf(2 * pair) == 0 && table.PartnersOf(2 * pair + 1) == 0 && table.FreeIndex is int free)
            {
                var link = table.Starting(channels, input: true);
                if (matches(link)) table = table.With(free, link);
            }
        }
        return table;
    }

    public bool Equals(ChannelLinkTable? other) => other != null && _links.AsSpan().SequenceEqual(other._links);
    public override bool Equals(object? obj) => Equals(obj as ChannelLinkTable);
    public override int GetHashCode() => _links.Aggregate(0, HashCode.Combine);
    public static bool operator ==(ChannelLinkTable? a, ChannelLinkTable? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ChannelLinkTable? a, ChannelLinkTable? b) => !(a == b);
}
