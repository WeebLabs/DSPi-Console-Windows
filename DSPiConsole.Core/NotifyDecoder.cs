using System.Globalization;
using System.Text;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core;

/// <summary>
/// One readable line per notification packet from the device's interrupt IN
/// endpoint, for the Interrupt Monitor: the v1 master-volume packet, every v2
/// event, and PARAM_CHANGED resolved to its WireBulkParams field (wire V42,
/// firmware 1.1.7 commands.md 19.3) with the value formatted by type. Port of the macOS
/// Console's InterruptEvent decoder and ParamOffsetDecoder, plus the crossover
/// bands, links, wiring and upmixer fields it does not name.
/// </summary>
public static class NotifyDecoder
{
    // WireBulkParams section offsets (V42): 16 channels, 8 outputs. Core cannot
    // reference the Usb project, so these repeat BulkParamsParser's.
    private const int Channels = 16, OutputCount = 8;
    private const int Bypass = 16, Loudness = 20, Crossfeed = 32, Crosspoints = 48, Outputs = 560, Delays = 656, Preamp = 720, Eq = 752;
    private const int Crossover = 3824, ChannelNames = 4336, Leveller = 4848, Psybass = 4868, Subharm = 4892, Tube = 4928;
    private const int Spatial = 4976, Upmix = 5008, Links = 5168, Tone = 5456, Preset = 5472, Wiring = 5476, InputSource = 5520;
    private const int MasterVolume = 5524, UserVolume = 5540, Lg = 5556, DacMute = 5572, Limiter = 5588, DecodeCfg = 5684;
    private const int UpmixSize = 80, UpmixProfiles = 2, SubharmSize = 36, TubeSize = 48, SpatialSize = 32;
    private const int LimiterOutputSize = 12, LimiterSize = OutputCount * LimiterOutputSize;
    private const int LinkSize = 24, LinkCount = 12, WiringSize = 44, DecodeSize = 8;

    private static readonly string[] InputNames = { "USB", "SPDIF", "I2S", "ADAT", "SPDIF2", "SPDIF3", "SPDIF4", "Bluetooth", "AirPlay", "VBAN" };
    private static readonly string[] LinkSettingNames = { "EQ", "XOVER", "GAIN", "MUTE", "DELAY" };
    private static readonly string[] RecallNames = { "input", "listening volume", "master volume", "own wiring" };
    private static readonly string[] ToneModes = { "Standard", "Quad 33", "Quad 34" };
    private static readonly string[] UpmixRoutes = { "A'", "B'", "C", "SA", "SB", "BA", "BB" };
    private static readonly string[] SaveFlagNames =
    {
        "SOUND", "DEVICE", "REMEMBERED", "SILENCE", "HOLD", "WRITE_FAILED", "CRASH_UNDONE", "PRESETS_REBUILT", "TEMPORARY", "AUTOMATION", "OWN_WIRING",
    };

    /// <summary>The packet, decoded; without a timestamp.</summary>
    public static string Decode(byte[] b)
    {
        if (b.Length == 0) return "(empty)";
        // A 1-byte packet is the IDLE keep-alive.
        if (b.Length < 4) return b[0] == 0 ? "IDLE" : $"? {b.Length}B";
        if (b[0] == 0x02) return DecodeV2(b);
        if (b[0] == 0x01)
        {
            // v1: [0x01, 0, 0, 0, float dB]
            if (b.Length < 8) return Column("v1.MasterVolume", $"(short: {b.Length} bytes)");
            return Column("v1.MasterVolume", Volume(BitConverter.ToSingle(b, 4)));
        }
        return Column($"v1?evt=0x{b[0]:X2}", Hex(b));
    }

    public static string SourceName(byte source) => source switch
    {
        0 => "?", 1 => "HOST", 2 => "BULK", 3 => "PRESET", 4 => "FACTORY", 5 => "GPIO", 6 => "INTERNAL", 7 => "UAC1", 8 => "UART", 9 => "I2C",
        10 => "UDP", 11 => "BLE", 12 => "AUTO",
        _ => $"src=0x{source:X2}",
    };

    private static string Column(string name, string value) => $"{name,-14}  {value}";
    private static string Ev(string s, string name, string value) => $"{s} {name,-29} {value}";

    private static string DecodeV2(byte[] b)
    {
        byte evt = b[1], seq = b[3];
        string s = $"[{seq,3}]";
        switch (evt)
        {
            case 0x02:
            {
                // [ver, evt, flags, seq, off LE, size LE, src, 0, 0, 0, value...]
                if (b.Length < 12) return $"{s} v2.ParamChanged (short: {b.Length} bytes)";
                int offset = b[4] | b[5] << 8, size = b[6] | b[7] << 8;
                var payload = b.AsSpan(12, Math.Min(size, b.Length - 12)).ToArray();
                var (name, value) = Param(offset, size, payload);
                return $"{s} [{SourceName(b[8]),-8}] {name,-32}  {value}";
            }
            case 0x03: return $"{s} v2.BulkInvalidated            source={SourceName(b.Length > 4 ? b[4] : (byte)0)}";
            case 0x04: return $"{s} v2.PresetLoaded                slot={(b.Length > 4 ? b[4] : 0)}";
            case 0x05: return $"{s} v2.InputFormat                 channels={(b.Length > 4 ? b[4] : 0)}";
            case 0x07:
            {
                if (b.Length < 8) return $"{s} v2.SiggenState (short: {b.Length} bytes)";
                string[] states = { "IDLE", "FADE_IN", "RUN", "GAP", "FADE_OUT" };
                string[] reasons = { "-", "HOST", "COMPLETED", "PRESET", "RECONFIG" };
                string state = b[4] < states.Length ? states[b[4]] : $"state={b[4]}";
                string reason = b[5] < reasons.Length ? reasons[b[5]] : $"reason={b[5]}";
                return $"{s} v2.SiggenState                 {state} reason={reason} type={b[6]} ch={(b[7] == 0xFF ? "-" : b[7].ToString())}";
            }
            case 0x0A:
            {
                // 12 bytes: [ver, evt, flags, seq, state, protocol, 0, 0, code LE(4)]
                if (b.Length < 6) return $"{s} v2.IrLearn (short: {b.Length} bytes)";
                if (b[4] != 2) return $"{s} v2.IrLearn                    {(b[4] == 3 ? "TIMEOUT" : $"state={b[4]}")}";
                string[] protocols = { "NONE", "NEC", "RC5", "RC6", "HASH" };
                string protocol = b[5] < protocols.Length ? protocols[b[5]] : $"protocol={b[5]}";
                string code = b.Length >= 12 ? $" code=0x{BitConverter.ToUInt32(b, 8):X8}" : "";
                return $"{s} v2.IrLearn                    DONE {protocol}{code}";
            }
            case 0x08:
                if (b.Length < 8) return $"{s} v2.AdatState (short: {b.Length} bytes)";
                return $"{s} v2.AdatState                   enabled={b[4]} active={b[5]} pin={b[6]}";
            case 0x09:
            {
                // 9 bytes: [ver, evt, flags, seq, state, rate LE(4)]
                if (b.Length < 9) return $"{s} v2.I2sSlaveState (short: {b.Length} bytes)";
                string[] states = { "INACTIVE", "ACQUIRING", "RELOCKING", "LOCKED" };
                string state = b[4] < states.Length ? states[b[4]] : $"state={b[4]}";
                return $"{s} v2.I2sSlaveState              {state} rate={BitConverter.ToUInt32(b, 5)}";
            }
            case 0x0B:
            {
                // 10 bytes: [ver, evt, flags, seq, state, rate LE(4), clock_mode]
                if (b.Length < 10) return $"{s} v2.AdatInputState (short: {b.Length} bytes)";
                string[] states = { "INACTIVE", "ACQUIRING", "SYNCING", "LOCKED", "RELOCKING" };
                string state = b[4] < states.Length ? states[b[4]] : $"state={b[4]}";
                return $"{s} v2.AdatInputState             {state} rate={BitConverter.ToUInt32(b, 5)} mode={(b[9] == 1 ? "slave" : "master")}";
            }
            case 0x0C:
            {
                // 9 bytes: [ver, evt, flags, seq, slot, state, level_q8 LE(2), src]
                if (b.Length < 9) return $"{s} v2.CsAux (short: {b.Length} bytes)";
                double pct = (b[6] | b[7] << 8) / 256.0;
                return $"{s} v2.CsAux                      slot={b[4]} state={b[5]} level={pct.ToString("0.0", CultureInfo.InvariantCulture)}% src={SourceName(b[8])}";
            }
            case 0x0D:
            {
                // 17 bytes: [ver, evt, flags, seq, RtaConfig(12) as applied, src]
                if (b.Length < 17) return $"{s} v2.RtaConfig (short: {b.Length} bytes)";
                return $"{s} [{SourceName(b[16]),-8}] v2.RtaConfig          {Hex(b.AsSpan(4, 12))}";
            }
            case 0x0F:
            case 0x10:
            {
                // 40 bytes: [ver, evt, flags, seq, source_id (0 for the board), src, 0, 0, name[32]]
                string what = evt == 0x0F ? "v2.InputSourceName" : "v2.DeviceName";
                if (b.Length < 40) return $"{s} {what} (short: {b.Length} bytes)";
                string name = Models.DeviceNameText.Decode(b.AsSpan(8, 32));
                string value = name.Length == 0 ? "(cleared)" : $"\"{name}\"";
                // The log keeps the raw source ID: a renamed source's user name is the value.
                string target = evt == 0x0F ? $"source={b[4]} " : "";
                return $"{s} [{SourceName(b[5]),-8}] {what,-22} {target}{value}";
            }
            case 0x0E:
            {
                // 8 bytes: [ver, evt, flags, seq, format, data_type, muted, flags]
                if (b.Length < 8) return $"{s} v2.SpdifFormat (short: {b.Length} bytes)";
                return $"{s} v2.SpdifFormat                format={b[4]} data_type={b[5]} muted={b[6]} flags=0x{b[7]:X2}";
            }
            case 0x11:
                // 8 bytes: [ver, evt, flags, seq, generation LE(4)]
                if (b.Length < 8) return $"{s} v2.PinMapChanged (short: {b.Length} bytes)";
                return $"{s} v2.PinMapChanged              generation={BitConverter.ToUInt32(b, 4)}";
            case 0x12:
                // 8 bytes: [ver, evt, flags, seq, subsystem (0 = Wi-Fi), state, reason, 0]
                if (b.Length < 8) return $"{s} v2.Radio (short: {b.Length} bytes)";
                return Ev(s, "v2.Radio", $"subsystem={(b[4] == 0 ? "Wi-Fi" : b[4].ToString())} state={b[5]} reason={b[6]}");
            case 0x13:
                // 8 bytes: [ver, evt, flags, seq, link flags, play state, moved, return input (0xFF none)]
                if (b.Length < 8) return $"{s} v2.BtState (short: {b.Length} bytes)";
                return Ev(s, "v2.BtState", $"link=0x{b[4]:X2} play={b[5]} moved=0x{b[6]:X2} return={(b[7] == 0xFF ? "-" : InputName(b[7]))}");
            case 0x14:
                // 8 bytes: [ver, evt, flags, seq, text change count, 0, 0, 0]
                if (b.Length < 8) return $"{s} v2.BtNowPlaying (short: {b.Length} bytes)";
                return Ev(s, "v2.BtNowPlaying", $"text_changes={b[4]}");
            case 0x15:
            {
                // 8 bytes: [ver, evt, flags, seq, AAC endpoint on, configured codec, 0, 0]
                if (b.Length < 8) return $"{s} v2.BtAac (short: {b.Length} bytes)";
                string codec = b[5] switch { 0 => "SBC", 1 => "AAC", 2 => "aptX HD", 3 => "aptX", 0xFF => "none", var c => $"codec={c}" };
                return Ev(s, "v2.BtAac", $"aac={(b[4] != 0 ? "on" : "off")} configured={codec}");
            }
            case 0x16:
            {
                // 8 bytes: [ver, evt, flags, seq, valid u16, selectable u16]; bit n is input source n
                if (b.Length < 8) return $"{s} v2.InputSources (short: {b.Length} bytes)";
                int valid = b[4] | b[5] << 8, selectable = b[6] | b[7] << 8;
                return Ev(s, "v2.InputSources", $"valid=0x{valid:X4} ({FlagNames(valid, InputNames)}) selectable=0x{selectable:X4} ({FlagNames(selectable, InputNames)})");
            }
            case 0x17:
            {
                // 8 bytes: [ver, evt, flags, seq, automation, reason, event term (0xFF none), 0]
                if (b.Length < 8) return $"{s} v2.CsAutomation (short: {b.Length} bytes)";
                string[] reasons = { "?", "STARTED", "TRIPPED", "CONDITION_FALSE", "EVENT_ENDED", "MANUAL_REFUSED" };
                string reason = b[5] < reasons.Length ? reasons[b[5]] : $"reason={b[5]}";
                return Ev(s, "v2.CsAutomation", $"automation={b[4]} {reason} event={(b[6] == 0xFF ? "-" : b[6].ToString())}");
            }
            case 0x18:
            {
                // 8 bytes: [ver, evt, flags, seq, flags u16, seconds (0xFF at silence), last result]
                if (b.Length < 8) return $"{s} v2.SaveState (short: {b.Length} bytes)";
                int flags = b[4] | b[5] << 8;
                string wait = b[6] == 0xFF ? "silence" : $"{b[6]}s";
                string last = b[7] switch { 0 => "0 (ok)", 3 => "3 (CRC)", 4 => "4 (write failed)", 5 => "5 (busy)", var r => r.ToString() };
                return Ev(s, "v2.SaveState", $"flags=0x{flags:X4} ({FlagNames(flags, SaveFlagNames)}) wait={wait} last={last}");
            }
            default: return $"{s} v2?evt=0x{evt:X2}  {Hex(b.AsSpan(4))}";
        }
    }

    private static bool In(int off, int start, int len) => off >= start && off < start + len;

    /// <summary>A WireBulkParams offset as its field name and formatted value.
    /// Unknown offsets fall back to the offset and a hex dump.</summary>
    public static (string Name, string Value) Param(int off, int sz, byte[] p)
    {
        if (off < 16) return ($"header+0x{off:X2}", Hex(p));
        if (off == Bypass) return ("bypass.bypass", B(p));

        switch (off - Loudness)
        {
            case 0: return ("loudness.enabled", B(p));
            case 1: return ("loudness.treble", B(p));
            case 2: return ("loudness.output_mask", Hex(p));
            case 4: return ("loudness.ref_spl", F(p, " dB SPL"));
            case 8: return ("loudness.intensity_pct", F(p, "%"));
        }
        switch (off - Crossfeed)
        {
            case 0: return ("crossfeed.enabled", B(p));
            case 1: return ("crossfeed.preset", U(p));
            case 2: return ("crossfeed.itd_enabled", B(p));
            case 3: return ("crossfeed.output_pair_mask", Hex(p));
            case 4: return ("crossfeed.custom_fc", F(p, " Hz"));
            case 8: return ("crossfeed.custom_feed_db", F(p, " dB"));
        }

        if (In(off, Crosspoints, 8 * OutputCount * 8))
        {
            int rel = off - Crosspoints, idx = rel / 8, sub = rel % 8, input = idx / OutputCount, output = idx % OutputCount;
            if (sub == 0 && sz == 8 && p.Length >= 8)
                return ($"crosspoints[{input}][{output}]",
                    $"en={(p[0] != 0 ? 1 : 0)} inv={(p[1] != 0 ? 1 : 0)} {BitConverter.ToSingle(p, 4).ToString("+0.00;-0.00", CultureInfo.InvariantCulture),6} dB");
            return ($"crosspoints[{input}][{output}]+0x{sub:X}", Hex(p));
        }

        if (In(off, Outputs, OutputCount * 12))
        {
            int idx = (off - Outputs) / 12;
            return ((off - Outputs) % 12) switch
            {
                0 => ($"outputs[{idx}].enabled", B(p)),
                1 => ($"outputs[{idx}].mute", B(p)),
                4 => ($"outputs[{idx}].gain_db", F(p, " dB")),
                8 => ($"outputs[{idx}].delay_ms", F(p, " ms")),
                var sub => ($"outputs[{idx}]+0x{sub:X}", Hex(p)),
            };
        }

        if (In(off, Delays, Channels * 4) && (off - Delays) % 4 == 0 && sz == 4)
            return ($"delays.delay_ms[{(off - Delays) / 4}]", F(p, " ms"));
        if (In(off, Preamp, 8 * 4) && (off - Preamp) % 4 == 0 && sz == 4)
            return ($"preamp.preamp_db[{(off - Preamp) / 4}]", F(p, " dB"));

        if (In(off, Eq, Channels * 12 * 16)) return Band("eq", off - Eq, 12, sz, p);
        // Crossover bands: 8 outputs x 4 bands x 16 bytes; the first index is an output.
        if (In(off, Crossover, OutputCount * 4 * 16)) return Band("crossover", off - Crossover, 4, sz, p);

        if (In(off, ChannelNames, Channels * 32) && (off - ChannelNames) % 32 == 0 && sz == 32)
            return ($"channel_names[{(off - ChannelNames) / 32}]", Str(p));

        switch (off - Leveller)
        {
            case 0: return ("leveller.enabled", B(p));
            case 1: return ("leveller.speed", U(p));
            case 2: return ("leveller.lookahead", B(p));
            case 4: return ("leveller.amount", F(p, "%"));
            case 8: return ("leveller.max_gain_db", F(p, " dB"));
            case 12: return ("leveller.gate_threshold_db", F(p, " dB"));
            case 16: return ("leveller.detector_mask", Hex(p));
            case 17: return ("leveller.apply_mask", Hex(p));
        }

        if (In(off, Psybass, 24))
            switch (off - Psybass)
            {
                case 0: return ("psybass.enabled", B(p));
                case 2: return ("psybass.output_mask", Hex(p));
                case 4: return ("psybass.cutoff_hz", F(p, " Hz"));
                case 8: return ("psybass.harmonics_db", F(p, " dB"));
                case 12: return ("psybass.drive_db", F(p, " dB"));
                case 16: return ("psybass.character_pct", F(p, "%"));
                case 20: return ("psybass.original_db", F(p, " dB"));
            }

        // Subharm has no wire offset for solo, so it never appears here.
        if (In(off, Subharm, SubharmSize))
            switch (off - Subharm)
            {
                case 0: return ("subharm.enabled", B(p));
                case 2: return ("subharm.output_mask", Hex(p));
                case 4: return ("subharm.low_db", F(p, " dB"));
                case 8: return ("subharm.high_db", F(p, " dB"));
                case 12: return ("subharm.boost_db", F(p, " dB"));
                case 16: return ("subharm.top_db", F(p, " dB"));
                case 20: return ("subharm.select_depth", F(p, "%"));
                case 24: return ("subharm.select_hold_ms", F(p, " ms"));
                case 28: return ("subharm.ceiling_db", F(p, " dBFS"));
                case 32: return ("subharm.select_mode", Hex(p));
                case 33: return ("subharm.link_pairs", B(p));
            }

        if (In(off, Tube, TubeSize))
            switch (off - Tube)
            {
                case 0: return ("tube.enabled", B(p));
                case 1: return ("tube.tube_type", TubeTables.TypeName(Byte(p)));
                case 2: return ("tube.rectifier", TubeTables.RectifierName(Byte(p)));
                case 3: return ("tube.xfmr_enabled", B(p));
                case 4: return ("tube.output_mask", Hex(p));
                case 8: return ("tube.drive_db", F(p, " dB"));
                case 12: return ("tube.bias_pct", F(p, "%"));
                case 16: return ("tube.asym_db", F(p, " dB"));
                case 20: return ("tube.hardness_pct", F(p, "%"));
                case 24: return ("tube.sag_pct", F(p, "%"));
                case 28: return ("tube.xfmr_damping", F(p, ""));
                case 32: return ("tube.xfmr_res_hz", F(p, " Hz"));
                case 36: return ("tube.mix_pct", F(p, "%"));
                case 40: return ("tube.trim_db", F(p, " dB"));
            }

        if (In(off, Spatial, SpatialSize))
            switch (off - Spatial)
            {
                case 0: return ("spatial.enabled", B(p));
                case 1: return ("spatial.mode", Named(Byte(p), "width", "crosstalk cancellation"));
                case 2: return ("spatial.pair_mask", Hex(p));
                case 4: return ("spatial.width_pct", F(p, "%"));
                case 8: return ("spatial.bass_width_pct", F(p, "%"));
                case 12: return ("spatial.shelf_hz", F(p, " Hz"));
                case 16: return ("spatial.span_deg", F(p, " deg"));
                case 20: return ("spatial.atten_db", F(p, " dB"));
                case 24: return ("spatial.mid_pct", F(p, "%"));
                case 28: return ("spatial.trim_db", F(p, " dB"));
            }

        // Two profiles of 80 bytes: the 44-byte config, then the 36-byte extension.
        if (In(off, Upmix, UpmixProfiles * UpmixSize))
        {
            int rel = off - Upmix, prof = rel / UpmixSize, f = rel % UpmixSize;
            string n = $"upmix[{prof}].";
            switch (f)
            {
                case 0: return (n + "enabled", B(p));
                case 1: return (n + "center_mode", Named(Byte(p), "Passive", "Adaptive", "Off"));
                case 2: return (n + "surround_mode", Named(Byte(p), "Off", "Passive", "Adaptive"));
                case 3: return (n + "presence", p.Length > 0 ? ((sbyte)p[0] / 2f).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " dB" : "(empty)");
                case 4: return (n + "strength_pct", F(p, "%"));
                case 8: return (n + "center_width_pct", F(p, "%"));
                case 12: return (n + "corr_threshold_pct", F(p, "%"));
                case 16: return (n + "attack_ms", F(p, " ms"));
                case 20: return (n + "release_ms", F(p, " ms"));
                case 24: return (n + "detector_hpf_hz", F(p, " Hz"));
                case 28: return (n + "surround_delay_ms", F(p, " ms"));
                case 32: return (n + "surround_hpf_hz", F(p, " Hz"));
                case 36: return (n + "surround_lpf_hz", F(p, " Hz"));
                case 40: return (n + "decorr_pct", F(p, "%"));
                case 44: return (n + "src_a", U(p));
                case 45: return (n + "src_b", U(p));
                case 46: return (n + "active_counts", Hex(p));
                case 48: return (n + "back_offset_ms", F(p, " ms"));
            }
            // Seven routes of 4 bytes: u16 out_mask, i8 trim in half dB, u8 flags (bit 0 polarity invert).
            if (f >= 52 && (f - 52) % 4 == 0 && sz == 4 && p.Length >= 4)
                return ($"{n}routes[{UpmixRoutes[(f - 52) / 4]}]",
                    $"mask=0x{BitConverter.ToUInt16(p, 0):X4} trim={((sbyte)p[2] / 2f).ToString("+0.0;-0.0", CultureInfo.InvariantCulture)} dB invert={p[3] & 1}");
            return ($"{n}+0x{f:X}", Hex(p));
        }

        if (In(off, Links, LinkCount * LinkSize))
        {
            int rel = off - Links, f = rel % LinkSize;
            string n = $"links[{rel / LinkSize}]";
            if (f == 0 && sz == LinkSize && p.Length >= LinkSize)
                return (n, $"ch=0x{BitConverter.ToUInt16(p, 0):X4} set={FlagNames(p[2], LinkSettingNames)} keep={FlagNames(p[3], LinkSettingNames)} " +
                           $"eq=0x{BitConverter.ToUInt16(p, 4):X4} {Str(p.AsSpan(8, 16).ToArray())}");
            return f switch
            {
                0 when sz == 2 => ($"{n}.channels", $"0x{BitConverter.ToUInt16(p, 0):X4}"),
                2 when sz == 1 => ($"{n}.settings", FlagNames(p[0], LinkSettingNames)),
                3 when sz == 1 => ($"{n}.keep", FlagNames(p[0], LinkSettingNames)),
                4 when sz == 2 => ($"{n}.eq_bands", $"0x{BitConverter.ToUInt16(p, 0):X4}"),
                8 when sz == 16 => ($"{n}.name", Str(p)),
                _ => ($"{n}+0x{f:X}", Hex(p)),
            };
        }

        switch (off - Tone)
        {
            case 0: return ("tone.enabled", B(p));
            case 1: return ("tone.mode", Named(Byte(p), ToneModes));
            case 2: return ("tone.output_mask", Hex(p));
            case 4: return ("tone.bass_db", F(p, " dB"));
            case 8: return ("tone.treble_db", F(p, " dB"));
            case 12: return ("tone.tilt_db", F(p, " dB"));
        }

        if (off == Preset && sz == 1) return ("preset.recall", $"0x{Byte(p):X2} ({FlagNames(Byte(p), RecallNames)})");
        if (In(off, Wiring, WiringSize)) return WiringField(off - Wiring, sz, p);
        if (off == InputSource && sz == 1) return ("input.source", Named(Byte(p), InputNames));

        if (off == MasterVolume && sz == 4) return ("master_volume.master_volume_db", Volume(Float(p)));
        if (off == UserVolume && sz == 4) return ("user_volume.user_volume_db", Volume(Float(p)));
        if (off == UserVolume + 4 && sz == 1) return ("user_volume.user_mute", B(p));

        if (sz == 1)
            switch (off - Lg)
            {
                case 0: return ("lg_sound_sync.enabled", B(p));
                case 1: return ("lg_sound_sync.present", B(p));
                case 2: return ("lg_sound_sync.volume", Byte(p) == 0xFF ? "-" : $"{Byte(p)} / 100");
                case 3: return ("lg_sound_sync.muted", B(p));
            }

        // The firmware writes the whole 16-byte struct.
        if (off == DacMute && sz == 16) return ("dac_hw_mute", Hex(p));

        // One 12-byte record per output; an all-outputs SET notifies each.
        if (In(off, Limiter, LimiterSize))
        {
            int rel = off - Limiter, output = rel / LimiterOutputSize;
            switch (rel % LimiterOutputSize)
            {
                case 0: return ($"limiter[{output}].enabled", B(p));
                case 1: return ($"limiter[{output}].link_group", Byte(p) == 0 ? "Unlinked" : $"Group {Byte(p)}");
                case 4: return ($"limiter[{output}].threshold_db", F(p, " dBFS"));
                case 8: return ($"limiter[{output}].release_ms", F(p, " ms"));
            }
        }

        if (In(off, DecodeCfg, DecodeSize))
            return ((off - DecodeCfg) switch
            {
                0 => "decode.enabled",
                1 => "decode.drc_mode",
                2 => "decode.dialnorm_mode",
                var sub => $"decode+0x{sub:X}",
            }, (off - DecodeCfg) == 0 ? B(p) : (off - DecodeCfg) <= 2 ? U(p) : Hex(p));

        return ($"offset=0x{off:X4} size={sz}", Hex(p));
    }

    // WiringRecord (wiring_record.h), one byte per field; a pin of 0 is unset unless noted.
    private static (string, string) WiringField(int rel, int sz, byte[] p)
    {
        if (sz != 1) return (rel == 0 && sz == WiringSize ? "wiring" : $"wiring+0x{rel:X}", Hex(p));
        byte v = Byte(p);
        if (rel < 8) return ($"wiring.output_pins[{rel}]", Pin(v));
        if (rel < 12) return ($"wiring.output_types[{rel - 8}]", Named(v, "S/PDIF", "I2S", "PWM"));
        if (rel >= 20 && rel <= 22) return ($"wiring.i2s_rx_pin_ext[{rel - 20}]", Pin(v));
        if (rel == 26 || rel == 27) return ($"wiring.spdif_rx_pin_ext[{rel - 26}]", Pin(v));
        if (rel >= 35 && rel < 39) return ($"wiring.output_pins_r[{rel - 35}]", Pin(v));
        if (rel >= 39 && rel < 43) return ($"wiring.output_pwm_levels[{rel - 39}]", Named(v, "Low", "Medium", "High"));
        return rel switch
        {
            12 => ("wiring.i2s_bck_pin", Pin(v)),
            13 => ("wiring.i2s_mck_pin", Pin(v)),
            14 => ("wiring.i2s_mck_enabled", B(p)),
            15 => ("wiring.i2s_mck_multiplier", Named(v, "128x", "256x")),
            16 => ("wiring.spdif_rx_pin", Pin(v)),
            17 => ("wiring.i2s_rx_pin", Pin(v)),
            // Rate is the only value that still carries a plus-one.
            18 => ("wiring.i2s_input_rate_p1", v == 0 ? "0 (unset)" : v <= 3 ? $"{v} ({new[] { 44100, 48000, 96000 }[v - 1]} Hz)" : v.ToString()),
            19 => ("wiring.i2s_input_channels", v == 0 ? "0 (unset)" : v.ToString()),
            23 => ("wiring.adat_enabled", B(p)),
            24 => ("wiring.adat_pin", Pin(v)),
            25 => ("wiring.input_blocks", $"0x{v:X2} (S/PDIF {((v & 4) != 0 ? "on" : "off")} x{(v & 3) + 1}, I2S {((v & 8) != 0 ? "on" : "off")})"),
            28 => ("wiring.i2s_clock_mode", Named(v, "master", "slave")),
            29 => ("wiring.i2s_clock_pin_mode", Named(v, "unified", "split")),
            30 => ("wiring.i2s_bck_pin_slave", Pin(v)),
            31 => ("wiring.adat_input_pin", v == 0xFF ? "unset" : $"GPIO {v}"),
            32 => ("wiring.adat_input_enabled", B(p)),
            33 => ("wiring.adat_input_clock_mode", Named(v, "master", "slave")),
            34 => ("wiring.spdif_rx_pin4", Pin(v)),
            43 => ("wiring.output_block", $"0x{v:X2} (slots {v & 7}, main outputs {((v & 0x80) != 0 ? "off" : "on")})"),
            _ => ($"wiring+0x{rel:X}", Hex(p)),
        };
    }

    private static (string, string) Band(string region, int rel, int bands, int sz, byte[] p)
    {
        int idx = rel / 16, sub = rel % 16, first = idx / bands, band = idx % bands;
        if (sub == 0 && sz == 16 && p.Length >= 16)
            return ($"{region}[{first}][{band}]", string.Format(CultureInfo.InvariantCulture,
                "type={0}  byp={1}  f={2:0.0} Hz  Q={3:0.00}  g={4:+0.00;-0.00} dB",
                p[0], p[1], BitConverter.ToSingle(p, 4), BitConverter.ToSingle(p, 8), BitConverter.ToSingle(p, 12)));
        return ($"{region}[{first}][{band}]+0x{sub:X}", Hex(p));
    }

    private static string Pin(byte v) => v == 0 ? "unset" : $"GPIO {v}";
    private static string InputName(byte v) => v < InputNames.Length ? InputNames[v] : $"src={v}";
    private static string Named(byte v, params string[] names) => v < names.Length ? $"{v} ({names[v]})" : v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The set bits of a mask as names (bit i is names[i]); "none" for 0.</summary>
    private static string FlagNames(int mask, string[] names)
    {
        var set = new List<string>();
        for (int i = 0; i < 16; i++)
            if ((mask >> i & 1) != 0) set.Add(i < names.Length ? names[i] : $"bit{i}");
        return set.Count == 0 ? "none" : string.Join("|", set);
    }

    // ── Value formatters ──

    private static byte Byte(byte[] p) => p.Length > 0 ? p[0] : (byte)0;
    private static float Float(byte[] p) => p.Length >= 4 ? BitConverter.ToSingle(p, 0) : float.NaN;
    private static string F(byte[] p, string suffix) =>
        p.Length < 4 ? "(short)" : Float(p).ToString("+0.000;-0.000", CultureInfo.InvariantCulture) + suffix;
    private static string B(byte[] p) => p.Length == 0 ? "(empty)" : p[0] == 0 ? "0 (false)" : "1 (true)";
    private static string U(byte[] p) => p.Length == 0 ? "(empty)" : p[0].ToString(CultureInfo.InvariantCulture);
    private static string Volume(float db) => db <= -128 ? "MUTE" : db.ToString("+0.00;-0.00", CultureInfo.InvariantCulture).PadLeft(7) + " dB";

    public static string Hex(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 3);
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static string Str(byte[] p)
    {
        int end = Array.IndexOf(p, (byte)0);
        return $"\"{Encoding.UTF8.GetString(p, 0, end < 0 ? p.Length : end)}\"";
    }
}
