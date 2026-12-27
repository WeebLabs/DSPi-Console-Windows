using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// System statistics, after the macOS Console's StatsView: device facts and the
/// output counters, then buffer health (S/PDIF DMA starvation and a 15 s trace
/// per buffer), then the optional inputs and interfaces in a third column of
/// their own, shown only when the device reports them. The 2 s figures rebuild
/// the columns they live in; buffer samples update their rows in place.
/// </summary>
public sealed partial class StatsWindow : Window
{
    private static readonly Color Green = Color.FromArgb(255, 48, 209, 88);
    private static readonly Color Yellow = Color.FromArgb(255, 255, 214, 10);
    private static readonly Color Orange = Color.FromArgb(255, 255, 159, 10);
    private static readonly Color Red = Color.FromArgb(255, 255, 69, 58);
    private static readonly Color Gray = Color.FromArgb(255, 142, 142, 147);

    private readonly MainViewModel _main;
    private readonly StatsViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly Grid _columns = new();
    private readonly StackPanel _left = new() { Spacing = 12, Padding = new Thickness(16) };
    private readonly StackPanel _middle = new() { Spacing = 12, Padding = new Thickness(16) };
    private readonly StackPanel _right = new() { Spacing = 12, Padding = new Thickness(16) };
    private readonly StackPanel _starvation = new() { Spacing = 6 };
    private readonly StackPanel _bufferRows = new() { Spacing = 6 };
    private readonly Ellipse _streamingDot = Dot(Gray), _footerDot = Dot(Gray);
    private readonly TextBlock _footerText = new() { FontSize = 10 };
    private readonly List<BufferRow> _rows = new();
    private readonly Dictionary<Color, SolidColorBrush> _brushes = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private TextBlock? _sinceLast;
    private string _bufferLayout = "";

    public StatsWindow(MainViewModel main)
    {
        _main = main;
        _vm = new StatsViewModel(main.Device, main.OutputSlotStopped);
        ToolWindowChrome.Apply(this, "System Statistics", 980, 620);
        _footerText.Foreground = _secondary;

        var root = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new ScrollViewer { Content = _columns, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var rule = Rule();
        Grid.SetRow(rule, 1);
        root.Children.Add(rule);
        var footer = new Grid { Padding = new Thickness(16, 8, 16, 8) };
        footer.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _footerDot, _footerText } });
        footer.Children.Add(new TextBlock { Text = "Updated every 2 seconds", FontSize = 10, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Right });
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;

        _vm.Changed += Refresh;
        _vm.BufferChanged += RefreshBuffers;
        // "Time since last event" counts up between the 2 s polls.
        _clock.Tick += (_, _) => UpdateSince();
        _clock.Start();
        Closed += (_, _) =>
        {
            _clock.Stop();
            _vm.Changed -= Refresh;
            _vm.BufferChanged -= RefreshBuffers;
            _vm.Dispose();
            foreach (var r in _rows) r.Trace.Dispose();
        };
        Refresh();
    }

    private static Ellipse Dot(Color c) => new() { Width = 6, Height = 6, Fill = new SolidColorBrush(c), VerticalAlignment = VerticalAlignment.Center };
    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };

    private TextBlock SectionLabel(string text) => new()
    {
        Text = text, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary,
    };

    private static Grid TitleRow(FrameworkElement left, FrameworkElement right)
    {
        var g = new Grid { Padding = new Thickness(0, 2, 0, 2), ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(left);
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        return g;
    }

    /// <summary>Wraps rather than run into its value.</summary>
    private static TextBlock RowTitle(string title) => new()
    {
        Text = title, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
    };

    private FrameworkElement Info(string title, string value) => TitleRow(
        RowTitle(title),
        new TextBlock { Text = value, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontFamily = new FontFamily("Cascadia Code, Consolas") });

    /// <summary>An <see cref="Info"/> row with a tooltip and an optional
    /// warning colour on its value.</summary>
    private FrameworkElement Info(string title, string value, string? tip, Color? warn = null)
    {
        var row = TitleRow(
            RowTitle(title),
            new TextBlock
            {
                Text = value, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontFamily = new FontFamily("Cascadia Code, Consolas"),
                Foreground = warn is { } c ? new SolidColorBrush(c) : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            });
        ToolTipService.SetToolTip(row, tip);
        return row;
    }

    /// <summary>The output rings' counters (firmware 1.1.6), after the macOS
    /// Console's ring health section. The S/PDIF input rate and clock trim are
    /// shown only while they carry a value.</summary>
    private StackPanel RingHealthSection(RingHealth h)
    {
        var rows = new List<FrameworkElement>
        {
            Info("Audio kept in reserve", $"{h.TargetFrames} frames ({OutputLatency.FormatMs(h.TargetUs)})",
                "How much audio the outputs hold ready, set by \"Delay between input and output\" in Settings › General › Device"),
            Info("Times the outputs ran dry", h.UnderrunEpisodes.ToString(),
                "Counted only while a source was playing. A computer that pauses its stream does not count.",
                h.UnderrunEpisodes > 0 ? Red : null),
            Info("Audio blocks dropped", h.RefusedBlocks.ToString(),
                "Dropped because the outputs had no room for them",
                h.RefusedBlocks > 0 ? Orange : null),
            Info("Smallest reserve reached", h.LowestPrewriteFill is { } f ? $"{f} frames" : "-",
                "The least audio any output held just before more arrived, since the last reset here. Near zero means it almost ran dry."),
            Info("Longest wait for input audio", RingHealth.FormatGapUs(h.WorstInputGapUs),
                "Since the last reset here"),
            Info("Longest wait for USB audio", RingHealth.FormatGapUs(h.WorstUsbPacketGapUs),
                "Since the last reset here. A long wait means the computer paused its stream."),
            Info("Background tasks that ran long", h.OverBudgetSteps.ToString(),
                "They took more than their share of the processor's time",
                h.OverBudgetSteps > 0 ? Orange : null),
        };
        if (h.PwmLateWrites > 0 || _main.AnySlotIsPwm)
            rows.Add(Info("Audio too late for a PWM output", h.PwmLateWrites.ToString(),
                "Times audio reached a PWM output after it had already played that point, over all outputs since the device started. Reset Lowest and Highest does not clear it.",
                h.PwmLateWrites > 0 ? Orange : null));
        if (h.SpdifInputRateMilliHz != 0)
            rows.Add(Info("Sample rate of the S/PDIF input",
                (h.SpdifInputRateMilliHz / 1000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " Hz",
                "The sample rate the S/PDIF receiver measures from the incoming stream"));
        if (h.VcxoTrimCentiPpm != 0)
            rows.Add(Info("Audio clock correction",
                (h.VcxoTrimCentiPpm / 100.0).ToString("+0.00;-0.00", System.Globalization.CultureInfo.InvariantCulture) + " ppm",
                "How far the device is pulling its audio clock to follow the input source"));
        return Section("OUTPUT AUDIO RESERVE", rows.ToArray());
    }

    /// <summary>A row whose value carries a coloured state dot.</summary>
    private FrameworkElement State(string title, Color color, string value) => TitleRow(
        RowTitle(title),
        new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { Dot(color), new TextBlock { Text = value, FontSize = 11, Foreground = _secondary } },
        });

    /// <summary>An overrun / underrun pair, coloured once either is nonzero.</summary>
    private FrameworkElement Counter(string title, string subtitle, uint? over, uint? under)
    {
        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
        titles.Children.Add(new TextBlock { Text = subtitle, FontSize = 9, Foreground = _secondary });
        var values = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        FrameworkElement Figure(uint v, string label, Color warn) => new StackPanel
        {
            Spacing = 1,
            Children =
            {
                new TextBlock
                {
                    Text = v.ToString(), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    FontFamily = new FontFamily("Cascadia Code, Consolas"), HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = v > 0 ? new SolidColorBrush(warn) : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
                },
                new TextBlock { Text = label, FontSize = 8, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Right },
            },
        };
        if (over is { } o) values.Children.Add(Figure(o, "lost", Orange));
        if (under is { } u) values.Children.Add(Figure(u, "times", Red));
        return TitleRow(titles, values);
    }

    private StackPanel Section(string title, params FrameworkElement[] rows)
    {
        var s = new StackPanel { Spacing = 12 };
        s.Children.Add(SectionLabel(title));
        var body = new StackPanel { Spacing = 6 };
        foreach (var r in rows) body.Children.Add(r);
        s.Children.Add(body);
        return s;
    }

    // ── The 2 s figures ──

    private void Refresh()
    {
        _footerDot.Fill = new SolidColorBrush(_vm.IsConnected ? Green : Red);
        _footerText.Text = _vm.IsConnected ? "Connected" : "Disconnected";

        _left.Children.Clear();
        _left.Children.Add(Section("DEVICE INFORMATION",
            Info("Type of board", _vm.Platform), Info("Firmware version", _vm.Firmware), Info("Serial number", _vm.Serial),
            Info("Reconnected since start", _vm.ReconnectCount.ToString())));
        _left.Children.Add(Rule());
        _left.Children.Add(Section("SYSTEM INFORMATION",
            Info("Processor speed", $"{_vm.ClockHz / 1_000_000.0:0.0} MHz"),
            Info("Processor voltage", $"{_vm.CoreMillivolts / 1000.0:0.00} V"),
            Info("Audio sample rate", $"{_vm.SampleRateHz / 1000.0:0.0} kHz"),
            Info("Processor temperature", $"{_vm.TempCentiC / 100.0:0.0} °C")));
        _left.Children.Add(Rule());
        _left.Children.Add(Section("AUDIO OUTPUT",
            Counter("USB audio lost on arrival", "Packets the device had no room for", _vm.UsbRingOverruns, null),
            Counter("Gaps in the USB audio", "Times none came for over 2 ms", null, _vm.SpdifUnderruns)));
        if (_vm.RingHealth is { } health)
        {
            _left.Children.Add(Rule());
            _left.Children.Add(RingHealthSection(health));
        }

        RefreshStarvation();
        if (_middle.Children.Count == 0)
        {
            _middle.Children.Add(_starvation);
            _middle.Children.Add(Rule());
            var reset = new Button { Content = "Reset Lowest and Highest", FontSize = 11, Padding = new Thickness(8, 2, 8, 3), MinHeight = 0 };
            reset.Click += (_, _) => _vm.ResetWatermarks();
            var flags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
            flags.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _streamingDot, new TextBlock { Text = "Audio Streaming", FontSize = 10, Foreground = _secondary } } });
            var buffers = new StackPanel { Spacing = 12 };
            buffers.Children.Add(SectionLabel("HOW FULL EACH OUTPUT'S BUFFER IS"));
            buffers.Children.Add(TitleRow(flags, reset));
            buffers.Children.Add(_bufferRows);
            _middle.Children.Add(buffers);
        }

        RefreshInterfaces();
        LayoutColumns();
    }

    private void RefreshStarvation()
    {
        _starvation.Children.Clear();
        _starvation.Children.Add(SectionLabel("TIMES AN OUTPUT WENT SILENT"));
        var totalValues = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (_vm.StarvationDelta > 0)
            totalValues.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(38, Red.R, Red.G, Red.B)), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = $"+{_vm.StarvationDelta}", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Red), FontFamily = new FontFamily("Cascadia Code, Consolas") },
            });
        totalValues.Children.Add(new TextBlock
        {
            Text = _vm.StarvationTotal.ToString(), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontFamily = new FontFamily("Cascadia Code, Consolas"),
            Foreground = _vm.StarvationTotal > 0 ? new SolidColorBrush(Red) : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
        });
        _starvation.Children.Add(TitleRow(new TextBlock { Text = "All outputs together", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center }, totalValues));
        int instances = Math.Max((int)_vm.Buffers.NumSpdif, 2);
        for (int i = 0; i < instances && i < 4; i++)
        {
            uint n = _vm.StarvationPerInstance[i];
            _starvation.Children.Add(TitleRow(
                new TextBlock { Text = $"Out {i * 2 + 1}/{i * 2 + 2}", FontSize = 11, Foreground = _secondary },
                new TextBlock
                {
                    Text = n.ToString(), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium, FontFamily = new FontFamily("Cascadia Code, Consolas"),
                    Foreground = n > 0 ? new SolidColorBrush(Red) : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
                }));
        }
        _sinceLast = new TextBlock { FontSize = 10, Foreground = _secondary, FontFamily = new FontFamily("Cascadia Code, Consolas") };
        _starvation.Children.Add(TitleRow(new TextBlock { Text = "Time since it last happened", FontSize = 10, Foreground = _secondary }, _sinceLast));
        string between = _vm.StarvationLastEvent is { } last && _vm.StarvationPreviousEvent is { } prev ? Elapsed(last - prev) : "-";
        _starvation.Children.Add(TitleRow(new TextBlock { Text = "Time between the last two", FontSize = 10, Foreground = _secondary },
            new TextBlock { Text = between, FontSize = 10, Foreground = _secondary, FontFamily = new FontFamily("Cascadia Code, Consolas") }));
        UpdateSince();
    }

    private void UpdateSince()
    {
        if (_sinceLast != null)
            _sinceLast.Text = _vm.StarvationLastEvent is { } t ? Elapsed(DateTime.Now - t) : "-";
    }

    private static string Elapsed(TimeSpan t)
    {
        int s = (int)t.TotalSeconds;
        return s >= 3600 ? $"{s / 3600}h {s % 3600 / 60:00}m {s % 60:00}s" : $"{s / 60}m {s % 60:00}s";
    }

    private void RefreshInterfaces()
    {
        _right.Children.Clear();
        void Add(StackPanel section)
        {
            if (_right.Children.Count > 0) _right.Children.Add(Rule());
            _right.Children.Add(section);
        }

        if (_vm.InputSourceSupported)
        {
            var rx = _vm.SpdifRx;
            bool locked = rx.State == SpdifInputState.Locked;
            var (stateText, stateColor) = rx.State switch
            {
                SpdifInputState.Inactive => ("Inactive", Gray),
                SpdifInputState.Acquiring => ("Acquiring", Yellow),
                SpdifInputState.Locked => ("Locked", Green),
                SpdifInputState.Relocking => ("Relocking", Orange),
                _ => ($"Unknown ({(byte)rx.State})", Gray),
            };
            var rows = new List<FrameworkElement>
            {
                State("State of the input", stateColor, stateText),
                Info("Input in use", rx.ActiveSource switch
                {
                    InputSource.Spdif => "S/PDIF 1", InputSource.Spdif2 => "S/PDIF 2", InputSource.Spdif3 => "S/PDIF 3",
                    InputSource.Spdif4 => "S/PDIF 4", InputSource.I2s => "I2S",
                    InputSource.Adat => "ADAT", InputSource.Bluetooth => "Bluetooth",
                    InputSource.AirPlay => "AirPlay", InputSource.Vban => "VBAN", _ => "USB",
                }),
                Info("Sample rate received", locked && rx.SampleRate > 0 ? $"{rx.SampleRate / 1000.0:0.0} kHz" : "-"),
                Info("Times a signal was found", rx.LockCount.ToString()),
                Info("Times the signal was lost", rx.LossCount.ToString()),
                Info("Damaged samples received", locked ? rx.ParityErrors.ToString() : "-"),
                Info("Receive buffer in use", locked ? $"{rx.FifoFillPct}%" : "-"),
                Info("Pin in use", $"GPIO {_vm.SpdifActivePin}"),
            };
            // IEC 60958 channel status, only when locked.
            if (locked && _vm.SpdifChannelStatus is { Length: >= 24 } cs)
            {
                rows.Add(Rule());
                rows.Add(SectionLabel("WHAT THE SOURCE SAYS ABOUT ITS AUDIO"));
                rows.Add(Info("Kind of equipment", (cs[0] & 0x01) == 0 ? "Consumer" : "Professional"));
                rows.Add(Info("Kind of audio", (cs[0] & 0x02) == 0 ? "PCM" : "Non-PCM"));
                rows.Add(Info("Type of source", cs[1] switch
                {
                    0x00 => "General", 0x01 => "CD Player", 0x02 => "DAT", 0x03 => "DCC", 0x04 => "MiniDisc",
                    0x06 => "Synthesizer", 0x08 => "Broadcast Receiver", 0x09 => "Musical Instrument",
                    0x0A => "A/D Converter", 0x0C => "Mixer", 0x0D => "Rate Converter", 0x0E => "Sampler",
                    0x0F => "Digital Signal Processor", var c => $"0x{c:X2}",
                }));
                rows.Add(Info("Bits per sample", (cs[4] & 0x0F) switch
                {
                    0x00 => "Not indicated", 0x02 => "16-bit", 0x04 => "20-bit", 0x08 => "17-bit", 0x0A => "22-bit", 0x0B => "24-bit", _ => "-",
                }));
                rows.Add(Info("Copying the audio", (cs[0] & 0x04) != 0 ? "Permitted" : "Prohibited"));
            }
            // IEC 61937 bitstream (AC-3 / DTS), once a burst has been seen.
            if (_vm.SpdifBitstream is { } bs && (bs.IsBitstream || bs.BurstCount > 0))
            {
                rows.Add(Rule());
                rows.Add(SectionLabel("SURROUND STREAM"));
                rows.Add(Info("Stream format", bs.Badge));
                rows.Add(Info("Stream type number", bs.DataType == 0xFF ? "-" : bs.DataType.ToString()));
                rows.Add(Info("Distance between data bursts", bs.BurstPeriod == 0 ? "-" : $"{bs.BurstPeriod} frames"));
                rows.Add(Info("Data bursts received", bs.BurstCount.ToString()));
                rows.Add(Info("Stream reports an error", (bs.Flags & Core.Models.BitstreamDecode.FlagPcError) != 0 ? "Yes" : "No"));
                if (bs.IsDecoding)
                {
                    rows.Add(Info("Processor time for decoding", $"{bs.DecodeCpuPct}%"));
                    rows.Add(Info("Decoded blocks that came late", bs.LateBlocks == 255 ? "255+" : bs.LateBlocks.ToString()));
                }
            }
            Add(Section("S/PDIF INPUT", rows.ToArray()));
        }

        if (WirelessSection() is { } wireless) Add(wireless);

        if (_vm.LgSoundSync is { } lg)
            Add(Section("LG SOUND SYNC",
                Info("Turned on", lg.Enabled ? "Yes" : "No"),
                State("TV detected", lg.Present ? Green : Gray, lg.Present ? "Yes" : "No"),
                Info("Volume sent by the TV", lg.Volume == 0xFF ? "-" : $"{lg.Volume} / 100"),
                Info("Muted by the TV", lg.Muted ? "On" : "Off")));

        if (_vm.Adat is { } adat)
        {
            var (text, color) = !adat.Enabled ? ("Disabled", Gray)
                : adat.Active ? ("Streaming", Green)
                : !adat.RateOk ? ("Suspended (rate above 48 kHz)", Orange)
                : ("Enabled", Yellow);
            Add(Section("ADAT BULK OUTPUT",
                State("State of the output", color, text),
                Info("Sending audio", adat.Active ? "Yes" : "No"),
                Info("Works at this sample rate", adat.RateOk ? "Yes" : "No"),
                Info("Pin in use", $"GPIO {adat.Pin}"),
                Info("Times it was restarted", adat.ResyncCount.ToString()),
                // Should stay 0: nonzero flags a stalled main loop or a DMA fault.
                Info("Times it lost its place", adat.SlipCount.ToString())));
        }

        // Shown only while the device is the I2S clock slave.
        if (_vm.I2sSlave is { IsSlave: true } i2s)
        {
            Color color = i2s.State switch
            {
                I2sSlaveState.Acquiring => Yellow, I2sSlaveState.Relocking => Orange, I2sSlaveState.Locked => Green, _ => Gray,
            };
            Add(Section("I2S INPUT (SLAVE CLOCK)",
                State("State of the input", color, i2s.StateText),
                Info("Sample rate detected", i2s.DetectedRateText),
                // Nonzero but never locked: an unsupported rate or a wrong BCK ratio.
                Info("Sample rate measured", i2s.MeasuredHz > 0 ? $"{i2s.MeasuredHz:N0} Hz" : "-"),
                Info("Times a clock was found", i2s.LockCount.ToString()),
                Info("Times the clock was lost", i2s.LossCount.ToString())));
        }
    }

    /// <summary>Two columns, or three when the device reports any optional
    /// input or interface, so those never pile up under a fixed column.</summary>
    private void LayoutColumns()
    {
        bool third = _right.Children.Count > 0;
        int wanted = third ? 5 : 3;
        if (_columns.ColumnDefinitions.Count == wanted) return;
        _columns.Children.Clear();
        _columns.ColumnDefinitions.Clear();
        void Column(FrameworkElement e, bool divider)
        {
            if (divider)
            {
                _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
                var d = new Border { Width = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
                Grid.SetColumn(d, _columns.ColumnDefinitions.Count - 1);
                _columns.Children.Add(d);
            }
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(e, _columns.ColumnDefinitions.Count - 1);
            _columns.Children.Add(e);
        }
        Column(_left, false);
        Column(_middle, true);
        if (third) Column(_right, true);
    }

    // ── The 60 ms buffer rows ──

    private sealed record BufferRow(Grid Root, TextBlock Range, TextBlock Fill, BufferFillTrace Trace, Func<BufferStatsPacket, (double Fill, byte Min, byte Max)> Read, Func<double, Color> Threshold);

    /// <summary>The rows follow the active buffers; their values and traces
    /// update in place on every sample.</summary>
    /// <summary>One brush per colour, for the values updated every 60 ms.</summary>
    private SolidColorBrush Brush(Color c)
    {
        if (!_brushes.TryGetValue(c, out var brush)) _brushes[c] = brush = new SolidColorBrush(c);
        return brush;
    }

    private void RefreshBuffers()
    {
        var b = _vm.Buffers;
        _streamingDot.Fill = Brush(b.IsAudioStreaming ? Green : Gray);

        string layout = $"{b.NumSpdif}|{string.Join(",", Enumerable.Range(0, 4).Select(i => _main.GetOutputSlotType(i)))}|{_main.CurrentOutputBlock}";
        if (layout != _bufferLayout)
        {
            _bufferLayout = layout;
            foreach (var r in _rows) r.Trace.Dispose();
            _rows.Clear();
            _bufferRows.Children.Clear();
            var outputs = _main.ActiveOutputs;
            Color OutputColor(int o) => o < outputs.Count ? outputs[o].Color : Gray;
            for (int i = 0; i < Math.Min((int)b.NumSpdif, 4); i++)
            {
                int slot = i;
                // The first slot keeps running with no pin while the main outputs are off.
                string kind = i == 0 && !_main.CurrentOutputBlock.On ? "no pin" : _main.GetOutputSlotType(i) switch { OutputSlotType.I2S => "I2S", OutputSlotType.Pwm => "PWM", _ => "SPDIF" };
                if (_main.OutputSlotStopped(i))
                {
                    AddStoppedRow($"Out {i * 2 + 1}/{i * 2 + 2} ({kind})", OutputColor(i * 2));
                    continue;
                }
                AddRow($"Out {i * 2 + 1}/{i * 2 + 2} ({kind})", OutputColor(i * 2), false, slot,
                    p => (p.Spdif[slot].PreciseFillPct, p.Spdif[slot].ConsumerMinFillPct, p.Spdif[slot].ConsumerMaxFillPct), SpdifThreshold);
            }
        }
        foreach (var row in _rows)
        {
            var (fill, min, max) = row.Read(b);
            row.Range.Text = $"{min}–{max}%";
            row.Fill.Text = $"{Math.Round(fill, MidpointRounding.AwayFromZero)}%";
            row.Fill.Foreground = Brush(row.Threshold(Math.Clamp(fill, 0, 100)));
            row.Trace.Update(min, max);
        }
    }

    /// <summary>An output that is not in use: it has no fill to show.</summary>
    private void AddStoppedRow(string title, Color color)
    {
        var root = new Grid { Height = 20, Padding = new Thickness(6, 0, 6, 0), ColumnSpacing = 6, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)) };
        ToolTipService.SetToolTip(root, $"{title} is not running, so it has no fill level");
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center });
        var name = new TextBlock { Text = title, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        root.Children.Add(name);
        var note = new TextBlock { Text = "Not in use", FontSize = 10, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(note, 2);
        root.Children.Add(note);
        _bufferRows.Children.Add(root);
    }

    private void AddRow(string title, Color color, bool hollow, int series,
                        Func<BufferStatsPacket, (double, byte, byte)> read, Func<double, Color> threshold)
    {
        var trace = new BufferFillTrace(_vm.BufferHistory, series, color);
        var root = new Grid { Height = 48, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)) };
        ToolTipService.SetToolTip(root, $"{title} fill level over the last 15 seconds");
        root.Children.Add(trace);
        var header = new Grid { Padding = new Thickness(6, 3, 6, 0), VerticalAlignment = VerticalAlignment.Top, ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        // Hollow marks the PDM ring buffer, whose trace is dashed.
        header.Children.Add(new Ellipse
        {
            Width = 7, Height = 7, StrokeThickness = 1.5, Stroke = new SolidColorBrush(color),
            Fill = hollow ? null : new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center,
        });
        var name = new TextBlock { Text = title, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        header.Children.Add(name);
        var range = new TextBlock { FontSize = 9, Foreground = _secondary, FontFamily = new FontFamily("Cascadia Code, Consolas"), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(range, "Lowest and highest since the last reset here");
        Grid.SetColumn(range, 2);
        header.Children.Add(range);
        var fill = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontFamily = new FontFamily("Cascadia Code, Consolas"), TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(fill, 3);
        header.Children.Add(fill);
        root.Children.Add(header);
        _bufferRows.Children.Add(root);
        _rows.Add(new BufferRow(root, range, fill, trace, read, threshold));
    }

    private static Color HealthColor(FillHealth h) => h switch { FillHealth.Bad => Red, FillHealth.Warn => Yellow, _ => Green };

    /// <summary>Output slots are judged against the live latency target when the
    /// firmware has one, otherwise against the old fixed bands.</summary>
    private Color SpdifThreshold(double v) => HealthColor(_vm.RingHealth is { } h
        ? BufferFillThresholds.RingTarget(v, h.TargetFrames, h.BatchFrames)
        : BufferFillThresholds.Spdif(v));
}
