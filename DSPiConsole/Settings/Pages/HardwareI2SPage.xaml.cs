using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Core.Models;
using System.Collections.Generic;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › I2S — the whole interface: the clock mode and lock state,
/// the BCK pin and the slave-role clock pair, and (on V12+ firmware) the
/// input's channel count and per-pair data pins. Input and output are one
/// page because they share the bit and word clocks. The rate the DSPi
/// generates as master, and MCK, are common to every interface and live
/// on Hardware › Master Clock.
///
/// <para>
/// Subscribes to <see cref="HardwarePins.PinAssignmentsChanged"/> for
/// cross-page conflict refreshes and to <see cref="MainViewModel"/>
/// PropertyChanged for the slot- and slave-driven pin locking.
/// </para>
/// </summary>
public sealed partial class HardwareI2SPage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private bool _watchingPins;
    private readonly ComboBox[] _rxCombos;

    public HardwareI2SPage()
    {
        InitializeComponent();

        // Every pin picker is filled from the board's answer (RefreshConflicts):
        // I2S_BCK_PIN_AVAIL for the master and slave clock pairs, and
        // I2S_RX_PIN_AVAIL per data pair. Each data combo is tagged with its
        // pair index so the shared handler knows which it is.
        _rxCombos = new[] { RxPinCombo0, RxPinCombo1, RxPinCombo2, RxPinCombo3 };
        for (int pair = 0; pair < _rxCombos.Length; pair++)
            _rxCombos[pair].Tag = pair;

        // Subscriptions go in Loaded/Unloaded so they survive sidebar
        // navigation cycles — see HardwareOutputAssignmentPage for the
        // rationale.
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm)
    {
        base.Attach(vm);

        // Kick off background fetches to populate the page with the
        // device's current values. The PropertyChanged handler is what
        // pushes them into the UI once they arrive. The input read is
        // skipped where the firmware lacks it — it stalls rather than
        // failing, and the baselined support flag already knows.
        var fetchVm = vm;
        _ = Task.Run(() =>
            {
                fetchVm.FetchI2SBckPin();
                fetchVm.FetchI2sClockConfig();
                if (fetchVm.InputI2sSupported) fetchVm.FetchI2sInputConfig();
            })
            // The fetches raise PropertyChanged for what they read, but a device
            // that answers nothing raises nothing — repaint once regardless so
            // the page can't be left showing pre-Attach defaults.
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
            // Re-sync from VM state in case events were missed while
            // we were unloaded (e.g., a preset switch happened while
            // the user was viewing a different Settings page).
            Refresh();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        if (Vm != null)
        {
            Vm.PropertyChanged -= OnVmPropertyChanged;
            if (_watchingPins) { _watchingPins = false; Vm.UnwatchPins(); }
        }
    }

    private void OnExternalPinChange() =>
        DispatcherQueue.TryEnqueue(RefreshConflicts);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // What the last message says is what Undo takes back.
        if (e.PropertyName == nameof(MainViewModel.IsUndoingSettings) && Vm?.IsUndoingSettings == true)
            DispatcherQueue.TryEnqueue(ClearStatus);
        // Refresh on any I2S-relevant VM property change:
        //   • AnySlotIsI2S — the BCK pin can't be re-routed while a
        //     slot is driving it.
        //   • I2SBckPin / I2sRxPin — direct combo state, fired from the
        //     setters AND from the bulk-params load path so preset
        //     reloads / reconnects also repaint.
        //   • I2sSlaveActive — greys out the BCK picker.
        //   • Platform — decides how many stereo pairs exist (RP2350 has
        //     four, RP2040 one), so a board swap changes whether the
        //     Channels card is shown at all.
        if (e.PropertyName == nameof(MainViewModel.Platform)
            || e.PropertyName == nameof(MainViewModel.AnySlotIsI2S)
            || e.PropertyName == nameof(MainViewModel.I2SBckPin)
            || e.PropertyName == nameof(MainViewModel.I2sClockMode)
            || e.PropertyName == nameof(MainViewModel.I2sClockModeSupported)
            || e.PropertyName == nameof(MainViewModel.I2sClockPinModeSupported)
            || e.PropertyName == nameof(MainViewModel.I2sClockPinMode)
            || e.PropertyName == nameof(MainViewModel.I2sBckPinSlave)
            || e.PropertyName == nameof(MainViewModel.I2sInputEnabled)
            || e.PropertyName == nameof(MainViewModel.I2sSlaveActive)
            || e.PropertyName == nameof(MainViewModel.I2sRxPin)
            || e.PropertyName == nameof(MainViewModel.I2sInputChannels)
            || e.PropertyName == nameof(MainViewModel.InputI2sSupported)
            || e.PropertyName == nameof(MainViewModel.IsOverWifi))
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
        else if (e.PropertyName == nameof(MainViewModel.I2sSlaveStatus))
        {
            DispatcherQueue.TryEnqueue(RefreshLockPill);
        }
    }

    /// <summary>Where a pin the Overview linked here is set. Worked out from live
    /// state rather than registered as the cards are built: LRCK has no control of
    /// its own (it rides BCK + 1), and which of the input pickers is live follows
    /// the active pair count.</summary>
    public override bool HighlightPin(byte pin)
    {
        if (Vm == null) return false;
        if (pin == Vm.I2SBckPin || pin == Vm.I2SBckPin + 1) { PinFlash.Play(BckPinCombo); return true; }
        if (Vm.I2sClockSplit && (pin == Vm.I2sBckPinSlave || pin == Vm.I2sBckPinSlave + 1))
        {
            PinFlash.Play(SlaveBckCombo);
            return true;
        }
        for (int pair = 0; pair < Vm.I2sActivePairs && pair < _rxCombos.Length; pair++)
        {
            if (Vm.I2sRxPinAt(pair) != pin) continue;
            PinFlash.Play(_rxCombos[pair]);
            return true;
        }
        return false;
    }

    protected override void Refresh()
    {
        if (Vm == null) return;

        // In slave mode an external master drives BCK, so re-routing it here
        // would do nothing.
        bool slave = Vm.I2sSlaveActive;

        _suppress = true;
        try
        {
            ClockModeCard.Visibility = Vis(Vm.I2sClockModeSupported);
            if (Vm.I2sClockModeSupported)
                SelectByStringTag(ClockModeCombo, Vm.I2sClockMode);

            // Over Wi-Fi the clock writes are wired-only: disabled up front,
            // with one caption heading the section.
            ClockWiredOnlyCaption.Text = Wireless.WiredOnlySectionCaption;
            ClockWiredOnlyCaption.Visibility = Vis(!Vm.CanWrite(VC.CLOCK.I2S_BCK_PIN));
            ClockModeCombo.IsEnabled = Vm.CanWrite(VC.CLOCK.I2S_CLOCK_MODE);
            ToolTipService.SetToolTip(ClockModeCombo, Vm.WiredOnlyReason(VC.CLOCK.I2S_CLOCK_MODE));
            ClockPinsCombo.IsEnabled = Vm.CanWrite(VC.CLOCK.I2S_CLOCK_PIN_MODE);
            ToolTipService.SetToolTip(ClockPinsCombo, Vm.WiredOnlyReason(VC.CLOCK.I2S_CLOCK_PIN_MODE));

            BckPinCard.Description = $"LRCK auto-assigned to GPIO {Vm.I2SBckPin + 1} (BCK + 1).";

            RefreshClockCards();
            RefreshInputCards();
        }
        finally { _suppress = false; }

        RefreshConflicts();
        RefreshLockPill();
    }

    /// <summary>Show/populate the clock-pin and slave-BCK cards when the firmware
    /// supports them. Runs under the <c>_suppress</c> guard (called from
    /// Refresh).</summary>
    private void RefreshClockCards()
    {
        if (Vm == null) return;

        // Clock-pin unified/split + slave BCK pin. The slave pair only exists in
        // Split mode, so hide the card entirely in Unified (it can't be changed).
        bool pinModeShown = Vm.I2sClockPinModeSupported;
        ClockPinsCard.Visibility = Vis(pinModeShown);
        SlaveBckCard.Visibility = Vis(pinModeShown && Vm.I2sClockSplit);
        if (pinModeShown)
        {
            SelectByStringTag(ClockPinsCombo, Vm.I2sClockPinMode);
            if (Vm.I2sClockSplit)
                SlaveBckCard.Description = $"LRCLK = GPIO {Vm.I2sBckPinSlave + 1} (BCK + 1).";
        }
    }

    /// <summary>Show the input half and size it to the active pair count. The
    /// section headings and the rule above them only earn their place when there
    /// is in fact a second section. Runs under the <c>_suppress</c> guard (called
    /// from Refresh).</summary>
    private void RefreshInputCards()
    {
        if (Vm == null) return;

        bool input = Vm.InputI2sSupported;
        ClockHeading.Visibility = Vis(input);
        InputDivider.Visibility = Vis(input);
        InputHeading.Visibility = Vis(input);
        InputBlockCard.Visibility = Vis(input);
        InputBlockToggle.IsOn = input && Vm.I2sInputEnabled;

        // Channel selector only on parts with more than one stereo pair (RP2350).
        bool multi = input && Vm.I2sMaxInputChannels > 2;
        ChannelsCard.Visibility = Vis(multi);
        if (multi) SelectChannelCount(Vm.I2sInputChannels);

        // One data-pin card per active stereo pair, then the parked pins of
        // the rest under Unused pairs.
        int pairs = input ? Vm.I2sActivePairs : 0;
        int maxPairs = input ? Math.Min(Vm.I2sMaxPairs, _rxCombos.Length) : 0;
        RxPinCard0.Visibility = Vis(pairs >= 1);
        PlaceRxCards(pairs);
        var cards = new[] { RxPinCard1, RxPinCard2, RxPinCard3 };
        for (int i = 0; i < cards.Length; i++) cards[i].Visibility = Vis(i + 1 < maxPairs);
        UnusedPairsExpander.Visibility = Vis(maxPairs > pairs && pairs >= 1);
    }

    private int _placedPairs = -1;

    /// <summary>Puts cards 1-3 under the active pairs or Unused pairs. Only when
    /// the pair count changed: moving a card re-parents its combo, which must
    /// not happen on every refresh while a popup may be closing.</summary>
    private void PlaceRxCards(int pairs)
    {
        if (pairs == _placedPairs) return;
        _placedPairs = pairs;
        ActivePairsPanel.Children.Clear();
        UnusedPairsPanel.Children.Clear();
        var cards = new[] { RxPinCard1, RxPinCard2, RxPinCard3 };
        for (int i = 0; i < cards.Length; i++)
            (i + 1 < pairs ? ActivePairsPanel : UnusedPairsPanel).Children.Add(cards[i]);
    }

    /// <summary>Show the slave-mode lock state beside the clock picker. Only
    /// meaningful while slaved — as master there is nothing to lock to. The state
    /// arrives on notification 0x09, so unlike ADAT's receiver it needs no polling
    /// timer.</summary>
    private void RefreshLockPill()
    {
        if (Vm == null) return;
        var st = Vm.I2sSlaveStatus;
        if (!Vm.I2sSlaveActive || st == null)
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

    private static Visibility Vis(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The clock-pair and data-pin pickers, from the board's answer.
    /// A clock pair takes BCK and BCK + 1 (LRCLK); the board's mask lists only
    /// starts whose LRCLK is usable too and names what holds either pin. The
    /// board refuses to move a clock pair that an I2S output is using (STATE),
    /// which locks the picker with the reason.</summary>
    private void RefreshConflicts()
    {
        if (Vm == null) return;
        string? clockUnavailable = Vm.PinEditUnavailableReason(PinFunction.I2sClock);
        string? rxUnavailable = Vm.PinEditUnavailableReason(PinFunction.I2sRx);

        _suppress = true;
        try
        {
            var bck = Vm.PinAvail(PinAvailKey.Bck(0));
            string? bckLocked = clockUnavailable
                ?? (Vm.I2sSlaveActive ? "An external master drives BCK in I2S slave mode" : null)
                ?? (Vm.AnySlotIsI2S || bck?.Status == PinAvailability.StatusState
                    ? "The I2S outputs run on these pins. Switch them to S/PDIF or take them out of use to move the pair." : null);
            PinPicker.Bind(BckPinCombo, Vm.PinChoices(PinAvailKey.Bck(0), Vm.I2SBckPin), Vm.I2SBckPin, bckLocked);

            if (Vm.I2sClockPinModeSupported)
            {
                var slaveKey = PinAvailKey.Bck(1);
                string? slaveLocked = clockUnavailable
                    ?? (Vm.PinAvail(slaveKey)?.Status == PinAvailability.StatusState
                        ? "The slave clock pair can't move while it is in use" : null);
                PinPicker.Bind(SlaveBckCombo, Vm.PinChoices(slaveKey, Vm.I2sBckPinSlave), Vm.I2sBckPinSlave, slaveLocked);
            }

            // Data pins: claim mode for a pair that is on, store mode for a
            // parked one (its pin is a stored choice, marked "held by").
            if (Vm.InputI2sSupported)
            {
                int pairs = Math.Min(Vm.I2sMaxPairs, _rxCombos.Length);
                for (int pair = 0; pair < pairs; pair++)
                {
                    byte currentRx = Vm.I2sRxPinAt(pair);
                    PinPicker.Bind(_rxCombos[pair], Vm.PinChoices(PinAvailKey.I2sRx(pair), currentRx), currentRx, rxUnavailable);
                }
            }
        }
        finally { _suppress = false; }
    }

    // ── Live-apply handlers ──────────────────────────────────────────
    // Per-preset parameters — each control change writes through
    // immediately. Status text + revert-on-error mirror the legacy
    // dialog's pattern.

    private async void OnBckPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (PinPicker.SelectedPin(BckPinCombo) is not byte newPin || newPin == Vm.I2SBckPin) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetI2SBckPin(newPin));
        if (status == PinConfigResult.Success)
        {
            BckPinCard.Description = $"LRCK auto-assigned to GPIO {newPin + 1} (BCK + 1).";
            // The PropertyChanged(I2SBckPin) queued from Vm.SetI2SBckPin
            // already triggers Refresh→RefreshConflicts on this page's
            // dispatcher, and RaisePinAssignmentsChanged notifies the
            // other Hardware pages. Items collection isn't touched
            // (only IsEnabled/Content), so the queued path is safe.
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"BCK pin set to GPIO {newPin}, LRCK = GPIO {newPin + 1}", false);
            return;
        }

        PinPicker.Select(BckPinCombo, Vm.I2SBckPin);

        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm, PinFunction.I2sClock, 0),
                $"GPIO {newPin} or {newPin + 1} is already in use",
                newPin, (byte)(newPin + 1));
        }
        else
        {
            ShowStatus(status switch
            {
                PinConfigResult.OutputActive => "Switch the I2S outputs to S/PDIF or take them out of use before changing clock pins",
                _ => $"Failed to set BCK pin (0x{status:X2})"
            }, true);
        }
    }

    // ── Clock-mode handler ──────────────────────────────────────────────────

    private async void OnClockModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (ClockModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!byte.TryParse(tag, out var mode) || mode == Vm.I2sClockMode) return;
        ClearStatus();

        // Switching mode while an I2S output is live can emit sustained loud noise
        // from the DAC if wiring hasn't been adjusted — confirm first.
        if (Vm.AnySlotIsI2S)
        {
            var dialog = new ContentDialog
            {
                Title = "Change where the I2S clock comes from?",
                Content = "One or more I2S outputs are active. Switching between Master and Slave "
                        + "modes may cause sustained loud noise from the connected DAC if the wiring "
                        + "has not been adjusted.",
                PrimaryButtonText = "Change Clock Mode",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                _suppress = true;
                SelectByStringTag(ClockModeCombo, Vm.I2sClockMode);
                _suppress = false;
                return;
            }
        }

        await Task.Run(() => Vm.SetI2sClockMode(mode));
        // Slave mode releases the BCK/LRCK GPIOs, which the pin pages show as owners.
        HardwarePins.RaisePinAssignmentsChanged();
        ShowStatus($"I2S clock mode set to {(mode == 1 ? "Slave" : "Master")}", false);
    }

    // ── Clock-pin handlers ──────────────────────────────────────────────────

    private async void OnClockPinsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (ClockPinsCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!byte.TryParse(tag, out var mode)) return;
        ClearStatus();

        var status = await Task.Run(() => Vm.SetI2sClockPinMode(mode));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"Clock pins set to {(mode == 1 ? "Split" : "Unified")}", false);
            return;
        }
        _suppress = true;
        SelectByStringTag(ClockPinsCombo, Vm.I2sClockPinMode);
        _suppress = false;
        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.I2sClock, 1),
                "Can't split the clock pins: the slave pair is in use", "Can't split the clock pins:",
                Vm.I2sBckPinSlave, (byte)(Vm.I2sBckPinSlave + 1));
            DispatcherQueue.TryEnqueue(Refresh);
            return;
        }
        ShowStatus(status switch
        {
            PinConfigResult.OutputActive => "Can't change clock pins while an I2S output is active.",
            _ => $"Failed to change clock pins (0x{status:X2})."
        }, true);
    }

    private async void OnSlaveBckChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (PinPicker.SelectedPin(SlaveBckCombo) is not byte newPin || newPin == Vm.I2sBckPinSlave) return;
        ClearStatus();

        var status = await Task.Run(() => Vm.SetI2sBckPinSlave(newPin));
        if (status == PinConfigResult.Success)
        {
            SlaveBckCard.Description = $"LRCLK = GPIO {newPin + 1} (BCK + 1).";
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"Slave BCK set to GPIO {newPin}, LRCLK = GPIO {newPin + 1}", false);
            return;
        }
        PinPicker.Select(SlaveBckCombo, Vm.I2sBckPinSlave);
        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.I2sClock, 1),
                $"GPIO {newPin} or {newPin + 1} is already in use",
                newPin, (byte)(newPin + 1));
            return;
        }
        ShowStatus(status switch
        {
            _ => $"Failed to set slave BCK pin (0x{status:X2})"
        }, true);
    }

    // ── Input handlers ──────────────────────────────────────────────────────

    /// <summary>Switch the I2S input block. On reserves the clock pair (when no
    /// I2S output already runs it) and the counted data pins as one unit.</summary>
    private async void OnInputBlockToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        bool on = InputBlockToggle.IsOn;
        if (on == Vm.I2sInputEnabled) return;
        var pins = (Vm.AnySlotIsI2S ? Array.Empty<int>() : Vm.ActiveI2sClockPins)
            .Concat(Enumerable.Range(0, Vm.I2sActivePairs).Select(p => (int)Vm.I2sRxPinAt(p))).ToList();

        ClearStatus();
        var vm = Vm;
        var (status, conflict) = await Task.Run(() =>
        {
            var st = vm.SetI2sInputEnable(on);
            return (st, st == PinConfigResult.PinInUse && on ? vm.DescribePinConflict(pins, PinFunction.I2sRx, -1) : null);
        });
        var (text, isError) = InputBlockMessage(status, $"I2S input {(on ? "enabled" : "disabled")}",
            "the I2S input", "I2S", conflict);
        ShowStatus(text, isError);
        HardwarePins.RaisePinAssignmentsChanged();
        _ = Task.Run(vm.FetchI2sInputConfig);
        DispatcherQueue.TryEnqueue(Refresh);
    }

    private async void OnChannelsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (ChannelsCombo.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string s || !int.TryParse(s, out int count)) return;
        if (count == Vm.I2sInputChannels) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetI2sInputChannels(count));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"{count} channels ({count / 2} pair{(count / 2 == 1 ? "" : "s")})", false);
        }
        else if (status == PinConfigResult.PinInUse)
        {
            await PromptForPairPinAsync(count);
        }
        else
        {
            ShowStatus(status switch
            {
                PinConfigResult.InvalidOutput => "Multichannel I2S isn't supported on this device",
                _ => $"Failed to set channel count (0x{status:X2})"
            }, true);
        }
        DispatcherQueue.TryEnqueue(Refresh);
    }

    /// <summary>The board refused to raise the channel count: a data pin of a
    /// pair the raise brings up is held. Name the holders; each pair's picker
    /// lists the free pins to move to.</summary>
    private Task PromptForPairPinAsync(int count)
    {
        if (Vm == null) return Task.CompletedTask;
        int oldPairs = Vm.I2sActivePairs;
        var pins = new List<byte>();
        for (int pair = oldPairs; pair < count / 2; pair++)
        {
            byte pin = Vm.I2sRxPinAt(pair);
            // Two pairs the raise brings up on one parked GPIO clash with each
            // other too (firmware check_i2s_rx_pin with the new count).
            for (int other = 0; other < pair; other++)
                if (Vm.I2sRxPinAt(other) == pin)
                {
                    ShowStatus($"GPIO {pin} is set on both {PairLabel(other)} and {PairLabel(pair)}", true);
                    return Task.CompletedTask;
                }
            pins.Add(pin);
        }
        ShowPinConflict(StatusText, StatusPinButton, HardwarePins.BuildAssignmentMap(Vm),
            "Can't raise the channel count: a data pin is in use", "Can't raise the channel count:", pins.ToArray());
        return Task.CompletedTask;
    }

    private async void OnI2sRxPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo) return;
        int pair = combo.Tag is int t ? t : 0;
        if (PinPicker.SelectedPin(combo) is not byte newPin || newPin == Vm.I2sRxPinAt(pair)) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetI2sRxPin(newPin, pair));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"{PairLabel(pair)} pin set to GPIO {newPin}", false);
            return;
        }

        PinPicker.Select(combo, Vm.I2sRxPinAt(pair));

        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.I2sRx, pair),
                $"GPIO {newPin} is already in use", newPin);
        }
        else
        {
            ShowStatus(status switch
            {
                PinConfigResult.InvalidPin => $"GPIO {newPin} is not a valid pin",
                _ => $"Failed to set I2S RX pin (0x{status:X2})"
            }, true);
        }
    }

    /// <summary>Numbered wherever the part has more than one pair, rather than
    /// wherever more than one is currently on: a label that only gains its number
    /// once a second pair is up is unnumbered during the very operation that adds
    /// one, which is when telling them apart matters most.</summary>
    private string PairLabel(int pair) =>
        Vm != null && Vm.I2sMaxPairs > 1 ? $"I2S data for channels {2 * pair + 1}-{2 * pair + 2}" : "I2S RX data";

    private void SelectChannelCount(int count)
    {
        for (int i = 0; i < ChannelsCombo.Items.Count; i++)
        {
            if (ChannelsCombo.Items[i] is ComboBoxItem item
                && int.TryParse(item.Tag?.ToString(), out var c) && c == count)
            {
                ChannelsCombo.SelectedIndex = i;
                return;
            }
        }
    }

    /// <summary>Select the combo item whose string Tag ("0"/"1") equals the byte
    /// <paramref name="value"/>.</summary>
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

    // ── ISettingsPage ──────────────────────────────────────────────────
    public string Id => "hardware.i2s";
    public string Title => "I2S";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => "\uE950"; // a chip
    public int Order => 30;
    // The clock pins exist on every build, so the page always has something to
    // show even where the input half is absent.
    public bool IsAvailable(MainViewModel vm) => true;
    public bool HoldsWiring => true;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new HardwareI2SPage();
        p.Attach(vm);
        return p;
    }
}
