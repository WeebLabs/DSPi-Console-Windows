using System.Globalization;

namespace DSPiConsole.Core.Models;

/// <summary>What the device reports about one automation, for its summary.</summary>
public readonly record struct CsAutomationLive(bool HasTrigger = false, bool Pending = false, int Runs = 0);

/// <summary>Automations in words, after the macOS Console. The names the user gave
/// things come from the caller.</summary>
/// <param name="desc">A function's descriptor.</param>
/// <param name="target">A function's channels: noun, targets, band.</param>
/// <param name="enumLabel">A selection's name: noun, value.</param>
public sealed class CsAutomationText(Func<int, CsNounDesc?> desc, Func<int, ushort, int, string> target, Func<int, int, string> enumLabel)
{
    /// <summary>The most the count of a trigger's runs can say.</summary>
    private const int MaxRuns = 255;

    /// <summary>" (Output 1)" or " (All Outputs, PEQ 3)" for a function on channels.</summary>
    public string TargetSuffix(int noun, ushort targets, int band)
    {
        if (desc(noun) is not { IsTargeted: true } nd) return "";
        string s = $" ({target(noun, targets, band)}";
        if (nd.HasBand) s += $", {CsNounInfo.BandName(band)}";
        return s + ")";
    }

    /// <summary>"S/PDIF Format is DTS", "Input Signal Level is below -45.0 dB".</summary>
    public string Term(CsAutoTerm term)
    {
        var nd = desc(term.Noun);
        string name = CsNounInfo.Name(term.Noun, CsType.Led);
        string where = TargetSuffix(term.Noun, term.Targets, term.Index);
        switch (nd?.Kind ?? CsKind.Bool)
        {
            case CsKind.Bool:
                // "Bluetooth Connected is connected" says it twice.
                string on = " " + CsNounInfo.BoolLabel(term.Noun, true);
                if (name.EndsWith(on, StringComparison.Ordinal)) name = name[..^on.Length];
                return $"{name}{where} is {CsNounInfo.BoolLabel(term.Noun, term.State).ToLowerInvariant()}";
            case CsKind.Enum:
                return $"{name}{where} is {(term.Op == CsAutoOp.Ne ? "not " : "")}{enumLabel(term.Noun, term.Value)}";
            default:
                var unit = nd!.Unit;
                return $"{name}{where} is {(term.Op == CsAutoOp.Lt ? "below" : "at least")} "
                     + CsWire.FormatValue(CsWire.DecodeValue(term.Value, unit), unit);
        }
    }

    /// <summary>"After 1 s, set Preset" for an action's header.</summary>
    public string Action(CsMacroStep step)
    {
        string noun = CsNounInfo.Name(step.Noun, CsType.Button) + TargetSuffix(step.Noun, step.Targets, step.Index);
        bool list = desc(step.Noun)?.Kind == CsKind.Enum;
        string verb = (CsAction)step.Action switch
        {
            CsAction.Set => $"set {noun}",
            CsAction.Toggle => $"switch {noun} on or off",
            CsAction.Inc => list ? $"select the next {noun}" : $"raise {noun}",
            CsAction.Dec => list ? $"select the previous {noun}" : $"lower {noun}",
            CsAction.Trigger => CsNounInfo.TriggerPhrase(step.Noun),
            _ => noun,
        };
        return step.PreDelay == 0
            ? char.ToUpperInvariant(verb[0]) + verb[1..]
            : $"After {Delay(step.PreDelaySeconds)}, {verb}";
    }

    /// <summary>"3 actions, 1.5 s total".</summary>
    public static string Actions(CsMacro macro)
    {
        int n = macro.StepCount;
        if (n == 0) return "No actions yet.";
        double total = TotalWait(macro);
        string text = n == 1 ? "1 action" : $"{n} actions";
        return total > 0 ? $"{text}, {Delay(total)} total" : text;
    }

    public static double TotalWait(CsMacro macro) => macro.Steps.Take(macro.StepCount).Sum(s => s.PreDelaySeconds);

    public static string Running(CsMacro macro, int step) => $"Running - action {step + 1} of {macro.StepCount}.";

    /// <summary>"When S/PDIF Format is DTS, if Input Source is S/PDIF: 2 actions" for
    /// the card.</summary>
    public string Automation(CsMacro macro, CsAutoTrigger trigger, CsAutomationLive live)
    {
        string Joined(CsAutoTerm[] terms, string word) => string.Join($" {word} ", terms.Where(t => t.IsConfigured).Select(Term));
        string text = Actions(macro);
        var clauses = new List<string>();
        if (trigger.EventCount > 0)
            clauses.Add("When " + Joined(trigger.Events, (trigger.Flags & CsAutoFlags.AllEvents) != 0 ? "and" : "or"));
        if (trigger.ConditionCount > 0 && !trigger.ConditionsUnused)
            clauses.Add((clauses.Count == 0 ? "Only if " : "if ") + Joined(trigger.Conditions, "and"));
        if (clauses.Count > 0) text = $"{string.Join(", ", clauses)}: {CsStatus.Lower(text)}";
        if (!live.HasTrigger) return text;
        if (!text.EndsWith('.')) text += ".";
        if (live.Pending) text += " Waiting to run.";
        string runs = live.Runs switch
        {
            0 => "",
            1 => "once",
            MaxRuns => "at least 255 times",
            _ => $"{live.Runs} times",
        };
        return runs.Length > 0 ? $"{text} Ran {runs} by itself since power-on." : text;
    }

    /// <summary>"Trigger 2: choose at least one channel" for the first part the device
    /// would refuse, or null.</summary>
    public static string? Problem(CsMacro macro, CsAutoTrigger trigger, Func<int, ushort, int, string?> channelProblem)
    {
        foreach (var part in new[] { CsAutoPart.Events, CsAutoPart.Conditions })
        {
            var terms = trigger.Terms(part);
            for (int i = 0; i < terms.Length; i++)
                if (terms[i].IsConfigured && channelProblem(terms[i].Noun, terms[i].Targets, terms[i].Index) is { } p)
                    return $"{(part == CsAutoPart.Events ? "Trigger" : "Condition")} {i + 1}: {CsStatus.Lower(p)}";
        }
        for (int i = 0; i < macro.StepCount; i++)
            if (channelProblem(macro.Steps[i].Noun, macro.Steps[i].Targets, macro.Steps[i].Index) is { } p)
                return $"Action {i + 1}: {CsStatus.Lower(p)}";
        return null;
    }

    /// <summary>The first thing the device reports wrong with an automation it holds,
    /// or null.</summary>
    public static byte? Fault(int index, CsMacro macro, CsAutoTrigger trigger, CsExtStatusPacket? ext, CsAutoStatusPacket? auto)
    {
        if (macro.IsConfigured && ext?.MacroHealth(index) is { } m and not CsStatus.Success) return m;
        if (trigger.IsConfigured && auto?.Status[index] is { } t and not CsStatus.Success) return t;
        return null;
    }

    /// <summary>Seconds in the most readable unit.</summary>
    public static string Delay(double seconds)
    {
        string N(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
        return seconds < 10 ? $"{N(seconds, "0.##")} s"
            : seconds < 60 ? $"{N(seconds, "0.#")} s"
            : $"{N(seconds / 60, "0.#")} min";
    }
}
