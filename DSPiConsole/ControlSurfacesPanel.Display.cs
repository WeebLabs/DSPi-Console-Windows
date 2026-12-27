using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Settings;
using Microsoft.UI.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// The I2C display component (firmware caps v10; control_surfaces_display_spec).
/// A panel is a container binding like the IR receiver — SDA, SCL, a model and an
/// address — and everything it shows lives apart from it: one device-global
/// config record and a table of pages, each page a {noun, channels} drawn from the
/// same noun table the bindings use.
///
/// <para>
/// The whole card applies as it is edited. The wiring fields are each valid
/// alone - any model, pair and address make a lawful binding - so there is no
/// batch for an Apply button to hold together, and the config and page halves
/// were live already. A refused edit stays on the card with the reason stated;
/// a page still waiting for a channel is held here until it has one.
/// </para>
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    // The slot whose card is currently hosting the display sections, and the
    // panel those sections live in — so a live edit can refill them in place
    // instead of rebuilding the whole card body under the user's cursor.
    private int _displaySlot = -1;
    private StackPanel? _displayHost;
    private TextBlock? _displayStateLabel;
    private TextBlock? _displayStateDetail;
    private Ellipse? _displayStateDot;

    // The live half is split so an edit repaints only what it changed. The config
    // rows change shape with the config (a cycle mode swaps the page picker for a
    // dwell) and no page row depends on any of them; the page rows change only
    // when a page does. Rebuilding the lot on every write flashed every checkbox
    // in the list, and the panel's own cycling did it once a dwell.
    private StackPanel? _displayCfgHost;
    private StackPanel? _displayPagesHost;
    private StackPanel? _displayPagesList;
    private TextBlock? _displayWarning;
    private ComboBox? _displayHomePageCombo;
    private readonly Dictionary<int, FrameworkElement> _displayPageRows = new();
    /// <summary>Each page row's number, bold and accented while that page is on
    /// the panel.</summary>
    private readonly Dictionary<int, TextBlock> _displayPageMarkers = new();
    /// <summary>Column widths shared by the page table's header and rows, so
    /// the bare checkboxes sit under their titles.</summary>
    private const double PageNumberWidth = 18, PageTitleWidth = 150, PageOptionWidth = 40, PageRemoveWidth = 30;
    /// <summary>Each page's own title, on the pages that draw one.</summary>
    private readonly Dictionary<int, TextBox> _displayPageTitles = new();

    // A display write blocks on the device's deferred-apply poll, and the view
    // model serializes them anyway (the config and page 0 share a poll key). Count
    // them rather than dropping an edit made while one is in flight: the rows are
    // refilled once, when the last write lands, so nothing rebuilds under a picker
    // the user is still using.
    private int _displayWrites;
    private bool DisplayApplying => _displayWrites > 0;
    private bool _displayCfgWritten;

    /// <summary>Pages as last edited, until the device has them: one being written,
    /// or one the device would refuse for want of a channel.</summary>
    private readonly Dictionary<int, CsDisplayPage> _pageDrafts = new();
    private readonly HashSet<int> _pageWriting = new();

    private CsDisplayPage PageAt(int index) =>
        _pageDrafts.TryGetValue(index, out var draft) ? draft : _vm.CsDisplayPages[index];

    // The panel's own live state (which page is up, whether editing is armed) is
    // the one piece of display state the firmware doesn't push a notification
    // for. Poll it only while a display card is actually open.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _displayPoll;
    private const int DisplayPollMs = 1000;

    /// <summary>Drop every handle into a display card that is no longer in the
    /// tree, so a later refresh fills nothing rather than a detached panel.</summary>
    private void ClearDisplayHandles()
    {
        _displaySlot = -1;
        _displayHost = null;
        _displayCfgHost = null;
        _displayPagesHost = null;
        _displayPagesList = null;
        _displayWarning = null;
        _displayHomePageCombo = null;
        _displayStateLabel = null;
        _displayStateDetail = null;
        _displayStateDot = null;
        ClearDisplayPageRows();
    }

    private void ClearDisplayPageRows()
    {
        foreach (int index in _displayPageRows.Keys) _targetViews.Remove(PageKey(index));
        _displayPageRows.Clear();
        _displayPageMarkers.Clear();
        _displayPageTitles.Clear();
    }

    // ── Card body ────────────────────────────────────────────────────────────

    /// <summary>Fill a display card's body: the panel's wiring behind Apply, then
    /// what it shows.</summary>
    private void PopulateDisplayBody(int slot, StackPanel panel)
    {
        _displaySlot = slot;

        // The name row and its divider are already in place: every card body opens
        // with them, whatever the component.
        panel.Children.Add(SectionHeading("Wiring"));
        panel.Children.Add(BuildDisplayModelRow(slot));
        panel.Children.Add(BuildDisplayPinRow(slot));
        panel.Children.Add(BuildDisplayAddressRow(slot));
        panel.Children.Add(BuildDisplayStateRow());

        // Everything below is device-global and applies live, so it is hosted in
        // its own panel that a write can refill on its own.
        var host = new StackPanel { Spacing = 8 };
        _displayHost = host;
        panel.Children.Add(host);
        PopulateDisplayHost();
        UpdateDisplayPoll();
    }

    /// <summary>Build (or rebuild) the whole live-applying half of the display
    /// card. Its three parts refresh independently afterwards — see the field
    /// declarations — so this runs only when the card itself is built.</summary>
    private void PopulateDisplayHost()
    {
        var host = _displayHost;
        if (host == null) return;
        bool wasBuilding = _building;
        _building = true;
        try
        {
            host.Children.Clear();
            // The rows below have no Apply button to carry a refusal, so the last
            // one the device turned down is stated here until the next write. It
            // keeps its place in the tree and hides, so saying it costs no layout.
            _displayWarning = WarningLine("");
            host.Children.Add(_displayWarning);
            _displayCfgHost = new StackPanel { Spacing = 8 };
            host.Children.Add(_displayCfgHost);
            _displayPagesHost = new StackPanel { Spacing = 8 };
            host.Children.Add(_displayPagesHost);
        }
        finally { _building = wasBuilding; }

        RefreshDisplayWarning();
        PopulateDisplayCfgHost();
        PopulateDisplayPagesHost();
    }

    /// <summary>What the panel rests on, how editing is armed, and how it looks.
    /// Refilled on a config write, which is the only thing that changes it.</summary>
    private void PopulateDisplayCfgHost()
    {
        var host = _displayCfgHost;
        if (host == null) return;
        bool wasBuilding = _building;
        _building = true;
        try
        {
            host.Children.Clear();
            _displayHomePageCombo = null;
            var cfg = _vm.CsDisplayCfg;
            _displayCfgShown = cfg.Clone();

            var behavior = new StackPanel { Spacing = 8 };
            behavior.Children.Add(SectionHeading("Behavior"));
            behavior.Children.Add(BuildDisplayModeRow(cfg));
            if (cfg.Mode == CsDisplayMode.Fixed) behavior.Children.Add(BuildDisplayHomePageRow(cfg));
            else
                behavior.Children.Add(BuildDisplaySecondsRow(
                    "Change page every (s)", "How long each page stays up.",
                    cfg.Dwell, CsLimits.DisplayMinDwell,
                    (c, v) => c.Dwell = v));
            behavior.Children.Add(BuildDisplaySecondsRow(
                "Show changes for (s)",
                "How long a setting stays on the display after it changes. Zero never shows changes.",
                cfg.OverlayHold, 0, (c, v) => c.OverlayHold = v));
            if (cfg.OverlayHold > 0)
                behavior.Children.Add(BuildDisplayFlagToggle(
                    CsDisplayCfgFlags.OverlayAny, "Show changes to any setting",
                    "Otherwise only settings that have a page of their own are shown when they change."));

            behavior.Children.Add(BuildDisplaySecondsRow(
                "Turn editing off after (s)",
                "Turns Allow Editing off when nothing has been touched for this long. Zero leaves it on.",
                cfg.EditTimeout, 0, (c, v) => c.EditTimeout = v));
            behavior.Children.Add(BuildDisplayFlagToggle(
                CsDisplayCfgFlags.EditGated, "Only browse pages until Allow Editing is on",
                "Keeps a Browse/Adjust knob or button from changing the value on the display by accident. "
                + "Otherwise it always changes the value."));
            // Gated with nothing able to arm it is a dead end the device cannot
            // refuse — both halves are valid on their own, and the control just
            // browses forever. Only said once a control actually depends on it.
            if (DisplayEditingUnreachable())
                behavior.Children.Add(WarningLine(
                    "Nothing can turn editing on, so a Browse/Adjust control can only browse pages. "
                    + "Set a button or remote key to Allow Editing."));

            var appearance = new StackPanel { Spacing = 8 };
            appearance.Children.Add(SectionHeading("Appearance"));
            appearance.Children.Add(BuildDisplayBrightnessRow(cfg));
            appearance.Children.Add(BuildDisplayAlignRow(
                "Name Alignment", "Horizontal placement of the current page's name.",
                cfg.LabelAlign, (c, a) => c.LabelAlign = a));
            appearance.Children.Add(BuildDisplayAlignRow(
                "Value Alignment", "Horizontal placement of the current page's value.",
                cfg.ValueAlign, (c, a) => c.ValueAlign = a));
            if (_vm.CsDisplayScrollSupported) appearance.Children.Add(BuildDisplayScrollRow(cfg));

            // Side by side rather than stacked: each section is a handful of
            // narrow rows, and one atop the other left the card tall and empty
            // down its right half. Two sections, one column each - the editing
            // rows live under Behavior, which is what they govern.
            var columns = new Grid { ColumnSpacing = 28 };
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(behavior, 0);
            columns.Children.Add(behavior);
            Grid.SetColumn(appearance, 1);
            columns.Children.Add(appearance);
            host.Children.Add(columns);
        }
        finally { _building = wasBuilding; }
    }

    /// <summary>The page list. Refilled only when a page appears or vanishes; a
    /// page edited in place replaces its own row, and the on-screen marker moves
    /// without rebuilding anything at all.</summary>
    private void PopulateDisplayPagesHost()
    {
        var host = _displayPagesHost;
        if (host == null) return;
        bool wasBuilding = _building;
        _building = true;
        try
        {
            host.Children.Clear();
            ClearDisplayPageRows();
            NoteDisplayPagesShown();

            host.Children.Add(SectionHeading("Dashboard Pages",
                $"{ActiveDisplayPages().Count()} of {_vm.CsDisplayPageCount}"));
            // A touch more air than the config rows: each of these packs
            // several compact controls, and at the config rhythm they read as
            // a block rather than a list.
            var pages = new StackPanel { Spacing = 10 };
            _displayPagesList = pages;
            if (ActiveDisplayPages().Any()) host.Children.Add(BuildDisplayPageHeader());
            foreach (int i in ActiveDisplayPages())
            {
                var row = BuildDisplayPageRow(i);
                _displayPageRows[i] = row;
                pages.Children.Add(row);
            }
            host.Children.Add(pages);
            host.Children.Add(BuildDisplayAddPageRow());
        }
        finally { _building = wasBuilding; }
    }

    /// <summary>Swap one page's row for a freshly built one, leaving the rest of
    /// the list alone.</summary>
    private void RefreshDisplayPageRow(int index)
    {
        if (_displayPagesList == null || !_displayPageRows.TryGetValue(index, out var old)
            || _displayPagesList.Children.IndexOf(old) is var pos && pos < 0)
        {
            PopulateDisplayPagesHost();
            return;
        }
        bool wasBuilding = _building;
        _building = true;
        try
        {
            var row = BuildDisplayPageRow(index);
            _displayPageRows[index] = row;
            _displayPagesList.Children[pos] = row;
        }
        finally { _building = wasBuilding; }
    }

    /// <summary>Move the on-screen mark. The panel cycles on its own, so this
    /// runs once a second while a display card is open — nothing is rebuilt for
    /// it, only two numbers change weight and colour.</summary>
    private void RefreshDisplayPageMarkers()
    {
        byte current = _vm.CsDisplayStatus.CurrentPage;
        foreach (var (index, number) in _displayPageMarkers) MarkPageNumber(number, current == index);
    }

    /// <summary>The page on screen is picked out in the number column rather
    /// than with a marker of its own, so no column sits empty.</summary>
    private static void MarkPageNumber(TextBlock number, bool onScreen)
    {
        number.FontWeight = onScreen ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        number.Foreground = onScreen ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] : SecondaryBrush;
        ToolTipService.SetToolTip(number, onScreen ? "On the display now" : null);
    }

    /// <summary>Titles over the option columns, so each row needs only bare
    /// checkboxes.</summary>
    private FrameworkElement BuildDisplayPageHeader()
    {
        var grid = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, -4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PageNumberWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PageTitleWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBlock Title(string text, double? width = null) => new()
        {
            Text = text, FontSize = 11, Foreground = SecondaryBrush,
            Width = width ?? double.NaN, TextAlignment = width != null ? TextAlignment.Center : TextAlignment.Left,
        };
        var shows = Title("Shows");
        Grid.SetColumn(shows, 1);
        grid.Children.Add(shows);
        var label = Title("Label");
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        int model = _displaySlot >= 0 ? _drafts[_displaySlot].Index : 0;
        if (CsDisplayModels.IsGraphic(model)) options.Children.Add(Title("Large", PageOptionWidth));
        options.Children.Add(Title("Bar", PageOptionWidth));
        options.Children.Add(new Border { Width = PageRemoveWidth });
        Grid.SetColumn(options, 3);
        grid.Children.Add(options);
        return grid;
    }

    /// <summary>State the last refused live write, or take the line away.</summary>
    private void RefreshDisplayWarning()
    {
        if (_displayWarning == null) return;
        bool refused = _vm.CsDisplayLastStatus != CsStatus.Success;
        _displayWarning.Text = refused ? CsStatus.Message(_vm.CsDisplayLastStatus) : "";
        _displayWarning.Visibility = refused ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Restate the automatic titles, and the home-page picker's captions, after
    /// a page edit: it lists pages by what they show. Items and selection are untouched,
    /// so no SelectionChanged fires.</summary>
    private void RelabelDisplayHomePages()
    {
        foreach (var (index, title) in _displayPageTitles) title.PlaceholderText = AutomaticPageTitle(PageAt(index));
        if (_displayHomePageCombo == null) return;
        foreach (var o in _displayHomePageCombo.Items)
            if (o is ComboBoxItem item && item.Tag is int i) item.Content = DisplayPageMenuLabel(i);
    }

    // ── Wiring rows ──────────────────────────────────────────────────────────

    private FrameworkElement BuildDisplayModelRow(int slot)
    {
        var combo = new ComboBox { MinWidth = 220 };
        int sel = -1;
        for (int m = (int)CsDisplayModel.Lcd1602; m < _vm.CsDisplayModelCount; m++)
        {
            if (m == _drafts[slot].Index) sel = combo.Items.Count;
            combo.Items.Add(new ComboBoxItem { Content = CsDisplayModels.Name(m), Tag = m });
        }
        combo.SelectedIndex = sel;
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not int model) return;
            // The address is stored as 0 = "the model's usual address", so a model
            // change carries that convention with it rather than stranding the
            // previous model's default as a literal.
            if (_drafts[slot].Value != 0
                && (byte)_drafts[slot].Value == CsDisplayModels.DefaultAddress(_drafts[slot].Index))
                _drafts[slot].Value = 0;
            _drafts[slot].Index = (byte)model;
            // Applying rebuilds the body, which renames the address default.
            ApplyDisplayWiring(slot);
        };
        var row = Row("Model", combo);
        ToolTipService.SetToolTip(combo, "The type of display connected.");
        return row;
    }

    /// <summary>The display's bus pins, SDA and SCL, each from the board's
    /// CS.BINDING_PIN_AVAIL for the display type (two groups, one per I2C
    /// instance; role 0 SDA, role 1 SCL). Picking a pin on the other instance
    /// moves its partner there, as on the Mac.</summary>
    private FrameworkElement BuildDisplayPinRow(int slot)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Row("SDA Pin", DisplayPinCombo(slot, role: 0)));
        panel.Children.Add(Row("SCL Pin", DisplayPinCombo(slot, role: 1)));
        return panel;
    }

    private ComboBox DisplayPinCombo(int slot, int role)
    {
        var combo = new ComboBox { MinWidth = 160 };
        void Populate()
        {
            byte current = role == 0 ? _drafts[slot].Gpio0 : _drafts[slot].Gpio1;
            var rows = _vm.PinChoices(_vm.CsPinAvail(slot, CsType.Display), PinPickerMode.Claim,
                PinFunction.ControlSurface, slot, current == CsLimits.GpioUnused ? null : current, role);
            PinPicker.Bind(combo, rows, current, _vm.PinEditUnavailableReason(PinFunction.ControlSurface));
        }
        Populate();
        WatchCsSlot(slot);

        combo.SelectionChanged += (_, _) =>
        {
            if (_building || PinPicker.SelectedPin(combo) is not byte pin) return;
            var d = _drafts[slot];
            if ((role == 0 ? d.Gpio0 : d.Gpio1) == pin) return;
            if (role == 0) d.Gpio0 = pin; else d.Gpio1 = pin;
            if (_vm.CsPinAvail(slot, CsType.Display) is { } avail && avail.GroupOf(pin, role) is int group)
            {
                byte partner = role == 0 ? d.Gpio1 : d.Gpio0;
                if (avail.GroupOf(partner, 1 - role) != group && avail.FreePins(1 - role, group) is { Count: > 0 } seats)
                {
                    if (role == 0) d.Gpio1 = seats[0]; else d.Gpio0 = seats[0];
                }
            }
            ApplyDisplayWiring(slot);
        };
        if (!_pinRefreshers.TryGetValue(slot, out var list))
            _pinRefreshers[slot] = list = new List<Action>();
        list.Add(Populate);
        _slotPinCombos[(slot, role == 1)] = combo;
        ToolTipService.SetToolTip(combo, role == 0 ? "The display's data pin." : "The display's clock pin, on the same I2C bus as SDA.");
        return combo;
    }

    private FrameworkElement BuildDisplayAddressRow(int slot)
    {
        byte modelDefault = CsDisplayModels.DefaultAddress(_drafts[slot].Index);
        var combo = new ComboBox { MinWidth = 220 };
        combo.Items.Add(new ComboBoxItem
        {
            Content = $"Default (0x{modelDefault:X2})",
            Tag = (short)0,
        });
        foreach (byte addr in CsDisplayModels.CommonAddresses)
            combo.Items.Add(new ComboBoxItem { Content = $"0x{addr:X2}", Tag = (short)addr });
        int sel = 0;
        for (int i = 0; i < combo.Items.Count; i++)
            if (combo.Items[i] is ComboBoxItem it && it.Tag is short v && v == _drafts[slot].Value) sel = i;
        combo.SelectedIndex = sel;
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is ComboBoxItem it && it.Tag is short addr)
            { _drafts[slot].Value = addr; ApplyDisplayWiring(slot); }
        };
        ToolTipService.SetToolTip(combo,
            $"7-bit I2C address. Default is the model's usual one (0x{modelDefault:X2}).");
        return Row("Address", combo);
    }

    /// <summary>Live panel state. A miswired or absent module announces itself
    /// through the I2C abort counter: the driver keeps retrying, so the count
    /// climbs rather than the feature failing silently. The number itself tells
    /// nobody anything they can act on, so it only decides whether the wiring
    /// advice shows.</summary>
    private FrameworkElement BuildDisplayStateRow()
    {
        var stack = new StackPanel { Spacing = 1 };
        _displayStateDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _displayStateLabel = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        head.Children.Add(_displayStateDot);
        head.Children.Add(_displayStateLabel);
        _displayStateDetail = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = SecondaryBrush,
        };
        stack.Children.Add(head);
        stack.Children.Add(_displayStateDetail);
        RefreshDisplayStateRow();
        return Row("Display status", stack);
    }

    private void RefreshDisplayStateRow()
    {
        if (_displayStateLabel == null || _displayStateDetail == null || _displayStateDot == null) return;
        var st = _vm.CsDisplayStatus;
        // The dot carries the colour - the same language as the on-screen page
        // marker down in the page list - and the words stay in the text colour,
        // which reads as a status rather than a stray line of tinted text.
        var (text, colour) = st.InitState switch
        {
            CsDisplayInitState.Live => ("Running", Color.FromArgb(255, 100, 200, 140)),
            CsDisplayInitState.Starting => ("Starting up", Color.FromArgb(255, 150, 150, 150)),
            CsDisplayInitState.Error => ("Not responding", Color.FromArgb(255, 240, 180, 90)),
            _ => ("Not started", Color.FromArgb(255, 150, 150, 150)),
        };
        _displayStateDot.Fill = new SolidColorBrush(colour);
        _displayStateLabel.Text = text;
        _displayStateDetail.Text = st.NakCount > 0
            ? "Check wiring, pull-up resistors, and the address."
            : "Reported by the device.";
    }

    // ── Config rows ──────────────────────────────────────────────────────────

    private FrameworkElement BuildDisplayModeRow(CsDisplayCfg cfg)
    {
        var combo = new ComboBox { MinWidth = 220 };
        combo.Items.Add(new ComboBoxItem { Content = "One page", Tag = CsDisplayMode.Fixed });
        combo.Items.Add(new ComboBoxItem { Content = "Each dashboard page in turn", Tag = CsDisplayMode.CycleSelected });
        combo.Items.Add(new ComboBoxItem { Content = "Every page in turn", Tag = CsDisplayMode.CycleAll });
        combo.SelectedIndex = Math.Clamp((int)cfg.Mode, 0, 2);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not CsDisplayMode mode) return;
            var next = _vm.CsDisplayCfg.Clone();
            next.Mode = mode;
            // Either cycle mode has a dwell floor, so entering one with an unset
            // dwell would otherwise be refused on a setting the user never saw.
            if (mode != CsDisplayMode.Fixed)
                next.Dwell = Math.Max(CsLimits.DisplayMinDwell, next.Dwell);
            _ = ApplyDisplayCfgAsync(next);
        };
        ToolTipService.SetToolTip(combo, "What the display shows while nothing is being changed.");
        return DisplayRow("Normally show", combo);
    }

    private FrameworkElement BuildDisplayHomePageRow(CsDisplayCfg cfg)
    {
        var combo = new ComboBox { MinWidth = 220 };
        for (int i = 0; i < _vm.CsDisplayPageCount; i++)
            combo.Items.Add(new ComboBoxItem { Content = DisplayPageMenuLabel(i), Tag = i });
        combo.SelectedIndex = Math.Clamp((int)cfg.HomePage, 0, Math.Max(0, combo.Items.Count - 1));
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not int page) return;
            var next = _vm.CsDisplayCfg.Clone();
            next.HomePage = (byte)page;
            _ = ApplyDisplayCfgAsync(next);
        };
        ToolTipService.SetToolTip(combo, "Which page rests on screen.");
        _displayHomePageCombo = combo;
        return DisplayRow("Page", combo);
    }

    /// <summary>A 0.1 s-unit config field, entered in whole seconds.</summary>
    private FrameworkElement BuildDisplaySecondsRow(string label, string tip, ushort raw,
                                                    ushort minimum, Action<CsDisplayCfg, ushort> set)
    {
        TextBox box = null!;
        box = NumberField(raw * CsLimits.IndicatorDelayUnitSeconds, CsUnit.None, v =>
        {
            ushort tenths = (ushort)Math.Clamp(Math.Round(v / CsLimits.IndicatorDelayUnitSeconds), 0, ushort.MaxValue);
            // The firmware refuses a dwell under its floor, so snap rather than
            // let a value the field allowed fail on apply.
            if (!(tenths == 0 && minimum == 0)) tenths = Math.Max(minimum, tenths);
            double stored = tenths * CsLimits.IndicatorDelayUnitSeconds;
            if (Math.Abs(stored - v) > 0.005) box.Text = FormatNumber(stored);
            var next = _vm.CsDisplayCfg.Clone();
            set(next, tenths);
            _ = ApplyDisplayCfgAsync(next);
        });
        ToolTipService.SetToolTip(box, tip);
        return DisplayRow(label, box);
    }

    private FrameworkElement BuildDisplayFlagToggle(CsDisplayCfgFlags flag, string label, string tip)
    {
        var cb = new CheckBox { Content = label, IsChecked = _vm.CsDisplayCfg.HasFlag(flag) };
        void Toggle(bool on)
        {
            if (_building) return;
            var next = _vm.CsDisplayCfg.Clone();
            next.SetFlag(flag, on);
            _ = ApplyDisplayCfgAsync(next);
        }
        cb.Checked += (_, _) => Toggle(true);
        cb.Unchecked += (_, _) => Toggle(false);
        cb.IsEnabled = !DisplayApplying;
        ToolTipService.SetToolTip(cb, tip);
        return cb;
    }

    private FrameworkElement BuildDisplayBrightnessRow(CsDisplayCfg cfg)
    {
        TextBox box = null!;
        box = NumberField(cfg.Brightness, CsUnit.None, v =>
        {
            byte level = (byte)Math.Clamp(Math.Round(v), 0, 255);
            if (Math.Abs(level - v) > 0.005) box.Text = FormatNumber(level);
            var next = _vm.CsDisplayCfg.Clone();
            next.Brightness = level;
            _ = ApplyDisplayCfgAsync(next);
        });
        ToolTipService.SetToolTip(box,
            "OLED contrast, applied when the panel next starts. Zero is the driver default.");
        return DisplayRow("Brightness", box);
    }

    /// <summary>One line's horizontal alignment (caps v11). The two 2-bit fields
    /// ride in the config's flags byte, so the config record exposes them as
    /// properties and the ordinary config write drives them.</summary>
    private FrameworkElement BuildDisplayAlignRow(string label, string tip, CsDisplayAlign current,
                                                  Action<CsDisplayCfg, CsDisplayAlign> set)
    {
        var combo = new ComboBox { MinWidth = 220 };
        combo.Items.Add(new ComboBoxItem { Content = "Left", Tag = CsDisplayAlign.Left });
        combo.Items.Add(new ComboBoxItem { Content = "Centre", Tag = CsDisplayAlign.Centre });
        combo.Items.Add(new ComboBoxItem { Content = "Right", Tag = CsDisplayAlign.Right });
        combo.SelectedIndex = Math.Clamp((int)current, 0, 2);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not CsDisplayAlign a) return;
            var next = _vm.CsDisplayCfg.Clone();
            set(next, a);
            _ = ApplyDisplayCfgAsync(next);
        };
        ToolTipService.SetToolTip(combo, tip);
        return DisplayRow(label, combo);
    }

    /// <summary>Text Scroll Speed (caps v24, config byte 10): how long each column
    /// of a too-long track name holds. A value another host set off the list
    /// still shows as itself.</summary>
    private FrameworkElement BuildDisplayScrollRow(CsDisplayCfg cfg)
    {
        var combo = new ComboBox { MinWidth = 220 };
        var choices = CsDisplayCfg.ScrollStepChoices.ToList();
        if (!choices.Contains(cfg.ScrollStep)) { choices.Add(cfg.ScrollStep); choices.Sort(); }
        foreach (byte step in choices)
            combo.Items.Add(new ComboBoxItem { Content = CsDisplayCfg.ScrollStepLabel(step), Tag = step });
        combo.SelectedIndex = choices.IndexOf(cfg.ScrollStep);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not byte step) return;
            var next = _vm.CsDisplayCfg.Clone();
            next.ScrollStep = step;
            _ = ApplyDisplayCfgAsync(next);
        };
        ToolTipService.SetToolTip(combo,
            "How long each character holds when a track name is too long for its line.");
        return DisplayRow("Text Scroll Speed", combo);
    }

    // ── Dashboard pages ──────────────────────────────────────────────────────

    private IEnumerable<int> ActiveDisplayPages()
    {
        for (int i = 0; i < _vm.CsDisplayPageCount; i++)
            if (_vm.CsDisplayPages[i].IsActive) yield return i;
    }

    private int FirstFreeDisplayPage()
    {
        for (int i = 0; i < _vm.CsDisplayPageCount; i++)
            if (!_vm.CsDisplayPages[i].IsActive) return i;
        return -1;
    }

    /// <summary>Nouns a page can show: display-only text included (caps v24),
    /// trigger-only nouns and the three display nouns excluded. See
    /// <see cref="CsNounInfo.DisplayPageNouns"/>.</summary>
    private List<int> DisplayPageNouns() => CsNounInfo.DisplayPageNouns(_vm.CsNounDescs);

    private string DisplayPageMenuLabel(int index)
    {
        if (index < 0 || index >= _vm.CsDisplayPages.Count) return $"Page {index + 1}";
        var page = _vm.CsDisplayPages[index];
        return page.IsActive
            ? $"{index + 1}. {_vm.CsDisplayPageSummary(page)}"
            : $"Page {index + 1} (empty)";
    }

    /// <summary>One page, on one row: its ordinal and a marker for the page the
    /// panel is showing, what it shows, and the options that apply to the value.
    /// A page is a {noun, channels} and two flags — a card per page spent six rows
    /// on four fields, and a list of them is easier to read across than down.</summary>
    private FrameworkElement BuildDisplayPageRow(int index)
    {
        var page = PageAt(index);
        var nd = _vm.CsNounDescFor(page.Noun);
        _targetViews.Remove(PageKey(index));

        // The tag is what the row's pickers were built for.
        var grid = new Grid { ColumnSpacing = 12, Tag = page.Noun };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PageNumberWidth) });     // number
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // pickers
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PageTitleWidth) });      // label
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                    // options + remove

        // The number is what the "Page" picker up in Behavior names. The page on
        // screen is marked in it (bold, accented) rather than with a marker of
        // its own, so no column sits empty.
        var number = new TextBlock
        {
            Text = $"{index + 1}",
            FontSize = 12,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        MarkPageNumber(number, _vm.CsDisplayStatus.CurrentPage == index);
        _displayPageMarkers[index] = number;
        Grid.SetColumn(number, 0);
        grid.Children.Add(number);

        // The parameter, then the channels and band. A row too narrow for them
        // all moves the channels and band under the parameter.
        var pickers = new CommunityToolkit.WinUI.Controls.WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalSpacing = 8,
            VerticalSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        void AddPicker(FrameworkElement e) => pickers.Children.Add(e);
        AddPicker(BuildDisplayPageNounMenu(index, page));
        var shows = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        shows.Children.Add(pickers);
        if (nd != null && nd.IsTargeted)
        {
            var view = CreateTargetView(PageTargets(index), nd);
            foreach (var (picker, width) in new (Control?, double)[] { ((Control)view.Picker, 160), (view.Band, 120) })
            {
                if (picker == null) continue;
                // A set width, so the columns line up down the rows.
                (picker.MinWidth, picker.Width, picker.FontSize) = (0, width, 12);
                picker.IsEnabled = _vm.IsDeviceConnected;
                AddPicker(picker);
            }
            shows.Children.Add(view.Names);
            if (view.Band != null) shows.Children.Add(view.BandNote);
            shows.Children.Add(view.Dropped);
            shows.Children.Add(view.Problem);
        }
        Grid.SetColumn(shows, 1);
        grid.Children.Add(shows);

        _displayPageTitles.Remove(index);
        if (CsPageLabel.DrawsTitle(page.Noun))
        {
            var title = BuildDisplayPageTitle(index, page);
            Grid.SetColumn(title, 2);
            grid.Children.Add(title);
        }

        // The value options sit in the header's columns as bare checkboxes.
        var options = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Large text is a graphic-OLED feature; character modules ignore the flag.
        // Read the model off this card's own draft, so switching panel type shows
        // the right options before the wiring change is applied.
        int model = _displaySlot >= 0 ? _drafts[_displaySlot].Index : 0;
        if (CsDisplayModels.IsGraphic(model))
            options.Children.Add(DisplayPageFlagToggle(index, CsDisplayPageFlags.Large, "Large value",
                "Renders the value pixel-doubled.", true));
        // Greyed rather than hidden on a noun that cannot carry a bar: the box
        // keeps its place, and the tooltip says why it is out instead of leaving
        // a silent gap.
        bool allowed = DisplayPageBarAllowed(page.Noun);
        options.Children.Add(DisplayPageFlagToggle(index, CsDisplayPageFlags.Bar, "Level bar",
            allowed ? DisplayBarTip(CsDisplayModels.IsGraphic(model), model)
                    : "Only a value with a range can be drawn as a bar.",
            allowed));
        var del = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4, 6, 4),
            Width = PageRemoveWidth,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(del, "Remove this page");
        del.Click += (_, _) => _ = ApplyDisplayPageAsync(index, new CsDisplayPage());
        options.Children.Add(del);
        Grid.SetColumn(options, 3);
        grid.Children.Add(options);

        return grid;
    }

    /// <summary>The page's parameter, in the same family submenus as the
    /// Controls picker. A feature's on/off item reads "Enabled", since a page
    /// shows state rather than changing it, and the button shortens
    /// "Frequency" to "Freq" to share the line with the channel and band.</summary>
    private FrameworkElement BuildDisplayPageNounMenu(int index, CsDisplayPage page)
    {
        var button = NounMenuButton(DisplayPageNouns(), CsType.None, page.Noun,
            noun => SetDisplayPageNoun(index, noun), minWidth: 170,
            label: CsNounInfo.DisplayPageNounLabel);
        // A stored page may hold a noun the list no longer offers (a trigger-only
        // one, refused since caps v24): it still reads by name, so it can be seen
        // and replaced.
        button.Content = CsNounInfo.DisplayPageNounLabel(page.Noun);
        button.FontSize = 12;
        button.IsEnabled = _vm.IsDeviceConnected;
        ToolTipService.SetToolTip(button, "What this page shows.");
        return button;
    }

    /// <summary>The page's title. Typing reaches the device by itself after a short
    /// pause, since nothing else on this card needs an Apply. Only what was typed is
    /// sent: a box that goes away with its row must not write its old text.</summary>
    private TextBox BuildDisplayPageTitle(int index, CsDisplayPage page)
    {
        var box = new TextBox
        {
            Text = page.Label, PlaceholderText = AutomaticPageTitle(page), FontSize = 12, MinWidth = 0,
            IsEnabled = _vm.IsDeviceConnected, VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"Label of page {index + 1}");
        ToolTipService.SetToolTip(box, $"The title the display shows for this page, up to {CsLimits.PageLabelBytes} characters. "
                                       + "Leave it empty for the automatic one.");
        var pause = DispatcherQueue.CreateTimer();
        pause.Interval = TimeSpan.FromMilliseconds(300);
        pause.IsRepeating = false;
        bool typed = false;
        void Commit()
        {
            pause.Stop();
            if (!typed) return;
            typed = false;
            var next = PageAt(index).Clone();
            if (!next.IsActive || next.Label == box.Text.Trim()) return;
            next.Label = box.Text.Trim();
            _ = ApplyDisplayPageAsync(index, next);
        }
        pause.Tick += (_, _) => Commit();
        // TextChanged comes too late for someone who types and tabs away at once.
        box.TextChanging += (_, _) =>
        {
            FitWhileTyping(box, CsLimits.PageLabelBytes);
            if (box.FocusState == FocusState.Unfocused) return;
            typed = true;
            pause.Start();
        };
        box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) Commit(); };
        box.LostFocus += (_, _) =>
        {
            Commit();
            if (box.Text != box.Text.Trim()) box.Text = box.Text.Trim();
        };
        _displayPageTitles[index] = box;
        return box;
    }

    /// <summary>What the display draws over a page without a title of its own, on the
    /// panel this card now names.</summary>
    private string AutomaticPageTitle(CsDisplayPage page) =>
        CsPageLabel.Automatic(page, _vm.CsNounDescFor(page.Noun), _vm.CsLayout,
            CsDisplayModels.Columns(_displaySlot >= 0 ? _drafts[_displaySlot].Index : 0),
            slot => slot < _vm.CsNames.Count ? _vm.CsNames[slot].Trim() : "");

    private void SetDisplayPageNoun(int index, int noun)
    {
        var next = PageAt(index).Clone();
        if (noun == next.Noun) return;
        (next.Targets, next.Index) = Retarget(PageKey(index), next.Noun, noun, next.Targets, next.Index);
        next.Noun = (byte)noun;
        // A bar needs a range to plot inside; switching to a switch or a mode
        // leaves it with none, and the device rejects the whole page rather
        // than ignoring the flag.
        if (!DisplayPageBarAllowed((byte)noun)) next.SetFlag(CsDisplayPageFlags.Bar, false);
        _ = ApplyDisplayPageAsync(index, next);
        // Held for want of a channel: the row has to show the pickers to give it one.
        if (_pageDrafts.ContainsKey(index) && !_pageWriting.Contains(index))
            DispatcherQueue.TryEnqueue(() => RefreshDisplayPageRow(index));
    }

    private CheckBox DisplayPageFlagToggle(int index, CsDisplayPageFlags flag, string label,
                                           string tip, bool enabled)
    {
        // Bare, under the header's title; the label is kept for screen readers.
        var cb = new CheckBox
        {
            MinWidth = 0,
            Width = PageOptionWidth,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsChecked = (PageAt(index).Flags & flag) != 0,
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cb, label);
        void Toggle(bool on)
        {
            if (_building) return;
            var next = PageAt(index).Clone();
            next.SetFlag(flag, on);
            _ = ApplyDisplayPageAsync(index, next);
        }
        cb.Checked += (_, _) => Toggle(true);
        cb.Unchecked += (_, _) => Toggle(false);
        ToolTipService.SetToolTip(cb, tip);
        return cb;
    }

    private FrameworkElement BuildDisplayAddPageRow()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            // Indented to the picker column - the ordinal's 26 and the row
            // grid's 12 - so the button sits under the content it adds to,
            // rather than hanging off the left edge where only the section
            // heading lives. The extra top margin sets it off from the last
            // row: it is the list's footer action, not another row of it.
            Margin = new Thickness(38, 6, 0, 0),
        };
        int free = FirstFreeDisplayPage();
        var add = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "", FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "Add Page", VerticalAlignment = VerticalAlignment.Center },
                },
            },
            IsEnabled = free >= 0 && _vm.IsDeviceConnected,
        };
        add.Click += (_, _) =>
        {
            int slot = FirstFreeDisplayPage();
            // Still being written: a second click would only send it again.
            if (slot < 0 || _pageWriting.Contains(slot)) return;
            int noun = DisplayPageNouns().FirstOrDefault();
            var page = new CsDisplayPage { Noun = (byte)noun, Flags = CsDisplayPageFlags.Active };
            (page.Targets, page.Index) = Retarget(PageKey(slot), null, noun, 0, 0);
            _ = ApplyDisplayPageAsync(slot, page);
        };
        panel.Children.Add(add);
        if (free < 0)
            panel.Children.Add(new TextBlock
            {
                Text = $"All {_vm.CsDisplayPageCount} page slots are in use.",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = SecondaryBrush,
            });
        else if (!ActiveDisplayPages().Any())
            panel.Children.Add(new TextBlock
            {
                Text = "No pages yet — the panel rests on its idle line until one is added.",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = SecondaryBrush,
            });
        return panel;
    }

    /// <summary>Whether a page may carry a level bar. The bar plots a
    /// value inside its noun's own range, so it needs one: the firmware refuses the
    /// flag on every switch, mode and text page but Now Playing (which plots the
    /// track progress), and on any continuous noun with no span.</summary>
    private bool DisplayPageBarAllowed(byte noun) =>
        CsNounInfo.BarAllowed(noun, _vm.CsNounDescs);

    /// <summary>Where the bar ends up, which is worth saying: on a two-row
    /// character panel it costs the value its own row, and the name shortens to
    /// make room.</summary>
    private static string DisplayBarTip(bool graphic, int model) =>
        graphic ? "Fills the value's own row behind the text, with no row given up."
        : CsDisplayModels.HasSpareRow(model) ? "Draws the bar on the bottom row."
        : "Draws the bar on the bottom row, moving the value up beside its name.";

    // ── Applying (live, no Apply button) ─────────────────────────────────────

    /// <summary>Send the wiring draft as it is edited. Writes serialize through
    /// the slot-apply guard, which drops a call made while one is in flight -
    /// fine under an Apply button that disables itself, not for live pickers. An
    /// edit landing mid-write is queued instead, and the re-run sends the draft
    /// as it stands then, accumulated rather than lost.</summary>
    private bool _displayWiringQueued;
    private async void ApplyDisplayWiring(int slot)
    {
        if (_applyingSlot != null)
        {
            _displayWiringQueued = true;
            return;
        }
        do
        {
            _displayWiringQueued = false;
            await ApplySlotAsync(slot);
        } while (_displayWiringQueued);
    }

    private async Task ApplyDisplayCfgAsync(CsDisplayCfg cfg)
    {
        _displayCfgWritten = true;
        _displayWrites++;
        try { await Task.Run(() => _vm.SetCsDisplayCfg(cfg)); }
        finally { _displayWrites--; }
        SettleDisplayWrites();
    }

    /// <summary>The pages written since the rows were last settled, as sent.</summary>
    private readonly Dictionary<int, CsDisplayPage> _pagesSent = new();

    /// <summary>Send a page, or hold it while the device would refuse it. One write
    /// a page at a time: an edit made meanwhile replaces the draft, and the loop
    /// sends that next, so quick ticks land in order and none is lost.</summary>
    private async Task ApplyDisplayPageAsync(int index, CsDisplayPage page)
    {
        _pageDrafts[index] = page;
        if (!page.IsActive) _droppedChannels.Remove(PageKey(index));
        if (!_pageWriting.Add(index)) return;
        _displayWrites++;
        bool sent = false;
        try
        {
            while (_pageDrafts.TryGetValue(index, out var next)
                   && !(next.IsActive && TargetProblem(next.Noun, next.Targets, next.Index) != null))
            {
                sent = true;
                _pagesSent[index] = next;
                await Task.Run(() => _vm.SetCsDisplayPage(index, next));
                if (_pageDrafts.TryGetValue(index, out var latest) && ReferenceEquals(latest, next)) _pageDrafts.Remove(index);
            }
        }
        finally
        {
            _pageWriting.Remove(index);
            _displayWrites--;
        }
        if (sent) SettleDisplayWrites();
        else RelabelDisplayHomePages();
    }

    /// <summary>Repaint once the last write in flight lands, and only what no longer
    /// shows the truth: a page that appeared or went moves the list, another item
    /// changes which pickers its row needs, and a page the device kept differently
    /// has to be shown. Rebuilding for a flag taken as sent made every checkbox in
    /// the list flash.</summary>
    private void SettleDisplayWrites()
    {
        if (DisplayApplying) return;
        if (_displayCfgWritten)
        {
            _displayCfgWritten = false;
            PopulateDisplayCfgHost();
        }
        var sent = new Dictionary<int, CsDisplayPage>(_pagesSent);
        _pagesSent.Clear();
        if (!ActiveDisplayPages().SequenceEqual(_displayPageRows.Keys.Order()))
        {
            PopulateDisplayPagesHost();
        }
        else
        {
            foreach (var (index, page) in sent)
                if (_displayPageRows.TryGetValue(index, out var row)
                    && (row.Tag is not byte noun || noun != PageAt(index).Noun
                        || (!_pageDrafts.ContainsKey(index) && !_vm.CsDisplayPages[index].WireEquals(page))))
                    RefreshDisplayPageRow(index);
        }
        NoteDisplayPagesShown();
        // A page is listed by what it shows, so the home-page picker follows it.
        RelabelDisplayHomePages();
        AfterDisplayWrite();
    }

    /// <summary>What every live write restates: a refusal, the panel's own state,
    /// and the card's pending pill.</summary>
    private void AfterDisplayWrite()
    {
        RefreshDisplayWarning();
        RefreshDisplayStateRow();
        RefreshStatusIndicators();
        UpdateDisplayPoll();
    }

    // ── The arming dead end ──────────────────────────────────────────────────

    /// <summary>True when editing is gated, some control depends on that gate, and
    /// nothing on the device can lift it.</summary>
    private bool DisplayEditingUnreachable() =>
        _vm.CsDisplayCfg.HasFlag(CsDisplayCfgFlags.EditGated)
        && UsesNoun((byte)CsNoun.PageValue) && !CanArmDisplayEditing();

    /// <summary>Whether any control or remote key drives <paramref name="noun"/>.
    /// Drafts count alongside the live bindings, so a staged edit isn't nagged
    /// about before it is applied.</summary>
    private bool UsesNoun(byte noun)
    {
        for (int slot = 0; slot < _vm.CsSlotCount; slot++)
        {
            if (_drafts[slot].IsConfigured && _drafts[slot].Noun == noun) return true;
            if (_vm.CsBindings[slot].IsConfigured && _vm.CsBindings[slot].Noun == noun) return true;
        }
        for (int sub = 0; sub < _vm.CsIrMax; sub++)
        {
            if (_irDrafts[sub].IsConfigured && _irDrafts[sub].Noun == noun) return true;
            if (_vm.CsIrCommands[sub].IsConfigured && _vm.CsIrCommands[sub].Noun == noun) return true;
        }
        return false;
    }

    /// <summary>Whether anything can actually arm editing: a control, a remote key,
    /// or an automation's action that writes the noun. An LED bound to it only reports the
    /// state, so the indicator actions don't count.</summary>
    private bool CanArmDisplayEditing()
    {
        static bool Writes(byte noun, byte action) =>
            noun == (byte)CsNoun.DisplayEdit
            && (CsAction)action is not (CsAction.IndEquals or CsAction.IndAbove or CsAction.IndLevel);

        for (int slot = 0; slot < _vm.CsSlotCount; slot++)
        {
            if (Writes(_drafts[slot].Noun, _drafts[slot].Action)) return true;
            if (Writes(_vm.CsBindings[slot].Noun, _vm.CsBindings[slot].Action)) return true;
        }
        for (int sub = 0; sub < _vm.CsIrMax; sub++)
        {
            if (Writes(_irDrafts[sub].Noun, _irDrafts[sub].Action)) return true;
            if (Writes(_vm.CsIrCommands[sub].Noun, _vm.CsIrCommands[sub].Action)) return true;
        }
        // An automation can arm it too, and the button running that one is then
        // the arm control.
        for (int m = 0; m < _vm.CsMacroMax; m++)
        {
            var draft = _macroDrafts[m];
            for (int s = 0; s < draft.StepCount; s++)
                if (Writes(draft.Steps[s].Noun, draft.Steps[s].Action)) return true;
            var live = _vm.CsMacros[m];
            for (int s = 0; s < live.StepCount; s++)
                if (Writes(live.Steps[s].Noun, live.Steps[s].Action)) return true;
        }
        return false;
    }

    // ── Live-state poll ──────────────────────────────────────────────────────

    /// <summary>Run the panel-state poll only while an expanded display card is on
    /// screen: it is the one place the on-screen page marker and the abort counter
    /// are shown, and it costs an 8-byte GET a second.</summary>
    private void UpdateDisplayPoll()
    {
        bool want = _section == CsSection.Bindings
                    && _vm.CsDisplaySupported
                    && _vm.IsDeviceConnected
                    && _vm.CsDisplaySlot is int slot
                    && _expanded.Contains(slot);
        if (want) StartDisplayPoll(); else StopDisplayPoll();
    }

    private void StartDisplayPoll()
    {
        _displayPoll ??= DispatcherQueue.CreateTimer();
        if (_displayPoll.IsRunning) return;
        _displayPoll.Interval = TimeSpan.FromMilliseconds(DisplayPollMs);
        _displayPoll.Tick += OnDisplayPollTick;
        _displayPoll.Start();
    }

    private void StopDisplayPoll()
    {
        if (_displayPoll == null) return;
        _displayPoll.Stop();
        _displayPoll.Tick -= OnDisplayPollTick;
    }

    private readonly DSPiConsole.Core.InFlightGate _displayPollGate = new();

    private async void OnDisplayPollTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (DisplayApplying) return;
        // One read at a time: the timer keeps ticking while this one awaits.
        if (!_displayPollGate.TryEnter()) return;
        bool alive;
        byte page = _vm.CsDisplayStatus.CurrentPage;
        try
        {
            // A read that fails (unplugged, device wedged) would otherwise leave the
            // last reading in place and keep polling a device that has gone.
            alive = await Task.Run(() => _vm.RefreshCsDisplayStatus());
        }
        finally { _displayPollGate.Exit(); }
        if (!alive) { StopDisplayPoll(); return; }
        RefreshDisplayStateRow();
        // Only the marker moves with the page. Rebuilding the list for it would
        // close a picker the user had open, and in a cycle mode it would do that
        // every dwell.
        if (_vm.CsDisplayStatus.CurrentPage != page) RefreshDisplayPageMarkers();
    }

    // ── Wiring helpers ───────────────────────────────────────────────────────

    /// <summary>The first free SDA/SCL pair on one I2C bus, from the board's
    /// answer; a fallback pair before it has answered.</summary>
    private (byte Sda, byte Scl) FreeI2cPair(int slot)
    {
        if (_vm.CsPinAvail(slot, CsType.Display) is { } a)
            for (int g = 0; g < a.GroupCount; g++)
                if (a.FreePins(0, g) is { Count: > 0 } sda && a.FreePins(1, g) is { Count: > 0 } scl)
                    return (sda[0], scl[0]);
        byte f = _vm.FallbackPin;
        return (f, (byte)(f + 1));
    }

    /// <summary>The address the panel actually answers on: the model's own when the
    /// binding stores 0.</summary>
    private static byte DisplayAddress(CsBinding b) =>
        b.Value == 0 ? CsDisplayModels.DefaultAddress(b.Index) : (byte)b.Value;

    // ── Small view helpers ───────────────────────────────────────────────────

    /// <summary>A small-caps heading with a hairline rule running out to the
    /// card's edge, so the display card reads as short chapters rather than one
    /// long list - a bare label was too faint to hold a section together.
    /// <paramref name="trailing"/> sits at the rule's far end: the page count,
    /// on the one list with a fixed number of slots.</summary>
    private static FrameworkElement SectionHeading(string title, string? trailing = null)
    {
        var grid = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 10, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = new TextBlock
        {
            Text = title.ToUpperInvariant(),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(text);
        var rule = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Application.Current.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var b)
                         && b is Brush brush ? brush : SecondaryBrush,
        };
        Grid.SetColumn(rule, 1);
        grid.Children.Add(rule);
        if (trailing != null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tail = new TextBlock
            {
                Text = trailing,
                FontSize = 10,
                Foreground = SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tail, 2);
            grid.Children.Add(tail);
        }
        return grid;
    }

    /// <summary>A label/control row whose control is disabled while a live display
    /// write is in flight.</summary>
    private Grid DisplayRow(string label, FrameworkElement control)
    {
        if (control is Control c) c.IsEnabled = !DisplayApplying && _vm.IsDeviceConnected;
        var row = Row(label, control);
        // These rows live in a half-width column, where a fixed picker width
        // outgrows the column at the default window width and clips. A picker
        // stretches to the column instead: it cannot be wider than its home,
        // and every one shares the column's edge, which is all the fixed width
        // was buying. The number fields stay at their natural width - a short
        // value in a full-width box reads worse, and they cannot clip.
        if (control is ComboBox combo)
        {
            combo.MinWidth = 0;
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        // These labels are wordier than the binding editor's, and the label column
        // is a fixed width, so let one wrap rather than run under its control.
        if (row.Children.Count > 0 && row.Children[0] is TextBlock lbl)
            lbl.TextWrapping = TextWrapping.Wrap;
        return row;
    }

    private static TextBlock WarningLine(string text) => new()
    {
        Text = text,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromArgb(255, 240, 180, 90)),
    };
}
