using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Usb;

/// <summary>The Control Surfaces page (CS 0x0A).</summary>
public partial class DspDevice
{
    // Every record SET is deferred: the request is taken, the device's main loop
    // applies it, and the verdict lands in STATUS. The host polls GetCsStatus until
    // LastSlot names the op and LastStatus leaves Pending. One LastStatus/LastSlot
    // pair serves them all, so serialize them. LastSlot tags: the plain slot for a
    // binding or name, 0x50|page (0x50 for the display config), 0x60|macro,
    // 0x70|macro for its trigger, 0x80|sub for an IR command. The device stores
    // what it applied by itself.

    /// <summary>Read the caps header + type table. Null if the firmware has no
    /// Control Surfaces. Request generously so a larger type table still fits
    /// (the parse is length-tolerant).</summary>
    public CsCapsHeader? GetCsCaps()
    {
        var r = ControlTransferIn(VC.CS.CAPS, 0, 64);
        return r == null ? null : CsCapsHeader.FromBytes(r);
    }

    /// <summary>Read one noun's 12-byte descriptor.</summary>
    public CsNounDesc? GetCsNounDesc(int noun)
    {
        var r = ControlTransferIn(VC.CS.NOUN_DESC, (ushort)(noun & 0xFF), CsNounDesc.WireSize);
        return r == null ? null : CsNounDesc.FromBytes(r);
    }

    /// <summary>Every slot's aux on/off flag and 8.8 level (zeros on slots that
    /// hold no aux output). Null on transfer failure.</summary>
    public (bool[] On, ushort[] LevelQ8)? GetCsAuxStates()
    {
        var r = ControlTransferIn(VC.CS.AUX_ALL, 0, 3 * CsLimits.MaxBindings);
        if (r == null || r.Length < 3 * CsLimits.MaxBindings) return null;
        var on = new bool[CsLimits.MaxBindings];
        var level = new ushort[CsLimits.MaxBindings];
        for (int i = 0; i < CsLimits.MaxBindings; i++)
        {
            on[i] = r[i] != 0;
            level[i] = BitConverter.ToUInt16(r, CsLimits.MaxBindings + 2 * i);
        }
        return (on, level);
    }

    /// <summary>Switch an aux output on or off now. False if
    /// the slot holds no live aux output.</summary>
    public bool SetCsAuxState(int slot, bool on) =>
        ControlTransferOut(VC.CS.AUX_STATE, (ushort)(slot & 0xFF), new[] { (byte)(on ? 1 : 0) });

    /// <summary>Set a dimmable aux output's level now, 8.8 percent,
    /// clamped to 100 % by the device. AUX_PWM only.</summary>
    public bool SetCsAuxLevel(int slot, ushort levelQ8) =>
        ControlTransferOut(VC.CS.AUX_LEVEL, (ushort)(slot & 0xFF), BitConverter.GetBytes(levelQ8));

    /// <summary>Read the live 24-byte binding for a slot.</summary>
    public CsBinding? GetCsBinding(int slot)
    {
        var r = ControlTransferIn(VC.CS.BINDING, (ushort)(slot & 0xFF), CsBinding.WireSize);
        return r == null ? null : CsBinding.FromBytes(r);
    }

    /// <summary>Read the live status packet. Null on transfer failure.</summary>
    public CsStatusPacket? GetCsStatus()
    {
        var r = ControlTransferIn(VC.CS.STATUS, 0, CsStatusPacket.WireSize);
        return r == null ? null : CsStatusPacket.FromBytes(r);
    }

    /// <summary>Read a slot's live name, "" if unset. Null when the read failed.</summary>
    public string? GetCsName(int slot)
    {
        var r = ControlTransferIn(VC.CS.SLOT_NAME, (ushort)(slot & 0xFF), CsLimits.NameLen);
        if (r == null) return null;
        int len = System.Array.IndexOf(r, (byte)0);
        if (len < 0) len = r.Length;
        return System.Text.Encoding.UTF8.GetString(r, 0, len);
    }

    /// <summary>Read a live 16-byte IR command sub-slot.</summary>
    public IrCommand? GetCsIrCommand(int sub)
    {
        var r = ControlTransferIn(VC.CS.IR_CMD, (ushort)(sub & 0xFF), IrCommand.WireSize);
        return r == null ? null : IrCommand.FromBytes(r);
    }

    /// <summary>Poll GetCsStatus until the deferred op for <paramref name="expectedSlot"/>
    /// resolves (LastSlot matches and LastStatus != Pending), or a ~600 ms budget
    /// elapses. Returns the resolved CS status byte (or Pending if it never settled,
    /// TransferFailed on a status-read failure). Blocks: call off the UI thread.</summary>
    private byte PollCsDeferred(byte expectedSlot)
    {
        for (int i = 0; i < 30; i++)
        {
            var st = GetCsStatus();
            if (st == null) return CsStatus.TransferFailed;
            if (st.LastSlot == expectedSlot && st.LastStatus != CsStatus.Pending)
                return st.LastStatus;
            System.Threading.Thread.Sleep(20);
        }
        return CsStatus.Pending;
    }

    /// <summary>Send a record and wait for its verdict, trying again while the
    /// device is busy with the one before. A SET refused at the request never
    /// reaches STATUS, which would still show the last success under the same
    /// tag, so its reason comes from the request itself.</summary>
    private byte SetCsDeferred(VendorCommand request, int wValue, byte[] payload, int pollKey)
    {
        byte status = CsStatus.Busy;
        for (int attempt = 0; attempt < 4 && status == CsStatus.Busy; attempt++)
        {
            if (attempt > 0) System.Threading.Thread.Sleep(10);
            var sent = SetAndWait(request, (ushort)wValue, payload);
            switch (sent)
            {
                case LinkStatus.Ok: status = PollCsDeferred((byte)pollKey); break;
                case LinkStatus.VcBusy: status = CsStatus.Busy; break;
                case LinkStatus.VcBlocked: return CsStatus.WiredOnly;
                default:
                    DeviceRefusal.Post(new VendorRefusal(request, (ushort)wValue, sent));
                    return CsStatus.TransferFailed;
            }
        }
        return status;
    }

    /// <summary>Write a binding; an all-zero one clears the slot. Returns the CS
    /// status byte, as every setter here does.</summary>
    public byte SetCsBinding(int slot, CsBinding binding) =>
        SetCsDeferred(VC.CS.BINDING, slot & 0xFF, binding.ToBytes(), slot & 0xFF);

    /// <summary>Write a slot name, cut at a character to 31 UTF-8 bytes + NUL. Empty
    /// clears the name (a single NUL: an empty payload is rejected).</summary>
    public byte SetCsName(int slot, string name)
    {
        var payload = new byte[CsLimits.NameLen];
        CsWire.WriteName(name, payload, 0);
        int len = System.Array.IndexOf(payload, (byte)0);
        return SetCsDeferred(VC.CS.SLOT_NAME, slot & 0xFF, payload[..(len + 1)], slot & 0xFF);
    }

    /// <summary>Write an IR command sub-slot.</summary>
    public byte SetCsIrCommand(int sub, IrCommand cmd) =>
        SetCsDeferred(VC.CS.IR_CMD, sub & 0xFF, cmd.ToBytes(), CsLimits.LastSlotIrFlag | (sub & 0x7F));

    // ── Macros and what starts them ──────────────────────────────────────────

    /// <summary>Read one live 132-byte macro, steps included.</summary>
    public CsMacro? GetCsMacro(int idx)
    {
        var r = ControlTransferIn(VC.CS.MACRO, (ushort)(idx & 0xFF), CsMacro.WireSize);
        return r == null ? null : CsMacro.FromBytes(r);
    }

    /// <summary>Write a macro's name and step count. Write the steps first so a
    /// concurrent run never sees a count past the written steps.</summary>
    public byte SetCsMacroHeader(int idx, CsMacro macro) =>
        SetCsDeferred(VC.CS.MACRO_HEADER, idx & 0xFF, macro.HeaderToBytes(), CsLimits.LastSlotMacroFlag | (idx & 0x0F));

    /// <summary>Write one macro step (wValue = (step &lt;&lt; 8) | macro). An
    /// all-zero record clears it.</summary>
    public byte SetCsMacroStep(int idx, int step, CsMacroStep value) =>
        SetCsDeferred(VC.CS.MACRO_STEP, ((step & 0xFF) << 8) | (idx & 0xFF), value.ToBytes(),
                      CsLimits.LastSlotMacroFlag | (idx & 0x0F));

    /// <summary>Run a macro now. Immediate, not deferred: returns why the device
    /// would not, or Success.</summary>
    public byte CsMacroFire(int idx) => SetAndWait(VC.CS.MACRO_FIRE, (ushort)(idx & 0xFF)) switch
    {
        LinkStatus.Ok => CsStatus.Success,
        LinkStatus.VcBusy => CsStatus.Busy,
        LinkStatus.VcState => CsStatus.ConditionFalse,   // its conditions apply to runs by hand
        LinkStatus.VcBlocked => CsStatus.WiredOnly,
        LinkStatus.VcValue => CsStatus.InvalidMacro,
        _ => CsStatus.TransferFailed,
    };

    /// <summary>What starts a macro by itself (caps v28). Null when the read failed.</summary>
    public CsAutoTrigger? GetCsAutoTrigger(int idx)
    {
        var r = ControlTransferIn(VC.CS.AUTO_TRIGGER, (ushort)(idx & 0xFF), CsAutoTrigger.WireSize);
        return r == null ? null : CsAutoTrigger.FromBytes(r);
    }

    /// <summary>Write a macro's trigger; an all-zero one leaves it to be run by hand.</summary>
    public byte SetCsAutoTrigger(int idx, CsAutoTrigger trigger) =>
        SetCsDeferred(VC.CS.AUTO_TRIGGER, idx & 0xFF, trigger.ToBytes(), CsLimits.LastSlotAutoFlag | (idx & 0x0F));

    public CsAutoStatusPacket? GetCsAutoStatus()
    {
        var r = ControlTransferIn(VC.CS.AUTO_STATUS, 0, CsAutoStatusPacket.WireSize);
        return r == null ? null : CsAutoStatusPacket.FromBytes(r);
    }

    /// <summary>Whether macros may start by themselves. Null when the read failed.</summary>
    public bool? GetCsAutoArmed() =>
        ControlTransferIn(VC.CS.AUTO_ARM, 0, 1) is { Length: >= 1 } r ? r[0] != 0 : null;

    /// <summary>Move that switch. Immediate, and stored like every other setting.
    /// <paramref name="clearTrips"/> also lets the ones the device stopped for
    /// running too often start again.</summary>
    public bool SetCsAutoArmed(bool armed, bool clearTrips = false) =>
        SetAndWait(VC.CS.AUTO_ARM, 0, new[] { (byte)(armed ? clearTrips ? 2 : 1 : 0) }) == LinkStatus.Ok;

    /// <summary>Cancel the running macro. Remaining steps are
    /// dropped; anything already dispatched stands.</summary>
    public void CsMacroCancel() =>
        Set(VC.CS.MACRO_CANCEL);

    /// <summary>Read the macro status packet. Null when the read failed.</summary>
    public CsExtStatusPacket? GetCsExtStatus()
    {
        var r = ControlTransferIn(VC.CS.EXT_STATUS, 0, CsExtStatusPacket.WireSize);
        return r == null ? null : CsExtStatusPacket.FromBytes(r);
    }

    // ── I2C display ──────────────────────────────────────────────────────────

    /// <summary>Read the display config and the device's own page / model limits.
    /// Null when either read failed.</summary>
    public CsDisplayCfgRead? GetCsDisplayCfg()
    {
        if (ControlTransferIn(VC.CS.DISPLAY_CAPS, 0, 4) is not { Length: >= 2 } caps) return null;
        if (ControlTransferIn(VC.CS.DISPLAY_CONFIG, 0, CsDisplayCfg.WireSize) is not { } raw) return null;
        return CsDisplayCfg.FromBytes(raw) is { } cfg
            ? new CsDisplayCfgRead { MaxPages = caps[0], ModelCount = caps[1], Cfg = cfg } : null;
    }

    /// <summary>Read one live page record.</summary>
    public CsDisplayPage? GetCsDisplayPage(int index)
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_PAGE, (ushort)(index & 0xFF), CsDisplayPage.WireSize);
        return r == null ? null : CsDisplayPage.FromBytes(r);
    }

    /// <summary>Read the live 8-byte panel state: whether it came up, what
    /// it is showing, and the running I2C abort count.</summary>
    public CsDisplayStatus? GetCsDisplayStatus()
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_STATUS, 0, CsDisplayStatus.WireSize);
        return r == null ? null : CsDisplayStatus.FromBytes(r);
    }

    /// <summary>Write the display config, which reports under the bare 0x50 tag.</summary>
    public byte SetCsDisplayCfg(CsDisplayCfg cfg) =>
        SetCsDeferred(VC.CS.DISPLAY_CONFIG, 0, cfg.ToBytes(), CsLimits.LastSlotDisplayFlag);

    /// <summary>Write one display page; an all-zero record clears it.</summary>
    public byte SetCsDisplayPage(int index, CsDisplayPage page) =>
        SetCsDeferred(VC.CS.DISPLAY_PAGE, index & 0xFF, page.ToBytes(), CsLimits.LastSlotDisplayFlag | (index & 0x0F));

    /// <summary>Arm IR learn. Returns why the device would not, or Success.</summary>
    public byte CsIrLearnArm() => SetAndWait(VC.CS.IR_LEARN_ARM) switch
    {
        LinkStatus.Ok => CsStatus.Success,
        LinkStatus.VcState => CsStatus.NoIr,
        LinkStatus.VcBusy => CsStatus.Busy,
        LinkStatus.VcBlocked => CsStatus.WiredOnly,
        _ => CsStatus.TransferFailed,
    };

    /// <summary>Cancel IR learn.</summary>
    public void CsIrLearnCancel() =>
        Set(VC.CS.IR_LEARN_CANCEL);

    /// <summary>Read the IR-learn result. Null on transfer failure.</summary>
    public CsIrLearnResult? CsIrLearnRead()
    {
        var r = ControlTransferIn(VC.CS.IR_LEARN_STATUS, 0, CsIrLearnResult.WireSize);
        return r == null ? null : CsIrLearnResult.FromBytes(r);
    }
}
