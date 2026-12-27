using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Usb;
using System.Linq;
using System.Collections.Generic;
using DSPiConsole.Core.Models;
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

        // Each RX pin combo is tagged with its input index; its rows come from
        // the board's SPDIF_RX_PIN_AVAIL (RefreshConflicts, via PinPicker).
        for (int idx = 0; idx < _pinCombos.Length; idx++)
            _pinCombos[idx].Tag = idx;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm)
    {
        base.Attach(vm);
        var fetchVm = vm;
        _ = Task.Run(() =>
        {
            fetchVm.FetchSpdifInputConfig();
            fetchVm.FetchLgSoundSync();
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
            if (!_watchingPins) { _watchingPins = true; Vm.WatchPins(); }
            Refresh();
            var vm = Vm;
            if (vm.DecodeConfigSupported) _ = Task.Run(vm.FetchBitstreamStatus);
        }
    }

    private bool _watchingPins;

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
        if (e.PropertyName == nameof(MainViewModel.SpdifRxPin)
            || e.PropertyName == nameof(MainViewModel.SpdifInputCount)
            || e.PropertyName == nameof(MainViewModel.SpdifRxEnabled)
            || e.PropertyName == nameof(MainViewModel.MultiSpdifSupported)
            || e.PropertyName == nameof(MainViewModel.LgSoundSyncEnabled)
            || e.PropertyName == nameof(MainViewModel.LgSoundSyncSupported)
            || e.PropertyName == nameof(MainViewModel.IsOverWifi))
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
        else if (e.PropertyName is nameof(MainViewModel.DecodeConfig) or nameof(MainViewModel.BitstreamStatus)
                 or nameof(MainViewModel.ActiveInputSource))
        {
            DispatcherQueue.TryEnqueue(RefreshDecode);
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

    // ── AC-3 / DTS decoding ──────────────────────────────────────────

    private void RefreshDecode()
    {
        if (Vm == null) return;
        bool supported = Vm.DecodeConfigSupported;
        DecodeSection.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (!supported) return;

        bool capable = Vm.BitstreamDecodeCapable;
        var status = Vm.BitstreamStatus;
        var config = Vm.DecodeConfig;

        StreamBadge.Text = status.Badge;
        StreamDot.Fill = new SolidColorBrush(status.IsDecoding ? Color.FromArgb(255, 52, 199, 89)
            : status.Muted ? Color.FromArgb(255, 255, 149, 0) : Color.FromArgb(255, 142, 142, 147));
        StreamCard.Description = StreamDetail(status, config, capable);

        DecodeEnableCard.Visibility = DrcCard.Visibility = DialnormCard.Visibility =
            capable ? Visibility.Visible : Visibility.Collapsed;
        _suppress = true;
        try
        {
            DecodeToggle.IsOn = config.Enabled;
            SelectByTag(DrcCombo, config.DrcMode);
            SelectByTag(DialnormCombo, config.DialnormMode);
        }
        finally { _suppress = false; }
        DrcCard.IsEnabled = DialnormCard.IsEnabled = config.Enabled;

        DecodeFooter.Text = capable
            ? "Decoding adds a delay inherent to each format: 32 ms for AC-3 and 16 ms for DTS. Output latency below 4 ms runs as 4 ms while decoding."
            : "This device detects AC-3 and DTS on the S/PDIF input and mutes them so they never play as noise. Decoding needs an RP2350 device.";
    }

    /// <summary>What is decoding, or why it is silent.</summary>
    private string StreamDetail(SpdifBitstreamStatus status, DecodeConfig config, bool capable)
    {
        if (status.IsDecoding)
        {
            var text = $"Decoding {status.CodecName}";
            if (status.Layout is { } layout) text += $" {layout}";
            text += " into inputs 1-6.";
            if (config.DialnormMode == BitstreamDecode.DialnormApply && status.DialnormDb > 0)
                text += $" Dialogue normalisation: -{status.DialnormDb} dB.";
            return text;
        }
        if (status.MuteReason(config.Enabled, capable) is { } reason) return reason;
        if (Vm is { SpdifRxEnabled: false }) return "The S/PDIF input is switched off.";
        return "No encoded stream on the S/PDIF input.";
    }

    private static void SelectByTag(ComboBox combo, byte value) =>
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag is string t && byte.TryParse(t, out var b) && b == value);

    private async void OnDecodeToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        await Vm.SetDecodeConfigAsync(Vm.DecodeConfig with { Enabled = DecodeToggle.IsOn });
        RefreshDecode();
    }

    private async void OnDecodeOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } } combo || !byte.TryParse(tag, out var v)) return;
        var c = Vm.DecodeConfig;
        c = combo == DrcCombo ? c with { DrcMode = v } : c with { DialnormMode = v };
        await Vm.SetDecodeConfigAsync(c);
    }

    protected override void Refresh()
    {
        if (Vm == null) return;
        RefreshDecode();

        bool multi = Vm.MultiSpdifSupported;
        int count = multi ? Vm.SpdifEnabledCount : 1;
        int available = multi ? Vm.SpdifInputCount : 1;

        InstancesCard.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        // The fourth instance only exists on firmware that reports four inputs.
        Instances4Item.Visibility = available >= 4 ? Visibility.Visible : Visibility.Collapsed;
        _suppress = true;
        try
        {
            InstancesCombo.SelectedIndex = System.Math.Clamp(count - 1, 0, available - 1);
            BlockToggle.IsOn = Vm.SpdifRxEnabled;
        }
        finally { _suppress = false; }

        RxPinCard0.Header = multi ? "Pin for S/PDIF input 1" : "Pin for the S/PDIF input";
        for (int i = 1; i < _pinCards.Length; i++)
            _pinCards[i].Visibility = (multi && count > i && available > i)
                ? Visibility.Visible : Visibility.Collapsed;

        RefreshConflicts();
        RefreshLgSoundSync();
    }

    /// <summary>The RX pin pickers, from the board's SPDIF_RX_PIN_AVAIL: claim
    /// mode for an input that is on (held pins disabled, owner named), store mode
    /// for one that is off (a held pin can be stored, marked "held by").</summary>
    private void RefreshConflicts()
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            for (int idx = 0; idx < _pinCombos.Length; idx++)
            {
                byte currentPin = Vm.SpdifRxPinAt(idx);
                PinPicker.Bind(_pinCombos[idx], Vm.PinChoices(PinAvailKey.SpdifRx(idx), currentPin),
                    currentPin, Vm.PinEditUnavailableReason(PinFunction.SpdifRx));
            }
        }
        finally { _suppress = false; }
    }

    /// <summary>Set the block count in one SET. A raise while the block is on
    /// claims every new input's pin as one unit; a cut below the input that is
    /// playing is refused. While the block is off it is a plain store.</summary>
    private async void OnInstancesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (InstancesCombo.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string s || !int.TryParse(s, out int target)) return;
        int from = Vm.SpdifEnabledCount;
        if (target == from) return;
        bool blockOn = Vm.SpdifRxEnabled;

        ClearStatus();
        var vm = Vm;
        var (status, conflict) = await Task.Run(() =>
        {
            var st = vm.SetSpdifInputCount(target);
            return (st, st == PinConfigResult.PinInUse && blockOn && target > from ? ClaimConflicts(vm, from, target) : null);
        });
        var (text, isError) = InputBlockMessage(status, $"S/PDIF inputs set to {target}",
            $"S/PDIF {(target > from ? $"inputs {from + 1}-{target}" : "input count")}",
            $"S/PDIF {target + 1} or above", conflict);
        ShowStatus(text, isError);
        HardwarePins.RaisePinAssignmentsChanged();
        _ = Task.Run(vm.FetchSpdifInputConfig);
        DispatcherQueue.TryEnqueue(Refresh);
    }

    /// <summary>Switch the S/PDIF input block. On claims inputs 1..count as one unit.</summary>
    private async void OnBlockToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        bool on = BlockToggle.IsOn;
        if (on == Vm.SpdifRxEnabled) return;
        int count = Vm.SpdifEnabledCount;

        ClearStatus();
        var vm = Vm;
        var (status, conflict) = await Task.Run(() =>
        {
            var st = vm.SetSpdifRxEnable(on);
            return (st, st == PinConfigResult.PinInUse && on ? ClaimConflicts(vm, 0, count) : null);
        });
        var (text, isError) = InputBlockMessage(status, $"S/PDIF input {(on ? "enabled" : "disabled")}",
            "the S/PDIF input", "S/PDIF", conflict);
        ShowStatus(text, isError);
        HardwarePins.RaisePinAssignmentsChanged();
        _ = Task.Run(vm.FetchSpdifInputConfig);
        DispatcherQueue.TryEnqueue(Refresh);
    }

    /// <summary>Who holds the pins of inputs from..to-1, or two of them sharing
    /// a pin (the device checks them as one unit). One GET; off the UI thread.</summary>
    private static string? ClaimConflicts(MainViewModel vm, int from, int to)
    {
        var pins = Enumerable.Range(from, System.Math.Max(0, to - from)).Select(i => (int)vm.SpdifRxPinAt(i)).ToList();
        var parts = new List<string>();
        for (int n = 0; n < pins.Count; n++)
            for (int m = 0; m < n; m++)
                if (pins[m] == pins[n]) { parts.Add($"GPIO {pins[n]} is set on both S/PDIF {from + m + 1} and {from + n + 1}"); break; }
        if (vm.DescribePinConflict(pins, PinFunction.SpdifRx, -1) is { } who) parts.Insert(0, who);
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private async void OnSpdifRxPinChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        if (sender is not ComboBox combo) return;
        int index = combo.Tag is int t ? t : 0;
        if (PinPicker.SelectedPin(combo) is not byte newPin || newPin == Vm.SpdifRxPinAt(index)) return;

        ClearStatus();
        var status = await Task.Run(() => Vm.SetSpdifRxPin(newPin, index));
        if (status == PinConfigResult.Success)
        {
            HardwarePins.RaisePinAssignmentsChanged();
            ShowStatus($"{InputLabel(index)} pin set to GPIO {newPin}", false);
            return;
        }

        PinPicker.Select(combo, Vm.SpdifRxPinAt(index));

        if (status == PinConfigResult.PinInUse)
        {
            ShowPinConflict(StatusText, StatusPinButton,
                HardwarePins.BuildAssignmentMap(Vm, PinFunction.SpdifRx, index),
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
    public string IconGlyph => "\uE8B5"; // an arrow coming in
    public int Order => 40;
    public bool IsAvailable(MainViewModel vm) => vm.InputSourceSupported;
    public bool HoldsWiring => true;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new HardwareSpdifInputPage();
        p.Attach(vm);
        return p;
    }
}
