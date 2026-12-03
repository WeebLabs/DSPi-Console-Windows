using System;
using System.Collections.Generic;
using System.ComponentModel;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// Stereo Spatializer (wire V36, FX 0x08B0-0x08BA, both platforms): Width (Mid/Side
/// with Gerzon bass-spread shelf) and Crosstalk Cancellation (RACE-style) on selected
/// output pairs, with a live stage diagram, starting-point presets, and headroom warnings.
/// </summary>
public sealed class SpatializerWindow : Window
{
    private sealed record SpatialStartingPoint(
        string Name,
        string Detail,
        byte Mode,
        float width = SpatialLimits.DefaultWidthPct,
        float bassWidth = SpatialLimits.DefaultBassWidthPct,
        float shelf = SpatialLimits.DefaultShelfHz,
        float span = SpatialLimits.DefaultSpanDeg,
        float atten = SpatialLimits.DefaultAttenDb,
        float mid = SpatialLimits.DefaultMidPct)
    {
        public SpatialConfig Apply(SpatialConfig c)
        {
            var q = c.Clone();
            q.Mode = Mode;
            if (Mode == SpatialMode.Width)
            {
                q.WidthPct = width;
                q.BassWidthPct = bassWidth;
                q.ShelfHz = shelf;
            }
            else
            {
                q.SpanDeg = span;
                q.AttenDb = atten;
                q.MidPct = mid;
            }
            return q;
        }
    }

    private static readonly SpatialStartingPoint[] WidthPresets =
    {
        new("Subtle", "A touch wider, with Gerzon's bass lift", SpatialMode.Width, width: 115, bassWidth: 135),
        new("Wide", "The default: wider image, fuller bass spread", SpatialMode.Width, width: 125, bassWidth: 150),
        new("Extra wide", "Well past the speakers; check mono-heavy material", SpatialMode.Width, width: 170, bassWidth: 190),
        new("Narrow", "Pulls a hard-panned mix toward the middle", SpatialMode.Width, width: 70, bassWidth: 80),
    };

    private static readonly SpatialStartingPoint[] XtcPresets =
    {
        new("Desktop pair", "Speakers about ±10° from you, the RACE layout", SpatialMode.Xtc, span: 10, atten: 3, mid: 100),
        new("Close pair", "Laptop or soundbar drivers, about ±5°", SpatialMode.Xtc, span: 5, atten: 3, mid: 100),
        new("Stereo triangle", "A standard ±30° setup; the centre kept clean", SpatialMode.Xtc, span: 30, atten: 4, mid: 50),
    };

    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly ContentControl _bodyHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ToggleSwitch _enable = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly SegmentedPicker _modePicker = new(new[] { "Width", "Crosstalk Cancellation" }, height: 26, fontSize: 12);

    private readonly ParameterRow _width, _bassWidth, _shelf;
    private readonly ParameterRow _span, _atten, _mid, _trim;
    private readonly StackPanel _widthControls = new() { Spacing = 12 };
    private readonly StackPanel _xtcControls = new() { Spacing = 12 };
    private readonly StackPanel _pairPanel = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly List<ToggleButton> _pairChips = new();
    private readonly Canvas _stageCanvas = new() { Width = 300, Height = 260 };
    private readonly TextBlock _stageCaption = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Border _warningBanner = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 6, 10, 6),
        Background = new SolidColorBrush(Color.FromArgb(40, 255, 159, 10)),
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _warningText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };

    private FrameworkElement? _body;
    private bool _updating;

    public SpatializerWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        ToolWindowChrome.Apply(this, "Stereo Spatializer", 760, 520, fitContent: true);

        _width = Row("Width", "%", SpatialLimits.WidthMinPct, SpatialLimits.WidthMaxPct, 0, 1,
            v => _vm.SendSpatialWidthLive(v), v => _vm.SpatialWidthPct = v,
            "Stereo side gain. 100% is neutral, <100% narrows, >100% widens.");

        _bassWidth = Row("Bass Width", "%", SpatialLimits.BassWidthMinPct, SpatialLimits.BassWidthMaxPct, 0, 1,
            v => _vm.SendSpatialBassWidthLive(v), v => _vm.SpatialBassWidthPct = v,
            "Low-frequency side gain below the shelf frequency (Gerzon spatial bass).");

        _shelf = Row("Shelf Frequency", "Hz", SpatialLimits.ShelfMinHz, SpatialLimits.ShelfMaxHz, 0, 10,
            v => _vm.SendSpatialShelfLive(v), v => _vm.SpatialShelfHz = v,
            "Crossover frequency between Bass Width and main Width.");

        _span = Row("Speaker Span", "°", SpatialLimits.SpanMinDeg, SpatialLimits.SpanMaxDeg, 1, 0.5f,
            v => _vm.SendSpatialSpanLive(v), v => _vm.SpatialSpanDeg = v,
            "Half-angle from centre to each speaker (±°). Sets the interaural cancellation delay.");

        _atten = Row("Cancellation", "dB", SpatialLimits.AttenMinDb, SpatialLimits.AttenMaxDb, 1, 0.5f,
            v => _vm.SendSpatialAttenLive(v), v => _vm.SpatialAttenDb = v,
            "Crosstalk cancellation depth. Higher values widen the stage further at the cost of headroom and sweet-spot width.");

        _mid = Row("Mid Amount", "%", SpatialLimits.MidMinPct, SpatialLimits.MidMaxPct, 0, 1,
            v => _vm.SendSpatialMidLive(v), v => _vm.SpatialMidPct = v,
            "How much of the centre (Mid) signal passes through cancellation. Lower values keep centre vocals anchored.");

        _trim = Row("Output Trim", "dB", SpatialLimits.TrimMinDb, SpatialLimits.TrimMaxDb, 1, 0.5f,
            v => _vm.SendSpatialTrimLive(v), v => _vm.SpatialTrimDb = v,
            "Headroom trim applied after spatial processing to prevent clipping.");

        _enable.Toggled += (_, _) => { if (!_updating) _vm.SpatialEnabled = _enable.IsOn; };
        _modePicker.Picked += i => { if (!_updating) _vm.SpatialMode = i; };
        _warningBanner.Child = _warningText;

        var root = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(BuildHeader());
        var rule = Rule();
        Grid.SetRow(rule, 1);
        root.Children.Add(rule);
        Grid.SetRow(_bodyHost, 2);
        root.Children.Add(_bodyHost);
        Content = root;

        _vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => _vm.PropertyChanged -= OnVmChanged;

        RebuildBody();
        Sync();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsDeviceConnected) or nameof(MainViewModel.SpatialSupported))
            DispatcherQueue.TryEnqueue(() => { RebuildBody(); Sync(); });
        else if (e.PropertyName == nameof(MainViewModel.NumOutputChannels))
            DispatcherQueue.TryEnqueue(() => { RebuildPairChips(); Sync(); });
        else if (e.PropertyName is nameof(MainViewModel.SpatialEnabled)
            or nameof(MainViewModel.SpatialMode)
            or nameof(MainViewModel.SpatialPairMask)
            or nameof(MainViewModel.SpatialWidthPct)
            or nameof(MainViewModel.SpatialBassWidthPct)
            or nameof(MainViewModel.SpatialShelfHz)
            or nameof(MainViewModel.SpatialSpanDeg)
            or nameof(MainViewModel.SpatialAttenDb)
            or nameof(MainViewModel.SpatialMidPct)
            or nameof(MainViewModel.SpatialTrimDb))
        {
            DispatcherQueue.TryEnqueue(Sync);
        }
    }

    private void RebuildBody()
    {
        _bodyHost.Content = _vm.IsDeviceConnected
            ? (_body ??= BuildBody())
            : DisconnectedOverlay.Create(
                "No device connected",
                "Connect a DSPi device (wire V36+) to configure the Stereo Spatializer.");
    }

    private FrameworkElement BuildHeader()
    {
        var g = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        g.Children.Add(new TextBlock
        {
            Text = "Stereo Spatializer",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var flyout = new MenuFlyout();
        void AddSection(string header, SpatialStartingPoint[] items)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = header, IsEnabled = false });
            foreach (var p in items)
            {
                var preset = p;
                var mi = new MenuFlyoutItem { Text = $"{preset.Name} — {preset.Detail}" };
                mi.Click += (_, _) => _vm.ApplySpatialConfig(preset.Apply(_vm.CaptureSpatialConfig()));
                flyout.Items.Add(mi);
            }
        }
        AddSection("Width", WidthPresets);
        flyout.Items.Add(new MenuFlyoutSeparator());
        AddSection("Crosstalk Cancellation (speakers)", XtcPresets);

        var presetsBtn = new DropDownButton
        {
            Content = "Starting Points",
            FontSize = 11,
            Flyout = flyout,
        };
        Grid.SetColumn(presetsBtn, 2);
        g.Children.Add(presetsBtn);

        Grid.SetColumn(_enable, 3);
        g.Children.Add(_enable);
        return g;
    }

    private FrameworkElement BuildBody()
    {
        var cols = new Grid { Padding = new Thickness(16, 14, 16, 16), ColumnSpacing = 18 };
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: stage drawing + caption
        var left = new StackPanel { Spacing = 10 };
        var stageCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            Child = _stageCanvas,
        };
        left.Children.Add(stageCard);
        _stageCaption.Foreground = _secondary;
        left.Children.Add(_stageCaption);
        cols.Children.Add(left);

        // Right: mode, output pairs, parameters, trim, warnings
        var right = new StackPanel { Spacing = 12 };
        right.Children.Add(_modePicker);

        var pairsRow = new StackPanel { Spacing = 6 };
        pairsRow.Children.Add(new TextBlock { Text = "OUTPUT PAIRS", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = _secondary, CharacterSpacing = 80 });
        RebuildPairChips();
        pairsRow.Children.Add(_pairPanel);
        right.Children.Add(pairsRow);

        _widthControls.Children.Add(_width);
        _widthControls.Children.Add(_bassWidth);
        _widthControls.Children.Add(_shelf);
        right.Children.Add(_widthControls);

        _xtcControls.Children.Add(_span);
        _xtcControls.Children.Add(_atten);
        _xtcControls.Children.Add(_mid);
        right.Children.Add(_xtcControls);

        right.Children.Add(Rule());
        right.Children.Add(_trim);
        right.Children.Add(_warningBanner);

        Grid.SetColumn(right, 1);
        cols.Children.Add(right);
        return cols;
    }

    private void RebuildPairChips()
    {
        _pairPanel.Children.Clear();
        _pairChips.Clear();
        int pairs = Math.Clamp((_vm.NumOutputChannels + 1) / 2, 1, 4);
        for (int p = 0; p < pairs; p++)
        {
            int pair = p;
            int lOut = 2 * p + 1;
            int rOut = 2 * p + 2;
            var chip = new ToggleButton
            {
                Content = $"Out {lOut}/{rOut}",
                FontSize = 11,
                Padding = new Thickness(8, 4, 8, 4),
                MinHeight = 0,
                MinWidth = 0,
            };
            chip.Click += (_, _) =>
            {
                if (_updating) return;
                _vm.SetSpatialPair(pair, chip.IsChecked == true);
            };
            _pairChips.Add(chip);
            _pairPanel.Children.Add(chip);
        }
    }

    private void Sync()
    {
        _updating = true;
        try
        {
            _enable.IsOn = _vm.SpatialEnabled;
            _modePicker.Selected = Math.Clamp(_vm.SpatialMode, 0, 1);

            for (int p = 0; p < _pairChips.Count; p++)
                _pairChips[p].IsChecked = (_vm.SpatialPairMask & (1 << p)) != 0;

            _width.Value = _vm.SpatialWidthPct;
            _bassWidth.Value = _vm.SpatialBassWidthPct;
            _shelf.Value = _vm.SpatialShelfHz;
            _span.Value = _vm.SpatialSpanDeg;
            _atten.Value = _vm.SpatialAttenDb;
            _mid.Value = _vm.SpatialMidPct;
            _trim.Value = _vm.SpatialTrimDb;

            bool isXtc = _vm.SpatialMode == SpatialMode.Xtc;
            _widthControls.Visibility = isXtc ? Visibility.Collapsed : Visibility.Visible;
            _xtcControls.Visibility = isXtc ? Visibility.Visible : Visibility.Collapsed;

            _stageCaption.Text = isXtc
                ? "Each speaker sends an inverted, delayed copy of the other side to cancel ear-to-ear crosstalk, expanding the stage beyond the speakers. Sit centred: the sweet spot is narrow."
                : "Width scales the difference (Side) between channels while keeping the centre (Mid) untouched, so mono sum is preserved.";

            string? warn = null;
            if (!isXtc && (_vm.SpatialWidthPct > 100f || _vm.SpatialBassWidthPct > 100f) && _vm.SpatialTrimDb > -2f)
                warn = "Width > 100% boosts stereo difference energy; consider adding negative Output Trim if peaks clip.";
            else if (isXtc && _vm.SpatialAttenDb >= 6f && _vm.SpatialTrimDb > -3f)
                warn = "High cancellation depth adds low-frequency boost; consider Output Trim to preserve headroom.";

            _warningBanner.Visibility = warn == null ? Visibility.Collapsed : Visibility.Visible;
            _warningText.Text = warn ?? "";
        }
        finally { _updating = false; }

        DrawStage();
    }

    private void DrawStage()
    {
        _stageCanvas.Children.Clear();
        double w = _stageCanvas.Width, h = _stageCanvas.Height;
        double cx = w / 2.0, cy = h * 0.78;
        double r = Math.Min(w, h) * 0.58;
        var accent = (Color)Application.Current.Resources["SystemAccentColor"];
        var faint = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));

        foreach (double scale in new[] { 0.55, 0.95 })
        {
            var arc = new Ellipse { Width = 2 * r * scale, Height = 2 * r * scale, Stroke = faint, StrokeThickness = 1 };
            Canvas.SetLeft(arc, cx - r * scale);
            Canvas.SetTop(arc, cy - r * scale);
            _stageCanvas.Children.Add(arc);
        }

        bool isXtc = _vm.SpatialMode == SpatialMode.Xtc;
        double baseSpan = isXtc ? _vm.SpatialSpanDeg : 30.0;
        double effectiveHalf = isXtc
            ? Math.Clamp(baseSpan * (1.0 + _vm.SpatialAttenDb / 6.0), 10.0, 82.0)
            : Math.Clamp(30.0 * (_vm.SpatialWidthPct / 100.0), 4.0, 85.0);

        // Stage wedge polygon
        var wedge = new Polygon
        {
            Fill = new SolidColorBrush(Color.FromArgb((byte)(_vm.SpatialEnabled ? 55 : 22), accent.R, accent.G, accent.B)),
            Stroke = new SolidColorBrush(Color.FromArgb((byte)(_vm.SpatialEnabled ? 180 : 70), accent.R, accent.G, accent.B)),
            StrokeThickness = 1.5,
        };
        wedge.Points.Add(new Point(cx, cy));
        for (int s = -12; s <= 12; s++)
        {
            double deg = effectiveHalf * s / 12.0;
            double rad = deg * Math.PI / 180.0;
            wedge.Points.Add(new Point(cx + r * 0.92 * Math.Sin(rad), cy - r * 0.92 * Math.Cos(rad)));
        }
        _stageCanvas.Children.Add(wedge);

        // Speaker dots
        foreach (double sign in new[] { -1.0, 1.0 })
        {
            double rad = sign * baseSpan * Math.PI / 180.0;
            double sx = cx + r * 0.85 * Math.Sin(rad);
            double sy = cy - r * 0.85 * Math.Cos(rad);
            var spk = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Colors.White) };
            Canvas.SetLeft(spk, sx - 5);
            Canvas.SetTop(spk, sy - 5);
            _stageCanvas.Children.Add(spk);
        }

        // Listener head
        var head = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
        };
        Canvas.SetLeft(head, cx - 7);
        Canvas.SetTop(head, cy - 7);
        _stageCanvas.Children.Add(head);
    }

    private ParameterRow Row(string label, string unit, float min, float max, int dec, float step,
        Action<float> live, Action<float> commit, string tip) =>
        new(label, unit, min, max,
            set: v => { if (!_updating) commit(v); },
            live: live)
        {
            MaxDecimals = dec,
            ScrollStep = step,
            Help = tip,
        };

    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
}
