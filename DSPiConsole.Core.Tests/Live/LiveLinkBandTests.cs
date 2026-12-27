using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using Xunit;
using Xunit.Abstractions;

namespace DSPiConsole.Core.Tests.Live;

/// <summary>
/// Band writes from a DSPi Link client, sent back to back as the app sends
/// them (Bypass All, a band edit followed by a bypass toggle). The board has
/// one band slot and answers a second write VC_ERR_BUSY until it has applied
/// the first, so these are the writes that must be resent, and a record that
/// is resent must not overturn a bypass sent after it (catch-up audit,
/// 2026-12-10).
/// <para>
/// On the first run (Pico 2, firmware 1.1.7 beta 3, hub on the same PC) both
/// also passed on the code before the fix: the hub hands writes to USB one at
/// a time and the board applied each before the next arrived, so it never
/// answered busy. They show rapid band writes land; a slower link or a busier
/// board is what would exercise the resend.
/// </para>
/// <para>
/// Only flat bands of the two master inputs are touched: bypassing a flat band
/// changes nothing anyone can hear. Every band is put back over USB at the end.
/// </para>
/// </summary>
[Trait("Category", LiveSweep.Category), Collection(LiveSweep.Category)]
public sealed class LiveLinkBandTests(ITestOutputHelper output)
{
    private static readonly int[] Channels = [0, 1];
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    [LiveSweepFact(LiveSweep.CommandSweep, "toggles bypass on flat EQ bands over DSPi Link, then restores them")]
    public void BypassAllOverLinkLandsOnEveryBand()
    {
        using var board = LiveBoard.Open();
        using var link = LinkLoopback.Open(board);
        var bands = FlatBands(board.Device);
        Assert.NotEmpty(bands);
        try
        {
            // As Bypass All does: one BAND_BYPASS per band, none waited for.
            foreach (var (ch, b, p) in bands) link.Device.SetBandBypass(ch, b, !p.Bypass);
            var missed = Await(board.Device, bands, (ch, b, p) => board.Device.GetBandBypass(ch, b) == !p.Bypass);
            output.WriteLine($"{bands.Count} bypass toggles sent back to back over DSPi Link; {missed.Count} did not land.");
            Assert.True(missed.Count == 0, "Bypass toggles lost over DSPi Link: " + string.Join(", ", missed));
        }
        finally { Restore(board.Device, bands); }
    }

    [LiveSweepFact(LiveSweep.CommandSweep, "sends a band record then a bypass on flat EQ bands over DSPi Link, then restores them")]
    public void ABypassIsNotOvertakenByTheBandRecordBeforeIt()
    {
        using var board = LiveBoard.Open();
        using var link = LinkLoopback.Open(board);
        var bands = FlatBands(board.Device);
        Assert.NotEmpty(bands);
        try
        {
            // A band edit carrying bypass off, then a bypass on, for every band
            // in a row: the records queue on the busy slot and are resent.
            foreach (var (ch, b, p) in bands)
            {
                var record = p.Clone();
                record.Bypass = false;
                link.Device.SetFilter(ch, b, record);
                link.Device.SetBandBypass(ch, b, true);
            }
            var missed = Await(board.Device, bands, (ch, b, _) => board.Device.GetBandBypass(ch, b) == true);
            output.WriteLine($"{bands.Count} record + bypass pairs sent over DSPi Link; {missed.Count} ended without bypass.");
            Assert.True(missed.Count == 0, "A band record overturned the bypass sent after it: " + string.Join(", ", missed));
        }
        finally { Restore(board.Device, bands); }
    }

    /// <summary>The flat bands of the master inputs, as read over USB.</summary>
    private List<(int Channel, int Band, FilterParams Original)> FlatBands(DspDevice d)
    {
        var list = new List<(int, int, FilterParams)>();
        foreach (var ch in Channels)
            for (int b = 0; b < 12; b++)
                if (d.GetFilter(ch, b) is { Type: FilterType.Flat } p)
                    list.Add((ch, b, p));
        output.WriteLine($"Flat bands on the master inputs: {list.Count}");
        return list;
    }

    /// <summary>Polls until every band passes, or <see cref="Settle"/> runs out;
    /// returns the ones that never did.</summary>
    private static List<string> Await(DspDevice d, List<(int Channel, int Band, FilterParams Original)> bands,
        Func<int, int, FilterParams, bool> landed)
    {
        var deadline = DateTime.UtcNow + Settle;
        List<string> missed;
        do
        {
            missed = bands.Where(x => !landed(x.Channel, x.Band, x.Original)).Select(x => $"ch{x.Channel}/b{x.Band}").ToList();
            if (missed.Count == 0) break;
            Thread.Sleep(100);
        } while (DateTime.UtcNow < deadline);
        return missed;
    }

    /// <summary>Every touched band back as it was, over USB, checked.</summary>
    private void Restore(DspDevice d, List<(int Channel, int Band, FilterParams Original)> bands)
    {
        Thread.Sleep(300); // let anything still queued over the link land first
        foreach (var (ch, b, p) in bands) d.SetFilter(ch, b, p);
        var wrong = Await(d, bands, (ch, b, p) => d.GetFilter(ch, b) is { } now
            && now.Type == p.Type && now.Bypass == p.Bypass && Math.Abs(now.Frequency - p.Frequency) < 0.5f
            && Math.Abs(now.Gain - p.Gain) < 0.01f);
        output.WriteLine(wrong.Count == 0 ? "Restored every band." : "NOT restored: " + string.Join(", ", wrong));
        Assert.True(wrong.Count == 0, "Bands not restored: " + string.Join(", ", wrong));
    }
}
