using System.Collections.ObjectModel;
using System.Text;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The sound as a preset stores it, for the list of unsaved changes. The device
/// itself says whether there are any.
/// </summary>
public class PresetSnapshot
{
    public float InputPreampLDb;
    public float InputPreampRDb;
    // Preamps of wire inputs 2..7 (RP2350 multichannel inputs).
    public float[] InputPreampExt = new float[6];
    public float MasterVolumeDb;
    public float UserVolumeDb;
    public bool Bypass;
    public ChannelLinkTable Links = ChannelLinkTable.Empty;

    public bool LoudnessEnabled;
    public float LoudnessRefSpl;
    public float LoudnessIntensity;
    public bool LoudnessTreble;

    public bool ToneEnabled;
    public ToneMode ToneMode;
    public int ToneOutputMask;
    public float ToneBassDb, ToneTrebleDb, ToneTiltDb;

    public bool CrossfeedEnabled;
    public int CrossfeedPreset;
    public float CrossfeedFreq;
    public float CrossfeedFeed;
    public bool CrossfeedItd;

    // Multichannel DSP masks (V18/V19/V20). Part of the preset slot: loudness
    // output mask, crossfeed output-pair mask, and the leveller detector/apply
    // channel masks. Captured so mask edits register as preset-dirty.
    public int LoudnessOutputMask;
    public int CrossfeedOutputPairMask;
    public int LevellerDetectorMask;
    public int LevellerApplyMask;

    public Dictionary<int, float> Delays = new();
    // Input channels' own delays (REQ_SET_DELAY), by app channel id. An output's
    // channel delay is its output delay, already in Delays above.
    public Dictionary<int, float> InputDelays = new();
    public bool[,] MatrixRouting = new bool[MainViewModel.MatrixMaxInputs, 9];
    public float[,] MatrixGain = new float[MainViewModel.MatrixMaxInputs, 9];
    public bool[,] MatrixInvert = new bool[MainViewModel.MatrixMaxInputs, 9];

    public Dictionary<int, bool> OutputEnabled = new();
    public bool[] OutputMuted = new bool[9];
    public Dictionary<int, float> OutputGains = new();

    public FilterParams[,] Eq = new FilterParams[ChannelMap.AppChannelCount, 12];

    // Crossover bands (V11+ firmware): 4 per output channel. Master/input rows
    // stay null. Captured so crossover edits register as preset-dirty.
    public FilterParams[,] Xover = new FilterParams[ChannelMap.AppChannelCount, 4];

    public Dictionary<int, string> ChannelNames = new();

    /// <summary>What the preset brings back besides its sound. Input, volumes
    /// and wiring are in the preset only with their bit.</summary>
    public PresetRecall Recall;
    public PinIOConfig? OwnWiring;

    public InputSource InputSource;

    // Stereo upmixer (slot V34): all 14 fields round-trip with the preset.
    // Null when the firmware has no upmixer (pre-V25 / RP2040).
    public UpmixProfile[]? Upmix;

    // Volume leveller core settings (the masks are above).
    public bool LevellerEnabled;
    public float LevellerAmount;
    public int LevellerSpeed;
    public float LevellerMaxGainDb;
    public bool LevellerLookahead;
    public float LevellerGateDb;

    // Psychoacoustic bass (V23, preset slot).
    public bool PsybassEnabled;
    public int PsybassOutputMask;
    public float PsybassCutoffHz;
    public float PsybassHarmonicsDb;
    public float PsybassDriveDb;
    public float PsybassCharacterPct;
    public float PsybassOriginalDb;

    // Subharmonic synthesizer (V29/V30, preset slot). Solo is runtime-only and
    // the headroom is derived, so neither is here.
    public bool SubharmEnabled;
    public int SubharmOutputMask;
    public float SubharmLowDb;
    public float SubharmHighDb;
    public float SubharmTopDb;
    public float SubharmBoostDb;
    public int SubharmSelectMode;
    public float SubharmSelectDepthPct;
    public float SubharmSelectHoldMs;
    public float SubharmCeilingDb;
    public bool SubharmLinkPairs;

    // Stereo Spatializer (V36, preset slot).
    public SpatialConfig Spatial = SpatialConfig.Defaults;

    // Tube modeller (V31, preset slot).
    public bool TubeEnabled;
    public int TubeOutputMask;
    public int TubeType;
    public float TubeDriveDb;
    public float TubeBiasPct;
    public float TubeAsymDb;
    public float TubeHardnessPct;
    public float TubeSagPct;
    public int TubeRectifier;
    public bool TubeXfmrEnabled;
    public float TubeXfmrDamping;
    public float TubeXfmrResHz;
    public float TubeMixPct;
    public float TubeTrimDb;

    /// <summary>
    /// Capture a snapshot from the current ViewModel state.
    /// </summary>
    public static PresetSnapshot Capture(MainViewModel vm)
    {
        var snap = new PresetSnapshot
        {
            InputPreampLDb = vm.InputPreampLDb,
            InputPreampRDb = vm.InputPreampRDb,
            MasterVolumeDb = vm.MasterVolumeDb,
            UserVolumeDb = vm.UserVolumeDb,
            Bypass = vm.Bypass,
            Links = vm.ChannelLinks,
            LoudnessEnabled = vm.LoudnessEnabled,
            LoudnessRefSpl = vm.LoudnessRefSPL,
            LoudnessIntensity = vm.LoudnessIntensity,
            LoudnessTreble = vm.LoudnessTreble,
            ToneEnabled = vm.ToneEnabled,
            ToneMode = vm.ToneMode,
            ToneOutputMask = vm.ToneOutputMask,
            ToneBassDb = vm.ToneBassDb,
            ToneTrebleDb = vm.ToneTrebleDb,
            ToneTiltDb = vm.ToneTiltDb,
            CrossfeedEnabled = vm.CrossfeedEnabled,
            CrossfeedPreset = vm.CrossfeedPreset,
            CrossfeedFreq = vm.CrossfeedFreq,
            CrossfeedFeed = vm.CrossfeedFeed,
            CrossfeedItd = vm.CrossfeedItd,
            LoudnessOutputMask = vm.LoudnessOutputMask,
            CrossfeedOutputPairMask = vm.CrossfeedOutputPairMask,
            LevellerDetectorMask = vm.LevellerDetectorMask,
            LevellerApplyMask = vm.LevellerApplyMask,
        };

        // Delays and gains
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            snap.Delays[id] = vm.GetChannelDelay(ch);
            if (!ch.IsOutput) snap.InputDelays[id] = vm.GetPreMatrixDelay(id);
            if (ch.IsOutput)
                snap.OutputGains[id] = vm.GetChannelGain(ch);
        }

        // Matrix
        var outputs = vm.ActiveOutputs;
        for (int inp = 0; inp < MainViewModel.MatrixMaxInputs; inp++)
        {
            for (int o = 0; o < outputs.Count && o < 9; o++)
            {
                snap.MatrixRouting[inp, o] = vm.GetMatrixRouting(inp, o);
                snap.MatrixGain[inp, o] = vm.GetMatrixGain(inp, o);
                snap.MatrixInvert[inp, o] = vm.GetMatrixInvert(inp, o);
            }
        }

        // Output enabled/muted
        for (int o = 0; o < outputs.Count && o < 9; o++)
        {
            snap.OutputEnabled[o] = vm.IsOutputEnabled(o);
            snap.OutputMuted[o] = vm.GetOutputMuted(o);
        }

        // EQ bands
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            var filters = vm.GetFilters(ch);
            for (int b = 0; b < filters.Count && b < 12; b++)
            {
                snap.Eq[id, b] = filters[b].Clone();
            }
        }

        // Crossover bands (output channels only)
        foreach (var ch in Channel.All)
        {
            if (!ch.IsOutput) continue;
            int id = (int)ch.Id;
            var xbands = vm.GetXoverFilters(ch);
            for (int b = 0; b < xbands.Count && b < 4; b++)
                snap.Xover[id, b] = xbands[b].Clone();
        }

        // Channel names
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            var name = vm.GetChannelName(ch);
            if (name != ch.Name)
                snap.ChannelNames[id] = name;
        }

        snap.Recall = vm.ActivePresetRecall;
        if (vm.ActivePresetRecall.HasFlag(PresetRecall.Wiring))
        {
            snap.OwnWiring = vm.CurrentPinIOConfig();
            snap.OwnWiring.InputSource = null;
        }
        snap.InputSource = vm.ActiveInputSource;

        // Stereo upmixer (slot V34)
        if (vm.UpmixSupported)
            snap.Upmix = vm.UpmixProfiles.ToArray();

        for (int i = 0; i < snap.InputPreampExt.Length; i++)
            snap.InputPreampExt[i] = vm.InputPreampAt(i + 2);

        snap.LevellerEnabled = vm.LevellerEnabled;
        snap.LevellerAmount = vm.LevellerAmount;
        snap.LevellerSpeed = vm.LevellerSpeed;
        snap.LevellerMaxGainDb = vm.LevellerMaxGainDb;
        snap.LevellerLookahead = vm.LevellerLookahead;
        snap.LevellerGateDb = vm.LevellerGateDb;

        snap.PsybassEnabled = vm.PsybassEnabled;
        snap.PsybassOutputMask = vm.PsybassOutputMask;
        snap.PsybassCutoffHz = vm.PsybassCutoffHz;
        snap.PsybassHarmonicsDb = vm.PsybassHarmonicsDb;
        snap.PsybassDriveDb = vm.PsybassDriveDb;
        snap.PsybassCharacterPct = vm.PsybassCharacterPct;
        snap.PsybassOriginalDb = vm.PsybassOriginalDb;

        snap.SubharmEnabled = vm.SubharmEnabled;
        snap.SubharmOutputMask = vm.SubharmOutputMask;
        snap.SubharmLowDb = vm.SubharmLowDb;
        snap.SubharmHighDb = vm.SubharmHighDb;
        snap.SubharmTopDb = vm.SubharmTopDb;
        snap.SubharmBoostDb = vm.SubharmBoostDb;
        snap.SubharmSelectMode = vm.SubharmSelectMode;
        snap.SubharmSelectDepthPct = vm.SubharmSelectDepthPct;
        snap.SubharmSelectHoldMs = vm.SubharmSelectHoldMs;
        snap.SubharmCeilingDb = vm.SubharmCeilingDb;
        snap.SubharmLinkPairs = vm.SubharmLinkPairs;

        snap.Spatial = vm.Spatial;
        snap.TubeEnabled = vm.TubeEnabled;
        snap.TubeOutputMask = vm.TubeOutputMask;
        snap.TubeType = vm.TubeType;
        snap.TubeDriveDb = vm.TubeDriveDb;
        snap.TubeBiasPct = vm.TubeBiasPct;
        snap.TubeAsymDb = vm.TubeAsymDb;
        snap.TubeHardnessPct = vm.TubeHardnessPct;
        snap.TubeSagPct = vm.TubeSagPct;
        snap.TubeRectifier = vm.TubeRectifier;
        snap.TubeXfmrEnabled = vm.TubeXfmrEnabled;
        snap.TubeXfmrDamping = vm.TubeXfmrDamping;
        snap.TubeXfmrResHz = vm.TubeXfmrResHz;
        snap.TubeMixPct = vm.TubeMixPct;
        snap.TubeTrimDb = vm.TubeTrimDb;

        return snap;
    }
}

/// <summary>
/// Computes a human-readable diff between two PresetSnapshots.
/// </summary>
public static class PresetDiff
{
    private const int MaxLines = 15;

    private static string FormatDb(float v) => $"{v:F1} dB";

    /// <summary>Human-readable differences between two upmixer profiles.</summary>
    private static IEnumerable<string> UpmixProfileChanges(UpmixProfile o, UpmixProfile n)
    {
        if (o == n) yield break;
        string[] centre = { "Sinner", "Logician", "Off" };
        string[] sur = { "Off", "Sinner", "Logician" };
        static string Name(string[] names, int v) => v >= 0 && v < names.Length ? names[v] : v.ToString();
        if (o.Enabled != n.Enabled) yield return n.Enabled ? "enabled" : "disabled";
        if (o.CenterMode != n.CenterMode) yield return $"centre mode {Name(centre, o.CenterMode)} → {Name(centre, n.CenterMode)}";
        if (o.SurroundMode != n.SurroundMode) yield return $"surround mode {Name(sur, o.SurroundMode)} → {Name(sur, n.SurroundMode)}";
        foreach (var (label, a, b, unit) in new[]
        {
            ("centre strength", o.StrengthPct, n.StrengthPct, "%"), ("centre width", o.CenterWidthPct, n.CenterWidthPct, "%"),
            ("correlation threshold", o.ThresholdPct, n.ThresholdPct, "%"), ("centre attack", o.AttackMs, n.AttackMs, " ms"),
            ("centre release", o.ReleaseMs, n.ReleaseMs, " ms"), ("detector HPF", o.DetectorHpfHz, n.DetectorHpfHz, " Hz"),
            ("surround delay", o.SurroundDelayMs, n.SurroundDelayMs, " ms"), ("surround HPF", o.SurroundHpfHz, n.SurroundHpfHz, " Hz"),
            ("surround LPF", o.SurroundLpfHz, n.SurroundLpfHz, " Hz"), ("decorrelation", o.DecorrPct, n.DecorrPct, "%"),
            ("centre presence", o.PresenceDb, n.PresenceDb, " dB"), ("back offset", o.BackOffsetMs, n.BackOffsetMs, " ms"),
        })
            if (a != b) yield return $"{label} {FormatVal(a)}{unit} → {FormatVal(b)}{unit}";
        if (o.SrcA != n.SrcA || o.SrcB != n.SrcB) yield return $"sources {o.SrcA + 1}/{o.SrcB + 1} → {n.SrcA + 1}/{n.SrcB + 1}";
        if (o.ActiveCounts != n.ActiveCounts)
            yield return $"input counts {UpmixRules.CountsText(o.ActiveCounts)} → {UpmixRules.CountsText(n.ActiveCounts)}";
        for (int g = 0; g < Math.Min(o.Routes.Length, n.Routes.Length); g++)
            if (o.Routes[g] != n.Routes[g]) yield return $"{Upmix.GenNames[g]} routing changed";
    }

    private static string FormatVal(float v) =>
        v == (int)v && Math.Abs(v) < 100000 ? $"{(int)v}" : $"{v:F1}";

    // Number of enabled S/PDIF inputs from the 3-bit ext enable mask (input 0
    // is always enabled).
    private static bool Differs(float a, float b) => Math.Abs(a - b) > 0.05f;

    private static int Count(params bool[] changed) => changed.Count(c => c);

    private static string Plural(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    // Renders a channel/pair bitmask as a 1-based comma list, e.g. "1,2,5".
    private static string MaskList(int mask)
    {
        var nums = new List<string>();
        for (int i = 0; i < 16; i++)
            if ((mask & (1 << i)) != 0) nums.Add((i + 1).ToString());
        return nums.Count == 0 ? "none" : string.Join(",", nums);
    }

    public static List<string> Diff(PresetSnapshot old, PresetSnapshot cur, MainViewModel vm)
    {
        var changes = new List<string>();

        // Global
        string InputName(int wire) => vm.GetChannelName(Channel.AllInputs[wire]);
        if (Math.Abs(old.InputPreampLDb - cur.InputPreampLDb) > 0.05f)
            changes.Add($"{InputName(0)} preamp: {FormatDb(old.InputPreampLDb)} → {FormatDb(cur.InputPreampLDb)}");
        if (Math.Abs(old.InputPreampRDb - cur.InputPreampRDb) > 0.05f)
            changes.Add($"{InputName(1)} preamp: {FormatDb(old.InputPreampRDb)} → {FormatDb(cur.InputPreampRDb)}");
        for (int i = 0; i < Math.Min(old.InputPreampExt.Length, cur.InputPreampExt.Length); i++)
            if (Math.Abs(old.InputPreampExt[i] - cur.InputPreampExt[i]) > 0.05f)
                changes.Add($"{InputName(i + 2)} preamp: {FormatDb(old.InputPreampExt[i])} → {FormatDb(cur.InputPreampExt[i])}");
        // The volumes and the input are in the preset only if it recalls them.
        string FormatMv(float v) => v <= -127.5f ? "mute" : FormatDb(v);
        if (cur.Recall.HasFlag(PresetRecall.MasterVolume) && Math.Abs(old.MasterVolumeDb - cur.MasterVolumeDb) > 0.05f)
            changes.Add($"Master volume: {FormatMv(old.MasterVolumeDb)} → {FormatMv(cur.MasterVolumeDb)}");
        // The device stores whole decibels.
        if (cur.Recall.HasFlag(PresetRecall.ListeningVolume) && Math.Abs(old.UserVolumeDb - cur.UserVolumeDb) > 0.5f)
            changes.Add($"Listening volume: {FormatDb(old.UserVolumeDb)} → {FormatDb(cur.UserVolumeDb)}");
        if (old.Bypass != cur.Bypass)
            changes.Add($"Master EQ bypass: {(old.Bypass ? "on" : "off")} \u2192 {(cur.Bypass ? "on" : "off")}");

        if (old.Links != cur.Links) changes.Add("Channel links changed");

        // Loudness
        if (old.LoudnessEnabled != cur.LoudnessEnabled)
            changes.Add($"Loudness: {(cur.LoudnessEnabled ? "enabled" : "disabled")}");
        if (Math.Abs(old.LoudnessRefSpl - cur.LoudnessRefSpl) > 0.05f)
            changes.Add($"Loudness ref SPL: {FormatVal(old.LoudnessRefSpl)} \u2192 {FormatVal(cur.LoudnessRefSpl)}");
        if (Math.Abs(old.LoudnessIntensity - cur.LoudnessIntensity) > 0.05f)
            changes.Add($"Loudness intensity: {FormatVal(old.LoudnessIntensity)}% \u2192 {FormatVal(cur.LoudnessIntensity)}%");
        if (old.LoudnessTreble != cur.LoudnessTreble)
            changes.Add($"Loudness treble: {(old.LoudnessTreble ? "On" : "Off")} \u2192 {(cur.LoudnessTreble ? "On" : "Off")}");
        if (old.LoudnessOutputMask != cur.LoudnessOutputMask)
            changes.Add($"Loudness outputs: {MaskList(old.LoudnessOutputMask)} \u2192 {MaskList(cur.LoudnessOutputMask)}");

        // Tone
        if (old.ToneEnabled != cur.ToneEnabled)
            changes.Add($"Tone: {(cur.ToneEnabled ? "enabled" : "disabled")}");
        if (old.ToneMode != cur.ToneMode)
            changes.Add($"Tone mode: {ToneModes.Name(old.ToneMode)} → {ToneModes.Name(cur.ToneMode)}");
        if (old.ToneOutputMask != cur.ToneOutputMask)
            changes.Add($"Tone outputs: {MaskList(old.ToneOutputMask)} → {MaskList(cur.ToneOutputMask)}");
        if (Differs(old.ToneBassDb, cur.ToneBassDb))
        {
            // In Quad 34 the value is a switch position, not a level.
            bool positions = old.ToneMode == ToneMode.Quad34 && cur.ToneMode == ToneMode.Quad34;
            string Bass(float v) => positions ? ToneModes.BassName(v) : FormatDb(v);
            changes.Add($"Tone bass: {Bass(old.ToneBassDb)} → {Bass(cur.ToneBassDb)}");
        }
        if (Differs(old.ToneTrebleDb, cur.ToneTrebleDb))
            changes.Add($"Tone treble: {FormatDb(old.ToneTrebleDb)} → {FormatDb(cur.ToneTrebleDb)}");
        if (Differs(old.ToneTiltDb, cur.ToneTiltDb))
            changes.Add($"Tone tilt: {FormatDb(old.ToneTiltDb)} → {FormatDb(cur.ToneTiltDb)}");

        // Crossfeed
        if (old.CrossfeedEnabled != cur.CrossfeedEnabled)
            changes.Add($"Crossfeed: {(cur.CrossfeedEnabled ? "enabled" : "disabled")}");
        if (old.CrossfeedPreset != cur.CrossfeedPreset)
            changes.Add($"Crossfeed preset: {old.CrossfeedPreset} \u2192 {cur.CrossfeedPreset}");
        if (Math.Abs(old.CrossfeedFreq - cur.CrossfeedFreq) > 0.5f)
            changes.Add($"Crossfeed frequency: {FormatVal(old.CrossfeedFreq)} \u2192 {FormatVal(cur.CrossfeedFreq)} Hz");
        if (Math.Abs(old.CrossfeedFeed - cur.CrossfeedFeed) > 0.05f)
            changes.Add($"Crossfeed feed: {FormatDb(old.CrossfeedFeed)} \u2192 {FormatDb(cur.CrossfeedFeed)}");
        if (old.CrossfeedItd != cur.CrossfeedItd)
            changes.Add($"Crossfeed ITD: {(cur.CrossfeedItd ? "enabled" : "disabled")}");
        if (old.CrossfeedOutputPairMask != cur.CrossfeedOutputPairMask)
            changes.Add($"Crossfeed pairs: {MaskList(old.CrossfeedOutputPairMask)} → {MaskList(cur.CrossfeedOutputPairMask)}");

        // Volume leveller detector / apply channel masks
        if (old.LevellerDetectorMask != cur.LevellerDetectorMask)
            changes.Add($"Leveller detector: {MaskList(old.LevellerDetectorMask)} → {MaskList(cur.LevellerDetectorMask)}");
        if (old.LevellerApplyMask != cur.LevellerApplyMask)
            changes.Add($"Leveller apply: {MaskList(old.LevellerApplyMask)} → {MaskList(cur.LevellerApplyMask)}");

        // Volume leveller
        if (old.LevellerEnabled != cur.LevellerEnabled)
            changes.Add($"Volume leveller: {(cur.LevellerEnabled ? "enabled" : "disabled")}");
        int levellerChanges = Count(
            Differs(old.LevellerAmount, cur.LevellerAmount),
            old.LevellerSpeed != cur.LevellerSpeed,
            Differs(old.LevellerMaxGainDb, cur.LevellerMaxGainDb),
            old.LevellerLookahead != cur.LevellerLookahead,
            Differs(old.LevellerGateDb, cur.LevellerGateDb));
        if (levellerChanges > 0)
            changes.Add(Plural(levellerChanges, "volume leveller setting") + " changed");

        // Psychoacoustic bass
        if (old.PsybassEnabled != cur.PsybassEnabled)
            changes.Add($"Psychoacoustic bass: {(cur.PsybassEnabled ? "enabled" : "disabled")}");
        if (old.PsybassOutputMask != cur.PsybassOutputMask)
            changes.Add($"Psychoacoustic bass outputs: {MaskList(old.PsybassOutputMask)} → {MaskList(cur.PsybassOutputMask)}");
        int psybassChanges = Count(
            Differs(old.PsybassCutoffHz, cur.PsybassCutoffHz),
            Differs(old.PsybassHarmonicsDb, cur.PsybassHarmonicsDb),
            Differs(old.PsybassDriveDb, cur.PsybassDriveDb),
            Differs(old.PsybassCharacterPct, cur.PsybassCharacterPct),
            Differs(old.PsybassOriginalDb, cur.PsybassOriginalDb));
        if (psybassChanges > 0)
            changes.Add(Plural(psybassChanges, "psychoacoustic bass setting") + " changed");

        // Subharmonic synthesizer
        if (old.SubharmEnabled != cur.SubharmEnabled)
            changes.Add($"Subharmonic synth: {(cur.SubharmEnabled ? "enabled" : "disabled")}");
        if (old.SubharmOutputMask != cur.SubharmOutputMask)
            changes.Add($"Subharmonic synth outputs: {MaskList(old.SubharmOutputMask)} → {MaskList(cur.SubharmOutputMask)}");
        int subharmChanges = Count(
            Differs(old.SubharmLowDb, cur.SubharmLowDb),
            Differs(old.SubharmHighDb, cur.SubharmHighDb),
            Differs(old.SubharmTopDb, cur.SubharmTopDb),
            Differs(old.SubharmBoostDb, cur.SubharmBoostDb),
            old.SubharmSelectMode != cur.SubharmSelectMode,
            Differs(old.SubharmSelectDepthPct, cur.SubharmSelectDepthPct),
            Differs(old.SubharmSelectHoldMs, cur.SubharmSelectHoldMs),
            Differs(old.SubharmCeilingDb, cur.SubharmCeilingDb),
            old.SubharmLinkPairs != cur.SubharmLinkPairs);
        if (subharmChanges > 0)
            changes.Add(Plural(subharmChanges, "subharmonic synth setting") + " changed");

        // Stereo Spatializer
        if (old.Spatial != cur.Spatial)
        {
            var (o, n) = (old.Spatial, cur.Spatial);
            string[] modes = { "Width", "Crosstalk Cancellation" };
            if (o.Enabled != n.Enabled) changes.Add($"Stereo Spatializer: {(n.Enabled ? "enabled" : "disabled")}");
            if (o.Mode != n.Mode) changes.Add($"Spatializer mode: {modes[Math.Min(o.Mode, 1)]} → {modes[Math.Min(n.Mode, 1)]}");
            if (o.PairMask != n.PairMask) changes.Add("Spatializer output pairs changed");
            foreach (var (label, a, b, unit) in new[]
            {
                ("width", o.WidthPct, n.WidthPct, "%"), ("bass width", o.BassWidthPct, n.BassWidthPct, "%"),
                ("shelf", o.ShelfHz, n.ShelfHz, " Hz"), ("speaker span", o.SpanDeg, n.SpanDeg, "°"),
                ("attenuation", o.AttenDb, n.AttenDb, " dB"), ("mid amount", o.MidPct, n.MidPct, "%"),
                ("trim", o.TrimDb, n.TrimDb, " dB"),
            })
                if (a != b) changes.Add($"Spatializer {label}: {FormatVal(a)}{unit} → {FormatVal(b)}{unit}");
        }

        // Tube modeller
        if (old.TubeEnabled != cur.TubeEnabled)
            changes.Add($"Tube modeller: {(cur.TubeEnabled ? "enabled" : "disabled")}");
        if (old.TubeOutputMask != cur.TubeOutputMask)
            changes.Add($"Tube modeller outputs: {MaskList(old.TubeOutputMask)} → {MaskList(cur.TubeOutputMask)}");
        if (old.TubeType != cur.TubeType)
            changes.Add($"Tube type: {TubeTables.TypeName(old.TubeType)} → {TubeTables.TypeName(cur.TubeType)}");
        int tubeChanges = Count(
            Differs(old.TubeDriveDb, cur.TubeDriveDb),
            Differs(old.TubeBiasPct, cur.TubeBiasPct),
            Differs(old.TubeAsymDb, cur.TubeAsymDb),
            Differs(old.TubeHardnessPct, cur.TubeHardnessPct),
            Differs(old.TubeSagPct, cur.TubeSagPct),
            old.TubeRectifier != cur.TubeRectifier,
            old.TubeXfmrEnabled != cur.TubeXfmrEnabled,
            Differs(old.TubeXfmrDamping, cur.TubeXfmrDamping),
            Differs(old.TubeXfmrResHz, cur.TubeXfmrResHz),
            Differs(old.TubeMixPct, cur.TubeMixPct),
            Differs(old.TubeTrimDb, cur.TubeTrimDb));
        if (tubeChanges > 0)
            changes.Add(Plural(tubeChanges, "tube modeller setting") + " changed");

        // Stereo upmixer
        if (old.Upmix != null && cur.Upmix != null)
            for (int p = 0; p < Math.Min(old.Upmix.Length, cur.Upmix.Length); p++)
                foreach (var d in UpmixProfileChanges(old.Upmix[p], cur.Upmix[p]))
                    changes.Add($"Upmixer profile {p + 1}: {d}");

        // Channel delays
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            float oldD = old.Delays.TryGetValue(id, out var od) ? od : 0;
            float curD = cur.Delays.TryGetValue(id, out var cd) ? cd : 0;
            if (Math.Abs(oldD - curD) > 0.00005f)
            {
                var name = vm.GetChannelName(ch);
                changes.Add($"{name} delay: {FormatVal(oldD)} ms \u2192 {FormatVal(curD)} ms");
            }
        }

        // Input delays (an output's delay is covered above).
        foreach (var ch in Channel.All)
        {
            if (ch.IsOutput) continue;
            int id = (int)ch.Id;
            float a = old.InputDelays.TryGetValue(id, out var od2) ? od2 : 0;
            float b = cur.InputDelays.TryGetValue(id, out var cd2) ? cd2 : 0;
            if (Math.Abs(a - b) > 0.00005f)
                changes.Add($"{vm.GetChannelName(ch)} delay: {FormatVal(a)} ms \u2192 {FormatVal(b)} ms");
        }

        // Matrix crosspoints
        var outputs = vm.ActiveOutputs;
        int crosspointChanges = 0;
        for (int inp = 0; inp < MainViewModel.MatrixMaxInputs; inp++)
        {
            for (int o = 0; o < outputs.Count && o < 9; o++)
            {
                if (old.MatrixRouting[inp, o] != cur.MatrixRouting[inp, o] ||
                    old.MatrixInvert[inp, o] != cur.MatrixInvert[inp, o] ||
                    Math.Abs(old.MatrixGain[inp, o] - cur.MatrixGain[inp, o]) > 0.005f)
                    crosspointChanges++;
            }
        }
        if (crosspointChanges > 0)
            changes.Add($"{crosspointChanges} crosspoint{(crosspointChanges == 1 ? "" : "s")} changed");

        // Output settings (enabled, muted, gain)
        for (int o = 0; o < outputs.Count && o < 9; o++)
        {
            var name = vm.GetChannelName(outputs[o]);
            bool oldEn = old.OutputEnabled.TryGetValue(o, out var oe) && oe;
            bool curEn = cur.OutputEnabled.TryGetValue(o, out var ce) && ce;
            if (oldEn != curEn)
                changes.Add($"{name}: {(curEn ? "enabled" : "disabled")}");
            if (old.OutputMuted[o] != cur.OutputMuted[o])
                changes.Add($"{name}: {(cur.OutputMuted[o] ? "muted" : "unmuted")}");

            int chId = (int)outputs[o].Id;
            float oldG = old.OutputGains.TryGetValue(chId, out var og) ? og : 0;
            float curG = cur.OutputGains.TryGetValue(chId, out var cg) ? cg : 0;
            if (Math.Abs(oldG - curG) > 0.005f)
                changes.Add($"{name} gain: {FormatDb(oldG)} \u2192 {FormatDb(curG)}");
        }

        // EQ bands per channel
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            int bandChanges = 0;
            for (int b = 0; b < ch.BandCount && b < 12; b++)
            {
                var oldF = old.Eq[id, b];
                var curF = cur.Eq[id, b];
                if (oldF == null && curF == null) continue;
                if (oldF == null || curF == null || !oldF.Equals(curF))
                    bandChanges++;
            }
            if (bandChanges > 0)
            {
                var name = vm.GetChannelName(ch);
                changes.Add($"{bandChanges} band{(bandChanges == 1 ? "" : "s")} changed on {name}");
            }
        }

        // Crossover bands per output channel
        foreach (var ch in Channel.All)
        {
            if (!ch.IsOutput) continue;
            int id = (int)ch.Id;
            int xChanges = 0;
            for (int b = 0; b < 4; b++)
            {
                var oldF = old.Xover[id, b];
                var curF = cur.Xover[id, b];
                if (oldF == null && curF == null) continue;
                if (oldF == null || curF == null || !oldF.Equals(curF))
                    xChanges++;
            }
            if (xChanges > 0)
            {
                var name = vm.GetChannelName(ch);
                changes.Add($"{xChanges} crossover band{(xChanges == 1 ? "" : "s")} changed on {name}");
            }
        }

        // Channel names
        foreach (var ch in Channel.All)
        {
            int id = (int)ch.Id;
            string oldName = old.ChannelNames.TryGetValue(id, out var on) ? on : ch.Name;
            string curName = cur.ChannelNames.TryGetValue(id, out var cn) ? cn : ch.Name;
            // The device renames a channel nobody named when the source or an
            // output type changes: not an edit of this preset.
            if (oldName != curName && !(MainViewModel.IsDefaultChannelName(ch, oldName) && MainViewModel.IsDefaultChannelName(ch, curName)))
                changes.Add($"{oldName} \u2192 {curName}");
        }

        if (cur.Recall.HasFlag(PresetRecall.Input) && old.InputSource != cur.InputSource)
        {
            // The user's source names where set (firmware 1.1.6), else the built-in labels.
            changes.Add($"Input source: {vm.InputSourceTitle(old.InputSource)} → {vm.InputSourceTitle(cur.InputSource)}");
        }
        if (old.Recall != cur.Recall)
            changes.Add("Preset options changed");
        if (old.OwnWiring is { } was && cur.OwnWiring is { } now && !was.Equals(now))
            changes.Add("Inputs, outputs and pins of this preset changed");

        return changes;
    }

    /// <summary>The group a changed value belongs to, by its place in the bulk
    /// image. Null for a device setting.</summary>
    public static string? GroupAt(int offset)
    {
        if (offset >= BulkParamsParser.OffsetPreset) return null;
        string? group = null;
        foreach (var (start, name) in Groups)
        {
            if (start > offset) break;
            group = name;
        }
        return group;
    }

    private static readonly (int Start, string Name)[] Groups =
    {
        (BulkParamsParser.OffsetBypass, "EQ bypass"), (BulkParamsParser.OffsetLoudness, "loudness"),
        (BulkParamsParser.OffsetCrossfeed, "crossfeed"), (BulkParamsParser.OffsetCrosspoints, "the mixer"),
        (BulkParamsParser.OffsetOutputs, "output levels"), (BulkParamsParser.OffsetDelays, "delays"),
        (BulkParamsParser.OffsetPreamp, "input levels"), (BulkParamsParser.OffsetEq, "filters"),
        (BulkParamsParser.OffsetCrossover, "crossovers"), (BulkParamsParser.OffsetChannelNames, "channel names"),
        (BulkParamsParser.OffsetLeveller, "the volume leveller"), (BulkParamsParser.OffsetPsybass, "psychoacoustic bass"),
        (BulkParamsParser.OffsetSubharm, "the subharmonic synthesizer"), (BulkParamsParser.OffsetTube, "the tube modeller"),
        (BulkParamsParser.OffsetSpatial, "the spatializer"), (BulkParamsParser.OffsetUpmix, "the upmixer"),
        (BulkParamsParser.OffsetLinks, "channel links"), (BulkParamsParser.OffsetTone, "tone"),
    };

    /// <summary>
    /// Format a list of changes as a bullet-point summary string.
    /// </summary>
    public static string FormatSummary(List<string> changes)
    {
        if (changes.Count == 0)
            return "No changes detected.";

        var sb = new StringBuilder();
        int shown = Math.Min(changes.Count, MaxLines);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) sb.AppendLine();
            sb.Append("\u2022 ");
            sb.Append(changes[i]);
        }

        int remaining = changes.Count - shown;
        if (remaining > 0)
        {
            sb.AppendLine();
            sb.Append($"...and {remaining} more change{(remaining == 1 ? "" : "s")}");
        }

        return sb.ToString();
    }
}
