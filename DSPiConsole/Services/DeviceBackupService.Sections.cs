using System.Diagnostics;
using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.ViewModels;

namespace DSPiConsole.Services;

/// <summary>
/// The device backup's Control Surfaces, control interfaces and wireless
/// sections (their document classes, and every decision that needs no device,
/// are in Models/DeviceBackupSections.cs). Both run holding the device lock:
/// capture once before any preset is loaded, restore last.
///
/// Capture only reads. Control Surfaces are read as the device is running
/// them, which is the saved config unless the user has unsaved changes: no
/// command reads the stored config without a revert that would throw those
/// away, so the backup keeps the unsaved ones and says so
/// (<see cref="DeviceBackupControlSurfaces.HadUnsavedChanges"/>), and a
/// restore writes and saves them.
///
/// Restore order: Bluetooth and AirPlay before any preset (a preset's input
/// may be one of them). Then, last, Control Surfaces slots that will change
/// are cleared, so their pins are free; then the control interfaces, which
/// may take those pins or give up ones a control needs; then the rest of
/// Control Surfaces, a strict read-back, and one CS.SAVE; then the rest of
/// the radio. The hardware IO was restored before any of this, so a pin an
/// output now holds is refused and reported.
/// </summary>
public static partial class DeviceBackupService
{
    // ── Capture ─────────────────────────────────────────────────────────

    private static async partial Task CaptureSectionsAsync(
        MainViewModel vm, DeviceBackupDocument doc, Func<Task> keepLock, CancellationToken ct)
    {
        var device = vm.Device;
        doc.ControlSurfaces = await Task.Run(() => ReadCsTables(device) is { } t ? DeviceBackupCsPlan.Capture(t) : null, ct);
        ct.ThrowIfCancellationRequested();
        await keepLock();
        doc.ControlInterfaces = await Task.Run(() => CaptureControlInterfaces(device), ct);
        ct.ThrowIfCancellationRequested();
        doc.Wireless = await Task.Run(() => CaptureWireless(device), ct);
        await keepLock();
    }

    /// <summary>
    /// Every Control Surfaces table, read straight from the device rather
    /// than from the view model, which may not have read them or may hold an
    /// editor's state. Null when the firmware has no Control Surfaces. A table
    /// the firmware has but that will not read throws: a restore clears what a
    /// backup lacks, so a gap here would become a cleared slot there.
    /// </summary>
    private static CsDeviceTables? ReadCsTables(DspDevice device)
    {
        if (device.GetCsCaps() is not { IsValid: true } caps) return null;

        var nouns = new CsNounDesc?[caps.NounCount];
        for (int n = 0; n < nouns.Length; n++)
            nouns[n] = Require(device, () => device.GetCsNounDesc(n), "a parameter description");

        int slots = Math.Min((int)caps.MaxBindings, CsLimits.MaxBindings);
        var bindings = new CsBinding[slots];
        var names = new string[slots];
        for (int s = 0; s < slots; s++)
        {
            bindings[s] = Require(device, () => device.GetCsBinding(s), "a control");
            // "" is also an unnamed slot, so only the nullable read tells a failure.
            names[s] = Require(device, () => device.TryGetCsName(s), "a control's name");
        }

        IrCommand[]? ir = null;
        if (caps.MaxIrCommands > 0 && caps.TypeCount > (int)CsType.Ir)
        {
            ir = new IrCommand[Math.Min((int)caps.MaxIrCommands, CsLimits.MaxIrCommands)];
            for (int i = 0; i < ir.Length; i++)
                ir[i] = Require(device, () => device.GetCsIrCommand(i), "a remote button");
        }

        CsGroup[]? groups = null;
        CsMacro[]? macros = null;
        if (caps.HasGroupsAndMacros)
        {
            groups = new CsGroup[Math.Min((int)caps.MaxGroups, CsLimits.MaxGroups)];
            for (int g = 0; g < groups.Length; g++)
                groups[g] = Require(device, () => device.GetCsGroup(g), "a target group");
            macros = new CsMacro[Math.Min((int)caps.MaxMacros, CsLimits.MaxMacros)];
            for (int m = 0; m < macros.Length; m++)
                macros[m] = Require(device, () => device.GetCsMacro(m), "a macro");
        }

        CsDisplayCfg? displayCfg = null;
        CsDisplayPage[]? pages = null;
        if (caps.HasDisplay)
        {
            var read = Require(device, device.GetCsDisplayCfg, "the display settings");
            displayCfg = read.Cfg;
            int count = read.MaxPages > 0 ? Math.Min((int)read.MaxPages, CsLimits.MaxDisplayPages) : CsLimits.MaxDisplayPages;
            pages = new CsDisplayPage[count];
            for (int p = 0; p < pages.Length; p++)
                pages[p] = Require(device, () => device.GetCsDisplayPage(p), "a display page");
        }

        var status = Require(device, device.GetCsStatus, "their status");
        return new CsDeviceTables
        {
            Caps = caps, Nouns = nouns, Bindings = bindings, Names = names, IrCommands = ir,
            Groups = groups, Macros = macros, DisplayCfg = displayCfg, DisplayPages = pages, Dirty = status.Dirty,
        };
    }

    /// <summary>A read that must answer: tried twice, then the backup stops.</summary>
    private static T Require<T>(DspDevice device, Func<T?> read, string what) where T : class
    {
        if (read() is { } first) return first;
        if (read() is { } second) return second;
        throw new IOException(device.IsConnected
            ? $"The device's Control Surfaces settings could not be read ({what})."
            : "The device disconnected.");
    }

    private static DeviceBackupControlInterfaces? CaptureControlInterfaces(DspDevice device)
    {
        // The status probe is how the app tells the feature is there (older firmware STALLs).
        if (device.GetCtrlIfaceStatus() == null) return null;
        var uart = device.GetUartCtrlConfig();
        var i2c = device.GetI2cCtrlConfig();
        if (uart == null && i2c == null) return null;
        return new DeviceBackupControlInterfaces
        {
            Uart = uart != null ? DeviceBackupUartInterface.From(uart) : null,
            I2c = i2c != null ? DeviceBackupI2cInterface.From(i2c) : null,
        };
    }

    /// <summary>The readable radio settings, each left null when the firmware
    /// lacks it or it would not read. Null on a board with no radio.</summary>
    private static DeviceBackupWireless? CaptureWireless(DspDevice device)
    {
        if (!HasRadioPage(device) || device.GetRadioPresent() == false) return null;

        var w = new DeviceBackupWireless();
        if (device.Implements(VC.RADIO.WIFI_ENABLE, get: true)) w.WifiEnabled = device.GetWifiJoinEnabled();
        if (device.Implements(VC.RADIO.WIFI_COUNTRY, get: true)) w.Country = ReadCountry(device);
        if (device.Implements(VC.RADIO.WIFI_SSID, get: true) && device.GetWifiSsid() is { Length: > 0 } ssid) w.Ssid = ssid;
        if (device.Implements(VC.RADIO.CTRL_CONFIG, get: true) && device.GetWifiControlConfig() is { } ctrl)
        {
            // What the device will hold, as for Bluetooth and AirPlay: a queued
            // write's switches while one waits. The queued port is not
            // readable, so the port is always the stored one.
            byte bits = ctrl.BitsToHold;
            w.Control = new DeviceBackupWifiControl
            {
                Udp = (bits & WifiControlConfig.UdpBit) != 0,
                Ble = (bits & WifiControlConfig.BleBit) != 0,
                OpenMode = (bits & WifiControlConfig.OpenBit) != 0,
                Port = ctrl.StoredPort,
                TokenSet = ctrl.TokenProvisioned,
            };
        }
        if (device.Implements(VC.RADIO.AIRPLAY_CONFIG, get: true)) w.AirPlayEnabled = ReadAirPlay(device);
        if (device.Implements(VC.RADIO.BT_CONFIG, get: true) && device.GetBluetoothConfig() is { } bt)
        {
            w.Bluetooth = new DeviceBackupBluetooth
            {
                Sink = bt.Sink, Discoverable = bt.Discoverable, Connectable = bt.Connectable, AutoSwitch = bt.AutoSwitch,
            };
        }

        return w.WifiEnabled == null && w.Country == null && w.Ssid == null && w.Control == null
               && w.AirPlayEnabled == null && w.Bluetooth == null
            ? null
            : w;
    }

    private static bool HasRadioPage(DspDevice device) =>
        device.Implements(VC.RADIO.WIFI_STATUS, get: true) || device.Implements(VC.RADIO.BT_CONFIG, get: true);

    /// <summary>RADIO.WIFI_COUNTRY: the stored code, or null when none is
    /// stored or it would not read.</summary>
    private static string? ReadCountry(DspDevice device) =>
        device.Get(VC.RADIO.WIFI_COUNTRY, 0, 6, out var d) == LinkStatus.Ok && d.Length >= 2
            ? DeviceBackupWirelessPlan.ValidCountry(Encoding.ASCII.GetString(d, 0, 2))
            : null;

    /// <summary>RADIO.AIRPLAY_CONFIG: stored enable, flags (1 write queued),
    /// queued enable. While a write is queued the queued value is what the
    /// device will hold.</summary>
    private static bool? ReadAirPlay(DspDevice device)
    {
        if (device.Get(VC.RADIO.AIRPLAY_CONFIG, 0, 4, out var d) != LinkStatus.Ok || d.Length < 1) return null;
        return (d.Length >= 3 && (d[1] & 0x01) != 0 ? d[2] : d[0]) != 0;
    }

    // ── Restore ─────────────────────────────────────────────────────────

    private static async partial Task RestoreSectionsAsync(
        DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        DeviceBackupRestoreReport report, Func<Task> keepLock, CancellationToken ct)
    {
        Func<Task<bool>> interfaces = options.ControlInterfaces && doc.ControlInterfaces is { } ci
            ? () => RestoreControlInterfacesAsync(ci, vm, report, ct)
            : () => Task.FromResult(false);

        if (options.ControlSurfaces && doc.ControlSurfaces is { } cs)
            await RestoreControlSurfacesAsync(cs, vm, report, interfaces, keepLock, ct);
        else
            await interfaces();

        // Bluetooth and AirPlay went before the presets (WirelessInputs).
        if (options.Wireless && doc.Wireless is { } wireless)
        {
            await keepLock();
            await RestoreWirelessAsync(wireless, vm, report, DeviceBackupWirelessPart.Network, ct);
        }
    }

    // ── Control Surfaces ──

    /// <summary>
    /// Make the device's Control Surfaces config the backup's: what the
    /// target firmware can't hold is reported by the plan, every table entry
    /// that differs from a strict read of the device is written through the
    /// view model's setters (which wait for each deferred apply), the tables
    /// are read back strictly and compared with the plan, and the result is
    /// saved once, only when something was written. Cancelled part way, the
    /// unsaved writes are reverted so the device runs its stored config again.
    /// <paramref name="betweenClearAndWrite"/> runs the control interfaces'
    /// restore once the slots that change have let go of their pins, and says
    /// whether it wrote anything.
    /// </summary>
    private static async Task RestoreControlSurfacesAsync(
        DeviceBackupControlSurfaces cs, MainViewModel vm, DeviceBackupRestoreReport report,
        Func<Task<bool>> betweenClearAndWrite, Func<Task> keepLock, CancellationToken ct)
    {
        if (await Task.Run(() => vm.Device.GetCsCaps(), ct) is not { IsValid: true })
        {
            EnsureConnected(vm);
            if (HasControlSurfaces(cs)) report.Skip("Control Surfaces (not supported by this firmware)");
            await betweenClearAndWrite();
            return;
        }

        // The view model's tables are what the setters update; the strict read
        // is what the restore compares with, and the setters are given it to
        // diff against: the view model's own read turns a failed entry into an
        // empty one, which would read as "differs" or, worse, "matches".
        await Task.Run(vm.FetchControlSurfaces, ct);
        CsDeviceTables? before = null;
        try
        {
            before = await Task.Run(() => ReadCsTables(vm.Device), ct);
        }
        catch (IOException)
        {
            // Reported below.
        }
        EnsureConnected(vm);
        if (before == null)
        {
            report.Fail("Control Surfaces (their settings could not be read from the device, so none were written)");
            await betweenClearAndWrite();
            return;
        }
        vm.AdoptCsTables(before);
        var caps = before.Caps;

        var target = CsTargetInfo.From(before);
        var plan = DeviceBackupCsPlan.Build(cs, target);
        foreach (var line in plan.Skipped) report.Skip(line);

        bool touched = false, interfacesWrote = false;
        async Task<bool> Write(Func<byte> send, string what)
        {
            ct.ThrowIfCancellationRequested();
            await keepLock();
            touched = true;
            byte status = await Task.Run(send);
            if (status == CsStatus.Success) return true;
            FailUnlessGone(vm, report, $"Control Surfaces, {what} ({CsRefusal(status)})");
            return false;
        }

        try
        {
            int slots = plan.Bindings?.Length ?? 0;
            if (plan.Bindings is { } planned)
            {
                var current = vm.CsBindings.Take(slots).ToList();
                foreach (int s in DeviceBackupCsPlan.SlotsToClear(current, planned))
                    await Write(() => vm.SetCsBinding(s, CsBinding.Cleared()), $"clearing control {s + 1}");
            }

            interfacesWrote = await betweenClearAndWrite();

            bool groupsChanged = false;
            if (plan.Groups is { } groups)
                for (int g = 0; g < groups.Length && g < vm.CsGroups.Count; g++)
                    if (!groups[g].WireEquals(vm.CsGroups[g]))
                    {
                        groupsChanged = true;
                        await Write(() => vm.SetCsGroup(g, groups[g]), DeviceBackupCsPlan.GroupLabel(g, groups[g]));
                    }

            // A group write makes the firmware re-check the controls that use
            // it, which can leave one inactive; applying those again checks
            // them against the restored group.
            if (plan.Bindings is { } bindings)
                foreach (int s in DeviceBackupCsPlan.BindingWriteOrder(bindings))
                    if (bindings[s].IsConfigured
                        && (!bindings[s].WireEquals(vm.CsBindings[s]) || (groupsChanged && bindings[s].Flags.HasFlag(CsFlags.Group))))
                        await Write(() => vm.SetCsBinding(s, bindings[s]), plan.SlotLabels[s]);

            if (plan.Names is { } names)
                for (int s = 0; s < names.Length && s < vm.CsNames.Count; s++)
                    if (!string.Equals(names[s], vm.CsNames[s], StringComparison.Ordinal))
                        await Write(() => vm.SetCsName(s, names[s]), $"the name of {plan.SlotLabels[s]}");

            if (plan.IrCommands is { } ir)
                for (int i = 0; i < ir.Length && i < vm.CsIrCommands.Count; i++)
                    if (!ir[i].WireEquals(vm.CsIrCommands[i]))
                        await Write(() => vm.SetCsIrCommand(i, ir[i]), $"remote button {i + 1}");

            if (plan.Macros is { } macros)
                for (int m = 0; m < macros.Length && m < vm.CsMacros.Count; m++)
                    if (!macros[m].WireEquals(vm.CsMacros[m]))
                        await Write(() => vm.SetCsMacro(m, macros[m]), DeviceBackupCsPlan.MacroLabel(m, macros[m]));

            if (plan.DisplayPages != null || plan.DisplayCfg != null)
            {
                // A display binding applied above seeds a fresh page table on
                // its first attach, which the view model does not see.
                await Task.Run(vm.RefreshCsDisplay, ct);
                if (plan.DisplayPages is { } pages)
                    for (int p = 0; p < pages.Length && p < vm.CsDisplayPages.Count; p++)
                        if (!pages[p].WireEquals(vm.CsDisplayPages[p]))
                            await Write(() => vm.SetCsDisplayPage(p, pages[p]), $"display page {p + 1}");
                if (plan.DisplayCfg is { } cfg && !cfg.ForCapsVersion(caps.CapsVersion).WireEquals(vm.CsDisplayCfg))
                    await Write(() => vm.SetCsDisplayCfg(cfg), "display settings");
            }

            if (touched && plan.Bindings is { } aux)
                await AlignAuxBootStatesAsync(aux, plan.SlotLabels, vm, report, ct);

            ct.ThrowIfCancellationRequested();

            // Each write was confirmed on its own, but one can still end up
            // other than planned (a later group write, a half-taken record):
            // read everything back strictly and say what differs before saving.
            if (touched)
            {
                await keepLock();
                CsDeviceTables? after = null;
                try
                {
                    after = await Task.Run(() => ReadCsTables(vm.Device), ct);
                }
                catch (IOException)
                {
                    // Reported below.
                }
                EnsureConnected(vm);
                if (after == null)
                    report.Fail("Control Surfaces (they could not be read back to check them before saving)");
                else
                    foreach (var what in DeviceBackupCsPlan.Mismatches(plan, after))
                        report.Fail($"Control Surfaces, {what} (the device holds something else after the restore wrote it)");
                ct.ThrowIfCancellationRequested();
            }

            // A save stores everything running, including unsaved changes the
            // device had before the restore. With nothing written, those are
            // left as they are, unless they are exactly the backup (every table
            // covered and none differed), when saving stores just the backup.
            bool coversAll = !DeviceBackupCsPlan.LeavesTablesAlone(plan, target);
            bool save = touched || (before.Dirty && coversAll);
            if (save)
            {
                await keepLock();
                byte saved = await Task.Run(vm.CsSaveNow);
                if (saved != CsStatus.Success)
                    FailUnlessGone(vm, report, $"Control Surfaces, saving ({CsRefusal(saved)}); "
                                               + "the restored settings last only until the device restarts");
                else
                {
                    if (cs.HadUnsavedChanges)
                        report.Note("The backup's Control Surfaces settings included changes that had not been saved on "
                                    + "the device it came from; they were restored as they were then, and saved.");
                    if (before.Dirty)
                        report.Note(coversAll
                            ? "This device had unsaved Control Surfaces changes when the restore began; the restore "
                              + "replaced them, and saved the result."
                            : "This device had unsaved Control Surfaces changes when the restore began; those in parts "
                              + "the backup does not hold were saved along with the restore.");
                }
            }
            else if (before.Dirty)
            {
                report.Note("This device had unsaved Control Surfaces changes when the restore began. The backup "
                            + "matched what it was running, so nothing was written, and they were left unsaved.");
            }
        }
        catch (OperationCanceledException) when (vm.Device.IsConnected && (touched || interfacesWrote))
        {
            // Unsaved writes would vanish at the next restart anyway; put the
            // stored config back now so what runs matches what is stored.
            if (touched)
            {
                byte reverted = 0xFF;
                try
                {
                    reverted = await Task.Run(vm.CsRevert);
                }
                catch
                {
                    // Reported below.
                }
                if (reverted == CsStatus.Success)
                    report.Note("Control Surfaces were put back as the device had them saved: the restore was cancelled "
                                + "before their changes were saved."
                                + (before.Dirty ? " Changes the device had not saved before the restore were discarded too." : ""));
                else
                    report.Note("Control Surfaces may still run some of the restore's changes: the restore was cancelled "
                                + "before they were saved, and the saved settings could not be put back. The changes last "
                                + "only until the device restarts.");
            }
            if (interfacesWrote)
                report.Note("The control interface changes already made were kept: the device stores those as soon as "
                            + "they are written.");
            throw;
        }
        finally
        {
            // Re-read everything for the editor, as on a reconnect.
            if (vm.Device.IsConnected)
            {
                try { await Task.Run(vm.FetchControlSurfaces); }
                catch { /* the next connect reads them again */ }
            }
        }
    }

    /// <summary>
    /// An aux output set to remember its state is saved with its live on/off
    /// and level folded into its boot fields. Re-applying a slot of the same
    /// type keeps the live state the device already had, so a save would
    /// store that rather than the backup's boot state: switch the output to
    /// the boot state first.
    /// </summary>
    private static async Task AlignAuxBootStatesAsync(
        CsBinding[] planned, string[] labels, MainViewModel vm, DeviceBackupRestoreReport report, CancellationToken ct)
    {
        if (!planned.Any(b => b.IsAux && (b.Extras & (byte)CsAuxExtras.BootSaved) != 0)) return;
        var device = vm.Device;
        if (await Task.Run(device.GetCsAuxStates, ct) is not { } live) return;
        await Task.Run(vm.RefreshCsStatus, ct);
        bool changed = false;
        for (int s = 0; s < planned.Length && s < CsLimits.MaxBindings; s++)
        {
            var b = planned[s];
            if (!b.IsAux || (b.Extras & (byte)CsAuxExtras.BootSaved) == 0) continue;
            if (vm.CsStatus?.IsSlotActive(s) != true || !b.WireEquals(vm.CsBindings[s])) continue;
            bool on = (b.Extras & (byte)CsAuxExtras.BootOn) != 0;
            ushort level = (ushort)Math.Clamp((int)b.Value, 0, MainViewModel.CsAuxLevelMaxQ8);
            bool moved = false, refused = false;
            if (b.Type == CsType.AuxPwm && live.LevelQ8[s] != level)
            {
                if (await Task.Run(() => device.SetCsAuxLevel(s, level), ct)) moved = true;
                else refused = true;
            }
            if (live.On[s] != on)
            {
                if (await Task.Run(() => device.SetCsAuxState(s, on), ct)) moved = true;
                else refused = true;
            }
            if (refused)
            {
                changed |= moved;
                FailUnlessGone(vm, report, $"Control Surfaces, {labels[s]} (the device did not take its start-up "
                                           + "state, so it starts up as it is now rather than as the backup has it)");
            }
            else if (moved)
            {
                changed = true;
                report.Note($"Control Surfaces, {labels[s]}: switched {(on ? "on" : "off")} now, as the backup has it "
                            + "start up, so that saving kept that.");
            }
        }
        if (changed) await Task.Run(vm.RefreshCsAux, ct);
    }

    private static bool HasControlSurfaces(DeviceBackupControlSurfaces cs) =>
        cs.Slots?.Any(s => s != null && (s.Control != null || !string.IsNullOrEmpty(s.Name))) == true
        || cs.IrCommands?.Any(c => c != null) == true
        || cs.Groups?.Any(g => g != null) == true
        || cs.Macros?.Any(m => m != null) == true
        || cs.Display?.Pages?.Any(p => p != null) == true;

    /// <summary>A refused Control Surfaces write in words.</summary>
    private static string CsRefusal(byte status) => status switch
    {
        CsStatus.Pending => "the device did not confirm it",
        CsStatus.Busy => "the device stayed busy",
        0xFF => "the device did not answer",
        // The status table's own words, without its dashes.
        _ => "refused: " + Lower(CsStatus.Message(status).Replace(" — ", "; ")),
    };

    // ── Control interfaces ──

    /// <summary>Returns whether anything was written: the device stores these
    /// at once, so a cancel after one has gone out cannot take it back.</summary>
    private static async Task<bool> RestoreControlInterfacesAsync(
        DeviceBackupControlInterfaces ci, MainViewModel vm, DeviceBackupRestoreReport report, CancellationToken ct)
    {
        var device = vm.Device;
        var link = LinkOf(device);
        bool supported = await Task.Run(device.GetCtrlIfaceStatus, ct) != null;
        var currentUart = supported ? await Task.Run(device.GetUartCtrlConfig, ct) : null;
        var currentI2c = supported ? await Task.Run(device.GetI2cCtrlConfig, ct) : null;
        EnsureConnected(vm);

        var writes = new List<(bool Uart, bool Enabled, Func<Task> Run)>();

        if (ci.Uart is { } uart)
        {
            if (uart.ToConfig(currentUart) is not { } want)
                report.Skip(supported
                    ? "UART control interface (the backup's record for it is not valid)"
                    : "UART control interface (not supported by this firmware)");
            else
            {
                var (decision, reason) = DeviceBackupControlInterfacePlan.Decide(
                    true, currentUart == null || !want.ValueEquals(currentUart), supported, vm.CanWrite(VC.XPORT.UART_CONFIG), link);
                if (decision == DeviceBackupControlInterfacePlan.Decision.Skip) report.Skip($"UART control interface ({reason})");
                else if (decision == DeviceBackupControlInterfacePlan.Decision.Write)
                    writes.Add((true, want.Enabled, async () =>
                    {
                        byte status = await Task.Run(() => vm.SetUartCtrlConfig(want));
                        if (status != PinConfigResult.Success)
                            FailUnlessGone(vm, report, $"UART control interface ({DeviceBackupControlInterfacePlan.Refusal(status, uart: true)})");
                        else if (!vm.UartCtrlConfig.ValueEquals(want))
                            FailUnlessGone(vm, report, "UART control interface (the device did not store it)");
                    }));
            }
        }

        if (ci.I2c is { } i2c)
        {
            if (i2c.ToConfig(currentI2c) is not { } want)
                report.Skip(supported
                    ? "I2C control interface (the backup's record for it is not valid)"
                    : "I2C control interface (not supported by this firmware)");
            else
            {
                var (decision, reason) = DeviceBackupControlInterfacePlan.Decide(
                    true, currentI2c == null || !want.ValueEquals(currentI2c), supported, vm.CanWrite(VC.XPORT.I2C_CONFIG), link);
                if (decision == DeviceBackupControlInterfacePlan.Decision.Skip) report.Skip($"I2C control interface ({reason})");
                else if (decision == DeviceBackupControlInterfacePlan.Decision.Write)
                    writes.Add((false, want.Enabled, async () =>
                    {
                        byte status = await Task.Run(() => vm.SetI2cCtrlConfig(want));
                        if (status != PinConfigResult.Success)
                            FailUnlessGone(vm, report, $"I2C control interface ({DeviceBackupControlInterfacePlan.Refusal(status, uart: false)})");
                        else if (!vm.I2cCtrlConfig.ValueEquals(want))
                            FailUnlessGone(vm, report, "I2C control interface (the device did not store it)");
                    }));
            }
        }

        // One being switched off goes first: it may hold pins the other is about to take.
        bool wrote = false;
        foreach (var w in writes.OrderBy(w => w.Enabled))
        {
            if (ct.IsCancellationRequested && wrote)
                report.Note("The control interface changes already made were kept: the device stores those as soon "
                            + "as they are written.");
            ct.ThrowIfCancellationRequested();
            wrote = true;
            await w.Run();
        }
        return wrote;
    }

    private static DeviceBackupLink LinkOf(DspDevice device) =>
        device.IsLocalUsb ? DeviceBackupLink.Usb
        : device.IsOverWifi ? DeviceBackupLink.Wifi
        : DeviceBackupLink.Hub;

    // ── Wireless ──

    private static readonly TimeSpan RadioWriteTimeout = TimeSpan.FromSeconds(8);

    /// <summary>One part of the radio restore (DeviceBackupWirelessPlan.Build):
    /// the inputs before the presets, the network settings last. After the
    /// inputs part the view model has read Bluetooth back, so a preset's apply
    /// sees the Bluetooth input as on.</summary>
    private static async Task RestoreWirelessAsync(
        DeviceBackupWireless wireless, MainViewModel vm, DeviceBackupRestoreReport report,
        DeviceBackupWirelessPart part, CancellationToken ct)
    {
        var device = vm.Device;
        var link = LinkOf(device);
        var target = await Task.Run(() => ReadWirelessTarget(device), ct);
        EnsureConnected(vm);

        var skipped = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(wireless, target, link, skipped, part);
        foreach (var line in skipped) report.Skip(line);
        if (target.RadioPresent && part != DeviceBackupWirelessPart.Inputs)
            report.Note(DeviceBackupWirelessPlan.SecretsNote(wireless.Ssid));

        foreach (var write in writes)
        {
            ct.ThrowIfCancellationRequested();
            if (await Task.Run(() => RunRadioWrite(device, write), ct) is { } problem)
                FailUnlessGone(vm, report, problem);
        }

        if (writes.Count > 0 && device.IsConnected)
        {
            await Task.Run(vm.FetchWireless);
            await Task.Run(() => vm.FetchBluetooth());
            await vm.FlushDispatcherAsync();
        }
    }

    private static DeviceBackupWirelessTarget ReadWirelessTarget(DspDevice device)
    {
        if (!HasRadioPage(device) || device.GetRadioPresent() == false)
            return new DeviceBackupWirelessTarget { RadioPresent = false };

        bool btSupported = device.Implements(VC.RADIO.BT_CONFIG, get: false);
        var bt = btSupported ? device.GetBluetoothConfig() : null;
        return new DeviceBackupWirelessTarget
        {
            RadioPresent = true,
            WifiSupported = device.Implements(VC.RADIO.WIFI_ENABLE, get: false),
            WifiEnabled = device.Implements(VC.RADIO.WIFI_ENABLE, get: true) ? device.GetWifiJoinEnabled() : null,
            Country = device.Implements(VC.RADIO.WIFI_COUNTRY, get: true) ? ReadCountry(device) : null,
            Control = device.Implements(VC.RADIO.CTRL_CONFIG, get: true) ? device.GetWifiControlConfig() : null,
            AirPlaySupported = device.Implements(VC.RADIO.AIRPLAY_CONFIG, get: false),
            AirPlayEnabled = device.Implements(VC.RADIO.AIRPLAY_CONFIG, get: true) ? ReadAirPlay(device) : null,
            BluetoothSupported = btSupported,
            Bluetooth = bt,
            // As MainViewModel.BluetoothAutoSwitchSupported: the bit came with
            // control surface caps v23, and a board already holding it knows it.
            AutoSwitchSupported = device.GetCsCaps()?.CapsVersion >= 23 || bt?.AutoSwitch == true,
        };
    }

    /// <summary>
    /// Send one radio setting, retrying while the device is busy with an
    /// earlier settings write, then wait until it reads back. Every one of
    /// these is a deferred flash write. Returns the report line when it did
    /// not land, else null. Blocking.
    /// </summary>
    private static string? RunRadioWrite(DspDevice device, DeviceBackupWirelessWrite write)
    {
        (string What, VendorCommand Command, Func<LinkStatus> Send, Func<bool> Landed) step = write.Kind switch
        {
            DeviceBackupWirelessWriteKind.Bluetooth => ("Bluetooth settings", VC.RADIO.BT_CONFIG,
                () => device.SetBluetoothConfig(write.Bluetooth!.Raw),
                () => device.GetBluetoothConfig() == write.Bluetooth),
            DeviceBackupWirelessWriteKind.AirPlay => ($"AirPlay {(write.On ? "on" : "off")}", VC.RADIO.AIRPLAY_CONFIG,
                () => device.SetAndWait(VC.RADIO.AIRPLAY_CONFIG, 0, new[] { (byte)(write.On ? 1 : 0) }),
                () => ReadAirPlay(device) == write.On),
            DeviceBackupWirelessWriteKind.WifiEnabled => ($"Wi-Fi \"Join This Network\" {(write.On ? "on" : "off")}",
                VC.RADIO.WIFI_ENABLE,
                () => device.SetWifiJoinEnabled(write.On),
                () => device.GetWifiJoinEnabled() == write.On),
            DeviceBackupWirelessWriteKind.Control => ("Wi-Fi control settings", VC.RADIO.CTRL_CONFIG,
                () => device.SetWifiControlConfig(write.ControlBits, write.Port),
                () => device.GetWifiControlConfig() is { } c && c.Bits == write.ControlBits && c.StoredPort == write.Port),
            _ => ($"Wi-Fi country {write.Country}", VC.RADIO.WIFI_COUNTRY,
                () => device.SetWifiCountry(write.Country!),
                // The radio restarts on a new country; reads may fail meanwhile.
                () => ReadCountry(device) == write.Country),
        };

        var status = LinkStatus.VcBusy;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (attempt > 0) Thread.Sleep(100);
            status = step.Send();
            if (status is not (LinkStatus.VcBusy or LinkStatus.Busy)) break;
        }
        if (status != LinkStatus.Ok)
        {
            if (write.Kind == DeviceBackupWirelessWriteKind.Bluetooth && status == LinkStatus.VcState && write.Bluetooth is { Sink: false })
                return "Bluetooth settings (the Bluetooth input can't be switched off while it is the input source)";
            return $"{step.What} (the device refused it: {new VendorRefusal(step.Command, 0, status).Reason})";
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < RadioWriteTimeout)
        {
            if (!device.IsConnected) return null;   // the caller reports the disconnect
            if (device.GetRadioWritePending() == false && step.Landed()) return null;
            Thread.Sleep(100);
        }
        return $"{step.What} (the device did not confirm it was saved)";
    }
}
