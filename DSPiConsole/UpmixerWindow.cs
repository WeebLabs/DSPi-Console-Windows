using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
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
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// Stereo Upmixer v2 (wire V35+, RP2350): two independent profiles with per-profile
/// source pairs, active input-count toggles, layout preset cards (3.0 to Vocal Cut),
/// clickable room speaker map for per-channel output mask / trim / polarity, and
/// Centre / Ambience engine tabs.
/// </summary>
public sealed class UpmixerWindow : Window
{
    private static readonly int[] CentreWire = { (int)UpmixCenterMode.Off, (int)UpmixCenterMode.Passive, (int)UpmixCenterMode.Adaptive };

    private static readonly Color[] GenColors =
    {
        Color.FromArgb(255, 82, 158, 255),   // A'
        Color.FromArgb(255, 247, 97, 107),   // B'
        Color.FromArgb(255, 66, 209, 133),   // C
        Color.FromArgb(255, 168, 128, 255),  // SA
        Color.FromArgb(255, 242, 117, 204),  // SB
        Color.FromArgb(255, 255, 163, 66),   // BA
        Color.FromArgb(255, 250, 209, 71),   // BB
    };

    private static readonly double[] GenAnglesDeg = { -30, 30, 0, -100, 100, -145, 145 };

    private sealed record UpmixLayoutPreset(string Name, string Detail, Func<UpmixProfile, UpmixProfile> Build)
    {
        public bool Matches(UpmixProfile p)
        {
            var t = Build(p.Clone());
            return t.Routes.SequenceEqual(p.Routes)
                && t.SrcA == p.SrcA
                && t.SrcB == p.SrcB
                && t.CenterMode == p.CenterMode
                && t.SurroundMode == p.SurroundMode;
        }
    }

    private static UpmixRoute MakeRoute(float trimDb, params int[] outputs)
    {
        ushort mask = 0;
        foreach (int o in outputs) mask |= (ushort)(1 << o);
        return new UpmixRoute(mask, UpmixRoute.Q1FromDb(trimDb), false);
    }

    private static UpmixProfile MakeBase(UpmixProfile p, byte centre, byte surround)
    {
        var q = p.Clone();
        q.Enabled = true;
        q.SrcA = 0;
        q.SrcB = 1;
        q.ActiveCounts = 0x01;
        q.CenterMode = centre;
        q.SurroundMode = surround;
        q.Routes = new UpmixRoute[UpmixLimits.NumGen];
        return q;
    }

    private static readonly UpmixLayoutPreset[] LayoutPresets =
    {
        new("3.0", "Left, centre and right: fronts on outputs 1-2, centre on output 3. Stereo input only.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Off);
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 0);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 1);
            q.Routes[UpmixLimits.GenC] = MakeRoute(-3, 2);
            return q;
        }),
        new("5.0", "Adds side ambience on outputs 5-6. Keep the sub on the matrix (L+R) on output 4.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Adaptive);
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 0);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 1);
            q.Routes[UpmixLimits.GenC] = MakeRoute(-3, 2);
            q.Routes[UpmixLimits.GenSA] = MakeRoute(0, 4);
            q.Routes[UpmixLimits.GenSB] = MakeRoute(0, 5);
            return q;
        }),
        new("7.0", "Adds back ambience on outputs 7-8. More back distance comes from those outputs' delay.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Adaptive);
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 0);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 1);
            q.Routes[UpmixLimits.GenC] = MakeRoute(-3, 2);
            q.Routes[UpmixLimits.GenSA] = MakeRoute(0, 4);
            q.Routes[UpmixLimits.GenSB] = MakeRoute(0, 5);
            q.Routes[UpmixLimits.GenBA] = MakeRoute(0, 6);
            q.Routes[UpmixLimits.GenBB] = MakeRoute(0, 7);
            return q;
        }),
        new("5.1 to 7.1", "Works on the surround pair (inputs 5-6) of a 6 or 8-channel stream: sides on outputs 5-6, a back centre on outputs 7-8.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Off);
            q.SrcA = 4;
            q.SrcB = 5;
            q.ActiveCounts = 0x0C;
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 4);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 5);
            q.Routes[UpmixLimits.GenC] = MakeRoute(-3, 6, 7);
            return q;
        }),
        new("Centre Fill", "The extracted centre alone on output 3, for a fill or centre-only speaker. Fronts stay on the matrix.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Off);
            q.CenterWidthPct = 100f;
            q.Routes[UpmixLimits.GenC] = MakeRoute(-3, 2);
            return q;
        }),
        new("Dialogue", "Fronts on outputs 1-2 with the centre added back underneath and a presence lift, so voices come forward.", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Off);
            q.CenterWidthPct = 100f;
            q.PresenceDb = 3f;
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 0);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 1);
            q.Routes[UpmixLimits.GenC] = MakeRoute(-9, 0, 1);
            return q;
        }),
        new("Vocal Cut", "Removes the centre from outputs 1-2 and discards it (karaoke-style).", p =>
        {
            var q = MakeBase(p, (byte)UpmixCenterMode.Adaptive, (byte)UpmixSurroundMode.Off);
            q.CenterWidthPct = 0f;
            q.StrengthPct = 100f;
            q.Routes[UpmixLimits.GenA] = MakeRoute(0, 0);
            q.Routes[UpmixLimits.GenB] = MakeRoute(0, 1);
            return q;
        }),
    };

    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly ContentControl _bodyHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly SegmentedPicker _profilePicker = new(new[] { "Profile 1", "Profile 2" }, height: 24, fontSize: 12);
    private readonly ToggleSwitch _enable = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private readonly SegmentedPicker _engineTab = new(new[] { "Centre", "Ambience" }, height: 24, fontSize: 12);
    private readonly SegmentedPicker _centreMode = new(new[] { "Off", "Sinner", "Logician" }, height: 24, fontSize: 12);
    private readonly SegmentedPicker _surroundMode = new(new[] { "Off", "Sinner", "Logician" }, height: 24, fontSize: 12);
    private readonly ParameterRow _strength, _width, _presence, _threshold, _attack, _release, _detHpf;
    private readonly ParameterRow _surDelay, _surHpf, _surLpf, _decorr, _backOffset;
    private readonly StackPanel _centreSection = new() { Spacing = 10 }, _surroundSection = new() { Spacing = 10 };
    private readonly StackPanel _logicianRows = new() { Spacing = 10 };

    private readonly ComboBox _srcAPicker = new() { FontSize = 11, MinHeight = 26 };
    private readonly ComboBox _srcBPicker = new() { FontSize = 11, MinHeight = 26 };
    private readonly ToggleButton[] _countChips = new ToggleButton[4];
    private readonly Button[] _layoutButtons = new Button[LayoutPresets.Length];

    private readonly Ellipse _statusDot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontSize = 11, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
    private readonly Gauge _corr, _centreGain, _lsGain, _rsGain;

    // Room speaker map + route editor
    private readonly Canvas _roomCanvas = new() { Width = 380, Height = 260 };
    private readonly Button[] _speakerButtons = new Button[UpmixLimits.NumGen];
    private readonly TextBlock[] _speakerSubLabels = new TextBlock[UpmixLimits.NumGen];
    private readonly Ellipse[] _speakerRings = new Ellipse[UpmixLimits.NumGen];
    private readonly TextBlock _routeTitle = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _routeSubtitle = new() { FontSize = 11 };
    private readonly WrapGrid _outputChipsGrid = new() { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 9 };
    private readonly List<ToggleButton> _outputChips = new();
    private readonly Slider _routeTrimSlider = new() { Minimum = -40, Maximum = 6, StepFrequency = 0.5, Width = 170 };
    private readonly TextBlock _routeTrimValue = new() { FontSize = 11, Width = 54, TextAlignment = TextAlignment.Right };
    private readonly ToggleSwitch _routeInvert = new() { OnContent = "Inverted", OffContent = "Normal", MinWidth = 0 };

    private FrameworkElement? _body;
    private int _selectedProfile;
    private int _selectedGen = UpmixLimits.GenC;
    private bool _updating;

    public UpmixerWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        ToolWindowChrome.Apply(this, "Stereo Upmixer", 940, 680, fitContent: true);

        var accent = (Color)Application.Current.Resources["SystemAccentColor"];
        _corr = new Gauge("Correlation", accent, _secondary);
        _centreGain = new Gauge("Centre gain", Color.FromArgb(255, 48, 209, 88), _secondary);
        _lsGain = new Gauge("Ls gain", Color.FromArgb(255, 191, 90, 242), _secondary);
        _rsGain = new Gauge("Rs gain", Color.FromArgb(255, 255, 55, 95), _secondary);

        _strength = Row("Strength", "%", UpmixLimits.StrengthMinPct, UpmixLimits.StrengthMaxPct, 0, 1, UpmixParam.Strength, v => _vm.SetUpmixStrength(_selectedProfile, v),
            "Centre extraction strength; scales both the C output and how much centre energy is removed from L/R.");
        _width = Row("Centre Width", "%", UpmixLimits.WidthMinPct, UpmixLimits.WidthMaxPct, 0, 1, UpmixParam.CenterWidth, v => _vm.SetUpmixCenterWidth(_selectedProfile, v),
            "How much extracted centre stays in L/R. 0 = full removal; 100 = L/R untouched.");
        _presence = Row("Presence", "dB", UpmixLimits.PresenceMinDb, UpmixLimits.PresenceMaxDb, 1, 0.5f, UpmixParam.Presence, v => _vm.SetUpmixPresence(_selectedProfile, v),
            "Voice presence bell at 3 kHz (Q 0.6). Stored in 0.5 dB steps.");
        _threshold = Row("Correlation Threshold", "%", UpmixLimits.ThresholdMinPct, UpmixLimits.ThresholdMaxPct, 0, 1, UpmixParam.Threshold, v => _vm.SetUpmixThreshold(_selectedProfile, v),
            "Correlation gate. Below this, nothing is extracted.");
        _attack = Row("Attack", "ms", UpmixLimits.AttackMinMs, UpmixLimits.AttackMaxMs, 0, 1, UpmixParam.Attack, v => _vm.SetUpmixAttack(_selectedProfile, v),
            "Centre gain rise time (Logician mode).");
        _release = Row("Release", "ms", UpmixLimits.ReleaseMinMs, UpmixLimits.ReleaseMaxMs, 0, 5, UpmixParam.Release, v => _vm.SetUpmixRelease(_selectedProfile, v),
            "Centre gain fall time (Logician mode).");
        _detHpf = Row("Detector HPF", "Hz", UpmixLimits.DetHpfMinHz, UpmixLimits.DetHpfMaxHz, 0, 5, UpmixParam.DetectorHpf, v => _vm.SetUpmixDetectorHpf(_selectedProfile, v),
            "Detector bass-cut corner.");
        _surDelay = Row("Delay", "ms", UpmixLimits.SurDelayMinMs, UpmixLimits.SurDelayMaxMs, 1, 0.5f, UpmixParam.SurroundDelay, v => _vm.SetUpmixSurroundDelay(_selectedProfile, v),
            "Haas delay on side channels.");
        _surHpf = Row("Band-limit HPF", "Hz", UpmixLimits.SurHpfMinHz, UpmixLimits.SurHpfMaxHz, 0, 5, UpmixParam.SurroundHpf, v => _vm.SetUpmixSurroundHpf(_selectedProfile, v),
            "Surround high-pass.");
        _surLpf = Row("Band-limit LPF", "Hz", UpmixLimits.SurLpfMinHz, UpmixLimits.SurLpfMaxHz, 0, 100, UpmixParam.SurroundLpf, v => _vm.SetUpmixSurroundLpf(_selectedProfile, v),
            "Surround low-pass.");
        _decorr = Row("Decorrelation", "%", UpmixLimits.DecorrMinPct, UpmixLimits.DecorrMaxPct, 0, 1, UpmixParam.Decorr, v => _vm.SetUpmixDecorr(_selectedProfile, v),
            "Schroeder allpass decorrelator amount.");
        _backOffset = Row("Back Offset", "ms", UpmixLimits.BackOffsetMinMs, UpmixLimits.BackOffsetMaxMs, 1, 0.5f, UpmixParam.BackOffset, v => _vm.SetUpmixBackOffset(_selectedProfile, v),
            "Extra delay on BA/BB relative to SA/SB.");

        _profilePicker.Picked += i => { _selectedProfile = i; Sync(); };
        _enable.Toggled += (_, _) => { if (!_updating) _vm.SetUpmixEnabled(_selectedProfile, _enable.IsOn); };
        _centreMode.Picked += i => { if (!_updating) _vm.SetUpmixCenterMode(_selectedProfile, (byte)CentreWire[i]); };
        _surroundMode.Picked += i => { if (!_updating) _vm.SetUpmixSurroundMode(_selectedProfile, (byte)i); };
        _engineTab.Picked += _ => UpdateEngineTab();

        _srcAPicker.SelectionChanged += (_, _) =>
        {
            if (!_updating && _srcAPicker.SelectedIndex >= 0)
                _vm.SetUpmixSourceA(_selectedProfile, _srcAPicker.SelectedIndex);
        };
        _srcBPicker.SelectionChanged += (_, _) =>
        {
            if (!_updating && _srcBPicker.SelectedIndex >= 0)
                _vm.SetUpmixSourceB(_selectedProfile, _srcBPicker.SelectedIndex);
        };

        _routeTrimSlider.ValueChanged += (_, _) =>
        {
            if (_updating) return;
            var prof = _vm.GetUpmixProfile(_selectedProfile);
            var cur = prof.Routes[_selectedGen];
            int q1 = UpmixRoute.Q1FromDb((float)_routeTrimSlider.Value);
            _routeTrimValue.Text = $"{q1 / 2f:+0.0;-0.0;0.0} dB";
            _vm.SetUpmixRoute(_selectedProfile, _selectedGen, cur with { TrimQ1 = q1 });
        };
        _routeInvert.Toggled += (_, _) =>
        {
            if (_updating) return;
            var prof = _vm.GetUpmixProfile(_selectedProfile);
            var cur = prof.Routes[_selectedGen];
            _vm.SetUpmixRoute(_selectedProfile, _selectedGen, cur with { Invert = _routeInvert.IsOn });
        };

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

        var statusGate = new DSPiConsole.Core.InFlightGate();
        _statusTimer.Tick += async (_, _) =>
        {
            if (!statusGate.TryEnter()) return;
            try
            {
                if (_vm.IsDeviceConnected && _vm.UpmixSupported)
                    await _vm.PollUpmixStatusAsync();
            }
            finally { statusGate.Exit(); }
        };

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) _statusTimer.Stop();
            else _statusTimer.Start();
        };

        _vm.PropertyChanged += OnVmChanged;
        _vm.UpmixChanged += OnUpmixChanged;
        Closed += (_, _) =>
        {
            _statusTimer.Stop();
            _vm.PropertyChanged -= OnVmChanged;
            _vm.UpmixChanged -= OnUpmixChanged;
        };

        RebuildBody();
        Sync();
        _statusTimer.Start();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UpmixStatus))
            DispatcherQueue.TryEnqueue(SyncStatus);
        else if (e.PropertyName is nameof(MainViewModel.IsDeviceConnected) or nameof(MainViewModel.UpmixSupported))
            DispatcherQueue.TryEnqueue(() => { RebuildBody(); Sync(); });
        else if (e.PropertyName is nameof(MainViewModel.NumOutputChannels) or nameof(MainViewModel.ActiveInputChannelCount))
            DispatcherQueue.TryEnqueue(() => { RebuildOutputChips(); Sync(); });
    }

    private void OnUpmixChanged() => DispatcherQueue.TryEnqueue(Sync);

    private void RebuildBody()
    {
        _bodyHost.Content = _vm.IsDeviceConnected
            ? (_body ??= BuildBody())
            : DisconnectedOverlay.Create(
                "No device connected",
                "Connect a DSPi device (RP2350, wire V35+) to configure the upmixer.");
    }

    private FrameworkElement BuildHeader()
    {
        var g = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "Stereo Upmixer",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        g.Children.Add(title);

        Grid.SetColumn(_profilePicker, 2);
        g.Children.Add(_profilePicker);

        Grid.SetColumn(_enable, 3);
        g.Children.Add(_enable);
        return g;
    }

    private FrameworkElement BuildBody()
    {
        var page = new StackPanel { Padding = new Thickness(16, 12, 16, 14), Spacing = 12 };

        // Status + gauges strip
        var statusCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255))
        };
        var statusGrid = new Grid { ColumnSpacing = 12 };
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var statusLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        statusLeft.Children.Add(_statusDot);
        statusLeft.Children.Add(_statusText);
        statusGrid.Children.Add(statusLeft);

        var gauges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        gauges.Children.Add(_corr);
        gauges.Children.Add(_centreGain);
        gauges.Children.Add(_lsGain);
        gauges.Children.Add(_rsGain);
        Grid.SetColumn(gauges, 2);
        statusGrid.Children.Add(gauges);
        statusCard.Child = statusGrid;
        page.Children.Add(statusCard);

        // Layout presets + sources/counts bar
        var topControls = new Grid { ColumnSpacing = 12 };
        topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var layoutsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        for (int i = 0; i < LayoutPresets.Length; i++)
        {
            int idx = i;
            var preset = LayoutPresets[i];
            var btn = new Button
            {
                Content = preset.Name,
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4),
                MinHeight = 0,
            };
            ToolTipService.SetToolTip(btn, preset.Detail);
            btn.Click += (_, _) => _vm.ApplyUpmixProfile(_selectedProfile, preset.Build(_vm.GetUpmixProfile(_selectedProfile)));
            _layoutButtons[i] = btn;
            layoutsPanel.Children.Add(btn);
        }
        topControls.Children.Add(layoutsPanel);

        var srcAndCounts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        for (int ch = 0; ch < 8; ch++)
        {
            _srcAPicker.Items.Add($"In {ch + 1}");
            _srcBPicker.Items.Add($"In {ch + 1}");
        }
        srcAndCounts.Children.Add(new TextBlock { Text = "A", FontSize = 11, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        srcAndCounts.Children.Add(_srcAPicker);
        srcAndCounts.Children.Add(new TextBlock { Text = "B", FontSize = 11, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        srcAndCounts.Children.Add(_srcBPicker);

        for (int k = 0; k < 4; k++)
        {
            int bit = k;
            var chip = new ToggleButton
            {
                Content = $"{2 * (k + 1)}ch",
                FontSize = 10,
                Padding = new Thickness(7, 3, 7, 3),
                MinHeight = 0,
                MinWidth = 0,
            };
            ToolTipService.SetToolTip(chip, $"Serve {2 * (k + 1)}-channel input streams");
            chip.Click += (_, _) =>
            {
                if (_updating) return;
                byte mask = _vm.GetUpmixProfile(_selectedProfile).ActiveCounts;
                mask ^= (byte)(1 << bit);
                _vm.SetUpmixActiveCounts(_selectedProfile, mask);
            };
            _countChips[k] = chip;
            srcAndCounts.Children.Add(chip);
        }
        Grid.SetColumn(srcAndCounts, 1);
        topControls.Children.Add(srcAndCounts);
        page.Children.Add(topControls);

        // Main two-column split: Room speaker map + route editor | Centre/Ambience tabs
        var columns = new Grid { ColumnSpacing = 18 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        columns.Children.Add(BuildRoomColumn());
        var right = BuildEngineColumn();
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        page.Children.Add(columns);

        return page;
    }

    private FrameworkElement BuildRoomColumn()
    {
        var col = new StackPanel { Spacing = 10 };

        var mapCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
        };

        DrawRoomBackground();
        double cx = _roomCanvas.Width / 2.0, cy = _roomCanvas.Height * 0.48;
        double rx = _roomCanvas.Width * 0.36, ry = _roomCanvas.Height * 0.35;

        for (int g = 0; g < UpmixLimits.NumGen; g++)
        {
            int gen = g;
            double rad = GenAnglesDeg[g] * Math.PI / 180.0;
            double px = cx + rx * Math.Sin(rad);
            double py = cy - ry * Math.Cos(rad);

            var ring = new Ellipse
            {
                Width = 54,
                Height = 38,
                Stroke = new SolidColorBrush(GenColors[g]),
                StrokeThickness = 2,
                Opacity = 0.0,
            };
            Canvas.SetLeft(ring, px - 27);
            Canvas.SetTop(ring, py - 19);
            _roomCanvas.Children.Add(ring);
            _speakerRings[g] = ring;

            var sub = new TextBlock
            {
                FontSize = 9,
                Foreground = _secondary,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            _speakerSubLabels[g] = sub;

            var stack = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = UpmixLimits.GenShortNames[g],
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(GenColors[g]),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            stack.Children.Add(sub);

            var btn = new Button
            {
                Content = stack,
                Width = 50,
                Height = 34,
                Padding = new Thickness(2),
                MinHeight = 0,
                MinWidth = 0,
            };
            ToolTipService.SetToolTip(btn, UpmixLimits.GenNames[g]);
            btn.Click += (_, _) => { _selectedGen = gen; SyncRouteEditor(); };
            Canvas.SetLeft(btn, px - 25);
            Canvas.SetTop(btn, py - 17);
            _roomCanvas.Children.Add(btn);
            _speakerButtons[g] = btn;
        }

        mapCard.Child = _roomCanvas;
        col.Children.Add(mapCard);

        // Route editor for selected speaker
        var editorCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
        };
        var ed = new StackPanel { Spacing = 8 };
        ed.Children.Add(_routeTitle);
        ed.Children.Add(_routeSubtitle);

        RebuildOutputChips();
        ed.Children.Add(_outputChipsGrid);

        var trimRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        trimRow.Children.Add(new TextBlock { Text = "Trim", FontSize = 11, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        trimRow.Children.Add(_routeTrimSlider);
        trimRow.Children.Add(_routeTrimValue);
        trimRow.Children.Add(_routeInvert);
        ed.Children.Add(trimRow);

        editorCard.Child = ed;
        col.Children.Add(editorCard);
        return col;
    }

    private void DrawRoomBackground()
    {
        double cx = _roomCanvas.Width / 2.0, cy = _roomCanvas.Height * 0.48;
        var stroke = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        foreach (double scale in new[] { 0.45, 0.85 })
        {
            double w = _roomCanvas.Width * 0.72 * scale;
            double h = _roomCanvas.Height * 0.70 * scale;
            var e = new Ellipse { Width = w, Height = h, Stroke = stroke, StrokeThickness = 1 };
            Canvas.SetLeft(e, cx - w / 2);
            Canvas.SetTop(e, cy - h / 2);
            _roomCanvas.Children.Add(e);
        }
        var listener = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
        };
        Canvas.SetLeft(listener, cx - 7);
        Canvas.SetTop(listener, cy - 7);
        _roomCanvas.Children.Add(listener);
    }

    private void RebuildOutputChips()
    {
        _outputChipsGrid.Children.Clear();
        _outputChips.Clear();
        int n = Math.Clamp(_vm.NumOutputChannels, 1, 9);
        for (int o = 0; o < n; o++)
        {
            int outIdx = o;
            var chip = new ToggleButton
            {
                Content = $"Out {o + 1}",
                FontSize = 10,
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 4, 4),
                MinHeight = 0,
                MinWidth = 0,
            };
            chip.Click += (_, _) =>
            {
                if (_updating) return;
                var prof = _vm.GetUpmixProfile(_selectedProfile);
                var cur = prof.Routes[_selectedGen];
                ushort mask = (ushort)(cur.OutMask ^ (1 << outIdx));
                _vm.SetUpmixRoute(_selectedProfile, _selectedGen, cur with { OutMask = mask });
            };
            _outputChips.Add(chip);
            _outputChipsGrid.Children.Add(chip);
        }
    }

    private FrameworkElement BuildEngineColumn()
    {
        var col = new StackPanel { Spacing = 10 };
        col.Children.Add(_engineTab);

        var cRow = new Grid { ColumnSpacing = 12 };
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cRow.Children.Add(new TextBlock { Text = "Centre Mode", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_centreMode, 1);
        cRow.Children.Add(_centreMode);
        _centreSection.Children.Add(cRow);
        _centreSection.Children.Add(_strength);
        _centreSection.Children.Add(_width);
        _centreSection.Children.Add(_presence);
        _logicianRows.Children.Add(_threshold);
        _logicianRows.Children.Add(_attack);
        _logicianRows.Children.Add(_release);
        _logicianRows.Children.Add(_detHpf);
        _centreSection.Children.Add(_logicianRows);
        col.Children.Add(_centreSection);

        var sRow = new Grid { ColumnSpacing = 12 };
        sRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sRow.Children.Add(new TextBlock { Text = "Surround Mode", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_surroundMode, 1);
        sRow.Children.Add(_surroundMode);
        _surroundSection.Children.Add(sRow);
        _surroundSection.Children.Add(_surDelay);
        _surroundSection.Children.Add(_surHpf);
        _surroundSection.Children.Add(_surLpf);
        _surroundSection.Children.Add(_decorr);
        _surroundSection.Children.Add(_backOffset);
        col.Children.Add(_surroundSection);

        UpdateEngineTab();
        return col;
    }

    private void UpdateEngineTab()
    {
        bool centre = _engineTab.Selected == 0;
        _centreSection.Visibility = centre ? Visibility.Visible : Visibility.Collapsed;
        _surroundSection.Visibility = centre ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Sync()
    {
        _updating = true;
        try
        {
            var p = _vm.GetUpmixProfile(_selectedProfile);
            _profilePicker.Selected = _selectedProfile;
            _enable.IsOn = p.Enabled;
            _centreMode.Selected = Math.Max(0, Array.IndexOf(CentreWire, p.CenterMode));
            _surroundMode.Selected = Math.Clamp((int)p.SurroundMode, 0, 2);

            _strength.Value = p.StrengthPct;
            _width.Value = p.CenterWidthPct;
            _presence.Value = p.PresenceDb;
            _threshold.Value = p.CorrThresholdPct;
            _attack.Value = p.AttackMs;
            _release.Value = p.ReleaseMs;
            _detHpf.Value = p.DetectorHpfHz;
            _surDelay.Value = p.SurroundDelayMs;
            _surHpf.Value = p.SurroundHpfHz;
            _surLpf.Value = p.SurroundLpfHz;
            _decorr.Value = p.DecorrPct;
            _backOffset.Value = p.BackOffsetMs;

            bool logician = p.CenterMode == (byte)UpmixCenterMode.Adaptive;
            _logicianRows.Opacity = logician ? 1.0 : 0.4;
            _logicianRows.IsHitTestVisible = logician;

            _srcAPicker.SelectedIndex = Math.Clamp(p.SrcA, 0, 7);
            _srcBPicker.SelectedIndex = Math.Clamp(p.SrcB, 0, 7);
            for (int k = 0; k < 4; k++)
                _countChips[k].IsChecked = (p.ActiveCounts & (1 << k)) != 0;

            for (int i = 0; i < LayoutPresets.Length; i++)
            {
                bool matched = LayoutPresets[i].Matches(p);
                _layoutButtons[i].BorderThickness = new Thickness(matched ? 1.5 : 1);
                _layoutButtons[i].Opacity = matched ? 1.0 : 0.8;
            }

            for (int g = 0; g < UpmixLimits.NumGen; g++)
            {
                var r = p.Routes[g];
                _speakerSubLabels[g].Text = FormatMaskShort(r.OutMask);
                _speakerButtons[g].Opacity = r.OutMask != 0 ? 1.0 : 0.45;
            }
        }
        finally { _updating = false; }

        SyncRouteEditor();
        SyncStatus();
    }

    private void SyncRouteEditor()
    {
        _updating = true;
        try
        {
            var p = _vm.GetUpmixProfile(_selectedProfile);
            var r = p.Routes[_selectedGen];
            _routeTitle.Text = $"{UpmixLimits.GenNames[_selectedGen]} ({UpmixLimits.GenShortNames[_selectedGen]})";
            _routeSubtitle.Text = r.OutMask == 0
                ? "Not routed to any output"
                : $"Routed to {FormatMaskLong(r.OutMask)}";

            for (int g = 0; g < UpmixLimits.NumGen; g++)
                _speakerRings[g].Opacity = g == _selectedGen ? 1.0 : 0.0;

            for (int o = 0; o < _outputChips.Count; o++)
                _outputChips[o].IsChecked = (r.OutMask & (1 << o)) != 0;

            _routeTrimSlider.Value = r.TrimDb;
            _routeTrimValue.Text = $"{r.TrimDb:+0.0;-0.0;0.0} dB";
            _routeInvert.IsOn = r.Invert;
        }
        finally { _updating = false; }
    }

    private void SyncStatus()
    {
        var s = _vm.UpmixStatus;
        if (s == null)
        {
            _statusDot.Fill = _secondary;
            _statusText.Text = "No telemetry";
            return;
        }
        Color dot = s.Active
            ? Color.FromArgb(255, 48, 209, 88)
            : Color.FromArgb(255, 255, 159, 10);
        _statusDot.Fill = new SolidColorBrush(dot);
        string profTag = s.ActiveProfile is { } ap ? $" (Profile {ap + 1})" : "";
        _statusText.Text = s.ParkedReason switch
        {
            UpmixParkedReason.Active => $"Active{profTag}",
            UpmixParkedReason.Disabled => "Disabled",
            UpmixParkedReason.NoProfile => "No profile for input count",
            UpmixParkedReason.RateTooHigh => "Parked: sample rate > 48 kHz",
            UpmixParkedReason.NoSource => "Parked: source missing",
            UpmixParkedReason.Fading => $"Fading{profTag}",
            UpmixParkedReason.NothingRouted => "Parked: nothing routed",
            _ => $"Parked ({s.ParkedReason})",
        };
        _corr.Update(Math.Clamp((s.Correlation + 1f) / 2f, 0f, 1f), s.Correlation.ToString("+0.00;-0.00;0.00"));
        _centreGain.Update(s.CenterGain, $"{s.CenterGain * 100f:0}%");
        _lsGain.Update(s.LsGain, $"{s.LsGain * 100f:0}%");
        _rsGain.Update(s.RsGain, $"{s.RsGain * 100f:0}%");
    }

    private static string FormatMaskShort(ushort mask)
    {
        if (mask == 0) return "—";
        var parts = new List<string>();
        for (int i = 0; i < 9; i++)
            if ((mask & (1 << i)) != 0) parts.Add($"{i + 1}");
        return string.Join(",", parts);
    }

    private static string FormatMaskLong(ushort mask)
    {
        var parts = new List<string>();
        for (int i = 0; i < 9; i++)
            if ((mask & (1 << i)) != 0) parts.Add($"Out {i + 1}");
        return string.Join(", ", parts);
    }

    private ParameterRow Row(string label, string unit, float min, float max, int dec, float step,
        ushort paramId, Action<float> commit, string tip) =>
        new(label, unit, min, max,
            set: v => { if (!_updating) commit(v); },
            live: v => _vm.SendUpmixLive(_selectedProfile, paramId, v))
        {
            MaxDecimals = dec,
            ScrollStep = step,
            Help = tip,
        };

    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };

    /// <summary>One labelled telemetry bar with its reading.</summary>
    private sealed class Gauge : Grid
    {
        private readonly Grid _track = new() { Height = 6, Width = 56, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _fill;
        private readonly TextBlock _reading;

        public Gauge(string label, Color color, Brush secondary)
        {
            ColumnSpacing = 6;
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            Children.Add(new TextBlock { Text = label, FontSize = 10, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center });
            _track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromArgb(38, 128, 128, 128)) });
            _fill = new Border { CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            _track.Children.Add(_fill);
            SetColumn(_track, 1);
            Children.Add(_track);
            _reading = new TextBlock
            {
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                FontFamily = new FontFamily("Cascadia Code, Consolas"),
                Foreground = secondary,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            SetColumn(_reading, 2);
            Children.Add(_reading);
        }

        public void Update(float value, string reading)
        {
            _fill.Width = Math.Clamp(value, 0, 1) * _track.Width;
            _reading.Text = reading;
        }
    }
}
