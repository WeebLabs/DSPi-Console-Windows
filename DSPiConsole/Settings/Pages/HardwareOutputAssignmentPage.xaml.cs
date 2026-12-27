using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Saving;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › Output Assignment — per-output Type (S/PDIF / I²S / PWM)
/// and GPIO pin, plus a "Reset to defaults" button.
///
/// <para>
/// Pin combos are dynamically built from <see cref="HardwarePins.AllPinOutputs"/>
/// so the page is identical for RP2040 (3 rows) and RP2350 (5 rows).
/// Pin-conflict greying queries <see cref="HardwarePins.BuildOwnerMap"/>
/// and reacts to <see cref="HardwarePins.PinAssignmentsChanged"/> so a
/// pin claim on another Hardware page (I²S, S/PDIF, DAC Mute) repaints
/// this page's pickers without any direct coupling.
/// </para>
///
/// <para>
/// Apply cadence: <b>per-change flash write</b> in Phase 1, matching the
/// legacy dialog. Phase 2 will route through the pending-change tracker.
/// </para>
/// </summary>
public sealed partial class HardwareOutputAssignmentPage : SettingsModule, ISettingsPage
{
    // Per-row tracking. The page rebuilds these from scratch on each
    // Attach so reconnecting to a different platform doesn't leak rows.
    private readonly List<(HardwarePins.PinOutput output, ComboBox typePicker, ComboBox gpioPicker, Border badge)> _rows = new();
    private readonly Dictionary<int, (FrameworkElement Card, TextBlock Detail)> _cards = new();
    private int _laidOutCount = -1;
    /// <summary>The switch and count last asked for, while a change is on its way.</summary>
    private OutputBlock? _wantedBlock;
    private bool _applyingBlock;
    private bool _suppress;

    /// <summary>A type-picker row: the slot type, and for PWM its quality
    /// level. PWM quality is offered as one row per level ("PWM (Med)") rather
    /// than a third picker, which left the card no room for the pin pair.</summary>
    private sealed record TypeChoice(OutputSlotType Type, byte? Level);

    private static string PwmChoiceName(byte level) => level switch
    {
        MainViewModel.PwmLevelLow => "PWM (Low)",
        MainViewModel.PwmLevelMedium => "PWM (Med)",
        _ => "PWM (High)",
    };

    public HardwareOutputAssignmentPage()
    {
        InitializeComponent();
        // Subscriptions live on Loaded / Unloaded rather than Attach so
        // they survive sidebar-navigation cycles. The SettingsShell
        // caches page instances; switching away from a page detaches
        // it from the visual tree (Unloaded) and switching back
        // re-adds it (Loaded). Attach only runs once — at first
        // navigation — so if we subscribed there, the page would
        // lose event subscriptions on the first sidebar switch and
        // never get them back.
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm)
    {
        // Just store the VM / tracker and run the initial Refresh.
        // Event subscriptions happen in OnPageLoaded which fires
        // right after the shell mounts us in the visual tree.
        base.Attach(vm);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // Cross-page pin updates: other Hardware pages raise this after
        // a successful flash write so we refresh our conflict labels.
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        HardwarePins.PinAssignmentsChanged += OnExternalPinChange;

        if (Vm != null)
        {
            // BulkRefreshed covers preset load / factory reset /
            // reconnect — all silently update _outputPins and
            // _outputSlotTypes via FetchAll.
            Vm.BulkRefreshed -= OnBulkRefreshed;
            Vm.BulkRefreshed += OnBulkRefreshed;
            // PropertyChanged catches Platform changes (board swap).
            Vm.PropertyChanged -= OnVmPropertyChanged;
            Vm.PropertyChanged += OnVmPropertyChanged;
            if (!_watchingPins) { _watchingPins = true; Vm.WatchPins(); }

            // Sync from current VM state — covers any events that
            // fired while we were unloaded (sidebar navigated away,
            // then back, after an external preset switch).
            PopulateAfterFetch();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        if (Vm != null)
        {
            Vm.BulkRefreshed -= OnBulkRefreshed;
            Vm.PropertyChanged -= OnVmPropertyChanged;
            if (_watchingPins) { _watchingPins = false; Vm.UnwatchPins(); }
        }
    }

    private bool _watchingPins;

    private void OnExternalPinChange()
    {
        // Schedule on the dispatcher — event is raised from arbitrary
        // contexts (e.g. inside a USB callback if a page does the work
        // off-thread).
        DispatcherQueue.TryEnqueue(RefreshAllConflicts);
    }

    private void OnBulkRefreshed(object? sender, EventArgs e)
    {
        // The bulk path is already on the UI thread (BulkRefreshed fires
        // from the same dispatcher block), but TryEnqueue is the harmless
        // default for any cross-thread caller. PopulateAfterFetch just
        // mirrors the (now-fresh) VM state into the existing row combos
        // — no row rebuild, no extra device fetches.
        DispatcherQueue.TryEnqueue(PopulateAfterFetch);
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // What the last message says is what Undo takes back.
        if (e.PropertyName == nameof(MainViewModel.IsUndoingSettings) && Vm?.IsUndoingSettings == true)
            DispatcherQueue.TryEnqueue(ClearStatus);
        // Platform changes (first connect after Settings opens, or a
        // board swap from RP2040 to RP2350 / vice versa) change the
        // number of output rows — 3 vs 5. The card layout is decided
        // by HardwarePins.AllPinOutputs(Vm.Platform) inside Refresh,
        // so just call Refresh to rebuild. The follow-up BulkRefreshed
        // event from the same connect flow will populate values.
        if (e.PropertyName == nameof(MainViewModel.Platform))
            DispatcherQueue.TryEnqueue(Refresh);
        else if (e.PropertyName is MainViewModel.OutputBlockProperty)
            DispatcherQueue.TryEnqueue(PopulateAfterFetch);
        // What the notices under the switch and count depend on.
        else if (e.PropertyName is nameof(MainViewModel.AdatEnabled) or nameof(MainViewModel.SampleRateHz)
                 or nameof(MainViewModel.OutputLatencyStatus) or nameof(MainViewModel.OutputLatencyOptions)
                 or nameof(MainViewModel.I2sInputEnabled))
            DispatcherQueue.TryEnqueue(RefreshBlock);
        // The device moved a slot itself (a left-pin SET moved the PWM partner,
        // a PWM type it reverted, another host).
        else if (e.PropertyName is MainViewModel.OutputSlotsProperty or nameof(MainViewModel.AnySlotIsPwm)
                 or nameof(MainViewModel.IsOverWifi))
            DispatcherQueue.TryEnqueue(PopulateAfterFetch);
    }

    /// <summary>Where a pin the Overview linked here is set. The rows are rebuilt
    /// from a device read, so this asks the rows as they stand rather than relying
    /// on a registration that a refresh in flight may not have redone yet.</summary>
    public override bool HighlightPin(byte pin)
    {
        if (Vm == null) return false;
        foreach (var (output, _, gpioPicker, _) in _rows)
        {
            if (Vm.GetOutputPinValue(output.Id) != pin) continue;
            if (output.SlotIndex >= Vm.EventualOutputBlock.Count) UnusedGroup.IsExpanded = true;
            PinFlash.Play(gpioPicker);
            return true;
        }
        return false;
    }

    protected override void Refresh()
    {
        if (Vm == null) return;

        // Wipe and rebuild rows. Cheaper than reconciling differential
        // updates and the page rarely refreshes (only on Attach or a
        // VM-driven bulk refetch).
        OutputRowsHost.Children.Clear();
        UnusedRowsHost.Children.Clear();
        _rows.Clear();
        _cards.Clear();
        _laidOutCount = -1;

        var outputs = HardwarePins.AllPinOutputs(Vm.Platform);

        // Fetch current device state on a background thread, then
        // populate the UI on the dispatcher. Same pattern as the legacy
        // dialog — keeps the USB IO off the UI thread.
        var fetchVm = Vm; // avoid closure on nullable property
        _ = Task.Run(() =>
        {
            foreach (var o in outputs)
                fetchVm.FetchOutputPin(o.Id);
            int slotCount = fetchVm.NumOutputSlots;
            for (int s = 0; s < slotCount; s++)
            {
                fetchVm.FetchOutputSlotType(s);
                if (fetchVm.PwmSupported)
                {
                    fetchVm.FetchOutputPinR(s);
                    fetchVm.FetchPwmLevel(s);
                }
            }
            fetchVm.FetchOutputBlock();
        }).ContinueWith(_ =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                PopulateAfterFetch();
            });
        });

        // Build cards immediately with default values; PopulateAfterFetch
        // overwrites them once the device replies. This means the page
        // is interactive even before the fetch completes — the user
        // just sees default pin values briefly.
        //
        // LayoutCards places them: those in use above, the rest in the fold.
        foreach (var output in outputs) BuildPinCard(output);
        LayoutCards();

        // Populate the GPIO combos with usable pins for the initial
        // render — without this they'd start empty (BuildPinCard no
        // longer fills them with all pins).
        RefreshAllConflicts();
    }

    /// <summary>Two columns of cards: the outputs in use, then the unused ones in
    /// the fold. Cards move between the two only when the count changes.</summary>
    private void LayoutCards()
    {
        int count = Vm!.EventualOutputBlock.Count;
        if (count == _laidOutCount) return;
        _laidOutCount = count;
        OutputRowsHost.Children.Clear();
        UnusedRowsHost.Children.Clear();
        Place(OutputRowsHost, _rows.Where(r => r.output.SlotIndex < count));
        Place(UnusedRowsHost, _rows.Where(r => r.output.SlotIndex >= count));
        UnusedGroup.Visibility = UnusedRowsHost.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        void Place(Grid host, IEnumerable<(HardwarePins.PinOutput output, ComboBox, ComboBox, Border)> rows)
        {
            host.RowDefinitions.Clear();
            int i = 0;
            foreach (var (output, _, _, _) in rows)
            {
                if (i % 2 == 0) host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var card = _cards[output.Id].Card;
                Grid.SetRow(card, i / 2);
                Grid.SetColumn(card, i % 2);
                host.Children.Add(card);
                i++;
            }
        }
    }

    /// <summary>The switch, the count and what each stopped output is waiting for.</summary>
    private void RefreshBlock()
    {
        if (Vm == null) return;
        var live = Vm.CurrentOutputBlock;
        var pending = Vm.PendingOutputBlock;
        var block = Vm.EventualOutputBlock;
        int slots = Vm.NumOutputSlots;
        // What would stop the counted slots from starting while the switch is off.
        var problems = block.On ? Array.Empty<OutputStartProblem>() : Vm.OutputStartProblems(block with { On = true });

        bool was = _suppress;
        _suppress = true;
        try
        {
            BlockCard.Visibility = Vm.OutputSwitchSupported ? Visibility.Visible : Visibility.Collapsed;
            // Never disabled while a change is on its way: that would throw the
            // keyboard focus onto the next control.
            var shown = _wantedBlock ?? block;
            BlockToggle.IsOn = shown.On;
            BlockToggle.IsEnabled = Vm.CanWrite(VC.OUTPUT.ENABLE);
            ToolTipService.SetToolTip(BlockCard, Vm.WiredOnlyReason(VC.OUTPUT.ENABLE));
            BlockRing.IsActive = pending is { } p && p.On != live.On;

            if (CountCombo.Items.Count != slots)
            {
                CountCombo.Items.Clear();
                for (int n = 1; n <= slots; n++) CountCombo.Items.Add(new ComboBoxItem { Content = n.ToString(), Tag = n });
            }
            CountCombo.SelectedIndex = Math.Clamp(shown.Count, 1, slots) - 1;
            CountCombo.IsEnabled = Vm.CanWrite(VC.OUTPUT.SLOT_COUNT);
            ToolTipService.SetToolTip(CountCard, Vm.WiredOnlyReason(VC.OUTPUT.SLOT_COUNT));
            CountRing.IsActive = pending is { } q && q.Count != live.Count;
        }
        finally { _suppress = was; }

        CountText.Text = $"{Math.Min(block.Count, slots)} of {slots} stereo outputs {(block.On ? "in use, sample-aligned" : "in use once enabled")}";
        CountLimit.Text = RaiseLimit(block, slots) ?? "";
        CountLimit.Visibility = CountLimit.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var lines = problems.Where(x => x.Slot == null).Select(x => $"Can't start: {x.Text}").ToList();
        bool warn = lines.Count > 0;
        if (OutputBlock.NothingPlays(block, Vm.AdatSupported, Vm.AdatEnabled, Vm.SampleRateHz) is { } notice)
        {
            lines.Insert(0, notice.Text);
            warn |= notice.Silent;
        }
        BlockNotice.Text = string.Join(Environment.NewLine, lines);
        BlockNotice.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BlockNotice.Foreground = warn ? SaveUi.Warning : SaveUi.Secondary;

        foreach (var (output, _, _, _) in _rows)
        {
            var detail = _cards[output.Id].Detail;
            string? problem = problems.FirstOrDefault(x => x.Slot == output.SlotIndex).Text;
            detail.Text = problem != null ? $"Can't start: {problem}" : SlotDetail(output.SlotIndex) ?? "";
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            detail.Foreground = problem != null ? SaveUi.Warning : SaveUi.Secondary;
        }
    }

    /// <summary>What an output that is not running does with its pins; null while it runs.</summary>
    private string? SlotDetail(int slot)
    {
        bool runs = Vm!.CurrentOutputBlock.Uses(slot);
        if (Vm.EventualOutputBlock.Uses(slot) != runs) return runs ? "Stopping" : "Starting";
        if (runs) return null;
        bool pwm = Vm.GetOutputSlotType(slot) == OutputSlotType.Pwm;
        byte[] pins = pwm ? [Vm.GetOutputPinValue(slot), Vm.GetOutputPinR(slot)] : [Vm.GetOutputPinValue(slot)];
        var held = pins.Select(p => Vm.PinOwner(p, PinFunction.Output, slot) is { } who ? $"GPIO {p} is held by {who}" : null)
            .OfType<string>().ToList();
        return held.Count > 0 ? "Not running. " + string.Join("; ", held) : $"Not running, {(pwm ? "pins" : "pin")} free";
    }

    /// <summary>Why the count cannot go up from here, for the first count that would be refused.</summary>
    private string? RaiseLimit(OutputBlock block, int slots)
    {
        if (!block.On) return null;
        for (int n = block.Count + 1; n <= slots; n++)
            if (Vm!.OutputStartProblems(block with { Count = n }) is { Count: > 0 } problems)
                return $"Can't raise to {n}: {problems[0].Text}.";
        return null;
    }

    private void OnBlockToggled(object sender, RoutedEventArgs e)
    {
        bool on = BlockToggle.IsOn;
        if (!_suppress && Vm != null) _ = ApplyBlock(b => b with { On = on });
    }

    private void OnCountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress && Vm != null && CountCombo.SelectedItem is ComboBoxItem { Tag: int n }) _ = ApplyBlock(b => b with { Count = n });
    }

    /// <summary>The device answers at once and makes the change a moment later, so
    /// the page waits for it to land. A change made meanwhile goes next.</summary>
    private async Task ApplyBlock(Func<OutputBlock, OutputBlock> change)
    {
        var vm = Vm!;
        _wantedBlock = change(_wantedBlock ?? vm.EventualOutputBlock);
        if (_applyingBlock) return;
        _applyingBlock = true;
        (string Text, bool IsError)? result = null;
        ClearStatus();
        try
        {
            while (Vm == vm && _wantedBlock is { } wanted && vm.EventualOutputBlock is var before && wanted != before)
            {
                // Off comes first, so a count is not refused for pins that are about to be free.
                bool sendSwitch = wanted.On != before.On && (!wanted.On || wanted.Count == before.Count);
                bool? on = sendSwitch ? wanted.On : null;
                int? count = sendSwitch ? null : wanted.Count;
                var target = new OutputBlock(on ?? before.On, count ?? before.Count);
                result = await Task.Run(() =>
                {
                    byte status = on is { } o ? vm.SetOutputsEnabled(o) : vm.SetOutputSlotCount(target.Count);
                    if (status != PinConfigResult.Success)
                    {
                        vm.FetchOutputBlock();
                        return (OutputBlock.RefusalMessage(status, target, on == true, vm.DescribeOutputRefusal(target)), true);
                    }
                    if (!vm.AwaitOutputBlock(on, count)) return ("The device accepted the change but has not made it yet", true);
                    return (on is { } now ? $"Main outputs {(now ? "enabled" : "disabled")}" : $"Main outputs set to {target.Count}", false);
                });
                if (result.Value.IsError) break;
            }
        }
        finally
        {
            _applyingBlock = false;
            _wantedBlock = null;
        }
        if (Vm != vm) return;
        PopulateAfterFetch();
        if (result is { } r) ShowStatus(r.Text, r.IsError);
    }

    private void PopulateAfterFetch()
    {
        if (Vm == null) return;
        LayoutCards();
        _suppress = true;
        try
        {
            foreach (var (output, typePicker, _, badge) in _rows)
            {
                // GPIO combo selection is handled by RefreshAllConflicts
                // below (rebuilds the combo with only usable pins and
                // restores the current selection by Tag).
                byte currentPin = Vm.GetOutputPinValue(output.Id);
                UpdateBadgeVisibility(badge, currentPin, output.DefaultPin);

                SelectType(typePicker, output.SlotIndex);
            }
        }
        finally { _suppress = false; }
        RefreshPwmNote();
        RefreshAllConflicts();
    }

    /// <summary>The note covers unused outputs too: their pins are set here as well.</summary>
    private void RefreshPwmNote() =>
        PwmNote.Visibility = Enumerable.Range(0, Vm!.NumOutputSlots).Any(s => Vm.GetOutputSlotType(s) == OutputSlotType.Pwm)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Build one output card: a bordered block with a header row
    /// (colored dot + label, DEFAULT chip right-aligned) and a
    /// controls row (type combo + GPIO combo, each filling half the
    /// card width). Cards are placed by the caller into the 2-column
    /// grid container.
    /// </summary>
    private void BuildPinCard(HardwarePins.PinOutput output)
    {
        var card = new Border
        {
            Background = (Brush)Application.Current.Resources["LayerFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 12),
        };

        var content = new Grid { RowSpacing = 10 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // header
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // controls

        // ── Header row: dot + label on the left, DEFAULT chip on the right ──
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var idGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        idGroup.Children.Add(new Ellipse
        {
            Width = 10, Height = 10,
            Fill = new SolidColorBrush(output.Color),
            VerticalAlignment = VerticalAlignment.Center,
        });
        idGroup.Children.Add(new TextBlock
        {
            Text = output.Detail,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(idGroup, 0);
        header.Children.Add(idGroup);

        var badge = new Border
        {
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "DEFAULT",
                FontSize = 9,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }
        };
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);

        Grid.SetRow(header, 0);
        content.Children.Add(header);

        // ── Controls row: type combo (PWM rows carry the quality) + GPIO combo ──
        var controls = new Grid { ColumnSpacing = 8 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var typePicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        typePicker.Items.Add(new ComboBoxItem { Content = "S/PDIF", Tag = new TypeChoice(OutputSlotType.Spdif, null) });
        typePicker.Items.Add(new ComboBoxItem { Content = "I²S",    Tag = new TypeChoice(OutputSlotType.I2S, null) });
        if (Vm?.PwmSupported == true)
            AddPwmChoices(typePicker);
        typePicker.SelectedIndex = 0;
        typePicker.Tag = output;
        typePicker.SelectionChanged += OnOutputTypeChanged;
        Grid.SetColumn(typePicker, 0);
        controls.Children.Add(typePicker);

        // Rows come from the board's OUTPUT_PIN_AVAIL (RefreshGpioCombo).
        var gpioPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = output,
        };
        gpioPicker.SelectionChanged += OnGpioChanged;
        Grid.SetColumn(gpioPicker, 1);
        controls.Children.Add(gpioPicker);

        // The detail line shows only while the output is not running.
        var detail = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(controls);
        body.Children.Add(detail);
        Grid.SetRow(body, 1);
        content.Children.Add(body);

        card.Child = content;

        _rows.Add((output, typePicker, gpioPicker, badge));
        _cards[output.Id] = (card, detail);
    }

    // ── Live-apply handlers ──────────────────────────────────────────
    // Per-preset parameters — each control change writes through
    // immediately, with revert + status text on error.

    private async void OnOutputTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo || combo.Tag is not HardwarePins.PinOutput output) return;
        if (combo.SelectedItem is not ComboBoxItem { Tag: TypeChoice choice }) return;
        var newType = choice.Type;
        int slot = output.SlotIndex;
        var vm = Vm;
        bool typeChanges = newType != vm.GetOutputSlotType(slot);
        bool levelChanges = choice.Level is byte lv && lv != vm.GetPwmLevel(slot);
        if (!typeChanges && !levelChanges) return;

        ClearStatus();
        // A PWM row sets the type, then its quality level (stored for every
        // slot type, so it is only written once the type is accepted).
        var (status, levelStatus) = await Task.Run(() =>
        {
            byte st = PinConfigResult.Success;
            if (typeChanges)
            {
                st = vm.SetOutputSlotType(slot, newType);
                // Switching to PWM may move the right pin onto the partner. The
                // type is re-read only on failure: the device applies a new type
                // later (after the DAC mute hold), so a GET now returns the old one.
                if (st != PinConfigResult.Success) vm.FetchOutputSlotType(slot);
                if (newType == OutputSlotType.Pwm || st != PinConfigResult.Success) vm.FetchOutputPinR(slot);
            }
            byte lst = PinConfigResult.Success;
            if (st == PinConfigResult.Success && levelChanges)
                lst = vm.SetPwmLevel(slot, choice.Level!.Value);
            return (st, lst);
        });

        _suppress = true;
        SelectType(combo, slot);
        _suppress = false;
        RefreshPwmNote();

        if (status == PinConfigResult.Success)
        {
            if (typeChanges)
            {
                HardwarePins.RaisePinAssignmentsChanged();
                RefreshAllConflicts();
            }
            string name = choice.Level is byte l ? $"PWM ({MainViewModel.PwmLevelName(l)})" : MainViewModel.OutputTypeName(newType);
            if (levelStatus == PinConfigResult.Success)
                ShowStatus($"{output.Name} set to {name}", isError: false);
            else
                ShowStatus(typeChanges
                    ? $"{output.Name} set to PWM, but its quality was not changed: the device did not answer"
                    : $"{output.Name} PWM quality not changed: the device did not answer", isError: true);
            return;
        }

        bool pwm = newType == OutputSlotType.Pwm;
        if (status == PinConfigResult.PinInUse && pwm)
        {
            // The pair it would start on is held: name who holds it.
            byte left = vm.GetOutputPinValue(output.Id), right = vm.GetOutputPinR(slot);
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(vm, PinFunction.PwmOut, slot),
                $"Can't switch {output.Name} to PWM: its pin pair is in use or on a PWM slice the device reserves. Move its pin to a free pair first.",
                $"Can't switch {output.Name} to PWM:", left, right);
            return;
        }
        if (status == PinConfigResult.PinInUse)
        {
            // Going to I2S brings the shared clock pair in alongside the slot's
            // own data pin, so any of the three may be what is already held.
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(vm, PinFunction.Output, slot),
                $"Can't switch {output.Name} to I2S: its clock pins are in use",
                $"Can't switch {output.Name} to I2S:",
                vm.I2SBckPin, (byte)(vm.I2SBckPin + 1), vm.GetOutputPinValue(output.Id));
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin when pwm => $"Can't switch {output.Name} to PWM: its two pins are not one PWM slice",
            PinConfigResult.OutputActive when pwm => $"Can't switch {output.Name} to PWM: set the latency to 3 ms or more under General > Device first, at a sample rate PWM supports",
            _ => I2SError(status, output.Name),
        }, isError: true);
    }

    private async void OnGpioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo || combo.Tag is not HardwarePins.PinOutput output) return;
        if (PinPicker.SelectedPin(combo) is not byte newPin || newPin == Vm.GetOutputPinValue(output.Id)) return;

        ClearStatus();
        var vm = Vm;
        if (vm.GetOutputSlotType(output.SlotIndex) == OutputSlotType.Pwm)
        {
            await SetPwmLeftPin(output, newPin);
            return;
        }

        // Through the ordered apply, like the Mac: a move onto another
        // output's pin swaps the two through a free pin.
        var target = new PinIOConfig { OutputPins = Enumerable.Range(0, vm.NumOutputSlots).Select(vm.GetOutputPinValue).ToArray() };
        if (output.Id < target.OutputPins.Length) target.OutputPins[output.Id] = newPin;
        var (problems, notes) = await Task.Run(() =>
        {
            var r = vm.ApplyPinIO(target);
            for (int s = 0; s < vm.NumOutputSlots; s++) vm.FetchOutputPin(s);
            return r;
        });

        foreach (var (o, _, _, badge) in _rows)
            UpdateBadgeVisibility(badge, vm.GetOutputPinValue(o.Id), o.DefaultPin);
        HardwarePins.RaisePinAssignmentsChanged();
        RefreshAllConflicts();
        if (problems.Count == 0)
            ShowStatus(notes.Count > 0 ? notes[0] : $"{output.Name} → GPIO {newPin}", isError: false);
        else
            ShowStatus(string.Join(". ", problems), isError: true);
    }

    /// <summary>Set a PWM slot's left pin in one SET: the device checks the
    /// pair as a unit and moves the right pin to the new pin's partner.</summary>
    private async Task SetPwmLeftPin(HardwarePins.PinOutput output, byte pin)
    {
        var vm = Vm!;
        int slot = output.SlotIndex;
        var status = await Task.Run(() =>
        {
            var st = vm.SetOutputPinValue(output.Id, pin);
            vm.FetchOutputPin(output.Id);
            vm.FetchOutputPinR(slot);
            return st;
        });
        UpdateRowBadge(output, vm.GetOutputPinValue(output.Id));
        HardwarePins.RaisePinAssignmentsChanged();
        RefreshAllConflicts();
        switch (status)
        {
            case PinConfigResult.Success:
                ShowStatus($"{output.Name} PWM pins set to GPIO {pin}/{vm.GetOutputPinR(slot)}", isError: false);
                break;
            case PinConfigResult.PinInUse:
                ShowPinConflict(StatusText, StatusPinButton,
                    HardwarePins.BuildAssignmentMap(vm, PinFunction.PwmOut, slot),
                    $"Can't move {output.Name} to GPIO {pin}: its PWM pair is in use",
                    $"Can't move {output.Name} to GPIO {pin}:", pin, (byte)(pin ^ 1));
                break;
            case PinConfigResult.InvalidPin:
                ShowStatus($"GPIO {pin} has no free PWM partner for {output.Name}", isError: true);
                break;
            case 0xFF:
                ShowStatus($"{output.Name} pins not changed: the device did not answer", isError: true);
                break;
            default:
                ShowStatus($"Failed to set {output.Name} pin", isError: true);
                break;
        }
    }

    private static void AddPwmChoices(ComboBox combo)
    {
        foreach (var level in new[] { MainViewModel.PwmLevelLow, MainViewModel.PwmLevelMedium, MainViewModel.PwmLevelHigh })
        {
            var item = new ComboBoxItem { Content = PwmChoiceName(level), Tag = new TypeChoice(OutputSlotType.Pwm, level) };
            ToolTipService.SetToolTip(item, "PWM quality. Higher levels lower in-band noise and distortion at more CPU cost.");
            combo.Items.Add(item);
        }
    }

    /// <summary>Select a slot's row: its type, and for PWM its quality level.</summary>
    private void SelectType(ComboBox combo, int slot)
    {
        if (Vm == null) return;
        var type = Vm.GetOutputSlotType(slot);
        byte? level = type == OutputSlotType.Pwm ? Vm.GetPwmLevel(slot) : null;
        ComboBoxItem? Find() => combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag is TypeChoice c && c.Type == type && c.Level == level);
        var item = Find();
        // A PWM slot on a board this app lists without PWM: show it anyway.
        if (item == null && type == OutputSlotType.Pwm)
        {
            AddPwmChoices(combo);
            item = Find();
        }
        bool was = _suppress;
        _suppress = true;
        combo.SelectedItem = item;
        _suppress = was;
    }

    private void UpdateRowBadge(HardwarePins.PinOutput output, byte newPin)
    {
        var row = _rows.FirstOrDefault(r => r.output.Id == output.Id);
        if (row != default)
            UpdateBadgeVisibility(row.badge, newPin, output.DefaultPin);
    }

    private void RevertGpioCombo(HardwarePins.PinOutput output)
    {
        if (Vm == null) return;
        var row = _rows.FirstOrDefault(r => r.output.Id == output.Id);
        if (row == default) return;
        PinPicker.Select(row.gpioPicker, Vm.GetOutputPinValue(output.Id));
    }

    private static void UpdateBadgeVisibility(Border badge, byte currentPin, byte defaultPin) =>
        badge.Visibility = currentPin == defaultPin ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Refill every GPIO picker from the board's answer.</summary>
    private void RefreshAllConflicts()
    {
        if (Vm == null) return;
        foreach (var (output, _, picker, _) in _rows)
            RefreshGpioCombo(output, picker);
        RefreshBlock();
    }

    /// <summary>
    /// One output's GPIO picker, from the board's OUTPUT_PIN_AVAIL for its
    /// slot: the pins it may drive, held ones disabled with their owner named.
    /// The board refuses a pin change while the slot is I2S and streaming
    /// (STATE), which locks the picker with the reason.
    /// </summary>
    private void RefreshGpioCombo(HardwarePins.PinOutput targetOutput, ComboBox picker)
    {
        if (Vm == null) return;
        int slot = targetOutput.SlotIndex;
        byte currentPin = Vm.GetOutputPinValue(targetOutput.Id);
        // A PWM slot picks its left pin from the pair query, and the menu
        // lists pairs: the left pin's slice partner is the only legal right
        // pin, and a left-pin SET moves it there. The selected row shows the
        // device's actual right pin.
        bool pwm = Vm.GetOutputSlotType(slot) == OutputSlotType.Pwm;
        var key = pwm ? PinAvailKey.Pwm(slot) : PinAvailKey.Output(slot);
        // Output and PWM pins are allowed over Wi-Fi (firmware 0ae2558); the
        // registry decides, so this follows it if that ever changes.
        string? locked = Vm.PinEditUnavailableReason(pwm ? PinFunction.PwmOut : PinFunction.Output)
            ?? (Vm.PinAvail(key)?.Status == PinAvailability.StatusState ? "This output's pin can't change while it is in use" : null);
        byte right = Vm.GetOutputPinR(slot);
        Func<byte, string>? title = pwm ? p => p == currentPin ? $"GPIO {p}/{right}" : $"GPIO {p}/{p ^ 1}" : null;
        _suppress = true;
        try
        {
            PinPicker.Bind(picker, Vm.PinChoices(key, currentPin), currentPin, locked, rowTitle: title);
            if (locked == null)
                ToolTipService.SetToolTip(picker, pwm ? "Left channel pin / right channel pin." : null);
        }
        finally { _suppress = false; }
    }

    private async void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        ClearStatus();

        // Every slot S/PDIF on its default pin, and the clocks at their
        // defaults (MCK off on GPIO 13 at 128x, BCK 14). One PinIOApply run, so
        // the SETs go in the order the board accepts: a function holds its
        // pins only while on, and a swap between two outputs goes through a
        // free pin.
        var vm = Vm;
        var target = new PinIOConfig
        {
            SlotTypes = Enumerable.Repeat((byte)OutputSlotType.Spdif, vm.NumOutputSlots).ToArray(),
            OutputPins = Enumerable.Range(0, vm.NumOutputSlots)
                .Select(id => _rows.FirstOrDefault(r => r.output.Id == id).output?.DefaultPin ?? vm.GetOutputPinValue(id))
                .ToArray(),
            OutputPinsR = vm.PwmSupported
                ? Enumerable.Range(0, vm.NumOutputSlots)
                    .Select(i => i < MainViewModel.OutputPinRDefaults.Length ? MainViewModel.OutputPinRDefaults[i] : vm.GetOutputPinR(i)).ToArray()
                : null,
            BckPins = new[] { (byte)14, vm.I2sBckPinSlave },
            MckEnabled = false,
            // The firmware default (config.h PICO_I2S_MCK_PIN): GPIO 13 is no
            // clock output on an RP2040, which refuses it.
            MckPin = (byte)(vm.Platform == "RP2350" ? 13 : 21),
            MckMultiplier = 128,
        };
        var (problems, notes) = await Task.Run(() => vm.ApplyPinIO(target));

        _suppress = true;
        foreach (var (output, typePicker, gpioPicker, badge) in _rows)
        {
            SelectType(typePicker, output.SlotIndex);
            UpdateBadgeVisibility(badge, vm.GetOutputPinValue(output.Id), output.DefaultPin);
        }
        _suppress = false;
        RefreshPwmNote();

        HardwarePins.RaisePinAssignmentsChanged();
        RefreshAllConflicts();
        if (problems.Count > 0)
            ShowStatus("Reset incomplete: " + string.Join("; ", problems), isError: true);
        else
            ShowStatus("All hardware settings reset to defaults."
                       + (notes.Count > 0 ? " " + string.Join(" ", notes.Select(n => n + ".")) : ""), isError: false);
    }

    private void ShowStatus(string msg, bool isError)
    {
        // Any message that isn't a pin conflict takes the eye away, so one is
        // never left pointing at the destination of the message before it.
        PinConflict.Disarm(StatusPinButton);
        StatusText.Text = msg;
        StatusText.Foreground = new SolidColorBrush(isError
            ? Color.FromArgb(255, 240, 100, 100)
            : Color.FromArgb(255, 100, 200, 140));
        StatusText.Visibility = Visibility.Visible;
    }

    private void ClearStatus()
    {
        PinConflict.Disarm(StatusPinButton);
        StatusText.Visibility = Visibility.Collapsed;
    }

    private static string GpioError(byte status, string outputName) => status switch
    {
        PinConfigResult.InvalidPin    => "Invalid GPIO pin number",
        PinConfigResult.PinInUse      => "Pin is already assigned to another output",
        PinConfigResult.InvalidOutput => "Invalid output index",
        PinConfigResult.OutputActive  => $"{outputName} must be disabled before changing its pin",
        0xFF                          => "USB transfer failed — device may be disconnected",
        _                             => $"Unknown error (0x{status:X2})"
    };

    private static string I2SError(byte status, string contextName) => status switch
    {
        PinConfigResult.InvalidPin    => "Invalid GPIO pin number",
        PinConfigResult.PinInUse      => "Pin is already assigned to another function",
        PinConfigResult.InvalidOutput => "This device does not have that output",
        PinConfigResult.OutputActive  => "Cannot change while I²S outputs are active",
        0xFF                          => "USB transfer failed — device may be disconnected",
        _                             => $"Unknown error (0x{status:X2})"
    };

    // ── ISettingsPage ──────────────────────────────────────────────────
    public string Id => "hardware.output-assignment";
    public string Title => "Main Outputs";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => ""; // Speakers
    public int Order => 10;
    public bool IsAvailable(MainViewModel vm) => true;
    public bool HoldsWiring => true;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new HardwareOutputAssignmentPage();
        p.Attach(vm);
        return p;
    }
}
