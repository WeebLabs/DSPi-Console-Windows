using DSPiConsole.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace DSPiConsole;

/// <summary>The section of the wireless input in use, after the macOS
/// Console's Bluetooth, AirPlay and VBAN sections.</summary>
public sealed partial class StatsWindow
{
    private StackPanel? WirelessSection() => _vm.WirelessInput switch
    {
        BluetoothStats bt => BluetoothSection(bt),
        AirPlayStats airPlay => AirPlaySection(airPlay),
        VbanStats vban => VbanSection(vban),
        _ => null,
    };

    private StackPanel BluetoothSection(BluetoothStats s) => Section("BLUETOOTH INPUT",
        State("Bluetooth playback state", !s.Connected ? Gray : s.PlayoutState switch { 2 => Green, 1 or 4 => Orange, 3 => Red, _ => Gray }, s.PlayoutText),
        Info("Audio format sent by the device", s.Codec),
        Info("Signal strength of the connected device", s.Rssi is { } rssi ? $"{rssi} dBm" : "-"),
        Info("Audio waiting in the buffer", $"{s.FillMs:0.0} of {s.DepthMs} ms"),
        Info("Least audio waiting in the buffer", $"{s.LowestFillFrames} blocks",
            "Measured since the stream started playing"),
        Fault("Dropouts from an empty buffer", $"{s.Underruns} ({s.UnderrunMs} ms)", s.Underruns > 0),
        Info("Audio blocks dropped for being late", $"{s.LateDropped}"),
        Info("Gaps in the received audio", $"{s.SequenceGaps}"),
        Info("Damaged audio blocks", $"{s.BadFrames}"),
        Info("Longest wait for the next audio packet", $"{s.LongestGapMs:0.0} ms"),
        Info("Playback speed adjustment to match the sender", Ppm(s.TrimPpm)),
        Info("Processor use for decoding audio", $"{s.CpuPercent:0.0}%"));

    private StackPanel AirPlaySection(AirPlayStats s) => Section("AIRPLAY INPUT", new[]
    {
        State("AirPlay connection state", s.Session == 0 ? Gray : s.Session == 4 && s.PlayoutState == 2 ? Green : Orange, s.SessionText),
        Info("Address of the sending device", s.Sender),
        Info("AirPlay playback state", s.PlayoutText),
        Info("Delay before audio plays", $"{s.LatencyMs} ms"),
        Info("Audio waiting in the buffer", $"{s.BufferMs:0} ms"),
        Fault("Dropouts from missing audio", $"{s.Underruns}", s.Underruns > 0),
        Fault("Audio missing when it was due", $"{s.MissedMs:0} ms", s.MissedMs > 0),
        Info("Lost audio packets received again", $"{s.ResendsReceived} of {s.ResendsAsked}"),
        Info("Longest wait for the next audio packet", $"{s.LongestGapMs:0.0} ms"),
        Info("Longest delay of a late audio packet", $"{s.WorstLatenessMs:0.0} ms"),
        Info("Clock speed difference of the sender", Ppm(s.SenderPpm)),
    }.Concat(WifiRows()).ToArray());

    private StackPanel VbanSection(VbanStats s)
    {
        var state = State("VBAN stream state",
            !s.IsInput || !s.StreamLive ? Gray : s.Settling ? Yellow : s.PlayoutState == 2 ? Green : Orange, s.StateText);
        if (!s.IsInput)
            return Section("VBAN INPUT", state, new TextBlock
            {
                Text = "These figures appear while VBAN is the selected input.", FontSize = 10, Foreground = _secondary, TextWrapping = TextWrapping.Wrap,
            });

        var section = Section("VBAN INPUT", new[]
        {
            state,
            Info("Name of the VBAN stream", s.StreamLive && s.StreamName.Length > 0 ? s.StreamName : "-"),
            Info("Address of the sending device", s.Sender?.ToString() ?? "-"),
            Info("Audio format of the VBAN stream", s.FormatText),
            Info("Amount of audio in each packet", s.StreamLive ? $"{s.SamplesPerPacket} samples" : "-"),
            Info("VBAN playback state", s.PlayoutText),
            Info("Delay before audio plays", $"{s.LatencyMs} ms", $"The buffer has room for up to {s.MostLatencyMs} ms"),
            Info("Audio waiting in the buffer", $"{s.BufferMs:0} ms"),
            Fault("Dropouts from missing audio", $"{s.Underruns} ({s.SilentMs:0} ms)", s.Underruns > 0),
            Fault("Audio packets that never arrived", $"{s.Lost}", s.Lost > 0),
            Info("Audio packets that arrived too late", $"{s.Late}"),
            Info("Audio packets that arrived out of order", $"{s.Reordered}"),
            Info("Audio packets received but not used", $"{s.Ignored}",
                $"Repeated packets: {s.Duplicates}. From another sender: {s.OtherSenders}. In a format this device cannot play: {s.WrongFormat}. Damaged or not audio: {s.Malformed}."),
            Info("Longest wait for the next audio packet", s.Settling ? "Not measured yet" : $"{s.LongestGapUs / 1000.0:0.0} ms",
                "Measured from 5 seconds after each stream starts"),
            Info("Times playback was synchronised", $"{s.Resyncs}", "Every stream counts 2 when it starts"),
            Info("Playback speed adjustment to match the sender", Ppm(s.TrimPpm)),
        }.Concat(WifiRows()).ToArray());

        var clear = new Button { Content = "Clear VBAN counters", FontSize = 11, Padding = new Thickness(8, 2, 8, 3), MinHeight = 0 };
        ToolTipService.SetToolTip(clear, "Set every VBAN counter back to zero");
        clear.Click += (_, _) => _vm.ClearVbanCounters();
        section.Children[0] = TitleRow(SectionLabel("VBAN INPUT"), clear);
        return section;
    }

    private IEnumerable<FrameworkElement> WifiRows()
    {
        var wifi = _vm.Wifi;
        string signal = "-";
        if (wifi is { State: WifiJoinState.Joined })
        {
            signal = $"{wifi.Rssi} dBm ({Wireless.SignalWord(wifi.Rssi)})";
        }
        yield return Info("Wi-Fi signal strength", signal);
        yield return Info("Wi-Fi channel in use", wifi is { Channel: > 0 } ? $"{wifi.Channel}" : "-");
        yield return Info("Times the Wi-Fi connection was lost", wifi == null ? "-" : $"{wifi.Losses}");
    }

    /// <summary>A count that is amber once it is not zero.</summary>
    private FrameworkElement Fault(string title, string value, bool any) => any ? Info(title, value, null, Orange) : Info(title, value);

    private static string Ppm(double ppm) => $"{ppm:+0.00;-0.00;+0.00} ppm";
}
