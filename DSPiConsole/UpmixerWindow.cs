using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// The stereo upmixer v2 (firmware wire V35+, RP2350), laid out around what a
/// user decides: which speakers they have (a layout, or a click on a speaker in
/// the room to choose its outputs), what feeds it, and how the two engines that
/// make the new channels sound. Two profiles share the engine; the header picks
/// the one on screen. Every control is built once: a profile, mode or tab switch
/// refreshes values and visibility in place, so the window never rebuilds or
/// resizes. Telemetry is polled at 10 Hz while the window is open. After the
/// macOS Console's UpmixerView.
/// </summary>
public sealed class UpmixerWindow : Window
{
    // ── Generated channel presentation ──

    /// <summary>Colours of the seven generated channels (A', B', C, SA, SB, BA, BB).</summary>
    private static readonly Color[] GenColors =
    {
        Color.FromArgb(255, 82, 158, 255),
        Color.FromArgb(255, 247, 97, 107),
        Color.FromArgb(255, 66, 209, 133),
        Color.FromArgb(255, 168, 128, 255),
        Color.FromArgb(255, 242, 117, 204),
        Color.FromArgb(255, 255, 163, 66),
        Color.FromArgb(255, 250, 209, 71),
    };

    /// <summary>Room positions, degrees clockwise from straight ahead (ITU-style).</summary>
    private static readonly double[] GenAngles = { -30, 30, 0, -100, 100, -145, 145 };

    private static string GenHelp(int g) => g switch
    {
        Upmix.GenA => "Source A with the centre taken out (or left in, by Centre Width).",
        Upmix.GenB => "Source B with the centre taken out (or left in, by Centre Width).",
        Upmix.GenC => "What A and B have in common: voices and anything panned to the middle. It can reach +3 dBFS, so -3 dB is a safe trim.",
        Upmix.GenSA => "Ambience for the A side: the difference signal, delayed, band-limited and decorrelated.",
        Upmix.GenSB => "Ambience for the B side.",
        Upmix.GenBA => "A later tap of the ambience for a rear speaker on the A side. Runs only while routed.",
        _ => "A later tap of the ambience for a rear speaker on the B side. Runs only while routed.",
    };

    private const int CentreOffMode = (int)UpmixCenterMode.Off;
    private const int CentrePassive = (int)UpmixCenterMode.Passive;
    private const int CentreAdaptive = (int)UpmixCenterMode.Adaptive;
    private const int SurroundOffMode = (int)UpmixSurroundMode.Off;
    private const int SurroundPassive = (int)UpmixSurroundMode.Passive;
    private const int SurroundAdaptive = (int)UpmixSurroundMode.Adaptive;

    /// <summary>Whether <paramref name="g"/> is silent because its engine is off in <paramref name="p"/>.</summary>
    private static bool GenSilent(int g, UpmixProfile p) =>
        (g == Upmix.GenC && p.CenterMode == CentreOffMode)
        || (g >= Upmix.GenSA && p.SurroundMode == SurroundOffMode);

    /// <summary>The centre picker lists Off first to line up with Surround; on
    /// the wire Off was appended as 2.</summary>
    private static readonly int[] CentreWire = { CentreOffMode, CentrePassive, CentreAdaptive };

    // ── Layouts (v2 spec 9) ──

    /// <summary>A named use case that fills one profile. Output numbers follow
    /// the common 8-channel order (L R C LFE Ls Rs Lb Rb), so a layout lands on
    /// outputs 1-3 and 5-8 and leaves output 4 to the matrix sub feed.</summary>
    private sealed record UpmixTemplate(string Name, string Detail, Func<UpmixProfile, UpmixProfile> Build)
    {
        private static UpmixRoute Route(int[] outputs, float trim = 0) =>
            new((ushort)outputs.Aggregate(0, (m, o) => m | 1 << o), UpmixRoute.Q1FromDb(trim), false);

        /// <summary>Starts from the profile's own tuning and sets what the use case needs.</summary>
        private static UpmixProfile Base(UpmixProfile p, int centre, int surround, params (int Gen, UpmixRoute Route)[] routes)
        {
            var r = new UpmixRoute[Upmix.NumGen];
            foreach (var (g, route) in routes) r[g] = route;
            return p with
            {
                Enabled = true, SrcA = 0, SrcB = 1, ActiveCounts = 0x01,
                CenterMode = centre, SurroundMode = surround, Routes = r,
            };
        }

        /// <summary>True when <paramref name="p"/> is this layout: same sources,
        /// engines and routes. The tuning is free, so adjusting a slider keeps
        /// the layout selected.</summary>
        public bool Matches(UpmixProfile p)
        {
            var t = Build(p);
            return t.Routes.AsSpan().SequenceEqual(p.Routes) && t.SrcA == p.SrcA && t.SrcB == p.SrcB
                && t.CenterMode == p.CenterMode && t.SurroundMode == p.SurroundMode;
        }

        /// <summary>Which generated channels the layout routes, for its icon.</summary>
        public HashSet<int> RoutedChannels
        {
            get
            {
                var p = Build(UpmixProfile.Defaults);
                return Enumerable.Range(0, Upmix.NumGen).Where(g => p.Routes[g].OutMask != 0).ToHashSet();
            }
        }

        public static readonly UpmixTemplate[] All =
        {
            new("3.0", "Left, centre and right: fronts on outputs 1-2, centre on output 3. Stereo input only.",
                p => Base(p, CentreAdaptive, SurroundOffMode,
                    (Upmix.GenA, Route(new[] { 0 })), (Upmix.GenB, Route(new[] { 1 })),
                    (Upmix.GenC, Route(new[] { 2 }, -3)))),
            new("5.0", "Adds side ambience on outputs 5-6. Keep the sub on the matrix (L+R) on output 4.",
                p => Base(p, CentreAdaptive, SurroundAdaptive,
                    (Upmix.GenA, Route(new[] { 0 })), (Upmix.GenB, Route(new[] { 1 })),
                    (Upmix.GenC, Route(new[] { 2 }, -3)),
                    (Upmix.GenSA, Route(new[] { 4 })), (Upmix.GenSB, Route(new[] { 5 })))),
            new("7.0", "Adds back ambience on outputs 7-8. More back distance comes from those outputs' delay.",
                p => Base(p, CentreAdaptive, SurroundAdaptive,
                    (Upmix.GenA, Route(new[] { 0 })), (Upmix.GenB, Route(new[] { 1 })),
                    (Upmix.GenC, Route(new[] { 2 }, -3)),
                    (Upmix.GenSA, Route(new[] { 4 })), (Upmix.GenSB, Route(new[] { 5 })),
                    (Upmix.GenBA, Route(new[] { 6 })), (Upmix.GenBB, Route(new[] { 7 })))),
            new("5.1 to 7.1", "Works on the surround pair (inputs 5-6) of a 6 or 8-channel stream: sides on outputs 5-6, a back centre on outputs 7-8.",
                p => Base(p, CentreAdaptive, SurroundOffMode,
                    (Upmix.GenA, Route(new[] { 4 })), (Upmix.GenB, Route(new[] { 5 })),
                    (Upmix.GenC, Route(new[] { 6, 7 }, -3))) with { SrcA = 4, SrcB = 5, ActiveCounts = 0x0C }),
            new("Centre Fill", "The extracted centre alone on output 3, for a fill or centre-only speaker. Fronts stay on the matrix.",
                p => Base(p, CentreAdaptive, SurroundOffMode,
                    (Upmix.GenC, Route(new[] { 2 }, -3))) with { CenterWidthPct = 100 }),
            new("Dialogue", "Fronts on outputs 1-2 with the centre added back underneath and a presence lift, so voices come forward.",
                p => Base(p, CentreAdaptive, SurroundOffMode,
                    (Upmix.GenA, Route(new[] { 0 })), (Upmix.GenB, Route(new[] { 1 })),
                    (Upmix.GenC, Route(new[] { 0, 1 }, -9))) with { CenterWidthPct = 100, PresenceDb = 3 }),
            new("Vocal Cut", "Removes the centre from outputs 1-2 and discards it (karaoke-style).",
                p => Base(p, CentreAdaptive, SurroundOffMode,
                    (Upmix.GenA, Route(new[] { 0 })), (Upmix.GenB, Route(new[] { 1 }))) with { CenterWidthPct = 0, StrengthPct = 100 }),
        };
    }

    // ── State ──

    /// <summary>0 = Centre, 1 = Ambience; remembered for the session.</summary>
    private static int s_engineTab;

    private readonly MainViewModel _vm;
    /// <summary>The profile on screen. UI state only: which profile runs is the
    /// device's decision (lowest enabled profile serving the input count).</summary>
    private int _selected;
    private bool _updating, _refreshQueued;

    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly Color _accent = (Color)Application.Current.Resources["SystemAccentColor"];
    private readonly Color _primaryInk = BrushColor("TextFillColorPrimaryBrush", Colors.White);
    private readonly Color _secondaryInk = BrushColor("TextFillColorSecondaryBrush", Color.FromArgb(200, 255, 255, 255));
    private readonly Color _windowInk = BrushColor("ApplicationPageBackgroundThemeBrush", Color.FromArgb(255, 32, 32, 32));
    private static readonly Color Orange = Color.FromArgb(255, 255, 159, 10);
    private static readonly Color Green = Color.FromArgb(255, 48, 209, 88);

    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ContentControl _bodyHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private FrameworkElement? _body, _unsupported;

    // Header
    private readonly ToggleSwitch _enable = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _profileTabs = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<(Button Button, Ellipse Dot, TextBlock Sub)> _profileTabParts = new();

    // Layout
    private readonly TextBlock _customLabel = new() { Text = "Custom", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _clear = new() { Content = "Clear", FontSize = 11, Padding = new Thickness(8, 2, 8, 3), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0) };
    private readonly List<(Button Button, TextBlock Name)> _cards = new();

    // Room
    private readonly Grid _room = new() { Height = 400 };
    private readonly CanvasControl _roomCanvas = new() { IsHitTestVisible = false };
    private readonly Canvas _speakerLayer = new();
    private readonly Canvas _labelLayer = new() { IsHitTestVisible = false };
    private readonly Button[] _speakerButtons = new Button[Upmix.NumGen];
    private readonly Grid[] _speakerLabels = new Grid[Upmix.NumGen];
    private readonly Border[] _labelFrames = new Border[Upmix.NumGen];
    private readonly TextBlock[] _labelNames = new TextBlock[Upmix.NumGen];
    private readonly TextBlock[] _labelInvert = new TextBlock[Upmix.NumGen];
    private readonly TextBlock[] _labelTrim = new TextBlock[Upmix.NumGen];
    private readonly TextBlock[] _labelOutputs = new TextBlock[Upmix.NumGen];
    private readonly TextBlock _sourceNames = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly Ellipse _statusDot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly MiniGauge _corrGauge, _centreGauge;

    // Route editor
    private readonly Flyout _routeFlyout = new();
    private int? _editGen;
    private readonly Ellipse _editDot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _editName = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _editNotUsed = new() { Content = "Not used", FontSize = 11, Padding = new Thickness(6, 2, 6, 3), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0) };
    private readonly TextBlock _editHelp = new() { FontSize = 10, TextWrapping = TextWrapping.Wrap };
    private readonly Grid _editChips = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly List<(Button Button, TextBlock Number, TextBlock Name)> _chips = new();
    private readonly StackPanel _editTrimRow = new() { Orientation = Orientation.Horizontal, Spacing = 14 };
    private readonly TextBox _editTrim = new() { Width = 64, MinWidth = 0, FontSize = 11, Padding = new Thickness(6, 2, 6, 2), MinHeight = 0, TextAlignment = TextAlignment.Right, IsSpellCheckEnabled = false };
    private readonly CheckBox _editInvert = new() { Content = "Invert polarity", FontSize = 11, MinWidth = 0 };
    private readonly TextBlock _editNote = new() { FontSize = 9, TextWrapping = TextWrapping.Wrap };
    private string _editTrimShown = "";

    // Input
    private readonly ComboBox _sourceA = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 11 };
    private readonly ComboBox _sourceB = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 11 };
    private readonly Button[] _countChips = new Button[4];

    // Engines
    private readonly List<(Button Button, TextBlock Mode)> _engineTabs = new();
    private readonly StackPanel _centreControls = new() { Spacing = 10 };
    private readonly StackPanel _ambienceControls = new() { Spacing = 10 };
    private readonly SegmentedPicker _centreMode = new(new[] { "Off", "Sinner", "Logician" }, height: 24, fontSize: 12);
    private readonly SegmentedPicker _surroundMode = new(new[] { "Off", "Sinner", "Logician" }, height: 24, fontSize: 12);
    private readonly TextBlock _centreBlurb = Blurb(), _ambienceBlurb = Blurb();
    private readonly ParameterRow _strength, _width, _presence, _threshold, _attack, _detHpf, _release;
    private readonly ParameterRow _delay, _decorr, _backOffset, _hpf, _lpf;
    private readonly Grid _steeringRows = new() { ColumnSpacing = 14 };
    private readonly TextBlock _steeringMode = new() { FontSize = 9, VerticalAlignment = VerticalAlignment.Center };

    // Warnings
    private readonly StackPanel _warnings = new() { Spacing = 6 };
    private readonly (StackPanel Row, TextBlock Text)[] _warningRows = new (StackPanel, TextBlock)[5];

    public UpmixerWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        ToolWindowChrome.Apply(this, "Stereo Upmixer", 1000, 640, fitContent: true);

        _corrGauge = new MiniGauge("Correlation", _accent, _secondary);
        _centreGauge = new MiniGauge("Centre", GenColors[Upmix.GenC], _secondary);

        _strength = Row("Strength", "%", UpmixLimits.StrengthMinPct, UpmixLimits.StrengthMaxPct, 0, 1, UpmixParam.Strength, _vm.SetUpmixStrength,
            "Centre extraction strength; scales both C and how much centre is removed from A and B. In Sinner mode this is the fixed centre gain.");
        _width = Row("Centre Width", "%", UpmixLimits.WidthMinPct, UpmixLimits.WidthMaxPct, 0, 1, UpmixParam.CenterWidth, _vm.SetUpmixCenterWidth,
            "How much extracted centre stays in Front A and B. 0 = full removal (a discrete centre); 100 = A and B untouched.");
        _presence = Row("Presence", "dB", UpmixLimits.PresenceMinDb, UpmixLimits.PresenceMaxDb, 1, 0.5f, UpmixParam.Presence, _vm.SetUpmixPresence,
            "Voice presence bell at 3 kHz (Q 0.6) on C. Positive brings voices forward. Stored in 0.5 dB steps.");
        _threshold = Row("Threshold", "%", UpmixLimits.ThresholdMinPct, UpmixLimits.ThresholdMaxPct, 0, 1, UpmixParam.Threshold, _vm.SetUpmixThreshold,
            "Correlation gate. Below it nothing is extracted; above it extraction scales up to full.");
        _attack = Row("Attack", "ms", UpmixLimits.AttackMinMs, UpmixLimits.AttackMaxMs, 0, 1, UpmixParam.Attack, _vm.SetUpmixAttack,
            "Centre gain rise time.");
        _detHpf = Row("Detector HPF", "Hz", UpmixLimits.DetHpfMinHz, UpmixLimits.DetHpfMaxHz, 0, 5, UpmixParam.DetectorHpf, _vm.SetUpmixDetectorHpf,
            "Bass below this is ignored by the steering detector (the audio is not filtered), so bass does not pump the centre.");
        _release = Row("Release", "ms", UpmixLimits.ReleaseMinMs, UpmixLimits.ReleaseMaxMs, 0, 5, UpmixParam.Release, _vm.SetUpmixRelease,
            "Centre gain fall time.");
        _delay = Row("Delay", "ms", UpmixLimits.SurDelayMinMs, UpmixLimits.SurDelayMaxMs, 1, 0.5f, UpmixParam.SurroundDelay, _vm.SetUpmixSurroundDelay,
            "Haas delay on the side pair, so the ambience never pulls the image backwards. Roughly 1 ms per foot of extra distance.");
        _decorr = Row("Decorrelation", "%", UpmixLimits.DecorrMinPct, UpmixLimits.DecorrMaxPct, 0, 1, UpmixParam.Decorr, _vm.SetUpmixDecorr,
            "Allpass decorrelator amount: higher makes the ambience more diffuse. 0 disables it.");
        _backOffset = Row("Back Offset", "ms", UpmixLimits.BackOffsetMinMs, UpmixLimits.BackOffsetMaxMs, 1, 0.5f, UpmixParam.BackOffset, _vm.SetUpmixBackOffset,
            "How much later the back pair arrives than the sides. Applies once a back speaker is assigned. The firmware caps the total back delay at about 21 ms; more distance comes from the back outputs' own delay.");
        _hpf = Row("High-pass", "Hz", UpmixLimits.SurHpfMinHz, UpmixLimits.SurHpfMaxHz, 0, 5, UpmixParam.SurroundHpf, _vm.SetUpmixSurroundHpf,
            "Ambience high-pass, shared by sides and backs. Not an LFE crossover.");
        _lpf = Row("Low-pass", "Hz", UpmixLimits.SurLpfMinHz, UpmixLimits.SurLpfMaxHz, 0, 100, UpmixParam.SurroundLpf, _vm.SetUpmixSurroundLpf,
            "Ambience low-pass. 7 kHz is the classic surround voicing; raise it for full-band ambience.");

        _centreMode.Picked += i => _vm.SetUpmixCenterMode(_selected, CentreWire[i]);
        _surroundMode.Picked += i => _vm.SetUpmixSurroundMode(_selected, i);
        _enable.Toggled += (_, _) => { if (!_updating) _vm.SetUpmixEnabled(_selected, _enable.IsOn); };
        _clear.Click += (_, _) =>
        {
            var p = Profile;
            for (int g = 0; g < Upmix.NumGen; g++)
                if (p.Routes[g] != default) _vm.SetUpmixRoute(_selected, g, default);
        };
        ToolTipService.SetToolTip(_clear, "Unassign every speaker in this profile");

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

        // 10 Hz telemetry while the window is open. One status read at a time:
        // the timer keeps ticking while one awaits.
        var statusGate = new DSPiConsole.Core.InFlightGate();
        _statusTimer.Tick += async (_, _) =>
        {
            if (_vm.UpmixSupported && _vm.IsDeviceConnected)
                await statusGate.RunAsync(_vm.PollUpmixStatusAsync);
        };
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.ChannelNameChanged += OnChannelNameChanged;
        _vm.OutputEnabledChanged += OnOutputEnabledChanged;
        _vm.ActiveOutputsChanged += OnActiveOutputsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _statusTimer.Stop();
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.ChannelNameChanged -= OnChannelNameChanged;
            _vm.OutputEnabledChanged -= OnOutputEnabledChanged;
            _vm.ActiveOutputsChanged -= OnActiveOutputsChanged;
            _routeFlyout.Hide();
            _roomCanvas.RemoveFromVisualTree();
        };
        Refresh();
        _statusTimer.Start();
    }

    // ── Helpers ──

    private UpmixProfile Profile => _vm.UpmixProfiles[_selected];
    private bool Connected => _vm.IsDeviceConnected;

    private static Color BrushColor(string key, Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var v) && v is SolidColorBrush b ? b.Color : fallback;

    private static Color Fade(Color c, double a) => Color.FromArgb((byte)Math.Clamp(Math.Round(c.A * a), 0, 255), c.R, c.G, c.B);

    private static SolidColorBrush Ink(Color c) => new(c);

    private static float Rad(double deg) => (float)(deg * Math.PI / 180);

    private ParameterRow Row(string title, string unit, float min, float max, int decimals, float step, ushort id,
        Action<int, float> set, string help) =>
        new(title, unit, min, max,
            set: v => set(_selected, Math.Clamp(v, min, max)),
            live: v => _vm.SendUpmixLive(_selected, id, Math.Clamp(v, min, max)))
        {
            ScrollStep = step,
            MaxDecimals = decimals,
            FieldWidth = 64,
            Help = help,
        };

    private static Border Rule() => new() { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };

    private TextBlock SectionTitle(string text) => new()
    {
        Text = text, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock Blurb() => new()
    {
        FontSize = 10, TextWrapping = TextWrapping.Wrap, MaxLines = 2, MinHeight = 28,
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
    };

    /// <summary>A small bold heading with a hairline running to the right edge,
    /// and optional trailing text.</summary>
    private FrameworkElement SubHeading(string text, TextBlock? trailing = null)
    {
        var g = new Grid { ColumnSpacing = 6 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = text, FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        var line = new Border { Height = 1, Background = Ink(Fade(_primaryInk, 0.08)), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(line, 1);
        g.Children.Add(line);
        if (trailing != null)
        {
            trailing.Foreground = _secondary;
            Grid.SetColumn(trailing, 2);
            g.Children.Add(trailing);
        }
        return g;
    }

    /// <summary>A flat button whose fill and outline mark whether it is selected.</summary>
    private static Button FlatButton(UIElement content) => new()
    {
        Content = content,
        Padding = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Center,
        BorderThickness = new Thickness(1),
    };

    /// <summary>The selected / unselected look shared by the profile and engine tabs.</summary>
    private void StyleTab(Button b, bool on)
    {
        b.Background = Ink(on ? Fade(_accent, 0.16) : Color.FromArgb(18, 128, 128, 128));
        b.BorderBrush = Ink(on ? Fade(_accent, 0.7) : Fade(_primaryInk, 0.08));
    }

    // ── Header ──

    private FrameworkElement BuildHeader()
    {
        var header = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new FontIcon { Glyph = "", FontSize = 22, VerticalAlignment = VerticalAlignment.Center, Foreground = Ink(_accent) });
        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Stereo Upmixer", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        titles.Children.Add(new TextBlock
        {
            Text = "Turns a stereo pair into centre and surround speakers. Pick a layout, then click any speaker to choose its outputs.",
            FontSize = 10, Foreground = _secondary, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        for (int p = 0; p < Upmix.NumProfiles; p++)
        {
            int index = p;
            var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            top.Children.Add(dot);
            top.Children.Add(new TextBlock { Text = $"Profile {p + 1}", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var sub = new TextBlock { FontSize = 9, Foreground = _secondary, Margin = new Thickness(11, 0, 0, 0) };
            var stack = new StackPanel { Spacing = 1, Width = 92 };
            stack.Children.Add(top);
            stack.Children.Add(sub);
            var b = FlatButton(stack);
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.Padding = new Thickness(8, 5, 8, 5);
            b.CornerRadius = new CornerRadius(7);
            b.Click += (_, _) => SelectProfile(index);
            _profileTabs.Children.Add(b);
            _profileTabParts.Add((b, dot, sub));
        }
        ToolTipService.SetToolTip(_profileTabs, "Two complete setups share the engine, for example one for stereo input and one for a 5.1 stream. The lowest enabled profile that serves the active input runs.");
        Grid.SetColumn(_profileTabs, 2);
        header.Children.Add(_profileTabs);
        Grid.SetColumn(_enable, 3);
        header.Children.Add(_enable);
        return header;
    }

    private void SelectProfile(int p)
    {
        if (p == _selected) return;
        _selected = p;
        _routeFlyout.Hide();
        Refresh();
    }

    private FrameworkElement UnsupportedNote()
    {
        var note = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24) };
        note.Children.Add(new FontIcon { Glyph = "", FontSize = 28, Foreground = _secondary });
        note.Children.Add(new TextBlock { Text = "Requires an RP2350 device with firmware wire format V35 or newer.", FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        note.Children.Add(new TextBlock { Text = "The upmixer runs at 48 kHz or below.", FontSize = 10, Foreground = _secondary, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        return note;
    }

    // ── Body ──

    private FrameworkElement BuildBody()
    {
        var columns = new Grid { MinWidth = 940, Padding = new Thickness(0, 16, 0, 16) };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(380) });

        var left = new StackPanel { Spacing = 12, Padding = new Thickness(16, 0, 16, 0) };
        left.Children.Add(BuildLayoutSection());
        left.Children.Add(BuildRoom());
        columns.Children.Add(left);

        var divider = new Border { Width = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
        Grid.SetColumn(divider, 1);
        columns.Children.Add(divider);

        var right = new StackPanel { Spacing = 14, Padding = new Thickness(16, 0, 16, 0) };
        right.Children.Add(BuildInputSection());
        right.Children.Add(Rule());
        right.Children.Add(BuildEngineSection());
        right.Children.Add(BuildWarnings());
        Grid.SetColumn(right, 2);
        columns.Children.Add(right);

        BuildRouteEditor();
        return new ScrollViewer
        {
            Content = columns,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
        };
    }

    // ── Layout ──

    private FrameworkElement BuildLayoutSection()
    {
        var section = new StackPanel { Spacing = 8 };
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(SectionTitle("SPEAKER LAYOUT"));
        _customLabel.Foreground = _secondary;
        Grid.SetColumn(_customLabel, 1);
        head.Children.Add(_customLabel);
        Grid.SetColumn(_clear, 2);
        head.Children.Add(_clear);
        section.Children.Add(head);

        var cards = new Grid { ColumnSpacing = 6 };
        for (int i = 0; i < UpmixTemplate.All.Length; i++)
        {
            var t = UpmixTemplate.All[i];
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var name = new TextBlock
            {
                Text = t.Name, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(LayoutIcon(t.RoutedChannels));
            stack.Children.Add(name);
            var b = FlatButton(stack);
            b.Padding = new Thickness(2, 7, 2, 7);
            b.CornerRadius = new CornerRadius(8);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.Click += (_, _) => _vm.ApplyUpmixProfile(t.Build(Profile), _selected);
            ToolTipService.SetToolTip(b, t.Detail + " Routing assumes the output order L R C LFE Ls Rs Lb Rb.");
            Grid.SetColumn(b, i);
            cards.Children.Add(b);
            _cards.Add((b, name));
        }
        section.Children.Add(cards);
        return section;
    }

    /// <summary>A tiny top-down room for a layout card: a dot per generated
    /// channel, lit in its colour where the layout uses it.</summary>
    private FrameworkElement LayoutIcon(HashSet<int> routed)
    {
        const double w = 46, h = 30;
        var canvas = new Canvas { Width = w, Height = h };
        double cx = w / 2, cy = h * 0.55, rx = w * 0.42, ry = h * 0.42;
        void Dot(double x, double y, double r, Brush? fill, Brush? stroke, double thickness)
        {
            var e = new Ellipse { Width = 2 * r, Height = 2 * r, Fill = fill, Stroke = stroke, StrokeThickness = thickness };
            Canvas.SetLeft(e, x - r);
            Canvas.SetTop(e, y - r);
            canvas.Children.Add(e);
        }
        Dot(cx, cy, 3, Ink(Fade(_primaryInk, 0.45)), null, 0);
        for (int g = 0; g < Upmix.NumGen; g++)
        {
            double a = GenAngles[g] * Math.PI / 180;
            double x = cx + rx * Math.Sin(a), y = cy - ry * Math.Cos(a);
            if (routed.Contains(g)) Dot(x, y, 3.2, Ink(GenColors[g]), null, 0);
            else Dot(x, y, 2.2, null, Ink(Fade(_primaryInk, 0.25)), 0.8);
        }
        return canvas;
    }

    // ── Room ──

    /// <summary>The room: the listener in the middle and a speaker at each
    /// generated channel's place. An assigned speaker is lit in its colour,
    /// beams sound at the listener and is labelled with its outputs; clicking
    /// any speaker opens its assignment. While this profile runs each beam
    /// follows the channel's live level, and the strip along the bottom shows
    /// the engine's state.</summary>
    private FrameworkElement BuildRoom()
    {
        _room.CornerRadius = new CornerRadius(12);
        _room.Background = Ink(ToolWindowChrome.PanelColor);
        _room.BorderBrush = Ink(Color.FromArgb(26, 255, 255, 255));
        _room.BorderThickness = new Thickness(1);
        _roomCanvas.Draw += (s, e) => DrawRoom(e.DrawingSession, new Vector2((float)s.ActualWidth, (float)s.ActualHeight));
        _room.Children.Add(_roomCanvas);
        _room.Children.Add(BuildRoomOverlays());

        for (int g = 0; g < Upmix.NumGen; g++)
        {
            int gen = g;
            var b = new Button
            {
                Width = 36, Height = 40, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
            };
            ToolTipService.SetToolTip(b, $"{Upmix.GenNames[g]}: {GenHelp(g)} Click to choose its outputs.");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, Upmix.GenNames[g]);
            b.Click += (_, _) => OpenRouteEditor(gen);
            _speakerButtons[g] = b;
            _speakerLayer.Children.Add(b);

            _labelNames[g] = new TextBlock { Text = Upmix.GenNames[g], FontSize = 9.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
            _labelInvert[g] = new TextBlock { Text = "Ø", FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Ink(Orange) };
            _labelTrim[g] = new TextBlock { FontSize = 8.5, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Foreground = _secondary, FontFamily = new FontFamily("Cascadia Code, Consolas"), VerticalAlignment = VerticalAlignment.Center };
            _labelOutputs[g] = new TextBlock { FontSize = 8.5, MaxLines = 1, HorizontalAlignment = HorizontalAlignment.Center };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            top.Children.Add(_labelNames[g]);
            top.Children.Add(_labelInvert[g]);
            top.Children.Add(_labelTrim[g]);
            var lines = new StackPanel { Spacing = 1 };
            lines.Children.Add(top);
            lines.Children.Add(_labelOutputs[g]);
            _labelFrames[g] = new Border
            {
                Child = lines, Padding = new Thickness(7, 3, 7, 3), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
                Background = Ink(Fade(_windowInk, 0.88)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            // A fixed box centred on the anchor, so a label of any size centres
            // without measuring it.
            _speakerLabels[g] = new Grid { Width = 240, Height = 44 };
            _speakerLabels[g].Children.Add(_labelFrames[g]);
            _labelLayer.Children.Add(_speakerLabels[g]);
        }
        _room.Children.Add(_speakerLayer);
        _room.Children.Add(_labelLayer);
        _room.SizeChanged += (_, _) => { PlaceSpeakers(); _roomCanvas.Invalidate(); };
        return _room;
    }

    private FrameworkElement BuildRoomOverlays()
    {
        var overlay = new Grid { Padding = new Thickness(10) };
        overlay.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        overlay.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        overlay.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hint = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        hint.Children.Add(new FontIcon { Glyph = "", FontSize = 9, Foreground = _secondary });
        hint.Children.Add(new TextBlock { Text = "Click a speaker to choose its outputs", FontSize = 9.5, Foreground = _secondary });
        overlay.Children.Add(hint);

        var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        badge.Children.Add(new TextBlock { Text = "From", FontSize = 9.5, Foreground = _secondary });
        _sourceNames.FontSize = 9.5;
        badge.Children.Add(_sourceNames);
        overlay.Children.Add(new Border
        {
            Child = badge, Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            Background = Ink(Fade(_windowInk, 0.85)), BorderBrush = Ink(Fade(_primaryInk, 0.08)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        });

        var strip = new Grid { ColumnSpacing = 12 };
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        state.Children.Add(_statusDot);
        state.Children.Add(_statusText);
        strip.Children.Add(state);
        var gauges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        gauges.Children.Add(_corrGauge.Root);
        gauges.Children.Add(_centreGauge.Root);
        Grid.SetColumn(gauges, 1);
        strip.Children.Add(gauges);
        var stripFrame = new Border
        {
            Child = strip, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Background = Ink(Fade(_windowInk, 0.85)), BorderBrush = Ink(Fade(_primaryInk, 0.08)), MinHeight = 28,
        };
        Grid.SetRow(stripFrame, 2);
        overlay.Children.Add(stripFrame);
        return overlay;
    }

    /// <summary>Room geometry: the listener a little above the middle, the
    /// speakers on an ellipse around it.</summary>
    private readonly record struct RoomGeo(Vector2 Size)
    {
        public Vector2 Centre => new(Size.X / 2, Size.Y * 0.46f);
        public float Rx => Math.Min(Size.X * 0.38f, 230);
        public float Ry => Size.Y * 0.355f;
        public Vector2 Point(int g, float scale = 1)
        {
            double a = GenAngles[g] * Math.PI / 180;
            return new Vector2(Centre.X + Rx * scale * (float)Math.Sin(a), Centre.Y - Ry * scale * (float)Math.Cos(a));
        }
    }

    private void PlaceSpeakers()
    {
        var geo = new RoomGeo(new Vector2((float)_speakerLayer.ActualWidth, (float)_speakerLayer.ActualHeight));
        for (int g = 0; g < Upmix.NumGen; g++)
        {
            var p = geo.Point(g);
            Canvas.SetLeft(_speakerButtons[g], p.X - 18);
            Canvas.SetTop(_speakerButtons[g], p.Y - 20);
            bool below = Math.Cos(GenAngles[g] * Math.PI / 180) > -0.3;
            Canvas.SetLeft(_speakerLabels[g], p.X - 120);
            Canvas.SetTop(_speakerLabels[g], p.Y + (below ? 36 : -36) - 22);
        }
    }

    /// <summary>The live profile: the one on screen is the one running.</summary>
    private bool Live => _vm.UpmixStatus is { Active: true } s && s.ActiveProfile == _selected;

    /// <summary>Live level, 0 (-50 dBFS or below) to 1 (0 dBFS); 0 while not running.</summary>
    private float Level(int g)
    {
        if (!Live || _vm.UpmixStatus is not { } s || g >= s.GenPeak.Length) return 0;
        double db = 20 * Math.Log10(Math.Max(s.GenPeak[g], 1e-5));
        return (float)Math.Clamp((db + 50) / 50, 0, 1);
    }

    private void DrawRoom(CanvasDrawingSession ds, Vector2 size)
    {
        if (size.X < 40 || size.Y < 40 || !_vm.UpmixSupported) return;
        var g = new RoomGeo(size);
        var profile = Profile;

        // Range rings around the listener and a faint spoke to each place.
        foreach (float f in new[] { 0.38f, 0.69f, 1f })
        {
            if (f == 1)
            {
                using var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 3f, 4f } };
                ds.DrawEllipse(g.Centre, g.Rx * f, g.Ry * f, Fade(_primaryInk, 0.09), 1, dash);
            }
            else ds.DrawEllipse(g.Centre, g.Rx * f, g.Ry * f, Fade(_primaryInk, 0.05), 1);
        }
        for (int gen = 0; gen < Upmix.NumGen; gen++)
            ds.DrawLine(g.Point(gen, 0.18f), g.Point(gen, 0.9f), Fade(_primaryInk, 0.04), 1);

        // Beams from each assigned speaker to the listener.
        for (int gen = 0; gen < Upmix.NumGen; gen++)
        {
            if (profile.Routes[gen].OutMask == 0 || GenSilent(gen, profile)) continue;
            Vector2 s = g.Point(gen, 0.9f), h = g.Centre;
            var d = h - s;
            float len = Math.Max(1, d.Length());
            var perp = new Vector2(-d.Y / len, d.X / len);
            using var pb = new CanvasPathBuilder(ds);
            pb.BeginFigure(s + perp * 13);
            pb.AddLine(h + perp * 3);
            pb.AddLine(h - perp * 3);
            pb.AddLine(s - perp * 13);
            pb.EndFigure(CanvasFigureLoop.Closed);
            using var beam = CanvasGeometry.CreatePath(pb);
            double a = 0.16 + 0.42 * Level(gen);
            using var brush = new CanvasLinearGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0, Color = Fade(GenColors[gen], a) },
                new CanvasGradientStop { Position = 1, Color = Fade(GenColors[gen], 0) },
            }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { StartPoint = s, EndPoint = h };
            ds.FillGeometry(beam, brush);
        }

        DrawListener(ds, g.Centre);

        var status = _vm.UpmixStatus;
        for (int gen = 0; gen < Upmix.NumGen; gen++)
        {
            bool clip = Live && status != null && (status.GenClip & (1 << gen)) != 0;
            DrawSpeaker(ds, g.Point(gen), gen, profile.Routes[gen].OutMask != 0, GenSilent(gen, profile), Level(gen), clip);
        }
    }

    /// <summary>The listener from above: a soft halo, ears, and a nose pointing ahead.</summary>
    private void DrawListener(CanvasDrawingSession ds, Vector2 h)
    {
        using (var halo = new CanvasRadialGradientBrush(ds, new[]
               {
                   new CanvasGradientStop { Position = 0, Color = Fade(_accent, 0.22) },
                   new CanvasGradientStop { Position = 1, Color = Fade(_accent, 0) },
               }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { Center = h, RadiusX = 46, RadiusY = 46 })
            ds.FillEllipse(h, 46, 46, halo);
        using (var skin = new CanvasLinearGradientBrush(ds, Fade(_primaryInk, 0.80), Fade(_primaryInk, 0.55))
               { StartPoint = new Vector2(h.X, h.Y - 16), EndPoint = new Vector2(h.X, h.Y + 16) })
        {
            ds.FillEllipse(new Vector2(h.X - 13.5f, h.Y), 3.5f, 5.5f, skin);
            ds.FillEllipse(new Vector2(h.X + 13.5f, h.Y), 3.5f, 5.5f, skin);
            ds.FillEllipse(new Vector2(h.X, h.Y + 1.5f), 13, 15, Color.FromArgb(60, 0, 0, 0));
            ds.FillEllipse(h, 13, 15, skin);
        }
        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(h.X - 4, h.Y - 13);
        pb.AddLine(h.X, h.Y - 20);
        pb.AddLine(h.X + 4, h.Y - 13);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var nose = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(nose, Fade(_primaryInk, 0.75));
    }

    /// <summary>A cabinet seen from above, its baffle facing the listener. Lit
    /// and shaded when assigned, a dashed outline when not; a glow follows the
    /// live level and a red dot marks a clip.</summary>
    private void DrawSpeaker(CanvasDrawingSession ds, Vector2 c, int gen, bool routed, bool silent, float glow, bool clip)
    {
        var color = GenColors[gen];
        if (routed && !silent)
        {
            float r = 22 + 14 * glow;
            using var halo = new CanvasRadialGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0, Color = Fade(color, 0.30 + 0.45 * glow) },
                new CanvasGradientStop { Position = 4 / r, Color = Fade(color, 0.30 + 0.45 * glow) },
                new CanvasGradientStop { Position = 1, Color = Fade(color, 0) },
            }, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Straight) { Center = c, RadiusX = r, RadiusY = r };
            ds.FillCircle(c, r, halo);
        }

        var saved = ds.Transform;
        // The cabinet turns to face the listener: local +y points at it.
        ds.Transform = Matrix3x2.CreateRotation(Rad(GenAngles[gen])) * Matrix3x2.CreateTranslation(c) * saved;
        if (routed)
        {
            double k = silent ? 0.55 : 1;
            ds.FillRoundedRectangle(-12, -12, 24, 28, 5, 5, Fade(Color.FromArgb(255, 0, 0, 0), 0.30 * k));
            using (var body = new CanvasLinearGradientBrush(ds, Fade(Color.FromArgb(255, 117, 117, 117), k), Fade(Color.FromArgb(255, 51, 51, 51), k))
                   { StartPoint = new Vector2(-12, -14), EndPoint = new Vector2(12, 14) })
                ds.FillRoundedRectangle(-12, -14, 24, 28, 5, 5, body);
            ds.DrawRoundedRectangle(-12, -14, 24, 28, 5, 5, Fade(Color.FromArgb(255, 255, 255, 255), 0.18 * k), 0.8f);
            ds.FillRoundedRectangle(-12, 9, 24, 5, 2, 2, Fade(silent ? _secondaryInk : color, k));
        }
        else
        {
            ds.FillRoundedRectangle(-12, -14, 24, 28, 5, 5, Fade(color, 0.06));
            using var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 3f / 1.1f, 2.5f / 1.1f } };
            ds.DrawRoundedRectangle(-12, -14, 24, 28, 5, 5, Fade(color, 0.55), 1.1f, dash);
        }
        ds.Transform = saved;

        if (!routed)
        {
            using var round = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
            var plus = Fade(color, 0.85);
            ds.DrawLine(c.X - 4, c.Y, c.X + 4, c.Y, plus, 2, round);
            ds.DrawLine(c.X, c.Y - 4, c.X, c.Y + 4, plus, 2, round);
        }
        if (clip)
        {
            var dot = new Vector2(c.X + 13, c.Y - 14);
            ds.FillCircle(dot, 6, Color.FromArgb(90, 255, 59, 48));
            ds.FillCircle(dot, 3.5f, Color.FromArgb(255, 255, 59, 48));
        }
    }

    private string OutputsLabel(ushort mask)
    {
        int n = OutputCount;
        var outs = Enumerable.Range(0, n).Where(o => (mask & (1 << o)) != 0).ToList();
        if (outs.Count == 0) return "Not used";
        if (outs.Count > 2) return "Outputs " + string.Join(",", outs.Select(o => (o + 1).ToString()));
        return string.Join(" + ", outs.Select(o => $"{o + 1} {OutputName(o)}"));
    }

    // ── Route editor ──

    /// <summary>The popover for one speaker: which outputs play it, its trim
    /// and polarity. Built once; opening it for a speaker fills it in.</summary>
    private void BuildRouteEditor()
    {
        var root = new StackPanel { Spacing = 12, Width = 310 };

        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(_editDot);
        Grid.SetColumn(_editName, 1);
        head.Children.Add(_editName);
        Grid.SetColumn(_editNotUsed, 2);
        head.Children.Add(_editNotUsed);
        _editNotUsed.Click += (_, _) => { if (_editGen is { } g) _vm.SetUpmixRoute(_selected, g, default); };
        root.Children.Add(head);

        _editHelp.Foreground = _secondary;
        root.Children.Add(_editHelp);

        var plays = new StackPanel { Spacing = 6 };
        plays.Children.Add(new TextBlock { Text = "PLAYS ON", FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = _secondary });
        for (int c = 0; c < 3; c++) _editChips.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int o = 0; o < 16; o++)
        {
            int output = o;
            if (o % 3 == 0) _editChips.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var number = new TextBlock { Text = (o + 1).ToString(), FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Width = 14, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { FontSize = 10, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            stack.Children.Add(number);
            stack.Children.Add(name);
            var b = FlatButton(stack);
            b.Height = 24;
            b.Padding = new Thickness(7, 0, 7, 0);
            b.CornerRadius = new CornerRadius(6);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Click += (_, _) =>
            {
                if (_editGen is not { } g) return;
                var r = Profile.Routes[g];
                _vm.SetUpmixRoute(_selected, g, r with { OutMask = (ushort)(r.OutMask ^ (1 << output)) });
            };
            Grid.SetRow(b, o / 3);
            Grid.SetColumn(b, o % 3);
            _editChips.Children.Add(b);
            _chips.Add((b, number, name));
        }
        plays.Children.Add(_editChips);
        root.Children.Add(plays);

        var trim = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        trim.Children.Add(new TextBlock { Text = "Trim", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center });
        trim.Children.Add(_editTrim);
        trim.Children.Add(new TextBlock { Text = "dB", FontSize = 11, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        ToolTipService.SetToolTip(trim, "0.5 dB steps, -40 to +6 dB");
        _editTrim.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; CommitTrim(); }
            else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; RefreshEditor(); }
        };
        _editTrim.LostFocus += (_, _) => CommitTrim();
        _editTrim.PointerWheelChanged += (_, e) =>
        {
            if (_editGen is not { } g || !_editTrim.IsEnabled) return;
            e.Handled = true;
            int delta = e.GetCurrentPoint(_editTrim).Properties.MouseWheelDelta;
            var r = Profile.Routes[g];
            int q = Math.Clamp(r.TrimQ1 + (delta > 0 ? 1 : -1), UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1);
            if (q != r.TrimQ1) _vm.SetUpmixRoute(_selected, g, r with { TrimQ1 = q });
        };
        _editTrimRow.Children.Add(trim);
        _editInvert.Checked += (_, _) => SetInvert(true);
        _editInvert.Unchecked += (_, _) => SetInvert(false);
        _editTrimRow.Children.Add(_editInvert);
        root.Children.Add(_editTrimRow);

        root.Children.Add(Rule());
        _editNote.Foreground = _secondary;
        root.Children.Add(_editNote);

        _routeFlyout.Content = root;
        _routeFlyout.Closed += (_, _) => _editGen = null;
    }

    private void OpenRouteEditor(int g)
    {
        _editGen = g;
        RefreshEditor();
        bool below = Math.Cos(GenAngles[g] * Math.PI / 180) > -0.3;
        _routeFlyout.ShowAt(_speakerButtons[g], new FlyoutShowOptions
        {
            Placement = below ? FlyoutPlacementMode.Bottom : FlyoutPlacementMode.Top,
        });
    }

    private void SetInvert(bool on)
    {
        if (_updating || _editGen is not { } g) return;
        var r = Profile.Routes[g];
        if (r.Invert != on) _vm.SetUpmixRoute(_selected, g, r with { Invert = on });
    }

    private static string FormatTrim(float db)
    {
        var s = db.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);
        return s;
    }

    private void CommitTrim()
    {
        if (_editGen is not { } g) return;
        var text = _editTrim.Text.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (text == _editTrimShown) return;
        var r = Profile.Routes[g];
        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float db))
        {
            int q = UpmixRoute.Q1FromDb(db);
            if (q != r.TrimQ1) { _vm.SetUpmixRoute(_selected, g, r with { TrimQ1 = q }); return; }
        }
        RefreshEditor();
    }

    private void RefreshEditor()
    {
        if (_editGen is not { } g) return;
        var p = Profile;
        var r = p.Routes[g];
        bool silent = GenSilent(g, p);
        _updating = true;
        _editDot.Fill = Ink(GenColors[g]);
        _editName.Text = Upmix.GenNames[g];
        _editNotUsed.Visibility = r.OutMask != 0 ? Visibility.Visible : Visibility.Collapsed;
        _editHelp.Text = GenHelp(g);

        int n = OutputCount;
        for (int o = 0; o < _chips.Count; o++)
        {
            var (b, number, name) = _chips[o];
            b.Visibility = o < n ? Visibility.Visible : Visibility.Collapsed;
            if (o >= n) continue;
            bool on = (r.OutMask & (1 << o)) != 0;
            bool enabled = _vm.IsOutputEnabled(o);
            name.Text = OutputName(o);
            var ink = Ink(on ? Colors.White : Fade(_primaryInk, enabled ? 0.75 : 0.4));
            number.Foreground = ink;
            name.Foreground = ink;
            b.Background = Ink(on ? GenColors[g] : Color.FromArgb(26, 128, 128, 128));
            b.BorderBrush = Ink(on ? Colors.Transparent : Fade(_primaryInk, 0.08));
            ToolTipService.SetToolTip(b, enabled ? OutputName(o) : $"{OutputName(o)} is disabled in the Matrix Mixer");
            b.IsEnabled = Connected;
        }

        bool routed = r.OutMask != 0;
        _editTrimRow.Opacity = routed ? 1 : 0.5;
        _editTrim.IsEnabled = _editInvert.IsEnabled = routed && Connected;
        if (_editTrim.FocusState == FocusState.Unfocused)
        {
            _editTrimShown = FormatTrim(r.TrimDb);
            _editTrim.Text = _editTrimShown;
        }
        _editInvert.IsChecked = r.Invert;
        var (a, bName) = SourceNames(p);
        _editNote.Text = $"On these outputs this speaker replaces {a} and {bName} from the matrix; the matrix's other feeds still mix in. Leave those crosspoints in place: the output falls back to them whenever the upmixer is idle.{(silent ? " Its engine is off, so it is silent for now." : "")}";
        _updating = false;
    }

    // ── Input ──

    private FrameworkElement BuildInputSection()
    {
        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(SectionTitle("INPUT"));
        var pickers = new Grid { ColumnSpacing = 10 };
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickers.Children.Add(SourcePicker("Source A", _sourceA, ch => _vm.SetUpmixSourceA(_selected, ch)));
        var b = SourcePicker("Source B", _sourceB, ch => _vm.SetUpmixSourceB(_selected, ch));
        Grid.SetColumn(b, 1);
        pickers.Children.Add(b);
        section.Children.Add(pickers);

        var counts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        counts.Children.Add(new TextBlock { Text = "Runs on", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Width = 56, VerticalAlignment = VerticalAlignment.Center });
        for (int k = 0; k < 4; k++)
        {
            int bit = k;
            var chip = new Button
            {
                Content = (2 * (k + 1)).ToString(), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Width = 34, Height = 22, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            };
            chip.Click += (_, _) => _vm.SetUpmixActiveCounts(_selected, (byte)(Profile.ActiveCounts ^ (1 << bit)));
            ToolTipService.SetToolTip(chip, $"Run this profile while the active input has {2 * (k + 1)} channels. A stereo-to-surround profile should run on 2 only, so a real 5.1 stream keeps its own centre and surrounds.");
            _countChips[k] = chip;
            counts.Children.Add(chip);
        }
        counts.Children.Add(new TextBlock { Text = "ch input", FontSize = 10, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        section.Children.Add(counts);
        return section;
    }

    private FrameworkElement SourcePicker(string title, ComboBox box, Action<int> set)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = _secondary });
        for (int i = 0; i < InputCount; i++) box.Items.Add(new ComboBoxItem());
        box.SelectionChanged += (_, _) => { if (!_updating && box.SelectedIndex >= 0) set(box.SelectedIndex); };
        stack.Children.Add(box);
        return stack;
    }

    /// <summary>Inputs a source can name: every matrix input of the RP2350.</summary>
    private static int InputCount => Math.Min(8, Channel.AllInputs.Count);

    /// <summary>The input's name. The firmware's S/PDIF defaults alternate
    /// "SPDIF L" / "SPDIF R" across every input, which reads wrong once a
    /// decoded 5.1 stream fills inputs 1-6: those defaults are relabelled with
    /// the decoded channel; a name the user chose is kept (as the macOS
    /// Console's inputChannelName).</summary>
    private string InputName(int ch)
    {
        if (ch < 0 || ch >= Channel.AllInputs.Count) return $"USB {ch + 1}";
        var stored = _vm.GetChannelName(Channel.AllInputs[ch]);
        if (!_vm.SpdifDecodeActive || ch >= BitstreamDecode.DecodedInputChannels) return stored;
        if (!(stored.EndsWith(" L") || stored.EndsWith(" R"))) return stored;
        var prefix = stored[..^2];
        var parts = prefix.Split(' ');
        bool isDefault = prefix == "SPDIF"
            || (parts.Length == 2 && parts[0] == "SPDIF" && int.TryParse(parts[1], out int n) && n is >= 2 and <= 4);
        return isDefault ? $"{prefix} {BitstreamDecode.DecodedChannelLabels[ch]}" : stored;
    }

    private (string A, string B) SourceNames(UpmixProfile p) => (InputName(p.SrcA), InputName(p.SrcB));

    private int OutputCount
    {
        get
        {
            int n = _vm.ActiveOutputs.Count;
            int device = _vm.NumOutputChannels;
            return Math.Min(device > 0 ? Math.Min(n, device) : n, 16);
        }
    }

    private string OutputName(int o)
    {
        var outs = _vm.ActiveOutputs;
        return o < outs.Count ? _vm.GetChannelName(outs[o]) : $"Out {o + 1}";
    }

    // ── Engines ──

    private FrameworkElement BuildEngineSection()
    {
        var section = new StackPanel { Spacing = 12 };
        var tabs = new Grid { ColumnSpacing = 6 };
        tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabs.Children.Add(EngineTab(0, "Centre", GenColors[Upmix.GenC]));
        var amb = EngineTab(1, "Ambience", GenColors[Upmix.GenSA]);
        Grid.SetColumn(amb, 1);
        tabs.Children.Add(amb);
        section.Children.Add(tabs);

        // Centre
        _centreControls.Children.Add(_centreMode);
        _centreControls.Children.Add(_centreBlurb);
        _centreControls.Children.Add(_strength);
        _centreControls.Children.Add(_width);
        _centreControls.Children.Add(_presence);
        // Logician-only controls, a pair of compact columns so the tab stays
        // short; dimmed in the other modes rather than hidden, so the panel
        // keeps its height.
        var steering = new StackPanel { Spacing = 8 };
        steering.Children.Add(SubHeading("STEERING", _steeringMode));
        _steeringRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _steeringRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var c1 = new StackPanel { Spacing = 10 };
        c1.Children.Add(_threshold);
        c1.Children.Add(_attack);
        var c2 = new StackPanel { Spacing = 10 };
        c2.Children.Add(_detHpf);
        c2.Children.Add(_release);
        Grid.SetColumn(c2, 1);
        _steeringRows.Children.Add(c1);
        _steeringRows.Children.Add(c2);
        steering.Children.Add(_steeringRows);
        _centreControls.Children.Add(steering);

        // Ambience
        _ambienceControls.Children.Add(_surroundMode);
        _ambienceControls.Children.Add(_ambienceBlurb);
        _ambienceControls.Children.Add(_delay);
        _ambienceControls.Children.Add(_decorr);
        _ambienceControls.Children.Add(_backOffset);
        _ambienceControls.Children.Add(SubHeading("BAND LIMIT"));
        var band = new Grid { ColumnSpacing = 14 };
        band.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        band.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        band.Children.Add(_hpf);
        Grid.SetColumn(_lpf, 1);
        band.Children.Add(_lpf);
        _ambienceControls.Children.Add(band);

        // Both tabs stay laid out in one cell, so switching neither rebuilds
        // the controls nor changes the window height.
        var both = new Grid();
        both.Children.Add(_centreControls);
        both.Children.Add(_ambienceControls);
        section.Children.Add(both);
        return section;
    }

    private Button EngineTab(int index, string title, Color color)
    {
        var g = new Grid { ColumnSpacing = 6, Padding = new Thickness(10, 0, 10, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Ink(color), VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { Text = title, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        var mode = new TextBlock { FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Foreground = _secondary, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(mode, 2);
        g.Children.Add(mode);
        var b = FlatButton(g);
        b.MinHeight = 28;
        b.CornerRadius = new CornerRadius(7);
        b.Click += (_, _) => { s_engineTab = index; Refresh(); };
        _engineTabs.Add((b, mode));
        return b;
    }

    private static string ModeName(bool adaptive) => adaptive ? "Logician" : "Sinner";

    private static string CentreBlurb(int mode) => mode switch
    {
        CentreOffMode => "No centre channel; Front A and B are the sources unchanged.",
        CentrePassive => "Fixed passive matrix, C = 0.71 (A + B), like a Hafler box or the Schiit Syn.",
        _ => "Steers on correlation: extracts the centre only while A and B agree, so wide material stays wide.",
    };

    private static string AmbienceBlurb(int mode) => mode switch
    {
        SurroundOffMode => "No ambience; the side and back speakers are silent.",
        SurroundPassive => "Fixed difference signal (A - B), delayed and band-limited: the classic passive surround.",
        _ => "A Pro Logic II-style decoder steers the ambience between the sides as the mix moves.",
    };

    // ── Warnings ──

    private FrameworkElement BuildWarnings()
    {
        for (int i = 0; i < _warningRows.Length; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Visibility = Visibility.Collapsed };
            row.Children.Add(new FontIcon { Glyph = "", FontSize = 9, Foreground = Ink(Orange), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) });
            var text = new TextBlock { FontSize = 9, TextWrapping = TextWrapping.Wrap, MaxWidth = 330 };
            row.Children.Add(text);
            _warnings.Children.Add(row);
            _warningRows[i] = (row, text);
        }
        return _warnings;
    }

    private void SetWarning(int i, string? text)
    {
        var (row, block) = _warningRows[i];
        row.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        block.Text = text ?? "";
    }

    private void RefreshWarnings(UpmixProfile p)
    {
        int n = OutputCount;
        var disabledTargets = Enumerable.Range(0, n).Where(o => (p.RoutedMask & (1 << o)) != 0 && !_vm.IsOutputEnabled(o)).ToList();
        var silentRouted = Enumerable.Range(0, Upmix.NumGen).Where(g => p.Routes[g].OutMask != 0 && GenSilent(g, p)).ToList();
        var profiles = _vm.UpmixProfiles;

        SetWarning(0, p.SrcA == p.SrcB ? "Both sources are the same channel, so everything reads as centre." : null);
        SetWarning(1, p.Enabled && p.ActiveCounts == 0 ? "No input channel count is selected, so this profile never runs." : null);
        SetWarning(2, _vm.UpmixCountsOverlap
            ? $"Both profiles serve {UpmixRules.CountsText((byte)(profiles[0].ActiveCounts & profiles[1].ActiveCounts))} input; profile 1 wins there."
            : null);
        SetWarning(3, silentRouted.Count == 0 ? null
            : $"{string.Join(", ", silentRouted.Select(g => Upmix.GenNames[g]))} {(silentRouted.Count > 1 ? "are" : "is")} assigned but silent while {(silentRouted.Contains(Upmix.GenC) && silentRouted.Count == 1 ? "the centre" : "its")} engine is off.");
        SetWarning(4, disabledTargets.Count == 0 ? null
            : $"Output {string.Join(", ", disabledTargets.Select(o => (o + 1).ToString()))} {(disabledTargets.Count > 1 ? "are" : "is")} disabled in the Matrix Mixer, so the speaker stays silent there.");
    }

    // ── Sync ──

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.UpmixStatus):
                DispatcherQueue.TryEnqueue(RefreshStatus);
                break;
            case MainViewModel.UpmixProfilesProperty:
            case nameof(MainViewModel.UpmixSupported):
            case nameof(MainViewModel.UpmixRunningProfile):
            case nameof(MainViewModel.UpmixCountsOverlap):
            case nameof(MainViewModel.IsDeviceConnected):
            case nameof(MainViewModel.ActiveInputChannelCount):
            case nameof(MainViewModel.SpdifDecodeActive):
                QueueRefresh();
                break;
        }
    }

    private void OnChannelNameChanged(int _) => QueueRefresh();
    private void OnOutputEnabledChanged(int _, bool __) => QueueRefresh();
    private void OnActiveOutputsChanged(object? sender, EventArgs e) => QueueRefresh();

    /// <summary>One refresh for a burst of notifications (a profile publish raises several).</summary>
    /// <summary>Set on close: callbacks queued before it must not touch the torn-down UI.</summary>
    private bool _closed;

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            if (!_closed) Refresh();
        });
    }

    private void Refresh()
    {
        bool connected = Connected, supported = _vm.UpmixSupported;
        var p = Profile;
        _updating = true;
        _enable.IsOn = p.Enabled;
        _enable.IsEnabled = connected && supported;
        ToolTipService.SetToolTip(_enable, $"Turn profile {_selected + 1} on or off");
        _profileTabs.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        _updating = false;

        if (!supported)
        {
            _routeFlyout.Hide();
            _unsupported ??= UnsupportedNote();
            if (!ReferenceEquals(_bodyHost.Content, _unsupported)) _bodyHost.Content = _unsupported;
            return;
        }
        _body ??= BuildBody();
        if (!ReferenceEquals(_bodyHost.Content, _body)) _bodyHost.Content = _body;

        _updating = true;

        // Layout
        int current = Array.FindIndex(UpmixTemplate.All, t => t.Matches(p));
        _customLabel.Visibility = current < 0 && p.RoutedMask != 0 ? Visibility.Visible : Visibility.Collapsed;
        _clear.IsEnabled = connected && p.RoutedMask != 0;
        for (int i = 0; i < _cards.Count; i++)
        {
            var (b, name) = _cards[i];
            bool on = current == i;
            b.Background = Ink(on ? _accent : Color.FromArgb(20, 128, 128, 128));
            b.BorderBrush = Ink(on ? Colors.Transparent : Fade(_primaryInk, 0.08));
            name.Foreground = Ink(on ? Colors.White : _primaryInk);
            b.IsEnabled = connected;
        }

        // Room labels
        var (srcA, srcB) = SourceNames(p);
        _sourceNames.Text = $"{srcA} + {srcB}";
        for (int g = 0; g < Upmix.NumGen; g++)
        {
            var r = p.Routes[g];
            bool routed = r.OutMask != 0, silent = GenSilent(g, p);
            var color = GenColors[g];
            _labelNames[g].Foreground = routed ? Ink(color) : _secondary;
            _labelInvert[g].Visibility = r.Invert ? Visibility.Visible : Visibility.Collapsed;
            _labelTrim[g].Visibility = r.TrimQ1 != 0 && routed ? Visibility.Visible : Visibility.Collapsed;
            _labelTrim[g].Text = r.TrimDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);
            _labelOutputs[g].Text = silent && routed ? "Engine off" : OutputsLabel(r.OutMask);
            _labelOutputs[g].Foreground = routed && !silent ? Ink(Fade(_primaryInk, 0.75)) : _secondary;
            _labelFrames[g].BorderBrush = Ink(routed ? Fade(color, 0.45) : Fade(_primaryInk, 0.08));
            _speakerButtons[g].IsEnabled = connected;
        }
        if (!connected) _routeFlyout.Hide();

        // Input
        for (int i = 0; i < InputCount; i++)
        {
            var text = $"{i + 1}: {InputName(i)}";
            if (_sourceA.Items[i] is ComboBoxItem a && (a.Content as string) != text) a.Content = text;
            if (_sourceB.Items[i] is ComboBoxItem b && (b.Content as string) != text) b.Content = text;
        }
        _sourceA.SelectedIndex = p.SrcA < InputCount ? p.SrcA : -1;
        _sourceB.SelectedIndex = p.SrcB < InputCount ? p.SrcB : -1;
        _sourceA.IsEnabled = _sourceB.IsEnabled = connected;
        for (int k = 0; k < 4; k++)
        {
            bool on = (p.ActiveCounts & (1 << k)) != 0;
            var chip = _countChips[k];
            chip.Background = Ink(on ? _accent : Color.FromArgb(31, 128, 128, 128));
            chip.BorderBrush = Ink(on ? Colors.Transparent : Fade(_primaryInk, 0.08));
            chip.Foreground = Ink(on ? Colors.White : Fade(_primaryInk, 0.6));
            chip.IsEnabled = connected;
        }

        // Engines
        bool centreOn = p.CenterMode != CentreOffMode, adaptive = p.CenterMode == CentreAdaptive;
        bool surroundOn = p.SurroundMode != SurroundOffMode;
        bool backRouted = (p.Routes[Upmix.GenBA].OutMask | p.Routes[Upmix.GenBB].OutMask) != 0;
        int tab = s_engineTab;
        for (int i = 0; i < _engineTabs.Count; i++) StyleTab(_engineTabs[i].Button, tab == i);
        _engineTabs[0].Mode.Text = centreOn ? ModeName(adaptive) : "Off";
        _engineTabs[1].Mode.Text = surroundOn ? ModeName(p.SurroundMode == SurroundAdaptive) : "Off";
        ShowTab(_centreControls, tab == 0);
        ShowTab(_ambienceControls, tab == 1);

        _centreMode.Selected = Array.IndexOf(CentreWire, p.CenterMode) is var c and >= 0 ? c : 2;
        _centreMode.IsEnabled = connected && tab == 0;
        _centreBlurb.Text = CentreBlurb(p.CenterMode);
        SetRow(_strength, p.StrengthPct, centreOn, tab == 0);
        SetRow(_width, p.CenterWidthPct, centreOn, tab == 0);
        SetRow(_presence, p.PresenceDb, centreOn, tab == 0);
        _steeringMode.Text = adaptive ? "Logician" : "Logician only";
        _steeringRows.Opacity = adaptive ? 1 : 0.45;
        SetRow(_threshold, p.ThresholdPct, adaptive, tab == 0);
        SetRow(_attack, p.AttackMs, adaptive, tab == 0);
        SetRow(_detHpf, p.DetectorHpfHz, adaptive, tab == 0);
        SetRow(_release, p.ReleaseMs, adaptive, tab == 0);

        _surroundMode.Selected = Math.Clamp(p.SurroundMode, 0, 2);
        _surroundMode.IsEnabled = connected && tab == 1;
        _ambienceBlurb.Text = AmbienceBlurb(p.SurroundMode);
        SetRow(_delay, p.SurroundDelayMs, surroundOn, tab == 1);
        SetRow(_decorr, p.DecorrPct, surroundOn, tab == 1);
        SetRow(_backOffset, p.BackOffsetMs, surroundOn && backRouted, tab == 1);
        SetRow(_hpf, p.SurroundHpfHz, surroundOn, tab == 1);
        SetRow(_lpf, p.SurroundLpfHz, surroundOn, tab == 1);
        RefreshWarnings(p);
        _updating = false;

        RefreshEditor();
        RefreshStatus();
    }

    /// <summary>Shows one of the two same-slot tabs while keeping both laid out.</summary>
    private static void ShowTab(FrameworkElement panel, bool shown)
    {
        panel.Opacity = shown ? 1 : 0;
        panel.IsHitTestVisible = shown;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(panel,
            shown ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }

    private void SetRow(ParameterRow row, float value, bool enabled, bool tabShown)
    {
        row.Value = value;
        // A row on the hidden tab is disabled too, so Tab never lands in it.
        row.IsEnabled = Connected && enabled && tabShown;
        row.Opacity = enabled ? 1 : 0.5;
    }

    /// <summary>Telemetry: the profile tab dots, the room's levels and clip
    /// marks, and the status strip.</summary>
    private void RefreshStatus()
    {
        if (_closed) return;
        var s = _vm.UpmixStatus;
        bool connected = Connected;
        bool active = connected && s is { Active: true };
        var profiles = _vm.UpmixProfiles;

        for (int p = 0; p < _profileTabParts.Count; p++)
        {
            var (b, dot, sub) = _profileTabParts[p];
            var pr = profiles[p];
            bool running = active && s!.ActiveProfile == p;
            dot.Fill = Ink(running ? Green : pr.Enabled ? _accent : Fade(_secondaryInk, 0.4));
            sub.Text = pr.Enabled ? UpmixRules.CountsText(pr.ActiveCounts) + " input" : "Off";
            StyleTab(b, _selected == p);
        }
        if (_body == null || !ReferenceEquals(_bodyHost.Content, _body)) return;

        bool live = active && s!.ActiveProfile == _selected;
        _statusText.Text = StatusText(s, connected);
        _statusText.Foreground = active ? (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"] : _secondary;
        _statusDot.Fill = Ink(!connected ? _secondaryInk : live ? Green : active ? _accent : Orange);

        float corr = s?.Correlation ?? 0;
        _corrGauge.Set((corr + 1) / 2, corr.ToString("+0.00;-0.00;+0.00", CultureInfo.InvariantCulture), active);
        float cg = s?.CenterGain ?? 0;
        _centreGauge.Set(cg, $"{cg * 100:0}%", live && Profile.CenterMode != CentreOffMode);
        _roomCanvas.Invalidate();
    }

    private string StatusText(UpmixStatus? s, bool connected)
    {
        if (!connected) return "No device connected";
        if (s is { Active: true, ActiveProfile: { } p })
            return p == _selected ? "Running" : $"Profile {p + 1} is running";
        return (s?.ParkedReason ?? Upmix.ParkedDisabled) switch
        {
            Upmix.ParkedDisabled => "Idle: both profiles are off",
            Upmix.ParkedNoProfile => $"Idle: no profile serves {_vm.ActiveInputChannelCount}-channel input",
            Upmix.ParkedRateTooHigh => "Idle: sample rate above 48 kHz",
            Upmix.ParkedNoSource => "Idle: a source channel is not in the input",
            Upmix.ParkedFading => "Fading out",
            Upmix.ParkedNothingRouted => "Idle: no speaker is assigned",
            _ => "Idle",
        };
    }

    /// <summary>A labelled telemetry bar with its reading, for the status strip.</summary>
    private sealed class MiniGauge
    {
        public StackPanel Root { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
        private readonly Border _fill;
        private readonly TextBlock _reading;

        public MiniGauge(string label, Color color, Brush secondary)
        {
            Root.Children.Add(new TextBlock { Text = label, FontSize = 9, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center });
            var track = new Grid { Width = 54, Height = 5, VerticalAlignment = VerticalAlignment.Center };
            track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(Color.FromArgb(46, 128, 128, 128)) });
            _fill = new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(color), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            track.Children.Add(_fill);
            Root.Children.Add(track);
            _reading = new TextBlock
            {
                FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Medium, FontFamily = new FontFamily("Cascadia Code, Consolas"),
                Foreground = secondary, Width = 36, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            };
            Root.Children.Add(_reading);
        }

        public void Set(float value, string reading, bool shown)
        {
            Root.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            _fill.Width = Math.Clamp(value, 0, 1) * 54;
            _reading.Text = reading;
        }
    }
}
