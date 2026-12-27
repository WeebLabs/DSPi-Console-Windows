using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Settings;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// Which of the editor's sections a <see cref="ControlSurfacesPanel"/>
/// instance shows. The Settings pages under Control each build one panel with a
/// different value; everything else about them is identical.
/// </summary>
public enum CsSection { Bindings, Macros, Aux }

/// <summary>
/// Control Surfaces + IR remote editor. A caps-driven editor that binds physical
/// GPIO controls (buttons, switches, pots, encoders, LEDs, PWM LEDs), an IR
/// receiver and an I2C display to DSP parameters. An applied edit takes effect on
/// the device at once, which stores it by itself; a card's Apply and Revert are
/// about its draft. Mirrors the macOS reference app. The display component's own
/// card lives in <c>ControlSurfacesPanel.Display.cs</c>.
///
/// <para>
/// Hosted by Settings pages rather than its own window. The sections stay in this
/// one class because they share the card builders and the caps gate — a page just
/// picks a <see cref="CsSection"/>. The live instances keep each other current through
/// <see cref="StateChanged"/>, which only ever triggers in-place refreshes: a
/// sibling must never reseed its drafts, or it would throw away edits the user
/// hasn't applied yet.
/// </para>
/// </summary>
public sealed partial class ControlSurfacesPanel : UserControl, IPinHighlightPage
{
    /// <summary>Where a GPIO the Overview linked here is set: the card for the
    /// control holding it, expanded so its pin picker is actually on screen. Only
    /// live bindings hold a pin, which is the same rule that put it on the map.
    ///
    /// <para>False while the panel has yet to draw that card — the settings shell
    /// retries, because this page fills itself from a device read and is usually
    /// still waiting on one when a click first lands here.</para></summary>
    public bool HighlightPin(byte pin)
    {
        if (_section != CsSection.Bindings) return false;
        for (int slot = 0; slot < _vm.CsSlotCount && slot < _drafts.Length; slot++)
        {
            var binding = _vm.CsBindings[slot];
            if (!binding.IsConfigured) continue;
            bool holds = binding.Gpio0 == pin
                         || (binding.Gpio1 != CsLimits.GpioUnused && binding.Gpio1 == pin);
            if (!holds) continue;
            if (!_slotCards.TryGetValue(slot, out var card)) return false;

            // Everything else closes. This list runs to sixteen cards and the
            // one being asked for is usually not the first, so leaving the rest
            // open means arriving on a page of near-identical cards with a ring
            // somewhere below the fold - which is the hunt the click was meant
            // to save. Closed, the whole list fits and the answer is the only
            // thing open on it. Each card's Collapsed handler updates
            // _expanded, so the state this leaves behind is the real one.
            foreach (var other in _slotCards.ToList())
                if (other.Key != slot && other.Value is Expander shut)
                    shut.IsExpanded = false;

            // Then open the card that has the answer: a picker inside a closed
            // one has nothing to show for being rung.
            _expanded.Add(slot);
            if (card is Expander expander) expander.IsExpanded = true;
            bool second = binding.Gpio0 != pin;
            // The ring goes on the picker itself where there is one, and it is
            // raised after the expander, so its scroll supersedes the card's.
            PinFlash.Play(_slotPinCombos.TryGetValue((slot, second), out var combo) ? combo : card);
            return true;
        }
        return false;
    }

    private readonly MainViewModel _vm;
    private readonly CsSection _section;

    /// <summary>Raised after an edit that another section's cards render — an automation
    /// renamed, an aux output added or removed, a binding's slot health changed.
    /// The panel that made the change passes itself so it doesn't handle its own
    /// event; the others refresh in place.</summary>
    internal static event Action<ControlSurfacesPanel>? StateChanged;

    // The event only reaches the panels that are mounted to hear it, and the
    // settings shell shows one page at a time — so the page most likely to care
    // is usually the detached one. (Add an output on Auxiliary Outputs and the pickers
    // on Control Surfaces are exactly that.) A generation counter travels
    // with the event for them: each panel records the count it last refreshed at
    // and catches up on the way back in.
    private static int s_stateGeneration;
    private int _seenStateGeneration;

    private void RaiseStateChanged()
    {
        // The panel that made the change is current by definition.
        _seenStateGeneration = ++s_stateGeneration;
        StateChanged?.Invoke(this);
    }

    // A panel only listens to ControlSurfacesReloaded while it's mounted, so a
    // re-read that lands while you're on another page would otherwise leave that
    // page's cached instance showing what the device no longer holds. One
    // process-wide subscription counts the reloads; each panel records the count
    // it last took over and catches up on the way back in if it fell behind.
    private static int s_reloadGeneration;
    private static MainViewModel? s_generationVm;
    private int _seenGeneration;

    private static void HookReloadCounter(MainViewModel vm)
    {
        if (ReferenceEquals(s_generationVm, vm)) return;
        if (s_generationVm != null) s_generationVm.ControlSurfacesReloaded -= BumpGeneration;
        s_generationVm = vm;
        vm.ControlSurfacesReloaded += BumpGeneration;
    }

    // Subscribed before any panel's own handler, so a panel that IS mounted sees
    // the bumped count when it records _seenGeneration.
    private static void BumpGeneration()
    {
        s_reloadGeneration++;
        // Another connection's tables start every page over, so nothing is staged
        // any more; the same one's leave unapplied cards where they are.
        if (s_generationVm?.CsGeneration is { } read && read != s_claimedFor)
        {
            s_claimedFor = read;
            s_claimedSlots.Clear();
        }
    }

    /// <summary>Slots a binding page has added a control to that the device
    /// does not hold yet (an Add the firmware refused, say). Shared, so the
    /// other binding page never adds into the same slot.</summary>
    private static readonly HashSet<int> s_claimedSlots = new();
    private static ulong? s_claimedFor;

    // Editable drafts (seeded from the VM's live values). A slot is "dirty" when
    // its draft differs from the applied device state.
    private readonly CsBinding[] _drafts = new CsBinding[CsLimits.MaxBindings];
    private readonly IrCommand[] _irDrafts = new IrCommand[CsLimits.MaxIrCommands];
    private readonly string[] _nameEdits = new string[CsLimits.MaxBindings];

    private readonly HashSet<int> _expanded = new();
    private readonly HashSet<int> _irExpanded = new();
    // Unlearned remote buttons that have a card (added, not yet learned or
    // removed). Kept apart from _irExpanded: collapsing such a card must not
    // free its sub, or the next Add reuses it and draws a second card.
    private readonly HashSet<int> _irAdded = new();

    private bool _building;
    private int? _applyingSlot;
    private int? _learningSub;

    // Per-slot / per-sub UI handles refreshed without a full rebuild.
    private readonly Dictionary<int, (Border Pill, Ellipse Dot, TextBlock Label)> _slotPills = new();
    private readonly Dictionary<int, TextBlock> _slotTitles = new();
    private readonly Dictionary<int, (Border Badge, FontIcon Icon)> _slotBadges = new();
    private readonly Dictionary<int, TextBlock> _slotSummaries = new();
    /// <summary>Why an applied control is not running, under its summary.</summary>
    private readonly Dictionary<int, TextBlock> _slotFaults = new();
    private readonly Dictionary<int, Button> _slotApply = new();
    /// <summary>Each card's remove button: removing a device-stored binding is a
    /// CS.BINDING SET, wired-only over Wi-Fi.</summary>
    private readonly Dictionary<int, Button> _slotDelete = new();
    private readonly Dictionary<int, StackPanel> _slotBodies = new();
    private readonly Dictionary<int, FrameworkElement> _slotCards = new();
    // Per-slot pin-combo refreshers: re-run a slot's GPIO pickers in place (e.g.
    // after another slot claims a pin) without recreating the card body.
    private readonly Dictionary<int, List<Action>> _pinRefreshers = new();
    // The picker that sets each of a slot's GPIOs, so a pin arriving from the
    // Overview or a conflict rings the control that sets it, as on every other
    // page. Keyed by whether it is the slot's second GPIO: an encoder has one
    // picker per pin, while a display has a single pair picker that both of its
    // pins resolve to.
    private readonly Dictionary<(int Slot, bool Second), ComboBox> _slotPinCombos = new();
    // The options that need two channels, shown and cleared as channels are ticked.
    private readonly Dictionary<int, Action> _channelOptions = new();

    // Live handles to the IR receiver's command section, so IR edits can rebuild
    // just that section in place instead of tearing down the whole cards panel
    // (which resets scroll / makes the section visibly jump).
    private StackPanel? _irSectionPanel;
    private int _irSectionSlot = -1;
    private Button? _addRemoteButton;
    private TextBlock? _irCountLabel;
    private int _irLeadingCount; // non-card children (count label + optional hint)
    private readonly Dictionary<int, FrameworkElement> _irCommandCards = new();
    private readonly Dictionary<int, StackPanel> _irBodies = new();
    private readonly Dictionary<int, (Border Chip, TextBlock Label)> _irChips = new();
    private readonly Dictionary<int, Button> _irLearnButtons = new();
    private readonly Dictionary<int, TextBlock> _irTitles = new();
    private readonly Dictionary<int, Button> _irApply = new();

    public ControlSurfacesPanel(MainViewModel vm, CsSection section)
    {
        _vm = vm;
        _section = section;
        InitializeComponent();
        HookReloadCounter(vm);
        _seenGeneration = s_reloadGeneration;
        _seenStateGeneration = s_stateGeneration;

        // Subscriptions live on Loaded/Unloaded, not the constructor: the settings
        // shell caches page instances and detaches them from the visual tree when
        // you navigate away, so a constructor-only subscription would survive but
        // a Loaded-only rebuild wouldn't. Same convention as every SettingsModule.
        Loaded += OnPanelLoaded;
        Unloaded += OnPanelUnloaded;

        SeedDrafts();
        BuildAll();
    }

    private void OnPanelLoaded(object sender, RoutedEventArgs e)
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.ControlSurfacesReloaded -= OnReloaded;
        _vm.ControlSurfacesReloaded += OnReloaded;
        _vm.ChannelNameChanged -= OnChannelNameChanged;
        _vm.ChannelNameChanged += OnChannelNameChanged;
        StateChanged -= OnSiblingStateChanged;
        StateChanged += OnSiblingStateChanged;
        _vm.CsAuxChanged -= OnAuxChanged;
        _vm.CsAuxChanged += OnAuxChanged;
        _vm.PinMapChanged -= OnPinMapChanged;
        _vm.PinMapChanged += OnPinMapChanged;
        // Unloaded dropped the watches; cards kept since still need them.
        foreach (var slot in _pinRefreshers.Keys) WatchCsSlot(slot);
        WatchNextSlot();

        if (_section == CsSection.Macros)
        {
            RefreshArmSwitch();
            // Nothing followed them while the page was away.
            if (_vm.IsDeviceConnected) ReadAutomations();
        }

        // Catch up on anything that happened while we were detached.
        if (_seenGeneration != s_reloadGeneration)
        {
            TakeReload();
        }
        else
        {
            // A disconnect alone publishes no reload.
            ShowAvailability();
            // Short of a whole reload, an edit made elsewhere still has to reach
            // this page's pickers before it is shown again.
            if (_seenStateGeneration != s_stateGeneration) RefreshForSiblingState();
            RefreshStatusIndicators();
            // The aux page is not told about live aux changes while detached.
            if (_section == CsSection.Aux && _vm.IsDeviceConnected) _ = Task.Run(_vm.RefreshCsAux);
        }
    }

    private void OnPanelUnloaded(object sender, RoutedEventArgs e)
    {
        _vm.PinMapChanged -= OnPinMapChanged;
        UnwatchAllCsSlots();
        StopMacroPoll();
        _automationPoll?.Stop();
        StopDisplayPoll();
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.ControlSurfacesReloaded -= OnReloaded;
        _vm.ChannelNameChanged -= OnChannelNameChanged;
        StateChanged -= OnSiblingStateChanged;
        _vm.CsAuxChanged -= OnAuxChanged;
    }

    /// <summary>Another section changed something this one displays. Refresh in
    /// place only — reseeding would discard drafts the user hasn't applied.</summary>
    private void OnSiblingStateChanged(ControlSurfacesPanel source)
    {
        if (ReferenceEquals(source, this)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshForSiblingState();
            RefreshStatusIndicators();
        });
    }

    /// <summary>Restate what this section renders from another one's state.</summary>
    private void RefreshForSiblingState()
    {
        // Nothing to restate from; the read that brings the tables back does it.
        if (!_vm.CsConfigRead) return;
        _seenStateGeneration = s_stateGeneration;
        if (_section is CsSection.Bindings or CsSection.Aux)
        {
            // The other binding page may have added, changed or removed a slot
            // this one does not show; its draft here has to follow, or the next
            // Add would pick that slot again.
            ReseedForeignSlots();
            RefreshAuxDrivenBy();
            // An aux output's name titles the pages that show it.
            RelabelDisplayHomePages();
        }
        // Their auxiliary outputs come from the other binding page.
        RefreshTargetViews();
    }

    /// <summary>A channel was renamed (sidebar edit, preset load, or a device
    /// push) — relabel everything here that shows a channel name.</summary>
    private void OnChannelNameChanged(int channelId) =>
        DispatcherQueue.TryEnqueue(RefreshChannelLabels);

    private void OnReloaded() => DispatcherQueue.TryEnqueue(TakeReload);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CsStatus)
            || e.PropertyName == nameof(MainViewModel.CsExtStatus))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshStatusIndicators();
                // One that started by itself, or from a button.
                if (_section == CsSection.Macros && _vm.CsRunningMacro != null) StartMacroPoll();
            });
        }
        else if (e.PropertyName == nameof(MainViewModel.CsAutoStatus))
        {
            if (_section != CsSection.Macros) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshArmSwitch();
                RefreshMacroIndicators();
            });
        }
        else if (e.PropertyName == nameof(MainViewModel.IsDeviceConnected))
        {
            // The body comes back with the tables, which are read on every connect.
            if (!_vm.IsDeviceConnected) DispatcherQueue.TryEnqueue(() =>
            {
                ShowAvailability();
                RefreshArmSwitch();
                RefreshStatusIndicators();
            });
        }
        else if (e.PropertyName == nameof(MainViewModel.CsDisplayStatus))
        {
            DispatcherQueue.TryEnqueue(RefreshDisplayStateRow);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsOverWifi))
        {
            // Bindings are wired-only over Wi-Fi: Add, Apply, remove and the pin
            // pickers follow the link, in place.
            DispatcherQueue.TryEnqueue(() =>
            {
                BuildAddMenu();
                RefreshStatusIndicators();
                RefreshOtherSlotPins(-1);
            });
        }
    }

    // ── Top-level build ──────────────────────────────────────────────────────

    private void BuildAll()
    {
        if (!ShowAvailability()) return;
        _builtFor = _vm.CsGeneration;

        // Only this panel's section is built. The others stay collapsed and their
        // card dictionaries stay empty — every refresh path already skips slots it
        // has no card for, so they no-op rather than misbehave.
        BindingsSection.Visibility = Vis(_section is CsSection.Bindings or CsSection.Aux);
        if (_section is CsSection.Bindings or CsSection.Aux)
        {
            ApplySectionText();
            BuildAddMenu();
            RebuildCards();
        }
        MacrosSection.Visibility = Vis(_section == CsSection.Macros && _vm.CsMacrosSupported);
        if (_section == CsSection.Macros)
        {
            ApplyAutomationsText();
            RebuildMacroCards();
            // The help says it.
            StoredNote.Visibility = Visibility.Collapsed;
            RefreshArmSwitch();
        }
        RefreshStatusIndicators();
    }

    private static Visibility Vis(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Open or close an InfoBar and take it out of the layout when closed.
    /// A closed InfoBar draws nothing but still counts as a child, so the enclosing
    /// StackPanel's Spacing reserves a gap for it — which is what pushed the
    /// section text down from the page title.</summary>
    private static void SetBar(InfoBar bar, bool open)
    {
        bar.IsOpen = open;
        bar.Visibility = Vis(open);
    }

    /// <summary>The message bar is user-dismissable, and closing it that way sets
    /// IsOpen without going through <see cref="SetBar"/>.</summary>
    private void OnMessageBarClosed(InfoBar sender, InfoBarClosedEventArgs args) =>
        sender.Visibility = Visibility.Collapsed;

    private void BuildAddMenu()
    {
        if (_vm.CsCaps is not { } caps) return;
        AddFlyout.Items.Clear();
        foreach (CsType t in Enum.GetValues<CsType>())
        {
            if (t == CsType.None) continue;
            if ((int)t >= caps.TypeCount) continue;
            // Aux outputs have a page of their own, and only them.
            if (IsAuxType(t) != (_section == CsSection.Aux)) continue;
            // One IR receiver max — hide once configured.
            if (t == CsType.Ir && (!_vm.CsIrSupported || AnyIrReceiver())) continue;
            // One display per device, likewise (CS_STATUS_DISPLAY_IN_USE).
            if (t == CsType.Display && (!_vm.CsDisplaySupported || AnyDisplay())) continue;
            var item = new MenuFlyoutItem
            {
                Text = TypeName(t),
                Tag = t,
                Icon = new FontIcon { Glyph = TypeGlyph(t) },
            };
            item.Click += (_, _) => AddControl(t);
            AddFlyout.Items.Add(item);
        }
        bool full = FirstFreeSlot() < 0;
        AddButton.IsEnabled = !full && AddFlyout.Items.Count > 0 && _vm.IsDeviceConnected && BindingWritable;
        ToolTipService.SetToolTip(AddButton, _vm.WiredOnlyReason(VC.CS.BINDING));
        SlotsFullText.Text = $"All {_vm.CsSlotCount} controls are in use. Remove one to add another.";
        SlotsFullText.Visibility = Vis(full);
        WatchNextSlot();
    }

    /// <summary>The slot a new control takes, asked about ahead so that the
    /// control starts on pins that are free.</summary>
    private void WatchNextSlot()
    {
        if (_section != CsSection.Macros && FirstFreeSlot() is >= 0 and var next) WatchCsSlot(next);
    }

    private void RebuildCards()
    {
        _building = true;
        try
        {
            CardsPanel.Children.Clear();
            _slotPills.Clear();
            _slotTitles.Clear();
            _slotBadges.Clear();
            _slotSummaries.Clear();
            _slotFaults.Clear();
            _slotApply.Clear();
            _slotDelete.Clear();
            _slotBodies.Clear();
            _slotCards.Clear();
            _pinRefreshers.Clear();
            _slotPinCombos.Clear();
            _channelOptions.Clear();
            _targetViews.Clear();
            // The display card's own handles go with the cards: a rebuild that no
            // longer draws one would otherwise leave the config sections pointing
            // at a panel that is no longer in the tree.
            ClearDisplayHandles();

            int shown = 0;
            for (int slot = 0; slot < _vm.CsSlotCount; slot++)
            {
                if (!ShowsSlot(slot)) continue;
                CardsPanel.Children.Add(BuildSlotCard(slot));
                shown++;
            }
            EmptyHint.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _building = false; }
        RefreshStatusIndicators();
    }

    // ── One slot card ────────────────────────────────────────────────────────

    private FrameworkElement BuildSlotCard(int slot)
    {
        var draft = _drafts[slot];
        var expander = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _expanded.Contains(slot),
        };
        expander.Expanding += (_, _) =>
        {
            _expanded.Add(slot);
            Reveal.Bring(expander);
            UpdateDisplayPoll();
        };
        expander.Collapsed += (_, _) => { _expanded.Remove(slot); UpdateDisplayPoll(); };

        expander.Header = BuildCardHeader(slot);
        expander.Content = BuildCardBody(slot);
        _slotCards[slot] = expander;
        return expander;
    }

    private FrameworkElement BuildCardHeader(int slot)
    {
        var draft = _drafts[slot];
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 8, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Tinted type-icon badge, which is also the menu that changes the type.
        var icon = new FontIcon
        {
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Child = icon,
        };
        _slotBadges[slot] = (badge, icon);
        PaintBadge(slot);
        var badgeButton = new Button
        {
            Content = badge,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(badgeButton, "Change the component type");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(badgeButton, "Change the component type");
        var typeMenu = new MenuFlyout();
        // Built as it opens: which types may be offered depends on the other slots.
        typeMenu.Opening += (_, _) => FillTypeMenu(typeMenu, slot);
        badgeButton.Flyout = typeMenu;
        Grid.SetColumn(badgeButton, 0);
        grid.Children.Add(badgeButton);

        // Title (custom name or type) + live binding summary.
        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var title = new TextBlock
        {
            Text = SlotTitle(slot),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var summary = new TextBlock
        {
            Text = SlotSummary(slot),
            FontSize = 11,
            Foreground = SecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleStack.Children.Add(title);
        titleStack.Children.Add(summary);
        titleStack.Children.Add(_slotFaults[slot] = WarningLine(""));
        _slotTitles[slot] = title;
        _slotSummaries[slot] = summary;
        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        // Status pill (dot + label in a tinted capsule).
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var pillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pillContent.Children.Add(dot);
        pillContent.Children.Add(label);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = pillContent,
        };
        _slotPills[slot] = (pill, dot, label);
        Grid.SetColumn(pill, 2);
        grid.Children.Add(pill);

        // Delete.
        var del = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(del, "Remove this control");
        del.Click += (_, _) => RemoveControl(slot);
        _slotDelete[slot] = del;
        RefreshDeleteButton(slot, del);
        Grid.SetColumn(del, 3);
        grid.Children.Add(del);

        return grid;
    }

    private FrameworkElement BuildCardBody(int slot)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        _slotBodies[slot] = panel;
        PopulateSlotBody(slot);
        return panel;
    }

    /// <summary>Fill (or refill) a slot card's body in place. Used instead of a full
    /// <see cref="RebuildCards"/> when only this card's options change (noun / action /
    /// operand range) so the card and scroll position don't jump.</summary>
    private void PopulateSlotBody(int slot)
    {
        if (!_slotBodies.TryGetValue(slot, out var panel)) return;
        _building = true;
        try
        {
            panel.Children.Clear();
            // The rows below register their own again; a noun without channels
            // simply won't.
            _pinRefreshers.Remove(slot);
            _slotPinCombos.Remove((slot, false));
            _slotPinCombos.Remove((slot, true));
            _channelOptions.Remove(slot);
            _targetViews.Remove(SlotKey(slot));
            var draft = _drafts[slot];

            panel.Children.Add(BuildIdentityRows(slot));
            // The display card opens with a ruled section heading of its own, so
            // the divider here would sit right on top of it as a double line.
            if (draft.Type != CsType.Display) panel.Children.Add(Divider());

            if (draft.Type == CsType.Ir)
            {
                // IR receiver: pin + invert, then the remote-button table.
                panel.Children.Add(BuildPinRows(slot));
                panel.Children.Add(FlagToggle(slot, CsFlags.Invert, "On when the pin is low (active low, with pull-up)"));
                panel.Children.Add(BuildApplyRow(slot));
                panel.Children.Add(BuildIrCommandsSection(slot));
            }
            else if (draft.Type == CsType.Display)
            {
                // Also a container: the panel's wiring and identity, then what it
                // shows (config + pages), which apply as they are edited.
                PopulateDisplayBody(slot, panel);
            }
            else if (draft.IsAux)
            {
                // A container too: the output's live switch, then its pin, sense,
                // timing and power-on behaviour, then what drives it.
                PopulateAuxBody(slot, panel);
            }
            else
            {
                var nd = _vm.CsNounDescFor(draft.Noun);

                panel.Children.Add(BuildNounRow(slot));
                if (nd != null)
                {
                    var actions = ValidActions(draft.Type, nd);
                    if (actions.Count > 1) panel.Children.Add(BuildActionRow(slot, actions));
                    if (nd.IsTargeted) panel.Children.Add(BuildTargetRows(SlotTargets(slot), nd));
                    if (draft.Type == CsType.Button) panel.Children.Add(BuildEventRow(slot));
                    panel.Children.Add(BuildPinRows(slot));
                    var operand = BuildOperandRows(slot, nd);
                    if (operand != null) panel.Children.Add(operand);
                    if (SupportsIndicatorDelay(draft))
                        panel.Children.Add(BuildDelayRows(slot));
                    // The ceiling scales whatever duty the action worked out, so
                    // it belongs to the LED rather than to any one action.
                    if (draft.Type == CsType.LedPwm)
                        panel.Children.Add(BuildBrightnessCeilingRow(slot));
                    panel.Children.Add(BuildFlagRows(slot, nd));
                    var note = DisplayNounNote(draft);
                    if (note != null) panel.Children.Add(note);
                }
                panel.Children.Add(BuildApplyRow(slot));
            }
        }
        finally { _building = false; }
        RefreshStatusIndicators();
    }

    // ── Editor rows ──────────────────────────────────────────────────────────

    /// <summary>Name row shown at the top of every slot card's body. The component
    /// type is fixed when the control is added.</summary>
    private FrameworkElement BuildIdentityRows(int slot)
    {
        var nameBox = new TextBox
        {
            PlaceholderText = "Name (optional)",
            Text = _nameEdits[slot],
            MinWidth = 220,
        };
        nameBox.LostFocus += (_, _) => CommitName(slot, nameBox.Text);
        nameBox.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) CommitName(slot, nameBox.Text); };
        return Row("Name", nameBox);
    }

    private static Border Divider() => new()
    {
        Height = 1,
        Margin = new Thickness(0, 2, 0, 2),
        Background = Application.Current.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var b) && b is Brush br
            ? br : new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
    };

    private FrameworkElement BuildNounRow(int slot)
    {
        var draft = _drafts[slot];
        var button = NounMenuButton(AvailableNouns(draft.Type).Select(n => n.noun), draft.Type, draft.Noun,
            noun => ChangeNoun(slot, noun));
        ToolTipService.SetToolTip(button, "The device function assigned to this control.");
        return Row("Assigned function", button);
    }

    /// <summary>The function menu: one submenu per family, in the macOS
    /// Console's order, or a flat list when only one family has anything for
    /// this kind of control. The button reads the chosen function's full name.</summary>
    /// <param name="label">The button's caption for a noun; its full name by default.</param>
    private static DropDownButton NounMenuButton(IEnumerable<int> nouns, CsType type, int current, Action<int> pick,
                                                 double minWidth = 220, Func<int, string>? label = null,
                                                 IReadOnlyList<CsNounInfo.Category>? categories = null)
    {
        var available = nouns.ToHashSet();
        return new DropDownButton
        {
            Content = available.Contains(current) ? (label?.Invoke(current) ?? CsNounInfo.Name(current, type)) : "Choose a function",
            MinWidth = minWidth,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Flyout = NounFlyout(available, type, current, pick, categories),
        };
    }

    /// <summary>The menu by itself, for a button that adds something.</summary>
    /// <param name="current">The noun to tick, or null for a menu without ticks,
    /// which would only leave their space empty.</param>
    /// <param name="categories">The families in another order than the controls'.</param>
    private static MenuFlyout NounFlyout(IEnumerable<int> nouns, CsType type, int? current, Action<int> pick,
                                         IReadOnlyList<CsNounInfo.Category>? categories = null)
    {
        var available = nouns.ToHashSet();
        var families = (categories ?? CsNounInfo.Categories)
            .Select(c => (Category: (CsNounInfo.Category?)c, Nouns: c.Nouns.Select(n => (int)n).Where(available.Contains).ToList()))
            .Where(f => f.Nouns.Count > 0)
            .ToList();
        var listed = families.SelectMany(f => f.Nouns).ToHashSet();
        var other = available.Where(n => !listed.Contains(n)).OrderBy(n => n).ToList();
        if (other.Count > 0) families.Add((null, other));

        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        MenuFlyoutItemBase Item(int noun, CsNounInfo.Category? family)
        {
            string text = family == null ? CsNounInfo.Name(noun, type) : CsNounInfo.MenuLabel(noun, type, family);
            if (current == null)
            {
                var plain = new MenuFlyoutItem { Text = text };
                plain.Click += (_, _) => pick(noun);
                return plain;
            }
            var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = noun == current };
            item.Click += (_, _) =>
            {
                item.IsChecked = noun == current;
                if (noun != current) pick(noun);
            };
            return item;
        }
        if (families.Count <= 1)
        {
            foreach (int noun in families.SelectMany(f => f.Nouns)) flyout.Items.Add(Item(noun, null));
        }
        else
        {
            foreach (var (family, members) in families)
            {
                var sub = new MenuFlyoutSubItem { Text = family?.Title ?? "Other" };
                Controls.QuickSubmenu.Attach(sub);
                foreach (int noun in members) sub.Items.Add(Item(noun, family));
                flyout.Items.Add(sub);
            }
        }
        return flyout;
    }

    private FrameworkElement BuildActionRow(int slot, List<CsAction> actions)
    {
        var draft = _drafts[slot];
        var combo = new ComboBox { MinWidth = 180 };
        int sel = -1;
        for (int i = 0; i < actions.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = ActionName(actions[i], draft.Noun), Tag = actions[i] });
            if ((byte)actions[i] == draft.Action) sel = i;
        }
        if (sel < 0) sel = 0;
        combo.SelectedIndex = sel;
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is ComboBoxItem it && it.Tag is CsAction a)
                ChangeAction(slot, a);
        };
        return Row(draft.Type is CsType.Led or CsType.LedPwm ? "Indicator behaviour" : "Control behaviour", combo);
    }

    private FrameworkElement BuildEventRow(int slot)
    {
        var draft = _drafts[slot];
        var combo = new ComboBox { MinWidth = 180 };
        combo.Items.Add(new ComboBoxItem { Content = "Press", Tag = CsEvent.Press });
        combo.Items.Add(new ComboBoxItem { Content = "Long press", Tag = CsEvent.Long });
        combo.Items.Add(new ComboBoxItem { Content = "Double press", Tag = CsEvent.Double });
        combo.SelectedIndex = Math.Clamp((int)draft.Event, 0, 2);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is ComboBoxItem it && it.Tag is CsEvent ev)
            { _drafts[slot].Event = (byte)ev; RefreshStatusIndicators(); }
        };
        return Row("Press type", combo);
    }

    private FrameworkElement BuildPinRows(int slot)
    {
        var draft = _drafts[slot];
        var caps = _vm.CsCaps!;
        var typeDesc = caps.DescFor(draft.Type);
        bool twoPins = typeDesc?.PinCount == 2;
        bool adcOnly = typeDesc?.PinClass == CsPinClass.Adc;

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Row(twoPins ? "First GPIO pin (A)" : "GPIO pin",
            PinCombo(slot, adcOnly, isSecond: false)));
        if (twoPins)
            panel.Children.Add(Row("Second GPIO pin (B)", PinCombo(slot, adcOnly, isSecond: true)));
        return panel;
    }

    private ComboBox PinCombo(int slot, bool adcOnly, bool isSecond)
    {
        var combo = new ComboBox { MinWidth = 160 };

        // Fill (or refill) from the board's CS.BINDING_PIN_AVAIL for this slot
        // and type. Called on build and again in place whenever the pin map
        // moves, so the options stay current without recreating the card body
        // (which would flash its Apply buttons).
        void Populate()
        {
            var draft = _drafts[slot];
            byte current = isSecond ? draft.Gpio1 : draft.Gpio0;
            PinPicker.Bind(combo, PinCandidates(slot, isSecond), current, _vm.PinEditUnavailableReason(PinFunction.ControlSurface));
        }
        Populate();
        WatchCsSlot(slot);

        combo.SelectionChanged += (_, _) =>
        {
            if (_building || PinPicker.SelectedPin(combo) is not byte pin) return;
            if (isSecond) _drafts[slot].Gpio1 = pin; else _drafts[slot].Gpio0 = pin;
            RefreshStatusIndicators();
            // The sibling channel's list leaves this pin out.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pinRefreshers.TryGetValue(slot, out var mine)) return;
                _building = true;
                try { foreach (var r in mine) r(); }
                finally { _building = false; }
            });
        };

        if (!_pinRefreshers.TryGetValue(slot, out var list))
            _pinRefreshers[slot] = list = new List<Action>();
        list.Add(Populate);
        _slotPinCombos[(slot, isSecond)] = combo;
        return combo;
    }

    /// <summary>Pin rows for one role of a binding: the board's answer for this
    /// slot and type (it owns the ADC, PWM-slice, mux and button-sharing rules),
    /// with the sibling encoder pin left out so the two channels can't collide.
    /// A button may also join a pin other buttons hold.</summary>
    private IReadOnlyList<PinChoice> PinCandidates(int slot, bool isSecond)
    {
        var d = _drafts[slot];
        bool twoPin = (_vm.CsCaps?.DescFor(d.Type)?.PinCount ?? 1) >= 2;
        byte current = isSecond ? d.Gpio1 : d.Gpio0;
        byte? sibling = twoPin ? (isSecond ? d.Gpio0 : d.Gpio1) : null;
        var avail = _vm.CsPinAvail(slot, d.Type);
        return _vm.PinChoices(avail, PinPickerMode.Claim, PinFunction.ControlSurface, slot,
                current == CsLimits.GpioUnused ? null : current, isSecond ? 1 : 0,
                extraFree: d.Type == CsType.Button ? avail?.Shareable ?? 0 : 0)
            .Where(c => c.Pin != sibling).ToList();
    }

    // ── Pin map watching ──

    private readonly HashSet<int> _csWatched = new();

    /// <summary>Keep the board's availability for a slot with a pin editor fresh.</summary>
    private void WatchCsSlot(int slot)
    {
        if (_csWatched.Add(slot)) _vm.WatchCsPins(slot);
    }

    private void UnwatchCsSlot(int slot)
    {
        if (_csWatched.Remove(slot)) _vm.UnwatchCsPins(slot);
    }

    private void UnwatchAllCsSlots()
    {
        foreach (var slot in _csWatched) _vm.UnwatchCsPins(slot);
        _csWatched.Clear();
    }

    /// <summary>The board's map moved: refill every pin picker in place.</summary>
    private void OnPinMapChanged() => DispatcherQueue.TryEnqueue(() => RefreshOtherSlotPins(-1));

    private FrameworkElement? BuildOperandRows(int slot, CsNounDesc nd)
    {
        var draft = _drafts[slot];
        var action = (CsAction)draft.Action;

        // Browse/Adjust takes its unit, step law and range from whatever page is
        // on screen when the event fires, so there is nothing to set here — and
        // the firmware rejects the binding if anything is.
        if (draft.Noun == (byte)CsNoun.PageValue) return null;

        // Span (pot ADJUST / PWM IND_LEVEL): rangeMin/rangeMax over the noun range.
        if (action is CsAction.Adjust or CsAction.IndLevel && nd.Kind == CsKind.Continuous)
            return BuildSpanRows(slot, nd);

        // Step (encoder STEP, button INC/DEC).
        if (action is CsAction.Step or CsAction.Inc or CsAction.Dec)
            return BuildStepRow(slot, nd);

        // Value (SET / MOMENTARY / IND_EQUALS / IND_ABOVE).
        if (action is CsAction.Set or CsAction.Momentary or CsAction.IndEquals or CsAction.IndAbove)
            return BuildValueRow(slot, nd);

        // Toggle / Follow / Trigger have no operand.
        return null;
    }

    private FrameworkElement BuildSpanRows(int slot, CsNounDesc nd)
    {
        var draft = _drafts[slot];
        var panel = new StackPanel { Spacing = 8 };
        bool custom = !(draft.RangeMin == 0 && draft.RangeMax == 0);

        var toggle = new CheckBox { Content = "Limit to a custom range", IsChecked = custom };
        panel.Children.Add(toggle);

        var minBox = NumberField(CsWire.DecodeValue(draft.RangeMin, nd.Unit), nd.Unit, v =>
        { _drafts[slot].RangeMin = CsWire.EncodeValue(v, nd.Unit); RefreshStatusIndicators(); });
        var maxBox = NumberField(CsWire.DecodeValue(draft.RangeMax, nd.Unit), nd.Unit, v =>
        { _drafts[slot].RangeMax = CsWire.EncodeValue(v, nd.Unit); RefreshStatusIndicators(); });

        var minRow = Row("Lowest value", minBox);
        var maxRow = Row("Highest value", maxBox);
        minRow.Visibility = maxRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(minRow);
        panel.Children.Add(maxRow);

        toggle.Checked += (_, _) =>
        {
            if (_building) return;
            // Seed a sensible span from the noun's full range.
            _drafts[slot].RangeMin = nd.MinQ; _drafts[slot].RangeMax = nd.MaxQ;
            PopulateSlotBody(slot);
        };
        toggle.Unchecked += (_, _) =>
        {
            if (_building) return;
            _drafts[slot].RangeMin = 0; _drafts[slot].RangeMax = 0;
            PopulateSlotBody(slot);
        };
        return panel;
    }

    private FrameworkElement BuildStepRow(int slot, CsNounDesc nd)
    {
        var draft = _drafts[slot];
        if (nd.Kind == CsKind.Enum || nd.Unit == CsUnit.None)
        {
            var box = NumberField(ShownStep(draft.Step, nd.Unit), CsUnit.None, v =>
            { _drafts[slot].Step = CsWire.EncodeStep(v, nd.Unit); RefreshStatusIndicators(); });
            return Row("Step size (positions)", box);
        }
        // Hz/Q step is in octaves; dB/%/ms linear.
        string label = CsWire.UnitStepsInOctaves(nd.Unit) ? "Step size (octaves)" : StepLabel(nd.Unit);
        var stepBox = NumberField(ShownStep(draft.Step, nd.Unit), CsUnit.None, v =>
        { _drafts[slot].Step = CsWire.EncodeStep(v, nd.Unit); RefreshStatusIndicators(); });
        return Row(label, stepBox);
    }

    private FrameworkElement BuildValueRow(int slot, CsNounDesc nd)
    {
        var draft = _drafts[slot];
        if (nd.Kind == CsKind.Bool)
        {
            var combo = new ComboBox { MinWidth = 120 };
            combo.Items.Add(new ComboBoxItem { Content = CsNounInfo.BoolLabel(draft.Noun, false), Tag = (short)0 });
            combo.Items.Add(new ComboBoxItem { Content = CsNounInfo.BoolLabel(draft.Noun, true), Tag = (short)1 });
            combo.SelectedIndex = draft.Value != 0 ? 1 : 0;
            combo.SelectionChanged += (_, _) =>
            {
                if (_building) return;
                if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v)
                { _drafts[slot].Value = v; RefreshStatusIndicators(); }
            };
            return Row(ValueLabel(draft.Action, CsUnit.None), combo);
        }
        if (nd.Kind == CsKind.Enum)
        {
            var combo = new ComboBox { MinWidth = 120 };
            for (int i = 0; i < Math.Max(1, (int)nd.EnumCount); i++)
                combo.Items.Add(new ComboBoxItem { Content = EnumLabel(draft.Noun, i), Tag = (short)i });
            combo.SelectedIndex = Math.Clamp((int)draft.Value, 0, Math.Max(0, nd.EnumCount - 1));
            combo.SelectionChanged += (_, _) =>
            {
                if (_building) return;
                if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v)
                { _drafts[slot].Value = v; RefreshStatusIndicators(); }
            };
            return Row(draft.Noun == (byte)CsNoun.Macro ? "Automation" : ValueLabel(draft.Action, CsUnit.None), combo);
        }
        var box = NumberField(CsWire.DecodeValue(draft.Value, nd.Unit), nd.Unit, v =>
        { _drafts[slot].Value = CsWire.EncodeValue(v, nd.Unit); RefreshStatusIndicators(); });
        return Row(ValueLabel(draft.Action, nd.Unit), box);
    }

    private FrameworkElement BuildFlagRows(int slot, CsNounDesc nd)
    {
        var draft = _drafts[slot];
        var action = (CsAction)draft.Action;
        var panel = new StackPanel { Spacing = 2 };

        panel.Children.Add(FlagToggle(slot, CsFlags.Invert,
            draft.Type is CsType.Led or CsType.LedPwm ? "Lit when the pin is low (active low)"
            : draft.Type == CsType.Button ? "Pressed when the pin is low (active low, with pull-up)" : "On when the pin is low (active low, with pull-up)"));

        if (draft.Type is CsType.Pot or CsType.Encoder)
            panel.Children.Add(FlagToggle(slot, CsFlags.Reverse, "Reverse direction"));
        if (draft.Type == CsType.Encoder)
            panel.Children.Add(FlagToggle(slot, CsFlags.Accel, "Turn faster for bigger steps"));
        if (nd.Kind == CsKind.Enum && action is CsAction.Step or CsAction.Inc or CsAction.Dec)
            panel.Children.Add(FlagToggle(slot, CsFlags.Wrap, "Start over after the last one"));
        if (draft.Type == CsType.Button && action is CsAction.Inc or CsAction.Dec && draft.Event == (byte)CsEvent.Press)
            panel.Children.Add(FlagToggle(slot, CsFlags.Repeat, "Keep repeating while held"));

        // How several channels go together. A linked set moves as one whatever the
        // first says, so it is not offered there unless the record has it.
        CheckBox? match = null, all = null;
        if (nd.IsTargeted && action == CsAction.Adjust && nd.Kind == CsKind.Continuous)
        {
            match = FlagToggle(slot, CsFlags.MatchAbs, "Set every channel to the same value");
            ToolTipService.SetToolTip(match, "Otherwise the channels move together and keep the differences between them.");
            panel.Children.Add(match);
        }
        if (nd.IsTargeted && action is CsAction.IndEquals or CsAction.IndAbove)
        {
            all = FlagToggle(slot, CsFlags.RequireAll, "Light only when every channel matches");
            ToolTipService.SetToolTip(all, "Otherwise one matching channel is enough.");
            panel.Children.Add(all);
        }
        void RefreshOptions()
        {
            var d = _drafts[slot];
            bool several = CsChannelLayout.Count(d.Targets) > 1;
            if (match != null)
            {
                bool set = d.Flags.HasFlag(CsFlags.MatchAbs);
                match.IsChecked = set;
                match.Visibility = Vis(several && (set || !_vm.CsLayout.IsOneLink(d.Targets, nd, d.Noun, d.Index)));
            }
            if (all != null)
            {
                all.IsChecked = d.Flags.HasFlag(CsFlags.RequireAll);
                all.Visibility = Vis(several);
            }
        }
        RefreshOptions();
        if (match != null || all != null) _channelOptions[slot] = RefreshOptions;

        return panel;
    }

    /// <summary>Turn-on and turn-off delays (caps v8 for LED indicators, caps
    /// v18 for aux outputs): the condition must hold this long before the
    /// output follows it. Entered as minutes and seconds; the wire counts 0.1 s
    /// in a uint16, so the most is 109 min 13 s, and tenths set elsewhere show
    /// truncated. Seconds past 59 are accepted and carried into minutes.</summary>
    private FrameworkElement BuildDelayRows(int slot)
    {
        var panel = new StackPanel { Spacing = 8 };
        int max = (int)(ushort.MaxValue * CsLimits.IndicatorDelayUnitSeconds);
        string limit = $" Up to {max / 60} min {max % 60} s.";
        TextBlock caveat = null!;

        FrameworkElement Fields(string name, Func<ushort> read, Action<ushort> write, string tip)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            TextBox minutes = null!, seconds = null!;
            int Total() => (int)(read() * CsLimits.IndicatorDelayUnitSeconds);
            void Store(int totalSeconds)
            {
                write(EncodeIndicatorDelay(Math.Clamp(totalSeconds, 0, max)));
                minutes.Text = (Total() / 60).ToString(CultureInfo.InvariantCulture);
                seconds.Text = (Total() % 60).ToString(CultureInfo.InvariantCulture);
                caveat.Visibility = Vis(_drafts[slot].OnDelay != 0 || _drafts[slot].OffDelay != 0);
                RefreshStatusIndicators();
            }
            minutes = NumberField(Total() / 60, CsUnit.None, v => Store((int)Math.Round(v) * 60 + Total() % 60));
            seconds = NumberField(Total() % 60, CsUnit.None, v => Store(Total() / 60 * 60 + (int)Math.Round(v)));
            minutes.MinWidth = 56;
            seconds.MinWidth = 56;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(minutes, $"{name}, minutes");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(seconds, $"{name}, seconds");
            ToolTipService.SetToolTip(minutes, tip + limit);
            ToolTipService.SetToolTip(seconds, tip + limit);
            row.Children.Add(minutes);
            row.Children.Add(new TextBlock { Text = "min", FontSize = 11, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(seconds);
            row.Children.Add(new TextBlock { Text = "s", FontSize = 11, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center });
            return row;
        }

        panel.Children.Add(Row("Delay before turning on", Fields("Delay before turning on", () => _drafts[slot].OnDelay, v => _drafts[slot].OnDelay = v,
            "Hold off until the condition has been true this long. Any interruption restarts the delay.")));
        panel.Children.Add(Row("Delay before turning off", Fields("Delay before turning off", () => _drafts[slot].OffDelay, v => _drafts[slot].OffDelay = v,
            "Stay on until the condition has been false this long: long enough to hold an amplifier trigger on through quiet passages.")));
        caveat = new TextBlock
        {
            Text = "Applying or rebooting briefly releases the pin and restarts the timing from off. "
                 + "Driving an amplifier trigger, that is a power cycle.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush,
            Visibility = Vis(_drafts[slot].OnDelay != 0 || _drafts[slot].OffDelay != 0),
        };
        panel.Children.Add(caveat);
        return panel;
    }

    private static ushort EncodeIndicatorDelay(double seconds) =>
        (ushort)Math.Clamp(Math.Round(seconds / CsLimits.IndicatorDelayUnitSeconds), 0, ushort.MaxValue);

    /// <summary>Per-LED brightness ceiling (caps v12). The duty is scaled, not
    /// clipped, so a meter keeps its whole sweep and only its top end moves —
    /// which is how a panel of mismatched LEDs is evened out, and how the lot is
    /// dimmed for a dark room. The wire field's 0 means "unset", identical in
    /// effect to 100, so the box shows 100 for it and only ever writes a real
    /// percentage back.</summary>
    private FrameworkElement BuildBrightnessCeilingRow(int slot)
    {
        var draft = _drafts[slot];
        TextBox box = null!;
        box = NumberField(draft.BaseBright == 0 ? CsLimits.LedBrightMax : draft.BaseBright, CsUnit.None, v =>
        {
            byte pct = (byte)Math.Clamp(Math.Round(v), 1, CsLimits.LedBrightMax);
            _drafts[slot].BaseBright = pct;
            if (Math.Abs(pct - v) > 0.005) box.Text = FormatNumber(pct);
            RefreshStatusIndicators();
        });
        ToolTipService.SetToolTip(box,
            "Cap on how bright this LED gets, as a share of full. Everything below the cap scales with it.");
        return Row("Highest brightness allowed (%)", box);
    }

    /// <summary>A line under the editor for the two nouns whose behaviour depends
    /// on the panel rather than on the binding: what the control will actually do
    /// is a function of the display's own arming gate, which is edited on another
    /// card entirely.</summary>
    private FrameworkElement? DisplayNounNote(CsBinding b)
    {
        string? text = (CsNoun)b.Noun switch
        {
            CsNoun.PageValue => PageValueNote(b),
            CsNoun.DisplayPage => DisplayPageNote(b),
            CsNoun.DisplayEdit => (CsAction)b.Action is CsAction.IndEquals or CsAction.IndAbove
                ? "Lights while editing is armed."
                : "Arms editing of the page on screen. The panel disarms itself again after the "
                  + "editing timeout.",
            _ => null,
        };
        if (text == null) return null;
        return new TextBlock
        {
            Text = text,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = SecondaryBrush,
        };
    }

    /// <summary>Browse/Adjust does two jobs, and which one a control gets depends
    /// on the panel's own gate: with "Arm before editing" off it only ever
    /// adjusts, so a note promising page browsing would describe another config.</summary>
    private string? PageValueNote(CsBinding b)
    {
        bool gated = _vm.CsDisplayCfg.HasFlag(CsDisplayCfgFlags.EditGated);
        string press = PressWord(b);
        return (CsAction)b.Action switch
        {
            CsAction.Step => gated
                ? "Turn to move through pages, or to adjust the shown value once editing is armed."
                : "Turn to adjust the shown value.",
            CsAction.Inc => gated
                ? $"{press} for the next page, or to raise the shown value once editing is armed."
                : $"{press} to raise the shown value.",
            CsAction.Dec => gated
                ? $"{press} for the previous page, or to lower the shown value once editing is armed."
                : $"{press} to lower the shown value.",
            // Toggle is the one action here the device cannot validate up front:
            // the page it lands on isn't known until the press, and the firmware
            // silently no-ops it on anything but an on/off item.
            CsAction.Toggle => gated
                ? $"{press} to toggle the shown value, once editing is armed. Only acts on a page "
                  + "showing an on/off setting."
                : $"{press} to toggle the shown value. Only acts on a page showing an on/off setting.",
            _ => null,
        };
    }

    /// <summary>The page noun names the panel, not a position in a list: the
    /// generic enum wording ("select the next Show Page") reads as nonsense once
    /// the noun itself says "show".</summary>
    private string? DisplayPageNote(CsBinding b)
    {
        string press = PressWord(b), page = DisplayPageName(b.Value);
        return (CsAction)b.Action switch
        {
            CsAction.Step => "Turn to move through the pages on screen.",
            CsAction.Inc => $"{press} to show the next page.",
            CsAction.Dec => $"{press} to show the previous page.",
            CsAction.Set => $"{press} to show {page}.",
            CsAction.IndEquals => $"Lights while {page} is on screen.",
            _ => null,
        };
    }

    /// <summary>"page 2 (Sub Trim)" inside a sentence.</summary>
    private string DisplayPageName(int index) =>
        index >= 0 && index < _vm.CsDisplayPages.Count && _vm.CsDisplayPages[index] is { IsActive: true } shown
            ? $"page {index + 1} ({_vm.CsDisplayPageSummary(shown)})" : $"page {index + 1}";

    /// <summary>"Press" / "Long-press" / "Double-press" for a button binding's
    /// gesture; anything else is simply pressed.</summary>
    private static string PressWord(CsBinding b) =>
        b.Type != CsType.Button ? "Press"
        : (CsEvent)b.Event switch
        {
            CsEvent.Long => "Long-press",
            CsEvent.Double => "Double-press",
            _ => "Press",
        };

    private CheckBox FlagToggle(int slot, CsFlags flag, string label)
    {
        var cb = new CheckBox { Content = label, IsChecked = _drafts[slot].Flags.HasFlag(flag) };
        cb.Checked += (_, _) => { _drafts[slot].Flags |= flag; RefreshStatusIndicators(); };
        cb.Unchecked += (_, _) => { _drafts[slot].Flags &= ~flag; RefreshStatusIndicators(); };
        return cb;
    }

    private FrameworkElement BuildApplyRow(int slot)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (_drafts[slot].Type == CsType.Ir)
        {
            var addBtn = new Button { Content = "Add Remote Button" };
            addBtn.Click += (_, _) => AddIrCommand(slot);
            addBtn.IsEnabled = _vm.CsStatus?.IsSlotActive(slot) == true && FirstFreeIrSub() >= 0;
            _addRemoteButton = addBtn;
            panel.Children.Add(addBtn);
        }
        var revert = new Button { Content = "Revert" };
        revert.Click += (_, _) => RevertSlot(slot);
        var apply = new Button { Content = "Apply", Style = AccentStyle };
        apply.Click += (_, _) => _ = ApplySlotAsync(slot);
        _slotApply[slot] = apply;
        panel.Children.Add(revert);
        panel.Children.Add(apply);
        return panel;
    }

    // ── IR command table ─────────────────────────────────────────────────────

    private FrameworkElement BuildIrCommandsSection(int slot)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        _irSectionPanel = panel;
        _irSectionSlot = slot;
        PopulateIrCommandsSection();
        return panel;
    }

    /// <summary>Fill (or refill) the IR receiver's remote-button list in place.
    /// Used instead of a full <see cref="RebuildCards"/> for IR-only edits so the
    /// receiver card and scroll position don't jump.</summary>
    private void PopulateIrCommandsSection()
    {
        if (_irSectionPanel is not { } panel) return;
        int slot = _irSectionSlot;
        _building = true;
        try
        {
            panel.Children.Clear();
            _irCommandCards.Clear();
            _irBodies.Clear();
            _irChips.Clear();
            _irLearnButtons.Clear();
            _irTitles.Clear();
            _irApply.Clear();
            for (int sub = 0; sub < CsLimits.MaxIrCommands; sub++) _targetViews.Remove(IrKey(sub));
            bool receiverLive = _vm.CsStatus?.IsSlotActive(slot) == true;

            _irCountLabel = new TextBlock { Text = IrCountText(), FontWeight = FontWeights.SemiBold };
            panel.Children.Add(_irCountLabel);
            _irLeadingCount = 1;
            if (!receiverLive)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "Apply the receiver first, then learn remote buttons.",
                    FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    Foreground = SecondaryBrush,
                });
                _irLeadingCount = 2;
            }

            for (int sub = 0; sub < _vm.CsIrMax; sub++)
                if (IrSubShown(sub))
                    panel.Children.Add(BuildIrCommandCard(sub, receiverLive));

            UpdateAddRemoteButtonState();
        }
        finally { _building = false; }
    }

    private bool IrSubShown(int sub) => _irDrafts[sub].IsConfigured || _irAdded.Contains(sub);

    private string IrCountText() => $"Remote Buttons ({ConfiguredIrCount()}/{_vm.CsIrMax})";

    private void UpdateIrCount()
    {
        if (_irCountLabel != null) _irCountLabel.Text = IrCountText();
    }

    private void UpdateAddRemoteButtonState()
    {
        if (_addRemoteButton != null)
            _addRemoteButton.IsEnabled =
                _vm.CsStatus?.IsSlotActive(_irSectionSlot) == true && FirstFreeIrSub() >= 0;
    }

    /// <summary>While a learn is in progress every other card's Learn button is
    /// disabled; refresh their enabled state in place without rebuilding them.</summary>
    private void RefreshIrLearnButtons()
    {
        bool receiverLive = _vm.CsStatus?.IsSlotActive(_irSectionSlot) == true;
        foreach (var (_, btn) in _irLearnButtons)
            btn.IsEnabled = receiverLive && _learningSub == null;
    }

    /// <summary>Build and insert one remote-button card at its sub-ordered position,
    /// leaving the sibling cards untouched.</summary>
    private void InsertIrCommandCard(int sub)
    {
        if (_irSectionPanel is not { } panel) return;
        bool receiverLive = _vm.CsStatus?.IsSlotActive(_irSectionSlot) == true;
        int index = _irLeadingCount;
        for (int s = 0; s < sub; s++)
            if (_irCommandCards.ContainsKey(s)) index++;
        _building = true;
        try { panel.Children.Insert(index, BuildIrCommandCard(sub, receiverLive)); }
        finally { _building = false; }
    }

    /// <summary>Remove one remote-button card and drop its handles.</summary>
    private void RemoveIrCommandCard(int sub)
    {
        if (_irCommandCards.TryGetValue(sub, out var card))
            _irSectionPanel?.Children.Remove(card);
        _irCommandCards.Remove(sub);
        _irBodies.Remove(sub);
        _irChips.Remove(sub);
        _irLearnButtons.Remove(sub);
        _irTitles.Remove(sub);
        _irApply.Remove(sub);
        RemoveTargetView(IrKey(sub));
    }

    /// <summary>Refresh one remote-button card in place: its body (learn state,
    /// noun / action / operand rows) plus the header chip and title. The card
    /// element itself is never recreated, so the expander doesn't re-animate and
    /// the list doesn't shift under the pointer.</summary>
    private void RefreshIrCommandCard(int sub)
    {
        PopulateIrCommandBody(sub);
        RefreshIrCommandChip(sub);
        UpdateIrTitle(sub);
    }

    /// <summary>Restate the learned-code chip in the card header.</summary>
    private void RefreshIrCommandChip(int sub)
    {
        if (!_irChips.TryGetValue(sub, out var chip)) return;
        var draft = _irDrafts[sub];
        var color = draft.IsConfigured
            ? Color.FromArgb(255, 100, 200, 140)
            : Color.FromArgb(255, 0x90, 0x90, 0x90);
        chip.Label.Text = draft.CodeLabel;
        chip.Label.Foreground = new SolidColorBrush(color);
        chip.Chip.Background = new SolidColorBrush(Color.FromArgb(0x20, color.R, color.G, color.B));
    }

    private FrameworkElement BuildIrCommandCard(int sub, bool receiverLive)
    {
        var draft = _irDrafts[sub];
        var expander = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _irExpanded.Contains(sub),
        };
        expander.Expanding += (_, _) => { _irExpanded.Add(sub); Reveal.Bring(expander); };
        expander.Collapsed += (_, _) => _irExpanded.Remove(sub);

        // Header: binding summary + learned-code chip + delete.
        var hgrid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 4, 0, 4) };
        hgrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hgrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hgrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = IrCommandTitle(sub),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _irTitles[sub] = title;
        Grid.SetColumn(title, 0);
        hgrid.Children.Add(title);

        var chipLabel = new TextBlock
        {
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
        };
        var chip = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 2, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = chipLabel,
        };
        _irChips[sub] = (chip, chipLabel);
        RefreshIrCommandChip(sub);
        Grid.SetColumn(chip, 1);
        hgrid.Children.Add(chip);
        var delc = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 13 },
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(delc, "Remove this remote button");
        delc.Click += (_, _) => RemoveIrCommand(sub);
        Grid.SetColumn(delc, 2);
        hgrid.Children.Add(delc);
        expander.Header = hgrid;

        // Body: learn + operand editor, filled by PopulateIrCommandBody so a later
        // noun / action / learn change refills it without recreating the card.
        var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        _irBodies[sub] = body;
        PopulateIrCommandBody(sub);

        expander.Content = body;
        _irCommandCards[sub] = expander;
        return expander;
    }

    /// <summary>Fill (or refill) one remote-button card's body in place.</summary>
    private void PopulateIrCommandBody(int sub)
    {
        if (!_irBodies.TryGetValue(sub, out var body)) return;
        bool receiverLive = _vm.CsStatus?.IsSlotActive(_irSectionSlot) == true;
        var draft = _irDrafts[sub];
        bool wasBuilding = _building;
        _building = true;
        try
        {
            body.Children.Clear();
            _irLearnButtons.Remove(sub);
            _targetViews.Remove(IrKey(sub));

            var learnPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (_learningSub == sub)
            {
                // This card shows a Cancel, not a Learn button.
                learnPanel.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
                learnPanel.Children.Add(new TextBlock
                {
                    Text = "Point the remote at the receiver…", VerticalAlignment = VerticalAlignment.Center, FontSize = 12,
                });
                var cancel = new Button { Content = "Cancel" };
                cancel.Click += (_, _) => CancelLearn();
                learnPanel.Children.Add(cancel);
            }
            else
            {
                var learn = new Button { Content = draft.IsConfigured ? "Re-learn" : "Learn Button" };
                learn.IsEnabled = receiverLive && _learningSub == null;
                learn.Click += (_, _) => StartLearn(sub);
                learnPanel.Children.Add(learn);
                _irLearnButtons[sub] = learn;
            }
            body.Children.Add(learnPanel);

            // Noun / action / target / operand for the IR command (button-shaped).
            body.Children.Add(BuildIrNounRow(sub));
            var nd = _vm.CsNounDescFor(draft.Noun);
            if (nd != null)
            {
                var actions = ValidIrActions(nd);
                if (actions.Count > 1) body.Children.Add(BuildIrActionRow(sub, actions));
                if (nd.IsTargeted) body.Children.Add(BuildTargetRows(IrTargets(sub), nd));
                var op = BuildIrOperand(sub, nd);
                if (op != null) body.Children.Add(op);
            }

            var applyRow = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0),
            };
            var apply = new Button { Content = "Apply", Style = AccentStyle };
            _irApply[sub] = apply;
            RefreshIrApply(sub);
            apply.Click += (_, _) => _ = ApplyIrCommandAsync(sub);
            applyRow.Children.Add(apply);
            body.Children.Add(applyRow);
        }
        finally { _building = wasBuilding; }
    }

    private void RefreshIrApply(int sub)
    {
        if (!_irApply.TryGetValue(sub, out var apply)) return;
        var d = _irDrafts[sub];
        apply.IsEnabled = d.IsConfigured && _vm.CsStatus?.IsSlotActive(_irSectionSlot) == true
                          && TargetProblem(d.Noun, d.Targets, d.Index) == null;
    }

    private FrameworkElement BuildIrNounRow(int sub)
    {
        var draft = _irDrafts[sub];
        var button = NounMenuButton(AvailableIrNouns().Select(n => n.noun), CsType.Ir, draft.Noun, noun =>
        {
            var d = _irDrafts[sub];
            (d.Targets, d.Index) = Retarget(IrKey(sub), d.Noun, noun, d.Targets, d.Index);
            d.Noun = (byte)noun;
            var acts = _vm.CsNounDescFor(noun) is { } nd ? ValidIrActions(nd) : new List<CsAction>();
            d.Action = acts.Count > 0 ? (byte)acts[0] : (byte)0;
            // Operands belong to the noun that had them.
            d.Value = 0; d.Step = 0;
            d.Flags &= ~CsFlags.Wrap;
            RefreshIrCommandCard(sub);
        });
        ToolTipService.SetToolTip(button, "The device function assigned to this remote button.");
        return Row("Assigned function", button);
    }

    private FrameworkElement BuildIrActionRow(int sub, List<CsAction> actions)
    {
        var draft = _irDrafts[sub];
        var combo = new ComboBox { MinWidth = 160 };
        int sel = 0;
        for (int i = 0; i < actions.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = ActionName(actions[i], draft.Noun), Tag = actions[i] });
            if ((byte)actions[i] == draft.Action) sel = i;
        }
        combo.SelectedIndex = sel;
        combo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (combo.SelectedItem is ComboBoxItem it && it.Tag is CsAction a)
            {
                _irDrafts[sub].Action = (byte)a;
                RefreshIrCommandCard(sub);
            }
        };
        return Row("Control behaviour", combo);
    }

    private FrameworkElement? BuildIrOperand(int sub, CsNounDesc nd)
    {
        var draft = _irDrafts[sub];
        var action = (CsAction)draft.Action;

        // Browse/Adjust resolves its item at event time (see BuildOperandRows);
        // the firmware requires its value and step to stay zero.
        if (draft.Noun == (byte)CsNoun.PageValue) return null;
        if (action is CsAction.Inc or CsAction.Dec)
        {
            string label = CsWire.UnitStepsInOctaves(nd.Unit) ? "Step size (octaves)"
                : nd.Unit == CsUnit.None ? "Step size (positions)" : StepLabel(nd.Unit);
            var box = NumberField(ShownStep(draft.Step, nd.Unit), CsUnit.None, v =>
                _irDrafts[sub].Step = CsWire.EncodeStep(v, nd.Unit));
            return Row(label, box);
        }
        if (action is CsAction.Set or CsAction.Momentary)
        {
            if (nd.Kind == CsKind.Bool)
            {
                var combo = new ComboBox { MinWidth = 120 };
                combo.Items.Add(new ComboBoxItem { Content = CsNounInfo.BoolLabel(draft.Noun, false), Tag = (short)0 });
                combo.Items.Add(new ComboBoxItem { Content = CsNounInfo.BoolLabel(draft.Noun, true), Tag = (short)1 });
                combo.SelectedIndex = draft.Value != 0 ? 1 : 0;
                combo.SelectionChanged += (_, _) =>
                {
                    if (_building) return;
                    if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v) _irDrafts[sub].Value = v;
                };
                return Row(ValueLabel(draft.Action, CsUnit.None), combo);
            }
            if (nd.Kind == CsKind.Enum)
            {
                var combo = new ComboBox { MinWidth = 120 };
                for (int i = 0; i < Math.Max(1, (int)nd.EnumCount); i++)
                    combo.Items.Add(new ComboBoxItem { Content = EnumLabel(draft.Noun, i), Tag = (short)i });
                combo.SelectedIndex = Math.Clamp((int)draft.Value, 0, Math.Max(0, nd.EnumCount - 1));
                combo.SelectionChanged += (_, _) =>
                {
                    if (_building) return;
                    if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v)
                    { _irDrafts[sub].Value = v; UpdateIrTitle(sub); }
                };
                return Row(draft.Noun == (byte)CsNoun.Macro ? "Automation" : ValueLabel(draft.Action, CsUnit.None), combo);
            }
            var box = NumberField(CsWire.DecodeValue(draft.Value, nd.Unit), nd.Unit, v =>
                _irDrafts[sub].Value = CsWire.EncodeValue(v, nd.Unit));
            return Row(ValueLabel(draft.Action, nd.Unit), box);
        }
        return null; // Toggle / Trigger
    }

    // ── Actions: add / remove / change ───────────────────────────────────────

    private async void AddControl(CsType type)
    {
        int slot = FirstFreeSlot();
        if (slot < 0) return;
        _drafts[slot] = MakeDefaultBinding(type, slot);
        _nameEdits[slot] = "";
        _expanded.Add(slot);
        s_claimedSlots.Add(slot);
        // Insert just the new card instead of rebuilding the panel, so existing
        // cards don't reload.
        InsertSlotCard(slot);
        if (_slotCards.TryGetValue(slot, out var card)) Reveal.Bring(card);
        BuildAddMenu();
        // A freshly-added control is seeded valid — apply immediately.
        await ApplySlotAsync(slot);
    }

    /// <summary>Build one slot's card and insert it into <c>CardsPanel</c> at the
    /// position matching slot order, leaving the other cards untouched.</summary>
    private void InsertSlotCard(int slot)
    {
        int index = 0;
        for (int s = 0; s < slot; s++)
            if (ShowsSlot(s)) index++;
        CardsPanel.Children.Insert(index, BuildSlotCard(slot));
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void ChangeNoun(int slot, int noun)
    {
        var b = _drafts[slot];
        (b.Targets, b.Index) = Retarget(SlotKey(slot), b.Noun, noun, b.Targets, b.Index);
        b.Noun = (byte)noun;
        if (_vm.CsNounDescFor(noun) is { } nd)
        {
            var acts = ValidActions(b.Type, nd);
            if (!acts.Contains((CsAction)b.Action))
                b.Action = acts.Count > 0 ? (byte)acts[0] : (byte)0;
        }
        // Reset operands to defaults for the new noun.
        b.Value = 0; b.Step = 0; b.RangeMin = 0; b.RangeMax = 0;
        SanitizeDraft(slot);
        PopulateSlotBody(slot);
    }

    private void ChangeAction(int slot, CsAction action)
    {
        _drafts[slot].Action = (byte)action;
        _drafts[slot].Value = 0; _drafts[slot].Step = 0;
        _drafts[slot].RangeMin = 0; _drafts[slot].RangeMax = 0;
        SanitizeDraft(slot);
        PopulateSlotBody(slot);
    }

    /// <summary>Drop draft fields the firmware would now reject: the options for
    /// several channels where there is one, or outside the action they belong to,
    /// indicator delays on anything but an LED condition, a brightness ceiling on
    /// anything but a PWM LED, and any operand at all on Browse/Adjust. All of them
    /// are strict, all-or-nothing checks in <c>cs_validate</c>, so an edit that
    /// changes the noun, action or channels has to clear them.</summary>
    private void SanitizeDraft(int slot)
    {
        var b = _drafts[slot];
        var nd = _vm.CsNounDescFor(b.Noun);
        var action = (CsAction)b.Action;

        // Browse/Adjust resolves its item at event time, so it has no static
        // operands to carry. It reads as a one-value enum, which would otherwise
        // pick up a step of 1.
        if (b.Noun == (byte)CsNoun.PageValue) { b.Value = 0; b.Step = 0; b.RangeMin = 0; b.RangeMax = 0; }

        bool several = CsChannelLayout.Count(b.Targets) > 1;
        if (!several || action != CsAction.Adjust || nd?.Kind != CsKind.Continuous) b.Flags &= ~CsFlags.MatchAbs;
        if (!several || action is not (CsAction.IndEquals or CsAction.IndAbove)) b.Flags &= ~CsFlags.RequireAll;
        if (!SupportsIndicatorDelay(b)) { b.OnDelay = 0; b.OffDelay = 0; }
        // Rejected on every component but a PWM LED or dimmable output, so it has
        // to go with the type it belonged to.
        if (b.Type is not (CsType.AuxPwm or CsType.LedPwm)) b.BaseBright = 0;
        // Extras are aux flags; the linear curve and a boot level only mean
        // something on a dimmable output.
        if (!b.IsAux) b.Extras = 0;
        else if (b.Type == CsType.AuxOut) { b.Extras &= unchecked((byte)~CsAuxExtras.Linear); b.Value = 0; }
    }

    /// <summary>Whether this binding may carry <c>on_delay</c>/<c>off_delay</c>:
    /// an LED (plain or PWM) driving a boolean indicator condition.</summary>
    private static bool SupportsIndicatorDelay(CsBinding b) =>
        b.IsAux
        || (b.Type is CsType.Led or CsType.LedPwm
            && (CsAction)b.Action is CsAction.IndEquals or CsAction.IndAbove);

    /// <summary>A binding can be written on this link (CS.BINDING is wired-only
    /// over Wi-Fi; the registry decides).</summary>
    private bool BindingWritable => _vm.CanWrite(VC.CS.BINDING);

    /// <summary>Removing a device-stored binding needs the device; an unapplied
    /// draft can be dropped any time (Mac).</summary>
    private void RefreshDeleteButton(int slot, Button del)
    {
        bool blocked = !BindingWritable && _vm.CsBindings[slot].IsConfigured;
        del.IsEnabled = !blocked;
        ToolTipService.SetToolTip(del, blocked ? Wireless.WiredOnlyHelp : "Remove this control");
    }

    private async void RemoveControl(int slot)
    {
        // Unapplied slot → just drop the local draft and its card. It never claimed a
        // pin (only live slots do), so no other card needs refreshing.
        s_claimedSlots.Remove(slot);
        if (!_vm.CsBindings[slot].IsConfigured)
        {
            _drafts[slot] = CsBinding.Cleared();
            _nameEdits[slot] = "";
            RemoveSlotCard(slot);
            BuildAddMenu();
            return;
        }
        bool wasDisplay = _vm.CsBindings[slot].Type == CsType.Display;
        _drafts[slot] = CsBinding.Cleared();
        _nameEdits[slot] = "";
        RemoveSlotCard(slot);
        byte status = CsStatus.Success;
        await Task.Run(() =>
        {
            status = _vm.SetCsBinding(slot, CsBinding.Cleared());
            if (status == CsStatus.Success && !string.IsNullOrEmpty(_vm.CsNames[slot])) status = _vm.SetCsName(slot, "");
            // The panel is detached now; its config and pages stay, but its live
            // state has moved.
            if (wasDisplay) _vm.RefreshCsDisplay();
        });
        HardwarePins.RaisePinAssignmentsChanged();
        SeedDraftFrom(slot);
        // Still there: the device would not let go of it.
        if (ShowsSlot(slot) && !_slotCards.ContainsKey(slot)) InsertSlotCard(slot);
        // The removed slot freed its GPIO(s) — refresh the other cards' pin lists in
        // place so those pins reappear, without reloading their bodies.
        RefreshOtherSlotPins(slot);
        RefreshStatusIndicators();
        BuildAddMenu();
        // The other binding page shows what pointed at this slot, and offers
        // the slot as free again.
        RaiseStateChanged();
        if (status != CsStatus.Success) ShowToast(CsStatus.Message(status));
    }

    /// <summary>Remove one slot's card element and drop its per-slot UI handles,
    /// leaving the other cards untouched.</summary>
    private void RemoveSlotCard(int slot)
    {
        if (_slotCards.TryGetValue(slot, out var card))
            CardsPanel.Children.Remove(card);
        _slotCards.Remove(slot);
        _slotBodies.Remove(slot);
        _slotPills.Remove(slot);
        _slotTitles.Remove(slot);
        _slotBadges.Remove(slot);
        _slotSummaries.Remove(slot);
        _slotFaults.Remove(slot);
        _slotApply.Remove(slot);
        _slotDelete.Remove(slot);
        _pinRefreshers.Remove(slot);
        UnwatchCsSlot(slot);
        _slotPinCombos.Remove((slot, false));
        _slotPinCombos.Remove((slot, true));
        _channelOptions.Remove(slot);
        RemoveTargetView(SlotKey(slot));
        _expanded.Remove(slot);
        if (slot == _displaySlot)
        {
            // The display card (which hosts the config and page sections) is gone.
            ClearDisplayHandles();
            StopDisplayPoll();
        }
        if (slot == _irSectionSlot)
        {
            // The IR receiver card (which hosts the remote-button section) is gone.
            ClearIrHandles();
        }
        RemoveAuxHandles(slot);
        if (CardsPanel.Children.Count == 0) EmptyHint.Visibility = Visibility.Visible;
    }

    private void ClearIrHandles()
    {
        _irSectionPanel = null;
        _irSectionSlot = -1;
        _addRemoteButton = null;
        _irCountLabel = null;
        _irCommandCards.Clear();
        _irBodies.Clear();
        _irChips.Clear();
        _irLearnButtons.Clear();
        _irTitles.Clear();
        _irApply.Clear();
        for (int sub = 0; sub < CsLimits.MaxIrCommands; sub++) _targetViews.Remove(IrKey(sub));
    }

    private void CommitName(int slot, string text)
    {
        _nameEdits[slot] = text ?? "";
        // The display card has no Apply button - the whole card applies as it
        // is edited - so a committed name goes to the device from here.
        if (_drafts[slot].Type == CsType.Display && SlotDirty(slot)) ApplyDisplayWiring(slot);
        else RefreshStatusIndicators();
    }

    private void RevertSlot(int slot)
    {
        SeedDraftFrom(slot);
        // The type may have been changed from the badge.
        PaintBadge(slot);
        BuildAddMenu();
        // Refill this card's body (the name box and every row come back from the
        // restored draft); its header and the other cards are untouched.
        PopulateSlotBody(slot);
    }

    private async Task ApplySlotAsync(int slot)
    {
        if (_applyingSlot != null) return;
        _applyingSlot = slot;
        RefreshStatusIndicators();

        var binding = _drafts[slot].Clone();
        bool bindingChanged = !binding.WireEquals(_vm.CsBindings[slot]);
        bool nameChanged = !string.Equals(_nameEdits[slot], _vm.CsNames[slot], StringComparison.Ordinal);
        string name = _nameEdits[slot];

        byte status = CsStatus.Success;
        await Task.Run(() =>
        {
            if (bindingChanged) status = _vm.SetCsBinding(slot, binding);
            if (status == CsStatus.Success && nameChanged) status = _vm.SetCsName(slot, name);
            // The firmware seeds a display's page table the first time one
            // attaches, so a panel that just came up already has pages the app
            // has never read.
            if (binding.Type == CsType.Display && status == CsStatus.Success) _vm.RefreshCsDisplay();
        });

        _applyingSlot = null;
        HardwarePins.RaisePinAssignmentsChanged();
        // Only a success re-seeds from the device: a rejected draft stays put, to be
        // corrected.
        if (status == CsStatus.Success)
        {
            SeedDraftFrom(slot);
            // The device holds it now, which is what keeps it from the other page.
            s_claimedSlots.Remove(slot);
        }
        // Fully refresh only the applied card. Applying makes this slot live, so it now
        // claims its GPIO(s) — the other cards just need their pin lists refreshed in
        // place (not their whole bodies, which would flash their Apply buttons).
        PopulateSlotBody(slot);
        RefreshOtherSlotPins(slot);
        BuildAddMenu();
        // Slot health moved, which the other pages show.
        RaiseStateChanged();

        if (status != CsStatus.Success)
            ShowToast(CsStatus.Message(status));
    }

    /// <summary>Re-run every other slot's GPIO pickers in place so a pin this slot just
    /// claimed (or freed) drops out of (or back into) their option lists, without
    /// recreating their card bodies.</summary>
    private void RefreshOtherSlotPins(int exceptSlot)
    {
        _building = true;
        try
        {
            foreach (var (slot, refreshers) in _pinRefreshers)
            {
                if (slot == exceptSlot) continue;
                foreach (var refresh in refreshers) refresh();
            }
        }
        finally { _building = false; }
    }

    // ── IR command actions ───────────────────────────────────────────────────

    private void AddIrCommand(int slot)
    {
        int sub = FirstFreeIrSub();
        if (sub < 0) return;
        var draft = new IrCommand();
        var noun = AvailableIrNouns().FirstOrDefault();
        if (noun.nd != null)
        {
            draft.Noun = (byte)noun.noun;
            var acts = ValidIrActions(noun.nd);
            draft.Action = acts.Count > 0 ? (byte)acts[0] : (byte)0;
            (draft.Targets, draft.Index) = Retarget(IrKey(sub), null, noun.noun, 0, 0);
        }
        _irDrafts[sub] = draft;
        _irAdded.Add(sub);
        _irExpanded.Add(sub);
        // Insert just the new remote-button card; siblings stay put.
        InsertIrCommandCard(sub);
        if (_irCommandCards.TryGetValue(sub, out var card)) Reveal.Bring(card);
        UpdateIrCount();
        UpdateAddRemoteButtonState();
    }

    private async void RemoveIrCommand(int sub)
    {
        bool wasLive = _vm.CsIrCommands[sub].IsConfigured;
        _irDrafts[sub] = new IrCommand();
        _irAdded.Remove(sub);
        _irExpanded.Remove(sub);
        // Remove just this card; siblings stay put.
        RemoveIrCommandCard(sub);
        UpdateIrCount();
        UpdateAddRemoteButtonState();
        if (wasLive)
        {
            byte status = await Task.Run(() => _vm.SetCsIrCommand(sub, new IrCommand()));
            SeedIrDraftFrom(sub);
            if (IrSubShown(sub) && !_irCommandCards.ContainsKey(sub)) InsertIrCommandCard(sub);
            if (status != CsStatus.Success) ShowToast(IrRefusal(sub, status));
            UpdateIrCount();
            UpdateAddRemoteButtonState();
            // The aux page counts the remote keys pointed at each output.
            RaiseStateChanged();
        }
    }

    private async Task ApplyIrCommandAsync(int sub)
    {
        var cmd = _irDrafts[sub].Clone();
        if (!cmd.IsConfigured) { ShowToast("Learn a code before applying this button."); return; }
        byte status = await Task.Run(() => _vm.SetCsIrCommand(sub, cmd));
        // As on a control's card: a refused one keeps its learned code and edits.
        if (status == CsStatus.Success) SeedIrDraftFrom(sub);
        RefreshIrCommandCard(sub);
        UpdateIrCount();
        RaiseStateChanged();
        if (status != CsStatus.Success) ShowToast(IrRefusal(sub, status));
    }

    /// <summary>The message shows over the page, so it says which of up to sixteen
    /// remote buttons it is about.</summary>
    private static string IrRefusal(int sub, byte status) => $"Remote button {sub + 1}: {CsStatus.Lower(CsStatus.Message(status))}.";

    private void StartLearn(int sub)
    {
        if (_learningSub != null) return;
        _learningSub = sub;
        PopulateIrCommandBody(sub);  // show the learning spinner on this card
        RefreshIrLearnButtons();     // disable the other cards' Learn buttons

        var proto = _irDrafts[sub];
        _ = Task.Run(async () =>
        {
            // From arming until the result, a cancel or the timeout, no other
            // console may use the device (DSPi Link, spec 7.7).
            var device = _vm.Device;
            if (!device.AcquireLock(Usb.Transport.LinkLockFlow.LearningIrCode))
            {
                DispatcherQueue.TryEnqueue(() => FinishLearn(sub, null, Usb.Transport.LinkLockNotice.LastRefusal + "."));
                return;
            }
            try
            {
                byte armed = _vm.CsIrLearnArm();
                if (armed != CsStatus.Success)
                {
                    DispatcherQueue.TryEnqueue(() => FinishLearn(sub, null, CsStatus.Message(armed) + "."));
                    return;
                }
                CsIrLearnResult? result = null;
                for (int i = 0; i < 115 && _learningSub == sub; i++)
                {
                    await Task.Delay(100);
                    var r = _vm.CsIrLearnRead();
                    if (r != null && r.State != CsIrLearnState.Armed) { result = r; break; }
                }
                DispatcherQueue.TryEnqueue(() => FinishLearn(sub, result, null));
            }
            finally
            {
                device.ReleaseLock();
            }
        });
    }

    private void FinishLearn(int sub, CsIrLearnResult? result, string? error)
    {
        if (_learningSub != sub) return;
        _learningSub = null;

        if (error == null)
        {
            if (result != null && result.IsDone && result.Code != 0)
            {
                _irDrafts[sub].Proto = result.Proto;
                _irDrafts[sub].Code = result.Code;
                ShowToast($"Learned a {CsWire.IrProtocolName(result.Proto)} code. Apply to keep it.");
            }
            else if (result != null && result.IsTimeout)
            {
                ShowToast("No remote button was detected.");
            }
            else
            {
                ShowToast("Learn stopped.");
            }
        }
        else ShowToast(error);

        // Restore this card (learned chip / Learn button) and re-enable the others.
        RefreshIrCommandCard(sub);
        UpdateIrCount();
        RefreshIrLearnButtons();
    }

    private void CancelLearn()
    {
        int? sub = _learningSub;
        _learningSub = null;
        _ = Task.Run(() => _vm.CsIrLearnCancel());
        if (sub is int s) PopulateIrCommandBody(s);
        RefreshIrLearnButtons();
    }

    // ── Status refresh ───────────────────────────────────────────────────────

    private void RefreshStatusIndicators()
    {
        var status = _vm.CsStatus;
        foreach (var (slot, pill) in _slotPills)
        {
            if (SlotDirty(slot))
                SetPill(pill, "Not applied", Color.FromArgb(255, 240, 180, 90));
            else if (status?.IsSlotActive(slot) == true)
                SetPill(pill, "Active", Color.FromArgb(255, 100, 200, 140));
            else
                SetPill(pill, "Inactive", Color.FromArgb(255, 240, 180, 90));
        }
        foreach (var (slot, title) in _slotTitles) title.Text = SlotTitle(slot);
        foreach (var (slot, summary) in _slotSummaries) summary.Text = SlotSummary(slot);
        foreach (var (slot, line) in _slotFaults)
            SetNotice(line, status != null && !SlotDirty(slot) && _vm.CsBindings[slot].IsConfigured && !status.IsSlotActive(slot)
                            && status.SlotHealth(slot) is not CsStatus.Success and var health ? CsStatus.InactiveReason(health) : "");
        bool writable = BindingWritable;
        foreach (var (slot, apply) in _slotApply)
        {
            var d = _drafts[slot];
            apply.IsEnabled = SlotDirty(slot) && _applyingSlot == null && writable
                              && (d.IsContainer || TargetProblem(d.Noun, d.Targets, d.Index) == null);
            ToolTipService.SetToolTip(apply, _vm.WiredOnlyReason(VC.CS.BINDING));
        }
        foreach (var (slot, del) in _slotDelete) RefreshDeleteButton(slot, del);

        RefreshMacroIndicators();
        foreach (int sub in _irApply.Keys) RefreshIrApply(sub);
        // Whether an aux output's live switch works depends on its slot running.
        RefreshAuxLive();
    }

    private bool SlotDirty(int slot)
    {
        if (slot >= _vm.CsBindings.Count) return false;
        if (!_drafts[slot].WireEquals(_vm.CsBindings[slot])) return true;
        if (!string.Equals(_nameEdits[slot], _vm.CsNames[slot], StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Per-edit feedback, such as a rejected Apply.</summary>
    private void ShowToast(string msg)
    {
        MessageBar.Title = "";
        MessageBar.Message = msg;
        MessageBar.Severity = InfoBarSeverity.Informational;
        SetBar(MessageBar, !string.IsNullOrEmpty(msg));
    }

    // ── Helpers: seeding, pins, caps queries ─────────────────────────────────

    private int FirstFreeSlot()
    {
        // Live as well as draft: the other binding page may hold a slot whose
        // draft here has not caught up yet.
        for (int i = 0; i < _vm.CsSlotCount; i++)
            if (!_drafts[i].IsConfigured && !_vm.CsBindings[i].IsConfigured && !s_claimedSlots.Contains(i)) return i;
        return -1;
    }

    private int FirstFreeIrSub()
    {
        // A sub is taken once it's learned (IsConfigured) OR while an unlearned draft
        // has a card, expanded or not — otherwise a second Add would reuse and
        // overwrite the first not-yet-learned button's sub.
        for (int i = 0; i < _vm.CsIrMax; i++)
            if (!IrSubShown(i)) return i;
        return -1;
    }

    private int ConfiguredIrCount() => _irDrafts.Take(_vm.CsIrMax).Count(c => c.IsConfigured);

    private bool AnyIrReceiver()
    {
        for (int i = 0; i < _vm.CsSlotCount; i++)
            if (_drafts[i].Type == CsType.Ir) return true;
        return false;
    }

    /// <summary>Whether a display is already staged or live. Counting drafts keeps
    /// a second one from being added before the first is applied — the device
    /// would refuse it with CS_STATUS_DISPLAY_IN_USE.</summary>
    private bool AnyDisplay()
    {
        for (int i = 0; i < _vm.CsSlotCount; i++)
            if (_drafts[i].Type == CsType.Display) return true;
        return false;
    }

    /// <summary>Free pins for a new binding of <paramref name="type"/> in a slot,
    /// in pin order, from the board's answer.</summary>
    private IReadOnlyList<byte> FreePins(int slot, CsType type, int role = 0) =>
        _vm.CsPinAvail(slot, type)?.FreePins(role) ?? Array.Empty<byte>();

    private IEnumerable<(int noun, CsNounDesc nd)> AvailableNouns(CsType type)
    {
        var caps = _vm.CsCaps!;
        var typeDesc = caps.DescFor(type);
        for (int n = 0; n < _vm.CsNounDescs.Count; n++)
        {
            var nd = _vm.CsNounDescs[n];
            // Text (caps v24) is display-only: no control can drive it.
            if (nd == null || !nd.IsBindable) continue;
            // Only nouns whose action set intersects this component's actions.
            if (typeDesc != null && (typeDesc.Value.Actions & nd.Actions) == 0) continue;
            yield return (n, nd);
        }
    }

    private IEnumerable<(int noun, CsNounDesc nd)> AvailableIrNouns()
    {
        // IR commands are button-shaped; use the button type's action mask.
        var caps = _vm.CsCaps!;
        var btn = caps.DescFor(CsType.Button);
        for (int n = 0; n < _vm.CsNounDescs.Count; n++)
        {
            var nd = _vm.CsNounDescs[n];
            if (nd == null || !nd.IsBindable) continue;
            if (btn != null && (btn.Value.Actions & nd.Actions) == 0) continue;
            yield return (n, nd);
        }
    }

    private List<CsAction> ValidActions(CsType type, CsNounDesc nd)
    {
        var caps = _vm.CsCaps!;
        var typeDesc = caps.DescFor(type);
        var list = new List<CsAction>();
        foreach (CsAction a in Enum.GetValues<CsAction>())
            if ((typeDesc?.SupportsAction(a) ?? false) && nd.SupportsAction(a))
                list.Add(a);
        return list;
    }

    private List<CsAction> ValidIrActions(CsNounDesc nd)
    {
        // Button subset: INC, DEC, TOGGLE, SET, TRIGGER, MOMENTARY.
        var subset = new[] { CsAction.Inc, CsAction.Dec, CsAction.Toggle, CsAction.Set, CsAction.Trigger, CsAction.Momentary };
        return subset.Where(nd.SupportsAction).ToList();
    }

    /// <summary>Enum value label. The macro noun's positions are the names of the
    /// user's automations, which live in the VM rather than the static noun table.</summary>
    private string EnumLabel(int noun, int value) => (CsNoun)noun switch
    {
        CsNoun.Macro => _vm.CsMacroLabel(value),
        CsNoun.DisplayPage => DisplayPageMenuLabel(value),
        CsNoun.Preset when _vm.StoredPresetName(value) is { Length: > 0 } name => $"{CsNounInfo.EnumLabel(noun, value)} - {name}",
        // The user's source names, shared with the sidebar picker.
        CsNoun.InputSource => _vm.InputSourceTitle(value),
        // Nominal targets from the device's own table: value = option ID - 1.
        CsNoun.OutputLatency => _vm.OutputLatencyLabel(value + 1),
        _ => CsNounInfo.EnumLabel(noun, value),
    };

    private CsBinding MakeDefaultBinding(CsType type, int slot)
    {
        var b = new CsBinding { Type = type, Gpio1 = CsLimits.GpioUnused };
        var caps = _vm.CsCaps!;
        var typeDesc = caps.DescFor(type);
        bool adcOnly = typeDesc?.PinClass == CsPinClass.Adc;
        bool twoPins = typeDesc?.PinCount == 2;

        // The display is a container: SDA, SCL, a model in `index` and an address
        // in `value`, every other field 0. SDA must be an even GPIO and SCL the
        // odd one above it (the pin mux pairs them), so the pins are seeded as a
        // legal pair rather than the next two free numbers.
        if (type == CsType.Display)
        {
            var (sda, scl) = FreeI2cPair(slot);
            b.Gpio0 = sda;
            b.Gpio1 = scl;
            b.Index = (byte)CsDisplayModel.Ssd1306_128x64;
            b.Value = 0;   // 0 means the model's conventional address
            return b;
        }

        // Pins: the first the board says is free for this type, else its first
        // valid one, else a fallback until it has answered.
        var avail = _vm.CsPinAvail(slot, type);
        b.Gpio0 = FreePins(slot, type) is { Count: > 0 } free ? free[0]
            : avail?.ValidPins() is { Count: > 0 } valid ? valid[0] : _vm.FallbackPin;
        if (twoPins)
            b.Gpio1 = FreePins(slot, type, 1).Where(p => p != b.Gpio0).Cast<byte?>().FirstOrDefault()
                ?? (byte)(b.Gpio0 == 0 ? 1 : 0);

        if (type == CsType.Button) b.Event = (byte)CsEvent.Press;

        if (type == CsType.Ir || IsAuxType(type))
        {
            // Container binding: noun/action must be 0. An aux output boots off.
            b.Noun = 0; b.Action = 0;
            return b;
        }

        // Default noun/action = first available intersecting the type.
        var noun = AvailableNouns(type).FirstOrDefault();
        if (noun.nd != null)
        {
            b.Noun = (byte)noun.noun;
            var acts = ValidActions(type, noun.nd);
            if (acts.Count > 0) b.Action = (byte)acts[0];
            (b.Targets, b.Index) = Retarget(SlotKey(slot), null, noun.noun, 0, 0);
        }
        return b;
    }

    // ── Small view helpers ───────────────────────────────────────────────────

    private static Style? AccentStyle =>
        Application.Current.Resources.TryGetValue("AccentButtonStyle", out var s) ? s as Style : null;

    private static Brush SecondaryBrush =>
        Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var b) && b is Brush br
            ? br : new SolidColorBrush(Color.FromArgb(255, 150, 150, 150));

    /// <summary>Room for a label that says what its value is for.</summary>
    private const double LabelWidth = 190;

    private Grid Row(string label, FrameworkElement control)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabelWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var lbl = new TextBlock
        {
            Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(lbl, 0);
        g.Children.Add(lbl);
        control.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        // A button's caption is its name already.
        if (control is Controls.ValueField field) field.AccessibleName = label;
        else if (control is Control and not Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(control, lbl);
        return g;
    }

    /// <summary>What the value is for, with its unit: "Value to set (dB)". No
    /// unit for a unitless noun (or one whose unit this build doesn't know).</summary>
    private static string ValueLabel(byte action, CsUnit unit)
    {
        string sym = CsWire.UnitSymbol(unit);
        string label = (CsAction)action switch
        {
            CsAction.Momentary => "Value while held",
            CsAction.IndEquals => "Value to light at",
            CsAction.IndAbove => "Level to light above",
            _ => "Value to set",
        };
        return sym.Length > 0 ? $"{label} ({sym})" : label;
    }

    /// <summary>"Step (dB)" / "Step (ms)" …, bare "Step" for an unknown unit.</summary>
    /// <summary>A stored step of 0 means the unit's usual one.</summary>
    private static double ShownStep(short step, CsUnit unit) =>
        step == 0 ? CsWire.DefaultStep(unit) : CsWire.DecodeStep(step, unit);

    private static string StepLabel(CsUnit unit)
    {
        string sym = CsWire.UnitSymbol(unit);
        return sym.Length > 0 ? $"Step size ({sym})" : "Step size";
    }

    /// <summary>A numeric text field that parses on Enter / focus loss and calls
    /// back with the parsed value. Unit is used only for display formatting.</summary>
    private static TextBox NumberField(double value, CsUnit unit, Action<double> onChanged)
    {
        var box = new TextBox { MinWidth = 100, Text = FormatNumber(value) };
        // The text is rounded, so leaving it untouched must not store it.
        string before = box.Text;
        box.GotFocus += (_, _) => before = box.Text;
        void Commit()
        {
            if (box.Text == before) return;
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                || double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out v))
            {
                // Formatted before the callback, so one that clamps or carries
                // the value can show what it actually stored.
                box.Text = FormatNumber(v);
                onChanged(v);
            }
            else box.Text = before;
            before = box.Text;
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) Commit(); };
        return box;
    }

    private static string FormatNumber(double v) =>
        v == Math.Truncate(v)
            ? ((long)v).ToString(CultureInfo.InvariantCulture)
            : v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Update a status pill's dot, label and tinted capsule in one go.</summary>
    private static void SetPill((Border Pill, Ellipse Dot, TextBlock Label) pill, string text, Color c)
    {
        pill.Label.Text = text;
        pill.Label.Foreground = new SolidColorBrush(c);
        pill.Dot.Fill = new SolidColorBrush(c);
        pill.Pill.Background = new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B));
    }

    /// <summary>Header line for a remote-button card, e.g. "Volume (Output 1) · Increase".</summary>
    private string IrCommandTitle(int sub)
    {
        var d = _irDrafts[sub];
        var nd = _vm.CsNounDescFor(d.Noun);
        if (nd == null) return "Remote button";
        string s = CsNounInfo.Name(d.Noun, CsType.Button);
        if (nd.IsTargeted)
            s += $" ({_vm.CsTargetsLabel(d.Noun, d.Targets, d.Index)})";
        else if (d.Noun == (byte)CsNoun.Macro) s += $" ({_vm.CsMacroLabel(d.Value)})";
        return $"{s} · {ActionName((CsAction)d.Action, d.Noun)}";
    }

    private void UpdateIrTitle(int sub)
    {
        if (_irTitles.TryGetValue(sub, out var t)) t.Text = IrCommandTitle(sub);
    }

    /// <summary>Card title: the user's custom name, falling back to the type name.</summary>
    private string SlotTitle(int slot) =>
        string.IsNullOrWhiteSpace(_nameEdits[slot]) ? TypeName(_drafts[slot].Type) : _nameEdits[slot].Trim();

    /// <summary>The line under a card's title: what the control does, as a
    /// sentence, led by the type when a custom name has taken the title. After
    /// the macOS Console.</summary>
    private string SlotSummary(int slot)
    {
        var d = _drafts[slot];
        if (!d.IsConfigured) return "";
        string phrase = ActionPhrase(slot);
        var timing = new List<string>();
        if (d.OnDelay != 0) timing.Add($"{FormatDelay(d.OnDelay)} on");
        if (d.OffDelay != 0) timing.Add($"{FormatDelay(d.OffDelay)} off");
        if (timing.Count > 0) phrase += $" Delayed {string.Join(", ", timing)}.";
        if (d.BaseBright is > 0 and < 100) phrase += $" Up to {d.BaseBright}% bright.";
        return string.IsNullOrWhiteSpace(_nameEdits[slot]) ? phrase : $"{TypeName(d.Type)} - {phrase}";
    }

    private static string FormatDelay(ushort raw)
    {
        int total = (int)(raw * CsLimits.IndicatorDelayUnitSeconds), m = total / 60, sec = total % 60;
        return m == 0 ? $"{sec} s" : sec == 0 ? $"{m} min" : $"{m} min {sec} s";
    }

    private string ActionPhrase(int slot)
    {
        var d = _drafts[slot];
        switch (d.Type)
        {
            case CsType.Ir:
                return "Receives commands from an IR remote.";
            case CsType.AuxOut or CsType.AuxPwm:
            {
                var x = (CsAuxExtras)d.Extras;
                string boot = x.HasFlag(CsAuxExtras.BootSaved) ? "comes back as you left it"
                    : x.HasFlag(CsAuxExtras.BootOn) ? "starts on" : "starts off";
                return $"{(d.Type == CsType.AuxOut ? "On/off" : "Dimmable")} output on GPIO {d.Gpio0}, {boot}.";
            }
            case CsType.Display:
                return $"{CsDisplayModels.Name(d.Index)} on I2C, address 0x{DisplayAddress(d):X2}.";
        }
        if ((CsNoun)d.Noun is CsNoun.PageValue) return PageValueNote(d) ?? "";
        if ((CsNoun)d.Noun is CsNoun.DisplayPage && DisplayPageNote(d) is { } page) return page;

        var nd = _vm.CsNounDescFor(d.Noun);
        string noun = CsNounInfo.Name(d.Noun, d.Type);
        if (nd?.IsTargeted == true)
        {
            string target = _vm.CsTargetsLabel(d.Noun, d.Targets, d.Index);
            if (nd.HasBand) target += ", " + (d.Index >= 20 ? $"Crossover {d.Index - 19}" : $"Band {d.Index + 1}");
            noun += $" ({target})";
        }
        else if (d.Noun == (byte)CsNoun.Macro) noun += $" ({_vm.CsMacroLabel(d.Value)})";
        string press = PressWord(d);
        bool isEnum = nd?.Kind == CsKind.Enum;
        return (CsAction)d.Action switch
        {
            CsAction.Adjust => $"Turn to set {noun}.",
            CsAction.Step => $"Turn to step {noun}.",
            CsAction.Inc => isEnum ? $"{press} to select the next {noun}." : $"{press} to raise {noun}.",
            CsAction.Dec => isEnum ? $"{press} to select the previous {noun}." : $"{press} to lower {noun}.",
            CsAction.Toggle => $"{press} to toggle {noun}.",
            CsAction.Set => $"{press} to set {noun}.",
            CsAction.Momentary => $"Hold to engage {noun}; releases when let go.",
            CsAction.Follow => $"{noun} follows the switch position.",
            CsAction.Trigger => $"{press} to {CsNounInfo.TriggerPhrase(d.Noun)}.",
            CsAction.IndEquals => $"Lights to indicate {noun}.",
            CsAction.IndAbove => $"Lights when {noun} is above a level.",
            CsAction.IndLevel => $"Brightness follows {noun}.",
            _ => noun,
        };
    }

    private static string TypeGlyph(CsType t) => t switch
    {
        CsType.Button => "",   // power-button circle
        CsType.Switch => "",   // switch arrows
        CsType.Pot => "",      // dial / meter
        CsType.Encoder => "",  // rotate
        CsType.Led => "",      // lightbulb
        CsType.LedPwm => "",   // brightness
        CsType.Ir => "",       // remote
        CsType.Display => "",  // monitor
        CsType.AuxOut => "",   // power
        CsType.AuxPwm => "",   // brightness
        _ => "",
    };

    /// <summary>Per-type badge tint, drawn from the app's channel-colour palette.</summary>
    private static Color TypeColor(CsType t) => t switch
    {
        CsType.Button => Color.FromArgb(255, 0x4A, 0x8F, 0xE3),  // blue
        CsType.Switch => Color.FromArgb(255, 0x45, 0xC2, 0xA3),  // teal
        CsType.Pot => Color.FromArgb(255, 0xF0, 0xC4, 0x59),     // amber
        CsType.Encoder => Color.FromArgb(255, 0xBA, 0x87, 0xF3), // purple
        CsType.Led => Color.FromArgb(255, 0x85, 0xC6, 0x62),     // green
        CsType.LedPwm => Color.FromArgb(255, 0x52, 0xB9, 0xD8),  // cyan
        CsType.Ir => Color.FromArgb(255, 0xF5, 0x73, 0x73),      // coral
        CsType.Display => Color.FromArgb(255, 0x04, 0x85, 0x6F),  // teal
        CsType.AuxOut => Color.FromArgb(255, 0x7A, 0x5A, 0xAC),   // violet
        CsType.AuxPwm => Color.FromArgb(255, 0x9B, 0x7B, 0xD0),   // lilac
        _ => Color.FromArgb(255, 0x90, 0x90, 0x90),
    };

    private static string TypeName(CsType t) => t switch
    {
        CsType.Button => "Push Button",
        CsType.Switch => "Toggle Switch",
        CsType.Pot => "Potentiometer / Fader",
        CsType.Encoder => "Rotary Encoder",
        CsType.Led => "Indicator LED",
        CsType.LedPwm => "Dimmable LED",
        CsType.Ir => "IR Remote",
        CsType.Display => "Display",
        CsType.AuxOut => "On/Off Output",
        CsType.AuxPwm => "Dimmable Output",
        _ => "None",
    };

    /// <summary>Browse/Adjust is not stepping a list: unarmed it moves a page,
    /// armed it moves the shown value (and on an on/off page the firmware reads up
    /// as on, down as off). A direction is the only honest label for that.</summary>
    private static string ActionName(CsAction a, byte noun) =>
        noun == (byte)CsNoun.PageValue && a is CsAction.Inc or CsAction.Dec
            ? (a == CsAction.Inc ? "Up" : "Down")
            : ActionName(a);

    private static string ActionName(CsAction a) => a switch
    {
        CsAction.Adjust => "Follow the knob or fader",
        CsAction.Step => "Change with each click",
        CsAction.Inc => "Increase",
        CsAction.Dec => "Decrease",
        CsAction.Toggle => "Switch on/off",
        CsAction.Set => "Set to a value",
        CsAction.Follow => "Follow the switch",
        CsAction.Trigger => "Activate",
        CsAction.IndEquals => "Light at a chosen value",
        CsAction.Momentary => "Only while held",
        CsAction.IndAbove => "Light above a level",
        CsAction.IndLevel => "Brightness follows the level",
        _ => a.ToString(),
    };

    /// <summary>Channel target label: the user-editable sidebar name, kept in sync
    /// by <see cref="RefreshChannelLabels"/> while this window is open.</summary>
    private string ChannelLabel(CsTarget kind, int i) => _vm.CsTargetLabel(kind, i);

    /// <summary>Re-read every channel name shown in this window after a sidebar
    /// rename: the target pickers, the IR command titles, and the card summaries
    /// (refreshed by <see cref="RefreshStatusIndicators"/>).</summary>
    private void RefreshChannelLabels()
    {
        RefreshTargetViews();
        RelabelDisplayHomePages();
        foreach (int sub in _irTitles.Keys) UpdateIrTitle(sub);
        RefreshStatusIndicators();
    }
}
