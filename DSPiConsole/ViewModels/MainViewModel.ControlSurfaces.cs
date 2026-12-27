using System;
using System.Collections.Generic;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Control Surfaces + IR remote state and device orchestration (firmware CS page,
/// caps v27 and later). The whole editor is caps-driven: we probe the caps header +
/// per-noun descriptors, then read the binding slots, slot names, IR command
/// sub-slots, automations, and the display config and its page table, every count from
/// the device.
///
/// <para>Every write applies at once and the device stores it by itself. So the
/// tables here must never hold a guess: one the device did not answer for is not
/// an empty one, and nothing may be written over it. Reads are all or nothing
/// (<see cref="CsConfigRead"/>), and a write is refused here once the connection
/// the tables came from is gone.</para>
///
/// <para>These methods block (they poll the deferred-apply status) — call them
/// off the UI thread (the window wraps them in <c>Task.Run</c>, matching the
/// ADAT settings page).</para>
/// </summary>
public partial class MainViewModel
{
    /// <summary>The device has Control Surfaces this app can edit
    /// (<see cref="CsCapsHeader.Supported"/>).</summary>
    [ObservableProperty]
    private bool _controlSurfacesSupported;

    private CsCapsHeader? _csCaps;
    private CsNounDesc?[] _csNounDescs = Array.Empty<CsNounDesc?>();
    private CsBinding[] _csBindings = NewClearedBindings();
    private string[] _csNames = NewEmptyNames();
    private IrCommand[] _csIrCommands = NewEmptyIrCommands();
    private CsMacro[] _csMacros = NewEmptyMacros();
    private CsStatusPacket? _csStatus;
    private CsExtStatusPacket? _csExtStatus;

    // I2C display (caps v10). The panel's component lives in the ordinary binding
    // table; what it shows is this config plus a page table, both device-global.
    private CsDisplayCfg _csDisplayCfg = new();
    private CsDisplayPage[] _csDisplayPages = NewEmptyDisplayPages();
    private CsDisplayStatus _csDisplayStatus = new();
    private byte _csDisplayMaxPages;
    private byte _csDisplayModelCount;

    /// <summary>The connection the tables were read from; null while they hold
    /// nothing a device has said.</summary>
    private ulong? _csGeneration;

    /// <summary>The tables hold what the connected device has. False before the
    /// first read, and after one failed: nothing may be edited then.</summary>
    public bool CsConfigRead => _csGeneration is { } g && g == _device.Generation;

    /// <summary>Which connection the tables belong to, for a page that has to tell
    /// another device from a re-read of the same one.</summary>
    public ulong? CsGeneration => _csGeneration;

    /// <summary>Serializes the deferred CS writes. Individual control transfers are
    /// already locked, but a deferred SET is a <i>sequence</i> — the OUT, then a
    /// poll of the shared <c>LastStatus</c>/<c>LastSlot</c> pair until it names the
    /// op. Two sequences interleaving (Apply on a binding while a macro Apply is
    /// still polling, say) let one overwrite the verdict the other is waiting for,
    /// which surfaces as a spurious "Applying…" or BUSY. One writer at a time. A read of
    /// the whole config takes it too, so it never lands older values over a write.</summary>
    private readonly object _csWriteLock = new();

    public CsCapsHeader? CsCaps => _csCaps;
    public IReadOnlyList<CsNounDesc?> CsNounDescs => _csNounDescs;
    public IReadOnlyList<CsBinding> CsBindings => _csBindings;
    public IReadOnlyList<string> CsNames => _csNames;
    public IReadOnlyList<IrCommand> CsIrCommands => _csIrCommands;
    public IReadOnlyList<CsMacro> CsMacros => _csMacros;
    public CsStatusPacket? CsStatus => _csStatus;
    public CsExtStatusPacket? CsExtStatus => _csExtStatus;
    public CsDisplayCfg CsDisplayCfg => _csDisplayCfg;
    public IReadOnlyList<CsDisplayPage> CsDisplayPages => _csDisplayPages;
    public CsDisplayStatus CsDisplayStatus => _csDisplayStatus;

    /// <summary>Outcome of the last display config or page write. Those apply as
    /// they are edited, with no Apply button to report against, so without this a
    /// rejection would just make the row snap back with nothing said.</summary>
    [ObservableProperty]
    private byte _csDisplayLastStatus = DSPiConsole.Core.Models.CsStatus.Success;

    /// <summary>Number of usable binding slots (min of caps + local cap of 16).</summary>
    public int CsSlotCount => Math.Min((int)(_csCaps?.MaxBindings ?? CsLimits.MaxBindings), CsLimits.MaxBindings);

    /// <summary>Number of usable IR command sub-slots.</summary>
    public int CsIrMax => Math.Min((int)(_csCaps?.MaxIrCommands ?? 0), CsLimits.MaxIrCommands);

    public bool CsMacrosSupported => _csCaps?.HasMacros == true;

    /// <summary>Number of usable macro slots.</summary>
    public int CsMacroMax => Math.Min((int)(_csCaps?.MaxMacros ?? 0), CsLimits.MaxMacros);

    /// <summary>Steps a macro may hold.</summary>
    public int CsMacroStepMax => Math.Min((int)(_csCaps?.MaxMacroSteps ?? 0), CsLimits.MaxMacroSteps);

    /// <summary>Macro currently running on the device, or null when idle.</summary>
    public int? CsRunningMacro =>
        _csExtStatus is { IsMacroRunning: true } e ? e.MacroRunning : null;

    /// <summary>Whether IR remote commands are available (a receiver type exists
    /// and the firmware advertises IR command slots).</summary>
    public bool CsIrSupported =>
        _csCaps != null && _csCaps.MaxIrCommands > 0 && _csCaps.TypeCount > (int)CsType.Ir;

    /// <summary>Whether this firmware offers the I2C display component (caps v10).
    /// Read from the caps type table, not the version — the same self-describing
    /// rule the rest of the editor follows.</summary>
    public bool CsDisplaySupported => _csCaps?.HasDisplay == true;

    /// <summary>Whether the text scroll speed means anything: only a build serving
    /// text pages (the radio) ever scrolls.</summary>
    public bool CsDisplayScrollSupported => CsDisplaySupported && CsNounInfo.HasTextPages(_csNounDescs);

    /// <summary>Page slots to show — the device's own count, clamped to what the
    /// app allocates.</summary>
    public int CsDisplayPageCount =>
        _csDisplayMaxPages > 0
            ? Math.Min((int)_csDisplayMaxPages, CsLimits.MaxDisplayPages)
            : CsLimits.MaxDisplayPages;

    /// <summary>Panel models the device serves, clamped to the ones this build
    /// knows names for.</summary>
    public int CsDisplayModelCount =>
        _csDisplayModelCount > 0
            ? Math.Min((int)_csDisplayModelCount, CsDisplayModels.Count)
            : CsDisplayModels.Count;

    /// <summary>The binding slot holding the display component, or null when none
    /// is configured. One panel per device, so the first match is the answer.</summary>
    public int? CsDisplaySlot
    {
        get
        {
            for (int s = 0; s < CsSlotCount && s < _csBindings.Length; s++)
                if (_csBindings[s].Type == CsType.Display) return s;
            return null;
        }
    }

    /// <summary>Per-noun descriptor, or null if the noun index is out of range /
    /// unavailable on this platform.</summary>
    public CsNounDesc? CsNounDescFor(int noun) =>
        noun >= 0 && noun < _csNounDescs.Length ? _csNounDescs[noun] : null;

    /// <summary>Raised (on the dispatcher) after the whole config was read
    /// from the device, or could not be. The pages take over what changed.</summary>
    public event Action? ControlSurfacesReloaded;

    private static CsBinding[] NewClearedBindings()
    {
        var a = new CsBinding[CsLimits.MaxBindings];
        for (int i = 0; i < a.Length; i++) a[i] = CsBinding.Cleared();
        return a;
    }

    private static string[] NewEmptyNames()
    {
        var a = new string[CsLimits.MaxBindings];
        for (int i = 0; i < a.Length; i++) a[i] = "";
        return a;
    }

    private static IrCommand[] NewEmptyIrCommands()
    {
        var a = new IrCommand[CsLimits.MaxIrCommands];
        for (int i = 0; i < a.Length; i++) a[i] = new IrCommand();
        return a;
    }

    private static CsMacro[] NewEmptyMacros()
    {
        var a = new CsMacro[CsLimits.MaxMacros];
        for (int i = 0; i < a.Length; i++) a[i] = new CsMacro();
        return a;
    }

    private static CsDisplayPage[] NewEmptyDisplayPages()
    {
        var a = new CsDisplayPage[CsLimits.MaxDisplayPages];
        for (int i = 0; i < a.Length; i++) a[i] = new CsDisplayPage();
        return a;
    }

    /// <summary>The connected device's channels, and which of them move together, as
    /// the channel pickers need them.</summary>
    public CsChannelLayout CsLayout => new(_device.NumInputChannels, _device.NumOutputChannels)
    {
        Links = ChannelLinks.Active.Select(i => ChannelLinks[i])
            .Select(l => new CsChannelLink(l.Channels, LinkTitle(l), l.Settings, l.EqBands)).ToArray(),
        LimiterGroups = _limiter.Take(LimiterOutputCount).Select(o => o.LinkGroup).ToArray(),
    };

    /// <summary>Probe the feature and read the whole live config. Sets
    /// <see cref="ControlSurfacesSupported"/>, and <see cref="CsConfigRead"/> to
    /// whether every entry answered. Also the way to take over what changed on the
    /// device behind the app's back. Blocking — call off the UI thread.</summary>
    public void FetchControlSurfaces()
    {
        try { LoadCsTables(); }
        catch (IOException) { /* CsConfigRead says so, and the pages offer another try */ }
    }

    /// <summary>As <see cref="FetchControlSurfaces"/>, returning what was read. Null
    /// when the device has no Control Surfaces this app can edit; throws when an
    /// entry would not read.</summary>
    internal CsDeviceTables? LoadCsTables()
    {
        lock (_csWriteLock)
        {
            ulong generation = _device.Generation;
            CsDeviceTables? tables;
            try
            {
                tables = CsDeviceTables.Read(_device);
            }
            catch (IOException) when (_device.Generation == generation)
            {
                MarkCsUnread(generation);
                PublishCsReload(true);
                throw;
            }
            // Another board answers now; its own connection reads it.
            if (_device.Generation != generation) throw new IOException("The device disconnected.");
            if (tables == null)
            {
                ClearCsTables();
                PublishCsReload(false);
                return null;
            }

            _csCaps = tables.Caps;
            _csNounDescs = tables.Nouns.ToArray();
            _csBindings = Fill(NewClearedBindings(), tables.Bindings);
            _csNames = Fill(NewEmptyNames(), tables.Names);
            _csIrCommands = Fill(NewEmptyIrCommands(), tables.IrCommands);
            _csMacros = Fill(NewEmptyMacros(), tables.Macros);
            _csTriggers = Fill(NewEmptyTriggers(), tables.Triggers);
            _csDisplayCfg = tables.DisplayCfg ?? new CsDisplayCfg();
            _csDisplayPages = Fill(NewEmptyDisplayPages(), tables.DisplayPages);
            _csDisplayMaxPages = (byte)(tables.DisplayPages?.Count ?? 0);
            _csDisplayModelCount = tables.DisplayModelCount;
            _csGeneration = generation;

            // Live state, not configuration: a miss here only shows late.
            _csStatus = _device.GetCsStatus();
            _csExtStatus = CsMacrosSupported ? _device.GetCsExtStatus() : null;
            _csAutoStatus = CsAutomationsSupported ? _device.GetCsAutoStatus() : null;
            _csDisplayStatus = (CsDisplaySupported ? _device.GetCsDisplayStatus() : null) ?? new CsDisplayStatus();
            RefreshCsAux();
            PublishCsReload(true);
            return tables;
        }

        static T[] Fill<T>(T[] table, IReadOnlyList<T>? read)
        {
            for (int i = 0; i < table.Length && i < read?.Count; i++) table[i] = read[i];
            return table;
        }
    }

    private void PublishCsReload(bool supported) => _dispatcher.TryEnqueue(() =>
    {
        ControlSurfacesSupported = supported;
        OnPropertyChanged(nameof(CsStatus));
        OnPropertyChanged(nameof(CsExtStatus));
        OnPropertyChanged(nameof(CsAutoStatus));
        OnPropertyChanged(nameof(CsDisplayCfg));
        OnPropertyChanged(nameof(CsDisplayStatus));
        // A refusal reported against the last device doesn't describe this one.
        CsDisplayLastStatus = DSPiConsole.Core.Models.CsStatus.Success;
        ControlSurfacesReloaded?.Invoke();
    });

    /// <summary>The tables can't be trusted any more. Those of an earlier connection
    /// are dropped, so one device's config never shows for another.</summary>
    private void MarkCsUnread(ulong generation)
    {
        if (_csGeneration != generation) ClearCsTables();
        _csGeneration = null;
    }

    private void ClearCsTables()
    {
        _csGeneration = null;
        _csCaps = null;
        _csNounDescs = Array.Empty<CsNounDesc?>();
        _csBindings = NewClearedBindings();
        _csNames = NewEmptyNames();
        _csIrCommands = NewEmptyIrCommands();
        _csMacros = NewEmptyMacros();
        _csTriggers = NewEmptyTriggers();
        _csDisplayCfg = new CsDisplayCfg();
        _csDisplayPages = NewEmptyDisplayPages();
        _csDisplayMaxPages = _csDisplayModelCount = 0;
        _csStatus = null;
        _csExtStatus = null;
        _csAutoStatus = null;
        _csDisplayStatus = new CsDisplayStatus();
    }

    /// <summary>Run one write and re-read what it changed, both under the write
    /// lock and only for the device the tables came from. <paramref name="reread"/>
    /// returns null when the device did not answer.</summary>
    private byte WriteCs<T>(Func<byte> write, Func<T?> reread, Action<T> keep, T written) where T : class
    {
        lock (_csWriteLock)
        {
            if (_csGeneration is not { } generation || generation != _device.Generation)
                return DSPiConsole.Core.Models.CsStatus.TransferFailed;
            using var edit = BeginControlsEdit();
            byte result = write();
            var read = reread() ?? reread();
            if (_device.Generation != generation) return DSPiConsole.Core.Models.CsStatus.TransferFailed;
            if (read != null) keep(read);
            else if (result == DSPiConsole.Core.Models.CsStatus.Success) keep(written);
            else
            {
                // Refused or lost, and the device won't say what it holds now.
                MarkCsUnread(generation);
                PublishCsReload(true);
            }
            RefreshCsStatus();
            return result;
        }
    }

    /// <summary>Re-read the status packet (active masks, per-slot
    /// health) into <see cref="CsStatus"/>.</summary>
    public void RefreshCsStatus()
    {
        var status = _device.GetCsStatus();
        if (status == null) return;
        _csStatus = status;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(CsStatus)));
    }

    /// <summary>Write a binding and re-read the slot + status. Returns the firmware
    /// CS status byte, as every setter here does.</summary>
    public byte SetCsBinding(int slot, CsBinding binding)
    {
        byte result = WriteCs(() => _device.SetCsBinding(slot, binding), () => _device.GetCsBinding(slot),
                              b => _csBindings[slot] = b, binding.Clone());
        // Applying a new aux output sets its live state to the boot values, and
        // removing one zeroes it, with no notification for either.
        RefreshCsAux();
        return result;
    }

    /// <summary>Write a slot name. Empty string clears it.</summary>
    public byte SetCsName(int slot, string name) =>
        WriteCs(() => _device.SetCsName(slot, name), () => _device.GetCsName(slot),
                n => _csNames[slot] = n, ChannelNameLimit.Fit(name));

    /// <summary>Write an IR command sub-slot and re-read it.</summary>
    public byte SetCsIrCommand(int sub, IrCommand cmd) =>
        WriteCs(() => _device.SetCsIrCommand(sub, cmd), () => _device.GetCsIrCommand(sub),
                c => _csIrCommands[sub] = c, cmd.Clone());

    /// <summary>Re-read the live panel state (came up / starting / not responding,
    /// the page on screen, the I2C abort count). False if the device didn't answer,
    /// so a caller polling the on-screen page can give up rather than keep polling
    /// a device that has gone.</summary>
    public bool RefreshCsDisplayStatus()
    {
        if (!CsDisplaySupported || !IsDeviceConnected) return false;
        var st = _device.GetCsDisplayStatus();
        if (st == null) return false;
        _csDisplayStatus = st;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(CsDisplayStatus)));
        return true;
    }

    /// <summary>Re-read the display config, its whole page table and the panel
    /// state. The firmware seeds a fresh page table (volume, preset, input source,
    /// sample rate) the first time a display attaches, so what the app holds is out
    /// of date the moment a display binding is applied — and the panel's state
    /// moves when one is removed. False when they could not all be read.</summary>
    public bool RefreshCsDisplay()
    {
        if (!CsDisplaySupported) return false;
        lock (_csWriteLock)
        {
            if (_csGeneration is not { } generation || generation != _device.Generation) return false;
            var read = _device.GetCsDisplayCfg();
            var pages = new CsDisplayPage?[CsDisplayPageCount];
            for (int i = 0; read != null && i < pages.Length; i++)
                pages[i] = _device.GetCsDisplayPage(i) ?? _device.GetCsDisplayPage(i);
            if (_device.Generation != generation) return false;
            if (read == null || pages.Any(p => p == null))
            {
                MarkCsUnread(generation);
                PublishCsReload(true);
                return false;
            }
            _csDisplayCfg = read.Cfg;
            for (int i = 0; i < pages.Length; i++) _csDisplayPages[i] = pages[i]!;
            _csDisplayStatus = _device.GetCsDisplayStatus() ?? _csDisplayStatus;
        }
        _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(CsDisplayCfg));
            OnPropertyChanged(nameof(CsDisplayStatus));
        });
        return true;
    }

    /// <summary>Write the display config and re-read it.</summary>
    public byte SetCsDisplayCfg(CsDisplayCfg cfg)
    {
        byte result = WriteCs(() => _device.SetCsDisplayCfg(cfg), () => _device.GetCsDisplayCfg()?.Cfg,
                              c => _csDisplayCfg = c, cfg.Clone());
        RefreshCsDisplayStatus();
        PublishDisplayResult(result);
        return result;
    }

    /// <summary>Write one display page; an all-zero record clears the slot.
    /// Re-reads the page the device actually kept.</summary>
    public byte SetCsDisplayPage(int index, CsDisplayPage page)
    {
        if (index < 0 || index >= _csDisplayPages.Length)
            return DSPiConsole.Core.Models.CsStatus.InvalidPage;
        byte result = WriteCs(() => _device.SetCsDisplayPage(index, page), () => _device.GetCsDisplayPage(index),
                              p => _csDisplayPages[index] = p, page.Clone());
        RefreshCsDisplayStatus();
        PublishDisplayResult(result);
        return result;
    }

    private void PublishDisplayResult(byte result) =>
        _dispatcher.TryEnqueue(() =>
        {
            CsDisplayLastStatus = result;
            OnPropertyChanged(nameof(CsDisplayCfg));
        });

    /// <summary>Re-read the macro status packet (per-slot validity, the running
    /// macro). False if the device didn't answer — a caller
    /// polling macro progress uses that to give up rather than poll a dead or
    /// unplugged device forever.</summary>
    public bool RefreshCsExtStatus()
    {
        if (!CsMacrosSupported || !IsDeviceConnected) return false;
        var ext = _device.GetCsExtStatus();
        if (ext == null) return false;
        _csExtStatus = ext;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(CsExtStatus)));
        return true;
    }

    /// <summary>
    /// Write a whole automation. Steps go over one at a time, so nothing may run them
    /// while they are half written: a run in progress is cancelled, and a trigger
    /// that could start one is switched off for the duration. The changed steps go
    /// first, then the header with the final step count, then the trigger. A refused
    /// edit puts the old macro and its trigger back. A trigger the device cannot use
    /// starts nothing, and stays as it is. A null <paramref name="start"/> keeps the
    /// trigger the device holds, which a removed macro loses.
    /// </summary>
    public byte SetCsMacro(int idx, CsMacro macro, CsAutoTrigger? start = null)
    {
        const byte ok = DSPiConsole.Core.Models.CsStatus.Success;
        const byte failed = DSPiConsole.Core.Models.CsStatus.TransferFailed;
        lock (_csWriteLock)
        {
            if (_csGeneration is not { } generation || generation != _device.Generation) return failed;
            // What the device holds now, which another controller may have changed.
            if (_device.GetCsMacro(idx) is not { } live) return failed;
            var trigger = new CsAutoTrigger();
            if (CsAutomationsSupported)
            {
                if (_device.GetCsAutoTrigger(idx) is not { } held) return failed;
                trigger = held;
            }
            var next = start ?? (macro.IsConfigured ? trigger : new CsAutoTrigger());
            using var edit = BeginControlsEdit();

            byte result = ok;
            // Over Wi-Fi the trigger could not be switched on (again). Switching it off is fine.
            if (next.IsEnabled && _device.IsOverWifi
                && macro.Steps.Take(macro.StepCount).Any(s => CsNounInfo.UsbOnly(s.Noun)))
                return DSPiConsole.Core.Models.CsStatus.WiredOnly;
            if (macro.WireEquals(live))
            {
                if (!next.WireEquals(trigger)) result = _device.SetCsAutoTrigger(idx, next);
            }
            else
            {
                bool paused = false;
                if (trigger.IsEnabled)
                {
                    var off = trigger.Clone();
                    off.Flags &= ~CsAutoFlags.Enabled;
                    result = _device.SetCsAutoTrigger(idx, off);
                    if (result == ok) paused = true;
                    else if (result is not (failed or DSPiConsole.Core.Models.CsStatus.Pending
                             or DSPiConsole.Core.Models.CsStatus.Busy or DSPiConsole.Core.Models.CsStatus.WiredOnly))
                        result = ok;
                    else if (_device.Generation == generation)
                        _device.SetCsAutoTrigger(idx, trigger);   // the switch-off may still have landed
                }
                if (result == ok)
                {
                    if (_device.GetCsExtStatus() is { } run && run.MacroRunning == idx) _device.CsMacroCancel();
                    result = WriteCsMacroOver(idx, macro, live, generation);
                    bool started = result == ok && (paused || !next.WireEquals(trigger)) && _device.Generation == generation;
                    if (started) result = _device.SetCsAutoTrigger(idx, next);
                    if (result != ok && _device.Generation == generation && _device.GetCsMacro(idx) is { } partial
                        && WriteCsMacroOver(idx, live, partial, generation) == ok && (paused || started)
                        && _device.Generation == generation)
                        _device.SetCsAutoTrigger(idx, trigger);
                }
            }

            if (_device.Generation != generation) return failed;
            var read = _device.GetCsMacro(idx) ?? _device.GetCsMacro(idx);
            var readTrigger = CsAutomationsSupported ? _device.GetCsAutoTrigger(idx) ?? _device.GetCsAutoTrigger(idx) : trigger;
            if (read != null && readTrigger != null) (_csMacros[idx], _csTriggers[idx]) = (read, readTrigger);
            else
            {
                MarkCsUnread(generation);
                PublishCsReload(true);
            }
            RefreshCsStatus();
            RefreshCsExtStatus();
            RefreshCsAutoStatus();
            return result;
        }
    }

    /// <summary>The records of <paramref name="macro"/> that differ from
    /// <paramref name="live"/>, steps before the header. Steps past the new count are
    /// cleared, so shortening a macro leaves no stale tail behind. The first failure
    /// stops the write and is returned.</summary>
    private byte WriteCsMacroOver(int idx, CsMacro macro, CsMacro live, ulong generation)
    {
        var empty = new CsMacroStep();
        for (int s = 0; s < CsMacroStepMax; s++)
        {
            var step = s < macro.StepCount ? macro.Steps[s] : empty;
            if (step.WireEquals(live.Steps[s])) continue;
            if (_device.Generation != generation) return DSPiConsole.Core.Models.CsStatus.TransferFailed;
            byte result = _device.SetCsMacroStep(idx, s, step);
            if (result != DSPiConsole.Core.Models.CsStatus.Success) return result;
        }
        if (macro.HeaderToBytes().AsSpan().SequenceEqual(live.HeaderToBytes()))
            return DSPiConsole.Core.Models.CsStatus.Success;
        return _device.Generation == generation
            ? _device.SetCsMacroHeader(idx, macro) : DSPiConsole.Core.Models.CsStatus.TransferFailed;
    }

    /// <summary>Run an automation on the device now. Returns why it would not, or
    /// Success.</summary>
    public byte CsMacroFire(int idx)
    {
        // A rejected run writes the shared LastStatus/LastSlot pair, so it queues
        // behind any deferred write that is still polling for its own verdict.
        lock (_csWriteLock)
        {
            byte result = _device.CsMacroFire(idx);
            RefreshCsStatus();
            RefreshCsExtStatus();
            return result;
        }
    }

    /// <summary>Cancel the running macro. Steps already dispatched stand.</summary>
    public void CsMacroCancel()
    {
        lock (_csWriteLock)
        {
            _device.CsMacroCancel();
            RefreshCsExtStatus();
        }
    }

    /// <summary>Display name for a binding's channel target, using the same
    /// user-editable names the sidebar shows (so a rename is reflected here).
    /// Falls back to a plain positional label if the firmware advertises a
    /// target the app's channel model doesn't cover.</summary>
    public string CsTargetLabel(CsTarget kind, int index)
    {
        if (kind == CsTarget.Aux) return CsAuxName(index);
        var ch = CsTargetChannel(kind, index);
        if (ch != null) return GetChannelName(ch);
        return kind switch
        {
            CsTarget.InputCh => $"Input {index + 1}",
            CsTarget.OutputCh => $"Output {index + 1}",
            CsTarget.Aux => $"Aux {index + 1}",
            _ => $"Channel {index + 1}",
        };
    }

    /// <summary>Display name for an automation — its user-set name, or a positional
    /// fallback while it is unnamed.</summary>
    public string CsMacroLabel(int idx)
    {
        if (idx < 0 || idx >= _csMacros.Length) return $"Automation {idx + 1}";
        var name = _csMacros[idx].Name;
        return string.IsNullOrWhiteSpace(name) ? $"Automation {idx + 1}" : name;
    }

    /// <summary>The names of the channels a record acts on, short enough for a
    /// summary: "Out 1, Out 2", "All Outputs", "5 Channels".</summary>
    public string CsTargetsLabel(int noun, ushort targets, int band) =>
        CsNounDescFor(noun) is { IsTargeted: true } nd
            ? CsLayout.Summary(targets, nd, noun, band, t => CsTargetLabel(nd.TargetKind, t)) : "";

    /// <summary>What one display page shows: the title the user gave it, else the
    /// item's name, prefixed by its channels when it has any.</summary>
    public string CsDisplayPageSummary(CsDisplayPage page)
    {
        if (!page.IsActive) return "Empty";
        if (page.Label.Length > 0 && CsPageLabel.DrawsTitle(page.Noun)) return page.Label;
        string noun = CsNounInfo.Name(page.Noun);
        var nd = CsNounDescFor(page.Noun);
        if (nd == null || !nd.IsTargeted) return noun;
        string where = CsTargetsLabel(page.Noun, page.Targets, page.Index);
        // A filter page names its band too: "Out 1 PEQ 3 Gain".
        return nd.HasBand ? $"{where} {CsNounInfo.BandName(page.Index)} {noun}" : $"{where} {noun}";
    }

    /// <summary>The app channel a CS target addresses, or null if out of range.
    /// INPUT_CH indexes the wire input region, OUTPUT_CH the output position, and
    /// DSP_CH / DSP_BAND the unified channel space (inputs then outputs).</summary>
    private Channel? CsTargetChannel(CsTarget kind, int index)
    {
        if (index < 0) return null;
        return kind switch
        {
            CsTarget.InputCh => index < Channel.AllInputs.Count ? Channel.AllInputs[index] : null,
            CsTarget.OutputCh => index < ActiveOutputs.Count ? ActiveOutputs[index] : null,
            CsTarget.DspCh or CsTarget.DspBand =>
                ChannelForAppId(ChannelMap.WireToApp(index, _device.NumInputChannels)),
            _ => null,
        };
    }

    /// <summary>App channel id → its <see cref="Channel"/>. Outputs resolve through
    /// <see cref="ActiveOutputs"/>, so an output the board lacks resolves to nothing.</summary>
    private Channel? ChannelForAppId(int appId)
    {
        if (appId < 0) return null;
        if (appId < ChannelMap.AppInputCount) return Channel.AllInputs[appId];
        if (appId >= ChannelMap.ExtraInputFirstId)
        {
            int i = ChannelMap.AppInputCount + (appId - ChannelMap.ExtraInputFirstId);
            return i < Channel.AllInputs.Count ? Channel.AllInputs[i] : null;
        }
        int pos = appId - ChannelMap.AppInputCount;
        return pos < ActiveOutputs.Count ? ActiveOutputs[pos] : null;
    }

    /// <summary>Arm IR learn (10 s window). Returns why it would not, or Success.</summary>
    public byte CsIrLearnArm() => _device.CsIrLearnArm();

    /// <summary>Cancel a pending IR learn.</summary>
    public void CsIrLearnCancel() => _device.CsIrLearnCancel();

    /// <summary>Poll the IR-learn result.</summary>
    public CsIrLearnResult? CsIrLearnRead() => _device.CsIrLearnRead();
}
