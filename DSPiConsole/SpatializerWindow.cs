using System.ComponentModel;
using System.Numerics;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using static System.FormattableString;

namespace DSPiConsole;

/// <summary>
/// The Stereo Spatializer (firmware 1.1.7, wire V36): Width (mid/side with a
/// bass shelf) or Crosstalk Cancellation for loudspeakers, on the output pairs
/// selected. Two columns: the stage drawing over the output pairs, and the mode,
/// its parameters, trim and the warnings. Both modes' rows stay laid out, so
/// switching modes never resizes the window. After the macOS Console's
/// SpatializerView.
/// </summary>
public sealed class SpatializerWindow : Window
{
    private const string XtcCaption = "Each speaker also sends an inverted, delayed copy of the other side that cancels its leak to the far ear, so the image reaches beyond the speakers. Sit centred: the sweet spot is narrow.";
    private const string HeadphoneCaption = "Width scales the difference between the channels; the centre stays where it is. These pairs are also crossfed for headphones.";
    private const string SpeakerCaption = "Width scales the difference between the channels; anything in the centre stays put, so the mono sum is unchanged.";

    private static readonly Color Orange = Color.FromArgb(255, 255, 159, 10);

    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private static readonly Color Accent = (Color)Application.Current.Resources["SystemAccentColor"];
    private readonly ContentControl _bodyHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ToggleSwitch _enable = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private bool _updating;
    private bool? _builtSupported;

    // Body controls, rebuilt with the body.
    private SpatialStage? _stage;
    private TextBlock? _stageLabel, _xtcCaption, _headphoneCaption, _speakerCaption;
    private DropDownButton? _startingPoints, _pairPresets;
    private Grid? _chips;
    private readonly List<ToggleButton> _chipButtons = new();
    private ModeCard? _widthCard, _xtcCard;
    private StackPanel? _widthRows, _xtcRows, _warnings;
    private ParameterRow? _width, _bassWidth, _shelf, _span, _atten, _mid, _trim;
    private FontIcon? _boostIcon;
    private TextBlock? _boostText;
    private Grid? _boostLine;

    public SpatializerWindow(MainViewModel vm)
    {
        _vm = vm;
        ToolWindowChrome.Apply(this, "Stereo Spatializer", 820, 640, fitContent: true);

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

        _enable.Toggled += (_, _) => { if (!_updating) _vm.SetSpatialEnabled(_enable.IsOn); };
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.LimiterChanged += OnLimiterChanged;
        Closed += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.LimiterChanged -= OnLimiterChanged;
            ReleaseCanvases();
        };
        BuildBody();

        // Read the section back on opening, as the macOS Console does.
        Task.Run(() => { try { _vm.FetchSpatial(); } catch { } });
    }

    // ── Layout helpers ──

    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };

    private TextBlock SectionLabel(string text) => new()
    {
        Text = text, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center,
    };

    private TextBlock Caption(string text = "", double size = 10) => new() { Text = text, FontSize = size, Foreground = _secondary, TextWrapping = TextWrapping.Wrap };

    private static Grid Row(FrameworkElement left, FrameworkElement right)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(left);
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        return g;
    }

    private static DropDownButton MenuButton(string text, MenuFlyout menu) => new()
    {
        Content = text, FontSize = 11, Padding = new Thickness(8, 2, 8, 3), Flyout = menu,
        Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
    };

    private static MenuFlyoutItem MenuItem(string text, Action act)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => act();
        return item;
    }

    private static Grid Columns(FrameworkElement left, FrameworkElement right)
    {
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

    /// <summary>Shows one of several same-slot views while keeping all of them
    /// laid out, so switching neither rebuilds the controls nor changes the
    /// window's height.</summary>
    private static void ShowOne(UIElement view, bool shown)
    {
        view.Opacity = shown ? 1 : 0;
        view.IsHitTestVisible = shown;
        AutomationProperties.SetAccessibilityView(view, shown ? AccessibilityView.Content : AccessibilityView.Raw);
    }

    // ── State the Mac derives from the view model ──

    private SpatialConfig Spatial => _vm.Spatial;
    private bool IsXtc => Spatial.IsXtc;
    private int PairCount => _vm.NumOutputSlots;
    private byte AllPairsMask => _vm.SpatialAllPairsMask;

    /// <summary>Selected pairs that crossfeed also processes: headphone feeds.</summary>
    private byte HeadphonePairs => _vm.CrossfeedEnabled ? (byte)(_vm.CrossfeedOutputPairMask & Spatial.PairMask & AllPairsMask) : (byte)0;

    /// <summary>Draw headphones when every selected pair is a headphone pair.</summary>
    private bool OnHeadphones
    {
        get
        {
            int sel = Spatial.PairMask & AllPairsMask;
            return sel != 0 && HeadphonePairs == sel;
        }
    }

    private string OutputName(int output)
    {
        var outputs = _vm.ActiveOutputs;
        return output < outputs.Count ? _vm.GetChannelName(outputs[output]) : $"Out {output + 1}";
    }

    private string PairList(int mask) =>
        string.Join(", ", Enumerable.Range(0, PairCount).Where(p => (mask & (1 << p)) != 0).Select(p => (p + 1).ToString()));

    // ── Header ──

    private FrameworkElement BuildHeader()
    {
        var header = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new FontIcon { Glyph = "", FontSize = 22, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Accent) });
        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Stereo Spatializer", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = "Widen the stereo image, or cancel speaker crosstalk", FontSize = 10, Foreground = _secondary, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        Grid.SetColumn(_enable, 2);
        header.Children.Add(_enable);
        return header;
    }

    // ── Body ──

    private void ReleaseCanvases()
    {
        _stage?.Release();
        _widthCard?.Release();
        _xtcCard?.Release();
    }

    private void BuildBody()
    {
        ReleaseCanvases();
        _stage = null;
        _stageLabel = _xtcCaption = _headphoneCaption = _speakerCaption = _boostText = null;
        _startingPoints = _pairPresets = null;
        _chips = null;
        _chipButtons.Clear();
        _widthCard = _xtcCard = null;
        _widthRows = _xtcRows = _warnings = null;
        _width = _bassWidth = _shelf = _span = _atten = _mid = _trim = null;
        _boostIcon = null;
        _boostLine = null;

        bool supported = _vm.SpatialSupported;
        _builtSupported = supported;
        if (!supported)
        {
            var note = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24), Height = 240 };
            note.Children.Add(new FontIcon { Glyph = "", FontSize = 28, Foreground = _secondary, Margin = new Thickness(0, 60, 0, 0) });
            note.Children.Add(new TextBlock { Text = "Requires firmware with wire format V36 or newer.", FontSize = 12, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Center });
            note.Children.Add(new TextBlock { Text = "Update the DSPi firmware to use the Stereo Spatializer.", FontSize = 10, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Center });
            _bodyHost.Content = note;
            Refresh();
            return;
        }

        var left = new StackPanel { Spacing = 14, Padding = new Thickness(16) };
        left.Children.Add(BuildStage());
        left.Children.Add(Rule());
        left.Children.Add(BuildPairs());

        var right = new StackPanel { Spacing = 14, Padding = new Thickness(16) };
        right.Children.Add(BuildMode());
        right.Children.Add(Rule());
        right.Children.Add(BuildControls());
        _warnings = new StackPanel { Spacing = 6 };
        right.Children.Add(_warnings);

        _bodyHost.Content = new ScrollViewer { Content = Columns(left, right), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Refresh();
    }

    // ── Stage ──

    private FrameworkElement BuildStage()
    {
        var section = new StackPanel { Spacing = 8 };
        var startMenu = new MenuFlyout();
        void Group(string title, IReadOnlyList<SpatialStartingPoint> points, bool separator)
        {
            if (separator) startMenu.Items.Add(new MenuFlyoutSeparator());
            startMenu.Items.Add(new MenuFlyoutItem { Text = title, IsEnabled = false, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var p in points)
                startMenu.Items.Add(MenuItem($"{p.Name} - {p.Detail}", () => _vm.ApplySpatialConfig(p.ApplyTo(_vm.Spatial))));
        }
        Group("Width", SpatialStartingPoint.WidthPoints, separator: false);
        Group("Crosstalk cancellation (speakers)", SpatialStartingPoint.XtcPoints, separator: true);
        _startingPoints = MenuButton("Starting Points", startMenu);
        _stageLabel = SectionLabel("STEREO IMAGE");
        section.Children.Add(Row(_stageLabel, _startingPoints));

        _stage = new SpatialStage { Height = SpatialStage.StageHeight };
        section.Children.Add(_stage);

        _xtcCaption = Caption(XtcCaption);
        _headphoneCaption = Caption(HeadphoneCaption);
        _speakerCaption = Caption(SpeakerCaption);
        var captions = new Grid();
        captions.Children.Add(_xtcCaption);
        captions.Children.Add(_headphoneCaption);
        captions.Children.Add(_speakerCaption);
        section.Children.Add(captions);
        return section;
    }

    // ── Mode ──

    private FrameworkElement BuildMode()
    {
        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(SectionLabel("MODE"));
        var cards = new Grid { ColumnSpacing = 10 };
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _widthCard = new ModeCard("Width", xtc: false, _secondary);
        _xtcCard = new ModeCard("Crosstalk Cancellation", xtc: true, _secondary) { Detail = "Speakers only" };
        _widthCard.Button.Click += (_, _) => { if (IsXtc) _vm.SetSpatialMode(SpatialLimits.ModeWidth); };
        _xtcCard.Button.Click += (_, _) => { if (!IsXtc) _vm.SetSpatialMode(SpatialLimits.ModeXtc); };
        cards.Children.Add(_widthCard.Button);
        Grid.SetColumn(_xtcCard.Button, 1);
        cards.Children.Add(_xtcCard.Button);
        section.Children.Add(cards);
        return section;
    }

    // ── Controls ──

    private ParameterRow Param(string title, string unit, float min, float max, float step, int decimals, string help,
                               Action<float> set, (string, string)? ends = null)
    {
        // The view model has no device-only send for these, so a drag goes
        // through the setter: it keeps every write on the one ordered chain,
        // and the stage follows the model.
        var row = new ParameterRow(title, unit, min, max,
            set: v => set(Math.Clamp(v, min, max)),
            live: v => set(Math.Clamp(v, min, max)))
        {
            ScrollStep = step,
            MaxDecimals = decimals,
            Caption = help,
        };
        if (ends != null) row.Ends = ends;
        return row;
    }

    /// <summary>Both modes' rows stay laid out; trim and the boost line apply
    /// to either.</summary>
    private FrameworkElement BuildControls()
    {
        var section = new StackPanel { Spacing = 14 };

        _widthRows = new StackPanel { Spacing = 14 };
        _widthRows.Children.Add(SectionLabel("WIDTH"));
        _width = Param("Width", "%", SpatialLimits.WidthMin, SpatialLimits.WidthMax, 1, 0,
            "Side gain above the shelf corner. 100 % leaves the image as it is; 0 % is mono.",
            _vm.SetSpatialWidth, ("Mono", "Double"));
        _bassWidth = Param("Bass Width", "%", SpatialLimits.WidthMin, SpatialLimits.WidthMax, 1, 0,
            "Side gain below the shelf corner. Gerzon's shuffler widens the bass most, where the ears hear width least.",
            _vm.SetSpatialBassWidth);
        _shelf = Param("Shelf Corner", "Hz", SpatialLimits.ShelfMin, SpatialLimits.ShelfMax, 10, 0,
            "Where the side gain changes from Bass Width to Width. Gerzon's shuffler corner is near 700 Hz.",
            _vm.SetSpatialShelf);
        _widthRows.Children.Add(_width);
        _widthRows.Children.Add(Rule());
        _widthRows.Children.Add(_bassWidth);
        _widthRows.Children.Add(Rule());
        _widthRows.Children.Add(_shelf);

        _xtcRows = new StackPanel { Spacing = 14 };
        _xtcRows.Children.Add(SectionLabel("CROSSTALK CANCELLATION"));
        _span = Param("Speaker Angle", "°", SpatialLimits.SpanMin, SpatialLimits.SpanMax, 0.5f, 1,
            "Each speaker's angle from straight ahead, seen from your seat. It sets the cancellation delay, so measure it: ±10° suits a desktop pair, a standard stereo triangle is ±30°.",
            _vm.SetSpatialSpan, ("Close", "Wide"));
        _atten = Param("Attenuation", "dB", SpatialLimits.AttenMin, SpatialLimits.AttenMax, 0.5f, 1,
            "How much quieter each cancelling pass is. Less attenuation cancels deeper and widens more, but costs headroom (up to +12 dB at 2.5 dB).",
            _vm.SetSpatialAtten);
        _mid = Param("Mid Amount", "%", SpatialLimits.MidMin, SpatialLimits.MidMax, 1, 0,
            "100 % is the full canceller: each ear gets exactly its own channel. Lower values leave the centre untouched and cancel only the side signal, trading cancellation for less colouration of voices.",
            _vm.SetSpatialMid);
        _xtcRows.Children.Add(_span);
        _xtcRows.Children.Add(Rule());
        _xtcRows.Children.Add(_atten);
        _xtcRows.Children.Add(Rule());
        _xtcRows.Children.Add(_mid);

        var modes = new Grid();
        modes.Children.Add(_widthRows);
        modes.Children.Add(_xtcRows);
        section.Children.Add(modes);
        section.Children.Add(Rule());

        _trim = Param("Trim", "dB", SpatialLimits.TrimMin, SpatialLimits.TrimMax, 0.5f, 1,
            "Output level of the stage, in both modes. Lower it to keep headroom for the boost below.",
            _vm.SetSpatialTrim);
        section.Children.Add(_trim);

        _boostIcon = new FontIcon { FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        _boostText = new TextBlock { FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        _boostLine = new Grid { ColumnSpacing = 6, Background = new SolidColorBrush(Colors.Transparent) };
        _boostLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _boostLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _boostLine.Children.Add(_boostIcon);
        Grid.SetColumn(_boostText, 1);
        _boostLine.Children.Add(_boostText);
        section.Children.Add(_boostLine);
        return section;
    }

    // ── Output pairs ──

    private FrameworkElement BuildPairs()
    {
        var section = new StackPanel { Spacing = 10 };
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem("All pairs", () => _vm.SetSpatialPairMask(_vm.SpatialAllPairsMask)));
        menu.Items.Add(MenuItem("Pair 1 only", () => _vm.SetSpatialPairMask(0x01)));
        menu.Items.Add(MenuItem("None", () => _vm.SetSpatialPairMask(0x00)));
        _pairPresets = MenuButton("Presets", menu);
        section.Children.Add(Row(SectionLabel("OUTPUT PAIRS"), _pairPresets));
        _chips = new Grid { ColumnSpacing = 6 };
        section.Children.Add(_chips);
        BuildChips();
        section.Children.Add(Caption("Runs on the stereo pairs selected, after the matrix and before crossfeed.", 9));
        return section;
    }

    private void BuildChips()
    {
        if (_chips == null) return;
        _chips.Children.Clear();
        _chips.ColumnDefinitions.Clear();
        _chipButtons.Clear();
        for (int p = 0; p < PairCount; p++)
        {
            _chips.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int pair = p;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new TextBlock { Text = (p + 1).ToString(), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new FontIcon { FontSize = 9, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center });
            var chip = new ToggleButton
            {
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                MinHeight = 26, Padding = new Thickness(0),
            };
            chip.Click += (_, _) => _vm.SetSpatialPair(pair, chip.IsChecked == true);
            Grid.SetColumn(chip, p);
            _chips.Children.Add(chip);
            _chipButtons.Add(chip);
        }
    }

    // ── Warnings ──

    private void BuildWarnings()
    {
        if (_warnings == null) return;
        _warnings.Children.Clear();
        int sel = Spatial.PairMask & AllPairsMask;
        int phones = HeadphonePairs;
        if (Spatial.Enabled && sel == 0)
            _warnings.Children.Add(Warning("No output pair is selected, so nothing is processed."));
        if (IsXtc && phones != 0)
            _warnings.Children.Add(Warning($"Crossfeed also runs on pair {PairList(phones)}. Crosstalk cancellation is for loudspeakers and crossfeed for headphones; on headphones use Width."));
        else if (phones != 0 && Spatial.Enabled)
            _warnings.Children.Add(Warning($"Crossfeed also runs on pair {PairList(phones)}. They work together, but crossfeed narrows what Width widens.", caution: false));
        if (IsXtc && UnlinkedLimiterPairs() is var unlinked && unlinked != 0)
            _warnings.Children.Add(Warning($"The output limiter on pair {PairList(unlinked)} is not linked. Unlinked limiting breaks the cancellation; put both outputs in one link group."));
        _warnings.Visibility = _warnings.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Selected pairs whose outputs have a limiter on, in different
    /// (or no) link groups.</summary>
    private int UnlinkedLimiterPairs()
    {
        var outs = _vm.LimiterOutputs;
        int m = 0;
        for (int p = 0; p < PairCount; p++)
        {
            if ((Spatial.PairMask & (1 << p)) == 0) continue;
            int a = 2 * p, b = 2 * p + 1;
            if (b >= outs.Count) continue;
            var la = outs[a];
            var lb = outs[b];
            if ((la.Enabled || lb.Enabled) && (la.LinkGroup == 0 || la.LinkGroup != lb.LinkGroup))
                m |= 1 << p;
        }
        return m;
    }

    private FrameworkElement Warning(string text, bool caution = true)
    {
        var g = new Grid { ColumnSpacing = 5 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new FontIcon
        {
            Glyph = caution ? "" : "", FontSize = 9, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0),
            Foreground = caution ? new SolidColorBrush(Orange) : _secondary,
        });
        var t = new TextBlock { Text = text, FontSize = 9, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        return g;
    }

    // ── Sync with the view model ──

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        string? name = e.PropertyName;
        if (name == null) return;
        if (name == nameof(MainViewModel.Platform))
            DispatcherQueue.TryEnqueue(() => { BuildChips(); Refresh(); });
        else if (name.StartsWith("Spatial") || name.StartsWith("Crossfeed") || name == nameof(MainViewModel.IsDeviceConnected))
            DispatcherQueue.TryEnqueue(Refresh);
    }

    private void OnLimiterChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    private void Refresh()
    {
        // Support is read from the device's command table, which raises no
        // change of its own: re-check it on every refresh.
        if (_builtSupported != _vm.SpatialSupported)
        {
            BuildBody();
            return;
        }

        bool connected = _vm.IsDeviceConnected, supported = _vm.SpatialSupported;
        var c = Spatial;
        _updating = true;
        _enable.IsOn = c.Enabled;
        _enable.IsEnabled = connected && supported;
        _updating = false;
        if (!supported) return;

        bool xtc = c.IsXtc, phones = OnHeadphones;

        // Stage.
        _stage?.Show(c, c.Enabled, phones);
        if (_stageLabel != null) _stageLabel.Text = xtc ? "SPEAKERS AND LISTENER" : (phones ? "HEADPHONE IMAGE" : "STEREO IMAGE");
        if (_xtcCaption != null) ShowOne(_xtcCaption, xtc);
        if (_headphoneCaption != null) ShowOne(_headphoneCaption, !xtc && phones);
        if (_speakerCaption != null) ShowOne(_speakerCaption, !xtc && !phones);
        if (_startingPoints != null) _startingPoints.IsEnabled = connected;

        // Mode.
        if (_widthCard != null)
        {
            _widthCard.Detail = phones ? "Headphones or speakers" : "Speakers or headphones";
            _widthCard.Set(!xtc, connected);
        }
        _xtcCard?.Set(xtc, connected);

        // Parameters.
        if (_widthRows != null) ShowOne(_widthRows, !xtc);
        if (_xtcRows != null) ShowOne(_xtcRows, xtc);
        void Show(ParameterRow? row, float value, bool shown)
        {
            if (row == null) return;
            row.Value = value;
            row.IsEnabled = connected && shown;
        }
        Show(_width, c.WidthPct, !xtc);
        Show(_bassWidth, c.BassWidthPct, !xtc);
        Show(_shelf, c.ShelfHz, !xtc);
        Show(_span, c.SpanDeg, xtc);
        Show(_atten, c.AttenDb, xtc);
        Show(_mid, c.MidPct, xtc);
        Show(_trim, c.TrimDb, true);

        if (_boostText != null && _boostIcon != null && _boostLine != null)
        {
            float b = c.WorstBoostDb;
            _boostIcon.Glyph = b > 3 ? "" : "";
            _boostIcon.Foreground = b > 3 ? new SolidColorBrush(Orange) : _secondary;
            _boostText.Text = b > 0.05f ? Invariant($"Can boost by up to {b:+0.0;-0.0;0.0} dB") : "No boost above the input level";
            ToolTipService.SetToolTip(_boostLine, xtc
                ? "The canceller is a resonant loop: some frequencies come out louder than they went in. Lower the trim or use the output limiter on these outputs."
                : "Content that differs between the channels (anti-phase in the extreme) is raised by the larger width. Lower the trim or use the output limiter.");
        }

        // Output pairs.
        if (_pairPresets != null) _pairPresets.IsEnabled = connected;
        for (int p = 0; p < _chipButtons.Count; p++)
        {
            var chip = _chipButtons[p];
            bool crossfed = _vm.CrossfeedEnabled && (_vm.CrossfeedOutputPairMask & (1 << p)) != 0;
            chip.IsChecked = (c.PairMask & (1 << p)) != 0;
            chip.IsEnabled = connected;
            if (chip.Content is StackPanel { Children.Count: 2 } content && content.Children[1] is FontIcon icon)
                icon.Glyph = crossfed ? "" : "";
            ToolTipService.SetToolTip(chip, $"{OutputName(2 * p)} / {OutputName(2 * p + 1)}{(crossfed ? " (crossfed: headphones)" : "")}");
        }

        BuildWarnings();
    }

    // ── Mode cards ──

    /// <summary>A mode button: its drawing, title and a line of detail, filled
    /// with the accent while selected.</summary>
    private sealed class ModeCard
    {
        public readonly Button Button;
        private readonly CanvasControl _icon = new() { Width = 34, Height = 28, IsHitTestVisible = false };
        private readonly TextBlock _title, _detail;
        private readonly Brush _secondary;
        private readonly bool _xtc;
        private Color _ink = Accent;
        private bool? _on;

        public ModeCard(string title, bool xtc, Brush secondary)
        {
            _xtc = xtc;
            _secondary = secondary;
            _title = new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            _detail = new TextBlock { FontSize = 9, TextTrimming = TextTrimming.CharacterEllipsis };
            var titles = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(_title);
            titles.Children.Add(_detail);
            var content = new Grid { ColumnSpacing = 10 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(_icon);
            Grid.SetColumn(titles, 1);
            content.Children.Add(titles);
            Button = new Button
            {
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 46, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(8),
            };
            _icon.Draw += (s, e) =>
            {
                if (_xtc) ModeIcons.DrawXtc(e.DrawingSession, (float)s.Size.Width, (float)s.Size.Height, _ink);
                else ModeIcons.DrawWidth(e.DrawingSession, (float)s.Size.Width, (float)s.Size.Height, _ink);
            };
        }

        public string Detail { set => _detail.Text = value; }

        public void Set(bool on, bool enabled)
        {
            Button.IsEnabled = enabled;
            if (_on == on) return;
            _on = on;
            Button.Background = on ? new SolidColorBrush(Accent) : new SolidColorBrush(Color.FromArgb(26, 128, 128, 128));
            Button.BorderBrush = new SolidColorBrush(on ? Colors.Transparent : Color.FromArgb(20, 255, 255, 255));
            _title.Foreground = on ? new SolidColorBrush(Colors.White) : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            _detail.Foreground = on ? new SolidColorBrush(Color.FromArgb(217, 255, 255, 255)) : _secondary;
            _ink = on ? Colors.White : Accent;
            _icon.Invalidate();
        }

        public void Release() => _icon.RemoveFromVisualTree();
    }

    private static class ModeIcons
    {
        /// <summary>Two speakers with arrows pushing outward.</summary>
        public static void DrawWidth(CanvasDrawingSession ds, float w, float h, Color ink)
        {
            foreach (float x in new[] { w * 0.30f, w * 0.70f })
                ds.FillRoundedRectangle(x - 4, h * 0.30f, 8, 11, 1.5f, 1.5f, ink);
            using var style = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
            using var pb = new CanvasPathBuilder(ds);
            void Line(params Vector2[] pts)
            {
                pb.BeginFigure(pts[0]);
                for (int i = 1; i < pts.Length; i++) pb.AddLine(pts[i]);
                pb.EndFigure(CanvasFigureLoop.Open);
            }
            Line(new(w * 0.16f, h * 0.75f), new(w * 0.02f, h * 0.75f));
            Line(new(w * 0.08f, h * 0.62f), new(w * 0.02f, h * 0.75f), new(w * 0.08f, h * 0.88f));
            Line(new(w * 0.84f, h * 0.75f), new(w * 0.98f, h * 0.75f));
            Line(new(w * 0.92f, h * 0.62f), new(w * 0.98f, h * 0.75f), new(w * 0.92f, h * 0.88f));
            using var arrows = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(arrows, ink, 1.5f, style);
        }

        /// <summary>Two speakers, a head, and a crossed-out crosstalk path.</summary>
        public static void DrawXtc(CanvasDrawingSession ds, float w, float h, Color ink)
        {
            var l = new Vector2(w * 0.25f, h * 0.22f);
            var r = new Vector2(w * 0.75f, h * 0.22f);
            foreach (var p in new[] { l, r })
                ds.FillRoundedRectangle(p.X - 4, p.Y - 5, 8, 10, 1.5f, 1.5f, ink);
            ds.DrawEllipse(new Vector2(w * 0.5f, h * 0.68f + 5), 5, 5, ink, 1.3f);
            var from = new Vector2(l.X, l.Y + 6);
            var to = new Vector2(w * 0.5f + 5, h * 0.72f);
            using (var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 2f, 2f } })
                ds.DrawLine(from, to, ink, 1, dash);
            var m = (from + to) / 2;
            ds.DrawLine(m.X - 3, m.Y - 3, m.X + 3, m.Y + 3, ink, 1.5f);
            ds.DrawLine(m.X + 3, m.Y - 3, m.X - 3, m.Y + 3, ink, 1.5f);
        }
    }

    // ── Stage ──

    /// <summary>
    /// A top-down picture of what the stage does. Width: the listener between
    /// two speakers at ±30° (or wearing headphones); the image is a glowing band
    /// whose spread follows Width, with Bass Width as a warm inner band, and
    /// ticks marking the unprocessed ±30°. Crosstalk cancellation: the speakers
    /// at the set angle, direct paths to the near ears, crosstalk to the far
    /// ears struck out, and ghost speakers where the widened image now appears.
    /// Both modes stay drawn and crossfade, so switching modes never rebuilds
    /// the pane.
    /// </summary>
    private sealed class SpatialStage : Grid
    {
        public const double StageHeight = 280;

        private static readonly Color ImageInk = Color.FromArgb(255, 82, 158, 255);
        private static readonly Color BassInk = Color.FromArgb(255, 255, 163, 66);
        private static readonly Color CancelInk = Color.FromArgb(255, 247, 92, 107);
        private static readonly Color VirtualInk = Color.FromArgb(255, 168, 128, 255);

        private static readonly TimeSpan Crossfade = TimeSpan.FromSeconds(0.25);

        private readonly Color _primary = BrushColor("TextFillColorPrimaryBrush", Colors.White);
        private readonly Color _secondaryInk = BrushColor("TextFillColorSecondaryBrush", Color.FromArgb(200, 255, 255, 255));
        private readonly Color _chipBack = BrushColor("ApplicationPageBackgroundThemeBrush", Color.FromArgb(255, 32, 32, 32));

        private readonly CanvasControl _grid = new() { IsHitTestVisible = false };
        private readonly CanvasControl _width = new() { IsHitTestVisible = false };
        private readonly CanvasControl _xtc = new() { IsHitTestVisible = false, Opacity = 0 };
        private readonly Grid _art = new() { IsHitTestVisible = false };
        private readonly Grid _widthLegend, _xtcLegend;
        private readonly Border _bypassed;
        private readonly TextBlock _lWidth = new(), _lBass = new(), _lShelf = new(), _lSpan = new(), _lCancel = new(), _lMid = new();

        private SpatialConfig _c = SpatialConfig.Defaults;
        private bool _enabled = true, _headphones, _isXtc, _shown;

        public SpatialStage()
        {
            CornerRadius = new CornerRadius(12);
            Background = new SolidColorBrush(ToolWindowChrome.PanelColor);
            BorderBrush = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
            BorderThickness = new Thickness(1);

            _art.Children.Add(_grid);
            _art.Children.Add(_width);
            _art.Children.Add(_xtc);
            Children.Add(_art);

            _widthLegend = LegendRow(new[] { Chip(ImageInk, _lWidth), Chip(BassInk, _lBass) }, Chip(null, _lShelf));
            _xtcLegend = LegendRow(new[] { Chip(ImageInk, _lSpan), Chip(CancelInk, _lCancel) }, Chip(VirtualInk, _lMid));
            _xtcLegend.Opacity = 0;
            Children.Add(_widthLegend);
            Children.Add(_xtcLegend);
            _bypassed = Chip(null, new TextBlock { Text = "Bypassed" });
            _bypassed.HorizontalAlignment = HorizontalAlignment.Right;
            _bypassed.VerticalAlignment = VerticalAlignment.Bottom;
            _bypassed.Margin = new Thickness(10);
            _bypassed.Visibility = Visibility.Collapsed;
            Children.Add(_bypassed);

            _grid.Draw += (s, e) => DrawGrid(e.DrawingSession, new Geo(s.Size));
            _width.Draw += (s, e) => Paint(s, e, DrawWidth);
            _xtc.Draw += (s, e) => Paint(s, e, DrawXtc);
            UpdateLegend();
        }

        private static Color BrushColor(string key, Color fallback) =>
            Application.Current.Resources.TryGetValue(key, out var v) && v is SolidColorBrush b ? b.Color : fallback;

        public void Release()
        {
            _grid.RemoveFromVisualTree();
            _width.RemoveFromVisualTree();
            _xtc.RemoveFromVisualTree();
        }

        public void Show(SpatialConfig c, bool enabled, bool headphones)
        {
            bool first = !_shown;
            _shown = true;
            bool modeChanged = c.IsXtc != _isXtc;
            bool enabledChanged = enabled != _enabled;
            bool redraw = first || enabledChanged || headphones != _headphones
                || c.WidthPct != _c.WidthPct || c.BassWidthPct != _c.BassWidthPct || c.ShelfHz != _c.ShelfHz
                || c.SpanDeg != _c.SpanDeg || c.AttenDb != _c.AttenDb || c.MidPct != _c.MidPct;
            _c = c;
            _isXtc = c.IsXtc;
            _enabled = enabled;
            _headphones = headphones;

            if (modeChanged || first)
            {
                if (first)
                {
                    _width.Opacity = _widthLegend.Opacity = _isXtc ? 0 : 1;
                    _xtc.Opacity = _xtcLegend.Opacity = _isXtc ? 1 : 0;
                }
                else
                {
                    foreach (var v in new UIElement[] { _width, _widthLegend }) TubeIcon.Fade(v, _isXtc ? 0 : 1, Crossfade);
                    foreach (var v in new UIElement[] { _xtc, _xtcLegend }) TubeIcon.Fade(v, _isXtc ? 1 : 0, Crossfade);
                }
            }
            if (enabledChanged || first)
            {
                if (first) _art.Opacity = enabled ? 1 : 0.45;
                else TubeIcon.Fade(_art, enabled ? 1 : 0.45, Crossfade);
                _bypassed.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            }
            if (redraw)
            {
                UpdateLegend();
                _width.Invalidate();
                _xtc.Invalidate();
            }
        }

        // Legend

        private void UpdateLegend()
        {
            _lWidth.Text = Invariant($"Width {_c.WidthPct:0}%");
            _lBass.Text = Invariant($"Bass {_c.BassWidthPct:0}%");
            _lShelf.Text = Invariant($"Shelf {_c.ShelfHz:0} Hz");
            _lSpan.Text = Invariant($"Speakers ±{_c.SpanDeg:0.0}°");
            _lCancel.Text = Invariant($"Cancel {_c.AttenDb:0.0} dB");
            _lMid.Text = Invariant($"Mid {_c.MidPct:0}%");
        }

        private static Grid LegendRow(Border[] left, Border right)
        {
            var row = new Grid { Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var c in left) chips.Children.Add(c);
            row.Children.Add(chips);
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
            return row;
        }

        private Border Chip(Color? dot, TextBlock text)
        {
            text.FontSize = 9.5;
            text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            text.Foreground = new SolidColorBrush(Fade(_primary, 0.85));
            text.VerticalAlignment = VerticalAlignment.Center;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (dot is { } d) panel.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(d), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(text);
            return new Border
            {
                Child = panel,
                Padding = new Thickness(7, 3, 7, 3),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Fade(_chipBack, 0.85)),
                BorderBrush = new SolidColorBrush(Fade(_primary, 0.08)),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
            };
        }

        // Drawing

        private static Color Fade(Color c, double a) => Color.FromArgb((byte)Math.Clamp(Math.Round(c.A * a), 0, 255), c.R, c.G, c.B);

        /// <summary>Cancellation depth, 0 (none) to 1 (deepest the firmware allows).</summary>
        private float Reach => Math.Min(MathF.Pow(10, -_c.AttenDb / 20), 0.75f) / 0.75f;

        /// <summary>Draws a mode, desaturated while the stage is bypassed.</summary>
        private void Paint(CanvasControl s, CanvasDrawEventArgs e, Action<CanvasDrawingSession, Geo> draw)
        {
            var g = new Geo(s.Size);
            if (g.Size.X < 20 || g.Size.Y < 20) return;
            if (_enabled)
            {
                draw(e.DrawingSession, g);
                return;
            }
            using var list = new CanvasCommandList(s);
            using (var ds = list.CreateDrawingSession()) draw(ds, g);
            using var grey = new SaturationEffect { Source = list, Saturation = 0.1f };
            e.DrawingSession.DrawImage(grey);
        }

        /// <summary>Polar layout shared by both modes: the listener near the
        /// bottom, angles measured from straight ahead, positive to the right.</summary>
        private readonly struct Geo
        {
            public readonly Vector2 Size;
            public Geo(Size size) => Size = new Vector2((float)size.Width, (float)size.Height);
            public Vector2 Head => new(Size.X / 2, Size.Y * 0.80f);
            public float Radius => Math.Min(Size.X * 0.42f, Size.Y * 0.64f);
            public Vector2 LeftEar => new(Head.X - 14, Head.Y + 1);
            public Vector2 RightEar => new(Head.X + 14, Head.Y + 1);

            public Vector2 Point(double deg, float r)
            {
                double a = deg * Math.PI / 180;
                return new Vector2(Head.X + r * (float)Math.Sin(a), Head.Y - r * (float)Math.Cos(a));
            }
        }

        private static float Rad(double deg) => (float)(deg * Math.PI / 180);

        /// <summary>An arc about the head from -half to +half degrees.</summary>
        private static CanvasGeometry Arc(ICanvasResourceCreator rc, Geo g, double half, float r) =>
            ArcBetween(rc, g, -half, half, r);

        private static CanvasGeometry ArcBetween(ICanvasResourceCreator rc, Geo g, double fromDeg, double toDeg, float r)
        {
            using var pb = new CanvasPathBuilder(rc);
            pb.BeginFigure(g.Point(fromDeg, r));
            pb.AddArc(g.Head, r, r, Rad(fromDeg - 90), Rad(toDeg - fromDeg));
            pb.EndFigure(CanvasFigureLoop.Open);
            return CanvasGeometry.CreatePath(pb);
        }

        private static CanvasGeometry Wedge(ICanvasResourceCreator rc, Geo g, double half, float r0, float r1)
        {
            using var pb = new CanvasPathBuilder(rc);
            pb.BeginFigure(g.Point(-half, r1));
            pb.AddArc(g.Head, r1, r1, Rad(-90 - half), Rad(2 * half));
            pb.AddLine(g.Point(half, r0));
            pb.AddArc(g.Head, r0, r0, Rad(-90 + half), Rad(-2 * half));
            pb.EndFigure(CanvasFigureLoop.Closed);
            return CanvasGeometry.CreatePath(pb);
        }

        private static CanvasStrokeStyle Round(float width = 1, float[]? dash = null)
        {
            var s = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
            // Win2D dashes are in multiples of the stroke width.
            if (dash != null)
            {
                s.CustomDashStyle = dash.Select(d => d / width).ToArray();
                s.DashCap = CanvasCapStyle.Flat;
            }
            return s;
        }

        private static CanvasStrokeStyle Dashed(float width, params float[] dash) => new()
        {
            CustomDashStyle = dash.Select(d => d / width).ToArray(),
        };

        private static CanvasTextFormat Font(float size, bool bold) => new()
        {
            FontSize = size,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Medium,
            FontFamily = "Segoe UI",
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

        /// <summary>Draws into a layer and lays a blurred shadow of it underneath.</summary>
        private static void Shadowed(CanvasDrawingSession ds, Color shadow, float blur, Vector2 offset, Action<CanvasDrawingSession> draw)
        {
            using var list = new CanvasCommandList(ds);
            using (var l = list.CreateDrawingSession()) draw(l);
            using var fx = new ShadowEffect { Source = list, BlurAmount = blur, ShadowColor = shadow };
            ds.DrawImage(fx, offset);
            ds.DrawImage(list);
        }

        /// <summary>Range rings and angle spokes, like a polar plot seen from above.</summary>
        private void DrawGrid(CanvasDrawingSession ds, Geo g)
        {
            if (g.Size.X < 20 || g.Size.Y < 20) return;
            float R = g.Radius;
            foreach (float f in new[] { 0.34f, 0.67f, 1.0f })
            {
                using var ring = Arc(ds, g, 90, R * f);
                ds.DrawGeometry(ring, Fade(_primary, f == 1 ? 0.10 : 0.06), 1);
            }
            var spoke = Fade(_primary, 0.045);
            for (double d = -90; d <= 90; d += 15)
                ds.DrawLine(g.Point(d, R * 0.16f), g.Point(d, R), spoke, 1);
            using var font = Font(8, bold: false);
            foreach (double d in new[] { -90.0, -60.0, 60.0, 90.0 })
            {
                var p = g.Point(d, R + 10);
                ds.DrawText($"{(int)Math.Abs(d)}°", p.X, p.Y, Fade(_secondaryInk, 0.7), font);
            }
        }

        /// <summary>A cabinet seen from above, its baffle and waves facing the listener.</summary>
        private static void Speaker(CanvasDrawingSession ds, Geo g, double deg, float r, Color tint, bool ghost = false, int waves = 3)
        {
            var saved = ds.Transform;
            var p = g.Point(deg, r);
            // Local +y now points at the listener.
            ds.Transform = Matrix3x2.CreateRotation(Rad(deg)) * Matrix3x2.CreateTranslation(p) * saved;
            if (ghost)
            {
                ds.FillRoundedRectangle(-11, -13, 22, 26, 5, 5, Fade(tint, 0.10));
                using var dash = Dashed(1.2f, 3, 2.5f);
                ds.DrawRoundedRectangle(-11, -13, 22, 26, 5, 5, Fade(tint, 0.85), 1.2f, dash);
            }
            else
            {
                Shadowed(ds, Color.FromArgb(89, 0, 0, 0), 4, new Vector2(0, 2), l =>
                {
                    using var body = new CanvasLinearGradientBrush(l, Color.FromArgb(255, 117, 117, 117), Color.FromArgb(255, 51, 51, 51))
                    {
                        StartPoint = new Vector2(-11, -13), EndPoint = new Vector2(11, 13),
                    };
                    l.FillRoundedRectangle(-11, -13, 22, 26, 5, 5, body);
                });
                ds.DrawRoundedRectangle(-11, -13, 22, 26, 5, 5, Color.FromArgb(46, 255, 255, 255), 0.8f);
                ds.FillRoundedRectangle(-11, 8.5f, 22, 4.5f, 2.2f, 2.2f, tint);
            }
            using var round = Round();
            for (int i = 0; i < waves; i++)
            {
                float wr = 9 + i * 6.5f;
                using var pb = new CanvasPathBuilder(ds);
                var c = new Vector2(0, 13);
                pb.BeginFigure(c + new Vector2(wr * MathF.Cos(Rad(58)), wr * MathF.Sin(Rad(58))));
                pb.AddArc(c, wr, wr, Rad(58), Rad(64));
                pb.EndFigure(CanvasFigureLoop.Open);
                using var wave = CanvasGeometry.CreatePath(pb);
                ds.DrawGeometry(wave, Fade(tint, (ghost ? 0.4 : 0.7) - 0.18 * i), 1.4f, round);
            }
            ds.Transform = saved;
        }

        /// <summary>The listener from above: a soft halo, ears, and a nose pointing ahead.</summary>
        private void Listener(CanvasDrawingSession ds, Geo g, Color tint, bool headphones)
        {
            var h = g.Head;
            using (var halo = new CanvasRadialGradientBrush(ds, new[]
                   {
                       new CanvasGradientStop { Position = 0, Color = Fade(tint, 0.22) },
                       new CanvasGradientStop { Position = 1, Color = Fade(tint, 0) },
                   }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { Center = h, RadiusX = 46, RadiusY = 46 })
                ds.FillEllipse(h, 46, 46, halo);

            CanvasLinearGradientBrush Skin(ICanvasResourceCreator rc) =>
                new(rc, Fade(_primary, 0.80), Fade(_primary, 0.55)) { StartPoint = new Vector2(h.X, h.Y - 16), EndPoint = new Vector2(h.X, h.Y + 16) };
            using (var skin = Skin(ds))
                foreach (var e in new[] { g.LeftEar, g.RightEar }) ds.FillEllipse(e, 3.5f, 5.5f, skin);
            Shadowed(ds, Color.FromArgb(77, 0, 0, 0), 3, new Vector2(0, 1.5f), l =>
            {
                using var skin = Skin(l);
                l.FillEllipse(h, 13, 15, skin);
            });
            using (var pb = new CanvasPathBuilder(ds))
            {
                pb.BeginFigure(h.X - 4, h.Y - 13);
                pb.AddLine(h.X, h.Y - 20);
                pb.AddLine(h.X + 4, h.Y - 13);
                pb.EndFigure(CanvasFigureLoop.Closed);
                using var nose = CanvasGeometry.CreatePath(pb);
                ds.FillGeometry(nose, Fade(_primary, 0.75));
            }

            if (!headphones) return;
            using (var pb = new CanvasPathBuilder(ds))
            {
                pb.BeginFigure(h.X - 15, h.Y);
                pb.AddQuadraticBezier(new Vector2(h.X, h.Y + 3), new Vector2(h.X + 15, h.Y));
                pb.EndFigure(CanvasFigureLoop.Open);
                using var band = CanvasGeometry.CreatePath(pb);
                using var round = Round();
                ds.DrawGeometry(band, tint, 3.5f, round);
            }
            foreach (float s in new[] { -1f, 1f })
            {
                float x = h.X + s * 17 - 5, y = h.Y - 9;
                Shadowed(ds, Fade(tint, 0.6), 5, Vector2.Zero, l =>
                {
                    using var cup = new CanvasLinearGradientBrush(l, tint, Fade(tint, 0.7)) { StartPoint = new Vector2(h.X, h.Y - 9), EndPoint = new Vector2(h.X, h.Y + 10) };
                    l.FillRoundedRectangle(x, y, 10, 19, 4.5f, 4.5f, cup);
                });
                ds.DrawRoundedRectangle(x, y, 10, 19, 4.5f, 4.5f, Color.FromArgb(89, 255, 255, 255), 0.8f);
            }
        }

        /// <summary>A glowing band of sound: a radial fill and a bright edge with end caps.</summary>
        private static void Field(CanvasDrawingSession ds, Geo g, double half, float r0, float r1, Color tint, float edge)
        {
            double h = Math.Max(half, 0.8);
            using (var wedge = Wedge(ds, g, h, r0, r1))
            using (var fill = new CanvasRadialGradientBrush(ds, new[]
                   {
                       new CanvasGradientStop { Position = 0, Color = Fade(tint, 0) },
                       new CanvasGradientStop { Position = r0 / r1, Color = Fade(tint, 0) },
                       new CanvasGradientStop { Position = (r0 + r1) / 2 / r1, Color = Fade(tint, 0.12) },
                       new CanvasGradientStop { Position = 1, Color = Fade(tint, 0.34) },
                   }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { Center = g.Head, RadiusX = r1, RadiusY = r1 })
                ds.FillGeometry(wedge, fill);

            using var arc = Arc(ds, g, h, r1);
            using var round = Round();
            using (var list = new CanvasCommandList(ds))
            {
                using (var l = list.CreateDrawingSession()) l.DrawGeometry(arc, Fade(tint, 0.7), edge + 4, round);
                using var blur = new GaussianBlurEffect { Source = list, BlurAmount = 4, BorderMode = EffectBorderMode.Soft };
                ds.DrawImage(blur);
            }
            ds.DrawGeometry(arc, tint, edge, round);
            foreach (double d in new[] { -h, h })
            {
                var p = g.Point(d, r1);
                ds.FillCircle(p, edge, Colors.White);
                ds.DrawCircle(p, edge, tint, 1.5f);
            }
        }

        private void Tick(CanvasDrawingSession ds, Geo g, double deg, float r)
        {
            using var round = Round();
            ds.DrawLine(g.Point(deg, r - 6), g.Point(deg, r + 6), Fade(_primary, 0.35), 1.2f, round);
        }

        // Width

        private void DrawWidth(CanvasDrawingSession ds, Geo g)
        {
            float R = g.Radius;
            // ±30° at 100 %, capped for the drawing at ±84°.
            double imageHalf = Math.Min(84, 30 * _c.WidthPct / 100.0);
            double bassHalf = Math.Min(84, 30 * _c.BassWidthPct / 100.0);
            float imageR = R * 0.74f, bassR = R * 0.50f;

            Field(ds, g, bassHalf, R * 0.24f, bassR, BassInk, 2.5f);
            Field(ds, g, imageHalf, R * 0.30f, imageR, ImageInk, 3);

            // The unprocessed image, for reference.
            foreach (double d in new[] { -30.0, 30.0 })
            {
                Tick(ds, g, d, imageR);
                Tick(ds, g, d, bassR);
            }
            using (var font = Font(9, bold: true))
                foreach (var (d, s) in new[] { (-imageHalf, "L"), (imageHalf, "R") })
                {
                    var p = g.Point(d, imageR + 13);
                    ds.DrawText(s, p.X, p.Y, ImageInk, font);
                }

            if (!_headphones)
                foreach (double d in new[] { -30.0, 30.0 })
                    Speaker(ds, g, d, R * 0.95f, ImageInk);
            Listener(ds, g, ImageInk, _headphones);
        }

        // Crosstalk cancellation

        private void DrawXtc(CanvasDrawingSession ds, Geo g)
        {
            float R = g.Radius;
            float speakerR = R * 0.95f;
            float reach = Reach;
            // Drawn at 1.6x the true angle so a ±5° pair is still two speakers;
            // the legend carries the real value.
            double drawn = Math.Min(50, _c.SpanDeg * 1.6);
            // Where the widened image appears: a sketch of the cancellation
            // depth, not a model of it.
            double virtualHalf = drawn + (74 - drawn) * reach;
            var spL = g.Point(-drawn, speakerR);
            var spR = g.Point(drawn, speakerR);

            // Sweet spot: narrows as the cancellation deepens.
            float sw = 86 - 30 * reach;
            var sweetCentre = g.Head;
            using (var fill = new CanvasRadialGradientBrush(ds, new[]
                   {
                       new CanvasGradientStop { Position = 0, Color = Fade(VirtualInk, 0.16) },
                       new CanvasGradientStop { Position = 1, Color = Fade(VirtualInk, 0.02) },
                   }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { Center = sweetCentre, RadiusX = sw / 2, RadiusY = sw / 2 })
                ds.FillEllipse(sweetCentre, sw / 2, 26, fill);
            using (var dash = Dashed(1, 3, 3))
                ds.DrawEllipse(sweetCentre, sw / 2, 26, Fade(VirtualInk, 0.45), 1, dash);
            using (var font = Font(7.5f, bold: true))
                ds.DrawText("SWEET SPOT", g.Head.X, g.Head.Y + 34, Fade(VirtualInk, 0.9), font);

            // The widened image and the ghost speakers it implies.
            Field(ds, g, virtualHalf, R * 0.36f, R * 0.72f, VirtualInk, 3);
            if (_c.MidPct < 100)
            {
                // Centre left alone by Mid: a mark at the front of the image.
                var c = g.Point(0, R * 0.72f);
                using var pb = new CanvasPathBuilder(ds);
                pb.BeginFigure(c.X, c.Y - 5);
                pb.AddLine(c.X + 5, c.Y);
                pb.AddLine(c.X, c.Y + 5);
                pb.AddLine(c.X - 5, c.Y);
                pb.EndFigure(CanvasFigureLoop.Closed);
                using var diamond = CanvasGeometry.CreatePath(pb);
                ds.FillGeometry(diamond, ImageInk);
                ds.DrawGeometry(diamond, Color.FromArgb(204, 255, 255, 255), 1);
            }
            if (virtualHalf - drawn > 6)
            {
                foreach (double s in new[] { -1.0, 1.0 })
                {
                    using var moved = ArcBetween(ds, g, s * (drawn + 7), s * (virtualHalf - 7), speakerR);
                    using var style = Round(1.2f, new[] { 2f, 3f });
                    ds.DrawGeometry(moved, Fade(VirtualInk, 0.55), 1.2f, style);
                    Speaker(ds, g, s * virtualHalf, speakerR, VirtualInk, ghost: true, waves: 2);
                }
            }

            // Crosstalk to the far ears, struck out in proportion to the depth.
            foreach (var (a, b) in new[] { (spL, g.RightEar), (spR, g.LeftEar) })
            {
                using (var style = Round(1.4f, new[] { 3f, 3f }))
                    ds.DrawLine(a, b, Fade(CancelInk, 0.30 + 0.45 * reach), 1.4f, style);
                var m = a + (b - a) * 0.56f;
                double opacity = 0.45 + 0.55 * reach;
                Shadowed(ds, Fade(CancelInk, 0.7 * opacity), 4, Vector2.Zero, l => l.FillCircle(m, 7, Fade(CancelInk, opacity)));
                using var round = Round();
                ds.DrawLine(m.X - 3, m.Y - 3, m.X + 3, m.Y + 3, Colors.White, 1.6f, round);
                ds.DrawLine(m.X + 3, m.Y - 3, m.X - 3, m.Y + 3, Colors.White, 1.6f, round);
            }

            // Direct paths to the near ears.
            foreach (var (a, b) in new[] { (spL, g.LeftEar), (spR, g.RightEar) })
            {
                using var brush = new CanvasLinearGradientBrush(ds, ImageInk, Fade(ImageInk, 0.35)) { StartPoint = a, EndPoint = b };
                using var round = Round();
                ds.DrawLine(a, b, brush, 2.4f, round);
            }

            foreach (double d in new[] { -drawn, drawn })
                Speaker(ds, g, d, speakerR, ImageInk);
            Listener(ds, g, ImageInk, headphones: false);
        }
    }
}
