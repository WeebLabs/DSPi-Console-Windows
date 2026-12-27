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
/// Capture only reads, straight from the device: the view model may not have
/// read these, or may hold an editor's state.
///
/// Restore order: the wireless inputs before any preset (a preset's input may
/// be one of them), except turning off the one in use. Then, last, Control
/// Surfaces slots that give up their pins are cleared; then the control
/// interfaces, which may take those pins or give up ones a control needs; then
/// the rest of Control Surfaces and a strict read-back; then the rest of the
/// radio. The hardware IO was restored before any of this, so a pin an output
/// now holds is refused and reported.
/// </summary>
public static partial class DeviceBackupService
{
    // ── Capture ─────────────────────────────────────────────────────────

    private static async partial Task CaptureSectionsAsync(
        MainViewModel vm, DeviceBackupDocument doc, Func<Task> keepLock, CancellationToken ct)
    {
        var device = vm.Device;
        doc.ControlSurfaces = await Task.Run(() => CsDeviceTables.Read(device) is { } t ? DeviceBackupCsPlan.Capture(t) : null, ct);
        ct.ThrowIfCancellationRequested();
        await keepLock();
        doc.ControlInterfaces = await Task.Run(() => CaptureControlInterfaces(device), ct);
        ct.ThrowIfCancellationRequested();
        doc.Wireless = await Task.Run(() => CaptureWireless(device), ct);
        await keepLock();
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
        if (device.Implements(VC.RADIO.WIFI_SSID, get: true) && device.GetWifiSsid() is { Length: > 0 } ssid) w.Ssid = ssid;
        if (device.Implements(VC.RADIO.CTRL_CONFIG, get: true) && device.GetWifiControlConfig() is { } ctrl)
        {
            // What the device will hold, as for the wireless inputs: a queued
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
        if (ReadSources(device) is { } sources)
        {
            var built = sources.Rows.Where(r => r.IsBuilt)
                .Select(r => new DeviceBackupWirelessSource { Source = r.Index, Settings = r.InEffect });
            w.Sources = new List<DeviceBackupWirelessSource?>(built);
            w.VbanStreamName = ReadVbanName(device, sources)?.InEffect;
        }

        return w.WifiEnabled == null && w.Ssid == null && w.Control == null && w.Sources is not { Count: > 0 } ? null : w;
    }

    private static bool HasRadioPage(DspDevice device) =>
        device.Implements(VC.RADIO.WIFI_STATUS, get: true) || device.Implements(VC.RADIO.WL_SOURCES, get: true);

    private static WirelessSources? ReadSources(DspDevice device) =>
        device.Implements(VC.RADIO.WL_SOURCES, get: true) ? device.GetWirelessSources() : null;

    private static VbanStreamName? ReadVbanName(DspDevice device, WirelessSources? sources) =>
        sources?.Built(WirelessSources.Vban) != null && device.Implements(VC.RADIO.VBAN_NAME, get: true)
            ? device.GetVbanStreamName()
            : null;

    // ── Restore ─────────────────────────────────────────────────────────

    private static async partial Task RestoreSectionsAsync(
        DeviceBackupDocument doc, MainViewModel vm, DeviceBackupRestoreOptions options,
        DeviceBackupRestoreReport report, DeviceQuiet quiet, Func<Task> keepLock, CancellationToken ct)
    {
        Func<Task> interfaces = options.ControlInterfaces && doc.ControlInterfaces is { } ci
            ? () => RestoreControlInterfacesAsync(ci, vm, report, ct)
            : () => Task.CompletedTask;

        if (options.ControlSurfaces && doc.ControlSurfaces is { } cs)
            await RestoreControlSurfacesAsync(cs, doc.Meta.Platform, vm, report, quiet, interfaces, keepLock, ct);
        else
            await interfaces();

        // The wireless inputs went before the presets (WirelessInputs).
        if (options.Wireless && doc.Wireless is { } wireless)
        {
            await keepLock();
            await RestoreWirelessAsync(wireless, vm, report, DeviceBackupWirelessPart.Network, ct);
        }
    }

    // ── Control Surfaces ──

    /// <summary>
    /// Clear what must give up its pins, run <paramref name="betweenClearAndWrite"/>,
    /// then write what differs and read it all back. The device runs each write at
    /// once and stores them when the caller's hold ends. Macros do not start by
    /// themselves meanwhile, and <paramref name="quiet"/> is told whether they
    /// should afterwards.
    /// </summary>
    private static async Task RestoreControlSurfacesAsync(
        DeviceBackupControlSurfaces cs, string? sourcePlatform, MainViewModel vm, DeviceBackupRestoreReport report,
        DeviceQuiet quiet, Func<Task> betweenClearAndWrite, Func<Task> keepLock, CancellationToken ct)
    {
        CsDeviceTables? before = null;
        bool read = true;
        try
        {
            before = await Task.Run(vm.LoadCsTables, ct);
        }
        catch (IOException)
        {
            read = false;
        }
        EnsureConnected(vm);
        if (before == null)
        {
            if (!read)
                report.Fail("Control Surfaces (their settings could not be read from the device, so none were written)");
            else if (HasControlSurfaces(cs))
                report.Skip("Control Surfaces (not supported by this firmware)");
            await betweenClearAndWrite();
            return;
        }

        var plan = DeviceBackupCsPlan.Build(cs, CsTargetInfo.From(before), sourcePlatform);
        foreach (var line in plan.Skipped) report.Skip(line);

        bool touched = false;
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

        // What starts a macro goes before anything it reads or starts does. One
        // left over would refer to controls that are not there any more.
        var triggers = before.Triggers?.ToArray();
        if (triggers != null && plan.Triggers is { } wanted)
            for (int m = 0; m < triggers.Length && m < wanted.Length; m++)
                if (triggers[m].IsConfigured && !triggers[m].WireEquals(wanted[m])
                    && await Write(() => vm.Device.SetCsAutoTrigger(m, new CsAutoTrigger()), $"clearing {TriggerName(m)}"))
                    triggers[m] = new CsAutoTrigger();

        if (plan.Bindings is { } planned)
            foreach (int s in DeviceBackupCsPlan.SlotsToClear(vm.CsBindings.Take(planned.Length).ToList(), planned))
                await Write(() => vm.SetCsBinding(s, CsBinding.Cleared()), $"clearing control {s + 1}");

        await betweenClearAndWrite();

        // Aux outputs, the remote and the display, which everything after them may name.
        if (plan.Bindings is { } containers) await WriteBindings(containers, true);
        if (plan.AuxStates.Count > 0) await RestoreAuxStatesAsync(plan, vm, report, ct);

        if (plan.Macros is { } macros)
            for (int m = 0; m < macros.Length && m < vm.CsMacros.Count; m++)
            {
                bool runs = macros[m].WireEquals(vm.CsMacros[m])
                            || await Write(() => vm.SetCsMacro(m, macros[m]), DeviceBackupCsPlan.MacroLabel(m, macros[m]));
                if (plan.Triggers is not { } starts || triggers == null || m >= triggers.Length || starts[m].WireEquals(triggers[m]))
                    continue;
                if (runs) await Write(() => vm.Device.SetCsAutoTrigger(m, starts[m]), TriggerName(m));
                else report.Skip($"Control Surfaces, {TriggerName(m)} (its actions were refused)");
            }

        if (plan.Bindings is { } bindings) await WriteBindings(bindings, false);

        if (plan.Names is { } names)
            for (int s = 0; s < names.Length && s < vm.CsNames.Count; s++)
                if (!string.Equals(names[s], vm.CsNames[s], StringComparison.Ordinal))
                    await Write(() => vm.SetCsName(s, names[s]), $"the name of {plan.SlotLabels[s]}");

        if (plan.IrCommands is { } ir)
            for (int i = 0; i < ir.Length && i < vm.CsIrCommands.Count; i++)
                if (!ir[i].WireEquals(vm.CsIrCommands[i]))
                    await Write(() => vm.SetCsIrCommand(i, ir[i]), $"remote button {i + 1}");

        if (plan.DisplayPages != null || plan.DisplayCfg != null)
        {
            // A display binding applied above seeds a fresh page table on its
            // first attach, which the view model does not see.
            if (!await Task.Run(vm.RefreshCsDisplay, ct))
                FailUnlessGone(vm, report, "Control Surfaces, the display's pages and settings (they could not be read from "
                                           + "the device, so none were written)");
            else
            {
                if (plan.DisplayPages is { } pages)
                    for (int p = 0; p < pages.Length && p < vm.CsDisplayPages.Count; p++)
                        if (!pages[p].WireEquals(vm.CsDisplayPages[p]))
                            await Write(() => vm.SetCsDisplayPage(p, pages[p]), $"display page {p + 1}");
                if (plan.DisplayCfg is { } cfg && !cfg.WireEquals(vm.CsDisplayCfg))
                    await Write(() => vm.SetCsDisplayCfg(cfg), "display settings");
            }
        }
        if (plan.Armed is { } armed) quiet.AutomationsAfter = armed;
        ct.ThrowIfCancellationRequested();

        // Each write was confirmed on its own, but one can still end up other than
        // planned (a later write, a half-taken record).
        if (!touched) return;
        await keepLock();
        CsDeviceTables? after = null;
        try
        {
            after = await Task.Run(vm.LoadCsTables, ct);
        }
        catch (IOException)
        {
            // Reported below.
        }
        EnsureConnected(vm);
        if (after == null)
            report.Fail("Control Surfaces (they could not be read back to check them)");
        else
            foreach (var what in DeviceBackupCsPlan.Mismatches(plan, after))
                report.Fail($"Control Surfaces, {what} (the device holds something else after the restore wrote it)");

        static string TriggerName(int macro) => $"the triggers and conditions of automation {macro + 1}";

        async Task WriteBindings(CsBinding[] all, bool container)
        {
            foreach (int s in DeviceBackupCsPlan.BindingWriteOrder(all))
                if (all[s].IsConfigured && all[s].IsContainer == container && !all[s].WireEquals(vm.CsBindings[s]))
                    await Write(() => vm.SetCsBinding(s, all[s]), plan.SlotLabels[s]);
        }
    }

    /// <summary>
    /// An aux output that comes back as it was: the binding does not say what it
    /// was doing, and one written over the same type goes on doing what it did
    /// here. So it is switched to what the backup has.
    /// </summary>
    private static async Task RestoreAuxStatesAsync(
        CsRestorePlan plan, MainViewModel vm, DeviceBackupRestoreReport report, CancellationToken ct)
    {
        var device = vm.Device;
        if (await Task.Run(device.GetCsAuxStates, ct) is not { } live) return;
        await Task.Run(vm.RefreshCsStatus, ct);
        foreach (var (s, (on, level)) in plan.AuxStates)
        {
            var b = plan.Bindings![s];
            if (vm.CsStatus?.IsSlotActive(s) != true || !b.WireEquals(vm.CsBindings[s])) continue;
            bool dims = b.Type == CsType.AuxPwm && live.LevelQ8[s] != level, switches = live.On[s] != on;
            if (!dims && !switches) continue;
            bool taken = await Task.Run(() => (!dims || device.SetCsAuxLevel(s, level)) && (!switches || device.SetCsAuxState(s, on)), ct);
            if (!taken)
                FailUnlessGone(vm, report, $"Control Surfaces, {plan.SlotLabels[s]} (the device did not take its state, "
                                           + "so it stays as it is)");
            else if (switches)
                report.Note($"Control Surfaces, {plan.SlotLabels[s]}: switched {(on ? "on" : "off")}, as the backup has it.");
        }
        await Task.Run(vm.RefreshCsAux, ct);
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
        CsStatus.TransferFailed => "the device did not answer",
        // The status table's own words, without its dashes.
        _ => "refused: " + Lower(CsStatus.Message(status).Replace(" — ", "; ")),
    };

    // ── Control interfaces ──

    private static async Task RestoreControlInterfacesAsync(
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
        foreach (var w in writes.OrderBy(w => w.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            await w.Run();
        }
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
        var needsKey = new List<string>();
        var writes = DeviceBackupWirelessPlan.Build(wireless, target, link, skipped, part, needsKey);
        foreach (var line in skipped) report.Skip(line);
        if (target.RadioPresent && part != DeviceBackupWirelessPart.Inputs
            && (needsKey.Count > 0 || !string.IsNullOrEmpty(wireless.Ssid)
                && string.IsNullOrEmpty(await Task.Run(device.GetWifiSsid, ct))))
            report.Note(DeviceBackupWirelessPlan.SetUpAgain);

        foreach (var write in writes)
        {
            ct.ThrowIfCancellationRequested();
            var (status, problem) = await Task.Run(() => RunRadioWrite(device, write), ct);
            // An input that came into use since the plan read it: the last part turns it off.
            if (part == DeviceBackupWirelessPart.Inputs && write.Kind == DeviceBackupWirelessWriteKind.Source
                && status == LinkStatus.VcState && (write.Settings & WirelessSources.EnabledBit) == 0) continue;
            if (problem != null) FailUnlessGone(vm, report, problem);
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

        var sources = ReadSources(device);
        return new DeviceBackupWirelessTarget
        {
            RadioPresent = true,
            WifiSupported = device.Implements(VC.RADIO.WIFI_ENABLE, get: false),
            WifiEnabled = device.Implements(VC.RADIO.WIFI_ENABLE, get: true) ? device.GetWifiJoinEnabled() : null,
            Control = device.Implements(VC.RADIO.CTRL_CONFIG, get: true) ? device.GetWifiControlConfig() : null,
            Sources = sources,
            VbanName = ReadVbanName(device, sources),
        };
    }

    /// <summary>
    /// Send one radio setting, retrying while the device is busy with an
    /// earlier settings write, then wait until it reads back. Every one of
    /// these is a deferred flash write. Returns the device's answer, and the
    /// report line when the setting did not land. Blocking.
    /// </summary>
    private static (LinkStatus Status, string? Problem) RunRadioWrite(DspDevice device, DeviceBackupWirelessWrite write)
    {
        (string What, VendorCommand Command, Func<LinkStatus> Send, Func<bool> Landed) step = write.Kind switch
        {
            DeviceBackupWirelessWriteKind.VbanName => ("VBAN stream name", VC.RADIO.VBAN_NAME,
                () => device.SetVbanStreamName(write.Name!),
                () => device.GetVbanStreamName()?.Stored == write.Name),
            DeviceBackupWirelessWriteKind.Source => ($"{WirelessSources.Name(write.Source)} input settings", VC.RADIO.WL_SOURCES,
                () => device.SetWirelessSource(write.Source, write.Settings),
                () => device.GetWirelessSources()?.Built(write.Source)?.Stored == write.Settings),
            DeviceBackupWirelessWriteKind.WifiEnabled => (DeviceBackupWirelessPlan.JoinSwitch(write.On),
                VC.RADIO.WIFI_ENABLE,
                () => device.SetWifiJoinEnabled(write.On),
                () => device.GetWifiJoinEnabled() == write.On),
            _ => (DeviceBackupWirelessPlan.ControlSettings, VC.RADIO.CTRL_CONFIG,
                () => device.SetWifiControlConfig(write.ControlBits, write.Port),
                () => device.GetWifiControlConfig() is { } c && c.Bits == write.ControlBits && c.StoredPort == write.Port),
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
            return (status, write.Kind == DeviceBackupWirelessWriteKind.Source && status == LinkStatus.VcState
                ? $"{step.What} (an input can't be switched off while it is the selected input)"
                : $"{step.What} (the device refused it: {new VendorRefusal(step.Command, 0, status).Reason})");
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < RadioWriteTimeout)
        {
            if (!device.IsConnected) return (status, null);   // the caller reports the disconnect
            if (device.GetRadioWritePending() == false && step.Landed()) return (status, null);
            Thread.Sleep(100);
        }
        return (status, $"{step.What} (the device did not confirm it was saved)");
    }
}
