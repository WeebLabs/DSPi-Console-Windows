using DSPiConsole.Core.Models;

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
// delays in seconds, a group's members as channel numbers. A restore encodes
// them again for whatever capability version the target firmware serves
// (DeviceBackupCsPlan), so a backup from newer firmware restores what an
// older board can hold and names the rest.

// ── Control Surfaces ────────────────────────────────────────────────────

/// <summary>
/// The Control Surfaces configuration: every binding slot (and its name), the
/// IR remote's commands, target groups, macros, and the display's settings
/// and pages. It is what the device was running when backed up, its live
/// config; when that had not been saved (<see cref="HadUnsavedChanges"/>) a
/// restore still writes and saves it, since no command reads the stored
/// config without discarding the unsaved one.
///
/// Each list is the whole table: a restore clears what the device has that
/// the list lacks. A null list means the source firmware had no such table,
/// and the device's is left alone. Aux outputs' live on/off states and
/// levels, the IR learn state and a running macro are not configuration and
/// are not kept; an aux output's boot state is part of its binding.
/// </summary>
public sealed class DeviceBackupControlSurfaces
{
    /// <summary>The source firmware's capability version. Informational.</summary>
    public int CapsVersion { get; set; }

    /// <summary>The device had unsaved Control Surfaces changes when backed
    /// up; the backup holds them, as they were then.</summary>
    public bool HadUnsavedChanges { get; set; }

    /// <summary>Every slot holding a control or a name. Null leaves the
    /// device's bindings and names alone.</summary>
    public List<DeviceBackupCsSlot>? Slots { get; set; }

    /// <summary>The IR remote's learned buttons. Null: the source had no IR.</summary>
    public List<DeviceBackupCsIrCommand>? IrCommands { get; set; }

    /// <summary>Target groups. Null: the source had none (before caps v9).</summary>
    public List<DeviceBackupCsGroup>? Groups { get; set; }

    /// <summary>Macros. Null: the source had none (before caps v9).</summary>
    public List<DeviceBackupCsMacro>? Macros { get; set; }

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
/// parameter, CsNoun), an action (CsAction), its flags and target, and its
/// value and step in <see cref="Unit"/>.</summary>
public abstract class DeviceBackupCsAction
{
    /// <summary>CsNoun; noun numbers are append-only, so they never change meaning.</summary>
    public int Noun { get; set; }

    /// <summary>CsAction.</summary>
    public int Action { get; set; }

    /// <summary>CsFlags bits.</summary>
    public int Flags { get; set; }

    /// <summary>Channel, aux slot or (with the group flag) group index.</summary>
    public int Target { get; set; }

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

    /// <summary>CsAuxExtras on an aux output (boot on, boot as last saved, linear).</summary>
    public int Extras { get; set; }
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

/// <summary>A target group (CsGroup).</summary>
public sealed class DeviceBackupCsGroup
{
    public int Slot { get; set; }

    /// <summary>CsTarget: input, output or DSP channels.</summary>
    public int Kind { get; set; }

    /// <summary>0-based channel numbers in the kind's space.</summary>
    public List<int>? Channels { get; set; }

    public string? Name { get; set; }
}

/// <summary>A macro: its name and the steps it runs, in order.</summary>
public sealed class DeviceBackupCsMacro
{
    public int Slot { get; set; }
    public string? Name { get; set; }
    public List<DeviceBackupCsMacroStep>? Steps { get; set; }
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
    public int Target { get; set; }

    /// <summary>Filter band for band nouns.</summary>
    public int Index { get; set; }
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
/// The radio settings a host can read back: the Wi-Fi join switch, country,
/// Wi-Fi control's switches and port, AirPlay and Bluetooth. The Wi-Fi
/// password, the control access token and Bluetooth pairings can't be read,
/// so they are not here; the stored network name is kept for information
/// only, since it is no use without its password. Each field is optional:
/// null leaves the device's alone. (AirPlay's latency is not kept: the
/// firmware holds it in RAM only, so it is not a saved setting.)
/// </summary>
public sealed class DeviceBackupWireless
{
    /// <summary>"Join this network".</summary>
    public bool? WifiEnabled { get; set; }

    /// <summary>Two-letter regulatory country; null when none was stored.</summary>
    public string? Country { get; set; }

    /// <summary>The stored network's name. Information only: never restored.</summary>
    public string? Ssid { get; set; }

    public DeviceBackupWifiControl? Control { get; set; }

    public bool? AirPlayEnabled { get; set; }

    public DeviceBackupBluetooth? Bluetooth { get; set; }

    /// <summary>Anything in here that is switched on or set, as opposed to
    /// a radio left at its defaults.</summary>
    public bool HasSettings =>
        WifiEnabled == true || !string.IsNullOrEmpty(Country) || !string.IsNullOrEmpty(Ssid)
        || Control is { Udp: true } or { Ble: true } or { OpenMode: true } || AirPlayEnabled == true
        || Bluetooth is { Sink: true } or { AutoSwitch: true };
}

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

/// <summary>The Bluetooth switches. A field a (hand-edited) file leaves out
/// keeps the device's value; a backup writes them all.</summary>
public sealed class DeviceBackupBluetooth
{
    public bool? Sink { get; set; }
    public bool? Discoverable { get; set; }
    public bool? Connectable { get; set; }
    public bool? AutoSwitch { get; set; }

    public bool IsComplete => Sink != null && Discoverable != null && Connectable != null && AutoSwitch != null;
}

// ── Restore decisions that need no device ───────────────────────────────

/// <summary>The Control Surfaces tables as read from a device: what a backup
/// captures, and what a restore compares against.</summary>
public sealed class CsDeviceTables
{
    public required CsCapsHeader Caps { get; init; }
    public required IReadOnlyList<CsNounDesc?> Nouns { get; init; }
    public required IReadOnlyList<CsBinding> Bindings { get; init; }
    public required IReadOnlyList<string> Names { get; init; }
    /// <summary>Null when the firmware has no IR commands.</summary>
    public IReadOnlyList<IrCommand>? IrCommands { get; init; }
    /// <summary>Null before caps v9.</summary>
    public IReadOnlyList<CsGroup>? Groups { get; init; }
    public IReadOnlyList<CsMacro>? Macros { get; init; }
    /// <summary>Null without display support.</summary>
    public CsDisplayCfg? DisplayCfg { get; init; }
    public IReadOnlyList<CsDisplayPage>? DisplayPages { get; init; }
    public bool Dirty { get; init; }
}

/// <summary>What the target firmware offers, read from its caps.</summary>
public sealed class CsTargetInfo
{
    public required CsCapsHeader Caps { get; init; }
    public required IReadOnlyList<CsNounDesc?> Nouns { get; init; }

    /// <summary>The display's own page limit (CS.DISPLAY_CAPS); 0 when unknown.</summary>
    public int DisplayMaxPages { get; init; }

    /// <summary>The display settings the device has now, which a setting the
    /// backup leaves out keeps; null when unknown (the defaults then).</summary>
    public CsDisplayCfg? CurrentDisplayCfg { get; init; }

    public int CapsVersion => Caps.CapsVersion;
    public int SlotCount => Math.Min((int)Caps.MaxBindings, CsLimits.MaxBindings);
    public bool IrSupported => Caps.MaxIrCommands > 0 && Caps.TypeCount > (int)CsType.Ir;
    public int IrCount => IrSupported ? Math.Min((int)Caps.MaxIrCommands, CsLimits.MaxIrCommands) : 0;
    public bool GroupsSupported => Caps.HasGroupsAndMacros;
    public int GroupCount => GroupsSupported ? Math.Min((int)Caps.MaxGroups, CsLimits.MaxGroups) : 0;
    public int MacroCount => GroupsSupported ? Math.Min((int)Caps.MaxMacros, CsLimits.MaxMacros) : 0;
    public int MacroStepCount => GroupsSupported ? Math.Min((int)Caps.MaxMacroSteps, CsLimits.MaxMacroSteps) : 0;
    public bool DisplaySupported => Caps.HasDisplay;
    public int PageCount => !DisplaySupported ? 0
        : DisplayMaxPages > 0 ? Math.Min(DisplayMaxPages, CsLimits.MaxDisplayPages) : CsLimits.MaxDisplayPages;

    /// <summary>An IR command may address a group (caps v10, with the display).</summary>
    public bool IrGroupsSupported => DisplaySupported && GroupsSupported;

    public bool HasType(int type) => type > 0 && type < Caps.TypeCount && type < Caps.Types.Length;

    /// <summary>A type's descriptor; all zero (no actions) past the table.</summary>
    public CsTypeDesc TypeDesc(CsType type) => (int)type < Caps.Types.Length ? Caps.Types[(int)type] : default;

    public CsNounDesc? Noun(int noun) => noun >= 0 && noun < Nouns.Count ? Nouns[noun] : null;

    /// <summary>Channels a group of this kind may hold: the widest target
    /// count any noun of that space advertises, as the firmware bounds it
    /// (MainViewModel.CsChannelCount).</summary>
    public int ChannelCount(CsTarget kind)
    {
        int max = 0;
        foreach (var nd in Nouns)
        {
            if (nd == null || !nd.IsAvailable) continue;
            var k = nd.TargetKind == CsTarget.DspBand ? CsTarget.DspCh : nd.TargetKind;
            if (k == kind && nd.TargetCount > max) max = nd.TargetCount;
        }
        return max;
    }

    public static CsTargetInfo From(CsDeviceTables t, int displayMaxPages = 0) =>
        new()
        {
            Caps = t.Caps, Nouns = t.Nouns, CurrentDisplayCfg = t.DisplayCfg,
            DisplayMaxPages = displayMaxPages > 0 ? displayMaxPages : t.DisplayPages?.Count ?? 0,
        };
}

/// <summary>
/// What a Control Surfaces restore writes, every table sized for the target
/// and encoded for its caps version. A null table is left alone. Built by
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
    public CsGroup[]? Groups { get; init; }
    public CsMacro[]? Macros { get; init; }
    public CsDisplayCfg? DisplayCfg { get; init; }
    public CsDisplayPage[]? DisplayPages { get; init; }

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
            HadUnsavedChanges = t.Dirty,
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
                Control = b.IsConfigured ? CaptureControl(b, t.Nouns) : null,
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
                FillAction(cmd, c.Noun, c.Action, c.Flags, c.Target, c.Index, c.Value, c.Step, NounUnit(c.Noun, t.Nouns));
                cs.IrCommands.Add(cmd);
            }
        }

        if (t.Groups is { } groups)
        {
            cs.Groups = new List<DeviceBackupCsGroup>();
            for (int g = 0; g < groups.Count; g++)
            {
                var grp = groups[g];
                if (!grp.IsConfigured) continue;
                cs.Groups.Add(new DeviceBackupCsGroup
                {
                    Slot = g,
                    Kind = (int)grp.Kind,
                    Channels = Enumerable.Range(0, 32).Where(ch => (grp.MemberMask & (1u << ch)) != 0).ToList(),
                    Name = grp.Name.Length > 0 ? grp.Name : null,
                });
            }
        }

        if (t.Macros is { } macros)
        {
            cs.Macros = new List<DeviceBackupCsMacro>();
            for (int m = 0; m < macros.Count; m++)
            {
                var mac = macros[m];
                if (!mac.IsConfigured) continue;
                var steps = new List<DeviceBackupCsMacroStep>();
                for (int s = 0; s < mac.StepCount && s < mac.Steps.Length; s++)
                {
                    var st = mac.Steps[s];
                    var step = new DeviceBackupCsMacroStep { DelaySeconds = st.PreDelay * CsLimits.MacroDelayUnitSeconds };
                    FillAction(step, st.Noun, st.Action, st.Flags, st.Target, st.Index, st.Value, st.Step, NounUnit(st.Noun, t.Nouns));
                    steps.Add(step);
                }
                cs.Macros.Add(new DeviceBackupCsMacro { Slot = m, Name = mac.Name.Length > 0 ? mac.Name : null, Steps = steps });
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
                        Slot = p, Noun = pg.Noun, Target = pg.Target, Index = pg.Index,
                        Grouped = pg.IsGrouped, Large = pg.IsLarge, Bar = pg.HasBar,
                    });
                }
            }
        }
        return cs;
    }

    private static DeviceBackupCsControl CaptureControl(CsBinding b, IReadOnlyList<CsNounDesc?> nouns)
    {
        var unit = BindingUnit(b.Type, b.Noun, nouns);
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
        FillAction(c, b.Noun, b.Action, b.Flags, b.Target, b.Index, b.Value, b.Step, unit);
        return c;
    }

    private static void FillAction(DeviceBackupCsAction a, byte noun, byte action, CsFlags flags, byte target, byte index,
        short value, short step, CsUnit unit)
    {
        a.Noun = noun;
        a.Action = action;
        a.Flags = (int)flags;
        a.Target = target;
        a.Index = index;
        a.Unit = (int)unit;
        a.Value = CsWire.DecodeValue(value, unit);
        a.Step = step == 0 ? null : CsWire.DecodeStep(step, unit);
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
    /// limits, fields its caps version doesn't have, and anything that names
    /// a group or aux output that is not restored.
    /// </summary>
    public static CsRestorePlan Build(DeviceBackupControlSurfaces backup, CsTargetInfo target)
    {
        var skipped = new List<string>();

        // Groups first: bindings, remote buttons, steps and pages check against them.
        CsGroup[]? groups = null;
        if (backup.Groups != null)
        {
            if (!target.GroupsSupported)
            {
                if (backup.Groups.Any(g => g != null))
                    skipped.Add(Prefix + "target groups (not supported by this firmware)");
            }
            else
            {
                groups = Enumerable.Range(0, target.GroupCount).Select(_ => CsGroup.Cleared()).ToArray();
                foreach (var g in Last(backup.Groups, g => g.Slot))
                {
                    string subject = GroupSubject(g.Slot, g.Name);
                    if (g.Slot < 0 || g.Slot >= groups.Length)
                    {
                        skipped.Add(Line(subject, $"this firmware holds {groups.Length} groups"));
                        continue;
                    }
                    if (g.Kind is not ((int)CsTarget.InputCh or (int)CsTarget.OutputCh or (int)CsTarget.DspCh))
                    {
                        skipped.Add(Line(subject, "its kind of channel is not known to this firmware"));
                        continue;
                    }
                    int count = Math.Min(target.ChannelCount((CsTarget)g.Kind), 32);
                    var channels = (g.Channels ?? new List<int>()).Where(c => c >= 0 && c < 32).Distinct().ToList();
                    var missing = channels.Where(c => c >= count).ToList();
                    uint mask = 0;
                    foreach (int c in channels.Where(c => c < count)) mask |= 1u << c;
                    if (mask == 0)
                    {
                        skipped.Add(Line(subject, "none of its channels are on this device"));
                        continue;
                    }
                    if (missing.Count > 0)
                        skipped.Add(Line(subject, $"channels {string.Join(", ", missing.Select(c => c + 1))} are not on this device and were left out"));
                    groups[g.Slot] = new CsGroup { Kind = (CsTarget)g.Kind, MemberMask = mask, Name = g.Name ?? "" };
                }
            }
        }
        bool GroupOk(int idx) => groups != null && idx >= 0 && idx < groups.Length && groups[idx].IsConfigured;

        // Slots: containers first, since the aux nouns check what their target slot holds.
        CsBinding[]? bindings = null;
        string[]? names = null;
        var labels = new string[target.SlotCount];
        for (int s = 0; s < labels.Length; s++) labels[s] = $"control {s + 1}";
        if (backup.Slots != null)
        {
            bindings = Enumerable.Range(0, target.SlotCount).Select(_ => CsBinding.Cleared()).ToArray();
            names = Enumerable.Repeat("", target.SlotCount).ToArray();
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
                if (EncodeControl(c, target, GroupOk, bindings, out var reason) is { } b)
                {
                    bindings[s.Slot] = b.Binding;
                    foreach (var d in b.Dropped) skipped.Add(Line(labels[s.Slot], d));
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
                    if (EncodeIr(c, target, GroupOk, bindings, out var reason) is { } cmd) ir[c.Slot] = cmd;
                    else skipped.Add(Line(subject, reason!));
                }
            }
        }

        CsMacro[]? macros = null;
        if (backup.Macros != null)
        {
            if (!target.GroupsSupported)
            {
                if (backup.Macros.Any(m => m != null))
                    skipped.Add(Prefix + "macros (not supported by this firmware)");
            }
            else
            {
                macros = Enumerable.Range(0, target.MacroCount).Select(_ => new CsMacro()).ToArray();
                foreach (var m in Last(backup.Macros, m => m.Slot))
                {
                    string subject = MacroSubject(m.Slot, m.Name);
                    if (m.Slot < 0 || m.Slot >= macros.Length)
                    {
                        skipped.Add(Line(subject, $"this firmware holds {macros.Length} macros"));
                        continue;
                    }
                    var macro = new CsMacro { Name = m.Name ?? "" };
                    var steps = (m.Steps ?? new List<DeviceBackupCsMacroStep>()).ToList();
                    int kept = 0;
                    for (int i = 0; i < steps.Count; i++)
                    {
                        string stepSubject = $"{subject} step {i + 1}";
                        if (steps[i] is not { } step) continue;
                        if (kept >= target.MacroStepCount)
                        {
                            skipped.Add(Line(stepSubject, $"this firmware runs {target.MacroStepCount} steps a macro"));
                            continue;
                        }
                        if (EncodeStep(step, target, GroupOk, bindings, out var reason) is { } st) macro.Steps[kept++] = st;
                        else skipped.Add(Line(stepSubject, reason!));
                    }
                    macro.StepCount = (byte)kept;
                    macros[m.Slot] = macro;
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
                displayCfg = EncodeDisplayCfg(display, target, skipped);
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
                        if (EncodePage(p, target, GroupOk, skipped, subject, out var reason) is { } page) pages[p.Slot] = page;
                        else skipped.Add(Line(subject, reason!));
                    }
                    if (displayCfg.HomePage >= pages.Length) displayCfg.HomePage = 0;
                }
            }
        }

        var plan = new CsRestorePlan
        {
            Bindings = bindings, Names = names, IrCommands = ir, Groups = groups, Macros = macros,
            DisplayCfg = displayCfg, DisplayPages = pages, SlotLabels = labels,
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
            .OrderBy(s => planned[s].IsAux ? 0 : IsContainer((int)planned[s].Type) ? 1 : 2)
            .ThenBy(s => s)
            .ToList();

    /// <summary>"group 2 \"Mains\"", as the report names a group.</summary>
    public static string GroupLabel(int slot, CsGroup group) =>
        group.IsConfigured && group.Name.Length > 0 ? $"group {slot + 1} \"{group.Name}\"" : $"group {slot + 1}";

    /// <summary>"macro 3 \"Night\"", as the report names a macro.</summary>
    public static string MacroLabel(int slot, CsMacro macro) =>
        macro.Name.Length > 0 ? $"macro {slot + 1} \"{macro.Name}\"" : $"macro {slot + 1}";

    /// <summary>
    /// What a re-read after the writes shows differently from the plan, by
    /// the names the report uses for each entry. The writes are confirmed one
    /// by one, but a refused or half-taken one, or a group write that turned
    /// a control off again, would otherwise only show after the save. An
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
        if (plan.Groups is { } groups && after.Groups is { } groupsRead)
            for (int g = 0; g < groups.Length && g < groupsRead.Count; g++)
                if (!Same(groups[g], groupsRead[g], x => x.IsConfigured, (a, b) => a.WireEquals(b)))
                    differ.Add(GroupLabel(g, groups[g]));
        if (plan.Macros is { } macros && after.Macros is { } macrosRead)
            for (int m = 0; m < macros.Length && m < macrosRead.Count; m++)
                if (!Same(macros[m], macrosRead[m], x => x.IsConfigured, (a, b) => a.WireEquals(b)))
                    differ.Add(MacroLabel(m, macros[m]));
        if (plan.DisplayPages is { } pages && after.DisplayPages is { } pagesRead)
            for (int p = 0; p < pages.Length && p < pagesRead.Count; p++)
                if (!Same(pages[p], pagesRead[p], x => x.IsActive, (a, b) => a.WireEquals(b)))
                    differ.Add($"display page {p + 1}");
        if (plan.DisplayCfg is { } cfg && after.DisplayCfg is { } cfgRead
            && !cfg.ForCapsVersion(after.Caps.CapsVersion).WireEquals(cfgRead))
            differ.Add("display settings");
        return differ;
    }

    private static string Label(CsRestorePlan plan, int slot) =>
        slot < plan.SlotLabels.Length ? plan.SlotLabels[slot] : $"control {slot + 1}";

    /// <summary>True when the plan leaves a table this firmware has alone (the
    /// backup came from firmware without it), so unsaved changes the device
    /// already had there would survive the restore and go out with its save.</summary>
    public static bool LeavesTablesAlone(CsRestorePlan plan, CsTargetInfo target) =>
        plan.Bindings == null || plan.Names == null
        || (target.IrSupported && plan.IrCommands == null)
        || (target.GroupsSupported && (plan.Groups == null || plan.Macros == null))
        || (target.DisplaySupported && (plan.DisplayCfg == null || plan.DisplayPages == null));

    /// <summary>Slots whose current binding must go before anything is
    /// written: everything that will hold something else, so its pins are
    /// free for whichever slot (or control interface) takes them next.</summary>
    public static IReadOnlyList<int> SlotsToClear(IReadOnlyList<CsBinding> current, IReadOnlyList<CsBinding> planned)
    {
        var list = new List<int>();
        for (int s = 0; s < current.Count && s < planned.Count; s++)
            if (current[s].IsConfigured && !current[s].WireEquals(planned[s])) list.Add(s);
        return list;
    }

    private sealed record Encoded(CsBinding Binding, List<string> Dropped);

    private static Encoded? EncodeControl(DeviceBackupCsControl c, CsTargetInfo t, Func<int, bool> groupOk,
        CsBinding[] planned, out string? reason)
    {
        reason = null;
        var dropped = new List<string>();
        if (!t.HasType(c.Type))
        {
            reason = $"{TypeName(c.Type)} controls are not supported by this firmware";
            return null;
        }
        if (c.Pin is < 0 or > 255 || c.Pin2 is < 0 or > 255 || c.Event is < 0 or > 255 || c.Flags is < 0 or > 255
            || c.Target is < 0 or > 255 || c.Index is < 0 or > 255 || c.Noun is < 0 or > 255 || c.Action is < 0 or > 255)
        {
            reason = "the backup's record for it is not valid";
            return null;
        }

        var unit = BindingUnit((CsType)c.Type, c.Noun, t.Nouns);
        if (!IsContainer(c.Type))
        {
            if (CheckAction(c, t, t.TypeDesc((CsType)c.Type), groupOk, planned) is { } why)
            {
                reason = why;
                return null;
            }
        }
        if (!ConvertAction(c, unit, out var value, out var step, out reason, dropped)) return null;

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

        var b = new CsBinding
        {
            Type = (CsType)c.Type,
            Noun = (byte)c.Noun,
            Action = (byte)c.Action,
            Flags = (CsFlags)c.Flags,
            Gpio0 = (byte)c.Pin,
            Gpio1 = c.Pin2 is int p2 ? (byte)p2 : CsLimits.GpioUnused,
            Event = (byte)c.Event,
            Target = (byte)c.Target,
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
        if ((b.OnDelay != 0 || b.OffDelay != 0) && t.CapsVersion < 8)
        {
            b.OnDelay = b.OffDelay = 0;
            dropped.Add("its on and off delays are not supported by this firmware and were left out");
        }
        if (b.BaseBright != 0 && t.CapsVersion < 12)
        {
            b.BaseBright = 0;
            dropped.Add("its brightness limit is not supported by this firmware and was left out");
        }
        return new Encoded(b, dropped);
    }

    private static IrCommand? EncodeIr(DeviceBackupCsIrCommand c, CsTargetInfo t, Func<int, bool> groupOk,
        CsBinding[]? planned, out string? reason)
    {
        if (c.Protocol is <= 0 or > 255 || c.Code == 0)
        {
            reason = "it holds no learned code";
            return null;
        }
        if (c.Noun is < 0 or > 255 || c.Action is < 0 or > 255 || c.Flags is < 0 or > 255
            || c.Target is < 0 or > 255 || c.Index is < 0 or > 255)
        {
            reason = "the backup's record for it is not valid";
            return null;
        }
        if ((c.Flags & (int)CsFlags.Group) != 0 && !t.IrGroupsSupported)
        {
            reason = "remote buttons can't address a group on this firmware";
            return null;
        }
        if (CheckAction(c, t, t.TypeDesc(CsType.Ir), groupOk, planned) is { } why)
        {
            reason = why;
            return null;
        }
        var unit = NounUnit(c.Noun, t.Nouns);
        var dropped = new List<string>();
        if (!ConvertAction(c, unit, out var value, out var step, out reason, dropped)) return null;
        return new IrCommand
        {
            Noun = (byte)c.Noun, Action = (byte)c.Action, Flags = (CsFlags)c.Flags, Target = (byte)c.Target,
            Index = (byte)c.Index, Proto = (CsIrProto)c.Protocol, Value = value, Step = step, Code = c.Code,
        };
    }

    private static CsMacroStep? EncodeStep(DeviceBackupCsMacroStep s, CsTargetInfo t, Func<int, bool> groupOk,
        CsBinding[]? planned, out string? reason)
    {
        if (s.Noun is < 0 or > 255 || s.Action is < 0 or > 255 || s.Flags is < 0 or > 255
            || s.Target is < 0 or > 255 || s.Index is < 0 or > 255)
        {
            reason = "the backup's record for it is not valid";
            return null;
        }
        // A step is button-shaped: the button's action set, and a noun that takes it.
        if (CheckAction(s, t, t.TypeDesc(CsType.Button), groupOk, planned) is { } why)
        {
            reason = why;
            return null;
        }
        var unit = NounUnit(s.Noun, t.Nouns);
        var dropped = new List<string>();
        if (!ConvertAction(s, unit, out var value, out var step, out reason, dropped)) return null;
        var st = new CsMacroStep
        {
            Noun = (byte)s.Noun, Action = (byte)s.Action, Flags = (CsFlags)s.Flags, Target = (byte)s.Target,
            Index = (byte)s.Index, Value = value, Step = step,
        };
        st.PreDelaySeconds = Math.Max(0, s.DelaySeconds);
        return st;
    }

    /// <summary>Whether the target can run this action: its noun, action,
    /// enum value, channel, group and aux slot. Null when it can, else why not.</summary>
    private static string? CheckAction(DeviceBackupCsAction a, CsTargetInfo t, CsTypeDesc typeDesc,
        Func<int, bool> groupOk, CsBinding[]? planned)
    {
        string noun = CsNounInfo.Name(a.Noun);
        if (t.Noun(a.Noun) is not { IsBindable: true } nd)
            return $"{noun} is not available on this firmware";
        if (a.Action > 15 || !typeDesc.SupportsAction((CsAction)a.Action) || !nd.SupportsAction((CsAction)a.Action))
            return $"{ActionName(a.Action)} {noun} is not supported by this firmware";
        if ((a.Flags & (int)CsFlags.Group) != 0)
        {
            if (!t.GroupsSupported) return "target groups are not supported by this firmware";
            if (!groupOk(a.Target)) return $"its target group {a.Target + 1} is not restored on this device";
        }
        else if (nd.TargetKind == CsTarget.Aux)
        {
            bool level = a.Noun == (int)CsNoun.AuxLevel;
            bool ok = planned != null && a.Target < planned.Length
                      && (level ? planned[a.Target].Type == CsType.AuxPwm : planned[a.Target].IsAux);
            if (!ok) return $"the aux output it switches (slot {a.Target + 1}) is not restored on this device";
        }
        else if (nd.IsTargeted && a.Target >= nd.TargetCount)
            return $"{noun} on channel {a.Target + 1} is not on this device";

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
        out string? reason, List<string> dropped)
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
                dropped.Add("its step size uses another scale on this firmware and was reset to the default");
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
    private static CsDisplayCfg EncodeDisplayCfg(DeviceBackupCsDisplay d, CsTargetInfo t, List<string> skipped)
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
        if (t.CapsVersion >= 11)
        {
            if (d.LabelAlign is int la) cfg.LabelAlign = la is >= 0 and <= 2 ? (CsDisplayAlign)la : CsDisplayAlign.Left;
            if (d.ValueAlign is int va) cfg.ValueAlign = va is >= 0 and <= 2 ? (CsDisplayAlign)va : CsDisplayAlign.Left;
        }
        else if (d.LabelAlign is not (null or 0) || d.ValueAlign is not (null or 0))
        {
            skipped.Add(Line("display settings", "line alignment is not supported by this firmware and was left out"));
        }
        if (d.ScrollStepMs is int scrollMs)
        {
            int step = (int)Math.Round(scrollMs / 10.0);
            if (t.CapsVersion < 24)
            {
                if (scrollMs != 0)
                    skipped.Add(Line("display settings", "the text scroll speed is not supported by this firmware and was left out"));
            }
            else
                cfg.ScrollStep = (byte)(step is >= 10 and <= 250 ? step : 0);
        }
        return cfg;
    }

    private static CsDisplayPage? EncodePage(DeviceBackupCsDisplayPage p, CsTargetInfo t, Func<int, bool> groupOk,
        List<string> skipped, string subject, out string? reason)
    {
        reason = null;
        string noun = CsNounInfo.Name(p.Noun);
        if (p.Noun is < 0 or > 255 || p.Target is < 0 or > 255 || p.Index is < 0 or > 255)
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
        if (t.CapsVersion >= 24 && nd.Actions == TriggerOnly)
        {
            reason = $"{noun} can't be shown as a page on this firmware";
            return null;
        }
        if (p.Grouped)
        {
            if (!t.GroupsSupported) { reason = "target groups are not supported by this firmware"; return null; }
            if (!groupOk(p.Target)) { reason = $"its target group {p.Target + 1} is not restored on this device"; return null; }
        }
        else if (nd.IsTargeted && nd.TargetKind != CsTarget.Aux && p.Target >= nd.TargetCount)
        {
            reason = $"{noun} on channel {p.Target + 1} is not on this device";
            return null;
        }
        var page = new CsDisplayPage { Noun = (byte)p.Noun, Target = (byte)p.Target, Index = (byte)p.Index };
        page.SetFlag(CsDisplayPageFlags.Active, true);
        page.SetFlag(CsDisplayPageFlags.Group, p.Grouped);
        page.SetFlag(CsDisplayPageFlags.Large, p.Large);
        if (p.Bar)
        {
            if (CsNounInfo.BarAllowed(p.Noun, t.Nouns, t.CapsVersion >= 13))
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

    private static string GroupSubject(int slot, string? name) =>
        string.IsNullOrWhiteSpace(name) ? $"group {slot + 1}" : $"group {slot + 1} \"{name!.Trim()}\"";

    private static string MacroSubject(int slot, string? name) =>
        string.IsNullOrWhiteSpace(name) ? $"macro {slot + 1}" : $"macro {slot + 1} \"{name!.Trim()}\"";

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

/// <summary>
/// One radio setting a restore will write, in the order they go: country
/// last, since it restarts the radio.
/// </summary>
public enum DeviceBackupWirelessWriteKind { Bluetooth, AirPlay, WifiEnabled, Control, Country }

public sealed record DeviceBackupWirelessWrite(
    DeviceBackupWirelessWriteKind Kind,
    bool On = false,
    string? Country = null,
    byte ControlBits = 0,
    ushort Port = 0,
    BluetoothConfig? Bluetooth = null);

/// <summary>The target's radio, as read when a restore starts.</summary>
public sealed record DeviceBackupWirelessTarget
{
    /// <summary>The build has the radio page and a radio is fitted.</summary>
    public bool RadioPresent { get; init; }

    /// <summary>The firmware has the Wi-Fi settings (join switch, country,
    /// control); a Bluetooth-only radio build would not.</summary>
    public bool WifiSupported { get; init; }
    public bool? WifiEnabled { get; init; }
    public string? Country { get; init; }
    public WifiControlConfig? Control { get; init; }
    public bool AirPlaySupported { get; init; }
    public bool? AirPlayEnabled { get; init; }
    public bool BluetoothSupported { get; init; }
    public BluetoothConfig? Bluetooth { get; init; }

    /// <summary>The firmware knows Bluetooth auto switch.</summary>
    public bool AutoSwitchSupported { get; init; }
}

/// <summary>The radio part of a restore. Pure.</summary>
public static class DeviceBackupWirelessPlan
{
    /// <summary>The one remark every wireless restore carries.</summary>
    public static string SecretsNote(string? ssid) =>
        "Wi-Fi passwords, the Wi-Fi control access token and Bluetooth pairings are not part of a backup. "
        + "If this device no longer has them, set them up again in Settings > Connectivity"
        + (string.IsNullOrEmpty(ssid) ? "." : $" (the backup's Wi-Fi network was \"{ssid}\").");

    /// <summary>
    /// What to write and what to report. Only settings that differ from the
    /// target's are written. Over Wi-Fi or through a hub nothing is: the
    /// join switch, the country (which restarts the radio) and Wi-Fi control
    /// could drop the very connection the restore runs on, and the firmware
    /// takes Bluetooth and AirPlay changes over USB only; each one that
    /// differs is reported instead.
    ///
    /// A restore runs it in two parts (<paramref name="part"/>): the inputs
    /// (Bluetooth, AirPlay) before any preset, so a preset whose input is
    /// Bluetooth finds it on and is saved with it; the network settings last,
    /// since the country restarts the radio. A board without a radio is
    /// reported by the inputs part only.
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
            DeviceBackupLink.Wifi => "not changed over a Wi-Fi connection, which it could cut off; restore over USB to apply it",
            DeviceBackupLink.Hub => "radio settings are not changed through a DSPi Link hub; restore over USB to apply it",
            _ => null,
        };
        string? usbOnly = link switch
        {
            DeviceBackupLink.Usb => null,
            DeviceBackupLink.Wifi => "the device takes it over USB only; restore over USB to apply it",
            _ => notHere,
        };

        if (inputs && backup.Bluetooth is { } bt)
        {
            if (!target.BluetoothSupported)
            {
                if (bt.Sink == true || bt.AutoSwitch == true) skipped.Add("Bluetooth settings (not supported by this firmware)");
            }
            else if (!bt.IsComplete && target.Bluetooth == null)
            {
                skipped.Add("Bluetooth settings (the backup does not hold all of them, and the device's own could not be read)");
            }
            else
            {
                var current = target.Bluetooth ?? new BluetoothConfig();
                bool autoSwitch = bt.AutoSwitch ?? current.AutoSwitch;
                if (autoSwitch && !target.AutoSwitchSupported)
                {
                    autoSwitch = false;
                    skipped.Add("Bluetooth auto switch (not supported by this firmware)");
                }
                var want = new BluetoothConfig
                {
                    Sink = bt.Sink ?? current.Sink,
                    Discoverable = bt.Discoverable ?? current.Discoverable,
                    Connectable = bt.Connectable ?? current.Connectable,
                    AutoSwitch = autoSwitch,
                    // Bits this app doesn't know stay as the device has them.
                    OtherBits = current.OtherBits,
                };
                if (want != target.Bluetooth)
                {
                    if (usbOnly != null) skipped.Add($"Bluetooth settings ({usbOnly})");
                    else writes.Add(new(DeviceBackupWirelessWriteKind.Bluetooth, Bluetooth: want));
                }
            }
        }

        if (inputs && backup.AirPlayEnabled is bool airplay)
        {
            if (!target.AirPlaySupported)
            {
                if (airplay) skipped.Add("AirPlay (not supported by this firmware)");
            }
            else if (airplay != target.AirPlayEnabled)
            {
                if (usbOnly != null) skipped.Add($"AirPlay {(airplay ? "on" : "off")} ({usbOnly})");
                else writes.Add(new(DeviceBackupWirelessWriteKind.AirPlay, On: airplay));
            }
        }

        if (!network) return writes.OrderBy(w => w.Kind).ToList();

        if (!target.WifiSupported)
        {
            if (backup.WifiEnabled == true || backup.Control is { Udp: true } || ValidCountry(backup.Country) != null)
                skipped.Add("Wi-Fi settings (not supported by this firmware)");
            return writes.OrderBy(w => w.Kind).ToList();
        }

        if (backup.WifiEnabled is bool join && join != target.WifiEnabled)
        {
            if (notHere != null) skipped.Add($"Wi-Fi \"Join This Network\" {(join ? "on" : "off")} ({notHere})");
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
                skipped.Add($"Wi-Fi control settings ({notHere})");
            }
            else if (differs)
            {
                // Control without a token answers nobody, unless open mode needs none.
                bool udp = (bits & WifiControlConfig.UdpBit) != 0, open = (bits & WifiControlConfig.OpenBit) != 0;
                if (control.Udp == true && udp && !open && target.Control is { TokenProvisioned: false })
                {
                    bits = (byte)(bits & ~WifiControlConfig.UdpBit);
                    skipped.Add("Wi-Fi control on (this device has no access token; turn Wi-Fi control on in "
                                + "Settings > Connectivity > Wi-Fi, which sets one)");
                }
                if (target.Control == null || bits != current || port != target.Control.StoredPort)
                    writes.Add(new(DeviceBackupWirelessWriteKind.Control, ControlBits: bits, Port: port));
            }
        }

        if (ValidCountry(backup.Country) is { } country && country != target.Country)
        {
            if (notHere != null) skipped.Add($"Wi-Fi country {country} ({notHere})");
            else writes.Add(new(DeviceBackupWirelessWriteKind.Country, Country: country));
        }

        return writes.OrderBy(w => w.Kind).ToList();
    }

    /// <summary>Two letters A to Z, upper-cased, or null.</summary>
    public static string? ValidCountry(string? code)
    {
        if (code == null) return null;
        code = code.Trim().ToUpperInvariant();
        return code.Length == 2 && code.All(char.IsAsciiLetterUpper) ? code : null;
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
            return (Decision.Skip, "the device takes it over USB only; restore over USB to apply it");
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
