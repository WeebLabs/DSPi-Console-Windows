using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests.Live;

public sealed partial class LiveCommandSweepTests
{
    // ── Reply decoding ──

    private int _decodeChecks;

    /// <summary>The app's decode of a reply against a decode of the raw bytes
    /// written here from the client guide. Values compare by their invariant
    /// text (sequences element by element).</summary>
    private void Expect(string label, object? app, object? raw)
    {
        _decodeChecks++;
        if (raw == null || Inv(app) != Inv(raw))
            Fail($"{label}: app decoded {Inv(app)}, raw says {Inv(raw)}");
    }

    private void Plausible(string label, bool ok, string detail)
    {
        _decodeChecks++;
        if (!ok) Fail($"{label}: IMPLAUSIBLE {detail}");
    }

    private static readonly HashSet<VendorAddressKind> DecodeWalkKinds = new()
    {
        VendorAddressKind.Slot, VendorAddressKind.PinOutput, VendorAddressKind.Source,
        VendorAddressKind.I2SPair, VendorAddressKind.CsNoun, VendorAddressKind.Index,
    };

    /// <summary>
    /// Every reply the app decodes: the app's own reader against a decode of the
    /// raw reply written here from the client guide. On the Mac the app side is
    /// what the view model published after its fetch; here it is the
    /// <see cref="DspDevice"/> reader the view model calls (the view model can't
    /// be built in a test). Replies only a window decodes are checked against
    /// the guide's offsets by cross-reading the same value from another command
    /// and by plausibility. Read-only.
    /// </summary>
    [LiveSweepFact(LiveSweep.CommandSweep, "read-only check of the app's reply decoders")]
    public void ReplyDecoding()
    {
        using var board = LiveBoard.Open();
        _d = _local = board.Device;
        var d = _d;
        Log("== Reply decoding");
        if (ReadData(VC.STORE.ALL_PARAMS) is { Length: > 4 } bulk) TakeShape(bulk);
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasGet && DecodeWalkKinds.Contains(i.Address)
                     && Implemented(i.Command, set: false)))
            Walk(info);
        if (!_walked.ContainsKey(VC.OUTPUT.TYPE.Id) && _walked.TryGetValue(VC.OUTPUT.PIN.Id, out var pinOutputs))
            _walked[VC.OUTPUT.TYPE.Id] = pinOutputs;
        int outputs = _shape.Outputs;
        int channels = _shape.Channels;
        int Walked(VendorCommand c, int fallback) => _walked.TryGetValue(c.Id, out var n) ? n : fallback;

        // SYS
        var plat = ReadData(VC.SYS.PLATFORM);
        var platform = d.GetPlatformInfo();
        Expect("PLATFORM platform", platform?.Platform, plat is null ? null : plat[0] switch { 1 => "RP2350", 2 => "STM32H723", _ => "RP2040" });
        Expect("PLATFORM minor", platform?.Version.Minor, plat?[4]);
        Expect("PLATFORM patch", platform?.Version.Patch, plat?[5]);
        Expect("PLATFORM beta", platform?.Version.Beta, plat?[6]);
        var core1 = ReadData(VC.SYS.CORE1_MODE);
        Expect("CORE1_MODE", d.GetCore1Mode(), core1?[0]);
        Plausible("CORE1_MODE is idle or EQ worker (1 is retired)", core1 is { Length: > 0 } && core1[0] is 0 or 2, Hex(core1));
        var sys = ReadData(VC.SYS.SYSTEM_STATUS);
        var sysApp = d.GetSystemStatus();
        Expect("SYSTEM_STATUS rate (u32 @4)", sysApp?.SampleRateHz, U32At(sys, 4));
        Expect("SYSTEM_STATUS clk_sys (u32 @0)", sysApp?.ClockHz, U32At(sys, 0));
        // Voltage, temperature and loads move between two reads: plausibility only.
        Plausible("SYSTEM_STATUS core mV (app)", sysApp?.CoreMillivolts is >= 900 and <= 1400, $"{sysApp?.CoreMillivolts}");
        Plausible("SYSTEM_STATUS rate", U32At(sys, 4) is 44100 or 48000 or 88200 or 96000, $"{U32At(sys, 4)}");
        Plausible("SYSTEM_STATUS clk_sys (u32 @0)", U32At(sys, 0) is >= 100_000_000 and <= 400_000_000, $"{U32At(sys, 0)}");
        Plausible("SYSTEM_STATUS core mV (u16 @8)", U16At(sys, 8) is >= 900 and <= 1400, $"{U16At(sys, 8)}");
        short centi = U16At(sys, 10) is { } c10 ? (short)c10 : (short)0;
        Plausible("SYSTEM_STATUS temperature (i16 @10)", centi is >= 500 and <= 9500, $"{centi} centi-degrees");
        Plausible("SYSTEM_STATUS CPU loads (@12, @13)", sys is { Length: >= 14 } && sys[12] <= 100 && sys[13] <= 100, Hex(sys));

        // MEAS.LEVELS: peaks[channels] u16, cpu0, cpu1, clip u32, active inputs
        var levels = ReadData(VC.MEAS.LEVELS);
        var input = ReadData(VC.INPUT.STATUS);
        Expect("LEVELS length", levels?.Length, channels * 2 + 7);
        int off = channels * 2;
        Expect("LEVELS active inputs vs INPUT.STATUS @1", levels is { } lv && lv.Length > off + 6 ? lv[off + 6] : null, input?[1]);
        Expect("LEVELS active inputs (app)", d.GetStatus()?.ActiveInputChannels, levels is { } l2 && l2.Length > off + 6 ? l2[off + 6] : null);
        Expect("INPUT.STATUS active channels (app)", d.GetInputStatus()?.ActiveChannels, input?[1]);
        Expect("LEVELS clip flags vs MEAS.CLIP_FLAGS", U32At(levels, off + 2), U32At(ReadData(VC.MEAS.CLIP_FLAGS), 0));
        Plausible("LEVELS peaks <= full scale", Enumerable.Range(0, channels).All(i => (U16At(levels, i * 2) ?? 0) <= 32767), Hex(levels));

        // Stats structs.
        var usb = ReadData(VC.SYS.USB_AUDIO_STATUS);
        var usbApp = d.GetUsbAudioStatus();
        Expect("USB_AUDIO_STATUS alt (u8 @12)", usbApp?.AltSetting, usb?[12]);
        Expect("USB_AUDIO_STATUS mounted (u8 @13)", usbApp?.Mounted, usb is { Length: > 13 } ? usb[13] != 0 : null);
        Plausible("USB_AUDIO_STATUS alt (u8 @12)", usb is { Length: > 12 } && usb[12] < 8, Hex(usb));
        Plausible("USB_AUDIO_STATUS mounted (u8 @13) is a flag", usb is { Length: > 13 } && usb[13] <= 1, Hex(usb));
        var pipe = ReadData(VC.SYS.PIPELINE_STATS);
        uint lowest = U32At(pipe, 8) ?? 0;
        Plausible("PIPELINE_STATS lowest prewrite (u32 @8)", lowest == uint.MaxValue || lowest < 100_000, $"{lowest}");
        var tx1 = ReadData(VC.SYS.SPDIF_TX_STATS);
        var buf1 = ReadData(VC.SYS.BUFFER_STATS);
        Thread.Sleep(300);
        var tx2 = ReadData(VC.SYS.SPDIF_TX_STATS);
        var buf2 = ReadData(VC.SYS.BUFFER_STATS);
        Plausible("USB_AUDIO_STATUS packets (u32 @0) only grow", (U32At(ReadData(VC.SYS.USB_AUDIO_STATUS), 0) ?? 0) >= (U32At(usb, 0) ?? 0), Hex(usb));
        Plausible("SPDIF_TX_STATS counters only grow", Enumerable.Range(0, 6).All(i => (U32At(tx2, i * 4) ?? 0) >= (U32At(tx1, i * 4) ?? 0)), $"{Hex(tx1)} / {Hex(tx2)}");
        Plausible("SPDIF_TX_STATS total >= each slot", Enumerable.Range(0, 4).All(i => (U32At(tx2, 4) ?? 0) >= (U32At(tx2, 8 + i * 4) ?? 0)), Hex(tx2));
        if (d.GetSpdifTxStats() is { } txApp && tx2 != null)
            Plausible("SPDIF_TX_STATS (app) total >= each slot", txApp.StarvationPerSlot.All(s => txApp.StarvationTotal >= s), Hex(tx2));
        Plausible("BUFFER_STATS output count (u8 @0)", buf1 is { Length: > 0 } && buf1[0] <= 4, Hex(buf1));
        Plausible("BUFFER_STATS sequence advances (u16 @2)", U16At(buf2, 2) != U16At(buf1, 2), $"{U16At(buf1, 2)} then {U16At(buf2, 2)}");

        // DYN
        var lstat = ReadData(VC.DYN.LIMITER_STATUS);
        var lstatApp = d.GetLimiterStatus();
        Expect("LIMITER_STATUS output count (@3)", lstat?[3], outputs);
        Expect("LIMITER_STATUS output count (app)", lstatApp?.Outputs, lstat?[3]);
        Expect("LIMITER_STATUS lookahead and block (@1, @2)", lstat is { Length: > 2 } ? new[] { lstat[1], lstat[2] } : null, new byte[] { 32, 16 });
        Expect("LIMITER_STATUS lookahead and block (app)", lstatApp is { } ls ? new[] { ls.LookaheadSamples, ls.BlockSamples } : null,
            lstat is { Length: > 2 } ? new[] { (int)lstat[1], lstat[2] } : null);
        Expect("LIMITER_METERS length (u16 per output)", ReadData(VC.DYN.LIMITER_METERS)?.Length, outputs * 2);
        Expect("USER_VOLUME", d.GetUserVolume(), F32At(ReadData(VC.ROUTE.USER_VOLUME)));

        // FX: upmixer (RP2350)
        if (Implemented(VC.FX.UPMIX_CONFIG, set: false) && d.GetUpmixProfile(0) is { } up)
        {
            Expect("UPMIX_CONFIG enable vs UPMIX_ENABLE", up.Enabled, F32At(ReadData(VC.FX.UPMIX_ENABLE)) is { } en ? en != 0 : null);
            Expect("UPMIX_CONFIG centre mode vs UPMIX_CENTER_MODE", (float)up.CenterMode, F32At(ReadData(VC.FX.UPMIX_CENTER_MODE)));
            Expect("UPMIX_CONFIG surround mode vs UPMIX_SURROUND_MODE", (float)up.SurroundMode, F32At(ReadData(VC.FX.UPMIX_SURROUND_MODE)));
            Expect("UPMIX_CONFIG presence vs UPMIX_PRESENCE", up.PresenceDb, F32At(ReadData(VC.FX.UPMIX_PRESENCE)));
            foreach (var (label, value, cmd) in new[]
            {
                ("strength", up.StrengthPct, VC.FX.UPMIX_STRENGTH), ("width", up.CenterWidthPct, VC.FX.UPMIX_CENTER_WIDTH),
                ("threshold", up.ThresholdPct, VC.FX.UPMIX_THRESHOLD), ("attack", up.AttackMs, VC.FX.UPMIX_ATTACK),
                ("release", up.ReleaseMs, VC.FX.UPMIX_RELEASE), ("detector HPF", up.DetectorHpfHz, VC.FX.UPMIX_DET_HPF),
                ("surround delay", up.SurroundDelayMs, VC.FX.UPMIX_SUR_DELAY), ("surround HPF", up.SurroundHpfHz, VC.FX.UPMIX_SUR_HPF),
                ("surround LPF", up.SurroundLpfHz, VC.FX.UPMIX_SUR_LPF), ("decorrelation", up.DecorrPct, VC.FX.UPMIX_DECORR),
            })
                Expect($"UPMIX_CONFIG {label} vs its own command", value, F32At(ReadData(cmd)));
            if (Implemented(VC.FX.UPMIX_CONFIG_EXT, set: false))
            {
                for (int p = 0; p < Upmix.NumProfiles; p++)
                {
                    var prof = d.GetUpmixProfile(p);
                    ushort a = (ushort)p;
                    Expect($"UPMIX_CONFIG_EXT[{p}] source A vs UPMIX_SOURCE_A", (float?)prof?.SrcA, F32At(ReadData(VC.FX.UPMIX_SOURCE_A, a)));
                    Expect($"UPMIX_CONFIG_EXT[{p}] counts vs UPMIX_ACTIVE_COUNTS", (float?)prof?.ActiveCounts, F32At(ReadData(VC.FX.UPMIX_ACTIVE_COUNTS, a)));
                    Expect($"UPMIX_CONFIG_EXT[{p}] route C vs UPMIX_ROUTE", prof?.Routes[Upmix.GenC].ToBytes(),
                        ReadData(VC.FX.UPMIX_ROUTE, (ushort)(p << 8 | Upmix.GenC)));
                }
            }
        }
        if (Implemented(VC.FX.SPATIAL_CONFIG, set: false) && d.GetSpatialConfig() is { } sp)
        {
            Expect("SPATIAL_CONFIG enable vs SPATIAL_ENABLE", sp.Enabled, ReadData(VC.FX.SPATIAL_ENABLE) is { Length: > 0 } se ? se[0] != 0 : null);
            Expect("SPATIAL_CONFIG mode vs SPATIAL_MODE", sp.Mode, ReadData(VC.FX.SPATIAL_MODE)?[0]);
            Expect("SPATIAL_CONFIG pairs vs SPATIAL_PAIRS", sp.PairMask, ReadData(VC.FX.SPATIAL_PAIRS)?[0]);
            foreach (var (label, value, cmd) in new[]
            {
                ("width", sp.WidthPct, VC.FX.SPATIAL_WIDTH), ("bass width", sp.BassWidthPct, VC.FX.SPATIAL_BASS_WIDTH),
                ("shelf", sp.ShelfHz, VC.FX.SPATIAL_SHELF), ("span", sp.SpanDeg, VC.FX.SPATIAL_SPAN),
                ("atten", sp.AttenDb, VC.FX.SPATIAL_ATTEN), ("mid", sp.MidPct, VC.FX.SPATIAL_MID), ("trim", sp.TrimDb, VC.FX.SPATIAL_TRIM),
            })
                Expect($"SPATIAL_CONFIG {label} vs its own command", value, F32At(ReadData(cmd)));
        }
        Expect("SUBHARM_HEADROOM", d.GetSubharmHeadroom(), F32At(ReadData(VC.FX.SUBHARM_HEADROOM)));
        Expect("SUBHARM_SOLO", d.GetSubharmSolo(), ReadData(VC.FX.SUBHARM_SOLO) is { Length: > 0 } so ? so[0] != 0 : null);
        Expect("SUBHARM_METER length", ReadData(VC.FX.SUBHARM_METER)?.Length, outputs * 2);

        // OUTPUT / ROUTE
        for (int o = 0; o < outputs; o++)
            Expect($"OUTPUT_ENABLE[{o}]", d.GetOutputEnable(o), ReadData(VC.ROUTE.OUTPUT_ENABLE, (ushort)o) is { Length: > 0 } oe ? oe[0] != 0 : null);
        for (int i = 0; i < Walked(VC.OUTPUT.PIN, 4); i++)
            Expect($"OUTPUT.PIN[{i}]", d.GetOutputPin(i), ReadData(VC.OUTPUT.PIN, (ushort)i)?[0]);
        for (int s = 0; s < Walked(VC.OUTPUT.TYPE, 4); s++)
        {
            Expect($"OUTPUT.TYPE[{s}]", d.GetOutputType(s) is { } ty ? (byte)ty : null, ReadData(VC.OUTPUT.TYPE, (ushort)s)?[0]);
            Expect($"OUTPUT.PIN_R[{s}]", d.GetOutputPinR(s), ReadData(VC.OUTPUT.PIN_R, (ushort)s)?[0]);
            Expect($"OUTPUT.PWM_LEVEL[{s}]", d.GetPwmLevel(s), ReadData(VC.OUTPUT.PWM_LEVEL, (ushort)s) is { Length: > 0 } pw ? Math.Min(pw[0], (byte)2) : null);
        }
        var lat = ReadData(VC.OUTPUT.LATENCY_STATUS);
        var latApp = d.GetOutputLatencyStatus();
        Expect("LATENCY_STATUS requested id (@0)", latApp?.RequestedId, lat?[0]);
        Expect("LATENCY_STATUS requested id vs OUTPUT.LATENCY", lat?[0], ReadData(VC.OUTPUT.LATENCY)?[0]);
        Expect("LATENCY_STATUS effective us (u16 @2)", latApp?.EffectiveUs, U16At(lat, 2));
        Expect("LATENCY_STATUS option count (@9)", latApp?.OptionCount, lat?[9]);
        if (latApp is { } ls2)
            Expect("LATENCY_OPTIONS ids", d.GetOutputLatencyOptions(ls2.OptionCount)?.Select(x => x.Id).ToArray(),
                ReadData(VC.OUTPUT.LATENCY_OPTIONS) is { } opts
                    ? Enumerable.Range(0, Math.Min(ls2.OptionCount, opts.Length / OutputLatency.OptionSize)).Select(i => opts[i * OutputLatency.OptionSize]).ToArray()
                    : null);
        var dac = ReadData(VC.OUTPUT.DAC_MUTE_CONFIG);
        var dacApp = d.GetDacHwMute();
        Expect("DAC_MUTE_CONFIG enabled/pin/hold", dacApp is { } dm ? new[] { dm.Enabled ? 1 : 0, dm.Pin, dm.HoldMs } : null,
            dac is { Length: >= 6 } ? new[] { (int)dac[0], dac[2], U16At(dac, 4) ?? 0 } : null);
        if (Implemented(VC.OUTPUT.ADAT_TX_STATUS, set: false))
        {
            var adat = d.GetAdatStatus();
            Expect("ADAT_TX_STATUS enabled vs ADAT_TX_ENABLE", adat?.Enabled, ReadData(VC.OUTPUT.ADAT_TX_ENABLE) is { Length: > 0 } ae ? ae[0] != 0 : null);
            Expect("ADAT_TX_STATUS pin vs ADAT_TX_PIN", adat?.Pin, ReadData(VC.OUTPUT.ADAT_TX_PIN)?[0]);
        }

        // INPUT
        Expect("SOURCE", d.GetInputSource() is { } src ? (byte)src : null, ReadData(VC.INPUT.SOURCE)?[0]);
        for (int i = 0; i < Walked(VC.INPUT.SOURCE_NAME, 0); i++)
            Expect($"SOURCE_NAME[{i}]", d.GetInputSourceName(i), Str(ReadData(VC.INPUT.SOURCE_NAME, (ushort)i)));
        Expect("DEVICE_NAME", d.GetDeviceName(), Str(ReadData(VC.SYS.DEVICE_NAME)));
        var spcfg = ReadData(VC.INPUT.SPDIF_RX_CONFIG);
        var spApp = d.GetSpdifInputConfig();
        Expect("SPDIF_RX_CONFIG count (@2) vs SPDIF_RX_COUNT", spApp?.Count, ReadData(VC.INPUT.SPDIF_RX_COUNT)?[0]);
        Expect("SPDIF_RX_CONFIG switch (@1) vs SPDIF_RX_ENABLE", spApp?.Enabled, ReadData(VC.INPUT.SPDIF_RX_ENABLE) is { Length: > 0 } sx ? sx[0] != 0 : null);
        Expect("SPDIF_RX_CONFIG count (@2)", spApp?.Count, spcfg?[2]);
        for (int i = 0; spApp != null && i < spApp.Pins.Length; i++)
        {
            Expect($"SPDIF_RX_CONFIG pin {i} vs SPDIF_RX_PIN[{i}]", spApp.Pins[i], ReadData(VC.INPUT.SPDIF_RX_PIN, (ushort)i)?[0]);
            Expect($"GetSpdifRxPin({i})", d.GetSpdifRxPin(i), ReadData(VC.INPUT.SPDIF_RX_PIN, (ushort)i)?[0]);
        }
        Expect("I2S_RX_ENABLE", d.GetI2sInputEnable(), ReadData(VC.INPUT.I2S_RX_ENABLE) is { Length: > 0 } ie ? ie[0] != 0 : null);
        for (int pair = 0; pair < Walked(VC.INPUT.I2S_RX_PIN, 1); pair++)
            Expect($"I2S_RX_PIN[{pair}]", d.GetI2sRxPin(pair), ReadData(VC.INPUT.I2S_RX_PIN, (ushort)pair)?[0]);
        Expect("I2S_RX_CHANNELS", d.GetI2sInputChannels(), ReadData(VC.INPUT.I2S_RX_CHANNELS)?[0]);
        Expect("I2S_RX_RATE", d.GetInputRate()?.selectedI2sHz, U32At(ReadData(VC.INPUT.I2S_RX_RATE), 0));
        Expect("SYSTEM_STATUS rate via GetInputRate", d.GetInputRate()?.currentHz, U32At(ReadData(VC.SYS.SYSTEM_STATUS), 4));
        Expect("LG_SOUND_SYNC_ENABLE", d.GetLgSoundSyncEnabled(), ReadData(VC.INPUT.LG_SOUND_SYNC_ENABLE) is { Length: > 0 } lg ? lg[0] != 0 : null);
        Expect("LG_SOUND_SYNC_STATUS enabled (@0) vs LG_SOUND_SYNC_ENABLE", d.GetLgSoundSyncStatus()?.Enabled,
            ReadData(VC.INPUT.LG_SOUND_SYNC_ENABLE) is { Length: > 0 } lg2 ? lg2[0] != 0 : null);
        if (Implemented(VC.INPUT.ADAT_RX_STATUS, set: false))
        {
            var adatIn = d.GetAdatInputStatus();
            Expect("ADAT_RX_STATUS enabled vs ADAT_RX_ENABLE", adatIn?.Enabled, ReadData(VC.INPUT.ADAT_RX_ENABLE) is { Length: > 0 } ai ? ai[0] != 0 : null);
            Expect("ADAT_RX_STATUS pin vs ADAT_RX_PIN", adatIn?.Pin, ReadData(VC.INPUT.ADAT_RX_PIN)?[0]);
            Expect("ADAT_RX_STATUS clock mode vs ADAT_RX_CLOCK_MODE", adatIn?.ClockMode, ReadData(VC.INPUT.ADAT_RX_CLOCK_MODE)?[0]);
        }

        // CLOCK
        Expect("I2S_BCK_PIN[0]", d.GetI2SBckPin(0), ReadData(VC.CLOCK.I2S_BCK_PIN, 0)?[0]);
        Expect("I2S_BCK_PIN[1]", d.GetI2SBckPin(1), ReadData(VC.CLOCK.I2S_BCK_PIN, 1)?[0]);
        Expect("MCK_ENABLE", d.GetMckEnable(), ReadData(VC.CLOCK.MCK_ENABLE) is { Length: > 0 } me ? me[0] != 0 : null);
        Expect("MCK_PIN", d.GetMckPin(), ReadData(VC.CLOCK.MCK_PIN)?[0]);
        Expect("MCK_MULTIPLIER", d.GetMckMultiplier(), ReadData(VC.CLOCK.MCK_MULTIPLIER) is { Length: > 0 } mm ? (mm[0] == 1 ? 256 : 128) : null);
        Expect("I2S_CLOCK_MODE", d.GetI2SClockMode(), ReadData(VC.CLOCK.I2S_CLOCK_MODE)?[0]);
        Expect("I2S_CLOCK_PIN_MODE", d.GetI2SClockPinMode(), ReadData(VC.CLOCK.I2S_CLOCK_PIN_MODE)?[0]);

        // XPORT
        var uart = ReadData(VC.XPORT.UART_CONFIG);
        Expect("UART_CONFIG enabled/tx/rx/baud", d.GetUartCtrlConfig() is { } u ? new long[] { u.Enabled ? 1 : 0, u.TxPin, u.RxPin, u.Baud } : null,
            uart is { Length: >= 8 } ? new long[] { uart[0], uart[1], uart[2], U32At(uart, 4) ?? 0 } : null);
        Expect("I2C_CONFIG bytes", d.GetI2cCtrlConfig()?.ToBytes(), ReadData(VC.XPORT.I2C_CONFIG));

        // STORE
        var dir = ReadData(VC.STORE.DIRECTORY);
        var startup = ReadData(VC.STORE.STARTUP);
        var dirApp = d.GetPresetDirectory();
        Expect("DIRECTORY occupied (u16 @0)", dirApp?.OccupiedMask, U16At(dir, 0));
        Expect("DIRECTORY startup mode vs STORE.STARTUP @0", dirApp?.StartupMode, startup?[0]);
        Expect("DIRECTORY startup slot vs STORE.STARTUP @1", dirApp?.StartupSlot, startup?[1]);
        Expect("DIRECTORY startup mode and slot (@2, @3)", dirApp is { } dr ? new[] { dr.StartupMode, dr.StartupSlot } : null,
            dir is { Length: >= 5 } ? new[] { dir[2], dir[3] } : null);
        Expect("DIRECTORY active slot (@4) vs PRESET_ACTIVE", dirApp?.ActiveSlot, ReadData(VC.STORE.PRESET_ACTIVE)?[0]);
        Expect("PRESET_ACTIVE", d.GetActivePreset(), ReadData(VC.STORE.PRESET_ACTIVE) is { Length: > 0 } pa ? (pa[0] == 0xFF ? -1 : pa[0]) : null);
        // The save state moves on its own; compared only when it held still across the app's read.
        var save = ReadData(VC.STORE.SAVE_STATE);
        var saveApp = d.GetSaveState();
        if (Same(save, ReadData(VC.STORE.SAVE_STATE)))
        {
            Expect("SAVE_STATE flags (u16 @0)", saveApp is { } sa ? (ushort)sa.Flags : null, U16At(save, 0));
            Expect("SAVE_STATE last result (@2)", saveApp?.LastResult, save?[2]);
            Expect("SAVE_STATE seconds (@3)", saveApp?.Seconds, save?[3]);
            Expect("SAVE_STATE saves (u32 @4)", saveApp?.Saves, U32At(save, 4));
            Expect("SAVE_STATE pending records (u32 @8)", saveApp?.PendingRecords, U32At(save, 8));
        }
        var policy = ReadData(VC.STORE.SAVE_POLICY);
        Expect("SAVE_POLICY mode and seconds", d.GetSavePolicy() is { } sp0 ? new[] { sp0.WhenSilent ? 1 : 0, sp0.Seconds } : null,
            policy is { Length: >= 2 } ? new[] { (int)policy[0], policy[1] } : null);
        var startVol = ReadData(VC.ROUTE.STARTUP_VOLUME);
        Expect("STARTUP_VOLUME mode (@0)", d.GetStartupVolume()?.Fixed, startVol is { Length: > 0 } ? startVol[0] == 1 : null);
        Expect("STARTUP_VOLUME dB (f32 @1)", d.GetStartupVolume()?.Db, F32At(startVol, 1));
        Expect("PRESET_RECALL", d.GetPresetRecall() is { } recall ? (byte)recall : null, ReadData(VC.STORE.PRESET_RECALL)?[0]);
        var undo = ReadData(VC.STORE.PRESET_UNDO);
        Expect("PRESET_UNDO kind and slot", d.GetPresetUndo() is { } pu ? new[] { pu.IsSave ? 1 : 2, pu.Slot } : new[] { 0 },
            undo is { Length: >= 2 } ? (undo[0] is 1 or 2 ? new[] { (int)undo[0], undo[1] } : new[] { 0 }) : null);
        var temp = ReadData(VC.STORE.TEMPORARY);
        var tempApp = d.GetTemporaryChanges();
        Expect("TEMPORARY limiter outputs (u16 @0)", tempApp?.Limiters, U16At(temp, 0));
        Expect("TEMPORARY latency, LG, automatic runs (@2)", tempApp is { } ta ? new[] { ta.Latency, ta.LgSoundSync, ta.AutomaticRuns } : null,
            temp is { Length: >= 4 } ? new[] { (temp[2] & 1) != 0, (temp[2] & 2) != 0, (temp[2] & 4) != 0 } : null);
        Expect("TEMPORARY by an automation (@3)", tempApp?.ByAutomation, temp is { Length: >= 4 } ? (temp[3] & 1) != 0 : null);
        for (int slot = 0; slot < 10; slot++)
            Expect($"PRESET_NAME[{slot}]", d.GetPresetName(slot), Str(ReadData(VC.STORE.PRESET_NAME, (ushort)slot)));
        for (int wire = 0; wire < channels; wire++)
        {
            int app = ChannelMap.WireToApp(wire, _shape.Inputs);
            if (app < 0) continue;
            Expect($"CHANNEL_NAME[{wire}]", d.GetChannelNameFromDevice(app), Str(ReadData(VC.ROUTE.CHANNEL_NAME, (ushort)wire)));
        }

        // MEAS: RTA caps and centres, generator caps and status
        var caps = ReadData(VC.MEAS.RTA_CAPS);
        var centres = new List<double>();
        for (int chunk = 0; chunk < Walked(VC.MEAS.RTA_BAND_CENTRES, 2); chunk++)
            if (ReadData(VC.MEAS.RTA_BAND_CENTRES, (ushort)chunk) is { } cc)
                centres.AddRange(Enumerable.Range(0, cc.Length / 2).Select(i => (double)BitConverter.ToUInt16(cc, i * 2)));
        Plausible("RTA band centres rise", centres.Zip(centres.Skip(1)).All(z => z.First < z.Second), string.Join(", ", centres));
        Plausible("RTA band centres fit the protocol", centres.Count is > 0 and <= Core.Rta.RtaWire.MaxBands, $"{centres.Count}, caps {Hex(caps)}");
        var siggenCaps = d.GetSiggenCaps();
        Expect("SIGGEN_CAPS type count vs TYPE_DESC addresses", siggenCaps?.TypeCount, _walked.TryGetValue(VC.MEAS.SIGGEN_TYPE_DESC.Id, out var tc) ? tc : null);
        Expect("SIGGEN_STATUS state (@1)", d.GetSiggenStatus() is { } ss ? (byte)ss.State : null, ReadData(VC.MEAS.SIGGEN_STATUS)?[1]);

        // CS
        var csCaps = d.GetCsCaps();
        Expect("CS.CAPS noun count vs NOUN_DESC addresses", csCaps?.NounCount, _walked.TryGetValue(VC.CS.NOUN_DESC.Id, out var nc) ? nc : null);
        if (csCaps != null)
            Expect("CS noun descriptors read", Enumerable.Range(0, csCaps.NounCount).Count(n => d.GetCsNounDesc(n) != null), csCaps.NounCount);
        var cst = ReadData(VC.CS.STATUS);
        var cstApp = d.GetCsStatus();
        Expect("CS.STATUS max bindings (@2)", cstApp?.MaxBindings, cst?[2]);
        for (int slot = 0; slot < CsLimits.MaxBindings; slot++)
        {
            var b = ReadData(VC.CS.BINDING, (ushort)slot);
            var bApp = d.GetCsBinding(slot);
            Expect($"CS.BINDING[{slot}] type/gpio", bApp is { } ba ? new[] { (byte)ba.Type, ba.Gpio0 } : null, b is { Length: > 4 } ? new[] { b[0], b[4] } : null);
            Expect($"CS.BINDING[{slot}] record round trip", bApp?.ToBytes(), b);
            Expect($"CS.SLOT_NAME[{slot}]", d.GetCsName(slot), Str(ReadData(VC.CS.SLOT_NAME, (ushort)slot)));
        }
        for (int sub = 0; sub < CsLimits.MaxIrCommands; sub++)
        {
            var r = ReadData(VC.CS.IR_CMD, (ushort)sub);
            Expect($"CS.IR_CMD[{sub}] proto/code", d.GetCsIrCommand(sub) is { } ir ? new[] { (uint)ir.Proto, ir.Code } : null,
                r is { Length: >= 16 } ? new[] { (uint)r[10], U32At(r, 12) ?? 0 } : null);
        }
        for (int i = 0; i < CsLimits.MaxMacros; i++)
        {
            Expect($"CS.MACRO[{i}] step count (@32)", d.GetCsMacro(i)?.StepCount, ReadData(VC.CS.MACRO, (ushort)i) is { Length: > 32 } mr ? mr[32] : null);
            Expect($"CS.AUTO_TRIGGER[{i}] record round trip", d.GetCsAutoTrigger(i)?.ToBytes(), ReadData(VC.CS.AUTO_TRIGGER, (ushort)i));
        }
        var ext = ReadData(VC.CS.EXT_STATUS);
        var extApp = d.GetCsExtStatus();
        Expect("CS.EXT_STATUS max macros and steps (@0, @1)", extApp is { } ea ? new[] { ea.MaxMacros, ea.MaxMacroSteps } : null,
            ext is { Length: >= 2 } ? new[] { ext[0], ext[1] } : null);
        var auto = ReadData(VC.CS.AUTO_STATUS);
        var autoApp = d.GetCsAutoStatus();
        Expect("CS.AUTO_STATUS max events and conditions (@0, @1)", autoApp is { } aa ? new[] { aa.MaxEvents, aa.MaxConditions } : null,
            auto is { Length: >= 2 } ? new[] { auto[0], auto[1] } : null);
        Expect("CS.AUTO_STATUS armed (@2 bit 0) vs AUTO_ARM", autoApp?.Armed, ReadData(VC.CS.AUTO_ARM) is { Length: > 0 } arm ? arm[0] != 0 : null);
        Expect("CS.AUTO_ARM", d.GetCsAutoArmed(), ReadData(VC.CS.AUTO_ARM) is { Length: > 0 } arm2 ? arm2[0] != 0 : null);
        var dcaps = ReadData(VC.CS.DISPLAY_CAPS);
        var dcfg = ReadData(VC.CS.DISPLAY_CONFIG);
        var dApp = d.GetCsDisplayCfg();
        Expect("DISPLAY_CAPS page slots (@0)", dApp?.MaxPages, dcaps?[0]);
        Expect("DISPLAY_CAPS model count (@1)", dApp?.ModelCount, dcaps?[1]);
        Expect("DISPLAY_CONFIG mode/dwell", dApp is { } da ? new[] { (int)da.Cfg.Mode, da.Cfg.Dwell } : null,
            dcfg is { Length: >= 4 } ? new[] { (int)dcfg[0], U16At(dcfg, 2) ?? 0 } : null);
        for (int i = 0; i < (dApp?.MaxPages ?? 0); i++)
            Expect($"DISPLAY_PAGE[{i}]", d.GetCsDisplayPage(i)?.ToBytes(), ReadData(VC.CS.DISPLAY_PAGE, (ushort)i));
        var aux = ReadData(VC.CS.AUX_ALL);
        var auxApp = d.GetCsAuxStates();
        Expect("AUX_ALL states (16 bytes)", auxApp?.On, aux is { Length: >= 16 } ? aux.Take(16).Select(x => x != 0).ToArray() : null);
        Expect("AUX_ALL levels (16 x u16 @16)", auxApp?.LevelQ8,
            aux is { Length: >= 48 } ? Enumerable.Range(0, 16).Select(i => BitConverter.ToUInt16(aux, 16 + 2 * i)).ToArray() : null);
        Expect("IR_LEARN_STATUS state (@0)", d.CsIrLearnRead() is { } lr ? (byte)lr.State : null, ReadData(VC.CS.IR_LEARN_STATUS)?[0]);

        Log($"  {_decodeChecks} decode checks");
        Finish("reply decoding");
    }
}
