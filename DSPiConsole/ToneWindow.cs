using System.ComponentModel;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Knob = DSPiConsole.ViewModels.MainViewModel.ToneKnob;

namespace DSPiConsole;

/// <summary>
/// Tone controls. Two columns, as the Loudness window: the response, which keeps
/// its place and scale while a mode shows fewer controls, and the knobs of the
/// chosen mode with the outputs they act on. After the macOS Console's ToneView.
/// </summary>
public sealed class ToneWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly ToggleSwitch _enable = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly ToolCurveGraph _graph = new();
    /// <summary>A drag's values, shown by the curve until the model commits.</summary>
    private readonly Dictionary<Knob, float> _live = new();
    private (ToneMode, float, float, float)? _base;

    private readonly SegmentedPicker _mode = new(Enum.GetValues<ToneMode>().Select(ToneModes.Name).ToArray());
    private readonly TextBlock _modeCaption;
    private readonly ParameterRow _bass, _treble, _tilt, _tiltQuad34;
    private readonly SegmentedPicker _bassSwitch = new(
        ToneModes.BassPositions.Select(p => p.Short).ToArray(), ToneModes.BassPositions.Select(p => p.Name).ToArray());
    private readonly TextBlock _bassName;
    private readonly StackPanel _bassSwitchRow = new() { Spacing = 6 };
    private readonly Border _secondRule = Rule(), _thirdRule = Rule();
    private readonly DropDownButton _presets;
    private readonly ContentControl _chipHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private MaskChipGrid? _chips;
    private bool _updating;

    public ToneWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        ToolWindowChrome.Apply(this, "Tone Controls", 780, 600, fitContent: true);

        _modeCaption = Caption("");
        _bassName = new TextBlock { FontSize = 11, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _bass = Row("Bass", Knob.Bass, ToneModes.RangeDb);
        _treble = Row("Treble", Knob.Treble, ToneModes.RangeDb);
        _tilt = Row("Tilt", Knob.Tilt, ToneModes.RangeDb);
        _tilt.Caption = "Leans the whole range. Up is brighter, down is warmer.";
        _tiltQuad34 = Row("Tilt", Knob.Tilt, ToneModes.TiltRange(ToneMode.Quad34));
        _tiltQuad34.Caption = "Leans the range around 850 Hz. Up is brighter, down is warmer.";

        var menu = new MenuFlyout();
        void Preset(string text, int mask)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => _vm.ToneOutputMask = mask;
            menu.Items.Add(item);
        }
        Preset("All outputs", 0xFFFF);
        Preset("Outputs 1 and 2 only (headphones)", 0x0003);
        Preset("None", 0);
        _presets = new DropDownButton
        {
            Content = "Presets", FontSize = 11, Padding = new Thickness(8, 2, 8, 3), Flyout = menu,
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
        };

        var root = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(BuildHeader());
        var rule = Rule();
        Grid.SetRow(rule, 1);
        root.Children.Add(rule);
        var body = new ScrollViewer { Content = BuildBody(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(body, 2);
        root.Children.Add(body);
        Content = root;

        _enable.Toggled += (_, _) => { if (!_updating) _vm.ToneEnabled = _enable.IsOn; };
        _mode.Picked += i => _vm.ToneMode = (ToneMode)i;
        _bassSwitch.Picked += i => _vm.SetTone(Knob.Bass, ToneModes.BassPositions[i].Value);
        _vm.PropertyChanged += OnVmPropertyChanged;
        Closed += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _graph.Dispose();
        };
        BuildChips();
        Refresh();
    }

    private ParameterRow Row(string title, Knob knob, float range) =>
        new(title, "dB", -range, range, set: v => _vm.SetTone(knob, v), live: v =>
        {
            _vm.SendToneLive(knob, v);
            _live[knob] = v;
            DrawCurve();
        })
        { ScrollStep = 0.5f, MaxDecimals = 1, ResetValue = 0 };

    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };

    private TextBlock SectionLabel(string text) => new()
    {
        Text = text, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center,
    };

    private TextBlock Caption(string text) => new() { Text = text, FontSize = 10, Foreground = _secondary, TextWrapping = TextWrapping.Wrap };

    private static TextBlock RowTitle(string text) => new() { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium };

    private FrameworkElement BuildHeader()
    {
        var header = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new FontIcon
        {
            Glyph = "", FontSize = 22, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush((Color)Application.Current.Resources["SystemAccentColor"]),
        });
        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Tone Controls", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = "Bass, treble and tilt", FontSize = 10, Foreground = _secondary });
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_enable, "Tone controls");
        Grid.SetColumn(_enable, 2);
        header.Children.Add(_enable);
        return header;
    }

    private FrameworkElement BuildBody()
    {
        var left = new Grid { Padding = new Thickness(16), RowSpacing = 6 };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        left.Children.Add(SectionLabel("TONE CURVE"));
        var panel = new Border
        {
            MinHeight = 160,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Background = new SolidColorBrush(ToolWindowChrome.PanelColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(51, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            Child = _graph,
        };
        Grid.SetRow(panel, 1);
        left.Children.Add(panel);

        var right = new StackPanel { Spacing = 14, Padding = new Thickness(16) };
        right.Children.Add(SectionLabel("PARAMETERS"));
        right.Children.Add(Caption("Turning a control up cuts everything else instead of boosting, so the sound gets quieter and cannot clip. Double-click a slider to reset it."));

        var mode = new StackPanel { Spacing = 6 };
        mode.Children.Add(RowTitle("Mode"));
        mode.Children.Add(_mode);
        mode.Children.Add(_modeCaption);
        right.Children.Add(mode);
        right.Children.Add(Rule());

        // Every mode's knobs, of which Refresh shows the ones in use.
        var bassHeader = new Grid();
        bassHeader.Children.Add(RowTitle("Bass"));
        bassHeader.Children.Add(_bassName);
        _bassSwitchRow.Children.Add(bassHeader);
        _bassSwitchRow.Children.Add(_bassSwitch);
        var ends = new Grid();
        ends.Children.Add(new TextBlock { Text = "Step, Hz", FontSize = 10, Foreground = _secondary });
        ends.Children.Add(new TextBlock { Text = "Lift, dB", FontSize = 10, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Right });
        _bassSwitchRow.Children.Add(ends);
        _bassSwitchRow.Children.Add(Caption("Step takes about 5 dB off the bass, from around the marked frequency down. Lift raises the deepest bass, which makes everything else 12 to 14 dB quieter."));
        right.Children.Add(_bass);
        right.Children.Add(_bassSwitchRow);
        right.Children.Add(_secondRule);
        right.Children.Add(_treble);
        right.Children.Add(_thirdRule);
        right.Children.Add(_tilt);
        right.Children.Add(_tiltQuad34);
        right.Children.Add(Rule());

        var outputs = new StackPanel { Spacing = 10 };
        var title = new Grid();
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(SectionLabel("OUTPUTS"));
        Grid.SetColumn(_presets, 1);
        title.Children.Add(_presets);
        outputs.Children.Add(title);
        outputs.Children.Add(Caption("Keep outputs that share a crossover (woofer + tweeter, mains + sub) together so the drivers stay level with each other."));
        outputs.Children.Add(_chipHost);
        right.Children.Add(outputs);

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.Children.Add(left);
        var divider = new Border { Width = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
        Grid.SetColumn(divider, 1);
        columns.Children.Add(divider);
        Grid.SetColumn(right, 2);
        columns.Children.Add(right);
        return columns;
    }

    private void BuildChips()
    {
        var outputs = _vm.ActiveOutputs;
        _chips = new MaskChipGrid(MaskChipGrid.AllBits(_vm.NumOutputChannels),
            o => o < outputs.Count ? _vm.GetChannelName(outputs[o]) : $"Out {o + 1}",
            (o, on) => _vm.ToneOutputMask = on ? _vm.ToneOutputMask | (1 << o) : _vm.ToneOutputMask & ~(1 << o),
            stretch: true);
        _chipHost.Content = _chips.Root;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        string? name = e.PropertyName;
        if (name == null) return;
        if (name is nameof(MainViewModel.Platform) or nameof(MainViewModel.NumOutputChannels))
            DispatcherQueue.TryEnqueue(() => { BuildChips(); Refresh(); });
        else if (name.StartsWith("Tone") || name is nameof(MainViewModel.IsDeviceConnected) or nameof(MainViewModel.SampleRateHz))
            DispatcherQueue.TryEnqueue(Refresh);
    }

    private void DrawCurve()
    {
        float Now(Knob knob, float committed) => _live.TryGetValue(knob, out float v) ? v : committed;
        // The device designs the filters for its own sample rate.
        var response = new ToneResponse(_vm.ToneMode, Now(Knob.Bass, _vm.ToneBassDb), Now(Knob.Treble, _vm.ToneTrebleDb),
            Now(Knob.Tilt, _vm.ToneTiltDb), _vm.SampleRateHz);
        var points = response.Curve();
        // The curve only ever hangs from 0 dB. The scale stays put for ordinary
        // settings and stretches for a deep cut.
        _graph.SetCurves(new[] { new ToolCurveGraph.Series("Tone", (Color)Application.Current.Resources["SystemAccentColor"], points) },
            _vm.ToneEnabled, badge: FormattableString.Invariant($"Level {response.LevelDb:0.0} dB"),
            range: (Math.Min(-18, points.Min(p => p.Db) - 3), 3));
    }

    private void Refresh()
    {
        bool connected = _vm.IsDeviceConnected;
        var mode = _vm.ToneMode;
        _updating = true;
        _enable.IsOn = _vm.ToneEnabled;
        _enable.IsEnabled = connected;
        _updating = false;

        _mode.Selected = (int)mode;
        _modeCaption.Text = mode switch
        {
            ToneMode.Quad33 => "The broad Bass and Treble curves of the Quad 33 preamplifier.",
            ToneMode.Quad34 => "The Bass switch and Tilt control of the Quad 34 preamplifier.",
            _ => "Steep Bass and Treble shelves that leave the midrange alone, and a straight Tilt.",
        };
        _bass.Caption = mode == ToneMode.Quad33
            ? "The level at 40 Hz. Larger settings reach further up into the midrange."
            : "The low end, below about 250 Hz.";
        _treble.Caption = mode == ToneMode.Quad33
            ? "The level at 10 kHz. Larger settings reach further down into the midrange."
            : "The high end, above about 1.5 kHz.";

        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        _bass.Visibility = Show(mode != ToneMode.Quad34);
        _bassSwitchRow.Visibility = _tiltQuad34.Visibility = Show(mode == ToneMode.Quad34);
        _treble.Visibility = Show(mode != ToneMode.Quad34);
        _thirdRule.Visibility = _tilt.Visibility = Show(mode == ToneMode.Standard);

        _bass.Value = _vm.ToneBassDb;
        _treble.Value = _vm.ToneTrebleDb;
        _tilt.Value = _vm.ToneTiltDb;
        float quad34 = ToneModes.TiltRange(ToneMode.Quad34);
        _tiltQuad34.Value = Math.Clamp(_vm.ToneTiltDb, -quad34, quad34);
        _bassSwitch.Selected = ToneModes.BassPosition(_vm.ToneBassDb) ?? -1;
        _bassName.Text = ToneModes.BassName(_vm.ToneBassDb);
        _bass.IsEnabled = _treble.IsEnabled = _tilt.IsEnabled = _tiltQuad34.IsEnabled = connected;
        _mode.IsEnabled = _bassSwitch.IsEnabled = _presets.IsEnabled = _chipHost.IsEnabled = connected;

        var committed = (mode, _vm.ToneBassDb, _vm.ToneTrebleDb, _vm.ToneTiltDb);
        if (_base != committed) { _base = committed; _live.Clear(); }
        DrawCurve();
        _chips?.SetMask((uint)_vm.ToneOutputMask);
    }
}
