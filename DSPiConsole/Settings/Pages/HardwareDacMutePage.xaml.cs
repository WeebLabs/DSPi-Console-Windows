using System;
using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › External Mute Control. All fields ride one command, so every edit
/// sends the whole config, and the page then shows what the device took.
/// </summary>
public sealed partial class HardwareDacMutePage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private bool _watchingPins;
    private bool _testing;

    public HardwareDacMutePage()
    {
        InitializeComponent();

        // Subscriptions in Loaded/Unloaded so they survive sidebar
        // navigation cycles (see HardwareOutputAssignmentPage for why).
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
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
            // we were unloaded.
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

    private void OnExternalPinChange() => DispatcherQueue.TryEnqueue(() => RebuildPinCombo(Vm?.DacHwMute.Pin ?? DacHwMuteConfig.PinNone));

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // VM signals a fresh device read (e.g. after a preset load or
        // reconnect) via these properties. Pull the UI back into sync.
        if (e.PropertyName == nameof(MainViewModel.DacHwMute)
            || e.PropertyName == nameof(MainViewModel.DacHwMuteSupported))
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
    }

    /// <summary>What the device had when the message about a refused pin was put up.</summary>
    private DacHwMuteConfig? _refusedAt;

    protected override void Refresh()
    {
        if (Vm == null) return;

        var cfg = Vm.DacHwMute;
        // Undo, or a change made elsewhere, answers what was refused.
        if (_refusedAt != null && !cfg.Equals(_refusedAt)) TestFeedback.Visibility = Visibility.Collapsed;
        _suppress = true;
        try
        {
            EnableToggle.IsOn = cfg.Enabled;
            // Index 0 = Active Low, 1 = Active High.
            PolarityCombo.SelectedIndex = cfg.ActiveLow ? 0 : 1;
            SelectMsInCombo(HoldCombo, cfg.HoldMs);
            SelectMsInCombo(ReleaseCombo, cfg.ReleaseMs);
        }
        finally { _suppress = false; }

        // Rebuild the GPIO combo with cfg.Pin as the preserved
        // selection — guarantees the device's current pin is visible
        // even if some other feature owns it on this map.
        if (!PinCombo.IsDropDownOpen) RebuildPinCombo(cfg.Pin);
        bool hasPin = cfg.Pin != DacHwMuteConfig.PinNone;
        EnableToggle.IsEnabled = cfg.Enabled || hasPin;
        ToolTipService.SetToolTip(EnableCard, EnableToggle.IsEnabled ? null : "Choose the mute pin first.");
        HoldCard.Visibility = ReleaseCard.Visibility = TestCard.Visibility = cfg.Enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!_testing) TestButton.IsEnabled = cfg.Enabled && hasPin;

        // Where the mute pin is set, for a click on it in the Overview's map. The
        // picker, as everywhere: the flash rings the control you came to change,
        // which every page hands it so that arriving looks the same wherever you
        // arrive. Registered on the same condition the map claims the pin -
        // configured, enabled or not, since a disabled mute still holds its
        // GPIO. Gating this on Enabled too left the map offering a click that
        // arrived here with nothing registered to ring.
        ClearPinTargets();
        if (hasPin) RegisterPinTarget(cfg.Pin, PinCombo);
    }

    private byte SelectedPin() =>
        PinCombo.SelectedItem is ComboBoxItem item && item.Tag is byte b
            ? b : DacHwMuteConfig.PinNone;

    /// <summary>The name an entry added for a value outside the list carries.</summary>
    private const string OffListName = "OffList";

    /// <summary>Find the combo entry whose string Tag matches <paramref name="ms"/>
    /// and select it. A value outside the list (set by an older Console, or
    /// the 25 ms the list used to offer) gets an entry of its own at the end,
    /// as on the Mac, rather than a blank combo or a silently snapped value.
    /// That entry goes again once the value is back on the list.</summary>
    private static void SelectMsInCombo(ComboBox combo, ushort ms)
    {
        int match = -1;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item
                && ushort.TryParse(item.Tag?.ToString(), out var v)
                && v == ms)
            {
                match = i;
                break;
            }
        }
        var offList = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Name == OffListName);
        if (match < 0)
        {
            if (offList == null)
            {
                offList = new ComboBoxItem { Name = OffListName };
                combo.Items.Add(offList);
            }
            offList.Content = $"{ms} ms";
            offList.Tag = ms.ToString();
            combo.SelectedItem = offList;
            return;
        }
        combo.SelectedIndex = match;
        if (offList != null && !ReferenceEquals(combo.Items[match], offList)) combo.Items.Remove(offList);
    }

    /// <summary>Read a ms value from a Hold / Release combo. XAML Tags
    /// are strings; parse defensively and fall back to the current
    /// device value if nothing is selected (legacy out-of-range value).</summary>
    private ushort SelectedMs(ComboBox combo, ushort fallback)
    {
        if (combo.SelectedItem is ComboBoxItem item
            && ushort.TryParse(item.Tag?.ToString(), out var v))
            return v;
        return fallback;
    }

    /// <summary>The pin picker, from the board's DAC_MUTE_PIN_AVAIL, after a
    /// "No pin" row. Claim mode while mute is
    /// enabled, so held pins are listed disabled with their owner; store mode
    /// while it is off, where a held pin can be kept, marked "held by".</summary>
    private void RebuildPinCombo(byte preserve)
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            var rows = Vm.PinChoices(PinAvailKey.DacMute, preserve, willUse: EnableToggle.IsOn);
            PinPicker.Bind(PinCombo, rows, preserve, Vm.PinEditUnavailableReason(PinFunction.DacMute), "No pin");
        }
        finally { _suppress = false; }
    }

    // ── Edits ─────────────────────────────────────────────────────────

    private void OnEnableToggled(object sender, RoutedEventArgs e) => SendConfig();

    private void OnConfigChanged(object sender, SelectionChangedEventArgs e)
    {
        // The picker refilling itself (a deferred rebuild) is not a choice.
        if (ReferenceEquals(sender, PinCombo) && PinPicker.SelectedPin(PinCombo) == null) return;
        SendConfig();
    }

    private async void SendConfig()
    {
        if (_suppress || Vm == null) return;
        var old = Vm.DacHwMute;
        var wanted = old.With(
            enabled: EnableToggle.IsOn,
            activeLow: PolarityCombo.SelectedIndex != 1,
            pin: SelectedPin(),
            holdMs: SelectedMs(HoldCombo, old.HoldMs),
            releaseMs: SelectedMs(ReleaseCombo, old.ReleaseMs));
        // An enabled mute needs a pin, so taking the pin away switches it off.
        if (wanted.Pin == DacHwMuteConfig.PinNone) wanted = wanted.With(enabled: false);
        if (wanted.Equals(old)) return;
        TestFeedback.Visibility = Visibility.Collapsed;
        _refusedAt = null;
        var now = await Vm.ApplyDacHwMuteAsync(wanted);
        // A refused config leaves the old one in place.
        if (now != null && wanted.Enabled && (!now.Enabled || now.Pin != wanted.Pin)) ShowRefusedPin(wanted.Pin, now.Enabled);
        HardwarePins.RaisePinAssignmentsChanged();
        Refresh();
    }

    // ── Test pulse ──────────────────────────

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        _testing = true;
        TestButton.IsEnabled = false;
        _refusedAt = null;
        TestFeedback.Text = "Pulsing mute for ~1 second…";
        TestFeedback.Visibility = Visibility.Visible;
        try
        {
            var status = await Vm.TestDacHwMuteAsync();
            TestFeedback.Text = status switch
            {
                0 => "Test pulse fired. The DAC should mute audibly for ~1 s.",
                0xFF => "USB transfer failed — is the device still connected?",
                _ => $"Firmware rejected the test (status 0x{status:X2})."
            };
        }
        catch (Exception ex)
        {
            TestFeedback.Text = "Test failed: " + ex.Message;
        }
        finally
        {
            // 1.2 s window: firmware test pulse is ~1 s; this prevents
            // double-clicks landing while the firmware is still pulsing.
            await Task.Delay(1200);
            _testing = false;
            Refresh();
        }
    }

    /// <summary>Another function holds the pin.</summary>
    private void ShowRefusedPin(byte pin, bool stillOn)
    {
        _refusedAt = Vm?.DacHwMute;
        if (Vm == null) return;
        var owner = HardwarePins.BuildAssignmentMap(Vm, PinFunction.DacMute).TryGetValue(pin, out var o) ? o.Label : null;
        TestFeedback.Text = (stillOn ? "The mute kept its old pin: " : "The mute was not enabled: ")
            + (owner != null ? $"GPIO {pin} is held by {owner}." : $"GPIO {pin} is in use or not valid here.");
        TestFeedback.Visibility = Visibility.Visible;
    }

    // ── ISettingsPage ──────────────────────────────────────────────────
    public string Id => "hardware.dac-mute";
    public string Title => "External Mute Control";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => "\uE74F"; // Mute
    public int Order => 50;
    // V10+ feature — hide the sidebar entry entirely on older firmware.
    public bool IsAvailable(MainViewModel vm) => vm.DacHwMuteSupported;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new HardwareDacMutePage();
        p.Attach(vm);
        return p;
    }
}
