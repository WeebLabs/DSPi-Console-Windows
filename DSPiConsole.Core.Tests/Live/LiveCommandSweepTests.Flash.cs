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
    /// settable value it can read (names, save settings, CS records, the
    /// device-wide wiring the image does not carry), the active slot, whether the
    /// sound was unchanged, the scratch slot it will use and the directory.
    /// Written to a new, timestamped file before the pass changes anything, and
    /// read back by <see cref="RestoreFlashBackup"/>.
    /// </summary>
    private sealed class FlashBackup
    {
        public string Serial = "";
        public int Active = 0xFF;
        public int Scratch = -1;
        public byte[] Directory = Array.Empty<byte>();
        public bool SoundClean;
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
            w.WriteLine($"soundclean {(SoundClean ? 1 : 0)}");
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
                    case "soundclean": b.SoundClean = Arg(1) == "1"; break;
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

    private bool StoredSame(VendorCommand c, ushort a, byte[] want) => Same(ReadData(c, a), want);

    /// <summary>Writes back every backed-up settable record that differs, in
    /// rounds (pins wait on each other). Returns what is still different.</summary>
    private List<string> RestoreRecords(FlashBackup b)
    {
        var settable = b.Records.Where(r => r.Command != VC.STORE.ALL_PARAMS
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
    /// there, loads the starting active slot (an empty one loads the defaults,
    /// which the image then overwrites), writes the image, then every record the
    /// image does not carry (a SET of the image leaves the device half alone:
    /// pins, limiter, decode, volumes), and loads the active slot once more when
    /// the sound had no unsaved changes at the start, which clears the changed
    /// flag the writes raised. Idempotent: on a board already back it writes nothing.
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
        if (b.SoundClean && b.Active < 10 && _d.GetSaveState()?.Has(SaveFlags.SoundChanged) == true)
        {
            // The stored preset is the starting sound; the load can bring its own input and volumes.
            _d.LoadPreset(b.Active);
            left = RestoreRecords(b);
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
    private FlashBackup SnapshotFlash(string serial, byte active, int scratch, byte[] dir)
    {
        var b = new FlashBackup
        {
            Serial = serial, Active = active, Scratch = scratch, Directory = dir,
            SoundClean = _d.GetSaveState() is { } state && !state.Has(SaveFlags.SoundChanged),
        };
        var keys = new List<(VendorCommand, ushort)> { (VC.STORE.ALL_PARAMS, 0) };
        void All(VendorCommand c)
        {
            if (VendorCommandRegistry.Info(c) is { } info && Implemented(c, set: false))
                keys.AddRange(Addresses(info).Select(a => (c, a)));
        }
        // Every value the identity sweep can write back: this is what holds the
        // device-wide wiring (pins, output types, limiter, decode) that a SET of
        // the image leaves alone.
        foreach (var info in VendorCommandRegistry.All.Where(i => IdentityEligible(i) && Implemented(i.Command, set: true)
                     && Implemented(i.Command, set: false)))
            All(info.Command);
        // The settings the flash pass owns and the records it or a preset load
        // could touch.
        foreach (var c in new[]
                 {
                     VC.SYS.DEVICE_NAME, VC.INPUT.SOURCE_NAME, VC.STORE.PRESET_NAME, VC.ROUTE.CHANNEL_NAME,
                     VC.STORE.STARTUP, VC.STORE.SAVE_POLICY, VC.STORE.PRESET_RECALL, VC.ROUTE.STARTUP_VOLUME, VC.OUTPUT.LATENCY,
                     VC.OUTPUT.DAC_MUTE_CONFIG, VC.XPORT.UART_CONFIG, VC.XPORT.I2C_CONFIG, VC.MEAS.RTA_CONFIG, VC.MEAS.SIGGEN_CONFIG,
                     VC.CS.DISPLAY_CONFIG, VC.CS.MACRO, VC.CS.BINDING, VC.CS.SLOT_NAME, VC.CS.IR_CMD, VC.CS.DISPLAY_PAGE,
                     VC.CS.AUTO_TRIGGER, VC.ROUTE.MASTER_VOLUME,
                 })
            All(c);
        var seen = new HashSet<(ushort, ushort)>();
        foreach (var (c, a) in keys)
            // A generator never set up since the board started reads as zeros,
            // which the board takes from nobody: left out, and not tested.
            if (seen.Add((c.Id, a)) && ReadData(c, a) is { } data
                && !(c == VC.MEAS.SIGGEN_CONFIG && SiggenConfig.FromBytes(data) is { IsUnconfigured: true }))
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
    /// The commands the plain sweep never sends: the device settings the device
    /// stores, presets (save, load, clear, undo, recall options), the sound reset,
    /// save holds, the generator and the CS learn/fire actions. Opt-in on its own.
    /// STORE.ERASE is never sent with anything to erase; only a zero mask, which
    /// the board refuses.
    ///
    /// <para>Before anything changes, a backup of the board's state (see
    /// <see cref="FlashBackup"/>) is written to a new timestamped file in the
    /// temp folder; without it the pass does not run. Everything after that is
    /// in a <c>try</c> whose <c>finally</c> restores from the backup, so an
    /// exception or failed step still leaves the board as it was; and if the
    /// process itself dies, <see cref="RestoreFlashBackup"/> replays the file.</para>
    ///
    /// <para>Speakers: every output is muted and the master volume set to its
    /// minimum first. A sound reset unmutes the outputs but keeps the master
    /// volume, so the defaults (no crossovers) never play at level; the pass
    /// mutes them again at once. Still, run it with no audio playing.</para>
    ///
    /// <para>The device stores every change by itself, so the pass changes a value
    /// only to put it back. One preset slot, empty at the start, is saved, loaded,
    /// cleared and left empty again; that replaces the device's one undo step.</para>
    /// </summary>
    [LiveSweepFact(LiveSweep.FlashSweep, "writes flash: names, save settings, presets, undo, save holds; everything is put back")]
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
        // An empty slot can still hold a name, and a delete clears it, so prefer
        // an unnamed one and put the name back otherwise.
        var empties = Enumerable.Range(0, 10).Where(i => (Occupied(dir0) & (1 << i)) == 0).ToList();
        int? unnamed = empties.Cast<int?>().FirstOrDefault(i => ReadData(VC.STORE.PRESET_NAME, (ushort)i!.Value) is { Length: > 0 } n && n[0] == 0);
        int scratch = unnamed ?? (empties.Count > 0 ? empties[0] : -1);

        var backup = SnapshotFlash(serial, active0, scratch, dir0);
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
        Log($"Flash pass on {serial}: active preset {active0}, directory {Hex(dir0)}");
        Log($"  backup of {backup.Records.Count} values written to {backupPath}");
        Log($"  if this run dies, restore with {LiveSweep.FlashRestore}={backupPath}");

        try
        {
            FlashSteps(backup);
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
    private void FlashSteps(FlashBackup backup)
    {
        var d = _d;
        var bulk0 = backup.Image!;
        int active0 = backup.Active;
        int scratch = backup.Scratch;

        // --- Speakers: everything muted, master volume at its minimum ---
        MuteAndQuiet();
        Log("  outputs muted and master volume at -127 dB for the pass");

        var name0 = backup.Record(VC.SYS.DEVICE_NAME);
        var source0 = backup.Record(VC.INPUT.SOURCE_NAME, 1);
        var startup0 = backup.Record(VC.STORE.STARTUP);
        var policy0 = backup.Record(VC.STORE.SAVE_POLICY);
        var startVolume0 = backup.Record(VC.ROUTE.STARTUP_VOLUME);
        var recall0 = backup.Record(VC.STORE.PRESET_RECALL);
        var latency0 = backup.Record(VC.OUTPUT.LATENCY);
        var siggen0 = backup.Record(VC.MEAS.SIGGEN_CONFIG);

        // --- Names and device settings, each changed then put back ---
        Log("");
        Log("== Device settings");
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
        if (policy0 is { Length: 2 })
        {
            var now = SavePolicy.FromReply(policy0)!.Value;
            var other = new SavePolicy(!now.WhenSilent, now.Seconds == 7 ? 9 : 7);
            if (FlashCheck("SetSavePolicy", VC.STORE.SAVE_POLICY, 0, other.ToBytes(), () => d.SetSavePolicy(other)))
                Restore(VC.STORE.SAVE_POLICY, 0, policy0, "SAVE_POLICY");
        }
        if (startVolume0 is { Length: 5 } && StartupVolume.FromReply(startVolume0) is { } volume)
        {
            var other = new StartupVolume(!volume.Fixed, volume.Db > -40f ? -40f : -41f);
            if (FlashCheck("SetStartupVolume", VC.ROUTE.STARTUP_VOLUME, 0, other.ToBytes(), () => d.SetStartupVolume(other)))
                Restore(VC.ROUTE.STARTUP_VOLUME, 0, startVolume0, "STARTUP_VOLUME");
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

        // --- Save holds and erase ---
        Log("");
        Log("== Save holds");
        if (name0 != null) HoldSteps(name0);
        // The board refuses to erase nothing, whatever the confirmation: the one
        // ERASE the pass sends.
        var erase = d.Erase(EraseScope.None);
        if (erase == LinkStatus.VcValue)
        {
            _flashOK.Add(VC.STORE.ERASE.Id);
            Log("  STORE.ERASE: a zero mask is refused, as documented");
        }
        else Fail($"Erase with nothing to erase: {erase}, expected VcValue");

        // --- Control Surfaces: IR learn, macro fire ---
        Log("");
        Log("== Control Surfaces actions");
        byte learn = d.CsIrLearnArm();
        if (learn == CsStatus.Success)
        {
            _flashOK.Add(VC.CS.IR_LEARN_ARM.Id);
            if (d.SetAndWait(VC.CS.IR_LEARN_CANCEL) != LinkStatus.Ok) Fail("IR learn cancel");
        }
        else if (learn == CsStatus.NoIr)
        {
            _flashOK.Add(VC.CS.IR_LEARN_ARM.Id);
            Log("  CS.IR_LEARN_ARM: no IR receiver configured, refused as documented");
        }
        else Fail($"CsIrLearnArm: status {learn}, which is not \"no receiver\"");
        ushort? emptyMacro = Range(CsLimits.MaxMacros).Cast<ushort?>().FirstOrDefault(i =>
            ReadData(VC.CS.MACRO, i!.Value) is { } r && CsMacro.FromBytes(r) is { IsConfigured: false });
        if (emptyMacro is { } em)
        {
            byte fired = d.CsMacroFire(em);
            if (fired == CsStatus.Success) _flashOK.Add(VC.CS.MACRO_FIRE.Id);
            else Fail($"CsMacroFire on empty macro {em} refused: status {fired}");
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

        // --- Presets: recall options on the active one, then an empty scratch slot ---
        Log("");
        Log("== Presets");
        if (recall0 is { Length: 1 }) RecallSteps(recall0);
        if (scratch >= 0) PresetSteps(backup, scratch);
        else Log("  no empty preset slot; preset save/load/delete/undo and sound reset not sent");
        // Back to the starting slot, occupied or not (an empty slot loads the
        // defaults and becomes active; the image below then restores the rest).
        if (scratch >= 0 && active0 < 10)
        {
            byte status = d.LoadPreset(active0);
            if (!WaitActive(active0)) Fail($"reload the starting slot {active0}: status {status}, not active");
        }

        // The whole image back. Over USB the hub sends it as ALL_PARAMS_CHUNK
        // SETs (WinUSB caps a control transfer at 4 KB), as the app's own
        // whole-image writes go.
        var put = d.SetAndWait(VC.STORE.ALL_PARAMS, 0, bulk0);
        if (put == LinkStatus.Ok && Same(ReadUntil(VC.STORE.ALL_PARAMS, 0, bulk0, 3), bulk0)) _flashOK.Add(VC.STORE.ALL_PARAMS.Id);
        else Fail($"STORE.ALL_PARAMS SET of the starting image: {put}");
        // The image carries no pins, limiter, decode or volumes (the device
        // half), so those go back one command at a time from the backup.
        var left = RestoreRecords(backup);
        if (left.Count > 0) Fail($"not restored after the starting image: {string.Join("; ", left)}");
    }

    /// <summary>Every output muted and the master volume at its minimum.</summary>
    private void MuteAndQuiet()
    {
        foreach (var o in Range(_shape.Outputs)) _d.SetOutputMute(o, true);
        _d.SetMasterVolume(-127f);
        ReadUntil(VC.ROUTE.MASTER_VOLUME, 0, F32(-127f));
    }

    /// <summary>A hold on every save, ended by a discard that puts the changed
    /// device name back, then by a save that stores it. The name is restored
    /// after.</summary>
    private void HoldSteps(byte[] name0)
    {
        var d = _d;
        var held = Name32("Sweep Hold");
        using (var hold = DeviceSaveHold.Begin(d, out var status))
        {
            if (hold == null) { Fail($"SAVE_HOLD: the board did not take the hold ({status})"); return; }
            var before = d.GetSaveState();
            d.SetDeviceName("Sweep Hold");
            bool live = Same(ReadUntil(VC.SYS.DEVICE_NAME, 0, held), held);
            bool holding = d.GetSaveState()?.Has(SaveFlags.Held) == true;
            bool discarded = hold.Discard();
            bool back = Same(ReadUntil(VC.SYS.DEVICE_NAME, 0, name0, 3), name0);
            var after = d.GetSaveState();
            if (live && holding && discarded && back && after?.Has(SaveFlags.Held) == false && after?.Saves == before?.Saves)
            {
                _flashOK.Add(VC.STORE.SAVE_HOLD.Id);
                Log("  SAVE_HOLD: a discard put the changed device name back and stored nothing");
            }
            else Fail($"SAVE_HOLD discard: live {live}, holding {holding}, discarded {discarded}, name back {back}, "
                + $"saves {before?.Saves} -> {after?.Saves}, held {after?.Has(SaveFlags.Held)}");
        }
        using (var hold = DeviceSaveHold.Begin(d, out var status))
        {
            if (hold == null) { Fail($"SAVE_HOLD: the board did not take the hold ({status})"); return; }
            d.SetDeviceName("Sweep Hold");
            bool live = Same(ReadUntil(VC.SYS.DEVICE_NAME, 0, held), held);
            var before = d.GetSaveState();
            bool saved = hold.Save();
            var after = d.GetSaveState();
            if (live && saved && after is { IsPending: false } && after.Value.Saves > before?.Saves && Same(ReadData(VC.SYS.DEVICE_NAME), held))
                Log("  SAVE_HOLD: ending it with a save stored the changed device name");
            else Fail($"SAVE_HOLD save: live {live}, saved {saved}, saves {before?.Saves} -> {after?.Saves}, pending {after?.IsPending}");
        }
        Restore(VC.SYS.DEVICE_NAME, 0, name0, "DEVICE_NAME");
    }

    /// <summary>A recall write, tried again while the device is busy with a
    /// wiring change.</summary>
    private LinkStatus RecallWrite(PresetRecall recall)
    {
        var status = LinkStatus.VcBusy;
        for (int attempt = 0; attempt < 50 && status is LinkStatus.VcBusy or LinkStatus.Busy; attempt++)
        {
            if (attempt > 0) Thread.Sleep(100);
            status = _d.SetPresetRecall(recall);
        }
        return status;
    }

    /// <summary>What the active preset brings back: one option changed and put
    /// back, then the wiring option, which the save state reports while it is
    /// on. The preset's recall is restored.</summary>
    private void RecallSteps(byte[] recall0)
    {
        var d = _d;
        byte was = recall0[0];
        byte other = (byte)(was ^ (byte)PresetRecall.ListeningVolume);
        FlashCheck("SetPresetRecall", VC.STORE.PRESET_RECALL, 0, U8(other), () => d.SetPresetRecall((PresetRecall)other));
        // Own wiring starts as a copy of the device's, so switching it on and off
        // again changes nothing. A preset that has it already is left alone:
        // switching it on again would copy the device's wiring over its own.
        if ((was & (byte)PresetRecall.Wiring) == 0)
        {
            var on = RecallWrite((PresetRecall)(was | (byte)PresetRecall.Wiring));
            bool shown = on == LinkStatus.Ok && d.WaitForSaveState(TimeSpan.FromSeconds(5), st => st.Has(SaveFlags.PresetWiring)) != null;
            var off = RecallWrite((PresetRecall)was);
            bool gone = off == LinkStatus.Ok && d.WaitForSaveState(TimeSpan.FromSeconds(5), st => !st.Has(SaveFlags.PresetWiring)) != null;
            if (shown && gone) Log("  PRESET_RECALL: the wiring option raised the preset-wiring flag, and clearing it dropped the flag");
            else Fail($"PRESET_RECALL wiring option: on {on}, flag shown {shown}, off {off}, flag gone {gone}");
        }
        else Log("  PRESET_RECALL: the active preset has its own wiring, the wiring option is not toggled");
        Restore(VC.STORE.PRESET_RECALL, 0, recall0, "PRESET_RECALL");
    }

    /// <summary>What a sound reset must leave alone: the wiring, the input and
    /// both volumes, read as text.</summary>
    private string Untouched()
    {
        var wiring = new[]
        {
            VC.OUTPUT.PIN, VC.OUTPUT.PIN_R, VC.OUTPUT.TYPE, VC.INPUT.SPDIF_RX_PIN, VC.INPUT.I2S_RX_PIN,
            VC.CLOCK.I2S_BCK_PIN, VC.CLOCK.MCK_PIN, VC.OUTPUT.ADAT_TX_PIN, VC.INPUT.ADAT_RX_PIN,
        }.Where(c => Implemented(c, set: false))
            .SelectMany(c => Addresses(VendorCommandRegistry.Info(c)!).Select(a => Hex(ReadData(c, a))));
        var others = new[] { VC.INPUT.SOURCE, VC.ROUTE.MASTER_VOLUME, VC.ROUTE.USER_VOLUME }.Select(c => Hex(ReadData(c)));
        return string.Join("|", wiring.Concat(others));
    }

    /// <summary>Save, undo, reset, load and clear, on a scratch slot that is
    /// empty at the start, and left empty. The preset's name is set before the
    /// save and has to come back with it.</summary>
    private void PresetSteps(FlashBackup backup, int scratch)
    {
        var d = _d;
        var bulk0 = backup.Image!;
        var slot = (ushort)scratch;
        var scratchName0 = ReadData(VC.STORE.PRESET_NAME, slot);
        var named = Name32("Sweep Scratch");
        // The loudness reference is the sound the steps change and look for: a
        // marker written over it shows when the main loop has applied a reset or
        // a load (the SET only queues them).
        var refStart = ReadData(VC.DYN.LOUDNESS_REF);
        bool markers = refStart != null && Implemented(VC.DYN.LOUDNESS_REF, set: true);
        bool ChangedFlag() => d.GetSaveState()?.Has(SaveFlags.SoundChanged) == true;
        byte[]? Mark(params float?[] avoid)
        {
            if (!markers) return null;
            var marker = F32(Marker(avoid));
            d.SetAndWait(VC.DYN.LOUDNESS_REF, 0, marker);
            ReadUntil(VC.DYN.LOUDNESS_REF, 0, marker);
            return marker;
        }

        // A sound change raises the changed flag, a save clears it, counts and
        // makes the slot active, and the name set before it is still there.
        FlashCheck("SetPresetName", VC.STORE.PRESET_NAME, slot, named, () => d.SetPresetName(scratch, "Sweep Scratch"));
        Mark(F32At(refStart));
        if (markers && d.WaitForSaveState(TimeSpan.FromSeconds(3), st => st.Has(SaveFlags.SoundChanged)) == null)
            Fail("a change to the sound did not raise the changed flag");
        var refSaved = ReadData(VC.DYN.LOUDNESS_REF);
        var before = d.GetSaveState();
        byte status = d.SavePreset(scratch);
        var after = d.GetSaveState();
        if (status != PresetResult.Ok || !WaitForSlot(scratch, occupied: true))
        {
            Fail($"SavePreset({scratch}): status {status}");
            return;
        }
        _flashOK.Add(VC.STORE.PRESET_SAVE.Id);
        if (after is not { } a || before is not { } b || a.Saves <= b.Saves) Fail($"a save did not raise the save count: {before?.Saves} -> {after?.Saves}");
        if (after?.Has(SaveFlags.SoundChanged) != false) Fail("a save did not clear the changed flag");
        if (!WaitActive(scratch, 2)) Fail("a save makes the slot active");
        if (!Same(ReadData(VC.STORE.PRESET_NAME, slot), named)) Fail($"the preset name after the save: {Hex(ReadData(VC.STORE.PRESET_NAME, slot))}");

        // Undo of the save empties the slot again (it was empty before); the
        // slot is active, so its sound plays on, flagged as changed.
        var offered = d.GetPresetUndo();
        if (offered != new PresetUndo(true, scratch)) Fail($"after a save, PRESET_UNDO offers {offered}");
        else
        {
            var undone = d.UndoPreset(offered.Value);
            bool empty = WaitForSlot(scratch, occupied: false);
            if (undone == PresetUndoResult.Done && empty && d.GetPresetUndo() == null && ChangedFlag()
                && Same(ReadData(VC.STORE.PRESET_NAME, slot), named))
            {
                _flashOK.Add(VC.STORE.PRESET_UNDO.Id);
                Log("  PRESET_UNDO: undoing the first save emptied the slot and flagged the sound as changed");
            }
            else Fail($"UndoPreset of the save: {undone}, slot empty {empty}, undo left {d.GetPresetUndo()}, changed {ChangedFlag()}");
            // The same sound goes in again.
            status = d.SavePreset(scratch);
            if (status != PresetResult.Ok || !WaitForSlot(scratch, occupied: true))
            {
                Fail($"SavePreset({scratch}) after the undo: status {status}");
                return;
            }
        }

        // A reset puts the sound back to its defaults and marks it changed;
        // presets, pins, input and volumes stay.
        var dirSaved = Directory_();
        var kept = Untouched();
        status = d.ResetSound();
        bool flagged = d.WaitForSaveState(TimeSpan.FromSeconds(5), st => st.Has(SaveFlags.SoundChanged)) != null;
        bool applied = !markers || WaitChanged(VC.DYN.LOUDNESS_REF, refSaved!);
        MuteAndQuiet();
        if (status == FlashResult.Ok && flagged && applied && Same(Directory_(), dirSaved) && Untouched() == kept
            && Same(ReadData(VC.STORE.PRESET_NAME, slot), named))
        {
            _flashOK.Add(VC.STORE.RESET_SOUND.Id);
            Log("  RESET_SOUND: defaults applied and the sound flagged as changed; presets, pins, input and volumes unchanged");
        }
        else Fail($"ResetSound: status {status}, flagged {flagged}, applied {applied}, directory {(Same(Directory_(), dirSaved) ? "same" : "CHANGED")}, "
            + $"pins and volumes {(Untouched() == kept ? "same" : "CHANGED")}");

        // A load brings the saved sound back (a marker written over it shows
        // when the main loop has applied the load) and clears the changed flag.
        var marker2 = Mark(F32At(refSaved), F32At(ReadData(VC.DYN.LOUDNESS_REF)));
        status = d.LoadPreset(scratch);
        bool loaded = (marker2 == null || Same(ReadUntil(VC.DYN.LOUDNESS_REF, 0, refSaved!, 5), refSaved)) && WaitActive(scratch);
        if (status == PresetResult.Ok && loaded && !ChangedFlag() && ReadData(VC.STORE.ALL_PARAMS) is { } img)
        {
            _flashOK.Add(VC.STORE.PRESET_LOAD.Id);
            Log($"  scratch preset loaded (applied); {bulk0.Zip(img).Count(z => z.First != z.Second)} bytes differ from the start "
                + "(the mutes and master volume set for the pass)");
        }
        else Fail($"LoadPreset({scratch}): status {status}, applied {loaded}, changed flag {ChangedFlag()}");

        // A clear empties the slot and its name, and can be undone: the preset
        // comes back with its name.
        status = d.DeletePreset(scratch);
        if (status == PresetResult.Ok && WaitForSlot(scratch, occupied: false)) _flashOK.Add(VC.STORE.PRESET_DELETE.Id);
        else Fail($"DeletePreset({scratch}): status {status}");
        if (ReadData(VC.STORE.PRESET_NAME, slot) is { } cleared && cleared.Any(x => x != 0)) Fail($"the name after a clear: {Hex(cleared)}");
        offered = d.GetPresetUndo();
        if (offered != new PresetUndo(false, scratch)) Fail($"after a clear, PRESET_UNDO offers {offered}");
        else
        {
            var undone = d.UndoPreset(offered.Value);
            if (undone == PresetUndoResult.Done && WaitForSlot(scratch, occupied: true) && Same(ReadData(VC.STORE.PRESET_NAME, slot), named))
                Log("  PRESET_UNDO: undoing the clear brought the preset back with its name");
            else Fail($"UndoPreset of the clear: {undone}, name {Hex(ReadData(VC.STORE.PRESET_NAME, slot))}");
            status = d.DeletePreset(scratch);
            if (status != PresetResult.Ok || !WaitForSlot(scratch, occupied: false)) Fail($"DeletePreset({scratch}) after the undo: status {status}");
        }
        if (scratchName0 != null && !Same(ReadData(VC.STORE.PRESET_NAME, slot), scratchName0))
            Restore(VC.STORE.PRESET_NAME, slot, scratchName0, "PRESET_NAME of the scratch slot");
    }
}
