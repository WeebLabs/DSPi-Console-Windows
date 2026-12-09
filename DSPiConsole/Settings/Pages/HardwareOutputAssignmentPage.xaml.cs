using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › Output Assignment — per-output Type (S/PDIF / I²S)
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
    private bool _suppress;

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

    public override void Attach(MainViewModel vm, IPendingChangeTracker tracker)
    {
        // Just store the VM / tracker and run the initial Refresh.
        // Event subscriptions happen in OnPageLoaded which fires
        // right after the shell mounts us in the visual tree.
        base.Attach(vm, tracker);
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
        // Platform changes (first connect after Settings opens, or a
        // board swap from RP2040 to RP2350 / vice versa) change the
        // number of output rows — 3 vs 5. The card layout is decided
        // by HardwarePins.AllPinOutputs(Vm.Platform) inside Refresh,
        // so just call Refresh to rebuild. The follow-up BulkRefreshed
        // event from the same connect flow will populate values.
        if (e.PropertyName == nameof(MainViewModel.Platform))
            DispatcherQueue.TryEnqueue(Refresh);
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
        _rows.Clear();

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
                fetchVm.FetchOutputSlotType(s);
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
        // Layout: 2-column grid, one card per output. Cards land at
        // (i/2, i%2). Row definitions are added on demand so a 3-output
        // RP2040 gets 2 rows, a 5-output RP2350 gets 3.
        OutputRowsHost.RowDefinitions.Clear();
        int rowCount = (outputs.Count + 1) / 2;
        for (int r = 0; r < rowCount; r++)
            OutputRowsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < outputs.Count; i++)
        {
            var card = BuildPinCard(outputs[i]);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            OutputRowsHost.Children.Add(card);
        }

        // Populate the GPIO combos with usable pins for the initial
        // render — without this they'd start empty (BuildPinCard no
        // longer fills them with all pins).
        RefreshAllConflicts();
    }

    private void PopulateAfterFetch()
    {
        if (Vm == null) return;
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

                // Type (S/PDIF / I²S)
                var t = Vm.GetOutputSlotType(output.SlotIndex);
                typePicker.SelectedIndex = t == OutputSlotType.I2S ? 1 : 0;
            }
        }
        finally { _suppress = false; }
        RefreshAllConflicts();
    }

    /// <summary>
    /// Build one output card: a bordered block with a header row
    /// (colored dot + label, DEFAULT chip right-aligned) and a
    /// controls row (type combo + GPIO combo, each filling half the
    /// card width). Cards are placed by the caller into the 2-column
    /// grid container.
    /// </summary>
    private FrameworkElement BuildPinCard(HardwarePins.PinOutput output)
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

        // ── Controls row: type combo + GPIO combo, equal width ──
        var controls = new Grid { ColumnSpacing = 8 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var typePicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        typePicker.Items.Add(new ComboBoxItem { Content = "S/PDIF", Tag = OutputSlotType.Spdif });
        typePicker.Items.Add(new ComboBoxItem { Content = "I²S",    Tag = OutputSlotType.I2S });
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

        Grid.SetRow(controls, 1);
        content.Children.Add(controls);

        card.Child = content;

        _rows.Add((output, typePicker, gpioPicker, badge));
        return card;
    }

    // ── Live-apply handlers ──────────────────────────────────────────
    // Per-preset parameters — each control change writes through
    // immediately, with revert + status text on error.

    private async void OnOutputTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo || combo.Tag is not HardwarePins.PinOutput output) return;
        if (combo.SelectedItem is not ComboBoxItem item || item.Tag is not OutputSlotType newType) return;

        ClearStatus();

        var status = await Task.Run(() => Vm.SetOutputSlotType(output.SlotIndex, newType));

        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            RefreshAllConflicts();
            // Slot-type changes are slot-scoped (one slot drives one
            // S/PDIF stereo pair or one I²S link), so the status message
            // names the slot, not the output. Pin changes below still
            // talk about the output (which GPIO it lives on).
            ShowStatus($"Slot {output.SlotIndex + 1} → {(newType == OutputSlotType.I2S ? "I²S" : "S/PDIF")}", isError: false);
            return;
        }

        // Revert UI to whatever the device actually reports.
        _suppress = true;
        combo.SelectedIndex = Vm.GetOutputSlotType(output.SlotIndex) == OutputSlotType.I2S ? 1 : 0;
        _suppress = false;
        if (status == PinConfigResult.PinInUse)
        {
            // Going to I2S brings the shared clock pair in alongside the slot's
            // own data pin, so any of the three may be what is already held.
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.Output, output.SlotIndex),
                I2SError(status, output.Name),
                Vm.I2SBckPin, (byte)(Vm.I2SBckPin + 1), Vm.GetOutputPinValue(output.Id));
            return;
        }
        ShowStatus(I2SError(status, output.Name), isError: true);
    }

    private async void OnGpioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo || combo.Tag is not HardwarePins.PinOutput output) return;
        if (PinPicker.SelectedPin(combo) is not byte newPin || newPin == Vm.GetOutputPinValue(output.Id)) return;

        ClearStatus();

        var status = await Task.Run(() => Vm.SetOutputPinValue(output.Id, newPin));

        if (status == PinConfigResult.Success)
        {
            UpdateRowBadge(output, newPin);
            HardwarePins.RaisePinAssignmentsChanged();
            RefreshAllConflicts();
            ShowStatus($"{output.Name} → GPIO {newPin}", isError: false);
            return;
        }


        RevertGpioCombo(output);
        if (status == PinConfigResult.PinInUse && Vm != null)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.Output, output.SlotIndex),
                GpioError(status, output.Name), newPin);
            return;
        }
        ShowStatus(GpioError(status, output.Name), isError: true);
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
        byte currentPin = Vm.GetOutputPinValue(targetOutput.Id);
        var key = PinAvailKey.Output(targetOutput.SlotIndex);
        string? locked = Vm.PinMapUnavailableReason
            ?? (Vm.PinAvail(key)?.Status == PinAvailability.StatusState ? "This output's pin can't change while it is in use" : null);
        _suppress = true;
        try { PinPicker.Bind(picker, Vm.PinChoices(key, currentPin), currentPin, locked); }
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
            BckPins = new[] { (byte)14, vm.I2sBckPinSlave },
            MckEnabled = false,
            MckPin = 13,
            MckMultiplier = 128,
        };
        var (problems, notes) = await Task.Run(() => vm.ApplyPinIO(target));

        _suppress = true;
        foreach (var (output, typePicker, gpioPicker, badge) in _rows)
        {
            typePicker.SelectedIndex = vm.GetOutputSlotType(output.SlotIndex) == OutputSlotType.I2S ? 1 : 0;
            UpdateBadgeVisibility(badge, vm.GetOutputPinValue(output.Id), output.DefaultPin);
        }
        _suppress = false;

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
        PinConfigResult.InvalidOutput => "Invalid output slot index",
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
    public UIElement BuildContent(MainViewModel vm, IPendingChangeTracker tracker)
    {
        var p = new HardwareOutputAssignmentPage();
        p.Attach(vm, tracker);
        return p;
    }
}
