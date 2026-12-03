using System;
using System.ComponentModel;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Hardware › Control Interfaces. UART and I2C-target links that carry the vendor
/// command set to a host MCU (firmware 0xF5–0xF9). Each section stages a draft and
/// applies the whole 8-byte config in one deferred flash write. Only registered
/// when the connected firmware reports support (see <see cref="IsAvailable"/>).
/// </summary>
public sealed partial class HardwareControlInterfacesPage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private UartCtrlConfig _uartDraft = new();
    private I2cCtrlConfig _i2cDraft = new();

    // True once the user has actually touched a control and left the draft
    // differing from the device config. Tracked explicitly rather than inferred
    // from "draft != device", because before the first seed (and while a fetch is
    // in flight) the draft holds constructor defaults that differ from the device
    // through no edit of the user's — inferring would strand the page on those
    // defaults and never show the real state.
    private bool _uartEdited;
    private bool _i2cEdited;

    // Live status (0xF9) has no notification channel, so the Active/Inactive pills
    // would otherwise sit on whatever the last fetch or Apply saw. Poll slowly
    // while the page is on screen; the VM only raises PropertyChanged when a field
    // actually moved, so a steady state costs one 8-byte control transfer a tick.
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(2);
    private DispatcherTimer? _statusTimer;
    private bool _statusPollBusy;

    private static readonly SolidColorBrush Green = new(Color.FromArgb(255, 100, 200, 140));
    private static readonly SolidColorBrush Amber = new(Color.FromArgb(255, 240, 180, 90));
    private static readonly SolidColorBrush Red = new(Color.FromArgb(255, 240, 100, 100));
    private static readonly SolidColorBrush Grey = new(Color.FromArgb(255, 150, 150, 150));

    public HardwareControlInterfacesPage()
    {
        InitializeComponent();

        // Populate the mux-appropriate pin candidates once; RefreshConflicts only
        // toggles their enabled state.
        foreach (var pin in HardwarePins.ValidPins)
        {
            if (pin % 4 == 0) UartTxCombo.Items.Add(PinItem(pin));
            if (pin % 4 == 1) UartRxCombo.Items.Add(PinItem(pin));
            if (pin % 2 == 0) I2cSdaCombo.Items.Add(PinItem(pin));
            if (pin % 2 == 1) I2cSclCombo.Items.Add(PinItem(pin));
        }
        foreach (var baud in CtrlIfaceLimits.BaudChoices)
            UartBaudCombo.Items.Add(new ComboBoxItem { Content = BaudLabel(baud), Tag = baud });

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private static ComboBoxItem PinItem(byte pin) => new() { Content = $"GPIO {pin}", Tag = pin };

    private static string BaudLabel(uint baud) =>
        baud % 1000 == 0 ? $"{baud / 1000}k" : baud.ToString();

    public override void Attach(MainViewModel vm, IPendingChangeTracker tracker)
    {
        base.Attach(vm, tracker);
        var fetchVm = vm;
        _ = Task.Run(() => fetchVm.FetchControlInterfaces())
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
            Refresh();
        }
        StartStatusPoll();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HardwarePins.PinAssignmentsChanged -= OnExternalPinChange;
        if (Vm != null) Vm.PropertyChanged -= OnVmPropertyChanged;
        _statusTimer?.Stop();
    }

    // ── Live status poll ─────────────────────────────────────────────────────

    private void StartStatusPoll()
    {
        if (_statusTimer == null)
        {
            _statusTimer = new DispatcherTimer { Interval = StatusPollInterval };
            _statusTimer.Tick += (_, _) => PollStatus();
        }
        PollStatus();          // don't make the first reading wait a full interval
        _statusTimer.Start();
    }

    /// <summary>One 0xF9 read off the UI thread. Skipped while a previous read is
    /// still outstanding, so a slow or stalled device can't queue transfers up.</summary>
    private void PollStatus()
    {
        var vm = Vm;
        if (vm == null || _statusPollBusy) return;
        if (!vm.IsDeviceConnected || !vm.ControlInterfacesSupported) return;
        _statusPollBusy = true;
        _ = Task.Run(vm.RefreshCtrlIfaceStatus)
            .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => _statusPollBusy = false));
    }

    private void OnExternalPinChange() => DispatcherQueue.TryEnqueue(RefreshConflicts);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UartCtrlConfig)
            || e.PropertyName == nameof(MainViewModel.I2cCtrlConfig)
            || e.PropertyName == nameof(MainViewModel.CtrlIfaceStatus)
            || e.PropertyName == nameof(MainViewModel.ControlInterfacesSupported))
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }
    }

    /// <summary>Where a pin the Overview linked here is set. An interface holds
    /// its pins only while it is live, which is what put the pin on the map in the
    /// first place, so both halves are checked rather than the stored config.</summary>
    public override bool HighlightPin(byte pin)
    {
        if (Vm == null) return false;
        if (Vm.UartCtrlConfig.TxPin == pin) { PinFlash.Play(UartTxCombo); return true; }
        if (Vm.UartCtrlConfig.RxPin == pin) { PinFlash.Play(UartRxCombo); return true; }
        if (Vm.I2cCtrlConfig.SdaPin == pin) { PinFlash.Play(I2cSdaCombo); return true; }
        if (Vm.I2cCtrlConfig.SclPin == pin) { PinFlash.Play(I2cSclCombo); return true; }
        return false;
    }

    protected override void Refresh()
    {
        if (Vm == null) return;
        // Re-seed drafts from live config only when the user has no pending edits,
        // so an external change doesn't strand an in-progress edit.
        if (!_uartEdited) _uartDraft = Vm.UartCtrlConfig.Clone();
        if (!_i2cEdited) _i2cDraft = Vm.I2cCtrlConfig.Clone();
        WriteUartControls();
        WriteI2cControls();
        RefreshConflicts();
        RefreshPillsAndButtons();
    }

    // ── Seed controls from drafts ────────────────────────────────────────────

    private void WriteUartControls()
    {
        _suppress = true;
        try
        {
            UartEnableToggle.IsOn = _uartDraft.Enabled;
            UartNotifyToggle.IsOn = _uartDraft.NotifyEnable;
            SelectByTag(UartTxCombo, _uartDraft.TxPin);
            SelectByTag(UartRxCombo, _uartDraft.RxPin);
            SelectByTag(UartBaudCombo, _uartDraft.Baud);
        }
        finally { _suppress = false; }
    }

    private void WriteI2cControls()
    {
        _suppress = true;
        try
        {
            I2cEnableToggle.IsOn = _i2cDraft.Enabled;
            SelectByTag(I2cSdaCombo, _i2cDraft.SdaPin);
            SelectByTag(I2cSclCombo, _i2cDraft.SclPin);
            I2cAddrBox.Value = _i2cDraft.Address;
            I2cAddrHex.Text = $"0x{_i2cDraft.Address:X2}";
        }
        finally { _suppress = false; }
    }

    // ── Read drafts from controls ────────────────────────────────────────────

    private void ReadUartDraft()
    {
        _uartDraft.Enabled = UartEnableToggle.IsOn;
        _uartDraft.NotifyEnable = UartNotifyToggle.IsOn;
        if (UartTxCombo.SelectedItem is ComboBoxItem tx && tx.Tag is byte txp) _uartDraft.TxPin = txp;
        if (UartRxCombo.SelectedItem is ComboBoxItem rx && rx.Tag is byte rxp) _uartDraft.RxPin = rxp;
        if (UartBaudCombo.SelectedItem is ComboBoxItem b && b.Tag is uint baud) _uartDraft.Baud = baud;
    }

    private void ReadI2cDraft()
    {
        _i2cDraft.Enabled = I2cEnableToggle.IsOn;
        if (I2cSdaCombo.SelectedItem is ComboBoxItem sda && sda.Tag is byte sdap) _i2cDraft.SdaPin = sdap;
        if (I2cSclCombo.SelectedItem is ComboBoxItem scl && scl.Tag is byte sclp) _i2cDraft.SclPin = sclp;
    }

    private void OnUartFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        ReadUartDraft();
        _uartEdited = UartDirty();   // editing back to the device value clears it
        RefreshPillsAndButtons();
    }

    private void OnI2cFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || Vm == null) return;
        ReadI2cDraft();
        _i2cEdited = I2cDirty();
        RefreshPillsAndButtons();
    }

    private void OnI2cAddrChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppress || Vm == null) return;
        if (double.IsNaN(args.NewValue)) return;
        int addr = Math.Clamp((int)args.NewValue, CtrlIfaceLimits.I2cAddressMin, CtrlIfaceLimits.I2cAddressMax);
        _i2cDraft.Address = (byte)addr;
        I2cAddrHex.Text = $"0x{addr:X2}";
        _i2cEdited = I2cDirty();
        RefreshPillsAndButtons();
    }

    // ── Conflict + status refresh ────────────────────────────────────────────

    private void RefreshConflicts()
    {
        if (Vm == null) return;

        if (Vm.PinMapSnapshot.Support == PinMapSupport.Supported)
        {
            var uartMode = _uartDraft.Enabled ? PinPickerMode.Claim : PinPickerMode.Store;
            var i2cMode = _i2cDraft.Enabled ? PinPickerMode.Claim : PinPickerMode.Store;
            HardwarePins.SyncPinCombo(UartTxCombo,
                Vm.BuildPinChoices(PinAvailKey.Uart, uartMode, PinFunction.UartCtrl, role: 0, current: _uartDraft.TxPin),
                _uartDraft.TxPin, ref _suppress);
            HardwarePins.SyncPinCombo(UartRxCombo,
                Vm.BuildPinChoices(PinAvailKey.Uart, uartMode, PinFunction.UartCtrl, role: 1, current: _uartDraft.RxPin),
                _uartDraft.RxPin, ref _suppress);
            HardwarePins.SyncPinCombo(I2cSdaCombo,
                Vm.BuildPinChoices(PinAvailKey.I2c, i2cMode, PinFunction.I2cCtrl, role: 0, current: _i2cDraft.SdaPin),
                _i2cDraft.SdaPin, ref _suppress);
            HardwarePins.SyncPinCombo(I2cSclCombo,
                Vm.BuildPinChoices(PinAvailKey.I2c, i2cMode, PinFunction.I2cCtrl, role: 1, current: _i2cDraft.SclPin),
                _i2cDraft.SclPin, ref _suppress);
            return;
        }

        var uartOwners = HardwarePins.BuildOwnerMap(Vm, excludeUartSelf: true);
        GreyOwnedPins(UartTxCombo, uartOwners, _uartDraft.TxPin);
        GreyOwnedPins(UartRxCombo, uartOwners, _uartDraft.RxPin);
        var i2cOwners = HardwarePins.BuildOwnerMap(Vm, excludeI2cSelf: true);
        GreyOwnedPins(I2cSdaCombo, i2cOwners, _i2cDraft.SdaPin);
        GreyOwnedPins(I2cSclCombo, i2cOwners, _i2cDraft.SclPin);
    }

    private void GreyOwnedPins(ComboBox combo, System.Collections.Generic.IReadOnlyDictionary<byte, string> owners, byte current)
    {
        _suppress = true;
        try
        {
            foreach (var obj in combo.Items)
            {
                if (obj is not ComboBoxItem item || item.Tag is not byte pin) continue;
                bool isCurrent = pin == current;
                string? owner = null;
                if (!isCurrent && owners.TryGetValue(pin, out var o)) owner = o;
                item.Content = owner != null ? $"GPIO {pin} ({owner})" : $"GPIO {pin}";
                item.IsEnabled = owner == null;
            }
            SelectByTag(combo, current);
        }
        finally { _suppress = false; }
    }

    private void RefreshPillsAndButtons()
    {
        if (Vm == null) return;
        var status = Vm.CtrlIfaceStatus;

        // Pills report the device, not the draft — an unapplied toggle must not
        // claim the link is up.
        SetPill(UartPill, status.UartLive, Vm.UartCtrlConfig.Enabled);
        SetPill(I2cPill, status.I2cLive, Vm.I2cCtrlConfig.Enabled);

        bool uartDirty = UartDirty();
        UartApplyButton.IsEnabled = uartDirty;
        UartRevertButton.IsEnabled = uartDirty;

        bool i2cDirty = I2cDirty();
        I2cApplyButton.IsEnabled = i2cDirty;
        I2cRevertButton.IsEnabled = i2cDirty;
    }

    private static void SetPill(TextBlock pill, bool live, bool configEnabled)
    {
        if (live) { pill.Text = "Active"; pill.Foreground = Green; }
        else if (configEnabled) { pill.Text = "Inactive"; pill.Foreground = Amber; }
        else { pill.Text = "Disabled"; pill.Foreground = Grey; }
    }

    private bool UartDirty() => Vm != null && !_uartDraft.ValueEquals(Vm.UartCtrlConfig);
    private bool I2cDirty() => Vm != null && !_i2cDraft.ValueEquals(Vm.I2cCtrlConfig);

    // ── Apply / revert ───────────────────────────────────────────────────────

    private async void OnUartApply(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        UartApplyButton.IsEnabled = UartRevertButton.IsEnabled = false;
        UartStatusText.Visibility = Visibility.Collapsed;
        var cfg = _uartDraft.Clone();
        byte status = await Task.Run(() => Vm.SetUartCtrlConfig(cfg));

        _uartDraft = Vm.UartCtrlConfig.Clone();
        _uartEdited = false;
        WriteUartControls();
        HardwarePins.RaisePinAssignmentsChanged();
        RefreshConflicts();
        RefreshPillsAndButtons();
        if (status == PinConfigResult.PinInUse)
            ShowPinConflict(UartStatusText, UartPinButton, HardwarePins.BuildAssignmentMap(Vm, excludeUartSelf: true),
                StatusMessage("UART", status, isUart: true), cfg.TxPin, cfg.RxPin);
        else
            ShowStatus(UartStatusText, UartPinButton, StatusMessage("UART", status, isUart: true), status != PinConfigResult.Success);
    }

    private async void OnI2cApply(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        I2cApplyButton.IsEnabled = I2cRevertButton.IsEnabled = false;
        I2cStatusText.Visibility = Visibility.Collapsed;
        var cfg = _i2cDraft.Clone();
        byte status = await Task.Run(() => Vm.SetI2cCtrlConfig(cfg));

        _i2cDraft = Vm.I2cCtrlConfig.Clone();
        _i2cEdited = false;
        WriteI2cControls();
        HardwarePins.RaisePinAssignmentsChanged();
        RefreshConflicts();
        RefreshPillsAndButtons();
        if (status == PinConfigResult.PinInUse)
            ShowPinConflict(I2cStatusText, I2cPinButton, HardwarePins.BuildAssignmentMap(Vm, excludeI2cSelf: true),
                StatusMessage("I2C", status, isUart: false), cfg.SdaPin, cfg.SclPin);
        else
            ShowStatus(I2cStatusText, I2cPinButton, StatusMessage("I2C", status, isUart: false), status != PinConfigResult.Success);
    }

    private void OnUartRevert(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        _uartDraft = Vm.UartCtrlConfig.Clone();
        _uartEdited = false;
        WriteUartControls();
        RefreshConflicts();
        RefreshPillsAndButtons();
        UartStatusText.Visibility = Visibility.Collapsed;
    }

    private void OnI2cRevert(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        _i2cDraft = Vm.I2cCtrlConfig.Clone();
        _i2cEdited = false;
        WriteI2cControls();
        RefreshConflicts();
        RefreshPillsAndButtons();
        I2cStatusText.Visibility = Visibility.Collapsed;
    }

    private static string StatusMessage(string iface, byte status, bool isUart) => status switch
    {
        PinConfigResult.Success => $"{iface} configuration applied and saved.",
        PinConfigResult.InvalidPin => $"A pin is out of range or lacks the required {iface} mux function.",
        PinConfigResult.PinInUse => "A pin is already claimed by another output or interface.",
        PinConfigResult.InvalidParam => isUart
            ? "Baud rate is out of range (9600–1000000)."
            : "Address is out of range (0x08–0x77).",
        _ => $"Failed to apply {iface} configuration (0x{status:X2})."
    };

    private static void ShowStatus(TextBlock text, Button link, string msg, bool isError)
    {
        // As on the other pages: a message that names no pin takes the eye away.
        PinConflict.Disarm(link);
        text.Text = msg;
        text.Foreground = isError ? Red : Green;
        text.Visibility = Visibility.Visible;
    }

    private void SelectByTag(ComboBox combo, object value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
            if (combo.Items[i] is ComboBoxItem item && Equals(item.Tag, value))
            {
                combo.SelectedIndex = i;
                return;
            }
        combo.SelectedIndex = -1;
    }

    // ── ISettingsPage ──────────────────────────────────────────────────────
    public string Id => "hardware.control-interfaces";
    public string Title => "Control Interfaces";
    public SettingsCategory Category => SettingsCategory.Control;
    public string IconGlyph => "";
    public int Order => 40;
    public bool IsAvailable(MainViewModel vm) => vm.ControlInterfacesSupported;
    public UIElement BuildContent(MainViewModel vm, IPendingChangeTracker tracker)
    {
        var p = new HardwareControlInterfacesPage();
        p.Attach(vm, tracker);
        return p;
    }
}
