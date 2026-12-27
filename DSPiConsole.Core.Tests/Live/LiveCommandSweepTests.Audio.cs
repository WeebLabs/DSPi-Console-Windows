using System.Globalization;
using System.Text;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests.Live;

public sealed partial class LiveCommandSweepTests
{
    // ── Audio pass ──

    private static string F1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Peak of one wire channel from MEAS.LEVELS, in dBFS, as the max
    /// over a short window (the meter is a decaying peak).</summary>
    private double PeakDb(int wireChannel, int channels, double windowSeconds = 0.4)
    {
        ushort best = 0;
        var end = DateTime.UtcNow.AddSeconds(windowSeconds);
        do
        {
            if (ReadData(VC.MEAS.LEVELS) is { } d && d.Length >= channels * 2)
                best = Math.Max(best, U16At(d, wireChannel * 2) ?? (ushort)0);
            Thread.Sleep(30);
        } while (DateTime.UtcNow < end);
        return best == 0 ? -200 : 20 * Math.Log10(best / 32767.0);
    }

    /// <summary>
    /// Settings must change what the board actually outputs, read on its own
    /// output meter: the generator plays a quiet 1 kHz sine into one enabled
    /// output, then output gain, mute, an EQ peak and the limiter are changed
    /// through the app's setters. Plays sound at -50 dBFS for a few seconds
    /// (about -20 dBFS for under a second in the limiter step). Opt-in on its own.
    /// </summary>
    [LiveSweepFact(LiveSweep.AudioSweep, "plays a quiet 1 kHz test tone on one output")]
    public void AudioFollowsSettings()
    {
        using var board = LiveBoard.Open();
        _d = _local = board.Device;
        var d = _d;
        var bulk0 = ReadData(VC.STORE.ALL_PARAMS);
        var siggen0 = ReadData(VC.MEAS.SIGGEN_CONFIG);
        if (bulk0 is not { Length: > 4 } || siggen0 == null || SiggenConfig.FromBytes(siggen0) is not { } cfg)
        {
            Fail("snapshot failed");
            Finish("audio check");
            return;
        }
        TakeShape(bulk0);
        int channels = _shape.Channels;
        int? enabled = Enumerable.Range(0, _shape.Outputs).Cast<int?>()
            .FirstOrDefault(i => Same(ReadData(VC.ROUTE.OUTPUT_ENABLE, (ushort)i!.Value), U8(1)));
        if (enabled is not { } o)
        {
            Fail("no enabled output");
            Finish("audio check");
            return;
        }
        int wire = _shape.Inputs + o;
        int app = ChannelMap.WireToApp(wire, _shape.Inputs);
        var descs = new List<(byte Id, string Name)>();
        int types = d.GetSiggenCaps()?.TypeCount ?? 0;
        for (int t = 0; t < types; t++)
            if (ReadData(VC.MEAS.SIGGEN_TYPE_DESC, (ushort)t) is { Length: >= 9 } desc)
                descs.Add((desc[0], Str(desc[1..9]) ?? ""));
        if (descs.FirstOrDefault(x => x.Name.Contains("sine", StringComparison.OrdinalIgnoreCase)) is not { Name.Length: > 0 } sine)
        {
            Fail($"no sine type in {string.Join(", ", descs.Select(x => x.Name))}");
            Finish("audio check");
            return;
        }
        Log($"== Audio: output {o} (meter channel {wire}), generator types {string.Join(", ", descs.Select(x => x.Name))}");

        ushort oa = (ushort)o;
        ushort bandAddr = (ushort)(wire << 8 | 9);
        var gain0 = ReadData(VC.ROUTE.OUTPUT_GAIN, oa);
        var mute0 = ReadData(VC.ROUTE.OUTPUT_MUTE, oa);
        var band0 = ReadData(VC.FILTER.BAND, bandAddr);
        var lim = new[] { (VC.DYN.LIMITER_ENABLE, oa), (VC.DYN.LIMITER_THRESHOLD, oa), (VC.DYN.LIMITER_RELEASE, oa) };
        var lim0 = lim.Select(k => ReadData(k.Item1, k.Item2)).ToArray();
        bool idle = false;
        try
        {
            // Start from 0 dB output gain, unmuted, band 9 flat, limiter off.
            d.SetOutputGain(o, 0);
            d.SetOutputMute(o, false);
            d.SetLimiterParam(o, LimiterParam.Enabled, 0);
            d.SetFilter(app, 9, new FilterParams(FilterType.Flat, 1000, 0.707f, 0));
            Settle();
            cfg.SignalType = (SiggenType)sine.Id;
            cfg.ChannelMask = (ushort)(1 << o);
            cfg.InvertMask = 0;
            cfg.Flags = SiggenFlags.None;
            cfg.LevelDb = -50;
            cfg.DurationMs = 0;
            cfg.Repeat = 0;
            cfg.P1 = 1000;
            // The view model's start: stage the config, then start.
            bool staged = d.SetSiggenConfig(cfg);
            bool started = d.SiggenControl(SiggenControl.Start);
            Thread.Sleep(500);
            var running = d.GetSiggenStatus();
            Log($"  generator config {(staged ? "accepted" : "REFUSED")}, start {(started ? "accepted" : "REFUSED")}, status {(running is { } rs ? $"{rs.State}, {rs.SignalType}, {rs.ElapsedMs} ms, stop reason {rs.StopReason}" : "unread")}");
            if (!staged || !started) Fail($"the generator did not start (config {(staged ? "ok" : "refused")}, start {(started ? "ok" : "refused")})");
            // The board renders the generator inside its audio processing, which
            // runs once per block of input audio: with nothing playing to it
            // (USB idle, no S/PDIF signal) the generator never advances and
            // every reading below would be silence. Say so instead.
            else if (running is { ElapsedMs: 0 })
            {
                Thread.Sleep(700);
                if (d.GetSiggenStatus() is { ElapsedMs: 0 })
                {
                    Fail("the board is not processing audio (the generator has not advanced): play something to the DSPi, even silence, then run the audio check again");
                    idle = true;
                    return; // the finally restores, then reports
                }
            }
            double baseDb = PeakDb(wire, channels);
            Log($"  generator at -50 dBFS: output meter {F1(baseDb)} dBFS");
            // The tone passes the master and user volumes on its way out.
            double master = F32At(ReadData(VC.ROUTE.MASTER_VOLUME)) ?? 0, user = F32At(ReadData(VC.ROUTE.USER_VOLUME)) ?? 0;
            double expected = -50 + master + user;
            Log($"  expected {F1(expected)} dBFS (-50 with master {F1(master)} dB and user {F1(user)} dB)");
            // The limiter step needs all of the output gain there is (10 dB).
            if (master + user < -9.5)
                Fail("the volumes are too low for this check: set the master and listening volumes to 0 dB, then run it again");
            Plausible("generator reaches the output meter through the volumes", Math.Abs(baseDb - expected) < 3, $"{F1(baseDb)} dBFS, expected {F1(expected)}");

            d.SetOutputGain(o, -10);
            Thread.Sleep(600);
            double lower = PeakDb(wire, channels);
            Log($"  output gain -10 dB: {F1(lower)} dBFS (change {F1(lower - baseDb)} dB)");
            Plausible("output gain -10 dB lowers the output by 10 dB", Math.Abs(lower - baseDb + 10) < 1.5, $"change {F1(lower - baseDb)} dB");
            d.SetOutputGain(o, 0);

            d.SetOutputMute(o, true);
            Thread.Sleep(800);
            double muted = PeakDb(wire, channels);
            Log($"  output muted: {F1(muted)} dBFS");
            Plausible("mute silences the output", muted < baseDb - 30, $"{F1(muted)} dBFS");
            d.SetOutputMute(o, false);

            d.SetFilter(app, 9, new FilterParams(FilterType.Peaking, 1000, 1, 6));
            Thread.Sleep(800);
            double boosted = PeakDb(wire, channels);
            Log($"  EQ peak +6 dB at 1 kHz: {F1(boosted)} dBFS (change {F1(boosted - baseDb)} dB)");
            Plausible("a +6 dB EQ peak at the tone raises the output by 6 dB", Math.Abs(boosted - baseDb - 6) < 1.5, $"change {F1(boosted - baseDb)} dB");
            d.SetFilter(app, 9, new FilterParams(FilterType.Flat, 1000, 0.707f, 0));

            // The threshold cannot go below -30 dB, so for this step the output
            // must cross -30 dBFS: raise the generator for under a second.
            d.SetLimiterParam(o, LimiterParam.ThresholdDb, -30);
            double pushed = -30 + 10 - (master + user); // pre-limiter output -20 dBFS
            var loud = cfg.Clone();
            loud.LevelDb = (float)Math.Min(-20, pushed - 10);
            float gainForLimit = (float)pushed - loud.LevelDb;
            d.SetSiggenConfig(loud);
            d.SetOutputGain(o, gainForLimit);
            d.SetLimiterParam(o, LimiterParam.Enabled, 1);
            Thread.Sleep(800);
            double limited = PeakDb(wire, channels);
            double reduction = (U16At(ReadData(VC.DYN.LIMITER_METERS), o * 2) ?? 0) / 100.0;
            Log($"  generator {F1(loud.LevelDb)} dBFS with +{F1(gainForLimit)} dB gain into a -30 dB limiter: {F1(limited)} dBFS, gain reduction {F1(reduction)} dB");
            Plausible("the limiter holds the output at its threshold", limited is < -28 and > -33, $"{F1(limited)} dBFS");
            Plausible("the limiter meter shows the reduction", reduction > 3, $"{F1(reduction)} dB");
            d.SiggenControl(SiggenControl.StopNow);
            d.SetLimiterParam(o, LimiterParam.Enabled, 0);
            d.SetOutputGain(o, 0);
        }
        finally
        {
            d.SiggenControl(SiggenControl.StopNow);
            d.SetAndWait(VC.MEAS.SIGGEN_CONFIG, 0, siggen0);
            for (int i = 0; i < lim.Length; i++)
                if (lim0[i] is { } v) d.SetAndWait(lim[i].Item1, lim[i].Item2, v);
            if (gain0 != null) d.SetAndWait(VC.ROUTE.OUTPUT_GAIN, oa, gain0);
            if (mute0 != null) d.SetAndWait(VC.ROUTE.OUTPUT_MUTE, oa, mute0);
            if (band0 != null) d.SetAndWait(VC.FILTER.BAND, bandAddr, band0);
            if (!Same(ReadUntil(VC.STORE.ALL_PARAMS, 0, bulk0, 3), bulk0)) Fail("ALL_PARAMS not back to the start");
            if (idle) Finish("audio check");
        }
        Finish("audio check");
    }
}
