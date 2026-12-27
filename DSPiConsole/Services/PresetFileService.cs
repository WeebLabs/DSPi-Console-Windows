using System.Text.Json;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Settings;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;

namespace DSPiConsole.Services;

/// <summary>Which parts of a document an import should apply.</summary>
public sealed class PresetApplyOptions
{
    /// <summary>EQ, crossover, delays, gains, matrix, the DSP feature blocks and
    /// channel names. Always applied — it is what a preset file is for.</summary>
    public bool AudioProcessing { get; set; } = true;

    /// <summary>The listening volume. Off by default: a document from another
    /// system would otherwise change how loud the room gets on import.</summary>
    public bool VolumeLevels { get; set; }

    /// <summary>The master volume, for a device backup's preset that recalls it.</summary>
    public bool MasterVolume { get; set; }

    /// <summary>The input source.</summary>
    public bool InputSource { get; set; } = true;

    /// <summary>GPIO pin assignments, clocking, ADAT and the S/PDIF & I2S input
    /// wiring, with the limiters, decode settings, LG Sound Sync and DAC mute.
    /// Off by default: these describe a board, not a listening setup.</summary>
    public bool HardwareIo { get; set; }

    /// <summary>With <see cref="HardwareIo"/>: only what a preset with wiring of
    /// its own holds, and none of the device settings.</summary>
    public bool OnlyPresetWiring { get; set; }

    /// <summary>The document replaces the sound as a whole, so channel links it says
    /// nothing about are removed rather than kept, and so is an ADAT input pin.</summary>
    public bool Restoring { get; set; }
}

/// <summary>What an import actually did, so the user is told rather than
/// left to infer it from the UI.</summary>
public sealed class PresetApplyReport
{
    /// <summary>Nothing was applied: another console holds the device lock
    /// (DSPi Link, spec 7.7).</summary>
    public bool LockRefused { get; set; }

    public int ChannelsApplied { get; set; }
    public int BandsApplied { get; set; }
    public int CrossoverBandsApplied { get; set; }
    public int CrosspointsApplied { get; set; }

    /// <summary>Channels in the document that this device does not have.</summary>
    public List<string> MissingChannels { get; } = new();

    /// <summary>Blocks skipped because this firmware/platform lacks the feature,
    /// or because applying them would have conflicted.</summary>
    public List<string> Skipped { get; } = new();

    /// <summary>Writes the device didn't take even after retrying (a stall or
    /// timeout); the app shows the imported value, the device doesn't have it.</summary>
    public List<string> NotWritten { get; } = new();
}

/// <summary>
/// Saves and restores a complete DSP configuration as a file. The document
/// covers what a firmware preset slot covers (see <see cref="PresetDocument"/>);
/// it is applied through the ordinary ViewModel setters rather than a bulk
/// write, so every value goes through the same clamping, platform gating and
/// dirty-tracking as a user edit.
/// </summary>
public static class PresetFileService
{
    public const string FileExtension = ".dspipreset";

    // ── Capture ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Snapshot the current configuration. Reads the ViewModel, which is the
    /// live mirror of the device (kept current by the bulk fetch and the notify
    /// endpoint), so this does not need the bus to be idle.
    /// </summary>
    public static PresetDocument Capture(MainViewModel vm, string? name = null)
    {
        var doc = new PresetDocument
        {
            Meta = new PresetDocumentMeta
            {
                Name = name,
                SavedUtc = DateTimeOffset.UtcNow,
                AppVersion = AppInfo.Version,
                Platform = vm.Platform,
                WireFormatVersion = vm.Device.WireFormatVersion,
                InputChannelCount = vm.NumInputChannels,
                OutputChannelCount = vm.NumOutputChannels,
            },
        };

        // ── Global ──
        var g = doc.Global;
        for (int wireIn = 0; wireIn < g.InputPreampsDb.Length; wireIn++)
            g.InputPreampsDb[wireIn] = vm.InputPreampAt(wireIn);
        g.Bypass = vm.Bypass;
        g.MasterVolumeDb = vm.MasterVolumeDb;
        g.UserVolumeDb = vm.UserVolumeDb;
        g.InputSource = (byte)vm.ActiveInputSource;
        g.LgSoundSyncEnabled = vm.LgSoundSyncEnabled;
        g.Recall = (int)vm.ActivePresetRecall;
        for (int pair = 0; pair < g.InputPairLinked.Length; pair++)
            g.InputPairLinked[pair] = Enumerable.Range(0, ChannelLink.ShownBands)
                .All(band => vm.ChannelLinks.Members(2 * pair, CsLinkSettings.Eq, band) == 3 << (2 * pair));
        g.Links = vm.ChannelLinks.Active.Select(i => PresetLinkBlock.From(vm.ChannelLinks[i], vm.Device.NumInputChannels)).ToList();

        // ── Feature blocks ──
        doc.Loudness = new PresetLoudnessBlock
        {
            Enabled = vm.LoudnessEnabled,
            RefSpl = vm.LoudnessRefSPL,
            IntensityPct = vm.LoudnessIntensity,
            OutputMask = vm.LoudnessOutputMask,
            TrebleEnabled = vm.LoudnessTreble,
        };

        doc.Tone = new PresetToneBlock
        {
            Enabled = vm.ToneEnabled,
            Mode = (int)vm.ToneMode,
            BassDb = vm.ToneBassDb,
            TrebleDb = vm.ToneTrebleDb,
            TiltDb = vm.ToneTiltDb,
            OutputMask = vm.ToneOutputMask,
        };

        doc.Crossfeed = new PresetCrossfeedBlock
        {
            Enabled = vm.CrossfeedEnabled,
            Preset = vm.CrossfeedPreset,
            FreqHz = vm.CrossfeedFreq,
            FeedDb = vm.CrossfeedFeed,
            Itd = vm.CrossfeedItd,
            OutputPairMask = vm.CrossfeedOutputPairMask,
        };

        doc.Leveller = new PresetLevellerBlock
        {
            Enabled = vm.LevellerEnabled,
            Speed = vm.LevellerSpeed,
            Lookahead = vm.LevellerLookahead,
            AmountPct = vm.LevellerAmount,
            MaxGainDb = vm.LevellerMaxGainDb,
            GateDb = vm.LevellerGateDb,
            DetectorMask = vm.LevellerDetectorMask,
            ApplyMask = vm.LevellerApplyMask,
        };

        if (vm.PsybassSupported)
        {
            doc.Psybass = new PresetPsybassBlock
            {
                Enabled = vm.PsybassEnabled,
                CutoffHz = vm.PsybassCutoffHz,
                HarmonicsDb = vm.PsybassHarmonicsDb,
                DriveDb = vm.PsybassDriveDb,
                CharacterPct = vm.PsybassCharacterPct,
                OriginalDb = vm.PsybassOriginalDb,
                OutputMask = vm.PsybassOutputMask,
            };
        }

        if (vm.UpmixSupported)
        {
            var block = PresetUpmixBlock.From(vm.UpmixProfiles[0]);
            block.AdditionalProfiles = vm.UpmixProfiles.Skip(1).Select(PresetUpmixBlock.From).ToList();
            doc.Upmix = block;
        }

        if (vm.SubharmSupported)
        {
            doc.Subharm = new PresetSubharmBlock
            {
                Enabled = vm.SubharmEnabled,
                LowDb = vm.SubharmLowDb,
                HighDb = vm.SubharmHighDb,
                TopDb = vm.SubharmTopDb,
                BoostDb = vm.SubharmBoostDb,
                OutputMask = vm.SubharmOutputMask,
                SelectMode = vm.SubharmSelectMode,
                SelectDepthPct = vm.SubharmSelectDepthPct,
                SelectHoldMs = vm.SubharmSelectHoldMs,
                CeilingDb = vm.SubharmCeilingDb,
                LinkPairs = vm.SubharmLinkPairs,
            };
        }

        if (vm.DecodeConfigSupported)
            doc.Decode = PresetDecodeBlock.From(vm.DecodeConfig);
        if (vm.SpatialSupported)
            doc.Spatial = PresetSpatialBlock.From(vm.Spatial);

        if (vm.TubeSupported)
        {
            doc.Tube = new PresetTubeBlock
            {
                Enabled = vm.TubeEnabled,
                OutputMask = vm.TubeOutputMask,
                TubeType = vm.TubeType,
                DriveDb = vm.TubeDriveDb,
                BiasPct = vm.TubeBiasPct,
                AsymDb = vm.TubeAsymDb,
                HardnessPct = vm.TubeHardnessPct,
                SagPct = vm.TubeSagPct,
                Rectifier = vm.TubeRectifier,
                XfmrEnabled = vm.TubeXfmrEnabled,
                XfmrDamping = vm.TubeXfmrDamping,
                XfmrResHz = vm.TubeXfmrResHz,
                MixPct = vm.TubeMixPct,
                TrimDb = vm.TubeTrimDb,
            };
        }

        // ── Channels ──
        int wireInputs = vm.NumInputChannels;
        foreach (var channel in DeviceChannels(vm))
        {
            int id = (int)channel.Id;
            var block = new PresetChannelBlock
            {
                ChannelId = id,
                Name = vm.GetChannelName(channel),
                IsOutput = channel.IsOutput,
                // The channel delay: an input's own, or an output's output
                // delay, which is also written as OutputDelayMs (as the macOS
                // Console writes them).
                DelayMs = vm.GetPreMatrixDelay(id),
            };

            if (channel.IsOutput)
            {
                int outIndex = vm.GetOutputIndex(id);
                block.GainDb = vm.GetChannelGain(channel);
                block.Muted = outIndex >= 0 && vm.GetOutputMuted(outIndex);
                block.Enabled = outIndex >= 0 && vm.IsOutputEnabled(outIndex);
                block.OutputDelayMs = vm.GetChannelDelay(channel);
                if (outIndex >= 0)
                {
                    block.OutputIndex = outIndex;
                    block.EqChannel = wireInputs + outIndex;
                    if (vm.LimiterSupported && outIndex < vm.LimiterOutputs.Count)
                        block.Limiter = PresetLimiterBlock.From(vm.LimiterOutputs[outIndex]);
                }
            }
            else
            {
                int input = Channel.AllInputs.ToList().FindIndex(c => c.Id == channel.Id);
                if (input >= 0)
                {
                    block.InputIndex = input;
                    block.EqChannel = input;
                }
            }

            foreach (var band in vm.GetFilters(channel))
                block.Eq.Add(PresetBandBlock.From(band));

            if (channel.IsOutput && vm.CrossoverSupported)
            {
                foreach (var band in vm.GetXoverFilters(channel))
                    block.Crossover.Add(PresetBandBlock.From(band));
            }

            doc.Channels.Add(block);
        }

        // ── Matrix ──
        int outputCount = Math.Min(vm.ActiveOutputs.Count, MainViewModel.MatrixMaxOutputs);
        for (int inp = 0; inp < MainViewModel.MatrixMaxInputs; inp++)
        {
            for (int o = 0; o < outputCount; o++)
            {
                doc.Matrix.Add(new PresetCrosspointBlock
                {
                    Input = inp,
                    Output = o,
                    Enabled = vm.GetMatrixRouting(inp, o),
                    Invert = vm.GetMatrixInvert(inp, o),
                    GainDb = vm.GetMatrixGain(inp, o),
                });
            }
        }

        // ── Physical IO ──
        var io = doc.Io;
        // Indexed by pin-output id, one per output slot. Only the ids this
        // board has are filled; the rest stay 0, and the import skips them by
        // the file's platform. Files from before firmware 1.1.7 carry the removed PDM pin
        // after the slots (id 2 on RP2040, 4 on RP2350); nothing reads it.
        foreach (var pinOutput in HardwarePins.AllPinOutputs(vm.Platform))
            if (pinOutput.Id >= 0 && pinOutput.Id < io.OutputPins.Length)
                io.OutputPins[pinOutput.Id] = vm.GetOutputPinValue(pinOutput.Id);
        for (int s = 0; s < io.OutputSlotTypes.Length; s++)
            io.OutputSlotTypes[s] = (byte)vm.GetOutputSlotType(s);
        if (vm.PwmSupported)
        {
            io.OutputPinsR = Enumerable.Range(0, vm.NumOutputSlots).Select(vm.GetOutputPinR).ToArray();
            io.PwmLevels = Enumerable.Range(0, vm.NumOutputSlots).Select(vm.GetPwmLevel).ToArray();
        }

        io.OutputSlotCount = vm.EventualOutputBlock.Count;
        io.OutputsEnabled = vm.OutputSwitchSupported ? vm.EventualOutputBlock.On : null;

        io.I2sBckPin = vm.I2SBckPin;
        io.MckEnabled = vm.MckEnabled;
        io.MckPin = vm.MckPin;
        io.MckMultiplier = vm.MckMultiplier;
        io.I2sClockMode = vm.I2sClockMode;
        io.I2sClockPinMode = vm.I2sClockPinMode;
        io.I2sBckPinSlave = vm.I2sBckPinSlave;

        for (int i = 0; i < io.SpdifRxPins.Length; i++)
            io.SpdifRxPins[i] = vm.SpdifRxPinAt(i);
        io.SpdifRxPin4 = vm.SpdifRxPinAt(3);
        // The block model in its own fields; the old per-input mask is kept
        // for readers that predate it (inputs 2..count while the block is on).
        io.SpdifInputEnabled = vm.SpdifRxEnabled;
        io.SpdifInputCount = vm.SpdifEnabledCount;
        io.I2sInputEnabled = vm.I2sInputEnabled;
        io.SpdifEnabledExt = PresetIoBlock.SpdifMaskFor(vm.SpdifRxEnabled, vm.SpdifEnabledCount);

        for (int pair = 0; pair < io.I2sRxPins.Length; pair++)
            io.I2sRxPins[pair] = vm.I2sRxPinAt(pair);
        io.I2sInputChannels = vm.I2sInputChannels;
        io.I2sInputRateHz = vm.I2sInputRateHz;

        io.AdatEnabled = vm.AdatEnabled;
        io.AdatPin = vm.AdatPin;
        io.AdatInputEnabled = vm.AdatInputEnabled;
        io.AdatInputPin = vm.AdatInputPin;
        io.AdatInputClockMode = vm.AdatInputClockMode;

        if (vm.DacHwMuteSupported)
        {
            var d = vm.DacHwMute;
            io.DacHwMute = new PresetDacHwMuteBlock
            {
                Enabled = d.Enabled,
                ActiveLow = d.ActiveLow,
                Pin = d.Pin,
                HoldMs = d.HoldMs,
                ReleaseMs = d.ReleaseMs,
            };
        }

        return doc;
    }

    /// <summary>The channels this device actually has: the wire input count (not
    /// the currently-streaming count, which follows the input source) plus the
    /// platform's outputs.</summary>
    private static IEnumerable<Channel> DeviceChannels(MainViewModel vm)
    {
        int inputs = Math.Clamp(vm.NumInputChannels, 1, Channel.AllInputs.Count);
        foreach (var ch in Channel.AllInputs.Take(inputs)) yield return ch;
        foreach (var ch in vm.ActiveOutputs) yield return ch;
    }

    // ── Serialization ────────────────────────────────────────────────────────

    public static string Serialize(PresetDocument doc) =>
        JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);

    /// <summary>
    /// Parse a document. Throws <see cref="InvalidDataException"/> with a
    /// user-facing message when the file isn't one of ours or is newer than
    /// this build understands.
    /// </summary>
    public static PresetDocument Deserialize(string json)
    {
        PresetDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<PresetDocument>(json, PresetDocumentJson.ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Not a valid preset file: {ex.Message}");
        }

        if (doc == null)
            throw new InvalidDataException("Not a valid preset file: the file is empty.");

        if (doc.SchemaVersion <= 0 || doc.Channels.Count == 0)
            throw new InvalidDataException("Not a valid preset file: no channel data found.");

        if (doc.SchemaVersion > PresetDocument.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"This preset was written by a newer version of DSPi Console " +
                $"(format {doc.SchemaVersion}, this build reads {PresetDocument.CurrentSchemaVersion}).");
        }

        return doc;
    }

    // ── Apply ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Push a document to the device. Call from the UI thread: the ViewModel
    /// setters raise change notifications. Values for features this firmware
    /// lacks are skipped and named in the report rather than written blindly.
    /// </summary>
    public static async Task<PresetApplyReport> ApplyAsync(
        PresetDocument doc, MainViewModel vm, PresetApplyOptions options,
        IProgress<double>? progress = null)
    {
        // The whole import holds the device lock, so another console's
        // changes can't interleave with it (spec 7.7). A no-op over USB.
        var device = vm.Device;
        if (!await Task.Run(() => device.AcquireLock(Usb.Transport.LinkLockFlow.ApplyingConfiguration)))
            return new PresetApplyReport { LockRefused = true };
        try
        {
            return await ApplyLockedAsync(doc, vm, options, progress);
        }
        finally
        {
            _ = Task.Run(device.ReleaseLock);
        }
    }

    /// <summary>
    /// <see cref="ApplyAsync"/> without taking the device lock, for a caller
    /// that already holds it across several applies (a device backup restore).
    /// Taking it again per document would let another console in between
    /// them. Call from the UI thread, as ApplyAsync.
    /// </summary>
    internal static async Task<PresetApplyReport> ApplyLockedAsync(
        PresetDocument doc, MainViewModel vm, PresetApplyOptions options, IProgress<double>? progress)
    {
        var report = new PresetApplyReport();

        var deviceChannels = DeviceChannels(vm).ToList();
        var deviceIds = new HashSet<int>(deviceChannels.Select(c => (int)c.Id));

        // Built by hand rather than ToDictionary: a hand-edited file with a
        // duplicated channel should apply the last one, not throw.
        var byId = new Dictionary<int, PresetChannelBlock>();
        foreach (var block in doc.Channels)
        {
            int? id = ResolveChannel(vm, doc, block);
            if (id is { } found && deviceIds.Contains(found)) byId[found] = block;
            else report.MissingChannels.Add(block.Name);
        }

        // Work out the total up front so the progress bar doesn't jump.
        int totalSteps = (options.AudioProcessing ? deviceChannels.Count + doc.Matrix.Count + 1 : 0)
                       + (options.HardwareIo ? 1 : 0);
        int step = 0;
        void Tick() => progress?.Report(totalSteps == 0 ? 1.0 : Math.Min(1.0, ++step / (double)totalSteps));

        if (options.AudioProcessing)
        {
            // No links while the channels are written: the device would carry each
            // value on to the linked channels. The file's links come last.
            var links = PresetLinkBlock.Table(doc.Global.Links, doc.Global.InputPairLinked, vm.Device.NumInputChannels,
                vm.ActiveOutputs.Count, options.Restoring ? null : vm.ChannelLinks);
            if (vm.ChannelLinksSupported) vm.SetChannelLinks(ChannelLinkTable.Empty, whole: true);
            await vm.LinkWritesAsync();
            try
            {
                await ApplyChannelsAsync(vm, byId, deviceChannels, SplitDelays(doc), report, Tick);
                var preamps = doc.Global.InputPreampsDb;
                for (int input = 0; input < Math.Clamp(vm.NumInputChannels, 1, preamps.Length); input++)
                    vm.SetInputPreampAt(input, preamps[input]);
            }
            finally
            {
                if (vm.ChannelLinksSupported) vm.SetChannelLinks(links, whole: true);
            }
            await vm.LinkWritesAsync();
            ApplyMatrix(vm, doc, report, Tick);
            await ApplyFeatureBlocksAsync(vm, doc, report, options.InputSource);
            Tick();
        }

        if (options.VolumeLevels) vm.UserVolumeDb = doc.Global.UserVolumeDb;
        if (options.MasterVolume) vm.MasterVolumeDb = doc.Global.MasterVolumeDb;

        if (options.HardwareIo)
        {
            using var undo = vm.NoteHardwareImport();
            await ApplyIoAsync(vm, doc, report, options);
            if (!options.OnlyPresetWiring)
            {
                ApplyLimiters(vm, byId, report);
                await ApplyDecodeAsync(vm, doc, report);
                if (vm.LgSoundSyncSupported) vm.LgSoundSyncEnabled = doc.Global.LgSoundSyncEnabled;
                else if (doc.Global.LgSoundSyncEnabled) report.Skipped.Add("LG Sound Sync (not supported by this firmware)");
            }
            Tick();
        }

        progress?.Report(1.0);
        return report;
    }

    /// <summary>
    /// The app channel a block refers to on this device: by its input or
    /// output index when the file has one (the macOS Console's numbering, and
    /// what newer Windows files write too), else by its Windows channel id.
    /// </summary>
    private static int? ResolveChannel(MainViewModel vm, PresetDocument doc, PresetChannelBlock block)
    {
        if (block.InputIndex is { } input)
            return input >= 0 && input < Channel.AllInputs.Count ? (int)Channel.AllInputs[input].Id : null;
        if (block.OutputIndex is { } output)
            return MapOutputIndex(vm, doc, output) is { } o ? (int)vm.ActiveOutputs[o].Id : null;
        // Older Windows files: a Windows channel id. An output from the other
        // board goes through its output index; ids no output has any more
        // (10, and 6 in an RP2040 file: the removed PDM output) resolve to
        // nothing.
        var fileOutputs = MainViewModel.OutputsForPlatform(doc.Meta.Platform);
        if (block.IsOutput && fileOutputs.Count > 0 && doc.Meta.Platform != vm.Platform)
        {
            int fileIndex = fileOutputs.ToList().FindIndex(c => (int)c.Id == block.ChannelId);
            return fileIndex >= 0 && MapOutputIndex(vm, doc, fileIndex) is { } o2
                ? (int)vm.ActiveOutputs[o2].Id : null;
        }
        return block.ChannelId;
    }

    /// <summary>
    /// A file's output index as this device's, or null if the device has no
    /// such output. Outputs share their indices on both boards (firmware 1.1.7
    /// has no PDM), so this is the index, bounded by the file's board and this
    /// one. A file from before 1.1.7 had the PDM output last (4 on RP2040, 8 on
    /// RP2350): past this board's outputs, it maps to nothing, as on the Mac.
    /// </summary>
    private static int? MapOutputIndex(MainViewModel vm, PresetDocument doc, int fileOutput)
    {
        var fileOutputs = MainViewModel.OutputsForPlatform(doc.Meta.Platform);
        if (fileOutput < 0 || fileOutput >= vm.ActiveOutputs.Count) return null;
        if (fileOutputs.Count > 0 && fileOutput >= fileOutputs.Count) return null;
        return fileOutput;
    }

    /// <summary>A per-output bit mask (bit k = output k) from the file, remapped
    /// to this device's outputs (see <see cref="MapOutputIndex"/>).</summary>
    private static int MapOutputMask(MainViewModel vm, PresetDocument doc, int mask)
    {
        if (MainViewModel.OutputsForPlatform(doc.Meta.Platform).Count == 0 || doc.Meta.Platform == vm.Platform)
            return mask;
        int mapped = 0;
        for (int k = 0; k < 16; k++)
            if ((mask & (1 << k)) != 0 && MapOutputIndex(vm, doc, k) is { } o)
                mapped |= 1 << o;
        return mapped;
    }

    /// <summary>The crossfeed output-pair mask (bit p = S/PDIF pair p) from the
    /// file. The pairs share their indices on both boards, so only pairs this
    /// device lacks are dropped.</summary>
    private static int MapOutputPairMask(MainViewModel vm, PresetDocument doc, int mask)
    {
        if (MainViewModel.OutputsForPlatform(doc.Meta.Platform).Count == 0 || doc.Meta.Platform == vm.Platform)
            return mask;
        int pairs = vm.ActiveOutputs.Count / 2;
        return mask & ((1 << pairs) - 1);
    }

    /// <summary>True when the file carries input delays: it keeps an output's
    /// delay in OutputDelayMs and uses DelayMs as the channel delay, as the
    /// macOS Console and newer Windows files do. Older Windows files held only
    /// the output delay, in DelayMs, and no input delays.</summary>
    private static bool SplitDelays(PresetDocument doc) =>
        doc.Channels.Any(c => c.OutputDelayMs != null || c.EqChannel != null);

    /// <summary>Output limiters, from each output's block. They are device
    /// settings, so they come with the hardware option. Applied gang-safely (see ApplyLimiterSettings).</summary>
    private static void ApplyLimiters(MainViewModel vm, Dictionary<int, PresetChannelBlock> byId, PresetApplyReport report)
    {
        var targets = new Dictionary<int, LimiterOutputSettings>();
        foreach (var (id, block) in byId)
        {
            if (block.Limiter is not { } limiter) continue;
            int output = vm.GetOutputIndex(id);
            if (output >= 0) targets[output] = limiter.ToSettings();
        }
        if (targets.Count == 0) return;
        if (!vm.LimiterSupported)
        {
            report.Skipped.Add("Output limiters (not supported by this firmware)");
            return;
        }
        vm.ApplyLimiterSettings(targets);
    }

    private static async Task ApplyChannelsAsync(
        MainViewModel vm, Dictionary<int, PresetChannelBlock> byId,
        List<Channel> deviceChannels, bool splitDelays, PresetApplyReport report, Action tick)
    {
        // Disable outputs first, then enable.
        foreach (bool enabling in new[] { false, true })
        {
            foreach (var channel in deviceChannels)
            {
                if (!channel.IsOutput) continue;
                if (!byId.TryGetValue((int)channel.Id, out var block)) continue;
                if (block.Enabled != enabling) continue;

                int outIndex = vm.GetOutputIndex((int)channel.Id);
                if (outIndex < 0) continue;
                if (vm.IsOutputEnabled(outIndex) == block.Enabled) continue;

                vm.SetOutputEnabled(outIndex, block.Enabled);
                vm.SetOutputEnableUsb(outIndex, block.Enabled);
            }
        }

        foreach (var channel in deviceChannels)
        {
            int id = (int)channel.Id;
            if (!byId.TryGetValue(id, out var block))
            {
                tick();
                continue;
            }

            // A default name is written as this device's own, or it would count as
            // the user's and no longer follow the source and output types.
            if (!string.IsNullOrWhiteSpace(block.Name))
                vm.SetChannelName(channel, MainViewModel.IsDefaultChannelName(channel, block.Name) ? vm.DefaultChannelName(channel) : block.Name);

            // An output's delay is one value in the firmware (the output-delay
            // SET also sets its channel delay), carried as OutputDelayMs, or as
            // DelayMs in older Windows files. An input's own delay is DelayMs,
            // which only files that keep the two apart carry.
            if (channel.IsOutput)
                vm.SetDelay(id, block.OutputDelayMs ?? block.DelayMs);
            else if (splitDelays)
                vm.SetPreMatrixDelay(id, block.DelayMs);

            if (channel.IsOutput)
            {
                vm.SetChannelGain(id, block.GainDb);
                int outIndex = vm.GetOutputIndex(id);
                if (outIndex >= 0 && vm.GetOutputMuted(outIndex) != block.Muted)
                {
                    vm.SetChannelMute(id, block.Muted);
                }
            }

            // EQ. A document that carries no bands for this channel leaves its
            // EQ alone (same rule as a filter file with no PEQ section); one
            // that carries some flattens the rest, so an imported channel is
            // never a blend of two presets. Bands past this channel's count are
            // dropped (a 12-band source read by a 10-band build).
            if (block.Eq.Count > 0)
            {
                for (int band = 0; band < channel.BandCount; band++)
                {
                    var fp = band < block.Eq.Count
                        ? Sanitize(vm, block.Eq[band].ToFilterParams(), report)
                        : new FilterParams(FilterType.Flat, 1000f, 0.707f, 0f);
                    if (await WithRetry(() => vm.SetFilter(id, band, fp))) report.BandsApplied++;
                    else report.NotWritten.Add($"{block.Name} EQ band {band + 1}");
                }
            }

            if (channel.IsOutput && vm.CrossoverSupported && block.Crossover.Count > 0)
            {
                for (int b = 0; b < CrossoverFilter.MaxXoverBands; b++)
                {
                    var fp = b < block.Crossover.Count
                        ? block.Crossover[b].ToFilterParams()
                        : new FilterParams(FilterType.Flat, 1000f, 0.707f, 0f);
                    if (await WithRetry(() => vm.SetXoverFilter(id, b, fp))) report.CrossoverBandsApplied++;
                    else report.NotWritten.Add($"{block.Name} crossover band {b + 1}");
                }
            }

            report.ChannelsApplied++;
            tick();
        }

        if (!vm.CrossoverSupported && byId.Values.Any(c => c.Crossover.Count > 0))
            report.Skipped.Add("Crossover bands (not supported by this firmware)");
    }

    /// <summary>
    /// Neutralise a band the connected firmware can't represent. A Linkwitz
    /// Transform is sent as an 18-byte SET that pre-V22 firmware doesn't parse,
    /// and a bypass flag on firmware without band bypass would leave the band
    /// audible while the app believed it was muted. Both are reported once.
    /// </summary>
    private static FilterParams Sanitize(MainViewModel vm, FilterParams fp, PresetApplyReport report)
    {
        if (fp.Type == FilterType.LinkwitzTransform && !vm.LinkwitzTransformSupported)
        {
            const string note = "Linkwitz Transform bands (not supported by this firmware) were set to Off";
            if (!report.Skipped.Contains(note)) report.Skipped.Add(note);
            return new FilterParams(FilterType.Flat, 1000f, 0.707f, 0f);
        }

        if (!vm.FilterTypeSupported(fp.Type))
        {
            const string note = "Filter types this firmware can't represent were set to Off";
            if (!report.Skipped.Contains(note)) report.Skipped.Add(note);
            return new FilterParams(FilterType.Flat, 1000f, 0.707f, 0f);
        }

        if (fp.Bypass && !vm.BandBypassSupported)
        {
            const string note = "Per-band bypass (not supported by this firmware) was cleared";
            if (!report.Skipped.Contains(note)) report.Skipped.Add(note);
            fp.Bypass = false;
        }

        return fp;
    }

    /// <summary>A filter write, tried up to three times: a single control
    /// transfer can stall while the device is busy (the filter-file import
    /// retries for the same reason).</summary>
    private static async Task<bool> WithRetry(Func<Task<bool>> write)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (await write()) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static void ApplyMatrix(MainViewModel vm, PresetDocument doc, PresetApplyReport report, Action tick)
    {
        int outputCount = Math.Min(vm.ActiveOutputs.Count, MainViewModel.MatrixMaxOutputs);
        // The board's own input count: 1.1.7 refuses a crosspoint past it.
        int inputCount = Math.Min(vm.NumInputChannels, MainViewModel.MatrixMaxInputs);
        foreach (var cp in doc.Matrix)
        {
            int? output = MapOutputIndex(vm, doc, cp.Output);
            if (cp.Input < 0 || cp.Input >= inputCount ||
                output is not { } o || o >= outputCount)
            {
                tick();
                continue;
            }

            vm.SetMatrixRoute(cp.Input, o, cp.Enabled, cp.GainDb, cp.Invert);
            report.CrosspointsApplied++;
            tick();
        }
    }

    private static async Task ApplyFeatureBlocksAsync(
        MainViewModel vm, PresetDocument doc, PresetApplyReport report, bool selectInput)
    {
        var g = doc.Global;
        vm.Bypass = g.Bypass;

        if (selectInput && vm.InputSourceSupported)
        {
            // Without the hardware IO step the input blocks stay as they are,
            // and the device refuses a source whose block is off.
            var source = (InputSource)g.InputSource;
            if (vm.ActiveInputSource == source) { }
            else if (await vm.CheckInputSourceSelectableAsync(source))
                await vm.SetInputSourceAsync(source);
            else if (WirelessSources.SourceSkip((int)source, vm.InputSourceExists(source)) is { } reason)
                report.Skipped.Add(reason);   // a wireless source has no block in the hardware IO step
            else
                report.Skipped.Add($"Input source {vm.InputSourceTitle((byte)source)} (its input is switched off on this device; "
                                   + "apply Hardware IO too, or turn it on in Settings)");
        }
        else if (selectInput && g.InputSource != (byte)InputSource.Usb)
        {
            report.Skipped.Add("Input source (not supported by this firmware)");
        }

        // Loudness
        vm.LoudnessRefSPL = doc.Loudness.RefSpl;
        vm.LoudnessIntensity = doc.Loudness.IntensityPct;
        if (vm.LoudnessMaskSupported)
            vm.LoudnessOutputMask = MapOutputMask(vm, doc, doc.Loudness.OutputMask);
        vm.LoudnessTreble = doc.Loudness.TrebleEnabled;
        vm.LoudnessEnabled = doc.Loudness.Enabled;

        // Tone
        if (doc.Tone is { } tone)
        {
            vm.ToneMode = tone.Mode is >= 0 and <= (int)ToneMode.Quad34 ? (ToneMode)tone.Mode : ToneMode.Standard;
            vm.SetTone(MainViewModel.ToneKnob.Bass, tone.BassDb);
            vm.SetTone(MainViewModel.ToneKnob.Treble, tone.TrebleDb);
            vm.SetTone(MainViewModel.ToneKnob.Tilt, tone.TiltDb);
            vm.ToneOutputMask = MapOutputMask(vm, doc, tone.OutputMask & 0xFFFF);
            vm.ToneEnabled = tone.Enabled;
        }

        // Crossfeed
        vm.CrossfeedPreset = doc.Crossfeed.Preset;
        vm.CrossfeedFreq = doc.Crossfeed.FreqHz;
        vm.CrossfeedFeed = doc.Crossfeed.FeedDb;
        vm.CrossfeedItd = doc.Crossfeed.Itd;
        if (vm.CrossfeedMaskSupported)
            vm.CrossfeedOutputPairMask = MapOutputPairMask(vm, doc, doc.Crossfeed.OutputPairMask);
        vm.CrossfeedEnabled = doc.Crossfeed.Enabled;

        // Volume leveller
        vm.LevellerSpeed = doc.Leveller.Speed;
        vm.LevellerLookahead = doc.Leveller.Lookahead;
        vm.LevellerAmount = doc.Leveller.AmountPct;
        vm.LevellerMaxGainDb = doc.Leveller.MaxGainDb;
        vm.LevellerGateDb = doc.Leveller.GateDb;
        if (vm.LevellerMasksSupported)
        {
            vm.LevellerDetectorMask = doc.Leveller.DetectorMask;
            vm.LevellerApplyMask = doc.Leveller.ApplyMask;
        }
        vm.LevellerEnabled = doc.Leveller.Enabled;

        // Psychoacoustic bass
        if (doc.Psybass is { } pb)
        {
            if (vm.PsybassSupported)
            {
                vm.PsybassCutoffHz = pb.CutoffHz;
                vm.PsybassHarmonicsDb = pb.HarmonicsDb;
                vm.PsybassDriveDb = pb.DriveDb;
                vm.PsybassCharacterPct = pb.CharacterPct;
                vm.PsybassOriginalDb = pb.OriginalDb;
                vm.PsybassOutputMask = MapOutputMask(vm, doc, pb.OutputMask);
                vm.PsybassEnabled = pb.Enabled;
            }
            else
            {
                report.Skipped.Add("Psychoacoustic bass (not supported by this firmware)");
            }
        }

        // Subharmonic synthesizer
        if (doc.Subharm is { } sb)
        {
            if (vm.SubharmSupported)
            {
                vm.SubharmLowDb = Math.Clamp(sb.LowDb, SubharmLimits.LevelMinDb, SubharmLimits.LevelMaxDb);
                vm.SubharmHighDb = Math.Clamp(sb.HighDb, SubharmLimits.LevelMinDb, SubharmLimits.LevelMaxDb);
                vm.SubharmBoostDb = Math.Clamp(sb.BoostDb, SubharmLimits.BoostMinDb, SubharmLimits.BoostMaxDb);
                vm.SubharmOutputMask = MapOutputMask(vm, doc, sb.OutputMask & 0xFFFF);
                if (vm.SubharmExtendedSupported)
                {
                    vm.SubharmTopDb = Math.Clamp(sb.TopDb, SubharmLimits.LevelMinDb, SubharmLimits.LevelMaxDb);
                    vm.SubharmSelectMode = Math.Clamp(sb.SelectMode, 0, SubharmSelectMode.Max);
                    vm.SubharmSelectDepthPct = Math.Clamp(sb.SelectDepthPct, SubharmLimits.DepthMinPct, SubharmLimits.DepthMaxPct);
                    vm.SubharmSelectHoldMs = Math.Clamp(sb.SelectHoldMs, SubharmLimits.HoldMinMs, SubharmLimits.HoldMaxMs);
                    vm.SubharmCeilingDb = Math.Clamp(sb.CeilingDb, SubharmLimits.CeilingMinDb, SubharmLimits.CeilingMaxDb);
                    vm.SubharmLinkPairs = sb.LinkPairs;
                }
                vm.SubharmEnabled = sb.Enabled;
            }
            else
            {
                report.Skipped.Add("Subharmonic synth (not supported by this firmware)");
            }
        }

        // Tube modeller. The character values go first and the type last: a
        // type loads its own row, and a character write drops the type to
        // Custom, so this order leaves both as the file has them.
        if (doc.Tube is { } tb)
        {
            if (vm.TubeSupported)
            {
                vm.TubeOutputMask = MapOutputMask(vm, doc, tb.OutputMask & 0xFFFF);
                vm.TubeDriveDb = Math.Clamp(tb.DriveDb, TubeLimits.DriveMinDb, TubeLimits.DriveMaxDb);
                vm.TubeBiasPct = Math.Clamp(tb.BiasPct, TubeLimits.BiasMinPct, TubeLimits.BiasMaxPct);
                vm.TubeAsymDb = Math.Clamp(tb.AsymDb, TubeLimits.AsymMinDb, TubeLimits.AsymMaxDb);
                vm.TubeHardnessPct = Math.Clamp(tb.HardnessPct, TubeLimits.HardnessMinPct, TubeLimits.HardnessMaxPct);
                vm.TubeSagPct = Math.Clamp(tb.SagPct, TubeLimits.SagMinPct, TubeLimits.SagMaxPct);
                vm.TubeRectifier = Math.Clamp(tb.Rectifier, 0, TubeLimits.RectifierMax);
                vm.TubeXfmrEnabled = tb.XfmrEnabled;
                vm.TubeXfmrDamping = Math.Clamp(tb.XfmrDamping, TubeLimits.XfmrDampingMin, TubeLimits.XfmrDampingMax);
                vm.TubeXfmrResHz = Math.Clamp(tb.XfmrResHz, TubeLimits.XfmrResMinHz, TubeLimits.XfmrResMaxHz);
                vm.TubeMixPct = Math.Clamp(tb.MixPct, TubeLimits.MixMinPct, TubeLimits.MixMaxPct);
                vm.TubeTrimDb = Math.Clamp(tb.TrimDb, TubeLimits.TrimMinDb, TubeLimits.TrimMaxDb);
                vm.TubeType = Math.Clamp(tb.TubeType, 0, TubeLimits.TypeMax);
                vm.TubeEnabled = tb.Enabled;
            }
            else
            {
                report.Skipped.Add("Tube modeller (not supported by this firmware)");
            }
        }

        // Stereo Spatializer
        if (doc.Spatial is { } sp)
        {
            if (vm.SpatialSupported) vm.ApplySpatialConfig(sp.ToConfig());
            else report.Skipped.Add("Stereo spatializer (not supported by this firmware)");
        }

        // Stereo upmixer
        if (doc.Upmix is { } um)
        {
            if (vm.UpmixSupported)
            {
                var p0 = um.ToProfile();
                if (um.IsV1)
                {
                    // A v1 device routed through matrix rows 0-4; derive the
                    // routes from the document's matrix as the firmware does
                    // for an old preset slot (v2 spec 8.1). Outputs the
                    // document has switched off take no route.
                    var disabledOutputs = doc.Channels
                        .Where(c => c.IsOutput && !c.Enabled && c.OutputIndex is not null)
                        .Select(c => c.OutputIndex!.Value).ToHashSet();
                    p0 = p0 with
                    {
                        Routes = UpmixProfile.MigratedRoutes(doc.Matrix.Select(c =>
                            new UpmixProfile.MigrationCrosspoint(c.Input, c.Output, c.Enabled, c.GainDb, c.Invert)),
                            vm.NumOutputChannels, o => !disabledOutputs.Contains(o)),
                    };
                }
                vm.ApplyUpmixProfile(p0, 0);
                vm.ApplyUpmixProfile(um.AdditionalProfiles?.FirstOrDefault()?.ToProfile() ?? UpmixProfile.Defaults, 1);
            }
            else
            {
                report.Skipped.Add("Stereo upmixer (not supported by this device)");
            }
        }
    }

    /// <summary>AC-3 / DTS decode settings, device settings like the limiters.</summary>
    private static async Task ApplyDecodeAsync(MainViewModel vm, PresetDocument doc, PresetApplyReport report)
    {
        if (doc.Decode is not { } block) return;
        if (!vm.DecodeConfigSupported)
        {
            report.Skipped.Add("AC-3 / DTS decode settings (not supported by this firmware)");
            return;
        }
        var config = block.ToConfig();
        if (config == vm.DecodeConfig) return;
        // The import runs on the UI thread (it awaits each step), which the
        // setter's property notifications need.
        await vm.SetDecodeConfigAsync(config);
    }

    private static async Task ApplyIoAsync(
        MainViewModel vm, PresetDocument doc, PresetApplyReport report, PresetApplyOptions options)
    {
        var io = doc.Io;
        var source = options.InputSource ? (InputSource)doc.Global.InputSource : vm.ActiveInputSource;
        var rejections = new List<string>();

        // Every pin/clock setter issues a blocking control transfer. They
        // marshal their own change notifications, and the Hardware settings
        // page calls them from a background task for exactly this reason:
        // running the block on the UI thread would freeze the window.
        await Task.Run(() => ApplyIoPins(vm, io, doc.Meta.Platform, (byte)source, options.Restoring, rejections));
        report.Skipped.AddRange(rejections);

        // The audio step skipped a source whose input block was off; the blocks
        // are as the file wants them now, so select it after all.
        if (vm.InputSourceSupported && vm.ActiveInputSource != source
            && await vm.CheckInputSourceSelectableAsync(source))
        {
            await vm.SetInputSourceAsync(source);
            report.Skipped.RemoveAll(s => s.StartsWith("Input source ", StringComparison.Ordinal));
        }

        if (!options.OnlyPresetWiring && io.DacHwMute is { } dm)
        {
            if (vm.DacHwMuteSupported)
            {
                await vm.ApplyDacHwMuteAsync(new DacHwMuteConfig
                {
                    Enabled = dm.Enabled,
                    ActiveLow = dm.ActiveLow,
                    Pin = dm.Pin,
                    HoldMs = dm.HoldMs,
                    ReleaseMs = dm.ReleaseMs,
                });
            }
            else
            {
                report.Skipped.Add("External DAC hardware mute (not supported by this firmware)");
            }
        }
    }

    /// <summary>
    /// The file's hardware IO as a target for <see cref="PinIOApply"/>, which
    /// releases, stores, moves and starts in the order firmware 1.1.7 accepts
    /// (a function holds its pins only while it is on, so the old fixed order
    /// was refused part-way). Fields this board lacks stay null and are
    /// reported. Blocks, so call it from a background task.
    /// </summary>
    private static void ApplyIoPins(MainViewModel vm, PresetIoBlock io, string? platform, byte inputSource, bool restoring, List<string> rejections)
    {
        var current = vm.CurrentPinIOConfig();
        var target = new PinIOConfig();
        int slots = current.SlotTypes!.Length;
        // The arrays are as long as the largest board needs. A file from an
        // RP2040 has 0, or the old PDM pin, past its own outputs.
        int fileSlots = MainViewModel.OutputsForPlatform(platform).Count is > 0 and var outputs ? outputs / 2 : slots;

        target.SlotTypes = Enumerable.Range(0, slots)
            .Select(s => s < Math.Min(fileSlots, io.OutputSlotTypes.Length) ? io.OutputSlotTypes[s] : current.SlotTypes[s]).ToArray();
        target.OutputPins = Enumerable.Range(0, slots)
            .Select(s => s < Math.Min(fileSlots, io.OutputPins.Length) ? io.OutputPins[s] : current.OutputPins![s]).ToArray();

        if (current.OutputPinsR is { } curR && io.OutputPinsR is { } pinsR)
            target.OutputPinsR = Enumerable.Range(0, slots).Select(s => s < pinsR.Length ? pinsR[s] : curR[s]).ToArray();
        if (current.PwmLevels is { } curLevels && io.PwmLevels is { } levels)
            target.PwmLevels = Enumerable.Range(0, slots)
                .Select(s => s < levels.Length ? Math.Min(levels[s], MainViewModel.PwmLevelHigh) : curLevels[s]).ToArray();
        if (current.OutputPinsR == null && io.OutputSlotTypes.Take(slots).Any(t => t == (byte)OutputSlotType.Pwm))
            rejections.Add("PWM outputs (not supported by this firmware)");

        if (io.OutputSlotCount is int count) target.OutputCount = Math.Clamp(count, 1, slots);
        if (current.OutputsOn != null) target.OutputsOn = io.OutputsEnabled;
        else if (io.OutputsEnabled == false) rejections.Add("Main outputs off (this device can't switch them off)");

        target.BckPins = vm.I2sClockPinModeSupported
            ? new[] { io.I2sBckPin, io.I2sBckPinSlave }
            : new[] { io.I2sBckPin, current.BckPins![1] };
        if (vm.I2sClockPinModeSupported) target.ClockPinMode = io.I2sClockPinMode;
        if (vm.I2sClockModeSupported) target.ClockMode = io.I2sClockMode;
        target.MckEnabled = io.MckEnabled;
        target.MckPin = io.MckPin;
        target.MckMultiplier = io.MckMultiplier;

        if (current.SpdifPins is { } spdif)
        {
            // A file may carry fewer inputs than the device has (written before
            // the fourth input) or more (newer firmware): the overlap applies.
            target.SpdifPins = Enumerable.Range(0, spdif.Length)
                .Select(i => i < io.SpdifRxPinCount ? io.SpdifRxPinAt(i) : spdif[i]).ToArray();
            target.SpdifEnabled = io.ResolvedSpdifEnabled;
            if (current.SpdifCount != null)
                target.SpdifCount = Math.Min(io.ResolvedSpdifCount, spdif.Length);
            if (io.ResolvedSpdifCount > spdif.Length)
                rejections.Add(spdif.Length == 1
                    ? "Additional S/PDIF inputs (not supported by this firmware)"
                    : $"S/PDIF inputs above {spdif.Length} (not supported by this firmware)");
            target.InputSource = inputSource;
        }

        if (current.I2sRxPins is { } rx)
        {
            target.I2sRxPins = Enumerable.Range(0, rx.Length)
                .Select(p => p < io.I2sRxPins.Length ? io.I2sRxPins[p] : rx[p]).ToArray();
            if (io.I2sInputChannels is 2 or 4 or 6 or 8)
                target.I2sChannels = Math.Min(io.I2sInputChannels, vm.I2sMaxInputChannels);
            target.I2sRate = io.I2sInputRateHz;
            target.I2sEnabled = io.ResolvedI2sEnabled(inputSource);
        }

        if (current.AdatPin != null)
        {
            target.AdatPin = io.AdatPin;
            target.AdatEnabled = io.AdatEnabled;
        }
        else if (io.AdatEnabled)
            rejections.Add("ADAT output (not supported by this device)");

        if (current.AdatInPin != null)
        {
            // A preset file without a pin leaves the board's alone; a backup clears it.
            target.AdatInPin = io.AdatInputPin != PinIO.AdatInputPinUnset || (restoring && !io.AdatInputEnabled) ? io.AdatInputPin : null;
            target.AdatInClockMode = io.AdatInputClockMode;
            target.AdatInEnabled = io.AdatInputEnabled;
        }
        else if (io.AdatInputEnabled)
            rejections.Add("ADAT input (not supported by this device)");

        var (problems, notes) = vm.ApplyPinIO(target);
        rejections.AddRange(problems);
        rejections.AddRange(notes);
    }
}
