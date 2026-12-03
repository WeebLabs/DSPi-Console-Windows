using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › S/PDIF. An "Instances" selector on firmware that exposes
/// multiple selectable inputs, one conflict-aware RX pin combo per active
/// input, and the LG Sound Sync toggle. How many inputs the firmware has is
/// device-reported (3 before wire V28, 4 from V28), so the fourth instance and
/// card stay hidden on older firmware. Only registered in the sidebar when the
/// connected firmware supports input-source switching (V7+).
/// </summary>
public sealed partial class HardwareSpdifInputPage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private readonly ComboBox[] _pinCombos;
    private readonly Microsoft.UI.Xaml.FrameworkElement[] _pinCards;

    public HardwareSpdifInputPage()
    {
        InitializeComponent();

        _pinCombos = new[] { RxPinCombo0, RxPinCombo1, RxPinCombo2, RxPinCombo3 };
        _pinCards = new Microsoft.UI.Xaml.FrameworkElement[]
            { RxPinCard0, RxPinCard1, RxPinCard2, RxPinCard3 };

        // Populate each RX pin combo once with every ValidPins entry and tag the
        // combo with its input index. RefreshConflicts only toggles IsEnabled /
        // Content and the selection — it MUST NOT clear/rebuild Items (that races
        // popup dismissal and throws "Element not found" in WinUI's ComboBox).
        for (int idx = 0; idx < _pinCombos.Length; idx++)
        {
            _pinCombos[idx].Tag = idx;
            foreach (var pin in HardwarePins.ValidPins)
                _pinCombos[idx].Items.Add(new ComboBoxItem { Content = $"GPIO {pin}", Tag = pin });
        }

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm, IPendingChangeTracker tracker)
    {
        base.Attach(vm, tracker);
        var fetchVm = vm;
        _ = Task.Run(() =>
        {
            fetchVm.FetchSpdifInputConfig();
            fetchVm.FetchLgSoundSync();
            fetchVm.FetchBitstreamStatus();
        }).ContinueWith(_ => DispatcherQueue.TryEnqueue(Refresh));
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        HardwarePins.PinAssignmentsChanged += OnExternalPinChange;
        if (Vm != null)
        {
            Vm.PropertyChanged -= OnVmPropertyChanged;
            Vm.PropertyChanged += OnVmPropertyChanged;
            Refresh();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        if (Vm != null) Vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private void OnExternalPinChange() =>
        DispatcherQueue.TryEnqueue(RefreshConflicts);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SpdifRxPin)
            || e.PropertyName == nameof(MainViewModel.SpdifRxEnabled)
            || e.PropertyName == nameof(MainViewModel.SpdifRxCount)
            || e.PropertyName == nameof(MainViewModel.SpdifInputCount)
            || e.PropertyName == nameof(MainViewModel.MultiSpdifSupported)
            || e.PropertyName == nameof(MainViewModel.LgSoundSyncEnabled)
            || e.PropertyName == nameof(MainViewModel.LgSoundSyncSupported)
            || e.PropertyName == nameof(MainViewModel.DecodeConfigSupported)
            || e.PropertyName == nameof(MainViewModel.DecodeConfig)
            || e.PropertyName == nameof(MainViewModel.BitstreamStatus)
            || e.PropertyName == nameof(MainViewModel.Platform))
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
    }

    /// <summary>Where a pin the Overview linked here is set — the picker for the
    /// input holding it. Only the enabled inputs claim a GPIO, which is the rule
    /// the map follows too, so an unclaimed pin never arrives here.</summary>
    public override bool HighlightPin(byte pin)
    {
        if (Vm == null) return false;
        var pickers = new[] { RxPinCombo0, RxPinCombo1, RxPinCombo2, RxPinCombo3 };
        for (int i = 0; i < pickers.Length && i < Vm.SpdifInputCount; i++)
        {
            if (Vm.SpdifRxPinAt(i) != pin) continue;
            PinFlash.Play(pickers[i]);
            return true;
        }
        return false;
    }

    protected override void Refresh()
    {
        if (Vm == null) return;

        bool multi = Vm.MultiSpdifSupported;
        int available = multi ? Vm.SpdifInputCount : 1;
        int count = multi ? System.Math.Clamp(Vm.SpdifRxCount, 1, available) : 1;

        InstancesCard.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        // The fourth instance only exists on firmware that reports four inputs.
        Instances4Item.Visibility = available >= 4 ? Visibility.Visible : Visibility.Collapsed;
        _suppress = true;
        try
        {
            SpdifEnableToggle.IsOn = Vm.SpdifRxEnabled;
            InstancesCombo.SelectedIndex = System.Math.Clamp(count - 1, 0, available - 1);
        }
        finally { _suppress = false; }

        RxPinCard0.Header = multi ? "S/PDIF 1 Input" : "S/PDIF Input";
        for (int i = 1; i < _pinCards.Length; i++)
            _pinCards[i].Visibility = (multi && count > i && available > i)
                ? Visibility.Visible : Visibility.Collapsed;

        RefreshConflicts();
        RefreshLgSoundSync();
        RefreshBitstreamDecode();
    }

    /// <summary>Refresh per-item enablement + selection on every RX pin combo so
    /// pins claimed by other features (including sibling S/PDIF inputs) appear
    /// disabled and labelled with their owner. Items are never rebuilt here.</summary>
    private void RefreshConflicts()
    {
        if (Vm == null) return;

        if (Vm.PinMapSnapshot.Support == PinMapSupport.Supported)
        {
            int enabledCount = Vm.MultiSpdifSupported ? Vm.SpdifEnabledCount : 1;
            for (int idx = 0; idx < _pinCombos.Length; idx++)
            {
                byte currentPin = Vm.SpdifRxPinAt(idx);
                var choices = Vm.BuildPinChoices(
                    PinAvailKey.SpdifRx(idx),
                    idx < enabledCount ? PinPickerMode.Claim : PinPickerMode.Store,
                    PinFunction.SpdifRx,
                    index: idx,
                    current: currentPin);
                HardwarePins.SyncPinCombo(_pinCombos[idx], choices, currentPin, ref _suppress);
            }
            return;
        }

        _suppress = true;
        try
        {
            for (int idx = 0; idx < _pinCombos.Length; idx++)
            {
                var combo = _pinCombos[idx];
                var owners = HardwarePins.BuildOwnerMap(Vm, excludeSpdifRxIndex: idx);
                byte currentPin = Vm.SpdifRxPinAt(idx);

                for (int i = 0; i < combo.Items.Count; i++)
                {
                    if (combo.Items[i] is not ComboBoxItem item) continue;
                    if (item.Tag is not byte pin) continue;

                    bool isCurrent = pin == currentPin;
                    string? ownerLabel = null;
                    if (!isCurrent && owners.TryGetValue(pin, out var owner))
                        ownerLabel = owner;

                    item.Content = ownerLabel != null ? $"GPIO {pin} ({ownerLabel})" : $"GPIO {pin}";
                    item.IsEnabled = ownerLabel == null;
                }
                SelectPinInCombo(combo, currentPin);
            }
        }
        finally { _suppress = false; }
    }

    private static void SelectPinInCombo(ComboBox combo, byte pin)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag is byte p && p == pin)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private async void OnSpdifEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        bool on = SpdifEnableToggle.IsOn;
        if (on == Vm.SpdifRxEnabled) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetSpdifRxEnable(on));
        HardwarePins.RaisePinAssignmentsChanged();
        if (status == PinConfigResult.Success)
        {
            ShowStatus($"S/PDIF input {(on ? "enabled" : "disabled")}", false);
        }
        else
        {
            _suppress = true;
            SpdifEnableToggle.IsOn = Vm.SpdifRxEnabled;
            _suppress = false;
            if (status == PinConfigResult.OutputActive)
                ShowStatus("Switch the input source away from S/PDIF first.", true);
            else if (status == PinConfigResult.PinInUse)
                ShowStatus("A pin conflict blocked enabling the S/PDIF input — assign different GPIOs.", true);
            else
                ShowStatus($"Failed to {(on ? "enable" : "disable")} S/PDIF input (0x{status:X2})", true);
        }
        DispatcherQueue.TryEnqueue(Refresh);
    }

    private async void OnInstancesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (InstancesCombo.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string s || !int.TryParse(s, out int target)) return;

        ClearStatus();
        // When the block is on, check whether any newly claimed input pin clashes.
        if (Vm.SpdifRxEnabled)
        {
            var claims = HardwarePins.BuildAssignmentMap(Vm);
            bool wouldClash = false;
            for (int i = 1; i < target && !wouldClash; i++)
                wouldClash = !Vm.SpdifInputEnabled(i) && claims.ContainsKey(Vm.SpdifRxPinAt(i));
            if (wouldClash)
            {
                await PromptForInputPinAsync(target);
                DispatcherQueue.TryEnqueue(Refresh);
                return;
            }
        }

        var status = await Task.Run(() => Vm.SetSpdifInputCount(target));
        HardwarePins.RaisePinAssignmentsChanged();
        if (status == PinConfigResult.Success)
            ShowStatus($"{target} S/PDIF input{(target == 1 ? "" : "s")} configured", false);
        else if (status == PinConfigResult.OutputActive)
            ShowStatus("Switch the input source away from that S/PDIF input first.", true);
        else if (status == PinConfigResult.PinInUse)
            ShowStatus("A pin conflict blocked enabling an input — assign different GPIOs.", true);
        else
            ShowStatus($"Failed to change instance count (0x{status:X2})", true);
        DispatcherQueue.TryEnqueue(Refresh);
    }

    /// <summary>Raising the count switches on the inputs above the current one,
    /// and one of their pins is taken. Work out which input it is, offer a free
    /// pin for that one, and raise the count once it has moved.</summary>
    private async Task PromptForInputPinAsync(int target)
    {
        if (Vm == null) return;
        var claims = HardwarePins.BuildAssignmentMap(Vm);

        // Every input the raise switches on, not merely the first that clashes.
        // The gaps are found by enable state, not by count: SetSpdifInputCount
        // applies input by input, so by now every input whose pin was free is
        // already on and the refused ones are whatever is still off below the
        // target. (SpdifInputCount is how many inputs the firmware HAS - it is
        // never below the target, so starting the walk there built no rows and
        // sent every conflict to the wordless fallback under it.)
        var blocked = new List<int>();
        var rows = new List<PinReassignment>();
        for (int i = 1; i < target; i++)
        {
            if (Vm.SpdifInputEnabled(i)) continue;
            if (!claims.TryGetValue(Vm.SpdifRxPinAt(i), out var owner)) continue;
            blocked.Add(i);
            rows.Add(new PinReassignment(InputLabel(i), Vm.SpdifRxPinAt(i), owner));
        }
        if (rows.Count == 0)
        {
            // Refused for something the map cannot account for.
            ShowStatus("A pin conflict blocked enabling an input — assign different GPIOs.", true);
            return;
        }

        int before = Vm.SpdifEnabledCount;
        await PinConflictPrompt.ShowAsync(XamlRoot, rows, claims, HardwarePins.ValidPins,
            async pins =>
            {
                for (int i = 0; i < blocked.Count; i++)
                    if (await Task.Run(() => Vm.SetSpdifRxPin(pins[i], blocked[i])) != PinConfigResult.Success)
                        return false;
                if (await Task.Run(() => Vm.SetSpdifInputCount(target)) != PinConfigResult.Success)
                {
                    // A refusal the moved pins did not cure: put the count back,
                    // so the prompt that stays open reasons about a state it can
                    // see rather than a half-applied raise.
                    await Task.Run(() => Vm.SetSpdifInputCount(before));
                    HardwarePins.RaisePinAssignmentsChanged();
                    return false;
                }
                HardwarePins.RaisePinAssignmentsChanged();
                ShowStatus($"{target} S/PDIF input{(target == 1 ? "" : "s")} active, "
                           + $"{blocked.Count} pin{(blocked.Count == 1 ? "" : "s")} reassigned", false);
                return true;
            });
        DispatcherQueue.TryEnqueue(Refresh);
    }

    private async void OnSpdifRxPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo) return;
        int index = combo.Tag is int t ? t : 0;
        if (combo.SelectedItem is not ComboBoxItem item || item.Tag is not byte newPin) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetSpdifRxPin(newPin, index));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"{InputLabel(index)} pin set to GPIO {newPin}", false);
            return;
        }

        _suppress = true;
        SelectPinInCombo(combo, Vm.SpdifRxPinAt(index));
        _suppress = false;

        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, excludeSpdifRxIndex: index),
                $"GPIO {newPin} is already in use", newPin);
            return;
        }
        ShowStatus($"Failed to set RX pin (0x{status:X2})", true);
    }

    private string InputLabel(int index) =>
        Vm != null && Vm.MultiSpdifSupported ? $"S/PDIF {index + 1}" : "S/PDIF RX";

    private void RefreshLgSoundSync()
    {
        if (Vm == null) return;
        LgSoundSyncCard.Visibility = Vm.LgSoundSyncSupported
            ? Visibility.Visible : Visibility.Collapsed;
        _suppress = true;
        try { LgSoundSyncToggle.IsOn = Vm.LgSoundSyncEnabled; }
        finally { _suppress = false; }
    }

    private void OnLgSoundSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        Vm.LgSoundSyncEnabled = LgSoundSyncToggle.IsOn;
    }

    private void RefreshBitstreamDecode()
    {
        if (Vm == null) return;
        bool supported = Vm.DecodeConfigSupported;
        DecodeSection.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (!supported) return;

        bool capable = Vm.BitstreamDecodeCapable;
        var config = Vm.DecodeConfig;
        var status = Vm.BitstreamStatus;

        DecodeStreamBadge.Text = status.Badge;
        DecodeStreamCard.Description = BitstreamStatusDetail(status, config, capable);

        var capVis = capable ? Visibility.Visible : Visibility.Collapsed;
        DecodeEnabledCard.Visibility = capVis;
        DecodeDrcCard.Visibility = capVis;
        DecodeDialnormCard.Visibility = capVis;

        DecodeDrcCard.IsEnabled = config.Enabled;
        DecodeDialnormCard.IsEnabled = config.Enabled;

        _suppress = true;
        try
        {
            DecodeEnabledToggle.IsOn = config.Enabled;
            DecodeDrcCombo.SelectedIndex = config.DrcMode switch
            {
                DecodeDrcMode.Off => 0,
                DecodeDrcMode.Half => 1,
                _ => 2, // Full
            };
            DecodeDialnormCombo.SelectedIndex = config.DialnormMode == DecodeDialnormMode.Ignore ? 0 : 1;
        }
        finally { _suppress = false; }

        DecodeFooterText.Text = capable
            ? "Decoding adds a delay inherent to each format: 32 ms for AC-3 and 16 ms for DTS. Output latency below 4 ms runs as 4 ms while decoding."
            : "This device detects AC-3 and DTS on the S/PDIF input and mutes them so they never play as noise. Decoding needs an RP2350 device.";
    }

    private static string BitstreamStatusDetail(SpdifBitstreamStatus status, DecodeConfig config, bool capable)
    {
        if (status.IsDecoding)
        {
            var text = $"Decoding {status.CodecName}";
            if (status.LayoutString is { } layout) text += $" {layout}";
            text += " into inputs 1-6.";
            if (config.DialnormMode == DecodeDialnormMode.Apply && status.Dialnorm > 0)
            {
                int db = status.Format == SpdifStreamFormat.Ac3 ? 31 - status.Dialnorm : status.Dialnorm;
                if (db > 0) text += $" Dialogue normalisation: -{db} dB.";
            }
            return text;
        }
        if (status.MuteReason(config.Enabled, capable) is { } reason)
            return reason;
        return "No encoded stream on the S/PDIF input.";
    }

    private void OnDecodeEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        Vm.SetDecodeConfig(Vm.DecodeConfig with { Enabled = DecodeEnabledToggle.IsOn });
    }

    private void OnDecodeDrcChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (DecodeDrcCombo.SelectedItem is ComboBoxItem { Tag: string tag } && byte.TryParse(tag, out byte mode))
            Vm.SetDecodeConfig(Vm.DecodeConfig with { DrcMode = mode });
    }

    private void OnDecodeDialnormChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (DecodeDialnormCombo.SelectedItem is ComboBoxItem { Tag: string tag } && byte.TryParse(tag, out byte mode))
            Vm.SetDecodeConfig(Vm.DecodeConfig with { DialnormMode = mode });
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
    public string Id => "hardware.spdif-input";
    public string Title => "S/PDIF";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => "";
    public int Order => 40;
    public bool IsAvailable(MainViewModel vm) => vm.InputSourceSupported;
    public UIElement BuildContent(MainViewModel vm, IPendingChangeTracker tracker)
    {
        var p = new HardwareSpdifInputPage();
        p.Attach(vm, tracker);
        return p;
    }
}
