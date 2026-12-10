using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › External Mute Control — flat SettingsCard list, no
/// Expander. All five persistent fields (enable, polarity, pin, hold,
/// release) ride a single firmware command, so every edit stages
/// under one tracker key with the full updated config; the InfoBar
/// shows a single pending entry regardless of how many fields the
/// user touched.
///
/// <para>
/// The Test Pulse button stays live — it's a one-shot device action
/// with no persistent state, so there's nothing to stage. Slider
/// edits coalesce via a short DispatcherTimer so a steady drag
/// produces one Stage call per pause rather than one per pixel.
/// </para>
/// </summary>
public sealed partial class HardwareDacMutePage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private bool _watchingPins;

    private const string ConfigKey = "hardware.dac-mute.config";

    // The config last staged from this page. While its entry is still pending,
    // the page shows it rather than the device's: navigating away and back
    // used to reset the controls to the device values, and the next edit then
    // restaged the whole config from them, silently dropping the pending one.
    private DacHwMuteConfig? _staged;

    public HardwareDacMutePage()
    {
        InitializeComponent();

        // Subscriptions in Loaded/Unloaded so they survive sidebar
        // navigation cycles (see HardwareOutputAssignmentPage for why).
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm, IPendingChangeTracker tracker)
    {
        base.Attach(vm, tracker);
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

    private void OnExternalPinChange() =>
        // The board's map moved (e.g. BCK moved on the I2S page). Keep
        // whatever pin is selected: the device value, or a pending choice.
        DispatcherQueue.TryEnqueue(() => RebuildPinCombo(SelectedPin()));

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

    protected override void Refresh()
    {
        if (Vm == null) return;

        bool pending = _staged != null && Tracker?.Pending.Any(p => p.Key == ConfigKey) == true;
        var cfg = pending ? _staged! : Vm.DacHwMute;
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
        RebuildPinCombo(cfg.Pin);
        UpdateTestButtonEnablement();

        // Where the mute pin is set, for a click on it in the Overview's map. The
        // picker, as everywhere: the flash rings the control you came to change,
        // which every page hands it so that arriving looks the same wherever you
        // arrive. Registered on the same condition the map claims the pin -
        // configured, enabled or not, since a disabled mute still holds its
        // GPIO. Gating this on Enabled too left the map offering a click that
        // arrived here with nothing registered to ring.
        // The device's pin, which is what the map shows, even while a change is pending.
        ClearPinTargets();
        byte mapPin = Vm.DacHwMute.Pin;
        if (mapPin != DacHwMuteConfig.PinNone) RegisterPinTarget(mapPin, PinCombo);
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
    /// "No pin (disabled)" row. Claim mode while the (staged) config has mute
    /// enabled, so held pins are listed disabled with their owner; store mode
    /// while it is off, where a held pin can be kept, marked "held by".</summary>
    private void RebuildPinCombo(byte preserve)
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            var rows = Vm.PinChoices(PinAvailKey.DacMute, preserve, willUse: EnableToggle.IsOn);
            PinPicker.Bind(PinCombo, rows, preserve, Vm.PinEditUnavailableReason(PinFunction.DacMute), "No pin (disabled)");
        }
        finally { _suppress = false; }
    }

    private void UpdateTestButtonEnablement()
    {
        // The firmware rejects test pulses when the feature is disabled
        // or no pin is configured. Disabling the button locally saves
        // a wasted USB round-trip and clarifies UX.
        TestButton.IsEnabled = EnableToggle.IsOn && SelectedPin() != DacHwMuteConfig.PinNone;
    }

    // ── Field handlers ────────────────────────────────────────────────

    private void OnConfigChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null || Tracker == null) return;
        if (ReferenceEquals(sender, EnableToggle))
        {
            // Enabling with no pin is nonsensical: take the first pin the board
            // says is free, so the switch never leaves an empty picker behind.
            byte pin = SelectedPin();
            if (EnableToggle.IsOn && pin == DacHwMuteConfig.PinNone
                && Vm.PinAvail(PinAvailKey.DacMute)?.FreePins() is { Count: > 0 } free)
                pin = free[0];
            // On and off change the picker's mode (held pins disabled or marked).
            RebuildPinCombo(pin);
            // A hold of 0 ms is refused once mute is on: the Mac's 5 ms default.
            if (EnableToggle.IsOn && SelectedMs(HoldCombo, Vm.DacHwMute.HoldMs) == 0)
            {
                _suppress = true;
                try { SelectMsInCombo(HoldCombo, 5); }
                finally { _suppress = false; }
            }
        }
        UpdateTestButtonEnablement();

        // Pin selection changing should also notify the cross-page
        // bus so other Hardware pages refresh their conflict labels
        // — but only AFTER the change actually applies. Phase 2's
        // tracker pattern: stage now; the Apply lambda raises the
        // event on success.
        StageConfigSnapshot();
    }

    private void OnConfigChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null || Tracker == null) return;
        // The picker refilling itself (a deferred rebuild) is not a choice.
        if (ReferenceEquals(sender, PinCombo) && PinPicker.SelectedPin(PinCombo) == null) return;
        UpdateTestButtonEnablement();
        StageConfigSnapshot();
    }

    /// <summary>
    /// Capture the current UI state into a <see cref="DacHwMuteConfig"/>
    /// and stage it. All five fields share one key so the InfoBar
    /// shows a single entry, with the old/new display strings
    /// derived from the most-changed field (or a generic label when
    /// multiple fields differ).
    /// </summary>
    private void StageConfigSnapshot()
    {
        if (Vm == null || Tracker == null) return;

        var current = Vm.DacHwMute;
        var pending = current.With(
            enabled: EnableToggle.IsOn,
            activeLow: PolarityCombo.SelectedIndex != 1,
            pin: SelectedPin(),
            holdMs: SelectedMs(HoldCombo, current.HoldMs),
            releaseMs: SelectedMs(ReleaseCombo, current.ReleaseMs));

        _staged = pending;
        var vm = Vm;
        Tracker.Stage(new PendingChange(
            Key: ConfigKey,
            PageId: Id,
            FieldLabel: "External mute config",
            OldDisplay: DescribeConfig(current),
            NewDisplay: DescribeConfig(pending),
            Apply: async () =>
            {
                var result = await vm.ApplyDacHwMuteAsync(pending);
                if (result == null) return (byte)0xFF;
                // A deferred apply: an enabled mute whose pin was held stays
                // off. Say who holds it.
                if (pending.Enabled && !result.Enabled && pending.Pin != DacHwMuteConfig.PinNone)
                    DispatcherQueue.TryEnqueue(() => ShowRefusedStart(pending.Pin));
                // Pin change → tell other Hardware pages to refresh
                // their conflict labels.
                if (result.Pin != current.Pin)
                    HardwarePins.RaisePinAssignmentsChanged();
                return (byte)0;
            }));
    }

    private static string DescribeConfig(DacHwMuteConfig c)
    {
        // Always include every field. The tracker dedupes staged changes
        // by OldDisplay == NewDisplay; collapsing the disabled state to
        // a bare "Off" string caused edits made while disabled (pin,
        // polarity, hold, release) to compare equal to the saved state
        // and silently drop from the pending list.
        var pinLabel = c.Pin == DacHwMuteConfig.PinNone ? "no pin" : $"GPIO {c.Pin}";
        var polarity = c.ActiveLow ? "active-low" : "active-high";
        var enabled = c.Enabled ? "on" : "off";
        return string.Create(CultureInfo.InvariantCulture,
            $"{enabled}, {pinLabel}, {polarity}, {c.HoldMs}/{c.ReleaseMs} ms");
    }

    // ── Test pulse (live action, not staged) ──────────────────────────

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        TestButton.IsEnabled = false;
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
            UpdateTestButtonEnablement();
        }
    }

    /// <summary>The board kept mute off: its pin is held by another function.</summary>
    private void ShowRefusedStart(byte pin)
    {
        if (Vm == null) return;
        var owner = HardwarePins.BuildAssignmentMap(Vm, PinFunction.DacMute).TryGetValue(pin, out var o) ? o.Label : null;
        TestFeedback.Text = owner != null
            ? $"Can't enable mute control: GPIO {pin} is held by {owner}."
            : "Can't enable mute control: its pin is in use or not valid here.";
        TestFeedback.Visibility = Visibility.Visible;
    }

    // ── ISettingsPage ──────────────────────────────────────────────────
    public string Id => "hardware.dac-mute";
    public string Title => "External Mute Control";
    public SettingsCategory Category => SettingsCategory.Control;
    public string IconGlyph => ""; // Mute
    public int Order => 50;
    // V10+ feature — hide the sidebar entry entirely on older firmware.
    public bool IsAvailable(MainViewModel vm) => vm.DacHwMuteSupported;
    public UIElement BuildContent(MainViewModel vm, IPendingChangeTracker tracker)
    {
        var p = new HardwareDacMutePage();
        p.Attach(vm, tracker);
        return p;
    }
}
