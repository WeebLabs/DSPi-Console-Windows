using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests.Live;

public sealed partial class LiveCommandSweepTests
{
    // ── Flash pass ──

    private readonly HashSet<ushort> _flashOK = new();

    /// <summary>A flash write through an app call, then a raw readback.</summary>
    private bool FlashCheck(string label, VendorCommand c, ushort addr, byte[] want, Action act)
    {
        act();
        var got = ReadUntil(c, addr, want, 3);
        if (!Same(got, want))
        {
            Fail($"{label}: {Name(c)} reads {Hex(got)}, expected {Hex(want)}");
            return false;
        }
        _flashOK.Add(c.Id);
        return true;
    }

    /// <summary>Every live Control Surfaces record the app can write back.</summary>
    private List<(VendorCommand Command, ushort Address, byte[]? Data)> CsRecords()
    {
        var keys = new List<(VendorCommand, ushort)> { (VC.CS.DISPLAY_CONFIG, 0) };
        foreach (var i in Range(CsLimits.MaxMacros)) { keys.Add((VC.CS.GROUP, i)); keys.Add((VC.CS.MACRO, i)); }
        foreach (var i in Range(CsLimits.MaxBindings)) { keys.Add((VC.CS.BINDING, i)); keys.Add((VC.CS.SLOT_NAME, i)); }
        foreach (var i in Range(CsLimits.MaxIrCommands)) keys.Add((VC.CS.IR_CMD, i));
        foreach (var i in Range(CsLimits.MaxDisplayPages)) keys.Add((VC.CS.DISPLAY_PAGE, i));
        return keys.Select(k => (k.Item1, k.Item2, ReadData(k.Item1, k.Item2))).ToList();
    }

    private bool? CsDirty() => ReadData(VC.CS.STATUS) is { } s ? s.Length > 3 && s[3] != 0 : null;

    /// <summary>Revert and save while Control Surfaces holds unsaved live edits:
    /// take the live records, revert (the stored config comes back, dirty
    /// clears), save (rewrites what is already stored), then put every live
    /// record back through the app's own setters so the edits survive.</summary>
    private void CsRevertSaveKeepingLiveEdits()
    {
        var live = CsRecords();
        byte status = _d.CsRevert();
        var stored = CsRecords();
        var differing = live.Zip(stored).Where(z => !Same(z.First.Data, z.Second.Data)
            && !(z.First.Data == null && z.Second.Data == null)).Select(z => z.First).ToList();
        if (status == CsStatus.Success && CsDirty() == false)
        {
            _flashOK.Add(VC.CS.REVERT.Id);
            Log($"  CS.REVERT: dirty cleared, {differing.Count} live records differed from the stored ones");
        }
        else Fail($"CsRevert: status {status}, dirty {CsDirty()}");
        status = _d.CsSave();
        if (status == CsStatus.Success && CsDirty() == false
            && CsRecords().Select(r => Hex(r.Data)).SequenceEqual(stored.Select(r => Hex(r.Data))))
            _flashOK.Add(VC.CS.SAVE.Id);
        else Fail($"CsSave of the stored config: status {status}");

        // Groups and macros first: bindings may refer to them.
        var order = new[] { VC.CS.GROUP, VC.CS.MACRO, VC.CS.DISPLAY_CONFIG, VC.CS.DISPLAY_PAGE, VC.CS.BINDING, VC.CS.SLOT_NAME, VC.CS.IR_CMD };
        foreach (var cmd in order)
        {
            foreach (var rec in differing.Where(r => r.Command == cmd))
            {
                if (rec.Data is not { } d) continue;
                int i = rec.Address;
                if (cmd == VC.CS.GROUP && CsGroup.FromBytes(d) is { } g) _d.SetCsGroup(i, g);
                else if (cmd == VC.CS.MACRO && CsMacro.FromBytes(d) is { } m) WriteMacro(i, m);
                else if (cmd == VC.CS.DISPLAY_CONFIG && CsDisplayCfg.FromBytes(d, 0) is { } c) _d.SetCsDisplayCfg(c);
                else if (cmd == VC.CS.DISPLAY_PAGE && CsDisplayPage.FromBytes(d) is { } pg) _d.SetCsDisplayPage(i, pg);
                else if (cmd == VC.CS.BINDING && CsBinding.FromBytes(d) is { } b) _d.SetCsBinding(i, b);
                else if (cmd == VC.CS.SLOT_NAME) _d.SetCsName(i, Str(d) ?? "");
                else if (cmd == VC.CS.IR_CMD && IrCommand.FromBytes(d) is { } ir) _d.SetCsIrCommand(i, ir);
            }
        }
        var back = new List<string>();
        foreach (var rec in differing)
        {
            var now = ReadUntil(rec.Command, rec.Address, rec.Data ?? Array.Empty<byte>(), 2);
            if (Same(now, rec.Data)) _appSetOK.Add(rec.Command.Id);
            else back.Add($"{Name(rec.Command)}@{rec.Address}: {Hex(now)} want {Hex(rec.Data)}");
        }
        // Safety net: whatever the app failed to put back is written raw, so the
        // live edits survive even when the test has found a bug.
        foreach (var rec in differing)
        {
            if (rec.Data is not { } d || Same(ReadData(rec.Command, rec.Address), d)) continue;
            WriteRecord(rec.Command, rec.Address, d);
        }
        if (back.Count > 0) Fail($"live CS records not restored by the app: {string.Join("; ", back)}");
        if (differing.Count > 0 && CsDirty() != true) Fail("the restored live edits do not read as unsaved again");
        Log($"  CS live edits restored through the app: {differing.Count - back.Count} of {differing.Count}"
            + (back.Count == 0 ? "" : $"; NOT restored: {string.Join("; ", back)}"));
    }

    private byte[]? Directory_() => ReadData(VC.STORE.DIRECTORY);
    private static ushort Occupied(byte[]? dir) => dir is { Length: >= 2 } ? BitConverter.ToUInt16(dir, 0) : (ushort)0;

    /// <summary>Waits for a deferred preset save or delete to show in the directory.</summary>
    private bool WaitForSlot(int slot, bool occupied)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (((Occupied(Directory_()) & (1 << slot)) != 0) == occupied) return true;
            Thread.Sleep(50);
        }
        return false;
    }


    // ── Flash backup and restore ──

    /// <summary>
    /// Everything the flash pass needs to put a board back: the image, every
    /// settable value it can read (names, directory settings, CS records, the
    /// device-wide IO the image does not carry in independent mode, the radio's
    /// stored switches), the active slot, the scratch slot it will use and the
    /// directory. Written to a new, timestamped file before the pass changes
    /// anything, and read back by <see cref="RestoreFlashBackup"/>.
    /// </summary>
    private sealed class FlashBackup
    {
        public string Serial = "";
        public int Active = 0xFF;
        public int Scratch = -1;
        public byte[] Directory = Array.Empty<byte>();
        public bool CsClean;
        public bool RadioFitted;
        public List<(VendorCommand Command, ushort Address, byte[] Data)> Records = new();

        public ushort Occupied => Directory.Length >= 2 ? BitConverter.ToUInt16(Directory, 0) : (ushort)0;
        public byte[]? Image => Records.Where(r => r.Command == VC.STORE.ALL_PARAMS).Select(r => r.Data).FirstOrDefault();
        public byte[]? Record(VendorCommand c, ushort a = 0) =>
            Records.Where(r => r.Command == c && r.Address == a).Select(r => r.Data).FirstOrDefault();

        /// <summary>Writes a new file; never replaces an existing one.</summary>
        public void Save(string path)
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var w = new StreamWriter(file);
            w.WriteLine($"# DSPi Console live flash sweep backup. Restore with {LiveSweep.FlashRestore}=<this file>.");
            w.WriteLine($"serial {Serial}");
            w.WriteLine($"active {Active}");
            w.WriteLine($"scratch {Scratch}");
            w.WriteLine($"directory {Convert.ToHexString(Directory)}");
            w.WriteLine($"csclean {(CsClean ? 1 : 0)}");
            w.WriteLine($"radio {(RadioFitted ? 1 : 0)}");
            foreach (var r in Records)
                w.WriteLine($"rec {r.Command.Id:X4} {r.Address} {Convert.ToHexString(r.Data)}");
        }

        public static FlashBackup Load(string path)
        {
            var b = new FlashBackup();
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var parts = line.Split(' ');
                string Arg(int i) => parts.Length > i ? parts[i] : "";
                switch (parts[0])
                {
                    case "serial": b.Serial = Arg(1); break;
                    case "active": b.Active = int.Parse(Arg(1)); break;
                    case "scratch": b.Scratch = int.Parse(Arg(1)); break;
                    case "directory": b.Directory = Convert.FromHexString(Arg(1)); break;
                    case "csclean": b.CsClean = Arg(1) == "1"; break;
                    case "radio": b.RadioFitted = Arg(1) == "1"; break;
                    case "rec":
                        b.Records.Add((new VendorCommand(ushort.Parse(Arg(1), System.Globalization.NumberStyles.HexNumber)),
                            ushort.Parse(Arg(2)), Convert.FromHexString(Arg(3))));
                        break;
                    default: throw new FormatException($"{path}: unknown line '{line}'");
                }
            }
            if (b.Image == null) throw new FormatException($"{path}: no STORE.ALL_PARAMS record");
            return b;
        }
    }

    private static readonly VendorCommand[] RadioConfigs = { VC.RADIO.CTRL_CONFIG, VC.RADIO.AIRPLAY_CONFIG, VC.RADIO.BT_CONFIG };

    /// <summary>The part of a reply that a write sets. The radio configs carry
    /// live state and pending flags next to the stored switch; only the stored
    /// part is compared and written back.</summary>
    private static byte[] Stored(VendorCommand c, byte[] d)
    {
        if (c == VC.RADIO.CTRL_CONFIG && d.Length >= 4) return new[] { d[0], d[2], d[3] };
        if ((c == VC.RADIO.AIRPLAY_CONFIG || c == VC.RADIO.BT_CONFIG) && d.Length >= 1) return new[] { d[0] };
        return d;
    }

    private bool StoredSame(VendorCommand c, ushort a, byte[] want) =>
        ReadData(c, a) is { } now && Same(Stored(c, now), Stored(c, want));

    /// <summary>Until no radio settings write is queued (RADIO.WIFI_STATUS write
    /// pending clear, and each config's own queued flag clear), as
    /// DspDevice.Radio waits after its writes.</summary>
    private bool WaitRadioIdle(double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            bool idle = _d.Get(VC.RADIO.WIFI_STATUS, 0, WifiStatus.Length, out var w) == LinkStatus.Ok
                && WifiStatus.FromReply(w) is { WritePending: false };
            if (idle && Implemented(VC.RADIO.CTRL_CONFIG, set: false))
                idle = ReadData(VC.RADIO.CTRL_CONFIG) is { Length: > 1 } c && (c[1] & 0x02) == 0;
            if (idle && Implemented(VC.RADIO.AIRPLAY_CONFIG, set: false))
                idle = ReadData(VC.RADIO.AIRPLAY_CONFIG) is { Length: > 1 } a && (a[1] & 0x01) == 0;
            if (idle && Implemented(VC.RADIO.BT_CONFIG, set: false))
                idle = ReadData(VC.RADIO.BT_CONFIG) is { Length: > 1 } b && (b[1] & 0x01) == 0;
            if (idle) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>A radio config SET, retried while the radio store is busy, then
    /// waited on until the flash write has landed.</summary>
    private LinkStatus RadioWrite(VendorCommand c, byte[] stored)
    {
        var payload = c == VC.RADIO.CTRL_CONFIG ? new byte[] { stored[0], 0, stored[2], stored[3] } : new[] { stored[0] };
        var status = LinkStatus.VcBusy;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            status = _d.SetAndWait(c, 0, payload);
            if (status is not (LinkStatus.VcBusy or LinkStatus.Busy)) break;
            Thread.Sleep(100);
        }
        if (!WaitRadioIdle()) Fail($"{Name(c)}: radio write still pending after 10 s");
        return status;
    }

    /// <summary>Puts the radio's stored switches (wireless control, AirPlay,
    /// Bluetooth) back after a factory reset turned them off. Returns what is
    /// still different.</summary>
    private List<string> RestoreRadio(FlashBackup b)
    {
        var left = new List<string>();
        if (!b.RadioFitted) return left;
        WaitRadioIdle();
        foreach (var c in RadioConfigs)
        {
            if (b.Record(c) is not { } want || StoredSame(c, 0, want)) continue;
            var status = RadioWrite(c, want);
            if (!StoredSame(c, 0, want))
                left.Add($"{Name(c)}: {Hex(ReadData(c))}, was {Hex(want)} ({status})");
        }
        return left;
    }

    /// <summary>Saved master volume is GET-only: set the live volume to it,
    /// save, then put the live volume back.</summary>
    private void RestoreSavedMasterVolume(byte[] saved)
    {
        if (Same(ReadData(VC.ROUTE.MASTER_VOLUME_SAVED), saved)) return;
        var live = ReadData(VC.ROUTE.MASTER_VOLUME);
        _d.SetAndWait(VC.ROUTE.MASTER_VOLUME, 0, saved);
        ReadUntil(VC.ROUTE.MASTER_VOLUME, 0, saved);
        _d.SetAndWait(VC.ROUTE.MASTER_VOLUME_SAVE);
        ReadUntil(VC.ROUTE.MASTER_VOLUME_SAVED, 0, saved, 3);
        if (live != null) _d.SetAndWait(VC.ROUTE.MASTER_VOLUME, 0, live);
    }

    /// <summary>Writes back every backed-up settable record that differs, in
    /// rounds (pins wait on each other). Returns what is still different.</summary>
    private List<string> RestoreRecords(FlashBackup b)
    {
        var settable = b.Records.Where(r => r.Command != VC.STORE.ALL_PARAMS && !RadioConfigs.Contains(r.Command)
            && VendorCommandRegistry.Info(r.Command) is { HasSet: true }).ToList();
        for (int round = 0; round < 4; round++)
        {
            var off = settable.Where(r => !StoredSame(r.Command, r.Address, r.Data)).ToList();
            if (off.Count == 0) break;
            if (round == 0) Log($"  {off.Count} value(s) differ from the backup, written back: "
                + string.Join(", ", off.Take(30).Select(r => $"{Name(r.Command)}@{r.Address}")));
            foreach (var r in off) WriteRecord(r.Command, r.Address, r.Data);
            Settle();
            foreach (var r in off) ReadUntil(r.Command, r.Address, r.Data, 0.5);
        }
        return settable.Where(r => !StoredSame(r.Command, r.Address, r.Data))
            .Select(r => $"{Name(r.Command)}@{r.Address}: {Hex(ReadData(r.Command, r.Address))}, was {Hex(r.Data)}").ToList();
    }

    private bool WaitActive(int slot, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadData(VC.STORE.PRESET_ACTIVE) is { Length: > 0 } a && a[0] == slot) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>
    /// Puts the board back to the backup, whatever state a flash pass left it
    /// in: stops the generator, deletes the scratch preset if it is still
    /// there, restores the radio switches and the saved master volume, loads
    /// the starting active slot (an empty one loads the defaults, which the
    /// image then overwrites), writes the image, then every record the image
    /// does not carry (in independent IO mode it carries no pins, limiter,
    /// AC-3 or spatializer), and reverts Control Surfaces when it was clean.
    /// Idempotent: on a board already back it writes nothing.
    /// </summary>
    private void RestoreFlashState(FlashBackup b)
    {
        Log("");
        Log("== Restore");
        if (Implemented(VC.MEAS.SIGGEN_STOP_NOW, set: true)) _d.SiggenControl(SiggenControl.StopNow);
        if (Implemented(VC.CS.IR_LEARN_CANCEL, set: true)) _d.SetAndWait(VC.CS.IR_LEARN_CANCEL);
        if (b.Scratch >= 0 && (b.Occupied & (1 << b.Scratch)) == 0 && (Occupied(Directory_()) & (1 << b.Scratch)) != 0)
        {
            byte del = _d.DeletePreset(b.Scratch);
            Log($"  scratch preset {b.Scratch} was still saved: deleted ({del})");
            if (!WaitForSlot(b.Scratch, occupied: false)) Fail($"scratch preset {b.Scratch} could not be deleted");
        }
        foreach (var r in RestoreRadio(b)) Fail($"radio not restored: {r}");
        if (b.Record(VC.ROUTE.MASTER_VOLUME_SAVED) is { } saved) RestoreSavedMasterVolume(saved);
        if (b.Active < 10 && ReadData(VC.STORE.PRESET_ACTIVE) is { Length: > 0 } act && act[0] != b.Active)
        {
            byte load = _d.LoadPreset(b.Active);
            Log($"  active slot {act[0]}, loading {b.Active} back ({load}{((b.Occupied & (1 << b.Active)) == 0 ? ", an empty slot: defaults" : "")})");
            if (!WaitActive(b.Active)) Fail($"loading the starting slot {b.Active} did not make it active");
        }
        if (b.Image is { } image && !Same(ReadData(VC.STORE.ALL_PARAMS), image))
        {
            var put = _d.SetAndWait(VC.STORE.ALL_PARAMS, 0, image);
            ReadUntil(VC.STORE.ALL_PARAMS, 0, image, 3);
            Log($"  starting image written back ({put})");
        }
        var left = RestoreRecords(b);
        if (b.CsClean && CsDirty() == true)
        {
            // Clean at the start: the stored config is the starting one.
            _d.CsRevert();
            Settle();
        }
        if (left.Count > 0) Log($"  still different after the restore: {string.Join("; ", left)}");
    }

    /// <summary>Everything in the backup must read back: image, records,
    /// directory, active slot.</summary>
    private void VerifyFlashState(FlashBackup b)
    {
        var image = b.Image!;
        var now = ReadUntil(VC.STORE.ALL_PARAMS, 0, image, 3);
        var diffs = now == null ? new List<int>() : Enumerable.Range(0, Math.Min(image.Length, now.Length)).Where(i => image[i] != now[i]).ToList();
        bool imageOK = now?.Length == image.Length && diffs.Count == 0;
        if (!imageOK) Fail($"ALL_PARAMS differs at {string.Join(", ", diffs.Take(40))}");
        var dir = Directory_();
        if (!Same(dir, b.Directory)) Fail($"STORE.DIRECTORY: {Hex(dir)}, was {Hex(b.Directory)}");
        var active = ReadData(VC.STORE.PRESET_ACTIVE);
        if (active is not { Length: > 0 } || active[0] != b.Active) Fail($"active preset {Hex(active)}, was {b.Active}");
        var changed = b.Records.Where(r => r.Command != VC.STORE.ALL_PARAMS && !StoredSame(r.Command, r.Address, r.Data))
            .Select(r => $"{Name(r.Command)}@{r.Address}: {Hex(r.Data)} -> {Hex(ReadData(r.Command, r.Address))}").ToList();
        if (changed.Count > 0) Fail($"settings changed: {string.Join("; ", changed)}");
        Log($"Final: image {(imageOK ? "identical" : "DIFFERS")}, directory {(Same(dir, b.Directory) ? "identical" : "DIFFERS")}, "
            + $"active {Hex(active)}, {b.Records.Count - 1 - changed.Count} of {b.Records.Count - 1} backed-up values as at the start");
    }

    /// <summary>Reads everything <see cref="FlashBackup"/> holds. Needs
    /// <see cref="PrepareAddresses"/> first.</summary>
    private FlashBackup SnapshotFlash(string serial, byte active, int scratch, byte[] dir, bool radioFitted, out bool radioReadable)
    {
        var b = new FlashBackup
        {
            Serial = serial, Active = active, Scratch = scratch, Directory = dir, RadioFitted = radioFitted,
            CsClean = CsDirty() == false,
        };
        var keys = new List<(VendorCommand, ushort)> { (VC.STORE.ALL_PARAMS, 0) };
        void All(VendorCommand c)
        {
            if (VendorCommandRegistry.Info(c) is { } info && Implemented(c, set: false))
                keys.AddRange(Addresses(info).Select(a => (c, a)));
        }
        // Every value the identity sweep can write back: this is what holds the
        // device-wide IO (pins, output types, limiter, AC-3, spatializer) that
        // the image does not restore in independent IO mode.
        foreach (var info in VendorCommandRegistry.All.Where(i => IdentityEligible(i) && Implemented(i.Command, set: true)
                     && Implemented(i.Command, set: false)))
            All(info.Command);
        // The flash-backed settings and records the pass writes or a factory
        // reset or preset load could touch.
        foreach (var c in new[]
                 {
                     VC.SYS.DEVICE_NAME, VC.INPUT.SOURCE_NAME, VC.STORE.PRESET_NAME, VC.ROUTE.CHANNEL_NAME,
                     VC.STORE.STARTUP, VC.STORE.OUTPUT_CONFIG_MODE, VC.ROUTE.MASTER_VOLUME_MODE, VC.OUTPUT.LATENCY,
                     VC.OUTPUT.DAC_MUTE_CONFIG, VC.XPORT.UART_CONFIG, VC.XPORT.I2C_CONFIG, VC.MEAS.RTA_CONFIG, VC.MEAS.SIGGEN_CONFIG,
                     VC.CS.DISPLAY_CONFIG, VC.CS.GROUP, VC.CS.MACRO, VC.CS.BINDING, VC.CS.SLOT_NAME, VC.CS.IR_CMD, VC.CS.DISPLAY_PAGE,
                     VC.ROUTE.MASTER_VOLUME_SAVED, VC.ROUTE.MASTER_VOLUME,
                 })
            All(c);
        radioReadable = true;
        if (radioFitted)
            foreach (var c in RadioConfigs.Where(c => Implemented(c, set: false)))
            {
                if (ReadData(c) is { Length: >= 4 }) keys.Add((c, 0));
                else radioReadable = false;
            }
        var seen = new HashSet<(ushort, ushort)>();
        foreach (var (c, a) in keys)
            if (seen.Add((c.Id, a)) && ReadData(c, a) is { } data)
                b.Records.Add((c, a, data));
        return b;
    }

    /// <summary>A new file in the temp folder, named for the board and the
    /// time; never one that already exists.</summary>
    private static string BackupPath(string serial)
    {
        var safe = string.Concat(serial.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        var stem = Path.Combine(Path.GetTempPath(), $"dspi-flash-sweep-backup-{safe}-{DateTime.Now:yyyyMMdd-HHmmss}");
        for (int n = 1; ; n++)
        {
            var path = n == 1 ? stem + ".txt" : $"{stem}-{n}.txt";
            if (!File.Exists(path)) return path;
        }
    }

    /// <summary>A loudness reference the board does not hold now, nor in
    /// <paramref name="avoid"/>, nor the factory value: written before a reset or
    /// a load, it proves the main loop has applied it once it is gone.</summary>
    private static float Marker(params float?[] avoid) =>
        new[] { 75f, 80f, 95f, 70f }.First(m => m != 87f && !avoid.Contains(m));

    /// <summary>Re-reads until the read no longer equals <paramref name="from"/>.</summary>
    private bool WaitChanged(VendorCommand c, byte[] from, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadData(c) is { } now && !Same(now, from)) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>
    /// The commands the plain sweep never sends: flash writes, presets, factory
    /// reset, the generator and the CS save/revert/learn/fire actions. Opt-in on
    /// its own.
    ///
    /// <para>Before anything changes, a backup of the board's state (see
    /// <see cref="FlashBackup"/>) is written to a new timestamped file in the
    /// temp folder; without it the pass does not run. Everything after that is
    /// in a <c>try</c> whose <c>finally</c> restores from the backup, so an
    /// exception or failed step still leaves the board as it was; and if the
    /// process itself dies, <see cref="RestoreFlashBackup"/> replays the file.</para>
    ///
    /// <para>Speakers: every output is muted and the master volume set to its
    /// minimum first. A factory reset unmutes the outputs but keeps the master
    /// volume (flash_factory_reset leaves the ceiling), so the reset defaults
    /// (no crossovers) never play at level. Still, run it with no audio
    /// playing.</para>
    ///
    /// <para>It persists two things that were live: the IO config
    /// (OUTPUT_CONFIG_SAVE, sent once the starting IO is live again; in
    /// independent mode this stores any IO edits that were unsaved at the start)
    /// and, when Control Surfaces had no unsaved changes, the CS config
    /// (CS.SAVE, which then equals the stored one).</para>
    /// </summary>
    [LiveSweepFact(LiveSweep.FlashSweep, "writes flash: names, presets, factory reset, CS save; everything is put back")]
    public void FlashCommands()
    {
        using var board = LiveBoard.Open();
        _d = _local = board.Device;

        var bulk0 = ReadData(VC.STORE.ALL_PARAMS);
        var dir0 = Directory_();
        var activeRaw = ReadData(VC.STORE.PRESET_ACTIVE);
        if (bulk0 is not { Length: > 4 } || bulk0.Length != VendorCommandRegistry.Info(VC.STORE.ALL_PARAMS)?.GetLength.Bytes
            || dir0 == null || activeRaw is not { Length: > 0 })
        {
            Fail("could not snapshot the board");
            Finish("flash sweep");
            return;
        }
        TakeShape(bulk0);
        PrepareAddresses();
        byte active0 = activeRaw[0];
        string serial = board.Device.SelectedDeviceInfo?.Serial ?? "unknown";
        bool radioFitted = Implemented(VC.RADIO.PRESENCE, set: false) && ReadData(VC.RADIO.PRESENCE) is { Length: > 0 } pr && pr[0] == 0;
        // An empty slot can still hold a name, and a delete clears it, so prefer
        // an unnamed one and put the name back otherwise.
        var empties = Enumerable.Range(0, 10).Where(i => (Occupied(dir0) & (1 << i)) == 0).ToList();
        int? unnamed = empties.Cast<int?>().FirstOrDefault(i => ReadData(VC.STORE.PRESET_NAME, (ushort)i!.Value) is { Length: > 0 } n && n[0] == 0);
        int scratch = unnamed ?? (empties.Count > 0 ? empties[0] : -1);

        var backup = SnapshotFlash(serial, active0, scratch, dir0, radioFitted, out bool radioReadable);
        string backupPath;
        try
        {
            backupPath = BackupPath(serial);
            backup.Save(backupPath);
        }
        catch (Exception ex)
        {
            Fail($"could not write the backup ({ex.Message}); nothing was changed");
            Finish("flash sweep");
            return;
        }
        Log($"Flash pass on {serial}: active preset {active0}, directory {Hex(dir0)}, radio {(radioFitted ? "fitted" : "none")}");
        Log($"  backup of {backup.Records.Count} values written to {backupPath}");
        Log($"  if this run dies, restore with {LiveSweep.FlashRestore}={backupPath}");

        try
        {
            FlashSteps(backup, radioReadable);
        }
        catch (Exception ex)
        {
            Fail($"the flash pass stopped on an exception: {ex}");
        }
        finally
        {
            RestoreFlashState(backup);
        }
        VerifyFlashState(backup);
        Log($"Flash pass reached: {string.Join(", ", _flashOK.Select(id => Name(new VendorCommand(id))).Order())}");
        Finish("flash sweep", writeFile: true);
    }

    /// <summary>
    /// Writes a flash pass backup back to the board: set
    /// <c>DSPI_LIVE_FLASH_RESTORE</c> to the file the pass logged. Refuses a
    /// backup taken from another board (by serial). Same steps as the pass's own
    /// <c>finally</c>, then the same checks.
    /// </summary>
    [LiveSweepFact(LiveSweep.FlashRestore, "writes a flash pass backup back to the board", takesPath: true)]
    public void RestoreFlashBackup()
    {
        var path = LiveSweep.Value(LiveSweep.FlashRestore)!;
        var backup = FlashBackup.Load(path);
        using var board = LiveBoard.Open();
        _d = _local = board.Device;
        var serial = board.Device.SelectedDeviceInfo?.Serial;
        Log($"Restoring {path} (board {backup.Serial}, {backup.Records.Count} values) onto {serial}");
        if (!string.Equals(serial, backup.Serial, StringComparison.OrdinalIgnoreCase))
        {
            Fail($"the backup is from board {backup.Serial}, the open board is {serial}: nothing written "
                + $"(pick the board with {LiveSweep.SweepSerial})");
            Finish("flash restore");
            return;
        }
        TakeShape(backup.Image!);
        RestoreFlashState(backup);
        VerifyFlashState(backup);
        Finish("flash restore");
    }

    /// <summary>The flash pass's steps, between the backup and the restore.</summary>
    private void FlashSteps(FlashBackup backup, bool radioReadable)
    {
        var d = _d;
        var bulk0 = backup.Image!;
        int active0 = backup.Active;
        int scratch = backup.Scratch;

        // --- Speakers: everything muted, master volume at its minimum ---
        foreach (var o in Range(_shape.Outputs)) d.SetOutputMute(o, true);
        d.SetMasterVolume(-127f);
        var quiet = F32(-127f);
        ReadUntil(VC.ROUTE.MASTER_VOLUME, 0, quiet);
        Log("  outputs muted and master volume at -127 dB for the pass");

        var name0 = backup.Record(VC.SYS.DEVICE_NAME);
        var source0 = backup.Record(VC.INPUT.SOURCE_NAME, 1);
        var startup0 = backup.Record(VC.STORE.STARTUP);
        var ocm0 = backup.Record(VC.STORE.OUTPUT_CONFIG_MODE);
        var mvm0 = backup.Record(VC.ROUTE.MASTER_VOLUME_MODE);
        var latency0 = backup.Record(VC.OUTPUT.LATENCY);
        var mvSaved0 = backup.Record(VC.ROUTE.MASTER_VOLUME_SAVED);
        var siggen0 = backup.Record(VC.MEAS.SIGGEN_CONFIG);

        // --- Names and directory settings, each changed then put back ---
        Log("");
        Log("== Flash settings");
        if (name0 != null && FlashCheck("SetDeviceName", VC.SYS.DEVICE_NAME, 0, Name32("Sweep Bench"), () => d.SetDeviceName("Sweep Bench")))
            Restore(VC.SYS.DEVICE_NAME, 0, name0, "DEVICE_NAME");
        if (source0 != null && FlashCheck("SetInputSourceName", VC.INPUT.SOURCE_NAME, 1, Name32("Sweep Source"), () => d.SetInputSourceName(1, "Sweep Source")))
            Restore(VC.INPUT.SOURCE_NAME, 1, source0, "SOURCE_NAME");
        if (startup0 is { Length: 2 } s)
        {
            byte mode = (byte)(s[0] == 0 ? 1 : 0);
            if (FlashCheck("SetPresetStartup", VC.STORE.STARTUP, 0, new[] { mode, s[1] }, () => d.SetPresetStartup(mode, s[1])))
                Restore(VC.STORE.STARTUP, 0, s, "STARTUP");
        }
        if (ocm0 is { Length: > 0 })
        {
            byte other = (byte)(ocm0[0] == 1 ? 0 : 1);
            if (FlashCheck("SetOutputConfigMode", VC.STORE.OUTPUT_CONFIG_MODE, 0, U8(other), () => d.SetOutputConfigMode(other)))
                Restore(VC.STORE.OUTPUT_CONFIG_MODE, 0, ocm0, "OUTPUT_CONFIG_MODE");
        }
        if (mvm0 is { Length: > 0 })
        {
            byte other = (byte)(mvm0[0] == 1 ? 0 : 1);
            if (FlashCheck("SetMasterVolumeMode", VC.ROUTE.MASTER_VOLUME_MODE, 0, U8(other), () => d.SetMasterVolumeMode(other)))
                Restore(VC.ROUTE.MASTER_VOLUME_MODE, 0, mvm0, "MASTER_VOLUME_MODE");
        }
        if (latency0 is { Length: > 0 } && d.GetOutputLatencyStatus() is { } lst
            && d.GetOutputLatencyOptions(lst.OptionCount) is { } table
            && table.FirstOrDefault(x => x.Available && x.Id != latency0[0]) is { Available: true } otherOption)
        {
            if (FlashCheck("SetOutputLatency", VC.OUTPUT.LATENCY, 0, U8(otherOption.Id), () => d.SetOutputLatency(otherOption.Id)))
            {
                d.SetOutputLatency(latency0[0]);
                if (!Same(ReadUntil(VC.OUTPUT.LATENCY, 0, latency0, 4), latency0)) Fail("LATENCY restore");
            }
        }
        else Log("  SetOutputLatency: no second option to switch to");
        // DAC mute and the control interfaces drive GPIOs, so they get their own
        // value back, decoded and re-encoded by the app.
        if (ReadData(VC.OUTPUT.DAC_MUTE_CONFIG) is { } dacRaw && DacHwMuteConfig.TryParse(dacRaw) is { } dacCfg)
            FlashCheck("SetDacHwMute (own value)", VC.OUTPUT.DAC_MUTE_CONFIG, 0, dacRaw, () => d.SetDacHwMute(dacCfg));
        if (ReadData(VC.XPORT.UART_CONFIG) is { Length: > 0 } uartRaw && uartRaw[0] == 0 && UartCtrlConfig.FromBytes(uartRaw) is { } uartCfg)
        {
            // Off, so a new baud rate drives nothing.
            uint baud = uartCfg.Baud == 57600 ? 38400u : 57600u;
            var c = uartCfg.Clone();
            c.Baud = baud;
            if (FlashCheck("SetUartCtrlConfig (baud)", VC.XPORT.UART_CONFIG, 0, Edited(uartRaw, 4, U32(baud)), () => d.SetUartCtrlConfig(c)))
                Restore(VC.XPORT.UART_CONFIG, 0, uartRaw, "UART_CONFIG");
        }
        // A disabled config is zeroed by the firmware, so the timing fields only
        // stick while enabled. Enabled with no pin drives nothing.
        if (ReadData(VC.OUTPUT.DAC_MUTE_CONFIG) is { Length: > 0 } dacOff && dacOff[0] == 0)
        {
            var cfg = new DacHwMuteConfig { Enabled = true, ActiveLow = true, Pin = DacHwMuteConfig.PinNone, HoldMs = 150, ReleaseMs = 50 };
            var want = Cat(new byte[] { 1, 1, DacHwMuteConfig.PinNone, 0 }, U16(150), U16(50), new byte[8]);
            if (FlashCheck("SetDacHwMute (enabled, no pin)", VC.OUTPUT.DAC_MUTE_CONFIG, 0, want, () => d.SetDacHwMute(cfg)))
            {
                // Enabled, the test pulse is accepted (it has no pin to drive).
                byte pulse = d.TestDacHwMute();
                if (pulse == PinConfigResult.Success)
                {
                    _flashOK.Add(VC.OUTPUT.DAC_MUTE_TEST.Id);
                    Log("  OUTPUT.DAC_MUTE_TEST: accepted while enabled");
                }
                else Fail($"TestDacHwMute while enabled: status {pulse}");
                Thread.Sleep(1200);
                Restore(VC.OUTPUT.DAC_MUTE_CONFIG, 0, dacOff, "DAC_MUTE_CONFIG");
            }
        }
        if (ReadData(VC.XPORT.UART_CONFIG) is { } uart2 && UartCtrlConfig.FromBytes(uart2) is { } uartOwn)
            FlashCheck("SetUartCtrlConfig (own value)", VC.XPORT.UART_CONFIG, 0, uart2, () => d.SetUartCtrlConfig(uartOwn));
        if (ReadData(VC.XPORT.I2C_CONFIG) is { } i2cRaw && I2cCtrlConfig.FromBytes(i2cRaw) is { } i2cOwn)
            FlashCheck("SetI2cCtrlConfig (own value)", VC.XPORT.I2C_CONFIG, 0, i2cRaw, () => d.SetI2cCtrlConfig(i2cOwn));
        // Master volume save: save a different live value (outputs muted), then
        // put the saved value back and the live one at the minimum again.
        if (mvSaved0 != null && F32At(mvSaved0) is { } savedDb)
        {
            float probe = savedDb > -120 ? savedDb - 3 : savedDb + 3;
            d.SetMasterVolume(probe);
            ReadUntil(VC.ROUTE.MASTER_VOLUME, 0, F32(probe));
            byte saved = d.SaveMasterVolume();
            if (saved != PresetResult.Ok) Fail($"SaveMasterVolume: status {saved}");
            if (saved == PresetResult.Ok && Same(ReadUntil(VC.ROUTE.MASTER_VOLUME_SAVED, 0, F32(probe), 3), F32(probe)))
                _flashOK.Add(VC.ROUTE.MASTER_VOLUME_SAVE.Id);
            else Fail("MASTER_VOLUME_SAVED did not follow the save");
            RestoreSavedMasterVolume(mvSaved0);
            if (!Same(ReadData(VC.ROUTE.MASTER_VOLUME_SAVED), mvSaved0)) Fail("saved master volume restore");
            d.SetMasterVolume(-127f);
            ReadUntil(VC.ROUTE.MASTER_VOLUME, 0, quiet);
        }

        // --- Control Surfaces: revert, save, IR learn, macro fire ---
        Log("");
        Log("== Control Surfaces actions");
        if (backup.CsClean && ReadData(VC.CS.SLOT_NAME, 3) is { } slotName)
        {
            d.SetAndWait(VC.CS.SLOT_NAME, 3, Name32("Sweep Preview"));
            ReadUntil(VC.CS.SLOT_NAME, 3, Name32("Sweep Preview"));
            byte status = d.CsRevert();
            var back = ReadUntil(VC.CS.SLOT_NAME, 3, slotName, 3);
            bool clean = CsDirty() == false;
            if (status == CsStatus.Success && Same(back, slotName) && clean) _flashOK.Add(VC.CS.REVERT.Id);
            else Fail($"CsRevert: status {status}, name {Hex(back)}, clean {clean}");
            status = d.CsSave();
            if (status == CsStatus.Success && CsDirty() == false) _flashOK.Add(VC.CS.SAVE.Id);
            else Fail($"CsSave of an unchanged config: status {status}");
        }
        else
        {
            CsRevertSaveKeepingLiveEdits();
        }
        // The facade answers false both when the board has no IR receiver (the
        // documented refusal) and on a fault; the board's status tells them apart.
        if (d.CsIrLearnArm())
        {
            _flashOK.Add(VC.CS.IR_LEARN_ARM.Id);
            if (d.SetAndWait(VC.CS.IR_LEARN_CANCEL) != LinkStatus.Ok) Fail("IR learn cancel");
        }
        else if (d.GetCsStatus()?.LastStatus == CsStatus.NoIr || d.SetAndWait(VC.CS.IR_LEARN_ARM) == LinkStatus.VcState)
        {
            _flashOK.Add(VC.CS.IR_LEARN_ARM.Id);
            Log("  CS.IR_LEARN_ARM: no IR receiver configured, refused as documented");
        }
        else Fail("CsIrLearnArm: refused for a reason other than no receiver");
        ushort? emptyMacro = Range(CsLimits.MaxMacros).Cast<ushort?>().FirstOrDefault(i =>
            ReadData(VC.CS.MACRO, i!.Value) is { } r && CsMacro.FromBytes(r) is { IsConfigured: false });
        if (emptyMacro is { } em)
        {
            if (d.CsMacroFire(em)) _flashOK.Add(VC.CS.MACRO_FIRE.Id);
            else Fail($"CsMacroFire on empty macro {em} refused");
        }
        else Log("  CS.MACRO_FIRE: every macro is configured, none fired");

        // --- DAC mute test and the signal generator ---
        Log("");
        Log("== Output actions");
        byte dacStatus = d.TestDacHwMute();
        if (dacStatus == PinConfigResult.Success || dacStatus == PinConfigResult.InvalidOutput)
        {
            _flashOK.Add(VC.OUTPUT.DAC_MUTE_TEST.Id);
            if (dacStatus == PinConfigResult.InvalidOutput) Log("  OUTPUT.DAC_MUTE_TEST: no DAC mute pin configured, refused as documented");
        }
        else Fail($"TestDacHwMute: status {dacStatus}");
        if (siggen0 != null && SiggenConfig.FromBytes(siggen0) is { } tone)
        {
            // Inaudible: one output at -120 dBFS, and every output muted.
            tone.LevelDb = -120;
            tone.ChannelMask = 0x0001;
            tone.InvertMask = 0;
            d.SetSiggenConfig(tone);
            d.SiggenControl(SiggenControl.Start);
            Settle();
            bool running = d.GetSiggenStatus()?.IsRunning ?? false;
            bool stopped = d.SiggenControl(SiggenControl.StopNow);
            if (running && stopped) _flashOK.Add(VC.MEAS.SIGGEN_START.Id);
            else Fail($"siggen start: running {running}, stopped {stopped}");
            Restore(VC.MEAS.SIGGEN_CONFIG, 0, siggen0, "SIGGEN_CONFIG");
        }

        // --- Presets and factory reset, on an empty scratch slot ---
        Log("");
        Log("== Presets");
        if (scratch >= 0)
        {
            var scratchName0 = ReadData(VC.STORE.PRESET_NAME, (ushort)scratch);
            byte status = d.SavePreset(scratch);
            bool saved = status == PresetResult.Ok && WaitForSlot(scratch, occupied: true);
            if (!saved) Fail($"SavePreset({scratch}): status {status}");
            if (saved)
            {
                _flashOK.Add(VC.STORE.PRESET_SAVE.Id);
                if (!WaitActive(scratch, 2)) Fail("a save makes the slot active");
                FlashCheck("SetPresetName", VC.STORE.PRESET_NAME, (ushort)scratch, Name32("Sweep Scratch"), () => d.SetPresetName(scratch, "Sweep Scratch"));
                // The loudness reference the scratch slot holds; a marker value
                // written over it before the reset and the load shows when the
                // main loop has applied each (the SET only queues them).
                var refSaved = ReadData(VC.DYN.LOUDNESS_REF);
                bool markers = refSaved != null && Implemented(VC.DYN.LOUDNESS_REF, set: true);

                if (backup.RadioFitted && !radioReadable)
                {
                    // A reset turns wireless control, AirPlay and Bluetooth off,
                    // and their starting values could not be read to put back.
                    Log("  STORE.FACTORY_RESET NOT SENT: a radio is fitted but its stored configs could not be read, so they could not be restored");
                }
                else
                {
                    byte[]? marker = markers ? F32(Marker(F32At(refSaved))) : null;
                    if (marker != null) { d.SetAndWait(VC.DYN.LOUDNESS_REF, 0, marker); ReadUntil(VC.DYN.LOUDNESS_REF, 0, marker); }
                    var beforeReset = ReadData(VC.STORE.ALL_PARAMS);
                    status = d.FactoryReset();
                    bool applied = marker != null ? WaitChanged(VC.DYN.LOUDNESS_REF, marker)
                        : beforeReset != null && WaitChanged(VC.STORE.ALL_PARAMS, beforeReset);
                    if (status == FlashResult.Ok && applied)
                    {
                        _flashOK.Add(VC.STORE.FACTORY_RESET.Id);
                        var reset = ReadData(VC.STORE.ALL_PARAMS);
                        Log($"  factory reset applied: loudness reference {Hex(ReadData(VC.DYN.LOUDNESS_REF))}, "
                            + $"{bulk0.Zip(reset ?? Array.Empty<byte>()).Count(z => z.First != z.Second)} bytes of the image changed");
                    }
                    else Fail($"FactoryReset: status {status}, applied {applied}");
                    // The reset turned the radio's stored switches off: back on
                    // before anything else (their writes cancel a still-queued reset op).
                    var radioLeft = RestoreRadio(backup);
                    if (radioLeft.Count > 0) Fail($"radio after the factory reset: {string.Join("; ", radioLeft)}");
                    else if (backup.RadioFitted) Log("  radio stored configs (control, AirPlay, Bluetooth) put back after the reset");
                }

                byte[]? marker2 = markers ? F32(Marker(F32At(refSaved), F32At(ReadData(VC.DYN.LOUDNESS_REF)))) : null;
                if (marker2 != null) { d.SetAndWait(VC.DYN.LOUDNESS_REF, 0, marker2); ReadUntil(VC.DYN.LOUDNESS_REF, 0, marker2); }
                status = d.LoadPreset(scratch);
                bool loaded = marker2 != null ? Same(ReadUntil(VC.DYN.LOUDNESS_REF, 0, refSaved!, 5), refSaved) && WaitActive(scratch)
                    : WaitActive(scratch);
                if (status == PresetResult.Ok && loaded && ReadData(VC.STORE.ALL_PARAMS) is { } img)
                {
                    _flashOK.Add(VC.STORE.PRESET_LOAD.Id);
                    Log($"  scratch preset loaded (applied); {bulk0.Zip(img).Count(z => z.First != z.Second)} bytes differ from the start "
                        + "(the mutes and master volume set for the pass, and the IO block when it is kept apart from presets)");
                }
                else Fail($"LoadPreset({scratch}): status {status}, applied {loaded}");
                status = d.DeletePreset(scratch);
                if (status == PresetResult.Ok && WaitForSlot(scratch, occupied: false)) _flashOK.Add(VC.STORE.PRESET_DELETE.Id);
                else Fail($"DeletePreset({scratch}): status {status}");
                if (scratchName0 != null && !Same(ReadData(VC.STORE.PRESET_NAME, (ushort)scratch), scratchName0))
                    Restore(VC.STORE.PRESET_NAME, (ushort)scratch, scratchName0, "PRESET_NAME of the scratch slot");
            }
            // Back to the starting slot, occupied or not (an empty slot loads the
            // defaults and becomes active; the image below then restores the rest).
            if (active0 < 10)
            {
                status = d.LoadPreset(active0);
                if (!WaitActive(active0)) Fail($"reload the starting slot {active0}: status {status}, not active");
            }
        }
        else Log("  no empty preset slot; preset save/load/delete and factory reset not sent");

        // The whole image back. Over USB the hub sends it as ALL_PARAMS_CHUNK
        // SETs (WinUSB caps a control transfer at 4 KB), as the app's own
        // whole-image writes go.
        var put = d.SetAndWait(VC.STORE.ALL_PARAMS, 0, bulk0);
        if (put == LinkStatus.Ok && Same(ReadUntil(VC.STORE.ALL_PARAMS, 0, bulk0, 3), bulk0)) _flashOK.Add(VC.STORE.ALL_PARAMS.Id);
        else Fail($"STORE.ALL_PARAMS SET of the starting image: {put}");
        // In independent IO mode the image carries no pins, limiter, AC-3 or
        // spatializer (bulk_params_apply without apply_pins), so those go back
        // one command at a time from the backup before the IO config is saved.
        var left = RestoreRecords(backup);
        if (left.Count > 0) Fail($"not restored before OUTPUT_CONFIG_SAVE: {string.Join("; ", left)}");
        byte ioSaved = d.SaveOutputConfig();
        if (ioSaved == FlashResult.Ok) _flashOK.Add(VC.STORE.OUTPUT_CONFIG_SAVE.Id);
        else Fail($"SaveOutputConfig: status {ioSaved}");
    }
}
