using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.FilterFiles;

/// <summary>One input's section of an export: its wire index (what the header
/// is keyed by), its name (for reading only), its preamp and its bands.</summary>
public sealed record FilterExportInput(int WireIndex, string Name, float PreampDb, IReadOnlyList<FilterParams> Filters);

/// <summary>One output's section of an export: its index among the device's
/// outputs, its name, whether it is enabled, its bands and, on crossover
/// firmware, its crossover bands.</summary>
public sealed record FilterExportOutput(int OutputIndex, string Name, bool Enabled,
    IReadOnlyList<FilterParams> Filters, IReadOnlyList<FilterParams>? Xover);

/// <summary>
/// Importing and exporting filter settings: the DSPi Console format
/// (multi-channel, shared with the macOS Console) and REW / AutoEQ files
/// (single channel).
/// <para>
/// The DSPi Console format is the macOS Console's version 2: index-keyed
/// "[Input N: name]" sections carrying a "Preamp" line, and "[Output N: name
/// (Enabled)]" sections carrying the output's enabled state and its crossover
/// bands. A section is found by its index, so a renamed channel still round
/// trips. Older Windows files, keyed by the built-in channel name, and the
/// macOS Console's pre-index headers still load.
/// </para>
/// </summary>
public static class FilterFileService
{
    /// <summary>Stamped into exports as "# Format: N", the macOS Console's
    /// numbering. A file with no stamp is version 1.</summary>
    public const int FormatVersion = 2;

    // ── Export ──

    /// <summary>
    /// The export text. Every channel is written, a flat one as OFF lines, and
    /// every crossover given, so importing the file puts back channels that were
    /// flat and crossovers that were off. Crossover bands follow the PEQ bands as
    /// <c>Crossover N:</c> lines, which the macOS Console reads too.
    /// </summary>
    public static string GenerateExportString(IEnumerable<FilterExportInput> inputs,
        IEnumerable<FilterExportOutput> outputs, DateTime? exported = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("# DSPi Console Filter Settings");
        sb.AppendLine($"# Exported: {(exported ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", inv)}");
        sb.AppendLine($"# Format: {FormatVersion}");
        sb.AppendLine();

        foreach (var input in inputs)
        {
            sb.AppendLine($"[Input {input.WireIndex}: {HeaderName(input.Name)}]");
            sb.AppendLine(FormatPreamp(input.PreampDb));
            for (int i = 0; i < input.Filters.Count; i++)
                sb.AppendLine(FormatFilter(i + 1, input.Filters[i]));
            sb.AppendLine();
        }

        foreach (var output in outputs)
        {
            sb.AppendLine($"[Output {output.OutputIndex}: {HeaderName(output.Name)} ({(output.Enabled ? "Enabled" : "Disabled")})]");
            for (int i = 0; i < output.Filters.Count; i++)
                sb.AppendLine(FormatFilter(i + 1, output.Filters[i]));
            if (output.Xover != null)
                for (int i = 0; i < output.Xover.Count; i++)
                    sb.AppendLine(FormatXoverFilter(i + 1, output.Xover[i]));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>A name as it may appear inside a section header: on one line,
    /// with no bracket that could end the header early.</summary>
    private static string HeaderName(string name) =>
        Regex.Replace(name ?? "", @"[\[\]\r\n]", " ").Trim();

    /// <summary>"Preamp -6.5 dB", the spelling REW, AutoEQ and the macOS Console use.</summary>
    public static string FormatPreamp(float db) =>
        string.Format(CultureInfo.InvariantCulture, "Preamp {0:+0.0;-0.0;+0.0} dB", db);

    /// <summary>One PEQ band line, or "Filter N: OFF" for a flat band.</summary>
    public static string FormatFilter(int index, FilterParams filter)
    {
        var inv = CultureInfo.InvariantCulture;
        if (filter.Type == FilterType.Flat)
        {
            return string.Format(inv, "Filter {0,2}: OFF", index);
        }

        // The 2nd-order types keep their REW codes so exports stay readable by
        // other tools. The first-order variants (V13/V14) and the Linkwitz
        // Transform (V22) have no REW equivalent, so they use DSPi-only codes —
        // folding them onto the standard codes would silently change the filter.
        var typeCode = filter.Type switch
        {
            FilterType.Peaking => "PK",
            FilterType.LowShelf => "LS",
            FilterType.HighShelf => "HS",
            FilterType.LowPass => "LP",
            FilterType.HighPass => "HP",
            FilterType.Notch => "NO",
            FilterType.AllPass => "AP",
            FilterType.AllPass1 => "AP1",
            FilterType.LowShelf1 => "LS1",
            FilterType.HighShelf1 => "HS1",
            FilterType.LowPass1 => "LP1",
            FilterType.HighPass1 => "HP1",
            FilterType.LinkwitzTransform => "LT",
            _ => "PK"
        };

        // The Linkwitz Transform reuses the wire fields with bespoke meaning:
        // Fc = f0 and Q = Q0 (the driver's sealed-box rolloff), Gain = fp in Hz
        // and Qp = the target pole. fp is written as an explicit "Fp ... Hz"
        // token rather than "Gain ... dB", which would misread as a level.
        if (filter.Type == FilterType.LinkwitzTransform)
        {
            return string.Format(inv,
                "Filter {0,2}: ON  {1,-8}Fc {2,8:F2} Hz  Q {3,6:F3}  Fp {4,8:F2} Hz  Qp {5,6:F3}",
                index, typeCode, filter.Frequency, filter.Q, filter.Gain, filter.Qp)
                + BypassTag(filter);
        }

        // Enough decimals that an export/import round trip doesn't move a band:
        // a graph drag leaves fractional values, and 0.707 must not become 0.71.
        var line = string.Format(inv, "Filter {0,2}: ON  {1,-8}Fc {2,8:F2} Hz",
            index, typeCode, filter.Frequency);

        if (filter.Type.HasGain())
        {
            line += string.Format(inv, "  Gain {0,7:+0.000;-0.000} dB", filter.Gain);
        }

        if (filter.Type.HasQ())
        {
            line += string.Format(inv, "  Q {0,6:F3}", filter.Q);
        }

        return line + BypassTag(filter);
    }

    /// <summary>
    /// Trailing marker for a band the user has bypassed (firmware 1.1.4+).
    /// Absent for normal bands, so ordinary exports keep their REW-like shape.
    /// </summary>
    private static string BypassTag(FilterParams filter) => filter.Bypass ? "  BYP" : "";

    /// <summary>One crossover band line, or "Crossover N: OFF".</summary>
    public static string FormatXoverFilter(int index, FilterParams filter)
    {
        var inv = CultureInfo.InvariantCulture;
        if (!CrossoverFilter.TryGetMeta(filter.Type, out var meta))
        {
            return string.Format(inv, "Crossover {0,2}: OFF", index);
        }

        return string.Format(inv,
            "Crossover {0,2}: ON  {1,-6} {2}  Fc {3,8:F2} Hz  Slope {4,3} dB/oct",
            index,
            CrossoverFilter.FamilyShortName(meta.Family),
            meta.IsHighPass ? "HP" : "LP",
            filter.Frequency,
            meta.SlopeDbPerOct);
    }

    // ── Import ──

    /// <summary>
    /// Parses a filter file and returns the detected format and parsed data.
    /// <paramref name="outputs"/> are the connected device's outputs, which the
    /// index-keyed "[Output N: ...]" sections refer to.
    /// </summary>
    public static ParseResult ParseFile(string contents, IReadOnlyList<Channel> outputs)
    {
        if (contents.TrimStart().StartsWith("# DSPi Console"))
        {
            var parsed = ParseDSPiFormat(contents, outputs);
            if (parsed != null && (parsed.Peq.Count > 0 || parsed.Xover.Count > 0))
            {
                return new ParseResult
                {
                    Format = FilterFileFormat.DSPiConsole,
                    FormatVersion = parsed.Version,
                    ChannelFilters = parsed.Peq,
                    ChannelXoverFilters = parsed.Xover.Count > 0 ? parsed.Xover : null,
                    ChannelPreamps = parsed.Preamps.Count > 0 ? parsed.Preamps : null,
                    ChannelEnabled = parsed.Enabled.Count > 0 ? parsed.Enabled : null,
                };
            }
        }

        // Try REW format
        var filters = ParseREWFormat(contents, out var preamp);
        if (filters != null && filters.Count > 0)
        {
            return new ParseResult
            {
                Format = FilterFileFormat.REW,
                SingleChannelFilters = filters,
                SinglePreamp = preamp,
            };
        }

        return new ParseResult { Format = FilterFileFormat.Unknown };
    }

    private sealed record DSPiFile(int Version,
        Dictionary<int, List<FilterParams>> Peq, Dictionary<int, List<FilterParams>> Xover,
        Dictionary<int, float> Preamps, Dictionary<int, bool> Enabled);

    /// <summary>
    /// Parses DSPi Console format (multi-channel). Returns the PEQ filters and the
    /// crossover bands as separate per-channel dictionaries (crossover bands are
    /// only present for output channels written by V11+ exports).
    /// </summary>
    private static DSPiFile? ParseDSPiFormat(string contents, IReadOnlyList<Channel> outputs)
    {
        var result = new Dictionary<int, List<FilterParams>>();
        var xoverResult = new Dictionary<int, List<FilterParams>>();
        var preamps = new Dictionary<int, float>();
        var enabled = new Dictionary<int, bool>();
        int version = 1;
        int? currentChannel = null;

        foreach (var line in contents.Split('\n', '\r'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (ParseFormatVersion(trimmed) is { } v)
            {
                version = v;
                continue;
            }

            // Check for channel header [Channel Name]. An unrecognised header
            // ends the previous section, so its bands cannot land there.
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                var header = trimmed[1..^1].Trim();
                currentChannel = ResolveChannelHeader(header, outputs);
                if (currentChannel is { } id && OutputState(header) is { } on) enabled[id] = on;
                continue;
            }

            if (currentChannel == null) continue;

            // Input trim ahead of the bands, as the macOS Console writes per input.
            if (TryParsePreampLine(trimmed, out var preampDb))
            {
                preamps[currentChannel.Value] = preampDb;
                continue;
            }

            // Crossover band line (output channels, V11+): "Crossover" (this
            // app) and "Xover" (the macOS Console).
            if (IsXoverLine(trimmed))
            {
                // An OFF or unknown band keeps its slot, so later bands keep their index.
                var xo = ParseXoverLine(trimmed) ?? FlatBand();
                if (!xoverResult.TryGetValue(currentChannel.Value, out var xbands))
                    xoverResult[currentChannel.Value] = xbands = new List<FilterParams>();
                xbands.Add(xo);
                continue;
            }

            if (!IsFilterLine(trimmed)) continue;

            // The PEQ list is created on the first parsed band, not at the
            // channel header — a crossover-only section must not be read as
            // "this channel has zero PEQ bands", which would wipe its EQ. A
            // shape this build does not know keeps its slot as a flat band.
            var filter = ParseFilterLine(trimmed) ?? FlatBand();
            if (!result.TryGetValue(currentChannel.Value, out var bands))
                result[currentChannel.Value] = bands = new List<FilterParams>();
            bands.Add(filter);
        }

        return result.Count > 0 || xoverResult.Count > 0
            ? new DSPiFile(version, result, xoverResult, preamps, enabled)
            : null;
    }

    private static FilterParams FlatBand() => new(FilterType.Flat, 1000, 0.707f, 0);

    /// <summary>"Filter N:" with a band number, so prose such as "Filters: 5"
    /// is never read as a band.</summary>
    public static bool IsFilterLine(string line) =>
        Regex.IsMatch(line, @"^Filter\s*\d+\s*:", RegexOptions.IgnoreCase);

    /// <summary>A REW or Equalizer APO band line, where the number may be
    /// left out ("Filter: ON PK Fc 100 Hz ...").</summary>
    public static bool IsRewFilterLine(string line) =>
        Regex.IsMatch(line, @"^Filter\s*\d*\s*:", RegexOptions.IgnoreCase);

    /// <summary>"Crossover N:" (this app) or "Xover N:" (the macOS Console).</summary>
    public static bool IsXoverLine(string line) =>
        Regex.IsMatch(line, @"^(Crossover|Xover)\s*\d+\s*:", RegexOptions.IgnoreCase);

    /// <summary>The "# Format: N" stamp, or null for any other line.</summary>
    public static int? ParseFormatVersion(string line)
    {
        var m = Regex.Match(line.Trim(), @"^#\s*Format\s*:?\s*(\d+)", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v : null;
    }

    /// <summary>An index-keyed output header's "(Enabled)" or "(Disabled)", or
    /// null when it carries neither (an input, or a hand-edited file).</summary>
    private static bool? OutputState(string header)
    {
        if (!Regex.IsMatch(header, @"^Output\s+\d+\s*:", RegexOptions.IgnoreCase)) return null;
        var m = Regex.Match(header, @"\((Enabled|Disabled)\)\s*$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Equals("Enabled", StringComparison.OrdinalIgnoreCase) : null;
    }

    /// <summary>
    /// The channel a section header names: the index-keyed "Input N: name"
    /// (wire input N) and "Output N: name (Enabled)" (output N of the connected
    /// device); an older Windows file's bare channel name ("Master L", "SPDIF 2
    /// R", "PDM"); or the macOS Console's pre-index names ("USB L", "Out L",
    /// "Sub"). Null for a header naming no channel here.
    /// </summary>
    public static int? ResolveChannelHeader(string header, IReadOnlyList<Channel> outputs)
    {
        var indexed = Regex.Match(header, @"^(Input|Output)\s+(\d+)\s*:", RegexOptions.IgnoreCase);
        if (indexed.Success)
        {
            if (!int.TryParse(indexed.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                return null;
            bool isInput = indexed.Groups[1].Value.Equals("Input", StringComparison.OrdinalIgnoreCase);
            var list = isInput ? Channel.AllInputs : outputs;
            return index < list.Count ? (int)list[index].Id : null;
        }

        // The macOS Console's headers from before they were index-keyed.
        switch (header.ToUpperInvariant())
        {
            case "USB L": return (int)Channel.AllInputs[0].Id;
            case "USB R": return (int)Channel.AllInputs[1].Id;
            case "OUT L": return outputs.Count > 0 ? (int)outputs[0].Id : null;
            case "OUT R": return outputs.Count > 1 ? (int)outputs[1].Id : null;
            // The PDM sub, gone in firmware 1.1.7.
            case "SUB": return null;
        }

        // The device's outputs first.
        foreach (var ch in outputs)
            if (ch.Name.Equals(header, StringComparison.OrdinalIgnoreCase))
                return (int)ch.Id;
        foreach (var ch in Channel.All)
        {
            if (!ch.Name.Equals(header, StringComparison.OrdinalIgnoreCase)) continue;
            // An output this board lacks whose id another of its outputs uses:
            // not that output.
            if (ch.IsOutput && outputs.Any(o => o.Id == ch.Id)) return null;
            return (int)ch.Id;
        }
        return null;
    }

    /// <summary>A "Preamp -6.5 dB" line (REW, AutoEQ and the macOS Console),
    /// also REW's "Preamp: -6.5 dB".</summary>
    public static bool TryParsePreampLine(string line, out float db)
    {
        db = 0f;
        var m = Regex.Match(line.Trim(), @"^Preamp\s*:?\s*([+-]?[\d.,]+)", RegexOptions.IgnoreCase);
        return m.Success && TryParseDecimal(m.Groups[1].Value, out db);
    }

    /// <summary>
    /// Parses a single crossover band line, e.g.
    /// <c>Crossover  1: ON  LR     HP  Fc    80.0 Hz  Slope  24 dB/oct</c>.
    /// Returns a Flat band for OFF lines (to keep band indices aligned), or null
    /// if the family/slope can't be resolved to a real crossover type (an
    /// odd-order Linkwitz-Riley, say).
    /// </summary>
    public static FilterParams? ParseXoverLine(string line)
    {
        var upper = line.ToUpperInvariant();

        // Disabled band → flat placeholder so subsequent band indices stay aligned.
        if (upper.Contains(" OFF") || !upper.Contains(" ON "))
        {
            return FlatBand();
        }

        // The macOS Console writes one code: family, order and shape, e.g.
        // "ON  LR4LP" or "ON  BES2HP" (an order, not a slope).
        var codeMatch = Regex.Match(line, @"\bON\s+(LR|BW|BES)(\d)(LP|HP)\b", RegexOptions.IgnoreCase);
        int? codeOrder = null;
        XoverFamily family;
        bool isHighPass;
        if (codeMatch.Success)
        {
            family = codeMatch.Groups[1].Value.ToUpperInvariant() switch
            {
                "LR" => XoverFamily.LinkwitzRiley,
                "BW" => XoverFamily.Butterworth,
                _ => XoverFamily.Bessel,
            };
            codeOrder = codeMatch.Groups[2].Value[0] - '0';
            isHighPass = codeMatch.Groups[3].Value.Equals("HP", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // Family + shape tags, e.g. "ON  LR     HP" or "ON  Bessel LP". Read as
            // one anchored pair so the tokens can't be picked up out of order.
            var tagMatch = Regex.Match(line, @"\bON\s+(\S+)\s+(HP|LP)\b", RegexOptions.IgnoreCase);
            if (!tagMatch.Success) return null;

            var parsedFamily = CrossoverFilter.ParseShortFamily(tagMatch.Groups[1].Value);
            if (parsedFamily is null or XoverFamily.None) return null;
            family = parsedFamily.Value;

            isHighPass = tagMatch.Groups[2].Value.Equals("HP", StringComparison.OrdinalIgnoreCase);
        }

        // Frequency (Fc XXX Hz)
        float freq = 1000f;
        var fcMatch = Regex.Match(line, @"Fc\s+([\d.,]+)", RegexOptions.IgnoreCase);
        if (fcMatch.Success && TryParseDecimal(fcMatch.Groups[1].Value, out var freqVal))
        {
            freq = freqVal;
        }

        // Slope (NN dB/oct) → filter order = slope / 6
        int order = codeOrder ?? 4;
        var slopeMatch = Regex.Match(line, @"Slope\s+(\d+)", RegexOptions.IgnoreCase);
        if (codeOrder == null && slopeMatch.Success && int.TryParse(slopeMatch.Groups[1].Value, out var slope) && slope >= 6)
        {
            order = slope / 6;
        }

        var type = CrossoverFilter.Compose(family, isHighPass, order);
        if (type == null || type == FilterType.Flat) return null;

        return new FilterParams(type.Value, freq, 0.707f, 0);
    }

    /// <summary>
    /// Parses REW format (single-channel).
    /// </summary>
    private static List<FilterParams>? ParseREWFormat(string contents, out float? preamp)
    {
        var filters = new List<FilterParams>();
        preamp = null;

        foreach (var line in contents.Split('\n', '\r'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            // AutoEQ's ParametricEQ.txt pairs its boosts with a negative preamp;
            // dropping it would apply the boosts without their headroom.
            if (preamp == null && TryParsePreampLine(trimmed, out var db))
            {
                preamp = db;
                continue;
            }
            if (!IsRewFilterLine(trimmed)) continue;

            var filter = ParseFilterLine(trimmed);
            if (filter != null && filter.Type != FilterType.Flat)
            {
                filters.Add(filter);
            }
        }

        return filters.Count > 0 ? filters : null;
    }

    /// <summary>
    /// Parses a single filter line in REW format. A Flat band for an OFF line,
    /// null for a shape this build does not know (REW's "None", or a type
    /// from newer firmware).
    /// </summary>
    public static FilterParams? ParseFilterLine(string line)
    {
        var upper = " " + line.ToUpperInvariant() + " ";

        // Check if filter is enabled
        if (upper.Contains(" OFF") || !upper.Contains(" ON "))
        {
            return FlatBand();
        }

        // Detect filter type. The DSPi-only codes are tested first so a
        // first-order band can never be read back as its 2nd-order namesake.
        FilterType filterType;
        if (upper.Contains(" AP1 "))
            filterType = FilterType.AllPass1;
        else if (upper.Contains(" LS1 "))
            filterType = FilterType.LowShelf1;
        else if (upper.Contains(" HS1 "))
            filterType = FilterType.HighShelf1;
        else if (upper.Contains(" LP1 "))
            filterType = FilterType.LowPass1;
        else if (upper.Contains(" HP1 "))
            filterType = FilterType.HighPass1;
        else if (upper.Contains(" LT "))
            filterType = FilterType.LinkwitzTransform;
        else if (upper.Contains(" PK ") || upper.Contains(" PEQ "))
            filterType = FilterType.Peaking;
        else if (upper.Contains(" LP ") || upper.Contains(" LPQ "))
            filterType = FilterType.LowPass;
        else if (upper.Contains(" HP ") || upper.Contains(" HPQ "))
            filterType = FilterType.HighPass;
        else if (upper.Contains(" LS ") || upper.Contains(" LSC ") || upper.Contains(" LSQ "))
            filterType = FilterType.LowShelf;
        else if (upper.Contains(" HS ") || upper.Contains(" HSC ") || upper.Contains(" HSQ "))
            filterType = FilterType.HighShelf;
        else if (upper.Contains(" NO ") || upper.Contains(" NT ") || upper.Contains(" NOTCH "))
            filterType = FilterType.Notch;
        else if (upper.Contains(" AP ") || upper.Contains(" ALLPASS "))
            filterType = FilterType.AllPass;
        else
            return null;

        // Extract frequency (Fc XXX Hz)
        float freq = 1000f;
        var fcMatch = Regex.Match(line, @"Fc\s+([\d.,]+)", RegexOptions.IgnoreCase);
        if (fcMatch.Success && TryParseDecimal(fcMatch.Groups[1].Value, out var freqVal))
        {
            freq = freqVal;
        }

        // Extract gain (Gain XXX dB)
        float gain = 0f;
        var gainMatch = Regex.Match(line, @"Gain\s+([+-]?[\d.,]+)", RegexOptions.IgnoreCase);
        if (gainMatch.Success && TryParseDecimal(gainMatch.Groups[1].Value, out var gainVal))
        {
            gain = gainVal;
        }

        // Extract Q. The \s guard keeps this off the Linkwitz Transform's "Qp".
        float q = 0.707f;
        var qMatch = Regex.Match(line, @"\sQ\s+([\d.,]+)", RegexOptions.IgnoreCase);
        if (qMatch.Success && TryParseDecimal(qMatch.Groups[1].Value, out var qVal))
        {
            q = qVal;
        }

        var filter = new FilterParams(filterType, freq, q, gain);

        // Linkwitz Transform sidecars: Fp lands in Gain (Hz, not dB) and Qp in
        // its own field. A file missing Fp falls back to fp = f0, which is the
        // neutral "no shift" case rather than a silent 0 Hz pole.
        if (filterType == FilterType.LinkwitzTransform)
        {
            var fpMatch = Regex.Match(line, @"\bFp\s+([\d.,]+)", RegexOptions.IgnoreCase);
            filter.Gain = fpMatch.Success && TryParseDecimal(fpMatch.Groups[1].Value, out var fpVal)
                ? fpVal
                : freq;

            var qpMatch = Regex.Match(line, @"\bQp\s+([\d.,]+)", RegexOptions.IgnoreCase);
            if (qpMatch.Success && TryParseDecimal(qpMatch.Groups[1].Value, out var qpVal))
                filter.Qp = qpVal;
        }

        // Per-band bypass marker (firmware 1.1.4+): " BYP" here, "[Bypassed]" in
        // the macOS Console's files.
        filter.Bypass = upper.Contains(" BYP ") || upper.Contains("[BYPASSED]");

        return filter;
    }

    /// <summary>
    /// Parses a numeric token that may use either '.' or ',' as the decimal
    /// separator (REW exports from non-US locales sometimes use commas).
    /// Treats the last separator as the decimal point and strips any thousands
    /// separators before it.
    /// </summary>
    private static bool TryParseDecimal(string token, out float value)
    {
        if (string.IsNullOrEmpty(token))
        {
            value = 0f;
            return false;
        }

        int lastDot = token.LastIndexOf('.');
        int lastComma = token.LastIndexOf(',');
        string normalized;
        if (lastDot < 0 && lastComma < 0)
        {
            normalized = token;
        }
        else
        {
            int sepIndex = Math.Max(lastDot, lastComma);
            char sep = token[sepIndex];
            // Strip the other separator (thousands grouping) and replace the
            // decimal separator with '.' for InvariantCulture parsing.
            normalized = token.Replace(sep == '.' ? "," : ".", string.Empty);
            normalized = normalized.Replace(',', '.');
        }
        return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}

public enum FilterFileFormat
{
    Unknown,
    DSPiConsole,
    REW
}

public class ParseResult
{
    public FilterFileFormat Format { get; set; }

    /// <summary>A DSPi Console file's "# Format: N" stamp; 1 when it has none.
    /// A file from a newer version may carry sections this one skips.</summary>
    public int FormatVersion { get; set; } = 1;

    public Dictionary<int, List<FilterParams>>? ChannelFilters { get; set; }

    /// <summary>
    /// Per-output-channel crossover bands parsed from a DSPi Console file, or null
    /// when the file contains no crossover sections (e.g. legacy or REW exports).
    /// </summary>
    public Dictionary<int, List<FilterParams>>? ChannelXoverFilters { get; set; }

    /// <summary>Per-input preamp (dB) from a DSPi Console file's "Preamp" lines,
    /// keyed by channel id, or null when it has none.</summary>
    public Dictionary<int, float>? ChannelPreamps { get; set; }

    /// <summary>Per-output enabled state from "(Enabled)"/"(Disabled)" headers,
    /// keyed by channel id, or null when the file carries none.</summary>
    public Dictionary<int, bool>? ChannelEnabled { get; set; }

    public List<FilterParams>? SingleChannelFilters { get; set; }

    /// <summary>A REW/AutoEQ file's "Preamp" (dB), or null when it has none.</summary>
    public float? SinglePreamp { get; set; }
}
