using System.Text.Json.Serialization;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Models;

// The device backup's Control Surfaces, control interfaces and wireless
// sections. They are filled in by DeviceBackupService.Sections.cs; this file
// is theirs alone, so the rest of the backup does not change when they grow.
//
// Like the rest of DeviceBackupDocument, these are compiled into the unit
// tests without the WinUI app, so they may use DSPiConsole.Core and
// DSPiConsole.Usb types but nothing from the app project's view models.
// Every property should be optional (nullable, or with a default that means
// "leave the device's alone"), so a file from an older or newer build still
// loads.
//
// Values are kept by meaning, not as wire blobs: a control's value, step and
// range are in its noun's own unit (dB, Hz, ms...) with the unit recorded,
// delays in seconds, channels as numbers. A restore encodes
// them again for whatever capability version the target firmware serves
// (DeviceBackupCsPlan), so a backup from newer firmware restores what an
// older board can hold and names the rest.

// ── Control Surfaces ────────────────────────────────────────────────────

/// <summary>
/// The Control Surfaces configuration: every binding slot (and its name), the
/// IR remote's commands, macros with what starts them, and the display's
/// settings and pages.
///
/// Each list is the whole table: a restore clears what the device has that
/// the list lacks. A null list means the source firmware had no such table,
/// and the device's is left alone. The IR learn state and a running macro are
/// not configuration and are not kept, and nor is what an aux output is doing,
/// unless it is set to come back to it.
/// </summary>
public sealed class DeviceBackupControlSurfaces
{
    /// <summary>The source firmware's capability version. Informational.</summary>
    public int CapsVersion { get; set; }

    /// <summary>The source's input channels, which its DSP channel numbers count
    /// past to reach the outputs. Null in a version 1 file.</summary>
    public int? InputChannels { get; set; }

    /// <summary>Every slot holding a control or a name. Null leaves the
    /// device's bindings and names alone.</summary>
    public List<DeviceBackupCsSlot>? Slots { get; set; }

    /// <summary>The IR remote's learned buttons. Null: the source had no IR.</summary>
    public List<DeviceBackupCsIrCommand>? IrCommands { get; set; }

    /// <summary>Version 1 files only: the channel groups its records name.
    /// Firmware v1.1.7 replaced them with a set of channels in each record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DeviceBackupCsGroup>? Groups { get; set; }

    /// <summary>Macros. Null: the source had none.</summary>
    public List<DeviceBackupCsMacro>? Macros { get; set; }

    /// <summary>Whether macros may start by themselves. Null when the source
    /// could not do that, which leaves the device's switch alone.</summary>
    public bool? AutomaticRuns { get; set; }

    /// <summary>The display's settings and pages. Null: the source had no
    /// display support (before caps v10).</summary>
    public DeviceBackupCsDisplay? Display { get; set; }
}

/// <summary>One binding slot: its name, its control, or both.</summary>
public sealed class DeviceBackupCsSlot
{
    /// <summary>0-based slot (the editor's "Control 1" is slot 0).</summary>
    public int Slot { get; set; }

    /// <summary>The slot's name; empty or null when unnamed.</summary>
    public string? Name { get; set; }

    /// <summary>The control in the slot; null when the slot is empty.</summary>
    public DeviceBackupCsControl? Control { get; set; }
}

/// <summary>What a control, remote button or macro step does: a noun (the
/// parameter, CsNoun), an action (CsAction), its flags and channels, and its
/// value and step in <see cref="Unit"/>.</summary>
public abstract class DeviceBackupCsAction
{
    /// <summary>CsNoun; noun numbers are append-only, so they never change meaning.</summary>
    public int Noun { get; set; }

    /// <summary>CsAction.</summary>
    public int Action { get; set; }

    /// <summary>CsFlags bits.</summary>
    public int Flags { get; set; }

    /// <summary>0-based channels in the noun's own space, or the aux slot. Null
    /// for a noun without any, and in a version 1 file (<see cref="Target"/>).</summary>
    public List<int>? Channels { get; set; }

    /// <summary>Version 1 files only: the one channel or aux slot, or a group's
    /// index when <see cref="Flags"/> has 0x20.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Target { get; set; }

    /// <summary>Filter band for band nouns; the panel model on a display slot.</summary>
    public int Index { get; set; }

    /// <summary>CsUnit that <see cref="Value"/> and the step are in. A log
    /// unit's step is in octaves.</summary>
    public int Unit { get; set; }

    /// <summary>The SET / MOMENTARY value or the indicator comparand, in
    /// <see cref="Unit"/>. On a display slot the I2C address; on a dimmable
    /// aux output its boot level in percent.</summary>
    public double Value { get; set; }

    /// <summary>Step per detent or press, in <see cref="Unit"/> (octaves for a
    /// log unit). Null for the firmware's default step.</summary>
    public double? Step { get; set; }
}

/// <summary>A binding (CsBinding) by meaning.</summary>
public sealed class DeviceBackupCsControl : DeviceBackupCsAction
{
    /// <summary>CsType: button, switch, pot, encoder, LED, IR receiver, display, aux output...</summary>
    public int Type { get; set; }

    public int Pin { get; set; }

    /// <summary>The second GPIO (an encoder, the display's SCL); null for one pin.</summary>
    public int? Pin2 { get; set; }

    /// <summary>CsEvent: the button gesture.</summary>
    public int Event { get; set; }

    /// <summary>PWM brightness ceiling in percent; 0 is full.</summary>
    public int Brightness { get; set; }

    /// <summary>Pot / level indicator span, in <see cref="DeviceBackupCsAction.Unit"/>.
    /// Both null: the noun's whole range.</summary>
    public double? RangeMin { get; set; }
    public double? RangeMax { get; set; }

    /// <summary>Indicator and aux output on / off delays, in seconds.</summary>
    public double OnDelaySeconds { get; set; }
    public double OffDelaySeconds { get; set; }

    /// <summary>CsAuxExtras on an aux output (boot on, boot as it was, linear).</summary>
    public int Extras { get; set; }

    /// <summary>What an aux output set to come back as it was is doing: switched on,
    /// and its level in percent. Null for the others. A version 1 file has it in
    /// the boot fields.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AuxOn { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AuxLevel { get; set; }
}

/// <summary>One learned remote button (IrCommand).</summary>
public sealed class DeviceBackupCsIrCommand : DeviceBackupCsAction
{
    /// <summary>0-based sub-slot ("Remote button 1" is 0).</summary>
    public int Slot { get; set; }

    /// <summary>CsIrProto and the learned code: an opaque pair.</summary>
    public int Protocol { get; set; }
    public uint Code { get; set; }
}

/// <summary>A channel group of a version 1 file.</summary>
public sealed class DeviceBackupCsGroup
{
    public int Slot { get; set; }

    /// <summary>CsTarget: input, output or DSP channels.</summary>
    public int Kind { get; set; }

    /// <summary>0-based channel numbers in the kind's space.</summary>
    public List<int>? Channels { get; set; }

    public string? Name { get; set; }
}

/// <summary>A macro: its name, the steps it runs in order, and what starts it.</summary>
public sealed class DeviceBackupCsMacro
{
    public int Slot { get; set; }
    public string? Name { get; set; }
    public List<DeviceBackupCsMacroStep>? Steps { get; set; }

    /// <summary>What starts it by itself; null when it only runs by hand.</summary>
    public DeviceBackupCsTrigger? Trigger { get; set; }
}

/// <summary>What starts a macro (CsAutoTrigger): its events, and what must also be
/// true when one happens.</summary>
public sealed class DeviceBackupCsTrigger
{
    /// <summary>CsAutoFlags bits.</summary>
    public int Flags { get; set; }

    /// <summary>How long an event must hold before the macro runs.</summary>
    public double HoldOffSeconds { get; set; }

    /// <summary>How long an event must be over before it counts again; 0 is the
    /// firmware's default.</summary>
    public double ReleaseSeconds { get; set; }

    public List<DeviceBackupCsTerm>? Events { get; set; }
    public List<DeviceBackupCsTerm>? Conditions { get; set; }
}

/// <summary>One comparison of a trigger (CsAutoTerm).</summary>
public sealed class DeviceBackupCsTerm
{
    public int Noun { get; set; }

    /// <summary>CsAutoOp: is, is not, at least, below.</summary>
    public int Op { get; set; }

    /// <summary>Every channel must match, not any one.</summary>
    public bool RequireAll { get; set; }

    public List<int>? Channels { get; set; }

    /// <summary>Filter band for band nouns.</summary>
    public int Index { get; set; }

    /// <summary>CsUnit that <see cref="Value"/> is in.</summary>
    public int Unit { get; set; }
    public double Value { get; set; }
}

public sealed class DeviceBackupCsMacroStep : DeviceBackupCsAction
{
    /// <summary>Delay before the step runs, in seconds.</summary>
    public double DelaySeconds { get; set; }
}

/// <summary>The display's settings (CsDisplayCfg) and its page table. Every
/// setting is optional: one a (hand-edited) file leaves out keeps the
/// device's value. A backup writes them all.</summary>
public sealed class DeviceBackupCsDisplay
{
    /// <summary>CsDisplayMode: fixed page, cycle selected, cycle all.</summary>
    public int? Mode { get; set; }
    public int? HomePage { get; set; }
    public double? DwellSeconds { get; set; }
    public double? OverlaySeconds { get; set; }

    /// <summary>OLED contrast; 0 is the driver default.</summary>
    public int? Brightness { get; set; }
    public bool? OverlayAny { get; set; }
    public bool? EditGated { get; set; }

    /// <summary>CsDisplayAlign of the label and value lines.</summary>
    public int? LabelAlign { get; set; }
    public int? ValueAlign { get; set; }

    /// <summary>Edit mode's auto-disarm in seconds; 0 is manual.</summary>
    public double? EditTimeoutSeconds { get; set; }

    /// <summary>Text page scroll time per column in ms; 0 is the default.</summary>
    public int? ScrollStepMs { get; set; }

    /// <summary>The pages in use. Null leaves the device's page table alone.</summary>
    public List<DeviceBackupCsDisplayPage>? Pages { get; set; }
}

public sealed class DeviceBackupCsDisplayPage
{
    public int Slot { get; set; }
    public int Noun { get; set; }

    /// <summary>As <see cref="DeviceBackupCsAction.Channels"/>.</summary>
    public List<int>? Channels { get; set; }

    /// <summary>Filter band for band nouns.</summary>
    public int Index { get; set; }

    /// <summary>The page's own title; null for the automatic one.</summary>
    public string? Label { get; set; }

    /// <summary>Version 1 files only: one channel, or a group's index when
    /// <see cref="Grouped"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Target { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Grouped { get; set; }
    public bool Large { get; set; }
    public bool Bar { get; set; }
}

// ── Control interfaces ──────────────────────────────────────────────────

/// <summary>The stored UART and I2C control interface configs
/// (XPORT.UART_CONFIG, XPORT.I2C_CONFIG). Null leaves the device's alone.</summary>
public sealed class DeviceBackupControlInterfaces
{
    public DeviceBackupUartInterface? Uart { get; set; }
    public DeviceBackupI2cInterface? I2c { get; set; }
}

/// <summary>The UART interface. A field a (hand-edited) file leaves out keeps
/// the device's value; a backup writes them all.</summary>
public sealed class DeviceBackupUartInterface
{
    public bool? Enabled { get; set; }
    public int? TxPin { get; set; }
    public int? RxPin { get; set; }
    public bool? Notifications { get; set; }
    public long? Baud { get; set; }

    public static DeviceBackupUartInterface From(UartCtrlConfig c) => new()
    {
        Enabled = c.Enabled, TxPin = c.TxPin, RxPin = c.RxPin, Notifications = c.NotifyEnable, Baud = c.Baud,
    };

    /// <summary>The config to write: this record over <paramref name="current"/>
    /// (the device's). Null when a field cannot be the wire's (a hand-edited
    /// file), or one is missing and the device's could not be read.</summary>
    public UartCtrlConfig? ToConfig(UartCtrlConfig? current)
    {
        bool complete = Enabled != null && TxPin != null && RxPin != null && Notifications != null && Baud != null;
        if (!complete && current == null) return null;
        if (TxPin is < 0 or > 255 || RxPin is < 0 or > 255 || Baud is < 0 or > uint.MaxValue) return null;
        return new UartCtrlConfig
        {
            Enabled = Enabled ?? current!.Enabled,
            TxPin = TxPin is int tx ? (byte)tx : current!.TxPin,
            RxPin = RxPin is int rx ? (byte)rx : current!.RxPin,
            NotifyEnable = Notifications ?? current!.NotifyEnable,
            Baud = Baud is long baud ? (uint)baud : current!.Baud,
        };
    }
}

/// <summary>The I2C interface; fields as <see cref="DeviceBackupUartInterface"/>.</summary>
public sealed class DeviceBackupI2cInterface
{
    public bool? Enabled { get; set; }
    public int? SdaPin { get; set; }
    public int? SclPin { get; set; }

    /// <summary>7-bit target address.</summary>
    public int? Address { get; set; }

    public static DeviceBackupI2cInterface From(I2cCtrlConfig c) => new()
    {
        Enabled = c.Enabled, SdaPin = c.SdaPin, SclPin = c.SclPin, Address = c.Address,
    };

    public I2cCtrlConfig? ToConfig(I2cCtrlConfig? current)
    {
        bool complete = Enabled != null && SdaPin != null && SclPin != null && Address != null;
        if (!complete && current == null) return null;
        if (SdaPin is < 0 or > 255 || SclPin is < 0 or > 255 || Address is < 0 or > 255) return null;
        return new I2cCtrlConfig
        {
            Enabled = Enabled ?? current!.Enabled,
            SdaPin = SdaPin is int sda ? (byte)sda : current!.SdaPin,
            SclPin = SclPin is int scl ? (byte)scl : current!.SclPin,
            Address = Address is int address ? (byte)address : current!.Address,
        };
    }
}

// ── Wireless ────────────────────────────────────────────────────────────

/// <summary>
/// The radio settings a host can read back: the Wi-Fi join switch, Wi-Fi
/// control's switches and port, the wireless inputs' settings and the VBAN
/// stream name. The Wi-Fi password, the control access token and Bluetooth
/// pairings can't be read, so they are not here; the stored network name is
/// kept for information only, since it is no use without its password. Each
/// field is optional: null leaves the device's alone. (AirPlay's latency is
/// not kept: the firmware holds it in RAM only, so it is not a saved setting.)
/// The Wi-Fi country is built into the firmware; a file's "country", from
/// before it was, is ignored.
/// </summary>
public sealed class DeviceBackupWireless
{
    /// <summary>"Join this network".</summary>
    public bool? WifiEnabled { get; set; }

    /// <summary>The stored network's name. Information only: never restored.</summary>
    public string? Ssid { get; set; }

    public DeviceBackupWifiControl? Control { get; set; }

    /// <summary>The settings of every wireless input the firmware has, under
    /// the macOS Console's names for them.</summary>
    public List<DeviceBackupWirelessSource?>? Sources { get; set; }

    /// <summary>The stream VBAN's auto switch takes; empty is no name.</summary>
    public string? VbanStreamName { get; set; }

    /// <summary>Only in files from before <see cref="Sources"/>.</summary>
    public bool? AirPlayEnabled { get; set; }

    /// <summary>Only in files from before <see cref="Sources"/>.</summary>
    public DeviceBackupBluetooth? Bluetooth { get; set; }

    /// <summary>The wireless inputs' settings to restore, one entry per input:
    /// <see cref="Sources"/>, else what an older file kept.</summary>
    [JsonIgnore]
    public IReadOnlyList<DeviceBackupSourceBits> SourcesToRestore
    {
        get
        {
            var bits = new SortedDictionary<int, DeviceBackupSourceBits>();
            if (Bluetooth is { } bt) bits[WirelessSources.Bluetooth] = bt.ToBits();
            if (AirPlayEnabled is bool airPlay)
                bits[WirelessSources.AirPlay] = new(WirelessSources.AirPlay,
                    airPlay ? WirelessSources.EnabledBit : (byte)0, WirelessSources.EnabledBit);
            // The last wins when a hand-edited file repeats one.
            foreach (var s in Sources ?? new())
                if (s != null) bits[s.Source] = new(s.Source, (byte)s.Settings, 0xFF);
            return bits.Values.ToList();
        }
    }

    /// <summary>Anything in here that is switched on or set, as opposed to
    /// a radio left at its defaults (open mode is on in those).</summary>
    [JsonIgnore]
    public bool HasSettings =>
        WifiEnabled == true || !string.IsNullOrEmpty(Ssid) || !string.IsNullOrEmpty(VbanStreamName)
        || Control is { Udp: true } or { Ble: true }
        || SourcesToRestore.Any(s => (s.Settings & WirelessSources.EnabledBit) != 0);
}

/// <summary>One RADIO.WL_SOURCES row: the source's index and its settings bits
/// (1 enabled, 2 discoverable, 4 connectable, 8 auto switch).</summary>
public sealed class DeviceBackupWirelessSource
{
    public int Source { get; set; }
    public int Settings { get; set; }
}

/// <summary>What a file says about one wireless input: <paramref name="Mask"/>
/// has the settings bits it holds, and the device keeps its own others.</summary>
public readonly record struct DeviceBackupSourceBits(int Source, byte Settings, byte Mask);

/// <summary>Wi-Fi control's switches and port. A field a (hand-edited) file
/// leaves out keeps the device's value; a backup writes them all.</summary>
public sealed class DeviceBackupWifiControl
{
    /// <summary>UDP control (RADIO_CTRL bit 1).</summary>
    public bool? Udp { get; set; }

    /// <summary>Bluetooth LE control (bit 2).</summary>
    public bool? Ble { get; set; }

    /// <summary>Open mode: no token check (bit 4).</summary>
    public bool? OpenMode { get; set; }

    /// <summary>Stored UDP port; 0 is the default.</summary>
    public int? Port { get; set; }

    /// <summary>An access token was set. Information only: the token itself
    /// is never readable.</summary>
    public bool? TokenSet { get; set; }

    /// <summary>The switches over <paramref name="current"/>'s: a switch this
    /// record leaves out keeps the device's bit.</summary>
    public byte BitsOver(byte current)
    {
        byte bits = current;
        void Put(bool? on, byte bit)
        {
            if (on is bool b) bits = (byte)(b ? bits | bit : bits & ~bit);
        }
        Put(Udp, WifiControlConfig.UdpBit);
        Put(Ble, WifiControlConfig.BleBit);
        Put(OpenMode, WifiControlConfig.OpenBit);
        return bits;
    }
}

/// <summary>The Bluetooth switches as files before
/// <see cref="DeviceBackupWireless.Sources"/> kept them. A field a (hand-edited)
/// file leaves out keeps the device's value.</summary>
public sealed class DeviceBackupBluetooth
{
    public bool? Sink { get; set; }
    public bool? Discoverable { get; set; }
    public bool? Connectable { get; set; }
    public bool? AutoSwitch { get; set; }

    public DeviceBackupSourceBits ToBits()
    {
        byte settings = 0, mask = 0;
        void Put(bool? on, byte bit)
        {
            if (on is not bool b) return;
            mask |= bit;
            if (b) settings |= bit;
        }
        Put(Sink, WirelessSources.EnabledBit);
        Put(Discoverable, WirelessSources.DiscoverableBit);
        Put(Connectable, WirelessSources.ConnectableBit);
        Put(AutoSwitch, WirelessSources.AutoSwitchBit);
        return new DeviceBackupSourceBits(WirelessSources.Bluetooth, settings, mask);
    }
}

// ── Restore decisions that need no device ───────────────────────────────

/// <summary>The Control Surfaces tables as read from a device.</summary>
public sealed class CsDeviceTables
{
    public required CsCapsHeader Caps { get; init; }
    public required IReadOnlyList<CsNounDesc?> Nouns { get; init; }
    public required int InputCount { get; init; }
    public required int OutputCount { get; init; }
    public required IReadOnlyList<CsBinding> Bindings { get; init; }
    public required IReadOnlyList<string> Names { get; init; }
    /// <summary>Null when the firmware has no IR commands.</summary>
    public IReadOnlyList<IrCommand>? IrCommands { get; init; }
    /// <summary>Null when the firmware has none.</summary>
    public IReadOnlyList<CsMacro>? Macros { get; init; }
    /// <summary>One per macro. Null before caps v28.</summary>
    public IReadOnlyList<CsAutoTrigger>? Triggers { get; init; }
    /// <summary>Whether macros may start by themselves. Null before caps v28.</summary>
    public bool? Armed { get; init; }
    /// <summary>Null without display support.</summary>
    public CsDisplayCfg? DisplayCfg { get; init; }
    public IReadOnlyList<CsDisplayPage>? DisplayPages { get; init; }
    public byte DisplayModelCount { get; init; }
    /// <summary>Every slot's aux switch and level (8.8 percent). Null without aux
    /// outputs.</summary>
    public (bool[] On, ushort[] LevelQ8)? Aux { get; init; }

    /// <summary>
    /// Every table, straight from the device. Null when it has no Control Surfaces
    /// this app can edit. An entry that will not read throws: an edit or a restore
    /// would take a gap here for an empty entry and write over what the device
    /// has. Blocking.
    /// </summary>
    public static CsDeviceTables? Read(DspDevice device)
    {
        if (!device.Implements(VC.CS.CAPS, get: true)) return null;
        var caps = Require(device, device.GetCsCaps, "what it offers");
        if (!caps.Supported) return null;

        var nouns = new CsNounDesc?[caps.NounCount];
        for (int n = 0; n < nouns.Length; n++)
            nouns[n] = Require(device, () => device.GetCsNounDesc(n), "a parameter description");

        int slots = Math.Min((int)caps.MaxBindings, CsLimits.MaxBindings);
        var bindings = new CsBinding[slots];
        var names = new string[slots];
        for (int s = 0; s < slots; s++)
        {
            bindings[s] = Require(device, () => device.GetCsBinding(s), "a control");
            names[s] = Require(device, () => device.GetCsName(s), "a control's name");
        }

        IrCommand[]? ir = null;
        if (caps.MaxIrCommands > 0 && caps.TypeCount > (int)CsType.Ir)
        {
            ir = new IrCommand[Math.Min((int)caps.MaxIrCommands, CsLimits.MaxIrCommands)];
            for (int i = 0; i < ir.Length; i++)
                ir[i] = Require(device, () => device.GetCsIrCommand(i), "a remote button");
        }

        CsMacro[]? macros = null;
        CsAutoTrigger[]? triggers = null;
        bool? armed = null;
        if (caps.HasMacros)
        {
            macros = new CsMacro[Math.Min((int)caps.MaxMacros, CsLimits.MaxMacros)];
            for (int m = 0; m < macros.Length; m++)
                macros[m] = Require(device, () => device.GetCsMacro(m), "an automation");
        }
        if (caps.HasAutomations && macros != null)
        {
            triggers = new CsAutoTrigger[macros.Length];
            for (int m = 0; m < triggers.Length; m++)
                triggers[m] = Require(device, () => device.GetCsAutoTrigger(m), "what starts an automation");
            armed = Require(device, device.GetCsAutoStatus, "whether automations start by themselves").Armed;
        }

        CsDisplayCfgRead? display = null;
        CsDisplayPage[]? pages = null;
        if (caps.HasDisplay)
        {
            display = Require(device, device.GetCsDisplayCfg, "the display settings");
            pages = new CsDisplayPage[Math.Min((int)display.MaxPages, CsLimits.MaxDisplayPages)];
            for (int p = 0; p < pages.Length; p++)
                pages[p] = Require(device, () => device.GetCsDisplayPage(p), "a display page");
        }

        return new CsDeviceTables
        {
            Caps = caps, Nouns = nouns, InputCount = device.NumInputChannels, OutputCount = device.NumOutputChannels,
            Bindings = bindings, Names = names, IrCommands = ir, Macros = macros, Triggers = triggers, Armed = armed,
            DisplayCfg = display?.Cfg, DisplayPages = pages, DisplayModelCount = display?.ModelCount ?? 0,
            Aux = caps.HasAux ? device.GetCsAuxStates() : null,
        };
    }

    /// <summary>A read that must answer: tried twice, then the whole read stops.</summary>
    private static T Require<T>(DspDevice device, Func<T?> read, string what) where T : class =>
        read() ?? read() ?? throw new IOException(device.IsConnected
            ? $"The device's Control Surfaces settings could not be read ({what})."
            : "The device disconnected.");
}

/// <summary>What the target firmware offers, read from its caps.</summary>
public sealed class CsTargetInfo
{
    public required CsCapsHeader Caps { get; init; }
    public required IReadOnlyList<CsNounDesc?> Nouns { get; init; }

    /// <summary>The target's channels.</summary>
    public required CsChannelLayout Layout { get; init; }

    /// <summary>The display's own page limit; 0 without a display.</summary>
    public int PageCount { get; init; }

    /// <summary>The display settings the device has now, which a setting the
    /// backup leaves out keeps; null when unknown (the defaults then).</summary>
    public CsDisplayCfg? CurrentDisplayCfg { get; init; }

    public int SlotCount => Math.Min((int)Caps.MaxBindings, CsLimits.MaxBindings);
    public bool IrSupported => Caps.MaxIrCommands > 0 && Caps.TypeCount > (int)CsType.Ir;
    public int IrCount => IrSupported ? Math.Min((int)Caps.MaxIrCommands, CsLimits.MaxIrCommands) : 0;
    public int MacroCount => Caps.HasMacros ? Math.Min((int)Caps.MaxMacros, CsLimits.MaxMacros) : 0;
    public int MacroStepCount => Math.Min((int)Caps.MaxMacroSteps, CsLimits.MaxMacroSteps);
    public bool DisplaySupported => Caps.HasDisplay;

    public bool HasType(int type) => type > 0 && type < Caps.TypeCount && type < Caps.Types.Length;

    /// <summary>A type's descriptor; all zero (no actions) past the table.</summary>
    public CsTypeDesc TypeDesc(CsType type) => (int)type < Caps.Types.Length ? Caps.Types[(int)type] : default;

    public CsNounDesc? Noun(int noun) => noun >= 0 && noun < Nouns.Count ? Nouns[noun] : null;

    public static CsTargetInfo From(CsDeviceTables t) =>
        new()
        {
            Caps = t.Caps, Nouns = t.Nouns, Layout = new CsChannelLayout(t.InputCount, t.OutputCount),
            PageCount = t.DisplayPages?.Count ?? 0, CurrentDisplayCfg = t.DisplayCfg,
        };
}

/// <summary>
/// What a Control Surfaces restore writes, every table sized for the target
/// and encoded for it. A null table is left alone. Built by
/// <see cref="DeviceBackupCsPlan.Build"/>, which has already put every part
/// the target can't hold in <see cref="Skipped"/>.
/// </summary>
public sealed class CsRestorePlan
{
    /// <summary>One per target slot: the binding to hold, cleared for none.</summary>
    public CsBinding[]? Bindings { get; init; }

    /// <summary>One per target slot; "" for unnamed.</summary>
    public string[]? Names { get; init; }

    public IrCommand[]? IrCommands { get; init; }
    public CsMacro[]? Macros { get; init; }

    /// <summary>One per macro; null when the firmware has none.</summary>
    public CsAutoTrigger[]? Triggers { get; init; }

    /// <summary>Whether macros may start by themselves; null leaves the switch.</summary>
    public bool? Armed { get; init; }

    public CsDisplayCfg? DisplayCfg { get; init; }
    public CsDisplayPage[]? DisplayPages { get; init; }

    /// <summary>What to set aux outputs to that come back as they were, by slot.</summary>
    public IReadOnlyDictionary<int, (bool On, ushort LevelQ8)> AuxStates { get; init; } =
        new Dictionary<int, (bool, ushort)>();

    /// <summary>The words a report uses for each target slot.</summary>
    public string[] SlotLabels { get; init; } = Array.Empty<string>();

    public List<string> Skipped { get; } = new();
}

/// <summary>
/// Turning a device's Control Surfaces tables into a backup section and back.
/// Pure: the service reads and writes the device, this decides what.
/// </summary>
public static class DeviceBackupCsPlan
{
    private const string Prefix = "Control Surfaces, ";

    private static readonly ushort TriggerOnly = (ushort)(1 << (int)CsAction.Trigger);

    // ── Capture ──

    public static DeviceBackupControlSurfaces Capture(CsDeviceTables t)
    {
        var cs = new DeviceBackupControlSurfaces
        {
            CapsVersion = t.Caps.CapsVersion,
            InputChannels = t.InputCount,
            AutomaticRuns = t.Armed,
            Slots = new List<DeviceBackupCsSlot>(),
        };
        int slots = Math.Min(Math.Min((int)t.Caps.MaxBindings, CsLimits.MaxBindings), t.Bindings.Count);
        for (int s = 0; s < slots; s++)
        {
            var b = t.Bindings[s];
            string name = s < t.Names.Count ? t.Names[s] ?? "" : "";
            if (!b.IsConfigured && name.Length == 0) continue;
            cs.Slots.Add(new DeviceBackupCsSlot
            {
                Slot = s,
                Name = name.Length > 0 ? name : null,
                Control = b.IsConfigured ? CaptureControl(b, s, t) : null,
            });
        }

        if (t.IrCommands is { } ir)
        {
            cs.IrCommands = new List<DeviceBackupCsIrCommand>();
            for (int i = 0; i < ir.Count; i++)
            {
                var c = ir[i];
                if (!c.IsConfigured) continue;
                var cmd = new DeviceBackupCsIrCommand { Slot = i, Protocol = (int)c.Proto, Code = c.Code };
                FillAction(cmd, c.Noun, c.Action, c.Flags, c.Targets, c.Index, c.Value, c.Step, t.Nouns, NounUnit(c.Noun, t.Nouns));
                cs.IrCommands.Add(cmd);
            }
        }

        if (t.Macros is { } macros)
        {
            cs.Macros = new List<DeviceBackupCsMacro>();
            for (int m = 0; m < macros.Count; m++)
            {
                var mac = macros[m];
                var trigger = t.Triggers?[m];
                if (!mac.IsConfigured && trigger is not { IsConfigured: true }) continue;
                var steps = new List<DeviceBackupCsMacroStep>();
                for (int s = 0; s < mac.StepCount && s < mac.Steps.Length; s++)
                {
                    var st = mac.Steps[s];
                    if (!st.IsConfigured) continue;
                    var step = new DeviceBackupCsMacroStep { DelaySeconds = st.PreDelay * CsLimits.MacroDelayUnitSeconds };
                    FillAction(step, st.Noun, st.Action, st.Flags, st.Targets, st.Index, st.Value, st.Step, t.Nouns, NounUnit(st.Noun, t.Nouns));
                    steps.Add(step);
                }
                cs.Macros.Add(new DeviceBackupCsMacro
                {
                    Slot = m,
                    Name = mac.Name.Length > 0 ? mac.Name : null,
                    Steps = steps,
                    Trigger = trigger is { IsConfigured: true } ? CaptureTrigger(trigger, t.Nouns) : null,
                });
            }
        }

        if (t.DisplayCfg is { } cfg)
        {
            cs.Display = new DeviceBackupCsDisplay
            {
                Mode = (int)cfg.Mode,
                HomePage = cfg.HomePage,
                DwellSeconds = Tenths(cfg.Dwell),
                OverlaySeconds = Tenths(cfg.OverlayHold),
                Brightness = cfg.Brightness,
                OverlayAny = cfg.HasFlag(CsDisplayCfgFlags.OverlayAny),
                EditGated = cfg.HasFlag(CsDisplayCfgFlags.EditGated),
                LabelAlign = (int)cfg.LabelAlign,
                ValueAlign = (int)cfg.ValueAlign,
                EditTimeoutSeconds = Tenths(cfg.EditTimeout),
                ScrollStepMs = cfg.ScrollStep * 10,
                Pages = new List<DeviceBackupCsDisplayPage>(),
            };
            if (t.DisplayPages is { } pages)
            {
                for (int p = 0; p < pages.Count; p++)
                {
                    var pg = pages[p];
                    if (!pg.IsActive) continue;
                    cs.Display.Pages.Add(new DeviceBackupCsDisplayPage
                    {
                        Slot = p, Noun = pg.Noun, Channels = ChannelsOf(pg.Noun, pg.Targets, t.Nouns), Index = pg.Index,
                        Label = pg.Label.Length > 0 ? pg.Label : null, Large = pg.IsLarge, Bar = pg.HasBar,
                    });
                }
            }
        }
        return cs;
    }

    private static DeviceBackupCsControl CaptureControl(CsBinding b, int slot, CsDeviceTables t)
    {
        var unit = BindingUnit(b.Type, b.Noun, t.Nouns);
        var c = new DeviceBackupCsControl
        {
            Type = (int)b.Type,
            Pin = b.Gpio0,
            Pin2 = b.Gpio1 == CsLimits.GpioUnused ? null : b.Gpio1,
            Event = b.Event,
            Brightness = b.BaseBright,
            RangeMin = b.RangeMin == 0 && b.RangeMax == 0 ? null : CsWire.DecodeValue(b.RangeMin, unit),
            RangeMax = b.RangeMin == 0 && b.RangeMax == 0 ? null : CsWire.DecodeValue(b.RangeMax, unit),
            OnDelaySeconds = Tenths(b.OnDelay),
            OffDelaySeconds = Tenths(b.OffDelay),
            Extras = b.Extras,
        };
        FillAction(c, b.Noun, b.Action, b.Flags, b.Targets, b.Index, b.Value, b.Step, t.Nouns, unit);
        if (b.IsContainer) c.Channels = null;
        if (ComesBackAsItWas(b) && t.Aux is { } aux)
        {
            c.AuxOn = aux.On[slot];
            if (b.Type == CsType.AuxPwm) c.AuxLevel = CsWire.DecodeValue((short)aux.LevelQ8[slot], CsUnit.Percent);
        }
        return c;
    }

    private static bool ComesBackAsItWas(CsBinding b) =>
        b.IsAux && (b.Extras & (byte)CsAuxExtras.BootSaved) != 0;

    private static void FillAction(DeviceBackupCsAction a, byte noun, byte action, CsFlags flags, ushort targets, byte index,
        short value, short step, IReadOnlyList<CsNounDesc?> nouns, CsUnit unit)
    {
        a.Noun = noun;
        a.Action = action;
        a.Flags = (int)flags;
        a.Channels = ChannelsOf(noun, targets, nouns);
        a.Index = index;
        a.Unit = (int)unit;
        a.Value = CsWire.DecodeValue(value, unit);
        a.Step = step == 0 ? null : CsWire.DecodeStep(step, unit);
    }

    /// <summary>Null for a noun without channels; empty for a record the device holds
    /// with none selected.</summary>
    private static List<int>? ChannelsOf(int noun, ushort targets, IReadOnlyList<CsNounDesc?> nouns) =>
        noun < nouns.Count && nouns[noun] is { IsTargeted: true } ? CsChannelLayout.List(targets) : null;

    private static DeviceBackupCsTrigger CaptureTrigger(CsAutoTrigger t, IReadOnlyList<CsNounDesc?> nouns)
    {
        List<DeviceBackupCsTerm> Terms(CsAutoTerm[] terms) => terms.Where(x => x.IsConfigured).Select(x =>
        {
            var unit = NounUnit(x.Noun, nouns);
            return new DeviceBackupCsTerm
            {
                Noun = x.Noun, Op = (int)x.Op, RequireAll = (x.Flags & CsFlags.RequireAll) != 0,
                Channels = ChannelsOf(x.Noun, x.Targets, nouns), Index = x.Index,
                Unit = (int)unit, Value = CsWire.DecodeValue(x.Value, unit),
            };
        }).ToList();
        return new DeviceBackupCsTrigger
        {
            Flags = (int)t.Flags,
            HoldOffSeconds = t.HoldOff * CsLimits.TriggerDelayUnitSeconds,
            ReleaseSeconds = t.Release * CsLimits.TriggerDelayUnitSeconds,
            Events = Terms(t.Events),
            Conditions = Terms(t.Conditions),
        };
    }

    /// <summary>The unit a binding's value fields are in. The container types
    /// carry no noun, so theirs are fixed: a dimmable aux output's boot level
    /// is 8.8 percent, the rest (the display's address) plain numbers.</summary>
    public static CsUnit BindingUnit(CsType type, int noun, IReadOnlyList<CsNounDesc?> nouns) => type switch
    {
        CsType.AuxPwm => CsUnit.Percent,
        CsType.Ir or CsType.Display or CsType.AuxOut => CsUnit.None,
        _ => NounUnit(noun, nouns),
    };

    private static CsUnit NounUnit(int noun, IReadOnlyList<CsNounDesc?> nouns) =>
        noun >= 0 && noun < nouns.Count && nouns[noun] is { } nd ? nd.Unit : CsUnit.None;

    private static bool IsContainer(int type) =>
        (CsType)type is CsType.Ir or CsType.Display or CsType.AuxOut or CsType.AuxPwm;

    private static double Tenths(int raw) => raw / 10.0;

    private static ushort FromTenths(double seconds) =>
        (ushort)Math.Clamp(Math.Round(seconds * 10), 0, ushort.MaxValue);

    // ── Restore ──

    /// <summary>
    /// Plan a restore of <paramref name="backup"/> onto a device offering
    /// <paramref name="target"/>. Everything the target can't hold is left
    /// out and named in <see cref="CsRestorePlan.Skipped"/>: a control whose
    /// type, noun, action or unit the firmware lacks, entries past its
    /// limits, channels it does not have, and anything that names an aux output
    /// that is not restored. <paramref name="sourcePlatform"/> says how a version 1
    /// file counts DSP channels.
    /// </summary>
    public static CsRestorePlan Build(DeviceBackupControlSurfaces backup, CsTargetInfo target, string? sourcePlatform = null)
    {
        var skipped = new List<string>();
        var fit = new ChannelFit(backup, target, sourcePlatform, skipped);

        // Slots: containers first, since the aux nouns check what their target slot holds.
        CsBinding[]? bindings = null;
        string[]? names = null;
        var auxStates = new Dictionary<int, (bool, ushort)>();
        var labels = new string[target.SlotCount];
        for (int s = 0; s < labels.Length; s++) labels[s] = $"control {s + 1}";
        if (backup.Slots != null)
        {
            bindings = Enumerable.Range(0, target.SlotCount).Select(_ => CsBinding.Cleared()).ToArray();
            names = Enumerable.Repeat("", target.SlotCount).ToArray();
            fit.PlannedBindings = bindings;
            var slots = Last(backup.Slots, s => s.Slot).ToList();
            foreach (var s in slots)
            {
                string subject = SlotSubject(s);
                if (s.Slot < 0 || s.Slot >= bindings.Length)
                {
                    skipped.Add(Line(subject, $"this firmware has {bindings.Length} control slots"));
                    continue;
                }
                labels[s.Slot] = subject;
                // As the device will hold it (31 UTF-8 bytes), so the read-back compares like with like.
                names[s.Slot] = ChannelNameLimit.Fit(s.Name ?? "");
            }
            var ordered = slots.Where(s => s.Control != null && s.Slot >= 0 && s.Slot < bindings.Length)
                               .OrderBy(s => IsContainer(s.Control!.Type) ? 0 : 1).ToList();
            foreach (var s in ordered)
            {
                var c = s.Control!;
                if (EncodeControl(c, target, fit, labels[s.Slot], out var reason) is { } b)
                {
                    bindings[s.Slot] = b;
                    if (ComesBackAsItWas(b)) auxStates[s.Slot] = AuxState(c, b);
                }
                else skipped.Add(Line(labels[s.Slot], reason!));
            }
        }

        IrCommand[]? ir = null;
        if (backup.IrCommands != null)
        {
            if (!target.IrSupported)
            {
                if (backup.IrCommands.Any(c => c != null))
                    skipped.Add(Prefix + "IR remote buttons (not supported by this firmware)");
            }
            else
            {
                ir = Enumerable.Range(0, target.IrCount).Select(_ => new IrCommand()).ToArray();
                foreach (var c in Last(backup.IrCommands, c => c.Slot))
                {
                    string subject = $"remote button {c.Slot + 1}";
                    if (c.Slot < 0 || c.Slot >= ir.Length)
                    {
                        skipped.Add(Line(subject, $"this firmware holds {ir.Length} remote buttons"));
                        continue;
                    }
                    if (EncodeIr(c, target, fit, subject, out var reason) is { } cmd) ir[c.Slot] = cmd;
                    else skipped.Add(Line(subject, reason!));
                }
            }
        }

        CsMacro[]? macros = null;
        CsAutoTrigger[]? triggers = null;
        if (backup.Macros != null)
        {
            if (!target.Caps.HasMacros)
            {
                if (backup.Macros.Any(m => m != null))
                    skipped.Add(Prefix + "automations (not supported by this firmware)");
            }
            else
            {
                macros = Enumerable.Range(0, target.MacroCount).Select(_ => new CsMacro()).ToArray();
                // Planned even for a file without any: what the device has now would
                // start steps it was not made for.
                if (target.Caps.HasAutomations)
                    triggers = Enumerable.Range(0, target.MacroCount).Select(_ => new CsAutoTrigger()).ToArray();
                foreach (var m in Last(backup.Macros, m => m.Slot))
                {
                    string subject = MacroSubject(m.Slot, m.Name);
                    if (m.Slot < 0 || m.Slot >= macros.Length)
                    {
                        skipped.Add(Line(subject, $"this firmware holds {macros.Length} automations"));
                        continue;
                    }
                    // As the device will hold it, so the read-back compares like with like.
                    var macro = new CsMacro { Name = ChannelNameLimit.Fit(m.Name ?? "") };
                    var steps = m.Steps ?? new List<DeviceBackupCsMacroStep>();
                    int kept = 0;
                    for (int i = 0; i < steps.Count; i++)
                    {
                        string stepSubject = $"{subject} action {i + 1}";
                        if (steps[i] is not { } step) continue;
                        if (kept >= target.MacroStepCount)
                        {
                            skipped.Add(Line(stepSubject, $"this firmware runs {target.MacroStepCount} actions in an automation"));
                            continue;
                        }
                        if (EncodeStep(step, target, fit, stepSubject, out var reason) is { } st) macro.Steps[kept++] = st;
                        else skipped.Add(Line(stepSubject, reason!));
                    }
                    macro.StepCount = (byte)kept;
                    macros[m.Slot] = macro;

                    if (m.Trigger == null) continue;
                    string triggerSubject = $"triggers and conditions of automation {m.Slot + 1}";
                    if (triggers == null)
                        skipped.Add(Line(triggerSubject, "not supported by this firmware"));
                    else if (kept == 0 && steps.Count > 0)
                        skipped.Add(Line(triggerSubject, "none of its actions are restored on this device"));
                    else if (EncodeTrigger(m.Trigger, target, fit, triggerSubject, out var why) is { } trigger)
                        triggers[m.Slot] = trigger;
                    else skipped.Add(Line(triggerSubject, why!));
                }
            }
        }

        CsDisplayCfg? displayCfg = null;
        CsDisplayPage[]? pages = null;
        if (backup.Display is { } display)
        {
            if (!target.DisplaySupported)
            {
                if (display.Pages is { Count: > 0 })
                    skipped.Add(Prefix + "display pages and settings (not supported by this firmware)");
            }
            else
            {
                displayCfg = EncodeDisplayCfg(display, target);
                if (display.Pages != null)
                {
                    pages = Enumerable.Range(0, target.PageCount).Select(_ => new CsDisplayPage()).ToArray();
                    foreach (var p in Last(display.Pages, p => p.Slot))
                    {
                        string subject = $"display page {p.Slot + 1}";
                        if (p.Slot < 0 || p.Slot >= pages.Length)
                        {
                            skipped.Add(Line(subject, $"this display holds {pages.Length} pages"));
                            continue;
                        }
                        if (EncodePage(p, target, fit, skipped, subject, out var reason) is { } page) pages[p.Slot] = page;
                        else skipped.Add(Line(subject, reason!));
                    }
                    if (displayCfg.HomePage >= pages.Length) displayCfg.HomePage = 0;
                }
            }
        }

        var plan = new CsRestorePlan
        {
            Bindings = bindings, Names = names, IrCommands = ir, Macros = macros, Triggers = triggers,
            Armed = target.Caps.HasAutomations ? backup.AutomaticRuns : null,
            DisplayCfg = displayCfg, DisplayPages = pages, AuxStates = auxStates, SlotLabels = labels,
        };
        plan.Skipped.AddRange(skipped);
        return plan;
    }

    /// <summary>
    /// The order bindings are written in: aux outputs first (a control on an
    /// aux noun is refused unless its slot already holds one), then the other
    /// containers (the display's first attach seeds pages, which the page
    /// writes then replace), then everything else.
    /// </summary>
    public static IReadOnlyList<int> BindingWriteOrder(IReadOnlyList<CsBinding> planned) =>
        Enumerable.Range(0, planned.Count)
            .OrderBy(s => planned[s].IsAux ? 0 : planned[s].IsContainer ? 1 : 2)
            .ThenBy(s => s)
            .ToList();

    /// <summary>What the report calls a macro: its number, and its name if it has one.</summary>
    public static string MacroLabel(int slot, CsMacro macro) => MacroSubject(slot, macro.Name);

    /// <summary>
    /// What a re-read after the writes shows differently from the plan, by
    /// the names the report uses for each entry. The writes are confirmed one
    /// by one, but a refused or half-taken one would otherwise go unseen. An
    /// entry empty on both sides matches whatever its unused bytes hold.
    /// </summary>
    public static List<string> Mismatches(CsRestorePlan plan, CsDeviceTables after)
    {
        var differ = new List<string>();
        static bool Same<T>(T planned, T read, Func<T, bool> used, Func<T, T, bool> equal) =>
            (!used(planned) && !used(read)) || equal(planned, read);

        if (plan.Bindings is { } bindings)
            for (int s = 0; s < bindings.Length && s < after.Bindings.Count; s++)
                if (!Same(bindings[s], after.Bindings[s], b => b.IsConfigured, (a, b) => a.WireEquals(b)))
                    differ.Add(Label(plan, s));
        if (plan.Names is { } names)
            for (int s = 0; s < names.Length && s < after.Names.Count; s++)
                if (!string.Equals(names[s], after.Names[s] ?? "", StringComparison.Ordinal))
                    differ.Add($"the name of {Label(plan, s)}");
        if (plan.IrCommands is { } ir && after.IrCommands is { } irRead)
            for (int i = 0; i < ir.Length && i < irRead.Count; i++)
                if (!Same(ir[i], irRead[i], c => c.IsConfigured, (a, b) => a.WireEquals(b)))
                    differ.Add($"remote button {i + 1}");
        if (plan.Macros is { } macros && after.Macros is { } macrosRead)
            for (int m = 0; m < macros.Length && m < macrosRead.Count; m++)
                if (!Same(macros[m], macrosRead[m], x => x.IsConfigured, (a, b) => a.WireEquals(b)))
                    differ.Add(MacroLabel(m, macros[m]));
        if (plan.Triggers is { } triggers && after.Triggers is { } triggersRead)
            for (int m = 0; m < triggers.Length && m < triggersRead.Count; m++)
                if (!triggers[m].WireEquals(triggersRead[m]))
                    differ.Add($"the triggers and conditions of automation {m + 1}");
        if (plan.DisplayPages is { } pages && after.DisplayPages is { } pagesRead)
            for (int p = 0; p < pages.Length && p < pagesRead.Count; p++)
                if (!Same(pages[p], pagesRead[p], x => x.IsActive, (a, b) => a.WireEquals(b)))
                    differ.Add($"display page {p + 1}");
        if (plan.DisplayCfg is { } cfg && after.DisplayCfg is { } cfgRead && !cfg.WireEquals(cfgRead))
            differ.Add("display settings");
        return differ;
    }

    private static string Label(CsRestorePlan plan, int slot) =>
        slot < plan.SlotLabels.Length ? plan.SlotLabels[slot] : $"control {slot + 1}";

    /// <summary>Slots whose current binding must go before anything is
    /// written: those giving up their type or pins, so the pins are free for
    /// whichever slot (or control interface) takes them next, and those changing
    /// their gesture, which another slot may take over. The rest are written over:
    /// clearing one that keeps its pins would lose what an aux output is doing.</summary>
    public static IReadOnlyList<int> SlotsToClear(IReadOnlyList<CsBinding> current, IReadOnlyList<CsBinding> planned)
    {
        var list = new List<int>();
        for (int s = 0; s < current.Count && s < planned.Count; s++)
        {
            CsBinding was = current[s], will = planned[s];
            if (was.IsConfigured && (was.Type != will.Type || was.Gpio0 != will.Gpio0 || was.Gpio1 != will.Gpio1
                                     || was.Event != will.Event)) list.Add(s);
        }
        return list;
    }

    private static CsBinding? EncodeControl(DeviceBackupCsControl c, CsTargetInfo t, ChannelFit fit, string subject,
        out string? reason)
    {
        if (!t.HasType(c.Type))
        {
            reason = $"{TypeName(c.Type)} controls are not supported by this firmware";
            return null;
        }
        if (c.Pin is < 0 or > 255 || c.Pin2 is < 0 or > 255 || c.Event is < 0 or > 255 || !IsValid(c))
        {
            reason = "the backup's record for it is not valid";
            return null;
        }

        var unit = BindingUnit((CsType)c.Type, c.Noun, t.Nouns);
        ushort targets = 0;
        if (!IsContainer(c.Type))
        {
            reason = CheckAction(c, t, t.TypeDesc((CsType)c.Type).Actions)
                     ?? fit.Fit(c.Noun, c.Index, c.Channels, c.Target, (c.Flags & OldGroupFlag) != 0, subject, out targets);
            if (reason != null) return null;
        }
        if (!ConvertAction(c, unit, out var value, out var step, out reason, fit.Skipped, subject)) return null;

        short rangeMin = 0, rangeMax = 0;
        if (c.RangeMin != null || c.RangeMax != null)
        {
            var from = (CsUnit)c.Unit;
            if (!TryEncode(ConvertValue(c.RangeMin ?? 0, from, unit), unit, out rangeMin)
                || !TryEncode(ConvertValue(c.RangeMax ?? 0, from, unit), unit, out rangeMax))
            {
                reason = "its range does not fit this firmware's encoding";
                return null;
            }
        }

        return new CsBinding
        {
            Type = (CsType)c.Type,
            Noun = (byte)c.Noun,
            Action = (byte)c.Action,
            Flags = FlagsFor(c.Flags, targets),
            Gpio0 = (byte)c.Pin,
            Gpio1 = c.Pin2 is int p2 ? (byte)p2 : CsLimits.GpioUnused,
            Event = (byte)c.Event,
            Targets = targets,
            Index = (byte)c.Index,
            BaseBright = (byte)Math.Clamp(c.Brightness, 0, 255),
            Value = value,
            Step = step,
            RangeMin = rangeMin,
            RangeMax = rangeMax,
            OnDelay = FromTenths(c.OnDelaySeconds),
            OffDelay = FromTenths(c.OffDelaySeconds),
            Extras = (byte)Math.Clamp(c.Extras, 0, 255),
        };
    }

    /// <summary>What an aux output that comes back as it was should be doing.</summary>
    private static (bool On, ushort LevelQ8) AuxState(DeviceBackupCsControl c, CsBinding b)
    {
        bool on = c.AuxOn ?? (b.Extras & (byte)CsAuxExtras.BootOn) != 0;
        short level = c.AuxLevel is double l ? CsWire.EncodeValue(Math.Clamp(l, 0, 100), CsUnit.Percent) : b.Value;
        return (on, (ushort)Math.Max((short)0, level));
    }

    /// <summary>Version 1's mark on a record that named a channel group.</summary>
    private const int OldGroupFlag = 0x20;

    /// <summary>The flags a record can carry: the group mark is gone, and the two that
    /// say how channels go together are refused on a single one.</summary>
    private static CsFlags FlagsFor(int flags, ushort targets)
    {
        flags &= ~OldGroupFlag;
        if (CsChannelLayout.Count(targets) < 2) flags &= ~(int)(CsFlags.MatchAbs | CsFlags.RequireAll);
        return (CsFlags)flags;
    }

    private static bool IsValid(DeviceBackupCsAction a) =>
        a.Noun is >= 0 and <= 255 && a.Action is >= 0 and <= 255 && a.Flags is >= 0 and <= 255 && a.Index is >= 0 and <= 255;

    private static IrCommand? EncodeIr(DeviceBackupCsIrCommand c, CsTargetInfo t, ChannelFit fit, string subject,
        out string? reason)
    {
        if (c.Protocol is <= 0 or > 255 || c.Code == 0)
        {
            reason = "it holds no learned code";
            return null;
        }
        if (!IsValid(c))
        {
            reason = "the backup's record for it is not valid";
            return null;
        }
        ushort targets = 0;
        reason = CheckAction(c, t, t.TypeDesc(CsType.Ir).Actions)
                 ?? fit.Fit(c.Noun, c.Index, c.Channels, c.Target, (c.Flags & OldGroupFlag) != 0, subject, out targets);
        if (reason != null) return null;
        if (!ConvertAction(c, NounUnit(c.Noun, t.Nouns), out var value, out var step, out reason, fit.Skipped, subject)) return null;
        return new IrCommand
        {
            Noun = (byte)c.Noun, Action = (byte)c.Action, Flags = FlagsFor(c.Flags, targets), Targets = targets,
            Index = (byte)c.Index, Proto = (CsIrProto)c.Protocol, Value = value, Step = step, Code = c.Code,
        };
    }

    /// <summary>What a step may do: no HOLD, since nothing would end it.</summary>
    private const ushort StepActions = (1 << (int)CsAction.Set) | (1 << (int)CsAction.Toggle) | (1 << (int)CsAction.Inc)
                                       | (1 << (int)CsAction.Dec) | (1 << (int)CsAction.Trigger);

    private static CsMacroStep? EncodeStep(DeviceBackupCsMacroStep s, CsTargetInfo t, ChannelFit fit, string subject,
        out string? reason)
    {
        if (!IsValid(s))
        {
            reason = "the backup's record for it is not valid";
            return null;
        }
        if (s.Noun == (int)CsNoun.Macro)
        {
            reason = "an automation cannot run another automation";
            return null;
        }
        ushort targets = 0;
        reason = CheckAction(s, t, StepActions)
                 ?? fit.Fit(s.Noun, s.Index, s.Channels, s.Target, (s.Flags & OldGroupFlag) != 0, subject, out targets);
        if (reason != null) return null;
        if (!ConvertAction(s, NounUnit(s.Noun, t.Nouns), out var value, out var step, out reason, fit.Skipped, subject)) return null;
        var st = new CsMacroStep
        {
            Noun = (byte)s.Noun, Action = (byte)s.Action, Flags = FlagsFor(s.Flags, targets), Targets = targets,
            Index = (byte)s.Index, Value = value, Step = step,
        };
        st.PreDelaySeconds = Math.Max(0, s.DelaySeconds);
        return st;
    }

    /// <summary>A trigger, whole or not at all: without one of its terms it would
    /// start the macro at other times.</summary>
    private static CsAutoTrigger? EncodeTrigger(DeviceBackupCsTrigger b, CsTargetInfo t, ChannelFit fit, string subject,
        out string? reason)
    {
        var trigger = new CsAutoTrigger
        {
            Flags = (CsAutoFlags)(byte)b.Flags,
            HoldOff = ToHundredths(b.HoldOffSeconds),
            Release = ToHundredths(b.ReleaseSeconds),
        };
        reason = Place(b.Events, trigger.Events, "trigger") ?? Place(b.Conditions, trigger.Conditions, "condition");
        return reason == null ? trigger : null;

        static ushort ToHundredths(double seconds) =>
            (ushort)Math.Clamp(Math.Round(seconds / CsLimits.TriggerDelayUnitSeconds), 0, ushort.MaxValue);

        string? Place(List<DeviceBackupCsTerm>? from, CsAutoTerm[] to, string what)
        {
            var terms = (from ?? new List<DeviceBackupCsTerm>()).Where(x => x != null).ToList();
            if (terms.Count > to.Length) return $"this firmware takes {to.Length} {what}s";
            for (int i = 0; i < terms.Count; i++)
            {
                if (EncodeTerm(terms[i], t, fit, $"{subject}, {what} {i + 1}", out var why) is not { } term) return why;
                to[i] = term;
            }
            return null;
        }
    }

    private static CsAutoTerm? EncodeTerm(DeviceBackupCsTerm x, CsTargetInfo t, ChannelFit fit, string subject, out string? reason)
    {
        if (t.Noun(x.Noun) is not { } nd || x.Index is < 0 or > 255 || !CsNounInfo.WatchableNouns(t.Nouns).Contains(x.Noun))
        {
            reason = "a function it reads is not available on this device";
            return null;
        }
        bool range = nd.Kind == CsKind.Continuous;
        bool op = (CsAutoOp)x.Op is CsAutoOp.Ge or CsAutoOp.Lt ? range : (CsAutoOp)x.Op is CsAutoOp.Eq or CsAutoOp.Ne && !range;
        if (!op || !UnitsCompatible((CsUnit)x.Unit, nd.Unit) || !TryEncode(ConvertValue(x.Value, (CsUnit)x.Unit, nd.Unit), nd.Unit, out var value)
            || (range ? value < nd.MinQ || value > nd.MaxQ : value < 0 || value >= (nd.Kind == CsKind.Enum ? nd.EnumCount : 2)))
        {
            reason = "a value it compares with is not available on this device";
            return null;
        }
        reason = fit.Fit(x.Noun, x.Index, x.Channels, null, false, subject, out var targets);
        if (reason != null) return null;
        return new CsAutoTerm
        {
            Noun = (byte)x.Noun, Op = (CsAutoOp)x.Op, Index = (byte)x.Index, Targets = targets, Value = value,
            Flags = x.RequireAll ? FlagsFor((int)CsFlags.RequireAll, targets) : CsFlags.None,
        };
    }

    /// <summary>
    /// Puts a saved record's channels in the target's numbering. A version 1 record
    /// names one channel or a group; its conversion matches the firmware's own of
    /// the stored config.
    /// </summary>
    private sealed class ChannelFit
    {
        private readonly CsTargetInfo _target;
        private readonly int _sourceInputs;
        private readonly Dictionary<int, DeviceBackupCsGroup> _groups;

        public List<string> Skipped { get; }

        /// <summary>The bindings the plan holds so far (containers go first), or null
        /// when the restore leaves them alone.</summary>
        public CsBinding[]? PlannedBindings { get; set; }

        public ChannelFit(DeviceBackupControlSurfaces backup, CsTargetInfo target, string? sourcePlatform, List<string> skipped)
        {
            _target = target;
            Skipped = skipped;
            _sourceInputs = backup.InputChannels ?? sourcePlatform switch
            {
                "RP2040" => 2,
                "RP2350" => 8,
                _ => target.Layout.InputCount,
            };
            _groups = Last(backup.Groups ?? new List<DeviceBackupCsGroup>(), g => g.Slot).ToDictionary(g => g.Slot);
        }

        /// <summary>A version 1 group's name; null when it had none.</summary>
        public string? GroupName(int slot) =>
            _groups.TryGetValue(slot, out var g) && !string.IsNullOrWhiteSpace(g.Name) ? g.Name.Trim() : null;

        /// <summary>The channels to write, or why the record can't be restored.
        /// Channels the target lacks are left out of a record that keeps others, and
        /// reported.</summary>
        public string? Fit(int noun, int band, List<int>? channels, int? oldTarget, bool grouped, string subject, out ushort targets)
        {
            targets = 0;
            if (_target.Noun(noun) is not { IsTargeted: true } nd) return null;
            if (channels == null)
            {
                if (!grouped) channels = oldTarget is int t ? new List<int> { t } : new List<int>();
                else if (_groups.TryGetValue(oldTarget ?? -1, out var g) && g.Channels is { Count: > 0 }
                         && (g.Kind == (int)nd.TargetKind || (g.Kind == (int)CsTarget.DspCh && nd.HasBand)))
                    channels = g.Channels;
                else return "its channel group was empty or did not suit the function";
            }
            channels = channels.Distinct().Order().ToList();
            if (channels.Count == 0) return "it has no channels selected";

            if (nd.TargetKind == CsTarget.Aux)
            {
                int slot = channels[0];
                bool ok = PlannedBindings != null && slot >= 0 && slot < PlannedBindings.Length
                          && (noun == (int)CsNoun.AuxLevel ? PlannedBindings[slot].Type == CsType.AuxPwm : PlannedBindings[slot].IsAux);
                if (!ok) return $"the aux output it switches (slot {slot + 1}) is not restored on this device";
                targets = CsChannelLayout.Bit(slot);
                return null;
            }

            var allowed = _target.Layout.Choices(nd, noun, band);
            var lost = new List<string>();
            foreach (int c in channels)
            {
                bool dsp = nd.TargetKind is not (CsTarget.InputCh or CsTarget.OutputCh);
                bool input = dsp ? c < _sourceInputs : nd.TargetKind == CsTarget.InputCh;
                int number = dsp && !input ? c - _sourceInputs : c;
                int here = !dsp ? c : input ? (c < _target.Layout.InputCount ? c : -1) : number + _target.Layout.InputCount;
                if (allowed.Contains(here)) targets |= CsChannelLayout.Bit(here);
                else lost.Add($"{(input ? "In" : "Out")} {number + 1}");
            }
            string names = string.Join(", ", lost);
            if (targets == 0) return $"{names} not available on this device";
            if (lost.Count > 0) Skipped.Add(Line($"{subject}: {names}", "not available on this device"));
            return null;
        }
    }

    /// <summary>Whether the target can run this action: its noun, action and enum
    /// value. Null when it can, else why not.</summary>
    private static string? CheckAction(DeviceBackupCsAction a, CsTargetInfo t, ushort typeActions)
    {
        string noun = CsNounInfo.Name(a.Noun);
        if (t.Noun(a.Noun) is not { IsBindable: true } nd)
            return $"{noun} is not available on this firmware";
        if (a.Action > 15 || (typeActions & nd.Actions & (1 << a.Action)) == 0)
            return $"{ActionName(a.Action)} {noun} is not supported by this firmware";

        bool comparesValue = (CsAction)a.Action is CsAction.Set or CsAction.Momentary
                             or CsAction.IndEquals or CsAction.IndAbove;
        if (comparesValue && nd.Kind == CsKind.Enum && (a.Value < 0 || a.Value >= nd.EnumCount))
            return $"{noun} \"{CsNounInfo.EnumLabel(a.Noun, (int)Math.Round(a.Value))}\" is not offered by this firmware";
        return null;
    }

    /// <summary>The value and step in the target's unit. Units that differ
    /// only in encoding (ms in 8.8 and ms on a log scale) convert; any other
    /// change of unit means the noun changed meaning, and the record is not
    /// restored.</summary>
    private static bool ConvertAction(DeviceBackupCsAction a, CsUnit to, out short value, out short step,
        out string? reason, List<string> skipped, string subject)
    {
        value = step = 0;
        reason = null;
        var from = (CsUnit)a.Unit;
        if (!UnitsCompatible(from, to))
        {
            reason = $"{CsNounInfo.Name(a.Noun)} uses a different unit on this firmware";
            return false;
        }
        if (!TryEncode(ConvertValue(a.Value, from, to), to, out value))
        {
            reason = "its value does not fit this firmware's encoding";
            return false;
        }
        if (a.Step is double s)
        {
            if (CsWire.UnitStepsInOctaves(from) != CsWire.UnitStepsInOctaves(to))
            {
                skipped.Add(Line(subject, "its step size uses another scale on this firmware and was reset to the default"));
            }
            else
            {
                double raw = Math.Round(to == CsUnit.None ? s : s * 256.0);
                if (raw < short.MinValue || raw > short.MaxValue)
                {
                    reason = "its step does not fit this firmware's encoding";
                    return false;
                }
                step = (short)raw;
            }
        }
        return true;
    }

    /// <summary>Whether a value in <paramref name="from"/> can be written in
    /// <paramref name="to"/>.</summary>
    public static bool UnitsCompatible(CsUnit from, CsUnit to) =>
        from == to || (from is CsUnit.Ms or CsUnit.MsLog && to is CsUnit.Ms or CsUnit.MsLog);

    private static double ConvertValue(double v, CsUnit from, CsUnit to) =>
        // Both ms units hold milliseconds; MS_LOG only whole ones.
        to == CsUnit.MsLog && from == CsUnit.Ms ? Math.Round(v) : v;

    private static bool TryEncode(double v, CsUnit u, out short raw)
    {
        double r = Math.Round(CsWire.UnitIsFixedPoint(u) ? v * 256.0 : v);
        raw = 0;
        if (double.IsNaN(r) || r < short.MinValue || r > short.MaxValue) return false;
        raw = (short)r;
        return true;
    }

    /// <summary>The display settings to write: the backup's over the device's
    /// own, so one a hand-edited file leaves out stays as the device has it.</summary>
    private static CsDisplayCfg EncodeDisplayCfg(DeviceBackupCsDisplay d, CsTargetInfo t)
    {
        var cfg = t.CurrentDisplayCfg?.Clone() ?? new CsDisplayCfg();
        if (d.Mode is int mode) cfg.Mode = mode is >= 0 and <= 2 ? (CsDisplayMode)mode : CsDisplayMode.Fixed;
        if (d.HomePage is int home) cfg.HomePage = (byte)Math.Clamp(home, 0, CsLimits.MaxDisplayPages - 1);
        if (d.DwellSeconds is double dwell) cfg.Dwell = FromTenths(dwell);
        if (d.OverlaySeconds is double overlay) cfg.OverlayHold = FromTenths(overlay);
        if (d.Brightness is int brightness) cfg.Brightness = (byte)Math.Clamp(brightness, 0, 255);
        if (d.EditTimeoutSeconds is double timeout) cfg.EditTimeout = FromTenths(timeout);
        if (d.OverlayAny is bool any) cfg.SetFlag(CsDisplayCfgFlags.OverlayAny, any);
        if (d.EditGated is bool gated) cfg.SetFlag(CsDisplayCfgFlags.EditGated, gated);
        if (d.LabelAlign is int la) cfg.LabelAlign = la is >= 0 and <= 2 ? (CsDisplayAlign)la : CsDisplayAlign.Left;
        if (d.ValueAlign is int va) cfg.ValueAlign = va is >= 0 and <= 2 ? (CsDisplayAlign)va : CsDisplayAlign.Left;
        if (d.ScrollStepMs is int scrollMs)
        {
            int step = (int)Math.Round(scrollMs / 10.0);
            cfg.ScrollStep = (byte)(step is >= 10 and <= 250 ? step : 0);
        }
        return cfg;
    }

    private static CsDisplayPage? EncodePage(DeviceBackupCsDisplayPage p, CsTargetInfo t, ChannelFit fit,
        List<string> skipped, string subject, out string? reason)
    {
        string noun = CsNounInfo.Name(p.Noun);
        if (p.Noun is < 0 or > 255 || p.Index is < 0 or > 255)
        {
            reason = "the backup's record for it is not valid";
            return null;
        }
        if (t.Noun(p.Noun) is not { IsDisplayable: true } nd
            || p.Noun is (int)CsNoun.DisplayPage or (int)CsNoun.DisplayEdit or (int)CsNoun.PageValue)
        {
            reason = $"{noun} is not available on this firmware";
            return null;
        }
        if (nd.Actions == TriggerOnly)
        {
            reason = $"{noun} can't be shown as a page on this firmware";
            return null;
        }
        reason = fit.Fit(p.Noun, p.Index, p.Channels, p.Target, p.Grouped, subject, out var targets);
        if (reason != null) return null;
        // A page that showed a named group keeps the title the panel drew for it.
        string label = p.Label
            ?? (p.Grouped && fit.GroupName(p.Target ?? -1) is { } group ? $"{group} {CsPageLabel.NounLabel(p.Noun)}" : "");
        var page = new CsDisplayPage
        {
            Noun = (byte)p.Noun, Targets = targets, Index = (byte)p.Index,
            Label = ChannelNameLimit.Fit(label, CsLimits.PageLabelBytes),
        };
        page.SetFlag(CsDisplayPageFlags.Active, true);
        page.SetFlag(CsDisplayPageFlags.Large, p.Large);
        if (p.Bar)
        {
            if (CsNounInfo.BarAllowed(p.Noun, t.Nouns))
                page.SetFlag(CsDisplayPageFlags.Bar, true);
            else
                skipped.Add(Line(subject, "its level bar is not supported by this firmware and was left out"));
        }
        return page;
    }

    // ── Words ──

    private static string Line(string subject, string reason) => $"{Prefix}{subject} ({reason})";

    private static string SlotSubject(DeviceBackupCsSlot s)
    {
        string kind = s.Control is { Type: (int)CsType.AuxOut or (int)CsType.AuxPwm } ? "aux output" : "control";
        return string.IsNullOrWhiteSpace(s.Name) ? $"{kind} {s.Slot + 1}" : $"{kind} {s.Slot + 1} \"{s.Name!.Trim()}\"";
    }

    private static string MacroSubject(int slot, string? name) =>
        string.IsNullOrWhiteSpace(name) ? $"automation {slot + 1}" : $"automation {slot + 1} \"{name!.Trim()}\"";

    public static string TypeName(int type) => (CsType)type switch
    {
        CsType.Button => "Button",
        CsType.Switch => "Switch",
        CsType.Pot => "Potentiometer",
        CsType.Encoder => "Rotary encoder",
        CsType.Led => "LED",
        CsType.LedPwm => "Dimmable LED",
        CsType.Ir => "IR receiver",
        CsType.Display => "Display",
        CsType.AuxOut => "Aux output",
        CsType.AuxPwm => "Dimmable aux output",
        _ => $"Type {type}",
    };

    private static string ActionName(int action) => (CsAction)action switch
    {
        CsAction.Adjust => "Adjusting",
        CsAction.Step => "Stepping",
        CsAction.Inc => "Raising",
        CsAction.Dec => "Lowering",
        CsAction.Toggle => "Toggling",
        CsAction.Set => "Setting",
        CsAction.Follow => "Following a switch with",
        CsAction.Trigger => "Triggering",
        CsAction.IndEquals or CsAction.IndAbove or CsAction.IndLevel => "Indicating",
        CsAction.Momentary => "Holding",
        _ => $"Action {action} on",
    };

    /// <summary>One entry per slot, the last when a hand-edited file repeats
    /// one, in slot order; null entries dropped.</summary>
    private static IEnumerable<T> Last<T>(IEnumerable<T?> items, Func<T, int> slot) where T : class
    {
        var bySlot = new SortedDictionary<int, T>();
        foreach (var item in items)
            if (item != null) bySlot[slot(item)] = item;
        return bySlot.Values;
    }
}

/// <summary>How the app reaches the device a restore writes to.</summary>
public enum DeviceBackupLink { Usb, Wifi, Hub }

/// <summary>Which radio settings one pass of a restore writes
/// (<see cref="DeviceBackupWirelessPlan.Build"/>).</summary>
public enum DeviceBackupWirelessPart { All, Inputs, Network }

/// <summary>One radio setting a restore will write, in the order they go: the
/// VBAN name first, so an auto switch turned on after it has its stream.</summary>
public enum DeviceBackupWirelessWriteKind { VbanName, Source, WifiEnabled, Control }

public sealed record DeviceBackupWirelessWrite(
    DeviceBackupWirelessWriteKind Kind,
    bool On = false,
    byte ControlBits = 0,
    ushort Port = 0,
    int Source = 0,
    byte Settings = 0,
    string? Name = null);

/// <summary>The target's radio, as read when a restore starts.</summary>
public sealed record DeviceBackupWirelessTarget
{
    /// <summary>The build has the radio page and a radio is fitted.</summary>
    public bool RadioPresent { get; init; }

    /// <summary>The firmware has the Wi-Fi settings (join switch, control); a
    /// Bluetooth-only radio build would not.</summary>
    public bool WifiSupported { get; init; }
    public bool? WifiEnabled { get; init; }
    public WifiControlConfig? Control { get; init; }
    /// <summary>The wireless sources; null when they would not read.</summary>
    public WirelessSources? Sources { get; init; }
    /// <summary>Null when the firmware has no VBAN or the name would not read.</summary>
    public VbanStreamName? VbanName { get; init; }
}

/// <summary>The radio part of a restore. Pure.</summary>
public static class DeviceBackupWirelessPlan
{
    /// <summary>How the report names the join switch and the control settings.</summary>
    public static string JoinSwitch(bool on) => $"\"{Wireless.JoinSwitchTitle}\" switched {(on ? "on" : "off")}";
    public const string ControlSettings = "Settings for control over Wi-Fi and Bluetooth";

    /// <summary>The one remark every wireless restore carries.</summary>
    public static string SecretsNote(string? ssid) =>
        "Wi-Fi passwords, the access key for wireless control and Bluetooth pairings are not part of a backup. "
        + "If this device no longer has them, set them up again in Settings > Connectivity"
        + (string.IsNullOrEmpty(ssid) ? "." : $" (the backup's Wi-Fi network was \"{ssid}\").");

    /// <summary>
    /// What to write and what to report. Only settings that differ from the
    /// target's are written. Over Wi-Fi or through a hub nothing is: the
    /// join switch and Wi-Fi control could drop the very connection the
    /// restore runs on, and the firmware takes the wireless inputs' settings
    /// over USB only; each one that differs is reported instead.
    ///
    /// A restore runs it in two parts (<paramref name="part"/>): the inputs
    /// (Bluetooth, AirPlay, VBAN) before any preset, so a preset whose input is
    /// one of them finds it on and is saved with it; the network settings last.
    /// The device keeps its current input switched on, so turning that one off
    /// waits for the last part, by when the presets have chosen the backup's
    /// input. A board without a radio is reported by the inputs part only.
    /// </summary>
    public static IReadOnlyList<DeviceBackupWirelessWrite> Build(
        DeviceBackupWireless backup, DeviceBackupWirelessTarget target, DeviceBackupLink link, List<string> skipped,
        DeviceBackupWirelessPart part = DeviceBackupWirelessPart.All)
    {
        var writes = new List<DeviceBackupWirelessWrite>();
        bool inputs = part != DeviceBackupWirelessPart.Network;
        bool network = part != DeviceBackupWirelessPart.Inputs;
        if (!target.RadioPresent)
        {
            if (inputs && backup.HasSettings) skipped.Add("Wireless settings (this device has no Wi-Fi or Bluetooth radio)");
            return writes;
        }

        string? notHere = link switch
        {
            DeviceBackupLink.Wifi => "not changed, because over Wi-Fi or Bluetooth that could cut off the connection; restore over USB to apply it",
            DeviceBackupLink.Hub => "wireless settings are not changed through a DSPi Link hub; restore over USB to apply it",
            _ => null,
        };
        string? usbOnly = link switch
        {
            DeviceBackupLink.Usb => null,
            DeviceBackupLink.Wifi => "the device accepts this over USB only; restore over USB to apply it",
            _ => notHere,
        };

        if (inputs) AddVbanName(backup.VbanStreamName, target, usbOnly, writes, skipped);
        AddSources(backup.SourcesToRestore, target.Sources, usbOnly, part, writes, skipped);

        if (!network) return writes;

        if (!target.WifiSupported)
        {
            if (backup.WifiEnabled == true || backup.Control is { Udp: true })
                skipped.Add("Wi-Fi settings (not supported by this firmware)");
            return writes;
        }

        if (backup.WifiEnabled is bool join && join != target.WifiEnabled)
        {
            if (notHere != null) skipped.Add($"{JoinSwitch(join)} ({notHere})");
            else writes.Add(new(DeviceBackupWirelessWriteKind.WifiEnabled, On: join));
        }

        if (backup.Control is { } control)
        {
            // What the device will hold: a queued write's switches when one is
            // waiting. Its queued port can't be read, so the stored one stands.
            byte current = target.Control?.BitsToHold ?? 0;
            byte bits = control.BitsOver(current);
            ushort port = control.Port is int p ? (ushort)Math.Clamp(p, 0, ushort.MaxValue) : target.Control?.StoredPort ?? 0;
            if (port is > 0 and < 1024) port = 0;
            bool differs = target.Control == null || bits != current || port != target.Control.StoredPort;
            if (differs && notHere != null)
            {
                skipped.Add($"{ControlSettings} ({notHere})");
            }
            else if (differs)
            {
                // Control without a token answers nobody, unless open mode needs none.
                if ((bits & WifiControlConfig.OpenBit) == 0 && target.Control is { TokenProvisioned: false })
                {
                    void LeaveOff(bool? wanted, byte bit, string title, string page)
                    {
                        if (wanted != true || (bits & bit) == 0) return;
                        bits = (byte)(bits & ~bit);
                        skipped.Add($"\"{title}\" (this device has no access key; turn the switch on in "
                                    + $"Settings > Connectivity > {page}, which creates one)");
                    }
                    LeaveOff(control.Udp, WifiControlConfig.UdpBit, Wireless.ControlTitle, "Wi-Fi");
                    LeaveOff(control.Ble, WifiControlConfig.BleBit, Wireless.BluetoothControlTitle, "Bluetooth");
                }
                if (target.Control == null || bits != current || port != target.Control.StoredPort)
                    writes.Add(new(DeviceBackupWirelessWriteKind.Control, ControlBits: bits, Port: port));
            }
        }

        return writes;
    }

    private static void AddVbanName(string? name, DeviceBackupWirelessTarget target, string? usbOnly,
        List<DeviceBackupWirelessWrite> writes, List<string> skipped)
    {
        if (name == null) return;
        name = VbanStreamName.Sanitize(name);
        if (target.Sources?.Built(WirelessSources.Vban) == null)
        {
            if (name.Length > 0) skipped.Add("VBAN stream name (this firmware has no VBAN input)");
        }
        else if (name != target.VbanName?.InEffect)
        {
            if (usbOnly != null) skipped.Add($"VBAN stream name ({usbOnly})");
            else writes.Add(new(DeviceBackupWirelessWriteKind.VbanName, Name: name));
        }
    }

    private static void AddSources(IReadOnlyList<DeviceBackupSourceBits> wanted, WirelessSources? sources, string? usbOnly,
        DeviceBackupWirelessPart part, List<DeviceBackupWirelessWrite> writes, List<string> skipped)
    {
        // The last part only finishes what the first had to leave, and that is
        // nothing where the link takes none of these.
        bool finishing = part == DeviceBackupWirelessPart.Network;
        if (finishing && usbOnly != null) return;
        var said = finishing ? new List<string>() : skipped;

        foreach (var (index, settings, mask) in wanted)
        {
            string name = WirelessSources.Name(index);
            bool on = (settings & WirelessSources.EnabledBit) != 0;
            if (sources == null)
            {
                if (on) said.Add($"{name} input settings (the device's own could not be read)");
                continue;
            }
            if (sources.Built(index) is not { } row)
            {
                if (on) said.Add($"{name} input (not included in this firmware)");
                continue;
            }

            byte asked = (byte)(settings & mask);
            if ((asked & WirelessSources.AutoSwitchBit & ~row.WritableBits) != 0)
                said.Add($"Switching to {name} automatically (not supported by this firmware)");
            if ((asked & ~WirelessSources.AutoSwitchBit & ~row.WritableBits) != 0)
                said.Add($"{name} input settings that this firmware does not know were left out");
            byte want = (byte)((asked | (row.InEffect & ~mask)) & row.WritableBits);
            if (want == row.InEffect) continue;
            if (usbOnly != null)
            {
                said.Add($"{name} input settings ({usbOnly})");
                continue;
            }

            bool turnsOff = row.Enabled && (want & WirelessSources.EnabledBit) == 0;
            bool inUse = (row.Live & (WirelessSourceLive.IsInput | WirelessSourceLive.SessionWaiting)) != 0;
            if (part == DeviceBackupWirelessPart.Inputs && turnsOff && inUse) continue;
            if (finishing && !turnsOff) continue;
            writes.Add(new(DeviceBackupWirelessWriteKind.Source, Source: index, Settings: want));
        }
    }
}

/// <summary>The control interface part of a restore. Pure.</summary>
public static class DeviceBackupControlInterfacePlan
{
    public enum Decision { None, Write, Skip }

    /// <summary>Whether to write one interface's config: only when it
    /// differs, the firmware has it, and the link can carry it. The firmware
    /// takes these SETs from its own USB port only (XPORT, SET_USB_ONLY), so
    /// a board reached through a DSPi Link hub is treated as over Wi-Fi.</summary>
    public static (Decision Decision, string? Reason) Decide(
        bool backedUp, bool differs, bool supported, bool canWrite, DeviceBackupLink link = DeviceBackupLink.Usb)
    {
        if (!backedUp || (supported && !differs)) return (Decision.None, null);
        if (!supported) return (Decision.Skip, "not supported by this firmware");
        if (link == DeviceBackupLink.Hub)
            return (Decision.Skip, "not changed through a DSPi Link hub; restore over USB to apply it");
        if (!canWrite || link == DeviceBackupLink.Wifi)
            return (Decision.Skip, "the device accepts this over USB only; restore over USB to apply it");
        return (Decision.Write, null);
    }

    /// <summary>A PIN_CONFIG_* result in words, for a refused write.</summary>
    public static string Refusal(byte status, bool uart) => status switch
    {
        0x01 => $"a pin is out of range or can't carry {(uart ? "a UART" : "I2C")}",
        0x02 => "a pin is already used by an output, a control or the other interface",
        0x05 => uart ? "the baud rate is out of range" : "the I2C address is out of range",
        0xFF => "the device did not answer",
        _ => $"error 0x{status:X2}",
    };
}
