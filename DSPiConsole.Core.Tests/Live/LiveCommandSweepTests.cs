using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Rta;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using Xunit.Abstractions;

namespace DSPiConsole.Core.Tests.Live;

/// <summary>
/// Per-command sweep of the 1.1.7 paged vendor protocol against a live board,
/// ported from the Mac's LiveCommandSweepTests (DSPi-Console-Mac
/// 078b60e..a37dd6f and later). Off by default: each test skips unless its own
/// environment variable is 1 (see <see cref="LiveSweep"/>), and every test
/// carries the <c>Category=LiveHardware</c> trait.
///
/// <para>Four passes, all through the app's own stack (<see cref="LiveBoard"/>):</para>
/// <list type="number">
/// <item><b>GET sweep.</b> Every GET in the registry, at every address of its
/// kind. A command the board says it implements (SYS.PAGE_COMMANDS) must answer
/// with exactly the registry's length; one it does not must be refused.</item>
/// <item><b>Identity SET sweep.</b> Every settable command whose GET and SET
/// share a fixed layout gets its current value written straight back. The write
/// must be accepted and the value must read back unchanged.</item>
/// <item><b>App setters.</b> The setters the view model calls change one value
/// each; the result is read back raw and compared with bytes written here from
/// the registry's description. On the Mac these are the view model's setters;
/// the WinUI view model can't be built in a test, so here they are the
/// <see cref="DspDevice"/> encoders it calls, with the view model's ordering
/// reproduced where it adds any (a macro's steps before its header).</item>
/// <item><b>Action SETs.</b> The SET-only commands that are harmless on a bench
/// board (clip clear, stats reset, RTA start/stop, IR learn arm/cancel ...).</item>
/// </list>
/// Nothing that saves a preset, resets, erases, reboots or plays sound is sent by
/// this pass, and the settings the flash pass owns (names, save policy, startup
/// choices, DAC mute, control interfaces) are never written. The device stores a
/// changed device setting by itself a moment later, so every value is restored as
/// soon as it has been checked, and at the end the whole STORE.ALL_PARAMS image
/// must equal the one taken at the start. A
/// report is printed through the test output and written to
/// <c>DSPI_SWEEP_REPORT</c> (default: the temp folder).
///
/// <para><b>Speakers.</b> Host audio may be playing. SetOutputMute is tested
/// first, on a playing output and only in the muting direction; then every
/// output is muted for the identity, setter and action passes (which change
/// crossovers, EQ bypass, routing and limiters), and unmuted at the end in a
/// <c>finally</c>. If the outputs cannot all be muted, those passes are not run.
/// On top of that, setters only move in the safe direction from the current
/// value: volumes, gains and limiter thresholds only go down, a limiter is only
/// switched on, an output only switched off, and a limiter link-group join is
/// only tried on an output whose limiter is off. A case with no safe candidate
/// is skipped and logged.</para>
///
/// <para><b>Restoring.</b> Every value a pass writes is noted first; a
/// <c>finally</c> writes back whatever is still off (in rounds, for pins that
/// wait on each other), and writes the starting image back if it still differs
/// (which is reported as a failure).</para>
///
/// <para><c>DSPI_SWEEP_SERIAL</c> picks the board when several are connected.</para>
/// </summary>
[Trait("Category", LiveSweep.Category), Collection(LiveSweep.Category)]
public sealed partial class LiveCommandSweepTests
{
    private readonly ITestOutputHelper _output;

    public LiveCommandSweepTests(ITestOutputHelper output) => _output = output;

    // ── Plumbing ──

    /// <summary>The device the sweep drives: the local one, or the Link client's.</summary>
    private DspDevice _d = null!;
    /// <summary>The board's own USB connection, whose command list (SYS.PAGE_COMMANDS)
    /// says what this build implements; a Link run asks it, as on the Mac.</summary>
    private DspDevice _local = null!;

    private readonly List<string> _report = new();
    private readonly List<string> _failures = new();
    private readonly HashSet<ushort> _getOK = new();
    private readonly HashSet<ushort> _setOK = new();
    private readonly HashSet<ushort> _appSetOK = new();
    private readonly HashSet<ushort> _actionOK = new();
    private readonly HashSet<ushort> _notBuilt = new();

    private void Log(string line) => _report.Add(line);

    /// <summary>XCTFail: recorded, logged, and the run carries on; the test
    /// fails at the end with every failure listed.</summary>
    private void Fail(string message)
    {
        _failures.Add(message);
        Log("  FAIL: " + message);
    }

    private static string Hex(byte[]? d) => d == null ? "nil" : string.Join(" ", d.Select(b => b.ToString("x2")));
    private static string Name(VendorCommand c) => c.ToString();
    private static string Addr(ushort a) => $"0x{a:X4}";
    private static bool Same(byte[]? a, byte[]? b) => a != null && b != null && a.AsSpan().SequenceEqual(b);

    private static int? FixedLength(VendorCommand c) => VendorCommandRegistry.Info(c)?.GetLength.Bytes;

    /// <summary>The length a GET asks for: the registry's, or plenty for a
    /// variable reply. A bulk command's variable reply (ALL_PARAMS_CHUNK) asks
    /// for one chunk: WinUSB caps a control transfer at 4 KB. The whole-blob
    /// ALL_PARAMS (5692 fixed) crosses the hub, which reads it in chunks, as
    /// the app's own reads do.</summary>
    private static int ReadLength(VendorCommandInfo? info) =>
        info?.GetLength.Bytes ?? (info?.Flags.HasFlag(VendorCommandFlags.Bulk) == true
            ? DSPiConsole.Usb.Transport.BulkRead.ChunkSize
            : 1024);

    private LinkStatus Read(VendorCommand c, ushort addr, out byte[] data) =>
        _d.Get(c, addr, ReadLength(VendorCommandRegistry.Info(c)), out data);

    private byte[]? ReadData(VendorCommand c, ushort addr = 0) =>
        Read(c, addr, out var d) == LinkStatus.Ok ? d : null;

    /// <summary>One cheap GET through the same link: every earlier write has
    /// been handled once it returns (the hub runs a session's commands in order).</summary>
    private void Settle() => _d.Get(VC.SYS.PLATFORM, 0, 7, out _);

    /// <summary>Re-read until <paramref name="want"/> comes back or the time runs
    /// out. Deferred commands are applied by the board's main loop a moment
    /// after the ACK.</summary>
    private byte[]? ReadUntil(VendorCommand c, ushort addr, byte[] want, double timeoutSeconds = 1.5)
    {
        Settle();
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var last = ReadData(c, addr);
        while (!Same(last, want) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
            last = ReadData(c, addr);
        }
        return last;
    }

    /// <summary>Whether this build has the command (SYS.PAGE_COMMANDS), asked of
    /// the board's USB connection.</summary>
    private bool Implemented(VendorCommand c, bool set) => _local.Implements(c, get: !set);

    // Payload builders, written from the registry descriptions.
    private static byte[] F32(float v) => BitConverter.GetBytes(v);
    private static byte[] U8(byte v) => new[] { v };
    private static byte[] U16(ushort v) => BitConverter.GetBytes(v);
    private static byte[] U32(uint v) => BitConverter.GetBytes(v);
    private static byte[] Name32(string s)
    {
        var d = new byte[32];
        var raw = Encoding.UTF8.GetBytes(s);
        Array.Copy(raw, d, Math.Min(raw.Length, 31));
        return d;
    }
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static ushort? U16At(byte[]? d, int o) => d != null && d.Length >= o + 2 ? BitConverter.ToUInt16(d, o) : null;
    private static uint? U32At(byte[]? d, int o) => d != null && d.Length >= o + 4 ? BitConverter.ToUInt32(d, o) : null;
    private static float? F32At(byte[]? d, int o = 0) => d != null && d.Length >= o + 4 ? BitConverter.ToSingle(d, o) : null;
    private static string? Str(byte[]? d)
    {
        if (d == null) return null;
        int n = Array.IndexOf(d, (byte)0);
        return Encoding.UTF8.GetString(d, 0, n < 0 ? d.Length : n);
    }

    // ── Board shape ──

    private readonly record struct Shape(int Channels = 1, int Inputs = 1, int Outputs = 1);
    private Shape _shape = new();

    private void TakeShape(byte[] bulk)
    {
        _shape = new Shape(bulk[2], bulk[4], bulk[3]);
        LiveBoard.ApplyShape(_d, _shape.Channels, _shape.Outputs, _shape.Inputs);
        if (!ReferenceEquals(_d, _local)) LiveBoard.ApplyShape(_local, _shape.Channels, _shape.Outputs, _shape.Inputs);
    }

    /// <summary>The first Control Surfaces slot holding an aux output, or null.</summary>
    private ushort? _auxSlot;

    private List<ushort> _boardPages = new();

    /// <summary>Address counts found by walking a one-index kind until VC_ERR_ADDRESS.</summary>
    private readonly Dictionary<ushort, int> _walked = new();

    private static IEnumerable<ushort> Range(int n) => Enumerable.Range(0, Math.Max(n, 0)).Select(i => (ushort)i);

    /// <summary>Every valid address of the command. Kinds whose size the board
    /// shape gives are enumerated; the rest are walked once (see <see cref="Walk"/>).</summary>
    private IReadOnlyList<ushort> Addresses(VendorCommandInfo info)
    {
        if (info.Command == VC.CS.AUX_STATE || info.Command == VC.CS.AUX_LEVEL)
            return _auxSlot is { } s ? new[] { s } : Array.Empty<ushort>();
        int firstOutCh = _shape.Channels - _shape.Outputs;
        return info.Address switch
        {
            VendorAddressKind.None or VendorAddressKind.Offset => new ushort[] { 0 },
            // The pages the board lists, not the registry's: a page with no
            // command in this build is not listed and is refused.
            VendorAddressKind.Page => _boardPages,
            VendorAddressKind.PageCommand => VendorCommandRegistry.All
                .Where(i => Implemented(i.Command, set: i.HasSet && !i.HasGet)).Select(i => i.Command.Id).ToList(),
            VendorAddressKind.Channel => Range(_shape.Channels).ToList(),
            VendorAddressKind.Input => Range(_shape.Inputs).ToList(),
            VendorAddressKind.Output or VendorAddressKind.OutputAll => Range(_shape.Outputs).ToList(),
            VendorAddressKind.Preset => Range(10).ToList(),
            VendorAddressKind.CsSlot => Range(CsLimits.MaxBindings).ToList(),
            // Every binding type in the first and last slot; the slot does not
            // change which types a build has.
            VendorAddressKind.CsSlotType => new[] { 0, CsLimits.MaxBindings - 1 }
                .SelectMany(slot => Enumerable.Range((int)CsType.Button, (int)CsType.AuxPwm - (int)CsType.Button + 1)
                    .Select(t => (ushort)(t << 8 | slot))).ToList(),
            VendorAddressKind.CsSub => Range(CsLimits.MaxIrCommands).ToList(),
            VendorAddressKind.CsMacro => Range(CsLimits.MaxMacros).ToList(),
            VendorAddressKind.CsPage => Range(CsLimits.MaxDisplayPages).ToList(),
            VendorAddressKind.InputOutput => Enumerable.Range(0, _shape.Inputs)
                .SelectMany(i => Enumerable.Range(0, _shape.Outputs).Select(o => (ushort)(i << 8 | o))).ToList(),
            VendorAddressKind.CsMacroStep => Enumerable.Range(0, CsLimits.MaxMacros)
                .SelectMany(m => Enumerable.Range(0, CsLimits.MaxMacroSteps).Select(s => (ushort)(s << 8 | m))).ToList(),
            // PEQ bands 0-9 on every channel; crossover bands 20-23 on outputs.
            VendorAddressKind.ChannelBand => Enumerable.Range(0, _shape.Channels).SelectMany(ch =>
                Enumerable.Range(0, 10).Concat(ch >= firstOutCh ? Enumerable.Range(20, 4) : Enumerable.Empty<int>())
                    .Select(b => (ushort)(ch << 8 | b))).ToList(),
            _ => Range(_walked.TryGetValue(info.Command.Id, out var n) ? n : 1).ToList(),
        };
    }

    /// <summary>For one-index kinds the board shape does not size (output slots,
    /// pin outputs, sources, I2S pairs, roles, nouns, chunk indexes), read upward
    /// until the board refuses. The refusal must be VC_ERR_ADDRESS: anything else
    /// means the address was not the problem.</summary>
    private void Walk(VendorCommandInfo info)
    {
        int n = 0;
        while (n < 256)
        {
            var status = Read(info.Command, (ushort)n, out _);
            if (status == LinkStatus.Ok) { n++; continue; }
            // RADIO.AIRPLAY_STREAM's wValue is a selector (0 this session, 1 every
            // session, commands.md 17a), so the firmware answers past it with VALUE.
            bool selector = info.Command.Id == VC.RADIO.AIRPLAY_STREAM.Id && status == LinkStatus.VcValue;
            if (status != LinkStatus.VcAddress && !selector)
                Fail($"{Name(info.Command)} @{n}: first refusal is {status}, expected VcAddress");
            break;
        }
        _walked[info.Command.Id] = n;
        Log($"  {Name(info.Command)}: {n} addresses");
    }

    private static readonly HashSet<VendorAddressKind> SweepWalkKinds = new()
    {
        VendorAddressKind.Slot, VendorAddressKind.PinOutput, VendorAddressKind.Source, VendorAddressKind.SpdifRx,
        VendorAddressKind.I2SPair, VendorAddressKind.Role, VendorAddressKind.CsNoun, VendorAddressKind.Index,
    };

    // ── The tests ──

    /// <summary>The whole sweep through the local UI's path to the board.</summary>
    [LiveSweepFact(LiveSweep.CommandSweep, "writes to nearly every setting the board has, then restores it")]
    public void EveryCommand()
    {
        using var board = LiveBoard.Open();
        _d = _local = board.Device;
        Log($"Over USB (the local hub session, as the app): {board.Device.SelectedDeviceInfo?.Serial}");
        RunSweep();
    }

    /// <summary>The same sweep from a networked client: this PC's hub shared on
    /// a loopback port and a <see cref="DSPiConsole.Usb.Transport.NetworkTransport"/>
    /// bound to the board, with a device facade on top of it.</summary>
    [LiveSweepFact(LiveSweep.CommandSweep, "the command sweep over DSPi Link; writes to nearly every setting, then restores it")]
    public void EveryCommandOverLink()
    {
        using var board = LiveBoard.Open();
        using var link = LinkLoopback.Open(board);
        _local = board.Device;
        _d = link.Device;
        Log($"Over DSPi Link: hub at {link.Endpoint}, board {link.Serial}, protocol {link.Device.Protocol}");
        RunSweep();
    }

    /// <summary>The four passes and the final image check, through <see cref="_d"/>.
    /// Every value a pass is about to change is noted first (<see cref="Note"/>),
    /// and the <c>finally</c> puts back whatever is still off, then the image,
    /// so an exception or a failed restore never leaves the board changed.</summary>
    private void RunSweep()
    {
        var bulkBefore = ReadData(VC.STORE.ALL_PARAMS);
        if (bulkBefore is not { Length: >= 5 })
        {
            Fail("STORE.ALL_PARAMS did not answer");
            Finish("command sweep");
            return;
        }
        TakeShape(bulkBefore);
        try
        {
            _auxSlot = Range(CsLimits.MaxBindings).Cast<ushort?>().FirstOrDefault(slot =>
                ReadData(VC.CS.BINDING, slot!.Value) is { Length: > 0 } b && b[0] is (byte)CsType.AuxOut or (byte)CsType.AuxPwm);
            Log($"Board: {_shape.Channels} channels, {_shape.Inputs} inputs, {_shape.Outputs} outputs, aux slot {(_auxSlot?.ToString() ?? "none")}");
            if (_auxSlot == null)
            {
                // Without an aux output the board must refuse the aux commands with
                // VC_ERR_STATE: that still proves the command and address.
                foreach (var c in new[] { VC.CS.AUX_STATE, VC.CS.AUX_LEVEL })
                {
                    var s = Read(c, 0, out _);
                    if (s == LinkStatus.Ok) Fail($"{Name(c)} answered on a slot that is not an aux output");
                    else if (s != LinkStatus.VcState) Fail($"{Name(c)} on a slot that is not an aux output: {s}, expected VcState");
                }
                Log("  CS.AUX_STATE, CS.AUX_LEVEL: no aux output configured; both refused as expected, not written");
            }

            GetSweep();
            // The one setter that has to run with sound on: muting a playing
            // output (and unmuting it again) is the safe direction.
            MuteCase();
            if (MuteAllOutputs())
            {
                IdentitySweep();
                AppSetterPass();
                ActionPass();
            }
            else
            {
                Fail("could not mute every output, so no setting was written: the setter pass changes crossovers, gains and limiters");
            }
        }
        catch (Exception ex)
        {
            Fail($"the sweep stopped on an exception: {ex}");
        }
        finally
        {
            // Backstop: anything a pass changed and did not put back (a failed
            // restore, an exception half way) goes back to its first-read value,
            // the output mutes last.
            var left = RestoreJournal();
            if (left.Count > 0) Fail($"still not restored after the backstop: {string.Join("; ", left)}");

            // The whole parameter image must be back where it started. When it
            // is not, that is a failure, and the starting image is written back.
            var bulkAfter = ReadUntil(VC.STORE.ALL_PARAMS, 0, bulkBefore, 2);
            if (bulkAfter != null)
            {
                var diffs = Enumerable.Range(0, Math.Min(bulkBefore.Length, bulkAfter.Length))
                    .Where(i => bulkBefore[i] != bulkAfter[i]).ToList();
                if (bulkAfter.Length != bulkBefore.Length) Fail($"ALL_PARAMS length changed: {bulkBefore.Length} -> {bulkAfter.Length}");
                if (diffs.Count > 0) Fail($"ALL_PARAMS differs at offsets {string.Join(", ", diffs.Take(40))}");
                Log($"Final ALL_PARAMS: {(diffs.Count == 0 ? "identical to the start" : $"DIFFERS at {string.Join(", ", diffs.Take(40))}")}");
            }
            else
            {
                Fail("ALL_PARAMS did not answer at the end");
            }
            if (!Same(bulkAfter, bulkBefore))
            {
                var put = _d.SetAndWait(VC.STORE.ALL_PARAMS, 0, bulkBefore);
                // The image does not carry the device half (pins, limiter, decode,
                // volumes): the noted values go back once more on top of it.
                RestoreJournal();
                bool back = Same(ReadUntil(VC.STORE.ALL_PARAMS, 0, bulkBefore, 3), bulkBefore);
                Log($"  starting image written back ({put}): {(back ? "now identical" : "STILL DIFFERS")}");
                if (!back) Fail("ALL_PARAMS still differs after writing the starting image back");
            }
        }

        WriteCoverage();
        Finish("command sweep", writeFile: true);
    }

    // ── Restore journal ──

    /// <summary>Every value the sweep is about to change, as first read (the
    /// earliest read wins), so a <c>finally</c> can put back what a pass left.</summary>
    private readonly List<(VendorCommand Command, ushort Address, byte[] Value)> _journal = new();
    private readonly HashSet<(ushort, ushort)> _journalKeys = new();

    /// <summary>Records <paramref name="c"/>@<paramref name="addr"/> before a write;
    /// later notes of the same address keep the first value.</summary>
    private void Note(VendorCommand c, ushort addr, byte[]? value = null)
    {
        if (_journalKeys.Contains((c.Id, addr))) return;
        var v = value ?? ReadData(c, addr);
        if (v == null) return;
        _journalKeys.Add((c.Id, addr));
        _journal.Add((c, addr, v));
    }

    /// <summary>Writes one record back. A macro reads as one record but is
    /// written as steps and a header; everything else as its own SET.</summary>
    private LinkStatus WriteRecord(VendorCommand c, ushort addr, byte[] value)
    {
        if (c == VC.CS.MACRO && CsMacro.FromBytes(value) is { } m)
        {
            var status = LinkStatus.Ok;
            for (int step = 0; step < m.Steps.Length; step++)
            {
                var s = _d.SetAndWait(VC.CS.MACRO_STEP, (ushort)(step << 8 | addr), m.Steps[step].ToBytes());
                if (s != LinkStatus.Ok) status = s;
            }
            var h = _d.SetAndWait(VC.CS.MACRO_HEADER, addr, m.HeaderToBytes());
            return h != LinkStatus.Ok ? h : status;
        }
        return _d.SetAndWait(c, addr, value);
    }

    /// <summary>Puts every noted value that differs back, newest first, in up to
    /// four rounds (a pin can only move back once the pin it needs is free).
    /// Returns what is still different.</summary>
    private List<string> RestoreJournal()
    {
        var left = new List<string>();
        for (int round = 0; round < 4; round++)
        {
            var off = Enumerable.Reverse(_journal).Where(j => !Same(ReadData(j.Command, j.Address), j.Value)).ToList();
            if (off.Count == 0) return new();
            foreach (var j in off) WriteRecord(j.Command, j.Address, j.Value);
            Settle();
            foreach (var j in off) ReadUntil(j.Command, j.Address, j.Value, 0.5);
            if (round == 0) Log($"  backstop restore: {off.Count} value(s) still changed, written back: "
                + string.Join(", ", off.Take(20).Select(j => $"{Name(j.Command)}@{j.Address}")));
        }
        foreach (var j in _journal)
        {
            var now = ReadData(j.Command, j.Address);
            if (!Same(now, j.Value)) left.Add($"{Name(j.Command)}@{j.Address}: {Hex(now)}, was {Hex(j.Value)}");
        }
        return left;
    }

    // ── Speaker safety ──

    /// <summary>Mutes every output for the passes that write settings, noting
    /// each mute first so the <c>finally</c> unmutes exactly what was playing.
    /// True when every output reads muted.</summary>
    private bool MuteAllOutputs()
    {
        if (!Implemented(VC.ROUTE.OUTPUT_MUTE, set: true)) return false;
        bool all = true;
        foreach (var o in Range(_shape.Outputs))
        {
            Note(VC.ROUTE.OUTPUT_MUTE, o);
            if (!Same(ReadData(VC.ROUTE.OUTPUT_MUTE, o), U8(1))) _d.SetOutputMute(o, true);
        }
        foreach (var o in Range(_shape.Outputs))
            all &= Same(ReadUntil(VC.ROUTE.OUTPUT_MUTE, o, U8(1)), U8(1));
        Log(all ? $"  all {_shape.Outputs} outputs muted for the setter and action passes" : "  MUTING FAILED");
        return all;
    }

    /// <summary>SetOutputMute, in the safe direction only: an unmuted output is
    /// muted and unmuted again. Run before the global mute, as it needs one that
    /// is playing. A board with every output muted skips it.</summary>
    private void MuteCase()
    {
        if (!Implemented(VC.ROUTE.OUTPUT_MUTE, set: true)) return;
        ushort? playing = Range(_shape.Outputs).Cast<ushort?>()
            .FirstOrDefault(o => Same(ReadData(VC.ROUTE.OUTPUT_MUTE, o!.Value), U8(0)));
        if (playing is not { } o) { Log("  SetOutputMute: every output is muted; unmuting one is not tested"); return; }
        ushort? other = Range(_shape.Outputs).Cast<ushort?>().FirstOrDefault(x => x != o);
        Run(new AppCase("SetOutputMute", VC.ROUTE.OUTPUT_MUTE, new[] { U8(1) }, _ => _d.SetOutputMute(o, true))
            { Address = o, Neighbour = other });
    }

    // ── Pass 1: GET ──

    /// <summary>Reads the board's page list and walks the one-index kinds, so
    /// <see cref="Addresses"/> can enumerate every address. Read-only.</summary>
    private void PrepareAddresses()
    {
        if (ReadData(VC.SYS.PAGE_LIST) is { } list)
        {
            _boardPages = Enumerable.Range(0, list.Length / 2).Select(i => (ushort)list[i * 2]).ToList();
            Log($"  board lists pages {string.Join(", ", _boardPages.Select(p => $"0x{p:X2}"))}");
        }
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasGet && SweepWalkKinds.Contains(i.Address)
                     && Implemented(i.Command, set: false)))
            Walk(info);
        // A SET-only command of a walked kind uses its GET sibling's count.
        if (!_walked.ContainsKey(VC.OUTPUT.TYPE.Id) && _walked.TryGetValue(VC.OUTPUT.PIN.Id, out var pins))
            _walked[VC.OUTPUT.TYPE.Id] = pins;
    }

    private void GetSweep()
    {
        Log("");
        Log("== GET sweep");
        PrepareAddresses();

        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasGet))
        {
            var c = info.Command;
            if (!Implemented(c, set: false))
            {
                _notBuilt.Add(c.Id);
                // The board must really refuse what it says it lacks: a raw
                // transfer, past the facade's own check against the list.
                var raw = _d.Transport.ControlIn(c.Number, 0, c.WIndex(2), 64, out var d);
                if (raw == LinkStatus.Ok)
                    Fail($"{Name(c)} is not listed in PAGE_COMMANDS but answered {d.Length} bytes");
                Log($"  {Name(c)}: not in this build (build {info.Build ?? "-"})");
                continue;
            }
            bool allOK = true;
            foreach (var addr in Addresses(info))
            {
                var status = Read(c, addr, out var d);
                if (status == LinkStatus.Ok)
                {
                    if (FixedLength(c) is { } n)
                    {
                        if (d.Length != n)
                        {
                            allOK = false;
                            Fail($"{Name(c)} @{Addr(addr)} answered {d.Length} bytes, registry says {n}");
                        }
                    }
                    else if (d.Length == 0)
                    {
                        allOK = false;
                        Fail($"{Name(c)} @{Addr(addr)} answered nothing");
                    }
                }
                else
                {
                    allOK = false;
                    Fail($"{Name(c)} @{Addr(addr)} refused: {status}");
                }
            }
            if (allOK) _getOK.Add(c.Id);
        }
        Log($"  {_getOK.Count} GETs answered correctly, {_notBuilt.Count} not in this build");
    }

    // ── Pass 2: identity SET ──

    /// <summary>Settable commands whose SET payload is not the GET reply, so
    /// writing the reply back would not be an identity write. RADIO.WIFI_SCAN's
    /// GET is the scan status and its SET starts a scan for an SSID: on a radio
    /// board the Mac's sweep would start a scan for the status bytes. A Windows
    /// addition, logged as not written.</summary>
    private static readonly HashSet<ushort> NotIdentity = new() { VC.RADIO.WIFI_SCAN.Id };

    /// <summary>The device settings the flash pass owns: it changes each one,
    /// reads it back and puts it back. The plain sweep never writes them, not
    /// even with their own value (the device stores what it is given).</summary>
    private static readonly HashSet<ushort> FlashPassOwns = new()
    {
        VC.SYS.DEVICE_NAME.Id, VC.INPUT.SOURCE_NAME.Id, VC.STORE.PRESET_NAME.Id, VC.STORE.STARTUP.Id,
        VC.STORE.SAVE_POLICY.Id, VC.STORE.PRESET_RECALL.Id, VC.ROUTE.STARTUP_VOLUME.Id, VC.OUTPUT.LATENCY.Id,
        VC.OUTPUT.DAC_MUTE_CONFIG.Id, VC.XPORT.UART_CONFIG.Id, VC.XPORT.I2C_CONFIG.Id,
    };

    /// <summary>One channel's gain or delay, leaving its link behind: the board
    /// answers VC_ERR_STATE on a channel whose link holds that setting identical,
    /// so a write of its own value is refused there by design.</summary>
    private static readonly HashSet<ushort> LinkedChannelWrites = new() { VC.LINK.CHANNEL_GAIN.Id, VC.LINK.CHANNEL_DELAY.Id };

    /// <summary>Never written, even with their own value: flash writes, the
    /// bulk image and the settings the flash pass owns are out of scope for a
    /// bench sweep.</summary>
    private static bool IdentityEligible(VendorCommandInfo info)
    {
        if (!info.HasGet || !info.HasSet || info.GetLength.Bytes is not { } n) return false;
        if (info.Flags.HasFlag(VendorCommandFlags.Flash) || info.Flags.HasFlag(VendorCommandFlags.Bulk)) return false;
        if (NotIdentity.Contains(info.Command.Id) || FlashPassOwns.Contains(info.Command.Id)) return false;
        return n >= info.SetMin && n <= info.SetMax;
    }

    private void IdentitySweep()
    {
        Log("");
        Log("== Identity SET sweep");
        var skipped = new List<string>();
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasSet))
        {
            var c = info.Command;
            if (!IdentityEligible(info)) { skipped.Add(Name(c)); continue; }
            if (!Implemented(c, set: true)) continue;
            bool allOK = true;
            foreach (var addr in Addresses(info))
            {
                if (ReadData(c, addr) is not { } before)
                {
                    allOK = false;
                    Fail($"{Name(c)} @{Addr(addr)}: no value to write back");
                    continue;
                }
                if (c.Id == VC.MEAS.SIGGEN_CONFIG.Id && SiggenConfig.FromBytes(before) is { IsUnconfigured: true })
                {
                    // Never set up: no output selected, which the board rightly
                    // refuses as a SET, so it cannot be written back (the app
                    // fills in defaults first). Nothing to prove here.
                    Log($"  {Name(c)}: never configured on this board (no output selected), not written");
                    continue;
                }
                Note(c, addr, before);
                var status = _d.SetAndWait(c, addr, before);
                if (status == LinkStatus.VcState && LinkedChannelWrites.Contains(c.Id))
                {
                    Log($"  {Name(c)} @{Addr(addr)}: refused, the channel's link holds this setting identical");
                    continue;
                }
                if (status != LinkStatus.Ok)
                {
                    allOK = false;
                    Fail($"{Name(c)} @{Addr(addr)}: writing its own value back was refused ({status}), value {Hex(before)}");
                    continue;
                }
                var after = ReadUntil(c, addr, before);
                if (!Same(after, before))
                {
                    allOK = false;
                    Fail($"{Name(c)} @{Addr(addr)}: read back {Hex(after)} after writing {Hex(before)}");
                }
            }
            if (allOK) _setOK.Add(c.Id);
        }
        Log($"  {_setOK.Count} SETs accepted their own value; not written: {string.Join(", ", skipped)}");
    }

    // ── Pass 3: app setters ──

    private sealed record AppCase(string Label, VendorCommand Command, byte[][] Candidates, Action<int> Act)
    {
        public ushort Address { get; init; }
        /// <summary>An address that must not change while <see cref="Address"/> is written.</summary>
        public ushort? Neighbour { get; init; }
        /// <summary>Other settings the write can disturb, put back after the main
        /// one in this order (the tube's type must come last).</summary>
        public (VendorCommand Command, ushort Address)[] RestoreAfter { get; init; } = Array.Empty<(VendorCommand, ushort)>();
        /// <summary>For setters that answer a PIN_CONFIG_* / CS status: the status
        /// of the act. A documented refusal is recorded, not failed.</summary>
        public Func<int, byte>? Status { get; init; }
        /// <summary>Speaker safety: whether moving from the current value (first
        /// argument) to a candidate (second) is the safe direction (a lower gain, a
        /// lower threshold, a limiter switched on, an output switched off). Null
        /// when either direction is harmless with the outputs muted.</summary>
        public Func<byte[], byte[], bool>? Safe { get; init; }
    }

    /// <summary>Setters whose refusal is a documented answer rather than a fault.</summary>
    private readonly List<string> _refusedAsDocumented = new();

    private static bool Lower(byte[] now, byte[] next) => F32At(next) < F32At(now);
    private static bool IsOne(byte[] _, byte[] next) => next.Length > 0 && next[0] == 1;
    private static bool IsZero(byte[] _, byte[] next) => next.Length > 0 && next[0] == 0;
    private static bool FloatOne(byte[] _, byte[] next) => F32At(next) == 1f;

    private void Run(AppCase c)
    {
        if (c.Neighbour == c.Address) c = c with { Neighbour = null };
        var cmd = c.Command;
        if (!Implemented(cmd, set: true)) { Log($"  {c.Label}: not in this build"); return; }
        if (ReadData(cmd, c.Address) is not { } before) { Fail($"{c.Label}: {Name(cmd)} could not be read"); return; }
        var neighbourBefore = c.Neighbour is { } nb ? ReadData(cmd, nb) : null;
        int pick = Array.FindIndex(c.Candidates, x => !Same(x, before) && (c.Safe == null || c.Safe(before, x)));
        if (pick < 0)
        {
            if (c.Candidates.Any(x => !Same(x, before)))
                Log($"  {c.Label}: skipped, no candidate in the safe direction from {Hex(before)}");
            else
                Fail($"{c.Label}: every candidate equals the current value");
            return;
        }
        var want = c.Candidates[pick];
        var extras = c.RestoreAfter.Select(x => ReadData(x.Command, x.Address)).ToArray();
        Note(cmd, c.Address, before);
        if (c.Neighbour is { } nn && neighbourBefore != null) Note(cmd, nn, neighbourBefore);
        for (int i = 0; i < c.RestoreAfter.Length; i++)
            if (extras[i] is { } e) Note(c.RestoreAfter[i].Command, c.RestoreAfter[i].Address, e);
        bool ok = false;
        try
        {
            if (c.Status is { } statusOf)
            {
                byte status = statusOf(pick);
                if (status != PinConfigResult.Success)
                {
                    // A documented refusal leaves the value alone; the status is
                    // the board's own reason, mapped back by the app. Anything
                    // else is a failure, and the finally below puts the value back.
                    bool unchanged = Same(ReadData(cmd, c.Address), before);
                    if (status == 0xFF || !unchanged)
                        Fail($"{c.Label}: status {status}, value {(unchanged ? "unchanged" : "CHANGED")}");
                    else
                    {
                        _refusedAsDocumented.Add($"{c.Label}: status {status}");
                        Log($"  {c.Label}: refused with status {status}, value unchanged");
                    }
                    return;
                }
            }
            else
            {
                c.Act(pick);
            }
            var got = ReadUntil(cmd, c.Address, want);
            ok = Same(got, want);
            if (!ok) Fail($"{c.Label}: {Name(cmd)} reads {Hex(got)}, expected {Hex(want)}");
            if (c.Neighbour is { } n)
            {
                var after = ReadData(cmd, n);
                if (!Same(after, neighbourBefore) && !(after == null && neighbourBefore == null))
                {
                    ok = false;
                    Fail($"{c.Label}: neighbour @{Addr(n)} changed {Hex(neighbourBefore)} -> {Hex(after)}");
                }
            }
        }
        finally
        {
            // Put it back with the raw SET the identity pass already proved, on
            // every path out (a refusal that changed the value, an exception).
            if (!Same(ReadData(cmd, c.Address), before))
            {
                var restoreStatus = _d.SetAndWait(cmd, c.Address, before);
                var restored = ReadUntil(cmd, c.Address, before);
                if (restoreStatus != LinkStatus.Ok || !Same(restored, before))
                {
                    ok = false;
                    Fail($"{c.Label}: restore failed ({restoreStatus}), reads {Hex(restored)}, was {Hex(before)}");
                }
            }
            if (c.Neighbour is { } n2 && neighbourBefore != null && !Same(ReadData(cmd, n2), neighbourBefore))
                _d.SetAndWait(cmd, n2, neighbourBefore);
            for (int i = 0; i < c.RestoreAfter.Length; i++)
                if (extras[i] is { } value) _d.SetAndWait(c.RestoreAfter[i].Command, c.RestoreAfter[i].Address, value);
            for (int i = 0; i < c.RestoreAfter.Length; i++)
            {
                if (extras[i] is not { } value) continue;
                var back = ReadUntil(c.RestoreAfter[i].Command, c.RestoreAfter[i].Address, value);
                if (!Same(back, value))
                {
                    ok = false;
                    Fail($"{c.Label}: {Name(c.RestoreAfter[i].Command)}@{c.RestoreAfter[i].Address} not restored: {Hex(back)}, was {Hex(value)}");
                }
            }
        }
        if (ok) _appSetOK.Add(cmd.Id);
    }

    private void AppSetterPass()
    {
        Log("");
        Log("== App setters (DspDevice, the encoders the view model calls)");
        var d = _d;
        // An output channel for crossover bands: the second output, as the Mac's
        // chOut1 + 1. Addresses are wire channels; the facade takes app ids.
        int outCh = _shape.Inputs + 1;
        int appOut = ChannelMap.WireToApp(outCh, _shape.Inputs);
        int lastIn = Math.Max(_shape.Inputs - 1, 1);
        ushort o = (ushort)Math.Min(2, _shape.Outputs - 1);
        static byte[] Band(FilterType type, byte bypass, float freq, float q, float gain) =>
            Cat(new[] { (byte)type, bypass, (byte)0, (byte)0 }, F32(freq), F32(q), F32(gain));
        static byte[] Route(byte en, byte inv, float gain) => Cat(new[] { en, inv, (byte)0, (byte)0 }, F32(gain));
        var bandParams = new[] { (FilterType.Peaking, 1234f, 1.5f, 3.5f), (FilterType.Peaking, 2500f, 0.75f, -4.25f) };
        var xoParams = new[] { (FilterType.LowPass, 800f), (FilterType.LowPass, 1600f) };
        ushort? limiterNeighbour = LimiterNeighbour(o);

        AppCase FloatCase(string label, VendorCommand c, float[] values, Action<float> set, ushort address = 0, ushort? neighbour = null) =>
            new(label, c, values.Select(F32).ToArray(), i => set(values[i])) { Address = address, Neighbour = neighbour };
        AppCase ByteCase(string label, VendorCommand c, byte[] values, Action<byte> set, ushort address = 0, ushort? neighbour = null) =>
            new(label, c, values.Select(U8).ToArray(), i => set(values[i])) { Address = address, Neighbour = neighbour };
        AppCase BoolCase(string label, VendorCommand c, Action<bool> set, ushort address = 0, ushort? neighbour = null) =>
            new(label, c, new[] { U8(1), U8(0) }, i => set(i == 0)) { Address = address, Neighbour = neighbour };
        AppCase Mask16Case(string label, VendorCommand c, ushort[] values, Action<ushort> set) =>
            new(label, c, values.Select(U16).ToArray(), i => set(values[i]));
        AppCase TubeCase(string label, VendorCommand c, ushort index, float[] values) =>
            new(label, c, values.Select(F32).ToArray(), i => d.SetTubeParam(index, values[i]));
        AppCase UpmixCase(string label, VendorCommand c, ushort param, float[] values, int profile = 0) =>
            new(label, c, values.Select(F32).ToArray(), i => d.SetUpmixParam(profile, param, values[i]))
            {
                Address = (ushort)profile,
                Neighbour = profile == 0 ? null : (ushort)0,
            };

        var cases = new List<AppCase>
        {
            // ROUTE
            // Volumes and gains only ever go down from where they are.
            FloatCase("SetMasterVolume", VC.ROUTE.MASTER_VOLUME, new[] { -20f, -31.5f, -45f, -60f, -80f }, v => d.SetMasterVolume(v)) with { Safe = Lower },
            FloatCase("SetUserVolume", VC.ROUTE.USER_VOLUME, new[] { -7.25f, -12.5f, -24f, -40f }, v => d.SetUserVolume(v)) with { Safe = Lower },
            FloatCase("SetInputPreamp", VC.ROUTE.PREAMP, new[] { 2f, -3.5f, -9f, -15f }, v => d.SetInputPreamp(lastIn, v), (ushort)lastIn, 0) with { Safe = Lower },
            FloatCase("SetDelay", VC.ROUTE.CHANNEL_DELAY, new[] { 3f, 7f }, v => d.SetDelay(appOut, v), (ushort)outCh, 0),
            FloatCase("SetOutputGain", VC.ROUTE.OUTPUT_GAIN, new[] { -2f, -6.5f, -12f, -20f }, v => d.SetOutputGain(o, v), o, 0) with { Safe = Lower },
            // SetOutputMute runs before the outputs are muted (MuteCase).
            FloatCase("SetOutputDelay", VC.ROUTE.OUTPUT_DELAY, new[] { 4f, 9f }, v => d.SetOutputDelay(o, v), o, 0),
            new("SetMatrixRoute", VC.ROUTE.MATRIX_ROUTE, new[] { Route(1, 1, -4.5f), Route(1, 0, -9f) },
                i => d.SetMatrixRoute(1, o, true, i == 0, new[] { -4.5f, -9f }[i]))
                { Address = (ushort)(1 << 8 | o), Neighbour = (ushort)(o << 8 | 1) },
            // FILTER
            new("SetFilter", VC.FILTER.BAND, bandParams.Select(b => Band(b.Item1, 0, b.Item2, b.Item3, b.Item4)).ToArray(),
                i => { var b = bandParams[i]; d.SetFilter(appOut, 2, new FilterParams(b.Item1, b.Item2, b.Item3, b.Item4)); })
                { Address = (ushort)(outCh << 8 | 2), Neighbour = (ushort)(outCh << 8 | 1) },
            new("SetFilter (crossover band)", VC.FILTER.BAND, xoParams.Select(b => Band(b.Item1, 0, b.Item2, 0.707f, 0)).ToArray(),
                i => { var b = xoParams[i]; d.SetFilter(appOut, CrossoverFilter.XoverBandBase + 1, new FilterParams(b.Item1, b.Item2, 0.707f, 0)); })
                { Address = (ushort)(outCh << 8 | 21), Neighbour = (ushort)(outCh << 8 | 20) },
            new("SetChannelNameOnDevice", VC.ROUTE.CHANNEL_NAME, new[] { Name32("Sweep Ch A"), Name32("Sweep Ch B") },
                i => d.SetChannelNameOnDevice(appOut, new[] { "Sweep Ch A", "Sweep Ch B" }[i])) { Address = (ushort)outCh, Neighbour = 0 },
            BoolCase("SetBypass", VC.FILTER.EQ_BYPASS, v => d.SetBypass(v)),
            // DYN
            // A threshold only goes down. The neighbour that must not move is an
            // output outside o's link group: a write to a linked output sets
            // every member (limiter.c).
            FloatCase("SetLimiterParam(threshold)", VC.DYN.LIMITER_THRESHOLD, new[] { -6f, -9f, -12f, -18f, -24f },
                v => d.SetLimiterParam(o, LimiterParam.ThresholdDb, v), o, limiterNeighbour) with { Safe = Lower },
            FloatCase("SetLimiterParam(release)", VC.DYN.LIMITER_RELEASE, new[] { 100f, 250f }, v => d.SetLimiterParam(o, LimiterParam.ReleaseMs, v), o, limiterNeighbour),
            BoolCase("SetLevellerEnabled", VC.DYN.LEVELLER_ENABLE, v => d.SetLevellerEnabled(v)),
            FloatCase("SetLevellerAmount", VC.DYN.LEVELLER_AMOUNT, new[] { 30f, 60f }, v => d.SetLevellerAmount(v)),
            ByteCase("SetLevellerSpeed", VC.DYN.LEVELLER_SPEED, new byte[] { 0, 1 }, v => d.SetLevellerSpeed(v)),
            FloatCase("SetLevellerMaxGain", VC.DYN.LEVELLER_MAX_GAIN, new[] { 6f, 12f }, v => d.SetLevellerMaxGain(v)),
            BoolCase("SetLevellerLookahead", VC.DYN.LEVELLER_LOOKAHEAD, v => d.SetLevellerLookahead(v)),
            FloatCase("SetLevellerGate", VC.DYN.LEVELLER_GATE, new[] { -60f, -50f }, v => d.SetLevellerGate(v)),
            new("SetLevellerMasks", VC.DYN.LEVELLER_MASKS, new[] { new byte[] { 0x03, 0x01 }, new byte[] { 0x01, 0x03 } },
                i => d.SetLevellerMasks(new byte[] { 0x03, 0x01 }[i], new byte[] { 0x01, 0x03 }[i])),
            BoolCase("SetLoudnessEnabled", VC.DYN.LOUDNESS_ENABLE, v => d.SetLoudnessEnabled(v)),
            FloatCase("SetLoudnessRefSPL", VC.DYN.LOUDNESS_REF, new[] { 75f, 85f }, v => d.SetLoudnessRefSPL(v)),
            FloatCase("SetLoudnessIntensity", VC.DYN.LOUDNESS_INTENSITY, new[] { 50f, 80f }, v => d.SetLoudnessIntensity(v)),
            Mask16Case("SetLoudnessMask", VC.DYN.LOUDNESS_MASK, new ushort[] { 0x0005, 0x0003 }, v => d.SetLoudnessMask(v)),
            // FX: crossfeed
            BoolCase("SetCrossfeedEnabled", VC.FX.CROSSFEED_ENABLE, v => d.SetCrossfeedEnabled(v)),
            ByteCase("SetCrossfeedPreset", VC.FX.CROSSFEED_PRESET, new byte[] { 0, 1 }, v => d.SetCrossfeedPreset(v)),
            FloatCase("SetCrossfeedFreq", VC.FX.CROSSFEED_FREQ, new[] { 700f, 900f }, v => d.SetCrossfeedFreq(v)),
            FloatCase("SetCrossfeedFeed", VC.FX.CROSSFEED_FEED, new[] { 6f, 9f }, v => d.SetCrossfeedFeed(v)),
            BoolCase("SetCrossfeedItd", VC.FX.CROSSFEED_ITD, v => d.SetCrossfeedItd(v)),
            ByteCase("SetCrossfeedOutputs", VC.FX.CROSSFEED_OUTPUTS, new byte[] { 0x01, 0x03 }, v => d.SetCrossfeedOutputs(v)),
            // FX: spatializer
            ByteCase("SetSpatialByte(enable)", VC.FX.SPATIAL_ENABLE, new byte[] { 1, 0 }, v => d.SetSpatialByte(VC.FX.SPATIAL_ENABLE, v)),
            ByteCase("SetSpatialByte(mode)", VC.FX.SPATIAL_MODE, new byte[] { 1, 0 }, v => d.SetSpatialByte(VC.FX.SPATIAL_MODE, v)),
            ByteCase("SetSpatialByte(pairs)", VC.FX.SPATIAL_PAIRS, new byte[] { 0x02, 0x03 }, v => d.SetSpatialByte(VC.FX.SPATIAL_PAIRS, v)),
            FloatCase("SetSpatialFloat(width)", VC.FX.SPATIAL_WIDTH, new[] { 140f, 90f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_WIDTH, v)),
            FloatCase("SetSpatialFloat(bass width)", VC.FX.SPATIAL_BASS_WIDTH, new[] { 160f, 110f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_BASS_WIDTH, v)),
            FloatCase("SetSpatialFloat(shelf)", VC.FX.SPATIAL_SHELF, new[] { 600f, 900f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_SHELF, v)),
            FloatCase("SetSpatialFloat(span)", VC.FX.SPATIAL_SPAN, new[] { 15f, 20f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_SPAN, v)),
            FloatCase("SetSpatialFloat(atten)", VC.FX.SPATIAL_ATTEN, new[] { 5f, 8f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_ATTEN, v)),
            FloatCase("SetSpatialFloat(mid)", VC.FX.SPATIAL_MID, new[] { 50f, 75f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_MID, v)),
            FloatCase("SetSpatialFloat(trim)", VC.FX.SPATIAL_TRIM, new[] { -3f, -6f }, v => d.SetSpatialFloat(VC.FX.SPATIAL_TRIM, v)),
            // FX: subharmonic synth
            BoolCase("SetSubharmEnabled", VC.FX.SUBHARM_ENABLE, v => d.SetSubharmEnabled(v)),
            FloatCase("SetSubharmLow", VC.FX.SUBHARM_LOW, new[] { -6f, -12f }, v => d.SetSubharmLow(v)),
            FloatCase("SetSubharmHigh", VC.FX.SUBHARM_HIGH, new[] { -6f, -12f }, v => d.SetSubharmHigh(v)),
            FloatCase("SetSubharmTop", VC.FX.SUBHARM_TOP, new[] { -6f, -12f }, v => d.SetSubharmTop(v)),
            FloatCase("SetSubharmBoost", VC.FX.SUBHARM_BOOST, new[] { 3f, 6f }, v => d.SetSubharmBoost(v)),
            Mask16Case("SetSubharmMask", VC.FX.SUBHARM_MASK, new ushort[] { 0x0010, 0x0003 }, v => d.SetSubharmMask(v)),
            ByteCase("SetSubharmSelectMode", VC.FX.SUBHARM_SELECT, new byte[] { 0, 1 }, v => d.SetSubharmSelectMode(v)),
            FloatCase("SetSubharmSelectDepth", VC.FX.SUBHARM_DEPTH, new[] { 50f, 70f }, v => d.SetSubharmSelectDepth(v)),
            FloatCase("SetSubharmSelectHold", VC.FX.SUBHARM_HOLD, new[] { 100f, 200f }, v => d.SetSubharmSelectHold(v)),
            FloatCase("SetSubharmCeiling", VC.FX.SUBHARM_CEILING, new[] { -12f, -6f }, v => d.SetSubharmCeiling(v)),
            BoolCase("SetSubharmLinkPairs", VC.FX.SUBHARM_LINK, v => d.SetSubharmLinkPairs(v)),
            BoolCase("SetSubharmSolo", VC.FX.SUBHARM_SOLO, v => d.SetSubharmSolo(v)),
            // FX: psychoacoustic bass
            BoolCase("SetPsybassEnabled", VC.FX.PSYBASS_ENABLE, v => d.SetPsybassEnabled(v)),
            FloatCase("SetPsybassCutoff", VC.FX.PSYBASS_CUTOFF, new[] { 100f, 120f }, v => d.SetPsybassCutoff(v)),
            FloatCase("SetPsybassHarmonics", VC.FX.PSYBASS_HARMONICS, new[] { -12f, -6f }, v => d.SetPsybassHarmonics(v)),
            FloatCase("SetPsybassDrive", VC.FX.PSYBASS_DRIVE, new[] { 3f, 6f }, v => d.SetPsybassDrive(v)),
            FloatCase("SetPsybassCharacter", VC.FX.PSYBASS_CHARACTER, new[] { 30f, 60f }, v => d.SetPsybassCharacter(v)),
            FloatCase("SetPsybassOriginal", VC.FX.PSYBASS_ORIGINAL, new[] { -6f, -3f }, v => d.SetPsybassOriginal(v)),
            Mask16Case("SetPsybassMask", VC.FX.PSYBASS_MASK, new ushort[] { 0x0010, 0x0003 }, v => d.SetPsybassMask(v)),
            // FX: tube (all float32 on the wire). The knob edits on a stock type
            // switch it to Custom, so only the type-independent parameters here.
            TubeCase("SetTubeParam(enable)", VC.FX.TUBE_ENABLE, TubeParam.Enabled, new[] { 1f, 0f }),
            TubeCase("SetTubeParam(mask)", VC.FX.TUBE_OUTPUT_MASK, TubeParam.OutputMask, new[] { 5f, 3f }),
            TubeCase("SetTubeParam(rectifier)", VC.FX.TUBE_RECTIFIER, TubeParam.Rectifier, new[] { 0f, 1f }),
            TubeCase("SetTubeParam(xfmr)", VC.FX.TUBE_XFMR_ENABLE, TubeParam.XfmrEnabled, new[] { 1f, 0f }),
            TubeCase("SetTubeParam(mix)", VC.FX.TUBE_MIX, TubeParam.MixPct, new[] { 50f, 80f }),
            TubeCase("SetTubeParam(trim)", VC.FX.TUBE_TRIM, TubeParam.TrimDb, new[] { -3f, -1f }),
            // INPUT / CLOCK
            BoolCase("SetLgSoundSyncEnabled", VC.INPUT.LG_SOUND_SYNC_ENABLE, v => d.SetLgSoundSyncEnabled(v)),
            new("SetInputRate", VC.INPUT.I2S_RX_RATE, new[] { U32(48000), U32(44100) }, i => d.SetInputRate(new uint[] { 48000, 44100 }[i])),
            new("SetMckMultiplier", VC.CLOCK.MCK_MULTIPLIER, new[] { U8(1), U8(0) }, i => d.SetMckMultiplier(new[] { 256, 128 }[i])),
            // CS: names
            new("SetCsName", VC.CS.SLOT_NAME, new[] { Name32("Sweep A"), Name32("Sweep B") },
                i => d.SetCsName(2, new[] { "Sweep A", "Sweep B" }[i])) { Address = 2, Neighbour = 0 },
            // Upmixer (RP2350 only), profile 0.
            UpmixCase("SetUpmixParam(strength)", VC.FX.UPMIX_STRENGTH, UpmixParam.Strength, new[] { 50f, 80f }),
            UpmixCase("SetUpmixParam(centre width)", VC.FX.UPMIX_CENTER_WIDTH, UpmixParam.CenterWidth, new[] { 40f, 60f }),
            UpmixCase("SetUpmixParam(attack)", VC.FX.UPMIX_ATTACK, UpmixParam.Attack, new[] { 20f, 50f }),
            UpmixCase("SetUpmixParam(release)", VC.FX.UPMIX_RELEASE, UpmixParam.Release, new[] { 200f, 400f }),
            UpmixCase("SetUpmixParam(surround delay)", VC.FX.UPMIX_SUR_DELAY, UpmixParam.SurroundDelay, new[] { 10f, 15f }),
            UpmixCase("SetUpmixParam(surround mode)", VC.FX.UPMIX_SURROUND_MODE, UpmixParam.SurroundMode, new[] { 0f, 1f }),
            UpmixCase("SetUpmixParam(centre mode)", VC.FX.UPMIX_CENTER_MODE, UpmixParam.CenterMode, new[] { 0f, 1f }),
            // Upmixer v2: profile-addressed parameters, written to profile 1 with
            // profile 0 as the neighbour that must not move.
            UpmixCase("SetUpmixParam(strength, profile 1)", VC.FX.UPMIX_STRENGTH, UpmixParam.Strength, new[] { 45f, 65f }, 1),
            UpmixCase("SetUpmixParam(source A, profile 1)", VC.FX.UPMIX_SOURCE_A, UpmixParam.SourceA, new[] { 2f, 3f }, 1),
            UpmixCase("SetUpmixParam(source B, profile 1)", VC.FX.UPMIX_SOURCE_B, UpmixParam.SourceB, new[] { 4f, 5f }, 1),
            UpmixCase("SetUpmixParam(active counts, profile 1)", VC.FX.UPMIX_ACTIVE_COUNTS, UpmixParam.ActiveCounts, new[] { 4f, 12f }, 1),
            UpmixCase("SetUpmixParam(back offset, profile 1)", VC.FX.UPMIX_BACK_OFFSET, UpmixParam.BackOffset, new[] { 3f, 5f }, 1),
            new("SetUpmixRoute", VC.FX.UPMIX_ROUTE,
                new[] { new byte[] { 0x10, 0x00, unchecked((byte)(sbyte)-6), 0 }, new byte[] { 0x20, 0x00, 4, 1 } },
                i => d.SetUpmixRoute(1, Upmix.GenSA, new[] { new UpmixRoute(0x10, -6, false), new UpmixRoute(0x20, 4, true) }[i]))
                { Address = (ushort)(1 << 8 | Upmix.GenSA), Neighbour = (ushort)Upmix.GenSA },
        };

        // Macro step 2 of macro 3: a valid step (master volume SET) that two
        // pre-delays tell apart. Nothing fires it; the original record is
        // written back after.
        ushort stepAddr = (2 << 8) | 3;
        if (Implemented(VC.CS.MACRO_STEP, set: true))
        {
            var variants = new ushort[] { 7, 9 }.Select(delay => new CsMacroStep
            {
                Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Set, Value = -20, PreDelay = delay,
            }).ToArray();
            cases.Add(new("SetCsMacroStep", VC.CS.MACRO_STEP, variants.Select(v => v.ToBytes()).ToArray(),
                i => d.SetCsMacroStep(3, 2, variants[i])) { Address = stepAddr, Neighbour = (3 << 8) | 2 });
            // A step acts on the outputs in its own set: output 1, then 1 and 2.
            var sets = new ushort[] { 0x0001, 0x0003 }.Select(t => new CsMacroStep
            {
                Noun = (byte)CsNoun.OutputGain, Action = (byte)CsAction.Set, Targets = t, Value = -20,
            }).ToArray();
            cases.Add(new("SetCsMacroStep (channel set)", VC.CS.MACRO_STEP, sets.Select(v => v.ToBytes()).ToArray(),
                i => d.SetCsMacroStep(3, 2, sets[i])) { Address = stepAddr, Neighbour = (3 << 8) | 2 });
        }

        cases.AddRange(MoreCases(outCh, appOut, o));
        foreach (var c in cases) Run(c);
        AuxPass();
        AdatInputEnablePass();
        IrLearnPass();
        MacroFirePass();
        Log($"  {_appSetOK.Count} commands verified through the app's setters ({cases.Count} cases)");
        if (_refusedAsDocumented.Count > 0)
            Log($"  refused as documented (review): {string.Join("; ", _refusedAsDocumented)}");
    }

    // ── Pass 3b: setters the first Mac version left to identity writes ──

    /// <summary>GPIOs no function claims, by the board's own claim list, stored
    /// claims included, so a pin move never lands on something in use.</summary>
    private List<byte> FreePins()
    {
        if (ReadData(VC.SYS.PIN_STATE) is not { } stateRaw || PinStateReply.Decode(stateRaw) is not { } state) return new();
        if (_d.Get(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var claimsRaw) != LinkStatus.Ok
            || PinClaimsReply.Decode(claimsRaw) is not { } claims) return new();
        var taken = claims.Claims.Select(c => c.Gpio).ToHashSet();
        return state.Gpios.Where(g => !taken.Contains(g)).ToList();
    }

    private static byte[] Edited(byte[] raw, int offset, byte[] bytes)
    {
        var d = (byte[])raw.Clone();
        Array.Copy(bytes, 0, d, offset, bytes.Length);
        return d;
    }

    private ushort? EmptySlot(VendorCommand c, int n) =>
        Range(n).Reverse().Cast<ushort?>().FirstOrDefault(i => ReadData(c, i!.Value) is { } r && r.All(b => b == 0));

    /// <summary>An output whose limiter does not follow <paramref name="o"/>'s:
    /// outside its link group (group 0 is unlinked). Null when every other
    /// output is in the same group.</summary>
    private ushort? LimiterNeighbour(ushort o)
    {
        byte Group(ushort x) => F32At(ReadData(VC.DYN.LIMITER_LINK_GROUP, x)) is { } g ? (byte)g : (byte)0;
        byte mine = Group(o);
        return Range(_shape.Outputs).Cast<ushort?>().FirstOrDefault(x => x != o && (mine == 0 || Group(x!.Value) != mine));
    }

    private List<AppCase> MoreCases(int outCh, int appOut, ushort o)
    {
        var d = _d;
        var cases = new List<AppCase>();
        var gpios = FreePins();
        var pairs = gpios.Where(g => gpios.Contains((byte)(g + 1))).ToList();
        Log($"  free GPIOs: {string.Join(", ", gpios)}");

        void PinCase(string label, VendorCommand cmd, ushort addr, ushort? neighbour, IEnumerable<byte> pins, Func<byte, byte> set)
        {
            var use = pins.Take(2).ToArray();
            if (use.Length == 0) { Log($"  {label}: no free GPIO to move to"); return; }
            cases.Add(new(label, cmd, use.Select(p => new[] { p }).ToArray(), _ => { })
                { Address = addr, Neighbour = neighbour, Status = i => set(use[i]) });
        }
        // Indexes come from the board (the GET sweep walked each kind), not
        // from the RP2350's counts: an RP2040 has two S/PDIF instances and one
        // I2S RX pair. The last index is moved, with the one below as neighbour.
        int Count(VendorCommand c) => _walked.TryGetValue(c.Id, out var n) ? n : 0;
        void LastIndexPin(string label, VendorCommand cmd, Func<byte, int, byte> set)
        {
            int n = Count(cmd);
            if (n == 0) { Log($"  {label}: no addresses on this board"); return; }
            int last = n - 1;
            PinCase($"{label}({last})", cmd, (ushort)last, last > 0 ? (ushort)(last - 1) : null, gpios, p => set(p, last));
        }
        LastIndexPin("SetOutputPin", VC.OUTPUT.PIN, (p, i) => d.SetOutputPin(i, p));
        PinCase("SetSpdifRxPin(0)", VC.INPUT.SPDIF_RX_PIN, 0, null, gpios, p => d.SetSpdifRxPin(p, 0));
        if (Count(VC.INPUT.SPDIF_RX_PIN) > 1) LastIndexPin("SetSpdifRxPin", VC.INPUT.SPDIF_RX_PIN, (p, i) => d.SetSpdifRxPin(p, i));
        LastIndexPin("SetI2sRxPin", VC.INPUT.I2S_RX_PIN, (p, i) => d.SetI2sRxPin(p, i));
        PinCase("SetAdatPin", VC.OUTPUT.ADAT_TX_PIN, 0, null, gpios, p => d.SetAdatPin(p));
        PinCase("SetAdatInputPin", VC.INPUT.ADAT_RX_PIN, 0, null, gpios, p => d.SetAdatInputPin(p));
        // MCK must sit on a clock-output pin.
        PinCase("SetMckPin", VC.CLOCK.MCK_PIN, 0, null, gpios.Where(g => g is 13 or 15 or 21 or 23 or 24 or 25), p => d.SetMckPin(p));
        if (Count(VC.CLOCK.I2S_BCK_PIN) > 1) PinCase("SetI2SBckPin(slave)", VC.CLOCK.I2S_BCK_PIN, 1, 0, pairs, p => d.SetI2SBckPin(p, 1));
        else Log("  SetI2SBckPin(slave): one BCK role on this board");

        void StatusCase(string label, VendorCommand cmd, ushort addr, ushort? neighbour, byte[] values, Func<byte, byte> set) =>
            cases.Add(new(label, cmd, values.Select(v => new[] { v }).ToArray(), _ => { })
                { Address = addr, Neighbour = neighbour, Status = i => set(values[i]) });
        StatusCase("SetAdatEnable", VC.OUTPUT.ADAT_TX_ENABLE, 0, null, new byte[] { 1, 0 }, v => d.SetAdatEnable(v == 1));
        StatusCase("SetAdatInputEnable", VC.INPUT.ADAT_RX_ENABLE, 0, null, new byte[] { 1, 0 }, v => d.SetAdatInputEnable(v == 1));
        StatusCase("SetAdatInputClockMode", VC.INPUT.ADAT_RX_CLOCK_MODE, 0, null, new byte[] { 1, 0 }, v => d.SetAdatInputClockMode(v));
        StatusCase("SetMckEnable", VC.CLOCK.MCK_ENABLE, 0, null, new byte[] { 1, 0 }, v => d.SetMckEnable(v == 1));
        // The count is a store while the block is off; the block's own switch
        // is toggled like the I2S one below.
        StatusCase("SetSpdifRxCount", VC.INPUT.SPDIF_RX_COUNT, 0, null, new byte[] { 2, 1 }, v => d.SetSpdifRxCount(v));
        StatusCase("SetI2sInputEnable", VC.INPUT.I2S_RX_ENABLE, 0, null, new byte[] { 1, 0 }, v => d.SetI2sInputEnable(v == 1));
        StatusCase("SetI2sInputChannels", VC.INPUT.I2S_RX_CHANNELS, 0, null, new byte[] { 4, 2 }, v => d.SetI2sInputChannels(v));
        StatusCase("SetI2SClockPinMode", VC.CLOCK.I2S_CLOCK_PIN_MODE, 0, null, new byte[] { 1, 0 }, v => d.SetI2SClockPinMode(v));
        if (Count(VC.OUTPUT.TYPE) is var slots and > 0)
        {
            int slot = slots - 1;
            StatusCase($"SetOutputType({slot})", VC.OUTPUT.TYPE, (ushort)slot, slot > 0 ? (ushort)0 : null, new byte[] { 1, 0 },
                v => d.SetOutputType(slot, (OutputSlotType)v));
        }

        var tubeKnobs = new (VendorCommand, ushort)[] { (VC.FX.TUBE_BIAS, 0), (VC.FX.TUBE_ASYM, 0), (VC.FX.TUBE_HARDNESS, 0), (VC.FX.TUBE_SAG, 0) };
        var tubeTail = tubeKnobs.Append((VC.FX.TUBE_TYPE, (ushort)0)).ToArray();
        (VendorCommand, ushort)[] Others(VendorCommand c) => tubeTail.Where(t => t.Item1 != c).ToArray();
        AppCase TubeKnob(string label, VendorCommand c, ushort index, float[] values, (VendorCommand, ushort)[]? restore = null) =>
            new(label, c, values.Select(F32).ToArray(), i => d.SetTubeParam(index, values[i]))
                { RestoreAfter = restore ?? Array.Empty<(VendorCommand, ushort)>() };
        AppCase UpmixKnob(string label, VendorCommand c, ushort param, float[] values) =>
            new(label, c, values.Select(F32).ToArray(), i => d.SetUpmixParam(0, param, values[i]));

        // Joining a group copies the group's settings onto the output, which
        // could switch off a limiter that is on: only tested on an output whose
        // limiter is off.
        if (F32At(ReadData(VC.DYN.LIMITER_ENABLE, o)) == 0f)
            cases.Add(new AppCase("SetLimiterParam(link group)", VC.DYN.LIMITER_LINK_GROUP, new[] { F32(4), F32(3) },
                i => d.SetLimiterParam(o, LimiterParam.LinkGroup, new[] { 4f, 3f }[i]))
            {
                Address = o,
                RestoreAfter = new[] { (VC.DYN.LIMITER_ENABLE, o), (VC.DYN.LIMITER_THRESHOLD, o), (VC.DYN.LIMITER_RELEASE, o) },
            });
        else Log($"  SetLimiterParam(link group): output {o}'s limiter is on; joining a group could switch it off, not tested");

        cases.AddRange(new[]
        {
            new AppCase("SetI2SClockMode", VC.CLOCK.I2S_CLOCK_MODE, new[] { U8(1), U8(0) }, i => d.SetI2SClockMode(new byte[] { 1, 0 }[i])),
            new AppCase("SetInputSource", VC.INPUT.SOURCE, new[] { U8(1), U8(0) }, i => d.SetInputSource((InputSource)new byte[] { 1, 0 }[i])),
            // An output is only ever switched off, and a limiter only ever on.
            new AppCase("SetOutputEnable", VC.ROUTE.OUTPUT_ENABLE, new[] { U8(0), U8(1) }, i => d.SetOutputEnable(o, i == 1))
                { Address = o, Safe = IsZero },
            new AppCase("SetLimiterParam(enable)", VC.DYN.LIMITER_ENABLE, new[] { F32(1), F32(0) },
                i => d.SetLimiterParam(o, LimiterParam.Enabled, i == 0 ? 1f : 0f)) { Address = o, Safe = FloatOne },
            new AppCase("SetBandBypass", VC.FILTER.BAND_BYPASS, new[] { U8(1), U8(0) }, i => d.SetBandBypass(appOut, 3, i == 0))
                { Address = (ushort)(outCh << 8 | 3), Neighbour = (ushort)(outCh << 8 | 2) },
            new AppCase("SetBandBypass (crossover band)", VC.FILTER.BAND_BYPASS, new[] { U8(1), U8(0) },
                i => d.SetBandBypass(appOut, CrossoverFilter.XoverBandBase + 2, i == 0))
                { Address = (ushort)(outCh << 8 | 22), Neighbour = (ushort)(outCh << 8 | 21) },
            // A stock type rewrites bias, asymmetry, hardness and sag, and writing
            // any of those makes the type custom, so those come back too and the
            // type is restored last.
            TubeKnob("SetTubeParam(type)", VC.FX.TUBE_TYPE, TubeParam.TubeType, new[] { 1f, 2f }, tubeTail),
            TubeKnob("SetTubeParam(drive)", VC.FX.TUBE_DRIVE, TubeParam.DriveDb, new[] { 6f, 9f }),
            TubeKnob("SetTubeParam(bias)", VC.FX.TUBE_BIAS, TubeParam.BiasPct, new[] { 20f, 40f }, Others(VC.FX.TUBE_BIAS)),
            TubeKnob("SetTubeParam(asym)", VC.FX.TUBE_ASYM, TubeParam.AsymDb, new[] { 1f, 2f }, Others(VC.FX.TUBE_ASYM)),
            TubeKnob("SetTubeParam(hardness)", VC.FX.TUBE_HARDNESS, TubeParam.HardnessPct, new[] { 30f, 50f }, Others(VC.FX.TUBE_HARDNESS)),
            TubeKnob("SetTubeParam(sag)", VC.FX.TUBE_SAG, TubeParam.SagPct, new[] { 10f, 20f }, Others(VC.FX.TUBE_SAG)),
            TubeKnob("SetTubeParam(xfmr damping)", VC.FX.TUBE_XFMR_DAMPING, TubeParam.XfmrDamping, new[] { 2f, 8f }),
            TubeKnob("SetTubeParam(xfmr res)", VC.FX.TUBE_XFMR_RES, TubeParam.XfmrResHz, new[] { 40f, 60f }),
            UpmixKnob("SetUpmixParam(enable)", VC.FX.UPMIX_ENABLE, UpmixParam.Enabled, new[] { 1f, 0f }),
            UpmixKnob("SetUpmixParam(threshold)", VC.FX.UPMIX_THRESHOLD, UpmixParam.Threshold, new[] { 30f, 50f }),
            UpmixKnob("SetUpmixParam(detector HPF)", VC.FX.UPMIX_DET_HPF, UpmixParam.DetectorHpf, new[] { 100f, 150f }),
            UpmixKnob("SetUpmixParam(surround HPF)", VC.FX.UPMIX_SUR_HPF, UpmixParam.SurroundHpf, new[] { 100f, 150f }),
            UpmixKnob("SetUpmixParam(surround LPF)", VC.FX.UPMIX_SUR_LPF, UpmixParam.SurroundLpf, new[] { 7000f, 9000f }),
            UpmixKnob("SetUpmixParam(decorrelation)", VC.FX.UPMIX_DECORR, UpmixParam.Decorr, new[] { 30f, 60f }),
            UpmixKnob("SetUpmixParam(presence)", VC.FX.UPMIX_PRESENCE, UpmixParam.Presence, new[] { 1f, 2f }),
        });

        // Struct-valued writes: the expected bytes are the board's own record
        // with one field edited here by offset, and the app decodes, edits and
        // re-encodes the record itself.
        // Never configured (no output selected): a level edit keeps the empty
        // mask, which the board refuses, and a configured record could not be
        // put back to the empty one, so there is nothing safe to test.
        var siggenRaw = ReadData(VC.MEAS.SIGGEN_CONFIG);
        var siggen = siggenRaw != null ? SiggenConfig.FromBytes(siggenRaw) : null;
        if (siggen is { IsUnconfigured: true })
            Log("  SetSiggenConfig: skipped, the signal generator was never configured on this board");
        else if (siggenRaw != null && siggen != null)
        {
            var levels = new[] { -33f, -36f };
            cases.Add(new("SetSiggenConfig", VC.MEAS.SIGGEN_CONFIG, levels.Select(l => Edited(siggenRaw, 8, F32(l))).ToArray(),
                i => { var c = siggen.Clone(); c.LevelDb = levels[i]; d.SetSiggenConfig(c); }));
        }
        if (ReadData(VC.MEAS.RTA_CONFIG) is { } rtaRaw && RtaConfig.Parse(rtaRaw) is { } rta)
        {
            var avgs = new ushort[] { 200, 400 };
            cases.Add(new("RtaConfig.ToBytes (RtaSet)", VC.MEAS.RTA_CONFIG, avgs.Select(a => Edited(rtaRaw, 6, U16(a))).ToArray(),
                i => d.RtaSet(VC.MEAS.RTA_CONFIG.Id, 0, (rta with { AvgMs = avgs[i] }).ToBytes())));
        }
        if (ReadData(VC.CS.DISPLAY_CONFIG) is { Length: > 0 } dispRaw && dispRaw[0] == 0 && CsDisplayCfg.FromBytes(dispRaw) is { } disp)
        {
            var dwells = new ushort[] { 40, 50 };
            cases.Add(new("SetCsDisplayCfg", VC.CS.DISPLAY_CONFIG, dwells.Select(w => Edited(dispRaw, 2, U16(w))).ToArray(),
                i => { var c = disp.Clone(); c.Dwell = dwells[i]; d.SetCsDisplayCfg(c); }));
        }
        if (EmptySlot(VC.CS.DISPLAY_PAGE, CsLimits.MaxDisplayPages) is { } p)
        {
            var flags = new[] { CsDisplayPageFlags.Active, CsDisplayPageFlags.Active | CsDisplayPageFlags.Large };
            static byte[] Page(CsNoun noun, ushort targets, CsDisplayPageFlags f) =>
                Cat(new[] { (byte)noun, (byte)0 }, U16(targets), new[] { (byte)f }, new byte[CsLimits.PageLabelBytes + 1]);
            cases.Add(new("SetCsDisplayPage", VC.CS.DISPLAY_PAGE,
                flags.Select(f => Page(CsNoun.MasterVolume, 0, f)).ToArray(),
                i => d.SetCsDisplayPage(p, new CsDisplayPage { Noun = (byte)CsNoun.MasterVolume, Flags = flags[i] })) { Address = p });
            // A page watches the channels in its own set: outputs 1, then 1 and 2.
            var sets = new ushort[] { 0x0001, 0x0003 };
            cases.Add(new("SetCsDisplayPage (channel set)", VC.CS.DISPLAY_PAGE,
                sets.Select(t => Page(CsNoun.OutputGain, t, CsDisplayPageFlags.Active)).ToArray(),
                i => d.SetCsDisplayPage(p, new CsDisplayPage { Noun = (byte)CsNoun.OutputGain, Targets = sets[i], Flags = CsDisplayPageFlags.Active })) { Address = p });
        }
        if (EmptySlot(VC.CS.IR_CMD, CsLimits.MaxIrCommands) is { } sub)
        {
            var codes = new uint[] { 0x00FF12ED, 0x00FF34CB };
            static byte[] Record(uint code) => Cat(
                new[] { (byte)CsNoun.MasterVolume, (byte)CsAction.Set, (byte)0, (byte)0 }, U16(0),
                BitConverter.GetBytes((short)-20), U16(0), new[] { (byte)CsIrProto.Nec, (byte)0 }, U32(code));
            cases.Add(new("SetCsIrCommand", VC.CS.IR_CMD, codes.Select(Record).ToArray(),
                i => d.SetCsIrCommand(sub, new IrCommand
                {
                    Noun = (byte)CsNoun.MasterVolume, Action = (byte)CsAction.Set, Proto = CsIrProto.Nec, Value = -20, Code = codes[i],
                })) { Address = sub });
        }
        // A button only reads its GPIO, so a free pin is safe to bind.
        if (EmptySlot(VC.CS.BINDING, CsLimits.MaxBindings) is { } b && gpios.Count > 0)
        {
            byte pin = gpios[^1];
            var nouns = new[] { (byte)CsNoun.EqBypass, (byte)CsNoun.Loudness };
            byte[] Record(byte noun, ushort targets)
            {
                var r = new byte[CsBinding.WireSize];
                r[0] = (byte)CsType.Button; r[1] = noun; r[2] = (byte)CsAction.Toggle; r[4] = pin; r[5] = CsLimits.GpioUnused;
                BitConverter.TryWriteBytes(r.AsSpan(6), targets);
                return r;
            }
            cases.Add(new("SetCsBinding", VC.CS.BINDING, nouns.Select(n => Record(n, 0)).ToArray(),
                i => d.SetCsBinding(b, new CsBinding
                {
                    Type = CsType.Button, Noun = nouns[i], Action = (byte)CsAction.Toggle, Gpio0 = pin, Gpio1 = CsLimits.GpioUnused,
                })) { Address = b });
            // A binding acts on the outputs in its own set: output 1, then 1 and 2.
            var sets = new ushort[] { 0x0001, 0x0003 };
            cases.Add(new("SetCsBinding (channel set)", VC.CS.BINDING, sets.Select(t => Record((byte)CsNoun.OutputMute, t)).ToArray(),
                i => d.SetCsBinding(b, new CsBinding
                {
                    Type = CsType.Button, Noun = (byte)CsNoun.OutputMute, Action = (byte)CsAction.Toggle, Targets = sets[i],
                    Gpio0 = pin, Gpio1 = CsLimits.GpioUnused,
                })) { Address = b });
        }
        return cases;
    }

    /// <summary>The view model's macro write (MainViewModel.SetCsMacro): the
    /// steps that differ from the live record first, steps past the count
    /// cleared, then the header when the count or name changed.</summary>
    private byte WriteMacro(int idx, CsMacro macro)
    {
        var live = _d.GetCsMacro(idx) ?? new CsMacro();
        var empty = new CsMacroStep();
        byte result = CsStatus.Success;
        for (int s = 0; s < CsLimits.MaxMacroSteps; s++)
        {
            var step = s < macro.StepCount ? macro.Steps[s] : empty;
            if (s < live.Steps.Length && step.WireEquals(live.Steps[s])) continue;
            result = _d.SetCsMacroStep(idx, s, step);
            if (result != CsStatus.Success) return result;
        }
        if (live.StepCount != macro.StepCount || !string.Equals(live.Name, macro.Name, StringComparison.Ordinal))
            result = _d.SetCsMacroHeader(idx, macro);
        return result;
    }

    private ushort? EmptyBindingSlot() => EmptySlot(VC.CS.BINDING, CsLimits.MaxBindings);

    /// <summary>IR learn needs a live receiver: bind one on a free GPIO (it only
    /// listens), arm through the app, read the armed state, cancel, unbind. The
    /// binding is cleared again on every path out.</summary>
    private void IrLearnPass()
    {
        if (!Implemented(VC.CS.IR_LEARN_ARM, set: true) || EmptyBindingSlot() is not { } slot
            || FreePins() is not { Count: > 0 } free || ReadData(VC.CS.BINDING, slot) is not { } empty)
        {
            Log("  IR learn: no free slot or GPIO");
            return;
        }
        byte pin = free[0];
        Note(VC.CS.BINDING, slot, empty);
        try
        {
            byte status = _d.SetCsBinding(slot, new CsBinding { Type = CsType.Ir, Gpio0 = pin, Gpio1 = CsLimits.GpioUnused });
            if (status != CsStatus.Success) { Fail($"IR receiver on GPIO {pin}: status {status}"); return; }
            bool armed = _d.CsIrLearnArm() == CsStatus.Success;
            var learn = _d.CsIrLearnRead();
            if (armed && learn?.State == CsIrLearnState.Armed)
            {
                _actionOK.Add(VC.CS.IR_LEARN_ARM.Id);
                _getOK.Add(VC.CS.IR_LEARN_STATUS.Id);
                Log($"  IR learn: armed on a receiver at GPIO {pin}, status read ARMED, cancelled");
            }
            else
            {
                Fail($"IR learn with a receiver: arm {armed}, state {learn?.State.ToString() ?? "nil"}");
            }
            _d.CsIrLearnCancel();
            bool idle = ReadData(VC.CS.IR_LEARN_STATUS) is { Length: > 0 } st && st[0] != (byte)CsIrLearnState.Armed;
            if (idle) _actionOK.Add(VC.CS.IR_LEARN_CANCEL.Id); else Fail("IR learn still armed after cancel");
        }
        finally
        {
            _d.CsIrLearnCancel();
            Restore(VC.CS.BINDING, slot, empty, "IR receiver binding");
        }
    }

    /// <summary>Fire a one-step macro that toggles EQ bypass, check the bypass
    /// moved, then put the bypass and the macro back (on every path out).</summary>
    private void MacroFirePass()
    {
        if (!Implemented(VC.CS.MACRO_FIRE, set: true)) { Log("  macro fire: not in this build"); return; }
        ushort? index = Range(CsLimits.MaxMacros).Reverse().Cast<ushort?>().FirstOrDefault(i =>
            ReadData(VC.CS.MACRO, i!.Value) is { } r && CsMacro.FromBytes(r) is { IsConfigured: false });
        if (index is not { } idx || ReadData(VC.CS.MACRO, idx) is not { } before || ReadData(VC.FILTER.EQ_BYPASS) is not { } bypass0)
        {
            Log("  macro fire: no empty macro");
            return;
        }
        Note(VC.FILTER.EQ_BYPASS, 0, bypass0);
        Note(VC.CS.MACRO, idx, before);
        try
        {
            var macro = new CsMacro { Name = "Sweep", StepCount = 1 };
            macro.Steps[0] = new CsMacroStep { Noun = (byte)CsNoun.EqBypass, Action = (byte)CsAction.Toggle };
            byte status = WriteMacro(idx, macro);
            if (status != CsStatus.Success) { Fail($"SetCsMacro: status {status}"); return; }
            // The macro write sends the steps, then CS.MACRO_HEADER with name and count.
            if (ReadData(VC.CS.MACRO, idx) is { Length: > 32 } m && m[32] == 1 && Str(m[..32]) == "Sweep")
            {
                _appSetOK.Add(VC.CS.MACRO_HEADER.Id);
                _appSetOK.Add(VC.CS.MACRO_STEP.Id);
            }
            else Fail("SetCsMacro: header not stored");
            byte fired = _d.CsMacroFire(idx);
            var flipped = U8((byte)(bypass0[0] == 0 ? 1 : 0));
            if (fired == CsStatus.Success && Same(ReadUntil(VC.FILTER.EQ_BYPASS, 0, flipped), flipped))
            {
                _actionOK.Add(VC.CS.MACRO_FIRE.Id);
                Log($"  macro fire: macro {idx} toggled EQ bypass {Hex(bypass0)} -> {Hex(flipped)}");
            }
            else Fail($"CsMacroFire: status {fired}, EQ bypass {Hex(ReadData(VC.FILTER.EQ_BYPASS))}");
        }
        finally
        {
            _d.CsMacroCancel();
            Restore(VC.FILTER.EQ_BYPASS, 0, bypass0, "EQ bypass");
            if (!Same(ReadData(VC.CS.MACRO, idx), before))
            {
                if (CsMacro.FromBytes(before) is { } original) WriteMacro(idx, original);
                if (!Same(ReadUntil(VC.CS.MACRO, idx, before), before)) WriteRecord(VC.CS.MACRO, idx, before);
                if (!Same(ReadUntil(VC.CS.MACRO, idx, before), before)) Fail($"macro {idx} not cleared again");
            }
        }
    }

    /// <summary>ADAT input enable is refused while the input has no pin, so give
    /// it a free one first, then undo both (on every path out).</summary>
    private void AdatInputEnablePass()
    {
        if (!Implemented(VC.INPUT.ADAT_RX_ENABLE, set: true) || !Same(ReadData(VC.INPUT.ADAT_RX_ENABLE), U8(0))
            || ReadData(VC.INPUT.ADAT_RX_PIN) is not { } pin0 || FreePins() is not { Count: > 0 } free) return;
        byte pin = free[0];
        Note(VC.INPUT.ADAT_RX_PIN, 0, pin0);
        Note(VC.INPUT.ADAT_RX_ENABLE, 0, U8(0));
        try
        {
            byte status = _d.SetAdatInputPin(pin);
            if (status != PinConfigResult.Success) { Fail($"ADAT input pin {pin}: status {status}"); return; }
            status = _d.SetAdatInputEnable(true);
            if (status == PinConfigResult.Success && Same(ReadUntil(VC.INPUT.ADAT_RX_ENABLE, 0, U8(1)), U8(1)))
            {
                _appSetOK.Add(VC.INPUT.ADAT_RX_ENABLE.Id);
                Log($"  SetAdatInputEnable: enabled on GPIO {pin}, then disabled");
            }
            else Fail($"SetAdatInputEnable with GPIO {pin}: status {status}, reads {Hex(ReadData(VC.INPUT.ADAT_RX_ENABLE))}");
        }
        finally
        {
            if (!Same(ReadData(VC.INPUT.ADAT_RX_ENABLE), U8(0)))
            {
                _d.SetAdatInputEnable(false);
                ReadUntil(VC.INPUT.ADAT_RX_ENABLE, 0, U8(0));
            }
            Restore(VC.INPUT.ADAT_RX_PIN, 0, pin0, "ADAT input pin");
        }
    }

    /// <summary>Aux outputs need a slot that holds one: when the board has none,
    /// bind a dimmable aux output on a free GPIO, drive it briefly through the
    /// app, then clear the slot again (on every path out).</summary>
    private void AuxPass()
    {
        if (!Implemented(VC.CS.AUX_STATE, set: true) || _auxSlot != null || EmptyBindingSlot() is not { } slot
            || FreePins() is not { Count: > 0 } free || ReadData(VC.CS.BINDING, slot) is not { } empty)
        {
            Log("  aux: no free slot or GPIO (or the board already has an aux output)");
            return;
        }
        byte pin = free[0];
        Note(VC.CS.BINDING, slot, empty);
        bool bound = false;
        try
        {
            byte status = _d.SetCsBinding(slot, new CsBinding { Type = CsType.AuxPwm, Gpio0 = pin, Gpio1 = CsLimits.GpioUnused });
            if (status != CsStatus.Success) { Fail($"aux: binding an aux output on GPIO {pin} was refused ({status})"); return; }
            bound = true;
            _d.SetCsAuxState(slot, true);
            if (Same(ReadUntil(VC.CS.AUX_STATE, slot, U8(1)), U8(1))) _appSetOK.Add(VC.CS.AUX_STATE.Id);
            else Fail("SetCsAuxState: AUX_STATE did not read 1");
            _d.SetCsAuxLevel(slot, 50 * 256);
            var half = U16(50 * 256);
            if (Same(ReadUntil(VC.CS.AUX_LEVEL, slot, half), half)) _appSetOK.Add(VC.CS.AUX_LEVEL.Id);
            else Fail($"SetCsAuxLevel: AUX_LEVEL reads {Hex(ReadData(VC.CS.AUX_LEVEL, slot))}, expected {Hex(half)}");
            Log($"  aux: slot {slot} on GPIO {pin} switched on, set to 50 %, switched off and cleared");
        }
        finally
        {
            if (bound)
            {
                _d.SetCsAuxState(slot, false);
                ReadUntil(VC.CS.AUX_STATE, slot, U8(0));
            }
            Restore(VC.CS.BINDING, slot, empty, "aux binding");
        }
    }

    // ── Pass 4: action SETs ──

    private void ActionPass()
    {
        Log("");
        Log("== Action SETs");
        void Act(VendorCommand c, byte[]? data = null, Func<bool>? check = null, string what = "")
        {
            if (!Implemented(c, set: true)) { Log($"  {Name(c)}: not in this build"); return; }
            var status = _d.SetAndWait(c, 0, data ?? Array.Empty<byte>());
            Settle();
            if (status != LinkStatus.Ok) { Fail($"{Name(c)} refused: {status}"); return; }
            if (check != null && !check()) { Fail($"{Name(c)} accepted but {what} did not follow"); return; }
            _actionOK.Add(c.Id);
        }
        Act(VC.SYS.STATS_RESET, U8(0x01));
        Act(VC.MEAS.CLIP_CLEAR, check: () => Same(ReadData(VC.MEAS.CLIP_FLAGS), new byte[4]), what: "the clip flags clearing");
        Act(VC.MEAS.RTA_START);
        Act(VC.MEAS.RTA_RESET);
        Act(VC.MEAS.RTA_STOP);
        Act(VC.MEAS.SIGGEN_STOP);
        Act(VC.MEAS.SIGGEN_STOP_NOW);
        Act(VC.CS.MACRO_CANCEL);
        Act(VC.CS.IR_LEARN_CANCEL);
        Log($"  {_actionOK.Count} action SETs accepted");
    }

    /// <summary>Writes <paramref name="before"/> back and checks it stuck.</summary>
    private void Restore(VendorCommand c, ushort addr, byte[] before, string label)
    {
        var status = _d.SetAndWait(c, addr, before);
        var back = ReadUntil(c, addr, before, 3);
        if (status != LinkStatus.Ok || !Same(back, before))
            Fail($"{label}: restore failed ({status}), reads {Hex(back)}, was {Hex(before)}");
    }

    // ── Report ──

    /// <summary>The repository root (where DSPiConsole.sln is), for the coverage
    /// scan; null when the tests run outside a checkout.</summary>
    private static string? RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "DSPiConsole.sln"))) return dir.FullName;
        return null;
    }

    /// <summary>Every command the app's source names (VC.PAGE.NAME), so the
    /// report can say what the sweep did not reach.</summary>
    private static HashSet<ushort> CommandsTheAppUses()
    {
        var used = new HashSet<ushort>();
        if (RepoRoot() is not { } root) return used;
        var byName = VendorCommandRegistry.All.ToDictionary(i => i.QualifiedName, i => i.Command.Id);
        var regex = new Regex(@"VC\.([A-Z]+)\.([A-Z0-9_]+)");
        foreach (var project in new[] { "DSPiConsole", "DSPiConsole.Usb", "DSPiConsole.Core" })
        {
            var dir = Path.Combine(root, project);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var sep = Path.DirectorySeparatorChar;
                if (file.Contains($"{sep}obj{sep}") || file.Contains($"{sep}bin{sep}") || file.EndsWith("VendorCommands.g.cs")) continue;
                foreach (Match m in regex.Matches(File.ReadAllText(file)))
                    if (byName.TryGetValue($"{m.Groups[1].Value}.{m.Groups[2].Value}", out var id)) used.Add(id);
            }
        }
        return used;
    }

    private void WriteCoverage()
    {
        var used = CommandsTheAppUses();
        var exercised = _getOK.Union(_setOK).Union(_appSetOK).Union(_actionOK).ToHashSet();
        var usedBuilt = used.Where(id => !_notBuilt.Contains(id)).ToHashSet();
        string Names(IEnumerable<ushort> ids) => string.Join(", ", ids.OrderBy(i => i).Select(i => Name(new VendorCommand(i))));
        var missed = usedBuilt.Where(id => !exercised.Contains(id));
        // A GET-and-SET command counts as fully reached only when its SET was
        // proven too; list those whose SET was not.
        var setNotProven = usedBuilt.Where(id => VendorCommandRegistry.Info(id) is { HasSet: true }
            && !_setOK.Contains(id) && !_appSetOK.Contains(id) && !_actionOK.Contains(id));
        Log("");
        Log($"== Coverage of the {used.Count} commands the app names ({usedBuilt.Count} in this build)");
        Log($"  reached: {usedBuilt.Count(exercised.Contains)}");
        Log($"  not reached at all: {Names(missed)}");
        Log($"  SET never sent: {Names(setNotProven)}");
        Log($"  verified through app setters: {_appSetOK.Count}");
        // Settable commands the app names whose app code path was not run with a
        // changed value here (the flash pass covers the FLASH ones).
        var identityOnly = usedBuilt.Where(id => VendorCommandRegistry.Info(id) is { HasSet: true } info
            && !_appSetOK.Contains(id) && !_actionOK.Contains(id) && !info.Flags.HasFlag(VendorCommandFlags.Flash));
        Log($"  SETs the app names but did not change here (non-flash): {Names(identityOnly)}");
    }

    /// <summary>Prints the report, optionally writes it to a file, and fails the
    /// test with every recorded failure.</summary>
    private void Finish(string title, bool writeFile = false)
    {
        var text = string.Join(Environment.NewLine, _report);
        _output.WriteLine($"----- DSPi {title} -----");
        foreach (var line in _report) _output.WriteLine(line);
        _output.WriteLine(new string('-', title.Length + 18));
        if (writeFile)
        {
            var path = Environment.GetEnvironmentVariable(LiveSweep.ReportPath) is { Length: > 0 } p
                ? p
                : Path.Combine(Path.GetTempPath(), $"dspi-{title.Replace(' ', '-')}.txt");
            try
            {
                File.WriteAllText(path, text);
                _output.WriteLine($"Report written to {path}");
            }
            catch (Exception ex) { _output.WriteLine($"Could not write the report to {path}: {ex.Message}"); }
        }
        Assert.True(_failures.Count == 0,
            $"{_failures.Count} failure(s) in the {title}:{Environment.NewLine}{string.Join(Environment.NewLine, _failures)}");
    }

    private static string Inv(object? v) => v switch
    {
        null => "nil",
        string s => s,
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Inv)) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };
}
