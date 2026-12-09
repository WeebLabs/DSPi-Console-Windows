using System.Text;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Usb;

/// <summary>
/// Parsed result of STORE.ALL_PARAMS: WireBulkParams at wire format version
/// 38 (firmware 1.1.7), 5920 bytes, the same on both platforms. Only this
/// exact version is accepted: the firmware has no version tolerance, and V38
/// moved every section (the PDM output went, so 8 outputs and 16 channels).
///
/// The channel index space is [ inputs 0..NumInputChannels-1 ][ outputs
/// NumInputChannels..NumChannels-1 ]; arrays are sized for RP2350, and RP2040
/// (2 inputs, 4 outputs) leaves the rest zero. Every section is always
/// present; the Has* flags stay for the callers that test them.
/// Layout: firmware commands.md 19.3 and bulk_params.h.
/// </summary>
public class BulkParams
{
    // ── Header (offset 0, 16 bytes) ──
    public byte FormatVersion;
    public byte PlatformId;         // 0=RP2040, 1=RP2350
    public byte NumChannels;        // total valid channels (6 on RP2040, 16 on RP2350)
    public byte NumOutputChannels;  // valid outputs (4 or 8)
    public byte NumInputChannels;   // valid inputs (2 or 8)
    public byte MaxBands;           // PEQ bands per channel (12)
    public ushort PayloadLength;    // total packet size including header
    public ushort FwVersionMajor;
    public ushort FwVersionMinor;

    // ── Global (offset 16, 16 bytes) ──
    public float PreampGainDb;
    public bool Bypass;
    public bool LoudnessEnabled;
    public ushort LoudnessOutputMask;  // bit k = loudness processes output channel k (V19+)
    public float LoudnessRefSpl;
    public float LoudnessIntensityPct;

    // ── Crossfeed (offset 32, 16 bytes) ──
    public bool CrossfeedEnabled;
    public byte CrossfeedPreset;
    public bool CrossfeedItd;
    public byte CrossfeedOutputPairMask;  // bit p = crossfeed runs on output pair p (V20+)
    public float CrossfeedFreq;
    public float CrossfeedFeedDb;

    // ── Delays (offset 64, 64 bytes) — float[16] ──
    public float[] Delays = Array.Empty<float>();

    // ── Matrix crosspoints (offset 128, 512 bytes) — [input 0..7, output 0..7] ──
    public (bool enabled, bool invert, float gain)[,] Crosspoints =
        new (bool, bool, float)[BulkParamsParser.WireMaxInputChannels, BulkParamsParser.WireMaxOutputChannels];

    // ── Outputs (offset 640, 96 bytes) — 8 × 12 bytes, output-relative ──
    public (bool enabled, bool muted, float gain, float delay)[] Outputs =
        new (bool, bool, float, float)[BulkParamsParser.WireMaxOutputChannels];

    // ── Pin config (offset 736, 16 bytes) ──
    public byte NumPinOutputs;                   // 2 or 4
    public byte[] Pins = Array.Empty<byte>();    // a PWM slot's left pin
    public byte[] PinsR = Array.Empty<byte>();   // PWM right pins, stored for every slot
    public byte[] PwmLevels = Array.Empty<byte>(); // 0 Low, 1 Medium, 2 High

    // ── EQ bands (offset 752, 3072 bytes) — [channel 0..15, band 0..11] ──
    public FilterParams[,] Eq =
        new FilterParams[BulkParamsParser.WireMaxChannels, BulkParamsParser.WireMaxBands];

    // ── Channel names (offset 3824, 512 bytes) — 16 × 32-char strings ──
    public string[] ChannelNames = Array.Empty<string>();

    // ── I2S output config (offset 4336, 16 bytes) ──
    public byte[] OutputSlotTypes = new byte[4]; // per-slot: 0=S/PDIF, 1=I2S, 2=PWM
    public byte BckPin;
    public byte MckPin;
    public bool MckEnabled;
    public byte MckMultiplierEncoded; // 0=128x, 1=256x
    public bool HasI2SConfig;

    // I2S clock-pin mode (unified/split BCK+LRCLK pairs). Claimed from I2S-config
    // reserved bytes without a wire bump: clock_pin_mode_p1 is +1-encoded
    // (0=absent, 1=unified, 2=split); bck_pin_slave is the slave-pair BCK GPIO
    // (LRCLK = +1). Present only when clock_pin_mode_p1 != 0.
    public byte I2sClockPinMode;       // 0=unified, 1=split (decoded)
    public byte I2sBckPinSlave;        // slave-pair BCK GPIO
    public bool HasI2sClockPinMode;

    // ── Volume leveller (offset 4352, 20 bytes) ──
    public bool LevellerEnabled;
    public byte LevellerSpeed;       // 0=Slow, 1=Medium, 2=Fast
    public bool LevellerLookahead;
    public float LevellerAmount;     // 0-100
    public float LevellerMaxGainDb;  // 0-35
    public float LevellerGateDb;     // -96 to 0
    public byte LevellerDetectorMask; // bit k = input channel k feeds the detector (V18+)
    public byte LevellerApplyMask;    // bit k = gain applied to input channel k (V18+)
    public bool HasLevellerConfig;

    // ── Per-channel preamp (offset 4372, 32 bytes) — float[8], per input channel ──
    public float[] Preamp = Array.Empty<float>();
    public float PreampLDb;          // convenience: Preamp[0]
    public float PreampRDb;          // convenience: Preamp[1]
    public bool HasPerChannelPreamp;

    // ── Master volume (offset 4404, 16 bytes) ──
    public float MasterVolumeDb;
    public bool HasMasterVolume;

    // ── Input source config (offset 4420, 16 bytes) ──
    public byte InputSource;         // 0 = USB, 1 = S/PDIF, 2 = I2S
    public byte SpdifRxPin;          // primary SPDIF RX GPIO
    public bool HasInputConfig;

    // I2S input fields within WireInputConfig — I2sInputRateEncoded: 0=44100, 1=48000, 2=96000.
    public byte I2sRxPin;            // I2S input data GPIO, stereo pair 0
    public byte I2sInputRateEncoded; // 0=44100, 1=48000, 2=96000 (NOT Hz)
    public byte I2sInputChannels;    // active I2S input channels: 2/4/6/8 (0 = absent)
    public byte[] I2sRxPinExt = new byte[3];   // I2S RX GPIOs for pairs 1..3
    public bool HasI2sInputConfig;

    // Optional S/PDIF inputs 2/3/4 and the S/PDIF block count (1..4, 0 absent).
    public byte[] SpdifRxPinExt = new byte[3];      // SPDIF RX 2/3/4 GPIOs (0 = keep live)
    public byte SpdifRxCount;                       // S/PDIF blocks running, 1..4
    /// <summary>Inputs 2..4 running, as the 1.1.6 enable mask (bit k = input
    /// k+2), derived from <see cref="SpdifRxCount"/>: blocks run in order.</summary>
    public byte SpdifRxEnabledExt;
    public bool HasSpdifExtInputs;

    // Input block switches (input_enable_p1 minus one): bit 0 S/PDIF, 1 I2S, 2 ADAT.
    public byte InputEnableMask;
    public bool HasInputEnable;

    // I2S clock master/slave mode. 0=master, 1=slave.
    public byte I2sClockMode;
    public bool HasI2sClockMode;

    // ADAT input (RP2350). The enable is the ADAT bit of the input block
    // switches; the clock mode is +1-encoded (0=absent). The pin is 0xFF when
    // unset (0 on the wire).
    public byte AdatInputPin;
    public bool AdatInputEnabled;
    public byte AdatInputClockMode;   // 0=master, 1=slave
    public bool HasAdatInput;

    // ── LG Sound Sync (offset 4436, 16 bytes) ──
    public bool LgSoundSyncEnabled;
    public bool HasLgSoundSync;

    // ── User volume / vendor mute (offset 4452, 16 bytes) ──
    public float UserVolumeDb;
    public bool UserMute;
    public bool HasUserVolume;

    // ── External DAC hardware mute (offset 4468, 16 bytes) ──
    public DacHwMuteConfig? DacHwMute;
    public bool HasDacHwMute;

    // ── Crossover bands (offset 4484, 1024 bytes) — [channel 0..15, localBand 0..3] ──
    // localBand 0..3 maps to wire band index 20..23. Input rows are zeroed by
    // firmware (crossover is output-only).
    public FilterParams[,] Xover =
        new FilterParams[BulkParamsParser.WireMaxChannels, BulkParamsParser.WireMaxXoverBands];
    public bool HasCrossover;

    // ── ADAT output config (offset 5508, 8 bytes) — RP2350-only ──
    public bool AdatEnabled;
    public byte AdatPin;       // as stored: 0 is GPIO 0 on a GET (0 selects the default only on a SET)
    public bool HasAdat;

    // ── Psychoacoustic bass (offset 5516, 24 bytes) ──
    public bool PsybassEnabled;
    public ushort PsybassOutputMask;   // bit k = process output channel k
    public float PsybassCutoffHz;      // 30..300
    public float PsybassHarmonicsDb;   // -24..+12
    public float PsybassDriveDb;       // 0..18
    public float PsybassCharacterPct;  // 0..100
    public float PsybassOriginalDb;    // -60..0
    public bool HasPsybass;

    // ── Stereo upmixer (offset 5540, 44 bytes) — profile 0 ──
    // Byte-identical to FX.UPMIX_CONFIG. On RP2040 the section is zero.
    public UpmixConfig? Upmix;
    public bool HasUpmix;

    // ── Subharmonic synthesizer (offset 5584, 36 bytes) ──
    // Solo is runtime-only and never on the wire.
    public bool SubharmEnabled;
    public ushort SubharmOutputMask;
    public float SubharmLowDb;
    public float SubharmHighDb;
    public float SubharmBoostDb;
    public bool HasSubharm;
    // Second half
    public float SubharmTopDb;
    public float SubharmSelectDepthPct;
    public float SubharmSelectHoldMs;
    public float SubharmCeilingDb;
    public byte SubharmSelectMode;
    public bool SubharmLinkPairs;
    public bool HasSubharmExtended;

    // ── Tube modeller (offset 5620, 48 bytes) ──
    public bool TubeEnabled;
    public byte TubeType;
    public byte TubeRectifier;
    public bool TubeXfmrEnabled;
    public ushort TubeOutputMask;
    public float TubeDriveDb;
    public float TubeBiasPct;
    public float TubeAsymDb;
    public float TubeHardnessPct;
    public float TubeSagPct;
    public float TubeXfmrDamping;
    public float TubeXfmrResHz;
    public float TubeMixPct;
    public float TubeTrimDb;
    public bool HasTube;

    // ── Output limiter (offset 5668, 96 bytes) ──
    // One entry per wire output slot (8); entries past NumOutputChannels are zero.
    public LimiterOutputSettings[] Limiter = Array.Empty<LimiterOutputSettings>();
    public bool HasLimiter;

    // ── Upmixer v2 (offset 5764, 116 bytes) — RP2350; zero on RP2040 ──
    // Profile 0's FX.UPMIX_CONFIG_EXT (36), then profile 1's FX.UPMIX_CONFIG
    // (44) and FX.UPMIX_CONFIG_EXT (36). Kept raw until the upmixer v2 port.
    public byte[] Upmix2 = Array.Empty<byte>();

    // ── Spatializer (offset 5880, 32 bytes) — the FX.SPATIAL_CONFIG layout ──
    public byte[] Spatial = Array.Empty<byte>();

    // ── AC-3 / DTS decode (offset 5912, 8 bytes) ──
    // Each INPUT.DECODE_CONFIG value plus one (0 = absent).
    public byte DecodeEnabledP1, DecodeDrcModeP1, DecodeDialnormModeP1;
}

/// <summary>
/// Parses the V38 bulk parameter packet (5920 bytes, 16-channel model). The
/// firmware only emits the full current layout, so this parser requires the
/// full size and the exact version; anything else is rejected (null) rather
/// than mis-parsed. See firmware bulk_params.h for the authoritative struct.
/// </summary>
public static class BulkParamsParser
{
    // Wire-format maximums (must match firmware bulk_params.h WIRE_MAX_* defines).
    internal const int WireMaxInputChannels = 8;
    public const int WireMaxOutputChannels = 8;
    internal const int WireMaxChannels = 16;     // inputs + outputs
    internal const int WireMaxBands = 12;
    internal const int WireMaxXoverBands = 4;
    public const int WireMaxPinOutputs = 4;
    internal const int WireNameLen = 32;
    internal const int WireBandSize = 16;        // sizeof(WireBandParams)

    /// <summary>The one wire format version accepted (firmware 1.1.7).</summary>
    public const byte FormatVersion = 38;
    /// <summary>sizeof(WireBulkParams) at V38.</summary>
    public const int PacketSize = 5920;

    /// <summary>Offset within WireInputConfig of the S/PDIF block count; the
    /// fields after it follow in order: i2s_clock_mode, adat_input_pin,
    /// input_enable_p1, adat_clock_mode_p1.</summary>
    public const int InputCfgTailOffset = 11;

    // Raw wire value of FILTER_LINKWITZ_TRANSFORM (FilterType.LinkwitzTransform).
    // Referenced by value here so band decoding is independent of the Core enum.
    private const byte WireFilterLinkwitzTransform = 11;

    // Section offsets (bytes) into WireBulkParams at V38 (commands.md 19.3).
    // Public so the notify dispatch (DspDevice) and the VM's PARAM_CHANGED
    // apply can range-match them.
    public const int OffsetHeader = 0;          // 16
    public const int OffsetGlobal = 16;         // 16
    public const int OffsetCrossfeed = 32;      // 16
    public const int OffsetLegacy = 48;         // 16 (retired)
    public const int OffsetDelays = 64;         // 64  (16 × float)
    public const int OffsetCrosspoints = 128;   // 512 (8 × 8 × 8)
    public const int OffsetOutputs = 640;       // 96  (8 × 12)
    public const int OffsetPinConfig = 736;     // 16
    public const int OffsetEq = 752;            // 3072 (16 × 12 × 16)
    public const int OffsetChannelNames = 3824; // 512 (16 × 32)
    public const int OffsetI2S = 4336;          // 16
    public const int OffsetLeveller = 4352;     // 20
    public const int OffsetPreamp = 4372;       // 32 (8 × float)
    public const int OffsetMasterVol = 4404;    // 16
    public const int OffsetInputCfg = 4420;     // 16
    public const int OffsetLgSoundSync = 4436;  // 16
    public const int OffsetUserVolume = 4452;   // 16
    public const int OffsetDacHwMute = 4468;    // 16
    public const int OffsetCrossover = 4484;    // 1024 (16 × 4 × 16)
    public const int OffsetAdat = 5508;         // 8
    public const int OffsetPsybass = 5516;      // 24
    public const int OffsetUpmix = 5540;        // 44
    public const int OffsetSubharm = 5584;      // 36
    public const int OffsetTube = 5620;         // 48
    public const int OffsetLimiter = 5668;      // 96 (8 × 12)
    public const int OffsetUpmix2 = 5764;       // 116
    public const int OffsetSpatial = 5880;      // 32
    public const int OffsetDecode = 5912;       // 8
    public const int SubharmSize = 36;
    public const int TubeSize = 48;
    public const int LimiterSize = WireMaxOutputChannels * LimiterOutputSettings.WireSize;
    public const int Upmix2Size = 116;
    public const int SpatialSize = 32;
    public const int DecodeSize = 8;

    /// <summary>The S/PDIF inputs 2..4 running for a block count of 1..4, as
    /// the 1.1.6 enable mask (bit k = input k+2).</summary>
    public static byte SpdifExtMaskFromCount(int count) => (byte)(count <= 1 ? 0 : (1 << Math.Min(count - 1, 3)) - 1);

    public static BulkParams? Parse(byte[] buffer)
    {
        // All or nothing: the full current layout, or nothing.
        if (buffer == null || buffer.Length < PacketSize || buffer[OffsetHeader] != FormatVersion)
            return null;

        var p = new BulkParams();

        // ── Header (16 bytes) ──
        p.FormatVersion = buffer[OffsetHeader + 0];

        p.PlatformId = buffer[OffsetHeader + 1];
        p.NumChannels = buffer[OffsetHeader + 2];
        p.NumOutputChannels = buffer[OffsetHeader + 3];
        p.NumInputChannels = buffer[OffsetHeader + 4];
        p.MaxBands = buffer[OffsetHeader + 5];
        p.PayloadLength = BitConverter.ToUInt16(buffer, OffsetHeader + 6);
        p.FwVersionMajor = BitConverter.ToUInt16(buffer, OffsetHeader + 8);
        p.FwVersionMinor = BitConverter.ToUInt16(buffer, OffsetHeader + 10);

        // ── Global (16 bytes) ──
        p.PreampGainDb = BitConverter.ToSingle(buffer, OffsetGlobal + 0);
        p.Bypass = buffer[OffsetGlobal + 4] != 0;
        p.LoudnessEnabled = buffer[OffsetGlobal + 5] != 0;
        p.LoudnessOutputMask = BitConverter.ToUInt16(buffer, OffsetGlobal + 6);
        p.LoudnessRefSpl = BitConverter.ToSingle(buffer, OffsetGlobal + 8);
        p.LoudnessIntensityPct = BitConverter.ToSingle(buffer, OffsetGlobal + 12);

        // ── Crossfeed (16 bytes) ──
        p.CrossfeedEnabled = buffer[OffsetCrossfeed + 0] != 0;
        p.CrossfeedPreset = buffer[OffsetCrossfeed + 1];
        p.CrossfeedItd = buffer[OffsetCrossfeed + 2] != 0;
        p.CrossfeedOutputPairMask = buffer[OffsetCrossfeed + 3];
        p.CrossfeedFreq = BitConverter.ToSingle(buffer, OffsetCrossfeed + 4);
        p.CrossfeedFeedDb = BitConverter.ToSingle(buffer, OffsetCrossfeed + 8);

        // ── Delays (64 bytes = 16 × float) ──
        p.Delays = new float[WireMaxChannels];
        for (int i = 0; i < WireMaxChannels; i++)
            p.Delays[i] = BitConverter.ToSingle(buffer, OffsetDelays + i * 4);

        // ── Crosspoints (512 bytes = 8 inputs × 8 outputs × 8 bytes) ──
        // Each crosspoint: enabled(1), phase_invert(1), reserved(2), gain(4)
        p.Crosspoints = new (bool, bool, float)[WireMaxInputChannels, WireMaxOutputChannels];
        for (int inp = 0; inp < WireMaxInputChannels; inp++)
        {
            for (int outp = 0; outp < WireMaxOutputChannels; outp++)
            {
                int off = OffsetCrosspoints + (inp * WireMaxOutputChannels + outp) * 8;
                bool enabled = buffer[off + 0] != 0;
                bool invert = buffer[off + 1] != 0;
                float gain = BitConverter.ToSingle(buffer, off + 4);
                p.Crosspoints[inp, outp] = (enabled, invert, gain);
            }
        }

        // ── Outputs (96 bytes = 8 × 12 bytes) ──
        // Each: enabled(1), mute(1), reserved(2), gain(4), delay(4)
        p.Outputs = new (bool, bool, float, float)[WireMaxOutputChannels];
        for (int o = 0; o < WireMaxOutputChannels; o++)
        {
            int off = OffsetOutputs + o * 12;
            bool enabled = buffer[off + 0] != 0;
            bool muted = buffer[off + 1] != 0;
            float gain = BitConverter.ToSingle(buffer, off + 4);
            float delay = BitConverter.ToSingle(buffer, off + 8);
            p.Outputs[o] = (enabled, muted, gain, delay);
        }

        // ── Pin config (16 bytes): count, pins[4], pins_r[4], pwm_levels[4] ──
        p.NumPinOutputs = (byte)Math.Min((int)buffer[OffsetPinConfig + 0], WireMaxPinOutputs);
        p.Pins = new byte[WireMaxPinOutputs];
        p.PinsR = new byte[WireMaxPinOutputs];
        p.PwmLevels = new byte[WireMaxPinOutputs];
        for (int i = 0; i < WireMaxPinOutputs; i++)
        {
            p.Pins[i] = buffer[OffsetPinConfig + 1 + i];
            p.PinsR[i] = buffer[OffsetPinConfig + 1 + WireMaxPinOutputs + i];
            // Above 2 applies High.
            p.PwmLevels[i] = Math.Min(buffer[OffsetPinConfig + 1 + 2 * WireMaxPinOutputs + i], (byte)2);
        }

        // ── EQ bands (3072 bytes = 16 channels × 12 bands × 16 bytes) ──
        p.Eq = new FilterParams[WireMaxChannels, WireMaxBands];
        for (int ch = 0; ch < WireMaxChannels; ch++)
        {
            for (int band = 0; band < WireMaxBands; band++)
            {
                int off = OffsetEq + (ch * WireMaxBands + band) * WireBandSize;
                p.Eq[ch, band] = ParseBand(buffer, off);
            }
        }

        // ── Channel names (512 bytes = 16 × 32-char null-terminated strings) ──
        p.ChannelNames = new string[WireMaxChannels];
        for (int ch = 0; ch < WireMaxChannels; ch++)
        {
            int off = OffsetChannelNames + ch * WireNameLen;
            int len = 0;
            while (len < WireNameLen && buffer[off + len] != 0) len++;
            p.ChannelNames[ch] = Encoding.UTF8.GetString(buffer, off, len);
        }

        // ── I2S output config (16 bytes) ──
        p.HasI2SConfig = true;
        for (int i = 0; i < 4; i++)
            p.OutputSlotTypes[i] = buffer[OffsetI2S + i];
        p.BckPin = buffer[OffsetI2S + 4];
        p.MckPin = buffer[OffsetI2S + 5];
        p.MckEnabled = buffer[OffsetI2S + 6] != 0;
        p.MckMultiplierEncoded = buffer[OffsetI2S + 7];
        // Clock-pin mode (+1 encoded at +8) and slave-pair BCK GPIO (+9).
        byte clockPinModeP1 = buffer[OffsetI2S + 8];
        if (clockPinModeP1 != 0)
        {
            p.HasI2sClockPinMode = true;
            p.I2sClockPinMode = (byte)(clockPinModeP1 - 1); // 0=unified, 1=split
            p.I2sBckPinSlave = buffer[OffsetI2S + 9];
        }

        // ── Volume leveller (20 bytes) ──
        p.HasLevellerConfig = true;
        p.LevellerEnabled = buffer[OffsetLeveller + 0] != 0;
        p.LevellerSpeed = buffer[OffsetLeveller + 1];
        p.LevellerLookahead = buffer[OffsetLeveller + 2] != 0;
        p.LevellerAmount = BitConverter.ToSingle(buffer, OffsetLeveller + 4);
        p.LevellerMaxGainDb = BitConverter.ToSingle(buffer, OffsetLeveller + 8);
        p.LevellerGateDb = BitConverter.ToSingle(buffer, OffsetLeveller + 12);
        p.LevellerDetectorMask = buffer[OffsetLeveller + 16];
        p.LevellerApplyMask = buffer[OffsetLeveller + 17];

        // ── Per-channel preamp (32 bytes = 8 × float) ──
        p.HasPerChannelPreamp = true;
        p.Preamp = new float[WireMaxInputChannels];
        for (int i = 0; i < WireMaxInputChannels; i++)
            p.Preamp[i] = BitConverter.ToSingle(buffer, OffsetPreamp + i * 4);
        p.PreampLDb = p.Preamp[0];
        p.PreampRDb = p.Preamp.Length > 1 ? p.Preamp[1] : p.Preamp[0];

        // ── Master volume (16 bytes) ──
        p.HasMasterVolume = true;
        p.MasterVolumeDb = BitConverter.ToSingle(buffer, OffsetMasterVol + 0);

        // ── Input source config (16 bytes) ──
        // WireInputConfig: input_source, spdif_rx_pin, i2s_rx_pin,
        // i2s_input_rate, i2s_input_channels, i2s_rx_pin_ext[3],
        // spdif_rx_pin_ext[3], spdif_rx_count (1..4, 0 absent), i2s_clock_mode,
        // adat_input_pin (0 unset), input_enable_p1, adat_clock_mode_p1.
        p.HasInputConfig = true;
        p.InputSource = buffer[OffsetInputCfg + 0];
        p.SpdifRxPin = buffer[OffsetInputCfg + 1];
        p.HasI2sInputConfig = true;
        p.I2sRxPin = buffer[OffsetInputCfg + 2];
        p.I2sInputRateEncoded = buffer[OffsetInputCfg + 3];
        p.I2sInputChannels = buffer[OffsetInputCfg + 4];
        p.I2sRxPinExt = new byte[3];
        for (int i = 0; i < 3; i++)
            p.I2sRxPinExt[i] = buffer[OffsetInputCfg + 5 + i];
        p.SpdifRxPinExt = new byte[3];
        for (int i = 0; i < 3; i++)
            p.SpdifRxPinExt[i] = buffer[OffsetInputCfg + 8 + i];
        int tail = OffsetInputCfg + InputCfgTailOffset;
        byte spdifCount = buffer[tail + 0];
        if (spdifCount != 0)
        {
            p.HasSpdifExtInputs = true;
            p.SpdifRxCount = (byte)Math.Min((int)spdifCount, 4);
            p.SpdifRxEnabledExt = SpdifExtMaskFromCount(p.SpdifRxCount);
        }

        p.HasI2sClockMode = true;
        p.I2sClockMode = buffer[tail + 1];

        // ADAT input: the pin (0 = unset), the ADAT bit of the input block
        // switches, and the clock mode plus one (1 master, 2 slave).
        byte adatPin = buffer[tail + 2];
        p.AdatInputPin = adatPin == 0 ? (byte)0xFF : adatPin;
        byte enableP1 = buffer[tail + 3];
        if (enableP1 != 0)
        {
            p.HasInputEnable = true;
            p.InputEnableMask = (byte)(enableP1 - 1);
        }
        p.HasAdatInput = true;
        p.AdatInputEnabled = (p.InputEnableMask & 0x04) != 0;
        p.AdatInputClockMode = (byte)(buffer[tail + 4] == 2 ? 1 : 0);

        // ── LG Sound Sync (16 bytes) ──
        p.HasLgSoundSync = true;
        p.LgSoundSyncEnabled = buffer[OffsetLgSoundSync + 0] != 0;

        // ── User volume / vendor mute (16 bytes) ──
        p.HasUserVolume = true;
        p.UserVolumeDb = BitConverter.ToSingle(buffer, OffsetUserVolume + 0);
        p.UserMute = buffer[OffsetUserVolume + 4] != 0;

        // ── External DAC hardware mute (16 bytes) ──
        p.DacHwMute = DacHwMuteConfig.TryParse(buffer, OffsetDacHwMute);
        p.HasDacHwMute = p.DacHwMute != null;

        // ── Crossover bands (1024 bytes = 16 × 4 × 16) ──
        p.HasCrossover = true;
        p.Xover = new FilterParams[WireMaxChannels, WireMaxXoverBands];
        for (int ch = 0; ch < WireMaxChannels; ch++)
        {
            for (int band = 0; band < WireMaxXoverBands; band++)
            {
                int off = OffsetCrossover + (ch * WireMaxXoverBands + band) * WireBandSize;
                p.Xover[ch, band] = ParseBand(buffer, off);
            }
        }

        // ── ADAT output config (8 bytes) ──
        p.HasAdat = true;
        p.AdatEnabled = buffer[OffsetAdat + 0] != 0;
        p.AdatPin = buffer[OffsetAdat + 1];

        // ── Psychoacoustic bass (24 bytes) ──
        p.HasPsybass = true;
        p.PsybassEnabled = buffer[OffsetPsybass + 0] != 0;
        p.PsybassOutputMask = BitConverter.ToUInt16(buffer, OffsetPsybass + 2);
        p.PsybassCutoffHz = BitConverter.ToSingle(buffer, OffsetPsybass + 4);
        p.PsybassHarmonicsDb = BitConverter.ToSingle(buffer, OffsetPsybass + 8);
        p.PsybassDriveDb = BitConverter.ToSingle(buffer, OffsetPsybass + 12);
        p.PsybassCharacterPct = BitConverter.ToSingle(buffer, OffsetPsybass + 16);
        p.PsybassOriginalDb = BitConverter.ToSingle(buffer, OffsetPsybass + 20);

        // ── Stereo upmixer, profile 0 (44 bytes) ──
        p.Upmix = UpmixConfig.FromBytes(buffer, OffsetUpmix);
        p.HasUpmix = p.Upmix != null;

        // ── Subharmonic synthesizer (36 bytes) ──
        {
            int o = OffsetSubharm;
            p.HasSubharm = true;
            p.SubharmEnabled = buffer[o] != 0;
            p.SubharmOutputMask = BitConverter.ToUInt16(buffer, o + 2);
            p.SubharmLowDb = BitConverter.ToSingle(buffer, o + 4);
            p.SubharmHighDb = BitConverter.ToSingle(buffer, o + 8);
            p.SubharmBoostDb = BitConverter.ToSingle(buffer, o + 12);
            p.HasSubharmExtended = true;
            p.SubharmTopDb = BitConverter.ToSingle(buffer, o + 16);
            p.SubharmSelectDepthPct = BitConverter.ToSingle(buffer, o + 20);
            p.SubharmSelectHoldMs = BitConverter.ToSingle(buffer, o + 24);
            p.SubharmCeilingDb = BitConverter.ToSingle(buffer, o + 28);
            p.SubharmSelectMode = (byte)Math.Min((int)buffer[o + 32], SubharmSelectMode.Max);
            p.SubharmLinkPairs = buffer[o + 33] != 0;
        }

        // ── Tube modeller (48 bytes) ──
        {
            int o = OffsetTube;
            p.HasTube = true;
            p.TubeEnabled = buffer[o] != 0;
            p.TubeType = (byte)Math.Min((int)buffer[o + 1], TubeLimits.TypeMax);
            p.TubeRectifier = (byte)Math.Min((int)buffer[o + 2], TubeLimits.RectifierMax);
            p.TubeXfmrEnabled = buffer[o + 3] != 0;
            p.TubeOutputMask = BitConverter.ToUInt16(buffer, o + 4);
            p.TubeDriveDb = BitConverter.ToSingle(buffer, o + 8);
            p.TubeBiasPct = BitConverter.ToSingle(buffer, o + 12);
            p.TubeAsymDb = BitConverter.ToSingle(buffer, o + 16);
            p.TubeHardnessPct = BitConverter.ToSingle(buffer, o + 20);
            p.TubeSagPct = BitConverter.ToSingle(buffer, o + 24);
            p.TubeXfmrDamping = BitConverter.ToSingle(buffer, o + 28);
            p.TubeXfmrResHz = BitConverter.ToSingle(buffer, o + 32);
            p.TubeMixPct = BitConverter.ToSingle(buffer, o + 36);
            p.TubeTrimDb = BitConverter.ToSingle(buffer, o + 40);
        }

        // ── Output limiter (8 × 12 bytes) ──
        p.HasLimiter = true;
        p.Limiter = new LimiterOutputSettings[WireMaxOutputChannels];
        for (int k = 0; k < WireMaxOutputChannels; k++)
            p.Limiter[k] = LimiterOutputSettings.FromBytes(buffer, OffsetLimiter + k * LimiterOutputSettings.WireSize);

        // ── Upmixer v2, spatializer, AC-3 / DTS decode ──
        p.Upmix2 = buffer.AsSpan(OffsetUpmix2, Upmix2Size).ToArray();
        p.Spatial = buffer.AsSpan(OffsetSpatial, SpatialSize).ToArray();
        p.DecodeEnabledP1 = buffer[OffsetDecode + 0];
        p.DecodeDrcModeP1 = buffer[OffsetDecode + 1];
        p.DecodeDialnormModeP1 = buffer[OffsetDecode + 2];

        return p;
    }

    /// <summary>
    /// Parse a single 16-byte WireBandParams entry at the given buffer offset.
    /// Shared between the bulk-params path and the notify-endpoint path so
    /// both decode the wire layout identically (incl. the bypass byte at +1).
    /// </summary>
    internal static FilterParams ParseBand(byte[] buffer, int offset)
    {
        byte typeByte = buffer[offset + 0];
        var fp = new FilterParams
        {
            Type = (FilterType)typeByte,
            Bypass = buffer[offset + 1] == 1,
            Frequency = BitConverter.ToSingle(buffer, offset + 4),
            Q = BitConverter.ToSingle(buffer, offset + 8),
            Gain = BitConverter.ToSingle(buffer, offset + 12)
        };
        // Linkwitz Transform (type 11): the band's reserved bytes carry
        // the target Q as qp×512 (LE u16); 0 decodes to the 0.707 default.
        if (typeByte == WireFilterLinkwitzTransform)
        {
            ushort qpRaw = BitConverter.ToUInt16(buffer, offset + 2);
            fp.Qp = qpRaw == 0 ? FilterParams.DefaultQp : qpRaw / 512.0f;
        }
        return fp;
    }
}
