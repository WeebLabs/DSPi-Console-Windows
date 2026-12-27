using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Usb;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › ADAT. The RP2350-only optical link, laid out like Hardware › I2S:
/// the clock mode and its lock state first, because it governs both directions,
/// then the 8-channel transmitter (enable + TX pin) and the 8-channel receiver
/// (enable + RX pin). The rate the DSPi generates as master is common to every
/// interface and lives on Hardware › Master Clock. Registered when the firmware
/// reports either half (see <see cref="IsAvailable"/>); whichever half is missing
/// hides, along with its heading and rule.
/// </summary>
public sealed partial class HardwareAdatPage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private bool _watchingPins;
    private DispatcherQueueTimer? _statusTimer;
    private readonly DSPiConsole.Core.InFlightGate _statusGate = new();

    public HardwareAdatPage()
    {
        InitializeComponent();

        // Both pin pickers are filled from the board's ADAT_TX/RX_PIN_AVAIL
        // (RefreshConflicts). The receive picker leads with "(Not set)": an
        // unset RX pin is a real state, and the input can't start until it's set.

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm)
    {
        base.Attach(vm);
        var fetchVm = vm;
        // Each fetch is skipped when its half isn't supported — the reads STALL on
        // firmware that lacks it, and the baselined support flags already know.
        _ = Task.Run(() =>
            {
                if (fetchVm.AdatSupported) fetchVm.FetchAdatConfig();
                if (fetchVm.AdatInputSupported) fetchVm.FetchAdatInputConfig();
            })
            .ContinueWith(_ => DispatcherQueue.TryEnqueue(Refresh));
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        HardwarePins.PinAssignmentsChanged += OnExternalPinChange;
        if (Vm != null)
        {
            Vm.PropertyChanged -= OnVmPropertyChanged;
            Vm.PropertyChanged += OnVmPropertyChanged;
            if (!_watchingPins) { _watchingPins = true; Vm.WatchPins(); }
            Refresh();
        }

        // The receiver's lock state has no push notification, so poll it while the
        // page is visible.
        _statusTimer = DispatcherQueue.CreateTimer();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(700);
        _statusTimer.Tick += (_, _) =>
        {
            // Skipped while the previous read is still out, so a slow link
            // can't stack reads up.
            if (Vm is { AdatInputSupported: true, AdatInputEnabled: true } vm)
                _statusGate.RunInBackground(() => vm.RefreshAdatInputStatus());
        };
        _statusTimer.Start();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        if (Vm != null)
        {
            Vm.PropertyChanged -= OnVmPropertyChanged;
            if (_watchingPins) { _watchingPins = false; Vm.UnwatchPins(); }
        }
        _statusTimer?.Stop();
        _statusTimer = null;
    }

    private void OnExternalPinChange() => DispatcherQueue.TryEnqueue(RefreshConflicts);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // What the last message says is what Undo takes back.
        if (e.PropertyName == nameof(MainViewModel.IsUndoingSettings) && Vm?.IsUndoingSettings == true)
            DispatcherQueue.TryEnqueue(ClearStatus);
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.AdatEnabled):
            case nameof(MainViewModel.AdatPin):
            case nameof(MainViewModel.AdatSupported):
            case nameof(MainViewModel.AdatInputEnabled):
            case nameof(MainViewModel.AdatInputPin):
            case nameof(MainViewModel.AdatInputSupported):
            case nameof(MainViewModel.AdatInputClockMode):
            case nameof(MainViewModel.IsOverWifi):
                DispatcherQueue.TryEnqueue(Refresh);
                break;
            case nameof(MainViewModel.AdatInputStatus):
                DispatcherQueue.TryEnqueue(RefreshLockPill);
                break;
        }
    }

    protected override void Refresh()
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            OutEnableToggle.IsOn = Vm.AdatEnabled;
            InEnableToggle.IsOn = Vm.AdatInputEnabled;
            SelectByStringTag(ClockModeCombo, Vm.AdatInputClockMode);
        }
        finally { _suppress = false; }
        RefreshSections();
        RefreshConflicts();
        RefreshLockPill();
        RefreshFreeRunWarning();

        // Where each direction's pin is set, for a click on it in the Overview's
        // map. Each claims its GPIO only while enabled, which is the same rule
        // the map itself follows.
        ClearPinTargets();
        if (Vm.AdatSupported && Vm.AdatEnabled) RegisterPinTarget(Vm.AdatPin, OutPinCombo);
        if (Vm.AdatInputSupported && Vm.AdatInputEnabled
            && Vm.AdatInputPin != MainViewModel.AdatInputPinUnset)
            RegisterPinTarget(Vm.AdatInputPin, InPinCombo);
    }

    /// <summary>Show the receiver's lock state beside the clock picker. Only
    /// meaningful once the input is on — the slave state is readable, never
    /// settable. It has no push notification, hence the polling timer above.</summary>
    private void RefreshLockPill()
    {
        if (Vm == null) return;
        var st = Vm.AdatInputStatus;
        if (!Vm.AdatInputSupported || !Vm.AdatInputEnabled || st == null)
        {
            ClockLockPill.Visibility = Visibility.Collapsed;
            return;
        }
        ClockLockPill.Visibility = Visibility.Visible;
        string rate = st.IsLocked ? $" · {st.DetectedRateText}" : "";
        ClockLockPill.Text = st.StateText + rate;
        ClockLockPill.Foreground = new SolidColorBrush(st.IsLocked
            ? Color.FromArgb(255, 100, 200, 140)
            : Color.FromArgb(255, 240, 180, 90));
    }

    /// <summary>Master clock mode with the ADAT output off means nothing external
    /// is locked to the DSPi's clock — the source drifts against it and produces
    /// periodic pops/clicks. Surface a warning with a one-click fix.</summary>
    private void RefreshFreeRunWarning()
    {
        FreeRunBar.IsOpen = Vm is
        {
            AdatInputSupported: true,
            AdatInputEnabled: true,
            AdatInputClockMode: 0, // Master
            AdatSupported: true,
            AdatEnabled: false,
        };
    }

    /// <summary>Show only the parts this firmware has. Clock and Input both come
    /// with the receiver, so the input half is what creates a second section —
    /// without it there is one section, and the headings and rules that exist to
    /// tell sections apart have nothing to do. Each rule sits above a section and
    /// shows only when that section has something above it to be divided from.</summary>
    private void RefreshSections()
    {
        if (Vm == null) return;
        bool tx = Vm.AdatSupported, rx = Vm.AdatInputSupported;

        ClockHeading.Visibility = Vis(rx);
        ClockModeCard.Visibility = Vis(rx);

        OutputDivider.Visibility = Vis(rx && tx);
        OutputHeading.Visibility = Vis(rx && tx);
        OutEnableCard.Visibility = Vis(tx);
        OutPinCard.Visibility = Vis(tx);

        // Input is only ever preceded by Clock, which is present whenever it is.
        InputDivider.Visibility = Vis(rx);
        InputHeading.Visibility = Vis(rx);
        InEnableCard.Visibility = Vis(rx);
        InPinCard.Visibility = Vis(rx);
    }

    private static Visibility Vis(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The two pin pickers, from the board's ADAT_TX/RX_PIN_AVAIL: claim
    /// mode while that half is on, store mode while it is off.</summary>
    private void RefreshConflicts()
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            if (Vm.AdatSupported)
                PinPicker.Bind(OutPinCombo, Vm.PinChoices(PinAvailKey.AdatTx, Vm.AdatPin), Vm.AdatPin,
                    Vm.PinEditUnavailableReason(PinFunction.AdatTx));
            if (Vm.AdatInputSupported)
            {
                int? rx = Vm.AdatInputPin == MainViewModel.AdatInputPinUnset ? null : Vm.AdatInputPin;
                PinPicker.Bind(InPinCombo, Vm.PinChoices(PinAvailKey.AdatRx, rx), rx ?? PinPicker.NoPin,
                    Vm.PinEditUnavailableReason(PinFunction.AdatRx), "(Not set)");
            }
        }
        finally { _suppress = false; }
    }

    // ── Output handlers ────────────────────────────────────────────────────

    private async void OnOutEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        bool enable = OutEnableToggle.IsOn;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetAdatEnable(enable));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus(enable ? "ADAT output enabled" : "ADAT output disabled", false);
            RefreshConflicts();
            return;
        }

        // Failed — revert the toggle to the actual state and explain.
        _suppress = true;
        OutEnableToggle.IsOn = Vm.AdatEnabled;
        _suppress = false;
        if (status == PinConfigResult.PinInUse)
        {
            await PromptForOutPinAsync();
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin => "The transmit pin isn't valid — pick a different GPIO.",
            PinConfigResult.InvalidOutput => "ADAT output isn't supported on this device.",
            _ => $"Failed to change ADAT output (0x{status:X2})"
        }, true);
    }

    /// <summary>The board refused to start the output: its pin is held. Name the
    /// holder; the picker lists the free pins to move to.</summary>
    private Task PromptForOutPinAsync()
    {
        if (Vm != null)
            ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm, PinFunction.AdatTx),
                "Can't enable the ADAT output: its pin is in use", "Can't enable the ADAT output:", Vm.AdatPin);
        return Task.CompletedTask;
    }

    /// <summary>The same for the input's receive pin.</summary>
    private Task PromptForInPinAsync()
    {
        if (Vm != null)
            ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm, PinFunction.AdatRx),
                "Can't enable the ADAT input: its pin is in use", "Can't enable the ADAT input:", Vm.AdatInputPin);
        return Task.CompletedTask;
    }

    private async void OnOutPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (PinPicker.SelectedPin(OutPinCombo) is not byte newPin || newPin == Vm.AdatPin) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetAdatPin(newPin));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"ADAT transmit pin set to GPIO {newPin}", false);
            return;
        }

        PinPicker.Select(OutPinCombo, Vm.AdatPin);
        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm, PinFunction.AdatTx),
                $"GPIO {newPin} is already in use", newPin);
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin => $"GPIO {newPin} can't drive the ADAT output",
            _ => $"Failed to set the ADAT transmit pin (0x{status:X2})"
        }, true);
    }

    // ── Input handlers ─────────────────────────────────────────────────────

    private async void OnInEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        bool enable = InEnableToggle.IsOn;
        ClearStatus();
        var status = await Task.Run(() => Vm.SetAdatInputEnable(enable));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            RefreshConflicts();
            return;
        }
        _suppress = true;
        InEnableToggle.IsOn = Vm.AdatInputEnabled;
        _suppress = false;
        if (status == PinConfigResult.PinInUse)
        {
            await PromptForInPinAsync();
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin => "Set a valid receive pin before enabling the ADAT input.",
            PinConfigResult.InvalidOutput => "ADAT input isn't supported on this device.",
            _ => $"Failed to change ADAT input (0x{status:X2})."
        }, true);
    }

    private async void OnClockModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (ClockModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!byte.TryParse(tag, out var mode) || mode == Vm.AdatInputClockMode) return;
        ClearStatus();

        var status = await Task.Run(() => Vm.SetAdatInputClockMode(mode));
        if (status != PinConfigResult.Success)
        {
            _suppress = true;
            SelectByStringTag(ClockModeCombo, Vm.AdatInputClockMode);
            _suppress = false;
            ShowStatus($"Failed to set the ADAT clock source (0x{status:X2}).", true);
            return;
        }
        ShowStatus($"ADAT clock source set to {(mode == 1 ? "Slave" : "Master")}", false);
        RefreshFreeRunWarning();
    }

    /// <summary>The free-running warning's one-click fix. The output toggle is on
    /// this page too, so turning it on from here has to repaint it — the queued
    /// PropertyChanged(AdatEnabled) does that, and Refresh re-evaluates the
    /// warning that prompted the click.</summary>
    private async void OnEnableAdatOutputClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        ClearStatus();
        var status = await Task.Run(() => Vm.SetAdatEnable(true));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            Refresh();
            ShowStatus("ADAT output enabled.", false);
            return;
        }
        if (status == PinConfigResult.PinInUse)
        {
            await PromptForOutPinAsync();
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin => "Pick a valid ADAT transmit pin in the Output section first.",
            _ => $"Failed to enable the ADAT output (0x{status:X2})."
        }, true);
    }

    private async void OnInPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (PinPicker.SelectedPin(InPinCombo) is not byte newPin || newPin == Vm.AdatInputPin) return;
        ClearStatus();
        var status = await Task.Run(() => Vm.SetAdatInputPin(newPin));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            string label = newPin == MainViewModel.AdatInputPinUnset ? "cleared" : $"set to GPIO {newPin}";
            ShowStatus($"ADAT receive pin {label}", false);
            return;
        }
        PinPicker.Select(InPinCombo, Vm.AdatInputPin);
        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm, PinFunction.AdatRx),
                $"GPIO {newPin} is already in use", newPin);
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.InvalidPin => $"GPIO {newPin} can't receive the ADAT input.",
            _ => $"Failed to set the ADAT receive pin (0x{status:X2})."
        }, true);
    }

    /// <summary>Select the combo item whose string Tag ("0"/"1") equals the byte
    /// <paramref name="value"/>. The clock-mode items are declared in XAML, so
    /// their tags arrive as strings rather than the bytes the pin combos use.</summary>
    private static void SelectByStringTag(ComboBox combo, byte value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
            if (combo.Items[i] is ComboBoxItem item && item.Tag is string s
                && byte.TryParse(s, out var v) && v == value)
            {
                combo.SelectedIndex = i;
                return;
            }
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

    // ── ISettingsPage ──────────────────────────────────────────────────────
    public string Id => "hardware.adat";
    public string Title => "ADAT";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => "\uE95F"; // a cable plug
    public int Order => 20;
    public bool IsAvailable(MainViewModel vm) => vm.AdatSupported || vm.AdatInputSupported;
    public bool HoldsWiring => true;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new HardwareAdatPage();
        p.Attach(vm);
        return p;
    }
}
