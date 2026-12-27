using System;

namespace DSPiConsole.Core.Models;

// ─────────────────────────────────────────────────────────────────────────────
// Control Surfaces + IR remote (firmware control_surfaces.h, caps v27 and later).
// Physical GPIO controls (buttons, switches, pots, encoders, LEDs, PWM LEDs, aux
// outputs), an IR receiver with learned remote commands, an I2C character/OLED
// display and macros, each bound to a DSP "noun" (parameter), an "action" (verb)
// and, where the noun belongs to channels, the set of channels it acts on. All
// wire structs are packed, little-endian, and the device stores every write by
// itself.
//
// The whole editor is CAPS-DRIVEN: the firmware serves a capabilities header, a
// per-type action/pin table and a per-noun descriptor table; the host builds its
// pickers from those rather than hardcoding the noun/type tables (they are
// append-only and versioned). Only a client-side display-name table for nouns is
// baked in here (the wire format carries no strings for them).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Physical control component (firmware CsType). Index into the caps
/// type table.</summary>
public enum CsType : byte
{
    None = 0, Button = 1, Switch = 2, Pot = 3, Encoder = 4,
    Led = 5, LedPwm = 6, Ir = 7,
    // caps v10: an I2C character or OLED panel. A container like the IR
    // receiver — SDA, SCL, a model and an address — with what it shows held in
    // a separate config record and page table.
    Display = 8,
    // caps v18: auxiliary outputs. Containers like the IR receiver: the slot owns
    // one output pin, a name, an invert sense, on/off delays and boot values, and
    // a control switches (or dims) it through the Aux / Aux Level nouns, whose
    // target is this slot. Their live on/off flag and level are runtime values.
    AuxOut = 9,
    AuxPwm = 10,
}

/// <summary>Aux output extras (caps v18, <see cref="CsBinding.Extras"/>).</summary>
[Flags]
public enum CsAuxExtras : byte
{
    None = 0,
    /// <summary>Boot with the output on (else off).</summary>
    BootOn = 0x01,
    /// <summary>Saving folds the live on/off flag and level into the boot fields.</summary>
    BootSaved = 0x02,
    /// <summary>AUX_PWM: linear duty instead of the squared perceptual curve (fans, heaters).</summary>
    Linear = 0x04,
}

/// <summary>DSP parameter a control drives or reflects (firmware CsNoun).
/// The picker reads which nouns are available (and their ranges/units/targets)
/// live from caps — this enum is for the few places that special-case a noun.</summary>
public enum CsNoun : byte
{
    UserVolume = 0, MasterVolume = 1, UserMute = 2, Loudness = 3, Crossfeed = 4,
    Leveller = 5, Preset = 6, InputSource = 7, Clip = 8, EqBypass = 9,
    LgSync = 10, CrossfeedPreset = 11, CrossfeedItd = 12, LevellerAmount = 13,
    LevellerSpeed = 14, LevellerLookahead = 15, Preamp = 16, OutputGain = 17,
    OutputMute = 18, OutputEnable = 19, FilterFreq = 20, FilterGain = 21,
    FilterQ = 22, FilterType = 23, FilterBypass = 24, Siggen = 25,
    DacMuteTest = 26, ClipCh = 27, Level = 28, SpdifLock = 29, SampleRate = 30,
    UsbStreaming = 31, AdatActive = 32, LgPresent = 33, LgMuted = 34,
    // caps v4 additions. The six upmixer nouns are RP2350-only (action mask 0
    // on RP2040, the same convention as AdatActive).
    Upmix = 35, UpmixCenterMode = 36, UpmixSurroundMode = 37, UpmixStrength = 38,
    UpmixWidth = 39, UpmixPresence = 40, Psybass = 41, PsybassCutoff = 42,
    PsybassHarmonics = 43, PsybassDrive = 44, PsybassCharacter = 45,
    PsybassOriginal = 46, OutputDelay = 47, PresetReload = 48,
    // caps v7 additions: the two remaining loudness parameters.
    LoudnessSpl = 49, LoudnessIntensity = 50,
    // caps v8: loudest channel of the active input (read-only, untargeted) —
    // signal-presence sensing for amplifier trigger outputs.
    InputLevelMax = 51,
    // caps v9: an enum of macro slots. SET fires macro `value`; IND_EQUALS lights
    // while it runs. The live read is the running index, or 255 when idle.
    Macro = 52,
    // caps v10. CpuLoad is read-only percent; the three display nouns are no-ops
    // (and read idle) without a live display component, so they are valid to
    // configure in advance — the same rule as IR commands before a receiver.
    CpuLoad = 53,
    DisplayPage = 54,   // enum: which page is on screen (steps skip empty slots)
    DisplayEdit = 55,   // bool: editing of the shown page is armed
    // Virtual: resolves whatever the panel is showing at event time and steps
    // it with that item's own unit, step law and range. Value/step/range must
    // stay zero, it takes no target, and a macro step may not carry it.
    PageValue = 56,
    // caps v14-v16: the subharmonic synthesizer (band levels to +12 dB at v16).
    Subharm = 57, SubharmLow = 58, SubharmHigh = 59, SubharmBoost = 60,
    SubharmTop = 61, SubharmSelect = 62, SubharmDepth = 63, SubharmHold = 64,
    SubharmCeiling = 65, SubharmLink = 66, SubharmSolo = 67,
    // caps v17/v18: aux outputs; target = the binding slot holding one.
    Aux = 68, AuxLevel = 69,
    // caps v19: the tube modeller.
    Tube = 70, TubeDrive = 71, TubeType = 72, TubeMix = 73,
    // caps v20: the output limiter, each targeting an output. Release steps
    // logarithmically in whole ms (CsUnit.MsLog); GR is read-only.
    Limiter = 74, LimiterThreshold = 75, LimiterRelease = 76, LimiterLink = 77,
    LimiterGr = 78,
    // caps v21: saves the active preset (REQ_PRESET_SAVE on the active slot).
    // A bool, trigger only, so it never shows as an indicator.
    PresetSave = 79,
    // caps v22: the output latency option, an enum whose value is the option
    // ID minus 1. Reads back the requested option, not the effective one, and
    // applies on the main loop (CS_NDF_DEFERRED).
    OutputLatency = 80,
    // caps v23: Bluetooth transport triggers through RADIO.BT_REMOTE. Radio
    // builds only; elsewhere their action masks read 0.
    BtPlay = 81, BtPause = 82, BtStop = 83, BtNext = 84, BtPrev = 85, BtPlayPause = 86,
    // caps v24: what the phone is playing. The text nouns (CsKind.Text) have no
    // value and are display pages only (CsLimits.NdfDisplay); radio builds only.
    BtTitle = 87,       // text
    BtArtist = 88,      // text
    BtAlbum = 89,       // text
    BtPlaying = 90,     // bool, read-only
    BtProgress = 91,    // continuous percent 0..100, read-only
    BtNowPlaying = 92,  // text, two lines; its bar plots BtProgress
    BtTrack = 93,       // text, two lines
    // caps v25/v26: the wireless state, radio builds only.
    WifiStatus = 94,    // text
    WifiIp = 95,        // text
    WifiRssi = 96,      // dBm, read-only; -100 reads as no signal
    WifiConnected = 97, // bool, read-only
    WifiEnable = 98,
    // caps v27: switch a wireless input. A record naming one is set over USB only.
    BtEnable = 99, AirplayEnable = 100,
    BtStream = 101,     // text
    BtBitrate = 102, BtSignal = 103, BtBuffer = 104,
    AirplayStream = 105, // text
    AirplayBitrate = 106,
    SpdifFormat = 107,  // enum, read-only: what the S/PDIF input carries
    BtConnected = 108,  // bool, read-only
    PresetPrevious = 109, // trigger only
    // caps v28: the Automatic Runs switch.
    AutomationArm = 110,
    // caps v29/v30: the tone controls.
    Tone = 111, ToneBass = 112, ToneTreble = 113, ToneTilt = 114, ToneMode = 115
}

/// <summary>Verb a control performs (firmware CsAction). Value = bit position;
/// caps action masks use <c>1 &lt;&lt; action</c>.</summary>
public enum CsAction : byte
{
    Adjust = 0,     // pot: absolute position → value range
    Step = 1,       // encoder: ± step per detent
    Inc = 2,        // button: + step per press
    Dec = 3,        // button: - step per press
    Toggle = 4,     // button: invert a bool
    Set = 5,        // button: set noun to `value`
    Follow = 6,     // switch: bool tracks switch position
    Trigger = 7,    // button: fire the noun's command
    IndEquals = 8,  // LED: lit while value == `value`
    Momentary = 9,  // button: set to `value` while held, restore on release
    IndAbove = 10,  // LED: lit while value >= `value`
    IndLevel = 11   // PWM LED: brightness follows value across range
}

/// <summary>Button gesture (firmware CsEvent); 0 for non-button types.</summary>
public enum CsEvent : byte { Press = 0, Long = 1, Double = 2 }

/// <summary>CsBinding.flags / IrCommand.flags / CsMacroStep.flags bitfield.</summary>
[Flags]
public enum CsFlags : byte
{
    None = 0,
    Invert = 0x01,   // input active-high w/ pull-down; LED active-low
    Reverse = 0x02,  // pot / encoder: invert direction
    Wrap = 0x04,     // enum STEP/INC/DEC wraps around
    Accel = 0x08,    // encoder only: fast rotation multiplies step
    Repeat = 0x10,   // button INC/DEC on press: auto-repeat while held
    // 0x20 is refused (it marked a channel group before caps v27). The two below
    // are refused on a record with fewer than two channels.
    MatchAbs = 0x40,   // pot ADJUST: drive the channels identical, not offset-preserving
    RequireAll = 0x80  // IND_EQUALS/IND_ABOVE: lit when every channel matches, not any
}

/// <summary>Noun value shape (firmware CS_KIND_*).</summary>
public enum CsKind : byte
{
    Continuous = 0, Bool = 1, Enum = 2,
    /// <summary>caps v24: text with no value, display pages only.</summary>
    Text = 3
}

/// <summary>Noun unit; fixes the wire encoding of value/range/step and the
/// stepping law (firmware CS_UNIT_*). <c>Ms</c> is a caps-v4 addition (8.8
/// milliseconds, linear, default step 0.1 ms) used by OutputDelay.</summary>
public enum CsUnit : byte
{
    None = 0, Db = 1, Hz = 2, Q = 3, Percent = 4, Ms = 5,
    /// <summary>caps v20: plain integer ms, log stepping (step in 8.8 octaves),
    /// for spans past 8.8's 127 ms.</summary>
    MsLog = 6,
    /// <summary>caps v26: plain integer kbit/s, linear stepping.</summary>
    Kbps = 7
}

/// <summary>What a noun's <c>targets</c> bits address (firmware CS_TARGET_*).</summary>
public enum CsTarget : byte
{
    None = 0, InputCh = 1, OutputCh = 2, DspCh = 3, DspBand = 4,
    /// <summary>caps v17: a binding slot (0..15) holding an aux output; index 0.</summary>
    Aux = 5
}

/// <summary>Pin capability required by a type (firmware CS_PINCLASS_*).</summary>
public enum CsPinClass : byte { Any = 0, Adc = 1 }

/// <summary>IR protocol of a learned code (firmware CS_IR_PROTO_*).</summary>
public enum CsIrProto : byte { None = 0, Nec = 1, Rc5 = 2, Rc6 = 3, Hash = 4 }

/// <summary>IR learn engine state (firmware CS_IR_LEARN_*).</summary>
public enum CsIrLearnState : byte { Idle = 0, Armed = 1, Done = 2, Timeout = 3 }

/// <summary>Control-surface deferred-apply status codes. 0x00..0x05 reuse the
/// shared PIN_CONFIG_* namespace (see Usb PinConfigResult); 0x10 and up are the
/// CS extension; 0xFE and 0xFF are this app's own.</summary>
public static class CsStatus
{
    public const byte Success = 0x00;      // PIN_CONFIG_SUCCESS
    public const byte InvalidPin = 0x01;   // (CS: also "encoder's two pins equal")
    public const byte PinInUse = 0x02;

    public const byte InvalidSlot = 0x10;
    public const byte InvalidType = 0x11;
    public const byte InvalidNoun = 0x12;
    public const byte InvalidAction = 0x13;
    public const byte InvalidValue = 0x14;
    public const byte PinNotAdc = 0x15;
    public const byte Pending = 0x16;      // accepted, apply not yet run — poll again
    public const byte InvalidTarget = 0x17;
    public const byte InvalidEvent = 0x18;
    public const byte PwmConflict = 0x19;
    public const byte EventInUse = 0x1A;
    public const byte Busy = 0x1B;
    public const byte IrInUse = 0x1D;
    public const byte NoIr = 0x1E;
    public const byte InvalidMacro = 0x20;  // v9: bad macro index or step count
    public const byte InvalidStep = 0x21;   // v9: macro step record invalid
    public const byte DisplayInUse = 0x22;  // v10: another slot already holds the display
    public const byte PinNotI2c = 0x23;     // v10: SDA/SCL are not a valid same-instance pair
    public const byte I2cInUse = 0x24;      // v10: that I2C instance belongs to the control interface
    public const byte InvalidPage = 0x25;   // v10: display config or page record invalid
    public const byte InvalidAux = 0x26;    // v17: target slot is not an aux output (or the wrong kind)
    public const byte InvalidTrigger = 0x27;  // v28: a trigger or condition the device cannot use
    public const byte ConditionFalse = 0x28;  // v28: a macro run by hand whose conditions do not hold

    /// <summary>App-local: the record names a function that may be set up over USB
    /// only, and this link is not USB.</summary>
    public const byte WiredOnly = 0xFE;
    /// <summary>App-local: the transfer failed, so nothing is known to have changed.</summary>
    public const byte TransferFailed = 0xFF;

    /// <summary>Human-readable message for a CS status code.</summary>
    public static string Message(byte code) => code switch
    {
        Success => "OK",
        InvalidPin => "Invalid pin (or encoder pins are equal)",
        PinInUse => "Pin already in use by another peripheral",
        InvalidSlot => "Invalid slot",
        InvalidType => "Invalid component type",
        InvalidNoun => "Parameter not available on this device",
        InvalidAction => "Action not valid for this parameter",
        InvalidValue => "Invalid value",
        PinNotAdc => "This control needs an ADC pin (GPIO 26–28)",
        Pending => "Applying…",
        InvalidTarget => "A selected channel or band is not available for this function",
        InvalidEvent => "Invalid button event",
        PwmConflict => "PWM slice already driven by another LED",
        EventInUse => "That button gesture is already bound on this pin",
        Busy => "Device busy — try again",
        IrInUse => "An IR receiver is already configured",
        NoIr => "No IR receiver is active",
        InvalidMacro => "The automation or its number of actions isn't valid",
        InvalidStep => "An action of the automation isn't valid",
        DisplayInUse => "A display is already configured",
        PinNotI2c => "Those pins aren't an I2C pair — SDA must be an even GPIO",
        I2cInUse => "That I2C bus belongs to the external control interface",
        InvalidPage => "Invalid display setting or page",
        InvalidAux => "That slot does not hold an aux output of this kind",
        InvalidTrigger => "A trigger or condition isn't valid on this device",
        ConditionFalse => "Not run: its conditions are not met right now",
        WiredOnly => "This can only be set up over USB. Connect the DSPi by USB and try again",
        _ => "Failed to apply the change"
    };

    /// <summary>The same for an automation, where a USB-only function is one of
    /// several actions.</summary>
    public static string AutomationMessage(byte code) => code == WiredOnly
        ? "One of its actions can only be used over USB. Connect the DSPi by USB and try again"
        : Message(code);

    /// <summary>Why a stored control is not running, from its slot's health.</summary>
    public static string InactiveReason(byte code) => code == InvalidTarget
        ? "Not running: a selected channel is not available on this device. Choose other channels, then apply."
        : $"Not running: {Lower(Message(code))}.";

    /// <summary>A message as part of a longer sentence. An abbreviation keeps its
    /// capitals.</summary>
    public static string Lower(string text) =>
        text.Length > 1 && char.IsUpper(text[0]) && !char.IsUpper(text[1]) ? char.ToLowerInvariant(text[0]) + text[1..] : text;
}

/// <summary>Shared constants for the control-surface feature.</summary>
public static class CsLimits
{
    public const int MaxBindings = 16;
    public const int MaxIrCommands = 16;   // caps v6 doubled the table from 8
    public const int MaxMacros = 8;        // caps v9
    public const int MaxMacroSteps = 8;    // caps v9
    public const int MaxDisplayPages = 16; // caps v10
    public const int MaxAutoEvents = 3;     // caps v28, per automation
    public const int MaxAutoConditions = 3; // caps v28
    public const int NameLen = 32;          // per-slot name buffer, NUL-terminated
    public const int PageLabelBytes = 18;   // display page label, UTF-8, without its NUL
    /// <summary>The first caps version whose records hold a channel mask, and the
    /// only record layout this app reads or writes.</summary>
    public const int MinCapsVersion = 27;
    /// <summary>The first caps version with triggers for macros.</summary>
    public const int AutomationsCapsVersion = 28;
    public const byte GpioUnused = 0xFF;
    public const byte LastSlotIrFlag = 0x80;// high bit of LastSlot marks an IR sub-slot
    public const byte LastSlotMacroFlag = 0x60; // v9: LastSlot tag for a macro header/step SET
    public const byte LastSlotAutoFlag = 0x70;  // v28: LastSlot tag for a trigger SET
    /// <summary>v10: LastSlot tag for a display SET — bare for the config,
    /// 0x50 | page for one page. The config and page 0 therefore share a byte,
    /// which is only unambiguous while one display write is in flight.</summary>
    public const byte LastSlotDisplayFlag = 0x50;
    public const byte MacroIdle = 0xFF;     // CsExtStatusPacket.MacroRunning when nothing runs
    public const byte NdfDeferred = 0x01;   // CsNounDesc.dflags
    /// <summary>caps v24: a display page may show the noun although its action
    /// mask is 0 (the Bluetooth now-playing text).</summary>
    public const byte NdfDisplay = 0x02;
    /// <summary>Scroll time per column of a text page while
    /// <see cref="CsDisplayCfg.ScrollStep"/> is 0 (caps v24).</summary>
    public const int DisplayScrollDefaultMs = 350;
    /// <summary>Highest per-LED brightness ceiling (caps v12). The field is a
    /// percentage of full duty; 0 means unset, which is also full.</summary>
    public const byte LedBrightMax = 100;
    /// <summary>The dwell floor the firmware enforces in either cycle mode
    /// (0.1 s units), rejected below it rather than clamped.</summary>
    public const ushort DisplayMinDwell = 10;

    /// <summary>Macro step <c>pre_delay</c> is in 10 ms units; the indicator
    /// <c>on_delay</c>/<c>off_delay</c> pair is in 0.1 s units.</summary>
    public const double MacroDelayUnitSeconds = 0.01;
    public const double IndicatorDelayUnitSeconds = 0.1;
    /// <summary>A trigger's <c>hold_off</c> and <c>release</c>.</summary>
    public const double TriggerDelayUnitSeconds = 0.01;
    /// <summary>The release delay the firmware uses while the field is 0.</summary>
    public const double TriggerReleaseDefaultSeconds = 2;
    /// <summary>The hold-off a new trigger starts with: half a second.</summary>
    public const ushort TriggerHoldOffDefault = 50;
}

// ─────────────────────────────────────────────────────────────────────────────
// Fixed-point wire encoding helpers (firmware unit encoding; mirror the macOS
// csEncode*/csDecode* helpers verbatim — the 8.8 encoding and "step in octaves
// for Hz/Q" law are load-bearing).
// ─────────────────────────────────────────────────────────────────────────────
public static class CsWire
{
    /// <summary>Units whose value/range are 8.8 signed fixed point (1.0 = 256).</summary>
    public static bool UnitIsFixedPoint(CsUnit u) =>
        u is CsUnit.Db or CsUnit.Q or CsUnit.Percent or CsUnit.Ms;

    /// <summary>Units whose step is in octaves (log stepping) rather than in
    /// the unit itself.</summary>
    public static bool UnitStepsInOctaves(CsUnit u) => u is CsUnit.Hz or CsUnit.Q or CsUnit.MsLog;

    /// <summary>Encode a value/range operand for a noun's unit. DB/Q/PERCENT/MS
    /// use 8.8; NONE, HZ, MS_LOG and KBPS are plain integers.</summary>
    public static short EncodeValue(double v, CsUnit u) =>
        (short)Math.Round(UnitIsFixedPoint(u) ? v * 256.0 : v);

    public static double DecodeValue(short raw, CsUnit u) =>
        UnitIsFixedPoint(u) ? raw / 256.0 : raw;

    /// <summary>Encode a step operand. Everything except NONE is scaled ×256 —
    /// for HZ/Q the value is in octaves (256 = 1 octave); for DB/PERCENT/MS/KBPS it is
    /// a linear step in the unit. NONE (bool/enum) is a plain position count.</summary>
    public static short EncodeStep(double v, CsUnit u) =>
        (short)Math.Round(u == CsUnit.None ? v : v * 256.0);

    public static double DecodeStep(short raw, CsUnit u) =>
        u == CsUnit.None ? raw : raw / 256.0;

    public static string UnitSymbol(CsUnit u) => u switch
    {
        CsUnit.Db => "dB",
        CsUnit.Hz => "Hz",
        CsUnit.Q => "Q",
        CsUnit.Percent => "%",
        CsUnit.Ms or CsUnit.MsLog => "ms",
        CsUnit.Kbps => "kbps",
        _ => ""
    };

    /// <summary>The step the firmware applies when a binding leaves <c>step</c>
    /// at 0, in the unit's own terms (octaves for the log units). Display only.</summary>
    public static double DefaultStep(CsUnit u) => u switch
    {
        CsUnit.Hz or CsUnit.Q or CsUnit.MsLog => 1.0 / 12.0,  // 1/12 octave
        CsUnit.Ms => 0.1,                     // caps v4: ms detents are finer
        CsUnit.None => 1,                     // one enum position
        _ => 1                                // 1 dB / 1 % / 1 kbps
    };

    /// <summary>A value with its unit, in the decimals its unit is read in.</summary>
    public static string FormatValue(double v, CsUnit u)
    {
        string n = v.ToString("F" + (u == CsUnit.None ? 0 : Decimals(u)), System.Globalization.CultureInfo.InvariantCulture);
        return u switch
        {
            CsUnit.None => n,
            CsUnit.Q => $"Q {n}",
            _ => $"{n} {UnitSymbol(u)}",
        };
    }

    public static int Decimals(CsUnit u) => u switch
    {
        CsUnit.Hz or CsUnit.Percent or CsUnit.MsLog or CsUnit.Kbps => 0,
        CsUnit.Q or CsUnit.Ms => 2,
        _ => 1,
    };

    /// <summary>What one wheel notch moves a value field by.</summary>
    public static double FieldStep(CsUnit u) => u switch
    {
        CsUnit.Hz or CsUnit.MsLog or CsUnit.Kbps => 10,
        CsUnit.Percent => 1,
        CsUnit.Q or CsUnit.Ms => 0.1,
        _ => 0.5,
    };

    /// <summary>Write a NUL-terminated name field of <paramref name="size"/> bytes,
    /// cut at a character so the terminator always fits.</summary>
    public static void WriteName(string name, byte[] dest, int offset, int size = CsLimits.NameLen)
    {
        if (string.IsNullOrEmpty(name)) return;
        System.Text.Encoding.UTF8.GetBytes(ChannelNameLimit.Fit(name, size - 1)).CopyTo(dest, offset);
    }

    /// <summary>Read a NUL-terminated name field of <paramref name="size"/> bytes.</summary>
    public static string ReadName(byte[] src, int offset, int size = CsLimits.NameLen)
    {
        int end = offset;
        int limit = Math.Min(src.Length, offset + size);
        while (end < limit && src[end] != 0) end++;
        return System.Text.Encoding.UTF8.GetString(src, offset, end - offset);
    }

    public static string IrProtocolName(CsIrProto p) => p switch
    {
        CsIrProto.Nec => "NEC",
        CsIrProto.Rc5 => "RC5",
        CsIrProto.Rc6 => "RC6",
        CsIrProto.Hash => "Generic",
        _ => "None"
    };
}

/// <summary>Client-side display metadata, in the macOS Console's names, for the nouns (the wire format
/// carries no strings). Kept minimal — the picker still reads availability,
/// ranges, units and targets from caps.</summary>
public static class CsNounInfo
{
    private static readonly string[] Names =
    {
        "Volume", "Master Volume", "Mute", "Loudness", "Crossfeed",
        "Volume Leveller", "Preset", "Input Source", "Clipping", "EQ Bypass",
        "LG Sound Sync", "Crossfeed Preset", "Crossfeed ITD", "Leveller Amount",
        "Leveller Speed", "Leveller Lookahead", "Input Preamp", "Output Gain",
        "Output Mute", "Output Enable", "Filter Frequency", "Filter Gain",
        "Filter Q", "Filter Type", "Filter Bypass", "Signal Generator",
        "DAC Mute Test", "Channel Clipping", "Channel Level", "S/PDIF Lock", "Sample Rate",
        "USB Streaming", "ADAT Active", "LG Source Present", "LG Muted",
        // caps v4
        "Upmixer", "Upmixer Centre Mode", "Upmixer Surround Mode",
        "Upmixer Strength", "Upmixer Width", "Upmixer Presence",
        "Psychoacoustic Bass", "Psych Bass Cutoff Frequency", "Psych Bass Harmonics",
        "Psych Bass Drive", "Psych Bass Character", "Psych Bass Original Level",
        "Output Delay", "Preset Reload",
        // caps v7
        "Loudness Reference SPL", "Loudness Intensity",
        // caps v8 / v9
        "Input Signal Level", "Running Automation",
        // caps v10. The three display nouns name what the control does rather
        // than leaning on a "Display" prefix — a page picker that reads "Show
        // Page" and an arming button that reads "Allow Editing" each say it
        // once. "Browse/Adjust" is both halves of PAGE_VALUE: gated behind
        // arming it moves through pages, armed it moves the shown value.
        "CPU Load", "Show Page", "Allow Editing", "Browse/Adjust",
        // caps v14-v16
        "Subharmonic Synthesizer", "Subharm 24-36 Hz Level", "Subharm 36-56 Hz Level",
        "Subharm LF Boost", "Subharm 56-80 Hz Level", "Subharm Selectivity",
        "Subharm Selectivity Depth", "Subharm Selectivity Hold", "Subharm Sub Ceiling",
        "Subharm Pair Link", "Subharm Solo",
        // caps v17/v18: named after what they do; the target is the output.
        "Aux Switch", "Aux Level",
        // caps v19
        "Tube Modeller", "Tube Drive", "Tube Type", "Tube Mix",
        // caps v20
        "Output Limiter", "Limiter Threshold", "Limiter Release", "Limiter Link Group",
        "Limiter Gain Reduction",
        // caps v21 / v22
        "Save Preset", "Target Latency",
        // caps v23 / v24
        "Bluetooth Play", "Bluetooth Pause", "Bluetooth Stop", "Bluetooth Next Track",
        "Bluetooth Previous Track", "Bluetooth Play/Pause",
        "Bluetooth Title", "Bluetooth Artist", "Bluetooth Album", "Bluetooth Playing State",
        "Bluetooth Track Progress", "Bluetooth Now Playing", "Bluetooth Track",
        // caps v25 - v27. The enables carry the family's name, like Loudness.
        "Wi-Fi Status", "Wi-Fi IP Address", "Wi-Fi Signal", "Wi-Fi Connected", "Wi-Fi",
        "Bluetooth", "AirPlay", "Bluetooth Stream", "Bluetooth Bitrate", "Bluetooth Signal",
        "Bluetooth Buffer", "AirPlay Stream", "AirPlay Bitrate", "S/PDIF Format",
        "Bluetooth Connected", "Previous Preset",
        // caps v28. Beside "Run Automation" in one menu, "Automations" would read
        // as the same thing.
        "Automatic Runs",
        // caps v29 / v30
        "Tone", "Tone Bass", "Tone Treble", "Tone Tilt", "Tone Mode",
    };

    private static readonly string[] SubharmSelectNames = { "All", "Percussive", "Sustained" };

    // Value labels for the enum-kind nouns. The picker only uses as many entries
    // as the noun's caps enum_count reports, and falls back to the bare index for
    // anything past the end, so a firmware that grows an enum still works.
    private static readonly string[] PresetNames =
        { "Preset 1", "Preset 2", "Preset 3", "Preset 4", "Preset 5",
          "Preset 6", "Preset 7", "Preset 8", "Preset 9", "Preset 10" };

    private static readonly string[] InputSourceNames =
        { "USB", "S/PDIF", "I2S", "ADAT", "S/PDIF 2", "S/PDIF 3", "S/PDIF 4", "Bluetooth", "AirPlay", "VBAN" };

    private static readonly string[] CrossfeedPresetNames =
        { "Default", "Chu Moy", "Jan Meier", "Custom" };

    private static readonly string[] LevellerSpeedNames = { "Slow", "Medium", "Fast" };

    // Indexed by the wire FilterType value. Firmware only cycles 0-10 from the
    // front panel, but a band can hold any PEQ type the host wrote, so the table
    // covers the whole PEQ block.
    private static readonly string[] FilterTypeNames =
        { "Flat", "Peaking", "Low Shelf", "High Shelf", "High Cut 12dB", "Low Cut 12dB",
          "Notch", "All Pass", "All Pass (1st)", "Low Shelf (1st)",
          "High Shelf (1st)", "Linkwitz Transform", "High Cut 6dB", "Low Cut 6dB" };

    private static readonly string[] SpdifFormatNames = { "PCM", "AC-3", "DTS", "Other Bitstream" };
    private static readonly string[] ToneModeNames = { "Standard", "Quad 33", "Quad 34" };
    private static readonly string[] SampleRateNames = { "44.1 kHz", "48 kHz", "96 kHz" };

    // Both wire 0/1/2; the app shows the upmixer's product mode names. The centre
    // enum puts Off last (appended at caps v5) while the surround enum puts it first.
    private static readonly string[] UpmixCenterModeNames = { "Sinner", "Logician", "Off" };
    private static readonly string[] UpmixSurroundModeNames = { "Off", "Sinner", "Logician" };

    /// <summary>Label for one value of an enum-kind noun, e.g. "S/PDIF" for
    /// InputSource 1. Falls back to the plain index for unknown nouns/values.</summary>
    public static string EnumLabel(int noun, int value)
    {
        var table = (CsNoun)noun switch
        {
            CsNoun.Preset => PresetNames,
            CsNoun.InputSource => InputSourceNames,
            CsNoun.CrossfeedPreset => CrossfeedPresetNames,
            CsNoun.LevellerSpeed => LevellerSpeedNames,
            CsNoun.FilterType => FilterTypeNames,
            CsNoun.SampleRate => SampleRateNames,
            CsNoun.SpdifFormat => SpdifFormatNames,
            CsNoun.ToneMode => ToneModeNames,
            CsNoun.UpmixCenterMode => UpmixCenterModeNames,
            CsNoun.UpmixSurroundMode => UpmixSurroundModeNames,
            CsNoun.SubharmSelect => SubharmSelectNames,
            CsNoun.TubeType => TubeTables.Types.Select((_, i) => TubeTables.TypeName(i)).ToArray(),
            CsNoun.LimiterLink => Enumerable.Range(0, LimiterLimits.LinkGroupMax + 1).Select(LimiterLimits.LinkGroupName).ToArray(),
            // The nominal targets; the app labels from the device's own table
            // when it has read one.
            CsNoun.OutputLatency => OutputLatency.FallbackLabels,
            _ => null
        };
        if (table != null && value >= 0 && value < table.Length) return table[value];
        string index = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (CsNoun)noun switch
        {
            CsNoun.SpdifFormat => $"Format {index}",
            CsNoun.ToneMode => $"Mode {index}",
            _ => index,
        };
    }

    /// <summary>The words for the two states of an on/off noun.</summary>
    public static string BoolLabel(int noun, bool on) => (CsNoun)noun switch
    {
        CsNoun.Clip or CsNoun.ClipCh => on ? "Clipping" : "Not clipping",
        CsNoun.UserMute or CsNoun.OutputMute or CsNoun.LgMuted => on ? "Muted" : "Unmuted",
        CsNoun.SpdifLock => on ? "Locked" : "Unlocked",
        CsNoun.UsbStreaming or CsNoun.AdatActive or CsNoun.Siggen => on ? "Active" : "Idle",
        CsNoun.LgPresent => on ? "Present" : "Absent",
        CsNoun.BtPlaying => on ? "Playing" : "Not playing",
        CsNoun.WifiConnected => on ? "Connected" : "Offline",
        CsNoun.BtConnected => on ? "Connected" : "Not connected",
        _ => on ? "On" : "Off",
    };

    /// <summary>A filter band a noun addresses: PEQ bands 0-9, crossover bands 20-23.</summary>
    public static string BandName(int band) =>
        band is >= 20 and <= 23 ? $"Crossover {band - 19}" : $"PEQ {band + 1}";

    public static string Name(int noun) =>
        noun >= 0 && noun < Names.Length ? Names[noun] : $"Noun {noun}";

    public static string Name(CsNoun noun) => Name((int)noun);

    /// <summary>The name a control's editor shows for a noun, which for a few
    /// depends on whether the control acts or indicates: a button clears
    /// clipping where an LED shows it.</summary>
    public static string Name(int noun, CsType type)
    {
        bool indicator = type is CsType.Led or CsType.LedPwm;
        return (CsNoun)noun switch
        {
            CsNoun.Clip when !indicator => "Clear Clipping",
            CsNoun.DacMuteTest when !indicator => "Test DAC Mute",
            CsNoun.PresetReload when !indicator => "Reload Preset",
            CsNoun.Macro when !indicator => "Run Automation",
            _ => Name(noun),
        };
    }

    /// <summary>One family of the function menu: its title, the noun that
    /// switches the feature on and off (labelled Enable/Disable inside it), its
    /// nouns in the order the menu lists them, and the word dropped from a name
    /// inside it, which the title already says.</summary>
    public sealed record Category(string Title, CsNoun? Enable, CsNoun[] Nouns, string? Strip = null);

    /// <summary>The function menu's families, in the macOS Console's order. A noun
    /// in none of them is listed under Other.</summary>
    public static readonly Category[] Categories =
    {
        new("Volume & Mute", null, new[] { CsNoun.UserVolume, CsNoun.MasterVolume, CsNoun.UserMute }),
        new("Loudness", CsNoun.Loudness, new[] { CsNoun.Loudness, CsNoun.LoudnessSpl, CsNoun.LoudnessIntensity }, "Loudness"),
        new("Tone", CsNoun.Tone, new[] { CsNoun.Tone, CsNoun.ToneMode, CsNoun.ToneBass, CsNoun.ToneTreble, CsNoun.ToneTilt }, "Tone"),
        new("Crossfeed", CsNoun.Crossfeed, new[] { CsNoun.Crossfeed, CsNoun.CrossfeedPreset, CsNoun.CrossfeedItd }, "Crossfeed"),
        new("Volume Leveller", CsNoun.Leveller, new[] { CsNoun.Leveller, CsNoun.LevellerAmount, CsNoun.LevellerSpeed,
            CsNoun.LevellerLookahead }, "Leveller"),
        new("Psychoacoustic Bass", CsNoun.Psybass, new[] { CsNoun.Psybass, CsNoun.PsybassCutoff, CsNoun.PsybassHarmonics,
            CsNoun.PsybassDrive, CsNoun.PsybassCharacter, CsNoun.PsybassOriginal }, "Psych Bass"),
        new("Subharmonic Synth", CsNoun.Subharm, new[] { CsNoun.Subharm, CsNoun.SubharmLow, CsNoun.SubharmHigh, CsNoun.SubharmTop,
            CsNoun.SubharmBoost, CsNoun.SubharmSelect, CsNoun.SubharmDepth, CsNoun.SubharmHold, CsNoun.SubharmCeiling,
            CsNoun.SubharmLink, CsNoun.SubharmSolo }, "Subharm"),
        new("Tube Modeller", CsNoun.Tube, new[] { CsNoun.Tube, CsNoun.TubeType, CsNoun.TubeDrive, CsNoun.TubeMix }, "Tube"),
        new("Upmixer", CsNoun.Upmix, new[] { CsNoun.Upmix, CsNoun.UpmixCenterMode, CsNoun.UpmixSurroundMode,
            CsNoun.UpmixStrength, CsNoun.UpmixWidth, CsNoun.UpmixPresence }, "Upmixer"),
        new("Output Limiter", CsNoun.Limiter, new[] { CsNoun.Limiter, CsNoun.LimiterThreshold, CsNoun.LimiterRelease,
            CsNoun.LimiterLink, CsNoun.LimiterGr }, "Limiter"),
        new("Device", null, new[] { CsNoun.Preset, CsNoun.PresetPrevious, CsNoun.PresetReload, CsNoun.PresetSave,
            CsNoun.InputSource, CsNoun.LgSync, CsNoun.OutputLatency }),
        new("Bluetooth", CsNoun.BtEnable, new[] { CsNoun.BtEnable, CsNoun.BtPlayPause, CsNoun.BtPlay, CsNoun.BtPause,
            CsNoun.BtStop, CsNoun.BtNext, CsNoun.BtPrev, CsNoun.BtConnected, CsNoun.BtPlaying, CsNoun.BtProgress,
            CsNoun.BtNowPlaying, CsNoun.BtTrack, CsNoun.BtTitle, CsNoun.BtArtist, CsNoun.BtAlbum,
            CsNoun.BtStream, CsNoun.BtBitrate, CsNoun.BtSignal, CsNoun.BtBuffer }, "Bluetooth"),
        new("AirPlay", CsNoun.AirplayEnable, new[] { CsNoun.AirplayEnable, CsNoun.AirplayStream, CsNoun.AirplayBitrate }, "AirPlay"),
        new("Wi-Fi", CsNoun.WifiEnable, new[] { CsNoun.WifiEnable, CsNoun.WifiStatus, CsNoun.WifiIp, CsNoun.WifiRssi,
            CsNoun.WifiConnected }, "Wi-Fi"),
        new("Channels", null, new[] { CsNoun.Preamp, CsNoun.OutputGain, CsNoun.OutputMute, CsNoun.OutputEnable, CsNoun.OutputDelay }),
        new("Filters", null, new[] { CsNoun.EqBypass, CsNoun.FilterFreq, CsNoun.FilterGain, CsNoun.FilterQ,
            CsNoun.FilterType, CsNoun.FilterBypass }, "Filter"),
        new("Tools", null, new[] { CsNoun.Macro, CsNoun.AutomationArm, CsNoun.Siggen, CsNoun.DacMuteTest, CsNoun.Clip }),
        new("Display", null, new[] { CsNoun.DisplayPage, CsNoun.PageValue, CsNoun.DisplayEdit }),
        new("Auxiliary Outputs", CsNoun.Aux, new[] { CsNoun.Aux, CsNoun.AuxLevel }, "Aux"),
        new("Status", null, new[] { CsNoun.CpuLoad, CsNoun.ClipCh, CsNoun.Level, CsNoun.InputLevelMax, CsNoun.SpdifLock,
            CsNoun.SpdifFormat, CsNoun.SampleRate, CsNoun.UsbStreaming, CsNoun.AdatActive, CsNoun.LgPresent, CsNoun.LgMuted }),
    };

    private static readonly string[] AutomationFirst = { "Status", "Device", "Bluetooth", "Wi-Fi", "AirPlay", "Volume & Mute" };

    /// <summary>The same families with those automations are usually about first.</summary>
    public static readonly Category[] AutomationCategories =
        AutomationFirst.Select(t => Categories.Single(c => c.Title == t))
            .Concat(Categories.Where(c => !AutomationFirst.Contains(c.Title))).ToArray();

    /// <summary>A noun's label inside its family's submenu, where the family
    /// title already says what it belongs to.</summary>
    public static string MenuLabel(int noun, CsType type, Category? category)
    {
        // An indicator or a display page (CsType.None) shows the state rather
        // than changing it.
        if (category?.Enable is { } enable && (int)enable == noun)
            return type is CsType.Led or CsType.LedPwm or CsType.None ? "Enabled" : "Enable/Disable";
        string name = Name(noun, type);
        return category?.Strip is { } strip && name.StartsWith(strip + " ", StringComparison.Ordinal)
            ? name[(strip.Length + 1)..] : name;
    }

    /// <summary>What a Bluetooth transport trigger sends, for the binding
    /// summary ("Press to send Next Track to the Bluetooth device."), or null
    /// for any other noun.</summary>
    public static string? BtTransportCommand(int noun) => (CsNoun)noun switch
    {
        CsNoun.BtPlay => "Play",
        CsNoun.BtPause => "Pause",
        CsNoun.BtStop => "Stop",
        CsNoun.BtNext => "Next Track",
        CsNoun.BtPrev => "Previous Track",
        CsNoun.BtPlayPause => "Play/Pause",
        _ => null,
    };

    /// <summary>What a trigger does, as the end of a sentence. Its name carries the
    /// verb ("Clear Clipping").</summary>
    public static string TriggerPhrase(int noun) => BtTransportCommand(noun) is { } cmd
        ? $"send {cmd} to the Bluetooth device"
        : (CsNoun)noun switch
        {
            CsNoun.PresetPrevious => "load the previous preset",
            CsNoun.DacMuteTest => "test DAC mute",
            _ => Name(noun, CsType.Button).ToLowerInvariant(),
        };

    // ── Which picker offers a noun (caps v24 rules; after the macOS CsCatalog) ──

    private static readonly ushort TriggerOnly = (ushort)(1 << (int)CsAction.Trigger);

    /// <summary>Nouns a control, IR command or automation action whose action mask is
    /// <paramref name="actions"/> can drive. Text never qualifies.</summary>
    public static List<int> BindableNouns(IReadOnlyList<CsNounDesc?> descs, ushort actions)
    {
        var list = new List<int>();
        for (int n = 0; n < descs.Count; n++)
            if (descs[n] is { IsBindable: true } nd && (nd.Actions & actions) != 0) list.Add(n);
        return list;
    }

    /// <summary>Nouns a trigger or condition can watch: those an indicator can show,
    /// less the running automation, which the firmware refuses in a term.</summary>
    public static List<int> WatchableNouns(IReadOnlyList<CsNounDesc?> descs)
    {
        var list = BindableNouns(descs, (1 << (int)CsAction.IndEquals) | (1 << (int)CsAction.IndAbove) | (1 << (int)CsAction.IndLevel));
        list.Remove((int)CsNoun.Macro);
        return list;
    }

    /// <summary>Nouns a display page can show: every displayable noun but the
    /// three display nouns and the trigger-only ones, which have no value to show
    /// (caps v24 refuses them; hidden on every version). The macro noun stays: its
    /// live read is the running macro.</summary>
    public static List<int> DisplayPageNouns(IReadOnlyList<CsNounDesc?> descs)
    {
        var list = new List<int>();
        for (int n = 0; n < descs.Count; n++)
        {
            if (n is (int)CsNoun.DisplayPage or (int)CsNoun.DisplayEdit or (int)CsNoun.PageValue) continue;
            if (descs[n] is { IsDisplayable: true } nd && nd.Actions != TriggerOnly) list.Add(n);
        }
        return list;
    }

    /// <summary>Whether the table serves any text page (the radio build's now
    /// playing items, caps v24): the only thing the scroll speed applies to.</summary>
    public static bool HasTextPages(IReadOnlyList<CsNounDesc?> descs) =>
        descs.Any(nd => nd is { Kind: CsKind.Text, IsDisplayable: true });

    /// <summary>The page picker's button caption. A stored page may hold a noun
    /// the list no longer offers; it still reads by name so it can be replaced.</summary>
    public static string DisplayPageNounLabel(int noun) => Name(noun).Replace("Frequency", "Freq");

    /// <summary>Whether the device takes a record naming this noun, or runs a macro
    /// holding one, over USB alone (firmware <c>cs_noun_usb_only()</c>).</summary>
    public static bool UsbOnly(int noun) => (CsNoun)noun is CsNoun.BtEnable or CsNoun.AirplayEnable;

    /// <summary>The noun whose range a page's bar plots. Now Playing borrows the
    /// track progress (firmware <c>disp_bar_noun()</c>); its descriptor cannot say so.</summary>
    public static int BarNoun(int noun, IReadOnlyList<CsNounDesc?> descs) =>
        noun == (int)CsNoun.BtNowPlaying && noun < descs.Count
            && descs[noun] is { Kind: CsKind.Text, IsDisplayable: true }
            ? (int)CsNoun.BtProgress
            : noun;

    /// <summary>Whether a page may carry a level bar (caps v13): the firmware
    /// accepts it only when the bar noun is continuous with a non-empty range.</summary>
    public static bool BarAllowed(int noun, IReadOnlyList<CsNounDesc?> descs)
    {
        int bar = BarNoun(noun, descs);
        if (bar < 0 || bar >= descs.Count || descs[bar] is not { } nd) return false;
        return nd.Kind == CsKind.Continuous && nd.Max > nd.Min;
    }

    /// <summary>The family a noun is listed under, or null for Other.</summary>
    public static Category? CategoryOf(int noun) =>
        Categories.FirstOrDefault(c => c.Nouns.Any(n => (int)n == noun));
}

// ─────────────────────────────────────────────────────────────────────────────
// Wire structs
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>The 24-byte CsBinding wire struct (CS.BINDING). A default (all-zero)
/// instance is the "cleared slot" blob (type = None). A configured single-pin
/// binding must set <see cref="Gpio1"/> to 0xFF.</summary>
public sealed class CsBinding
{
    public const int WireSize = 24;

    public CsType Type;         // @0
    public byte Noun;           // @1  CsNoun
    public byte Action;         // @2  CsAction
    public CsFlags Flags;       // @3
    public byte Gpio0;          // @4  primary GPIO
    public byte Gpio1 = CsLimits.GpioUnused; // @5  second GPIO (encoder); 0xFF = single-pin
    /// <summary>@6 bit n = channel n in the noun's own target space. 0 on an
    /// untargeted noun or a container; on a targeted noun 0 is refused in a write,
    /// but the device may hold such a record: an idle one whose channel group was
    /// empty when the firmware converted it.</summary>
    public ushort Targets;
    public byte Event;          // @8  CsEvent (buttons); 0 otherwise
    public byte Index;          // @9  filter band (DSP_BAND nouns), display model
    /// <summary>@10 caps v12: brightness ceiling as a percentage of full duty
    /// (1..100; 0 = unset = full). It scales the computed duty rather than clipping
    /// it, so an IND_LEVEL meter keeps its whole sweep and only its top end moves.
    /// LedPwm only: the firmware rejects a non-zero value on any other type.</summary>
    public byte BaseBright;
    /// <summary>@11 caps v18: type extras, <see cref="CsAuxExtras"/> on an aux
    /// slot; every other type writes 0.</summary>
    public byte Extras;
    public short Value;         // @12 SET/MOMENTARY / IND comparand (unit-encoded)
    public short Step;          // @14 STEP/INC/DEC size; 0 = unit default
    public short RangeMin;      // @16 pot/IND_LEVEL span low; both 0 = full range
    public short RangeMax;      // @18 pot/IND_LEVEL span high
    public ushort OnDelay;      // @20 caps v8: TON filter, 0.1 s units (LED IND_EQUALS/IND_ABOVE only)
    public ushort OffDelay;     // @22 caps v8: TOF filter, same units and rules

    /// <summary>Either aux output type (caps v18).</summary>
    public bool IsAux => Type is CsType.AuxOut or CsType.AuxPwm;

    /// <summary>A type that carries no function of its own: its records live
    /// elsewhere (IR, display) or name it as their target (aux).</summary>
    public bool IsContainer => IsAux || Type is CsType.Ir or CsType.Display;

    public bool IsConfigured => Type != CsType.None;

    /// <summary>A fresh cleared-slot binding (gpio1 = 0 so the blob is all-zero).</summary>
    public static CsBinding Cleared() => new() { Gpio1 = 0 };

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = (byte)Type;
        b[1] = Noun;
        b[2] = Action;
        b[3] = (byte)Flags;
        b[4] = Gpio0;
        b[5] = Gpio1;
        BitConverter.GetBytes(Targets).CopyTo(b, 6);
        b[8] = Event;
        b[9] = Index;
        b[10] = BaseBright;
        b[11] = Extras;
        BitConverter.GetBytes(Value).CopyTo(b, 12);
        BitConverter.GetBytes(Step).CopyTo(b, 14);
        BitConverter.GetBytes(RangeMin).CopyTo(b, 16);
        BitConverter.GetBytes(RangeMax).CopyTo(b, 18);
        BitConverter.GetBytes(OnDelay).CopyTo(b, 20);
        BitConverter.GetBytes(OffDelay).CopyTo(b, 22);
        return b;
    }

    public static CsBinding? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsBinding
        {
            Type = (CsType)d[0],
            Noun = d[1],
            Action = d[2],
            Flags = (CsFlags)d[3],
            Gpio0 = d[4],
            Gpio1 = d[5],
            Targets = BitConverter.ToUInt16(d, 6),
            Event = d[8],
            Index = d[9],
            BaseBright = d[10],
            Extras = d[11],
            Value = BitConverter.ToInt16(d, 12),
            Step = BitConverter.ToInt16(d, 14),
            RangeMin = BitConverter.ToInt16(d, 16),
            RangeMax = BitConverter.ToInt16(d, 18),
            OnDelay = BitConverter.ToUInt16(d, 20),
            OffDelay = BitConverter.ToUInt16(d, 22),
        };
    }

    public CsBinding Clone() => (CsBinding)MemberwiseClone();

    /// <summary>Wire-equality: compares the serialized bytes (ignores any
    /// reserved padding differences, which are always zero).</summary>
    public bool WireEquals(CsBinding other)
    {
        if (other == null) return false;
        var a = ToBytes();
        var b = other.ToBytes();
        for (int i = 0; i < WireSize; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}

/// <summary>The 16-byte IrCommand wire struct (CS.IR_CMD). A button-shaped command
/// fired by a learned code instead of a GPIO edge. There is no gpio/event field:
/// the receiver's pin lives on the container CsBinding (CS_TYPE_IR). An occupied
/// sub-slot with <see cref="Code"/> == 0 is rejected.</summary>
public sealed class IrCommand
{
    public const int WireSize = 16;

    public byte Noun;           // @0  CsNoun
    public byte Action;         // @1  CsAction (button subset: Inc/Dec/Toggle/Set/Trigger/Momentary)
    public CsFlags Flags;       // @2  Wrap | Repeat
    public byte Index;          // @3  filter band
    public ushort Targets;      // @4  channel bits, as CsBinding.Targets
    public short Value;         // @6  SET/MOMENTARY target (unit-encoded)
    public short Step;          // @8  INC/DEC size; 0 = unit default
    public CsIrProto Proto;     // @10 0 = empty sub-slot
    // @11 reserved
    public uint Code;           // @12 learned code, LE; 0 = never learned

    public bool IsConfigured => Proto != CsIrProto.None;

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = Noun;
        b[1] = Action;
        b[2] = (byte)Flags;
        b[3] = Index;
        BitConverter.GetBytes(Targets).CopyTo(b, 4);
        BitConverter.GetBytes(Value).CopyTo(b, 6);
        BitConverter.GetBytes(Step).CopyTo(b, 8);
        b[10] = (byte)Proto;
        BitConverter.GetBytes(Code).CopyTo(b, 12);
        return b;
    }

    public static IrCommand? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new IrCommand
        {
            Noun = d[0],
            Action = d[1],
            Flags = (CsFlags)d[2],
            Index = d[3],
            Targets = BitConverter.ToUInt16(d, 4),
            Value = BitConverter.ToInt16(d, 6),
            Step = BitConverter.ToInt16(d, 8),
            Proto = (CsIrProto)d[10],
            Code = BitConverter.ToUInt32(d, 12),
        };
    }

    public IrCommand Clone() => (IrCommand)MemberwiseClone();

    public bool WireEquals(IrCommand other)
    {
        if (other == null) return false;
        var a = ToBytes();
        var b = other.ToBytes();
        for (int i = 0; i < WireSize; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>Display label for the learned code, e.g. "NEC 0x00FF00FF".</summary>
    public string CodeLabel => IsConfigured
        ? $"{CsWire.IrProtocolName(Proto)} 0x{Code:X8}"
        : "Not learned";
}

/// <summary>The 12-byte CsMacroStep wire struct (CS.MACRO_STEP; caps v9).
/// A stripped, button-shaped binding fired by the sequencer after
/// <see cref="PreDelay"/>. An all-zero record is an empty step (skipped).</summary>
public sealed class CsMacroStep
{
    public const int WireSize = 12;

    public byte Noun;           // @0  CsNoun (never Macro — no nesting)
    public byte Action;         // @1  CsAction: Set / Toggle / Inc / Dec / Trigger
    public CsFlags Flags;       // @2  Wrap only
    public byte Index;          // @3  filter band for DSP_BAND nouns
    public ushort Targets;      // @4  channel bits, as CsBinding.Targets
    public short Value;         // @6  as CsBinding.Value
    public short Step;          // @8  INC/DEC size; 0 = unit default
    public ushort PreDelay;     // @10 delay before this step runs, 10 ms units

    /// <summary>An empty step is the all-zero record. Noun 0 with action 0
    /// (ADJUST, which no step may use) never occurs in a written step.</summary>
    public bool IsConfigured =>
        Noun != 0 || Action != 0 || Flags != CsFlags.None || Targets != 0
        || Index != 0 || Value != 0 || Step != 0 || PreDelay != 0;

    /// <summary>Delay before this step runs, in seconds.</summary>
    public double PreDelaySeconds
    {
        get => PreDelay * CsLimits.MacroDelayUnitSeconds;
        set => PreDelay = (ushort)Math.Clamp(Math.Round(value / CsLimits.MacroDelayUnitSeconds), 0, ushort.MaxValue);
    }

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = Noun;
        b[1] = Action;
        b[2] = (byte)Flags;
        b[3] = Index;
        BitConverter.GetBytes(Targets).CopyTo(b, 4);
        BitConverter.GetBytes(Value).CopyTo(b, 6);
        BitConverter.GetBytes(Step).CopyTo(b, 8);
        BitConverter.GetBytes(PreDelay).CopyTo(b, 10);
        return b;
    }

    public static CsMacroStep? FromBytes(byte[] d, int off = 0)
    {
        if (d == null || d.Length < off + WireSize) return null;
        return new CsMacroStep
        {
            Noun = d[off],
            Action = d[off + 1],
            Flags = (CsFlags)d[off + 2],
            Index = d[off + 3],
            Targets = BitConverter.ToUInt16(d, off + 4),
            Value = BitConverter.ToInt16(d, off + 6),
            Step = BitConverter.ToInt16(d, off + 8),
            PreDelay = BitConverter.ToUInt16(d, off + 10),
        };
    }

    public CsMacroStep Clone() => (CsMacroStep)MemberwiseClone();

    private static readonly CsAction[] StepActions =
        { CsAction.Set, CsAction.Toggle, CsAction.Inc, CsAction.Dec, CsAction.Trigger };

    /// <summary>The actions a step may take on a function, in menu order.</summary>
    public static List<CsAction> ActionsFor(CsNounDesc nd) => StepActions.Where(nd.SupportsAction).ToList();

    /// <summary>Operands that fit the action and function the step now has. Set
    /// starts on "on" or at the top of the range.</summary>
    public void ResetOperands(CsNounDesc nd)
    {
        var action = (CsAction)Action;
        Step = 0;
        Value = action != CsAction.Set ? (short)0 : nd.Kind switch
        {
            CsKind.Continuous => nd.MaxQ,
            CsKind.Bool => (short)1,
            _ => (short)0,
        };
        // The device refuses a wrap on anything but stepping through a list.
        if (nd.Kind != CsKind.Enum || action is not (CsAction.Inc or CsAction.Dec)) Flags &= ~CsFlags.Wrap;
    }

    public bool WireEquals(CsMacroStep other)
    {
        if (other == null) return false;
        var a = ToBytes();
        var b = other.ToBytes();
        for (int i = 0; i < WireSize; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}

/// <summary>One macro slot: the 132-byte CsMacro read back by CS.MACRO
/// (caps v9). Writing is split — the 36-byte header (name + step count) goes over
/// CS.MACRO_HEADER and each step over CS.MACRO_STEP, because a whole
/// macro exceeds the 64-byte vendor SET buffer. Write the steps first and the
/// header last so a concurrent fire never sees a count past the written steps.</summary>
public sealed class CsMacro
{
    public const int WireSize = 132;
    public const int HeaderWireSize = 36;   // CsMacroHeaderWire

    public string Name = "";    // @0  32 bytes, NUL-terminated
    public byte StepCount;      // @32 steps executed = Steps[0..StepCount-1]
    // @33..35 reserved
    public CsMacroStep[] Steps = NewSteps();   // @36, 8 × 12 bytes

    public bool IsConfigured => StepCount > 0 || Name.Length > 0;

    private static CsMacroStep[] NewSteps()
    {
        var a = new CsMacroStep[CsLimits.MaxMacroSteps];
        for (int i = 0; i < a.Length; i++) a[i] = new CsMacroStep();
        return a;
    }

    /// <summary>The 36-byte CS.MACRO_HEADER payload (name + step count).</summary>
    public byte[] HeaderToBytes()
    {
        var b = new byte[HeaderWireSize];
        CsWire.WriteName(Name, b, 0);
        b[32] = StepCount;
        return b;
    }

    public static CsMacro? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var m = new CsMacro
        {
            Name = CsWire.ReadName(d, 0),
            StepCount = d[32],
        };
        for (int i = 0; i < CsLimits.MaxMacroSteps; i++)
            m.Steps[i] = CsMacroStep.FromBytes(d, 36 + i * CsMacroStep.WireSize) ?? new CsMacroStep();
        return m;
    }

    public CsMacro Clone()
    {
        var m = (CsMacro)MemberwiseClone();
        m.Steps = new CsMacroStep[Steps.Length];
        for (int i = 0; i < Steps.Length; i++) m.Steps[i] = Steps[i].Clone();
        return m;
    }

    public bool WireEquals(CsMacro other)
    {
        if (other == null) return false;
        if (!string.Equals(Name, other.Name, StringComparison.Ordinal)) return false;
        if (StepCount != other.StepCount) return false;
        for (int i = 0; i < Steps.Length; i++)
            if (!Steps[i].WireEquals(other.Steps[i])) return false;
        return true;
    }
}

/// <summary>How a trigger or condition compares its noun (firmware CS_AUTO_OP_*).
/// EQ and NE take a bool or an enum, GE and LT a continuous noun.</summary>
public enum CsAutoOp : byte { None = 0, Eq = 1, Ne = 2, Ge = 3, Lt = 4 }

/// <summary>CsAutoTrigger.flags.</summary>
[Flags]
public enum CsAutoFlags : byte
{
    None = 0,
    Enabled = 0x01,
    GateManual = 0x02,  // the conditions apply to a run by hand too
    FireAtBoot = 0x04,  // an event already true at start-up counts
    AllEvents = 0x08    // every event must hold, not any one
}

/// <summary>One trigger or condition of an automation (8 bytes; caps v28). An empty
/// term is the all-zero record.</summary>
public sealed class CsAutoTerm
{
    public const int WireSize = 8;

    public byte Noun;           // @0
    public CsAutoOp Op;         // @1
    public CsFlags Flags;       // @2  RequireAll only
    public byte Index;          // @3  filter band
    public ushort Targets;      // @4  channel bits, as CsBinding.Targets
    public short Value;         // @6  comparand in the noun's own encoding

    public bool IsConfigured => Op != CsAutoOp.None;

    /// <summary>The state an on/off term waits for. "Is not On" and "is Off" are one
    /// test.</summary>
    public bool State
    {
        get => (Op == CsAutoOp.Ne) != (Value != 0);
        set { Op = CsAutoOp.Eq; Value = (short)(value ? 1 : 0); }
    }

    /// <summary>A valid comparison for a function: on, the first selection, or a
    /// quarter of the way up its range.</summary>
    public void ResetComparison(CsNounDesc nd)
    {
        bool number = nd.Kind == CsKind.Continuous;
        Op = number ? CsAutoOp.Ge : CsAutoOp.Eq;
        Value = number ? (short)(nd.MinQ + (nd.MaxQ - nd.MinQ) / 4) : (short)(nd.Kind == CsKind.Bool ? 1 : 0);
        Flags = CsFlags.None;
    }

    /// <summary>The device refuses "every channel" on fewer than two.</summary>
    public void Sanitize()
    {
        if (CsChannelLayout.Count(Targets) < 2) Flags &= ~CsFlags.RequireAll;
    }

    public void WriteTo(byte[] b, int off)
    {
        b[off] = Noun;
        b[off + 1] = (byte)Op;
        b[off + 2] = (byte)Flags;
        b[off + 3] = Index;
        BitConverter.GetBytes(Targets).CopyTo(b, off + 4);
        BitConverter.GetBytes(Value).CopyTo(b, off + 6);
    }

    public static CsAutoTerm FromBytes(byte[] d, int off) => new()
    {
        Noun = d[off],
        Op = (CsAutoOp)d[off + 1],
        Flags = (CsFlags)d[off + 2],
        Index = d[off + 3],
        Targets = BitConverter.ToUInt16(d, off + 4),
        Value = BitConverter.ToInt16(d, off + 6),
    };

    public CsAutoTerm Clone() => (CsAutoTerm)MemberwiseClone();
}

/// <summary>Which of a trigger record's two lists.</summary>
public enum CsAutoPart { Events, Conditions }

/// <summary>What starts a macro by itself (54 bytes, CS.AUTO_TRIGGER; caps v28): the
/// trigger with the same number as the macro. All zero = run by hand only.</summary>
public sealed class CsAutoTrigger
{
    public const int WireSize = 54;
    private const int EventsOffset = 6, ConditionsOffset = 30;

    public CsAutoFlags Flags;   // @0
    // @1 reserved
    public ushort HoldOff;      // @2  10 ms units
    public ushort Release;      // @4  10 ms units; 0 = the 2 s default
    public CsAutoTerm[] Events = NewTerms(CsLimits.MaxAutoEvents);          // @6
    public CsAutoTerm[] Conditions = NewTerms(CsLimits.MaxAutoConditions);  // @30

    public bool IsConfigured => ToBytes().Any(b => b != 0);
    public bool IsEnabled => (Flags & CsAutoFlags.Enabled) != 0;
    public int EventCount => Events.Count(t => t.IsConfigured);
    public int ConditionCount => Conditions.Count(t => t.IsConfigured);

    public double HoldOffSeconds
    {
        get => HoldOff * CsLimits.TriggerDelayUnitSeconds;
        set => HoldOff = Units(value, 0);
    }

    /// <summary>The release delay in effect. The device reads a stored 0 as its
    /// default.</summary>
    public double ReleaseSeconds
    {
        get => Release == 0 ? CsLimits.TriggerReleaseDefaultSeconds : Release * CsLimits.TriggerDelayUnitSeconds;
        set => Release = Units(value, 1) is var units && units == Units(CsLimits.TriggerReleaseDefaultSeconds, 1) ? (ushort)0 : units;
    }

    private static ushort Units(double seconds, int min) =>
        (ushort)Math.Clamp(Math.Round(seconds / CsLimits.TriggerDelayUnitSeconds), min, ushort.MaxValue);

    /// <summary>The conditions are never read: nothing starts this automation and a
    /// run by hand ignores them.</summary>
    public bool ConditionsUnused => ConditionCount > 0 && (Flags & (CsAutoFlags.Enabled | CsAutoFlags.GateManual)) == 0;

    public CsAutoTerm[] Terms(CsAutoPart part) => part == CsAutoPart.Events ? Events : Conditions;

    public void SetFlag(CsAutoFlags flag, bool on)
    {
        if (on) Flags |= flag; else Flags &= ~flag;
    }

    /// <summary>Append a term. The first trigger brings the defaults of a new
    /// automation, and a condition with nothing to start it applies to runs by
    /// hand.</summary>
    public void Add(CsAutoPart part, CsAutoTerm term)
    {
        var terms = Terms(part);
        int i = Array.FindIndex(terms, t => !t.IsConfigured);
        if (i < 0) return;
        if (part == CsAutoPart.Events && EventCount == 0)
        {
            SetFlag(CsAutoFlags.Enabled | CsAutoFlags.FireAtBoot, true);
            HoldOff = CsLimits.TriggerHoldOffDefault;
        }
        if (part == CsAutoPart.Conditions && ConditionCount == 0 && EventCount == 0) SetFlag(CsAutoFlags.GateManual, true);
        term.Sanitize();
        terms[i] = term;
    }

    /// <summary>Remove a term and close the gap. Settings that lose their meaning go
    /// with it, so an emptied trigger is the all-zero record again.</summary>
    public void Remove(CsAutoPart part, int index)
    {
        var terms = Terms(part);
        if (index < 0 || index >= terms.Length) return;
        Array.Copy(terms, index + 1, terms, index, terms.Length - index - 1);
        terms[^1] = new CsAutoTerm();
        if (EventCount < 2) SetFlag(CsAutoFlags.AllEvents, false);
        if (EventCount == 0)
        {
            SetFlag(CsAutoFlags.Enabled | CsAutoFlags.FireAtBoot, false);
            HoldOff = Release = 0;
        }
        if (ConditionCount == 0) SetFlag(CsAutoFlags.GateManual, false);
    }

    private static CsAutoTerm[] NewTerms(int n)
    {
        var a = new CsAutoTerm[n];
        for (int i = 0; i < n; i++) a[i] = new CsAutoTerm();
        return a;
    }

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = (byte)Flags;
        BitConverter.GetBytes(HoldOff).CopyTo(b, 2);
        BitConverter.GetBytes(Release).CopyTo(b, 4);
        for (int i = 0; i < Events.Length; i++) Events[i].WriteTo(b, EventsOffset + i * CsAutoTerm.WireSize);
        for (int i = 0; i < Conditions.Length; i++) Conditions[i].WriteTo(b, ConditionsOffset + i * CsAutoTerm.WireSize);
        return b;
    }

    public static CsAutoTrigger? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var t = new CsAutoTrigger
        {
            Flags = (CsAutoFlags)d[0],
            HoldOff = BitConverter.ToUInt16(d, 2),
            Release = BitConverter.ToUInt16(d, 4),
        };
        for (int i = 0; i < t.Events.Length; i++)
            t.Events[i] = CsAutoTerm.FromBytes(d, EventsOffset + i * CsAutoTerm.WireSize);
        for (int i = 0; i < t.Conditions.Length; i++)
            t.Conditions[i] = CsAutoTerm.FromBytes(d, ConditionsOffset + i * CsAutoTerm.WireSize);
        return t;
    }

    public CsAutoTrigger Clone() => FromBytes(ToBytes())!;

    public bool WireEquals(CsAutoTrigger other) =>
        other != null && ToBytes().AsSpan().SequenceEqual(other.ToBytes());
}

/// <summary>What the automations are doing (24 bytes, CS.AUTO_STATUS; caps v28).</summary>
public sealed class CsAutoStatusPacket
{
    public const int WireSize = 24;

    public byte MaxEvents;      // @0
    public byte MaxConditions;  // @1
    public bool Armed;          // @2 bit 0: the Automatic Runs switch
    public bool BootWindow;     // @2 bit 1: still settling after start-up
    public byte Running = CsLimits.MacroIdle; // @3 automatic runs only
    public byte PendingMask;    // @4
    public byte TrippedMask;    // @5 stopped for running too often
    public byte LastFired = CsLimits.MacroIdle; // @6
    public byte LastEvent;      // @7
    public byte[] Status = new byte[CsLimits.MaxMacros];     // @8
    public byte[] FireCount = new byte[CsLimits.MaxMacros];  // @16, stops at 255

    public bool IsPending(int i) => (PendingMask & (1 << i)) != 0;
    public bool IsTripped(int i) => (TrippedMask & (1 << i)) != 0;

    public static CsAutoStatusPacket? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var s = new CsAutoStatusPacket
        {
            MaxEvents = d[0],
            MaxConditions = d[1],
            Armed = (d[2] & 1) != 0,
            BootWindow = (d[2] & 2) != 0,
            Running = d[3],
            PendingMask = d[4],
            TrippedMask = d[5],
            LastFired = d[6],
            LastEvent = d[7],
        };
        Array.Copy(d, 8, s.Status, 0, CsLimits.MaxMacros);
        Array.Copy(d, 16, s.FireCount, 0, CsLimits.MaxMacros);
        return s;
    }
}

public enum CsAutomationReason : byte { Started = 1, Tripped = 2, ConditionFalse = 3, EventEnded = 4, ManualRefused = 5 }

/// <summary>What just happened to an automation (NOTIFY_EVT_CS_AUTOMATION, 8 bytes:
/// version, event, flags, sequence, automation, reason, event term, 0).</summary>
public readonly record struct CsAutomationEvent(int Automation, CsAutomationReason Reason)
{
    public const byte EventId = 0x17;

    public static CsAutomationEvent? FromNotification(ReadOnlySpan<byte> p) =>
        p.Length >= 8 && p[0] == 2 && p[1] == EventId && p[4] < CsLimits.MaxMacros
            ? new CsAutomationEvent(p[4], (CsAutomationReason)p[5]) : null;
}

/// <summary>The 12-byte CsExtStatusPacket (CS.EXT_STATUS): the macro companion to
/// <see cref="CsStatusPacket"/>.</summary>
public sealed class CsExtStatusPacket
{
    public const int WireSize = 12;

    public byte MaxMacros;
    public byte MaxMacroSteps;
    public byte MacroRunning = CsLimits.MacroIdle;   // running macro index
    public byte MacroStep;      // current step index while running
    public byte[] MacroStatus = new byte[CsLimits.MaxMacros];

    public bool IsMacroRunning => MacroRunning != CsLimits.MacroIdle;

    public byte MacroHealth(int idx) =>
        idx >= 0 && idx < MacroStatus.Length ? MacroStatus[idx] : (byte)0;

    public static CsExtStatusPacket? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var s = new CsExtStatusPacket
        {
            MaxMacros = d[0],
            MaxMacroSteps = d[1],
            MacroRunning = d[2],
            MacroStep = d[3],
        };
        Array.Copy(d, 4, s.MacroStatus, 0, CsLimits.MaxMacros);
        return s;
    }
}

// -----------------------------------------------------------------------------
// I2C display (caps v10; control_surfaces_display_spec.md)
//
// The panel itself is an ordinary binding of type Display — SDA, SCL, a model
// and an address. What it shows lives apart from it: one device-global config
// record and a table of pages, each page a {noun, channels} drawn from the same
// noun table the bindings use, so anything a control can drive a page can show.
// -----------------------------------------------------------------------------

/// <summary>What the panel rests on between changes (firmware CsDisplayCfg.mode).</summary>
public enum CsDisplayMode : byte
{
    Fixed = 0,          // show CsDisplayCfg.HomePage
    CycleSelected = 1,  // rotate the active pages at Dwell
    CycleAll = 2        // rotate every displayable noun; no page table needed
}

/// <summary>CsDisplayCfg.flags. Bits 3:2 and 5:4 are the two 2-bit alignment
/// fields (caps v11), exposed as <see cref="CsDisplayCfg.LabelAlign"/> and
/// <see cref="CsDisplayCfg.ValueAlign"/> rather than read as raw bits.</summary>
[Flags]
public enum CsDisplayCfgFlags : byte
{
    None = 0,
    OverlayAny = 0x01,      // the pop-up also covers unconfigured changes
    EditGated = 0x02,       // PageValue adjusts only while editing is armed
    LabelAlignMask = 0x0C,  // v11
    ValueAlignMask = 0x30   // v11
}

/// <summary>One display line's horizontal alignment (caps v11). Encoding 3 is
/// reserved and rejected.</summary>
public enum CsDisplayAlign : byte { Left = 0, Centre = 1, Right = 2 }

/// <summary>CsDisplayPage.flags. An all-zero record is an empty slot.</summary>
[Flags]
public enum CsDisplayPageFlags : byte
{
    None = 0,
    Active = 0x01,  // slot in use
    Large = 0x04,   // pixel-doubled value on the graphic OLEDs
    /// <summary>caps v13: draw a level bar for the value. Continuous nouns only
    /// — the bar plots the value inside the noun's own range, which a bool or an
    /// enum has none of, and the firmware rejects the whole page if one carries
    /// it.</summary>
    Bar = 0x08
}

/// <summary>CsDisplayStatus.init_state — how far the panel's driver has got.</summary>
public enum CsDisplayInitState : byte { Down = 0, Starting = 1, Live = 2, Error = 3 }

/// <summary>CsDisplayStatus.flags.</summary>
[Flags]
public enum CsDisplayStatusFlags : byte { None = 0, Overlay = 0x01, EditArmed = 0x02 }

/// <summary>Panel model — CsBinding.Index on a Display slot. Wire and flash
/// persistent, so these are never renumbered; geometry and bus speed are fixed
/// per model by the firmware driver.</summary>
public enum CsDisplayModel : byte
{
    None = 0,
    Lcd1602 = 1,          // HD44780 + PCF8574 backpack, 16x2
    Lcd2004 = 2,          // HD44780 + PCF8574 backpack, 20x4
    CharOled16x2 = 3,     // US2066 / RW1063
    CharOled20x2 = 4,
    CharOled20x4 = 5,
    Ssd1306_128x64 = 6,   // graphic: 21x8 small font, 12 large columns
    Ssd1306_128x32 = 7,
    Sh1106_128x64 = 8
}

/// <summary>Client-side names and traits for the panel models (the wire format
/// carries no strings for them).</summary>
public static class CsDisplayModels
{
    public const int Count = 9;   // including None at 0

    public static string Name(int model) => (CsDisplayModel)model switch
    {
        CsDisplayModel.Lcd1602 => "LCD 16x2 (HD44780)",
        CsDisplayModel.Lcd2004 => "LCD 20x4 (HD44780)",
        CsDisplayModel.CharOled16x2 => "Character OLED 16x2",
        CsDisplayModel.CharOled20x2 => "Character OLED 20x2",
        CsDisplayModel.CharOled20x4 => "Character OLED 20x4",
        CsDisplayModel.Ssd1306_128x64 => "OLED 128x64 (SSD1306)",
        CsDisplayModel.Ssd1306_128x32 => "OLED 128x32 (SSD1306)",
        CsDisplayModel.Sh1106_128x64 => "OLED 128x64 (SH1106)",
        _ => $"Model {model}",
    };

    /// <summary>The address a model answers on when the binding stores 0.</summary>
    public static byte DefaultAddress(int model) =>
        (CsDisplayModel)model is CsDisplayModel.Lcd1602 or CsDisplayModel.Lcd2004
            ? (byte)0x27 : (byte)0x3C;

    /// <summary>True for the graphic OLEDs — the only models with a large font to
    /// render, and the only ones that draw a level bar without spending a row.</summary>
    public static bool IsGraphic(int model) => model >= (int)CsDisplayModel.Ssd1306_128x64;

    /// <summary>True for the four-row character panels, which have a row to spare
    /// for a level bar and so keep the value on a line of its own.</summary>
    public static bool HasSpareRow(int model) =>
        (CsDisplayModel)model is CsDisplayModel.Lcd2004 or CsDisplayModel.CharOled20x4;

    /// <summary>Text columns of a model's title row, the small font on a graphic
    /// panel.</summary>
    public static int Columns(int model) => (CsDisplayModel)model switch
    {
        CsDisplayModel.Lcd1602 or CsDisplayModel.CharOled16x2 => 16,
        CsDisplayModel.Lcd2004 or CsDisplayModel.CharOled20x2 or CsDisplayModel.CharOled20x4 => 20,
        _ => 21,
    };

    /// <summary>The addresses worth offering: the two model defaults plus the
    /// SSD1306 / SH1106 alternates a jumper selects.</summary>
    public static readonly byte[] CommonAddresses = { 0x27, 0x3C, 0x3D, 0x3E, 0x3F };
}

/// <summary>The 12-byte CsDisplayCfg wire struct (CS.DISPLAY_CONFIG):
/// what the panel rests on when nothing has just changed, how long a change pops
/// up for, and how the two lines are placed. Timing fields are in 0.1 s units,
/// like the indicator delays.</summary>
public sealed class CsDisplayCfg
{
    public const int WireSize = 12;

    public CsDisplayMode Mode;          // @0
    public byte HomePage;               // @1  page shown in Fixed mode
    public ushort Dwell = 30;           // @2  rotation period, 0.1 s units
    public ushort OverlayHold = 20;     // @4  pop-up hold, 0.1 s units; 0 = no pop-up
    public byte Brightness;             // @6  OLED contrast; 0 = the driver default
    public CsDisplayCfgFlags Flags;     // @7
    public ushort EditTimeout = 100;    // @8  edit auto-disarm, 0.1 s units; 0 = manual
    /// <summary>@10 (caps v24): text page scroll time per column, 10 ms units; 0 =
    /// the 350 ms default, else 10..250.</summary>
    public byte ScrollStep;
    // @11 reserved

    /// <summary>Choices for <see cref="ScrollStep"/>, in 10 ms units. The firmware
    /// takes 0 or 10..250.</summary>
    public static readonly byte[] ScrollStepChoices = { 0, 10, 15, 20, 25, 30, 40, 50, 75, 100, 150, 200, 250 };

    /// <summary>"Default (350 ms)", "150 ms", "1.5 s": how long each column of
    /// scrolling text holds.</summary>
    public static string ScrollStepLabel(byte step)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (step == 0) return $"Default ({CsLimits.DisplayScrollDefaultMs} ms)";
        int ms = step * 10;
        if (ms < 1000) return ms.ToString(inv) + " ms";
        return (ms / 1000.0).ToString("0.##", inv) + " s";
    }

    /// <summary>Horizontal placement of the label line (caps v11), one of the two
    /// 2-bit fields packed into <see cref="Flags"/>.</summary>
    public CsDisplayAlign LabelAlign
    {
        get => (CsDisplayAlign)(((byte)Flags & (byte)CsDisplayCfgFlags.LabelAlignMask) >> 2);
        set => Flags = (CsDisplayCfgFlags)(((byte)Flags & ~(byte)CsDisplayCfgFlags.LabelAlignMask)
                                           | (((byte)value << 2) & (byte)CsDisplayCfgFlags.LabelAlignMask));
    }

    /// <summary>Horizontal placement of the value line. Centre is the one setting
    /// that keeps the value on the same columns armed and unarmed: the edit
    /// markers claim the outer column of each side either way.</summary>
    public CsDisplayAlign ValueAlign
    {
        get => (CsDisplayAlign)(((byte)Flags & (byte)CsDisplayCfgFlags.ValueAlignMask) >> 4);
        set => Flags = (CsDisplayCfgFlags)(((byte)Flags & ~(byte)CsDisplayCfgFlags.ValueAlignMask)
                                           | (((byte)value << 4) & (byte)CsDisplayCfgFlags.ValueAlignMask));
    }

    public bool HasFlag(CsDisplayCfgFlags f) => (Flags & f) != 0;

    public void SetFlag(CsDisplayCfgFlags f, bool on)
    {
        if (on) Flags |= f; else Flags &= ~f;
    }

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = (byte)Mode;
        b[1] = HomePage;
        BitConverter.GetBytes(Dwell).CopyTo(b, 2);
        BitConverter.GetBytes(OverlayHold).CopyTo(b, 4);
        b[6] = Brightness;
        b[7] = (byte)Flags;
        BitConverter.GetBytes(EditTimeout).CopyTo(b, 8);
        b[10] = ScrollStep;
        return b;
    }

    public static CsDisplayCfg? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsDisplayCfg
        {
            Mode = (CsDisplayMode)d[0],
            HomePage = d[1],
            Dwell = BitConverter.ToUInt16(d, 2),
            OverlayHold = BitConverter.ToUInt16(d, 4),
            Brightness = d[6],
            Flags = (CsDisplayCfgFlags)d[7],
            EditTimeout = BitConverter.ToUInt16(d, 8),
            ScrollStep = d[10],
        };
    }

    public CsDisplayCfg Clone() => (CsDisplayCfg)MemberwiseClone();

    public bool WireEquals(CsDisplayCfg other)
    {
        if (other == null) return false;
        var a = ToBytes();
        var b = other.ToBytes();
        for (int i = 0; i < WireSize; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}

/// <summary>The 24-byte CsDisplayPage wire struct (CS.DISPLAY_PAGE): one item the
/// panel can rest on or rotate through. An all-zero record clears the slot, and the
/// firmware requires an inactive record to be exactly that.</summary>
public sealed class CsDisplayPage
{
    public const int WireSize = 24;

    public byte Noun;                 // @0  CsNoun to show
    public byte Index;                // @1  filter band for DSP_BAND nouns
    public ushort Targets;            // @2  channel bits, as CsBinding.Targets
    public CsDisplayPageFlags Flags;  // @4
    /// <summary>@5 the title drawn instead of the automatic one, up to
    /// <see cref="CsLimits.PageLabelBytes"/> bytes and a NUL; "" = automatic.</summary>
    public string Label = "";

    public bool IsActive => (Flags & CsDisplayPageFlags.Active) != 0;
    public bool IsLarge => (Flags & CsDisplayPageFlags.Large) != 0;
    public bool HasBar => (Flags & CsDisplayPageFlags.Bar) != 0;

    public void SetFlag(CsDisplayPageFlags f, bool on)
    {
        if (on) Flags |= f; else Flags &= ~f;
    }

    public byte[] ToBytes()
    {
        var b = new byte[WireSize];
        b[0] = Noun;
        b[1] = Index;
        BitConverter.GetBytes(Targets).CopyTo(b, 2);
        b[4] = (byte)Flags;
        CsWire.WriteName(Label, b, 5, CsLimits.PageLabelBytes + 1);
        return b;
    }

    public static CsDisplayPage? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsDisplayPage
        {
            Noun = d[0],
            Index = d[1],
            Targets = BitConverter.ToUInt16(d, 2),
            Flags = (CsDisplayPageFlags)d[4],
            Label = CsWire.ReadName(d, 5, CsLimits.PageLabelBytes + 1),
        };
    }

    public CsDisplayPage Clone() => (CsDisplayPage)MemberwiseClone();

    public bool WireEquals(CsDisplayPage other) =>
        other != null && ToBytes().AsSpan().SequenceEqual(other.ToBytes());
}

/// <summary>The 8-byte CsDisplayStatus (CS.DISPLAY_STATUS): live panel
/// state. <see cref="NakCount"/> is how a miswired or absent module announces
/// itself — the driver keeps retrying, so the abort count climbs rather than the
/// feature failing silently.</summary>
public sealed class CsDisplayStatus
{
    public const int WireSize = 8;

    /// <summary>CurrentPage when nothing (or a synthesized pop-up) is showing.</summary>
    public const byte PageNone = 0xFF;

    public CsDisplayInitState InitState;
    public byte CurrentPage = PageNone;
    public CsDisplayStatusFlags Flags;
    public byte Model;
    public ushort NakCount;     // saturating count of I2C aborts

    public bool IsLive => InitState == CsDisplayInitState.Live;
    public bool OverlayShowing => (Flags & CsDisplayStatusFlags.Overlay) != 0;
    public bool EditArmed => (Flags & CsDisplayStatusFlags.EditArmed) != 0;

    public static CsDisplayStatus? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsDisplayStatus
        {
            InitState = (CsDisplayInitState)d[0],
            CurrentPage = d[1],
            Flags = (CsDisplayStatusFlags)d[2],
            Model = d[3],
            NakCount = BitConverter.ToUInt16(d, 4),
        };
    }
}

/// <summary>The device's own page and model limits (CS.DISPLAY_CAPS) with the config
/// they bound.</summary>
public sealed class CsDisplayCfgRead
{
    public byte MaxPages;
    public byte ModelCount;
    public CsDisplayCfg Cfg = new();
}

/// <summary>One entry in the caps type table (4 bytes; CsTypeDesc).</summary>
public readonly struct CsTypeDesc
{
    public readonly ushort Actions;   // CS_ACT_BIT mask
    public readonly byte PinCount;    // 1 or 2
    public readonly CsPinClass PinClass;

    public CsTypeDesc(ushort actions, byte pinCount, CsPinClass pinClass)
    {
        Actions = actions; PinCount = pinCount; PinClass = pinClass;
    }

    public bool SupportsAction(CsAction a) => (Actions & (1u << (int)a)) != 0;
}

/// <summary>The caps header + type table (CS.CAPS). Length is variable: the IR and
/// macro limits sit at <c>4 + 4*TypeCount</c>, so a type-table growth moves them.
/// Parse defensively rather than assuming a length.</summary>
public sealed class CsCapsHeader
{
    public byte CapsVersion;
    public byte MaxBindings;
    public byte TypeCount;
    public byte NounCount;
    public CsTypeDesc[] Types = Array.Empty<CsTypeDesc>();
    public byte MaxIrCommands;
    public byte MaxMacros;
    public byte MaxMacroSteps;

    public bool IsValid => TypeCount > 0 && NounCount > 0;

    /// <summary>Whether this app can edit the device's control surfaces. Older
    /// firmware uses other record layouts, so nothing of it is read or shown.</summary>
    public bool Supported => IsValid && CapsVersion >= CsLimits.MinCapsVersion;

    public bool HasMacros => MaxMacros > 0 && MaxMacroSteps > 0;

    /// <summary>Whether macros can start by themselves (triggers and conditions).</summary>
    public bool HasAutomations => HasMacros && CapsVersion >= CsLimits.AutomationsCapsVersion;

    /// <summary>Whether this firmware offers the I2C display component (caps
    /// v10). Read from the type table rather than the version, the same
    /// self-describing rule the rest of the editor follows.</summary>
    public bool HasDisplay => TypeCount > (int)CsType.Display;

    /// <summary>Whether this firmware offers the aux output components (caps v18).</summary>
    public bool HasAux => TypeCount > (int)CsType.AuxPwm;

    public static CsCapsHeader? FromBytes(byte[] d)
    {
        if (d == null || d.Length < 4) return null;
        var h = new CsCapsHeader
        {
            CapsVersion = d[0],
            MaxBindings = d[1],
            TypeCount = d[2],
            NounCount = d[3],
        };
        int count = h.TypeCount;
        // Only parse as many type descriptors as actually fit in the buffer.
        int maxFit = (d.Length - 4) / 4;
        if (count > maxFit) count = maxFit;
        h.Types = new CsTypeDesc[count];
        for (int i = 0; i < count; i++)
        {
            int off = 4 + i * 4;
            h.Types[i] = new CsTypeDesc(
                BitConverter.ToUInt16(d, off),
                d[off + 2],
                (CsPinClass)d[off + 3]);
        }
        int irOff = 4 + h.TypeCount * 4;
        h.MaxIrCommands = irOff < d.Length ? d[irOff] : (byte)0;
        h.MaxMacros = irOff + 1 < d.Length ? d[irOff + 1] : (byte)0;
        h.MaxMacroSteps = irOff + 2 < d.Length ? d[irOff + 2] : (byte)0;
        return h;
    }

    /// <summary>Type descriptor for a CsType, or null if out of range.</summary>
    public CsTypeDesc? DescFor(CsType t)
    {
        int i = (int)t;
        return i >= 0 && i < Types.Length ? Types[i] : null;
    }
}

/// <summary>One noun's descriptor (12 bytes; CS.NOUN_DESC).</summary>
public sealed class CsNounDesc
{
    public const int WireSize = 12;

    public CsKind Kind;
    public byte EnumCount;
    public ushort Actions;     // accepted-action mask; 0 = unavailable on platform
    public short MinQ;         // continuous range low, unit-encoded
    public short MaxQ;         // continuous range high
    public CsUnit Unit;
    public CsTarget TargetKind;
    public byte TargetCount;   // valid targets 0..count-1; 0 = untargeted
    public byte DFlags;

    /// <summary>Some action applies on this platform. A noun with none is
    /// unavailable (ADAT on RP2040), unless <see cref="IsDisplayable"/> says a
    /// display page may still show it.</summary>
    public bool IsAvailable => Actions != 0;
    /// <summary>A control, indicator, IR command or macro step may drive it. Text
    /// never qualifies, so a kind-3 noun cannot reach the value editors, which
    /// assume a number.</summary>
    public bool IsBindable => Actions != 0 && Kind != CsKind.Text;
    /// <summary>A display page may show it (caps v24: also when only
    /// <see cref="CsLimits.NdfDisplay"/> says so).</summary>
    public bool IsDisplayable => Actions != 0 || (DFlags & CsLimits.NdfDisplay) != 0;
    public bool IsTargeted => TargetKind != CsTarget.None && TargetCount > 0;
    public bool HasBand => TargetKind == CsTarget.DspBand;
    public bool SupportsAction(CsAction a) => (Actions & (1u << (int)a)) != 0;
    public double Min => CsWire.DecodeValue(MinQ, Unit);
    public double Max => CsWire.DecodeValue(MaxQ, Unit);

    public static CsNounDesc? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsNounDesc
        {
            Kind = (CsKind)d[0],
            EnumCount = d[1],
            Actions = BitConverter.ToUInt16(d, 2),
            MinQ = BitConverter.ToInt16(d, 4),
            MaxQ = BitConverter.ToInt16(d, 6),
            Unit = (CsUnit)d[8],
            TargetKind = (CsTarget)d[9],
            TargetCount = d[10],
            DFlags = d[11],
        };
    }
}

/// <summary>The 41-byte CsStatusPacket (CS.STATUS).</summary>
public sealed class CsStatusPacket
{
    public const int WireSize = 41;

    public byte LastStatus;      // most recent deferred CS SET result
    public byte LastSlot;        // which record it was for: see CsLimits.LastSlot*
    public byte MaxBindings;
    // byte 3 = an edit is waiting to be stored, which the device does by itself
    public ushort ActiveMask;    // bit N = binding N live
    public byte[] SlotStatus = new byte[16];
    public ushort IrActiveMask;  // bit N = IR command N live
    public CsIrLearnState IrLearnState;
    public byte[] IrCmdStatus = new byte[CsLimits.MaxIrCommands];

    public bool IsSlotActive(int slot) =>
        slot >= 0 && slot < 16 && (ActiveMask & (1 << slot)) != 0;

    public byte SlotHealth(int slot) =>
        slot >= 0 && slot < SlotStatus.Length ? SlotStatus[slot] : (byte)0;

    public bool IsIrCmdActive(int sub) =>
        sub >= 0 && sub < CsLimits.MaxIrCommands && (IrActiveMask & (1 << sub)) != 0;

    public byte IrCmdHealth(int sub) =>
        sub >= 0 && sub < IrCmdStatus.Length ? IrCmdStatus[sub] : (byte)0;

    public static CsStatusPacket? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        var s = new CsStatusPacket
        {
            LastStatus = d[0],
            LastSlot = d[1],
            MaxBindings = d[2],
            ActiveMask = BitConverter.ToUInt16(d, 4),
        };
        Array.Copy(d, 6, s.SlotStatus, 0, 16);
        s.IrActiveMask = BitConverter.ToUInt16(d, 22);
        s.IrLearnState = (CsIrLearnState)d[24];
        Array.Copy(d, 25, s.IrCmdStatus, 0, 16);
        return s;
    }
}

/// <summary>The 8-byte IR-learn result (CS.IR_LEARN_STATUS).</summary>
public sealed class CsIrLearnResult
{
    public const int WireSize = 8;

    public CsIrLearnState State;
    public CsIrProto Proto;
    public uint Code;   // LE

    public bool IsDone => State == CsIrLearnState.Done;
    public bool IsTimeout => State == CsIrLearnState.Timeout;

    public static CsIrLearnResult? FromBytes(byte[] d)
    {
        if (d == null || d.Length < WireSize) return null;
        return new CsIrLearnResult
        {
            State = (CsIrLearnState)d[0],
            Proto = (CsIrProto)d[1],
            Code = BitConverter.ToUInt32(d, 4),
        };
    }
}
