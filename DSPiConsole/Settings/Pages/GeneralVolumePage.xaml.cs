using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Saving;
using DSPiConsole.Usb;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// General › Device: the board's name, latency, what it starts with, how it
/// saves and the source names. Every change goes to the device at once.
/// </summary>
public sealed partial class GeneralVolumePage : SettingsModule, ISettingsPage
{
    private bool _suppress;
    private DeviceNameBox? _nameBox;
    private ValueField? _startupVolume, _saveDelay;
    private string _latencyLayout = "", _startupLayout = "";

    /// <summary>The source-name rows, rebuilt only when the set of sources
    /// changes so a field being typed in keeps its focus.</summary>
    private readonly Dictionary<InputSource, (DeviceNameBox Box, SettingsCard Card, TextBlock Detail)> _sourceRows = new();
    private string _sourceRowsLayout = "";

    public GeneralVolumePage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    public override void Attach(MainViewModel vm)
    {
        DeviceNameCard.Content = _nameBox = new DeviceNameBox(vm, "Device name", vm.SetDeviceNameAsync);
        StartupVolumeCard.Content = _startupVolume = new ValueField("dB", 0,
            db => { if (vm.DeviceStartupVolume is { } v) vm.SetStartupVolume(v with { Db = db }); },
            min: StartupVolume.MinDb, max: 0, step: 0.5f);
        SaveDelayCard.Content = _saveDelay = new ValueField("s", 0,
            s => { if (vm.DeviceSavePolicy is { } p) vm.SetSavePolicy(p with { Seconds = (int)s }); },
            min: SavePolicy.MinSeconds, max: SavePolicy.MaxSeconds, decimals: 0);
        base.Attach(vm);
    }

    internal override void CommitEdits()
    {
        _nameBox?.Commit();
        _startupVolume?.CommitText();
        _saveDelay?.CommitText();
        foreach (var row in _sourceRows.Values) row.Box.Commit();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Vm.PropertyChanged -= OnVmPropertyChanged;
        Vm.PropertyChanged += OnVmPropertyChanged;
        Vm.InputSourceNamesChanged -= OnNamesChanged;
        Vm.InputSourceNamesChanged += OnNamesChanged;
        Vm.PresetsChanged -= OnPresetsChanged;
        Vm.PresetsChanged += OnPresetsChanged;
        Refresh();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Vm.PropertyChanged -= OnVmPropertyChanged;
        Vm.InputSourceNamesChanged -= OnNamesChanged;
        Vm.PresetsChanged -= OnPresetsChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.DeviceName):
            case nameof(MainViewModel.DeviceNameSupported):
            case nameof(MainViewModel.DeviceSavePolicy):
            case nameof(MainViewModel.DeviceStartupVolume):
            case nameof(MainViewModel.OutputLatencySupported):
            case nameof(MainViewModel.OutputLatencyStatus):
            case nameof(MainViewModel.OutputLatencyOptions):
            case nameof(MainViewModel.InputSourceNamesSupported):
            case nameof(MainViewModel.MultiSpdifSupported):
            case nameof(MainViewModel.InputI2sSupported):
            // S/PDIF pins and enables (SpdifRxPin doubles as that signal) and
            // ADAT selectability change which source rows exist and their details.
            case nameof(MainViewModel.SpdifRxPin):
            case nameof(MainViewModel.AdatInputSelectable):
            case nameof(MainViewModel.BluetoothInputSupported):
            case nameof(MainViewModel.BluetoothInputEnabled):
                DispatcherQueue.TryEnqueue(Refresh);
                break;
            // A PWM slot bars the options below 3 ms: re-read the table, whose
            // effective values change with it.
            case nameof(MainViewModel.AnySlotIsPwm):
            // So does a decoding bitstream, which floors the options at 4 ms.
            case nameof(MainViewModel.SpdifDecodeActive):
                if (Vm is { } vm) _ = Task.Run(vm.RefreshOutputLatency);
                DispatcherQueue.TryEnqueue(Refresh);
                break;
        }
    }

    private void OnNamesChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void OnPresetsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    protected override void Refresh()
    {
        if (Vm == null) return;
        _suppress = true;
        try
        {
            RefreshDeviceName();
            RefreshLatency();
            RefreshPowerOn();
            RefreshSaving();
            RefreshSourceNames();
        }
        finally { _suppress = false; }
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    // ── Power on ────────────────────────────────────────────────────────

    private void RefreshPowerOn()
    {
        PowerOnSection.Visibility = Show(Vm!.PresetsSupported);
        if (!Vm.PresetsSupported) return;

        StartupModeCombo.SelectedIndex = Vm.PresetStartupMode;
        StartupPresetCard.Visibility = Show(Vm.PresetStartupMode == 0);
        // The list is rebuilt for its names, but never under an open list
        // (WinUI throws when items change as a popup closes).
        var names = Enumerable.Range(0, MainViewModel.PresetSlotCount).Select(i => $"{i + 1}: {Vm.GetPresetDisplayName(i)}").ToList();
        string layout = string.Join("\n", names);
        if (!StartupPresetCombo.IsDropDownOpen)
        {
            if (layout != _startupLayout)
            {
                _startupLayout = layout;
                StartupPresetCombo.Items.Clear();
                foreach (var name in names) StartupPresetCombo.Items.Add(new ComboBoxItem { Content = name });
            }
            StartupPresetCombo.SelectedIndex = Vm.PresetDefaultSlot < names.Count ? Vm.PresetDefaultSlot : -1;
        }

        var volume = Vm.DeviceStartupVolume;
        StartupVolumeModeCard.Visibility = Show(volume != null);
        StartupVolumeCard.Visibility = Show(volume?.Fixed == true);
        if (volume is not { } v) return;
        StartupVolumeModeCombo.SelectedIndex = v.Fixed ? 0 : 1;
        _startupVolume!.Value = v.Db;
    }

    private async void OnStartupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null || StartupModeCombo.SelectedIndex < 0 || StartupPresetCombo.SelectedIndex < 0) return;
        await Vm.SetPresetStartup((byte)StartupModeCombo.SelectedIndex, (byte)StartupPresetCombo.SelectedIndex);
    }

    private void OnStartupVolumeModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm?.DeviceStartupVolume is not { } old) return;
        bool on = StartupVolumeModeCombo.SelectedIndex == 0;
        if (on == old.Fixed) return;
        // The level that is playing is the best first guess.
        float db = on && Vm.MasterVolumeDb >= StartupVolume.MinDb ? Vm.MasterVolumeDb : old.Db;
        Vm.SetStartupVolume(new StartupVolume(on, Math.Clamp(db, StartupVolume.MinDb, 0)));
    }

    // ── Saving ──────────────────────────────────────────────────────────

    private void RefreshSaving()
    {
        SavingSection.Visibility = Show(Vm!.DeviceSavePolicy != null);
        if (Vm.DeviceSavePolicy is not { } policy) return;
        SavePolicyCombo.SelectedIndex = policy.WhenSilent ? 1 : 0;
        SaveDelayCard.Visibility = Show(!policy.WhenSilent);
        _saveDelay!.Value = policy.Seconds;
    }

    private void OnSavePolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm?.DeviceSavePolicy is not { } old) return;
        bool silent = SavePolicyCombo.SelectedIndex == 1;
        if (silent != old.WhenSilent) Vm.SetSavePolicy(old with { WhenSilent = silent });
    }

    // ── Device name ─────────────────────────────────────────────────────

    private void RefreshDeviceName()
    {
        DeviceNameCard.Visibility = Show(Vm!.DeviceNameSupported);
        var serial = Vm.Device.SelectedDeviceInfo?.Serial;
        DeviceNameCard.Description = (serial != null ? $"Serial {serial}. " : "")
            + "Stored on the device, so it keeps this name on any computer or DSPi Link hub. "
            + "Shown in the device picker and on the front panel.";
        _nameBox!.Stored = Vm.DeviceName;
    }

    // ── Latency ─────────────────────────────────────────────────────────

    private void RefreshLatency()
    {
        var options = Vm!.OutputLatencyOptions;
        bool supported = Vm.OutputLatencySupported && options.Count > 0;
        LatencyCard.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (!supported) return;

        // Rebuilding the items under an open list would close it.
        if (LatencyCombo.IsDropDownOpen) return;
        byte selected = Vm.OutputLatencyStatus.RequestedId;

        // Each fetch delivers a fresh table; rebuild only when what it lists changed.
        bool listed = options.Any(o => o.Id == selected);
        bool pwm = Vm.AnySlotIsPwm;
        string layout = string.Join(",", options.Select(o => $"{o.Id}:{o.LatencyUs}:{o.NotPwm && pwm}")) + (listed ? "" : $"|-{selected}");
        if (layout != _latencyLayout)
        {
            _latencyLayout = layout;
            LatencyCombo.Items.Clear();
            foreach (var o in options)
            {
                // The device refuses these while a slot runs PWM.
                bool barred = o.NotPwm && pwm;
                LatencyCombo.Items.Add(new ComboBoxItem
                {
                    Content = barred ? $"{o.Label} (unavailable with PWM)"
                        : o.Id == OutputLatency.DefaultId ? $"{o.Label} (default)" : o.Label,
                    Tag = o.Id,
                    IsEnabled = !barred || o.Id == selected,
                });
            }
            // A stored option the table doesn't list still shows, as a dash.
            if (!listed)
                LatencyCombo.Items.Add(new ComboBoxItem { Content = "-", Tag = selected });
        }
        LatencyCombo.SelectedItem = LatencyCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (byte)i.Tag == selected);
        LatencyCard.Description = LatencyCaption(selected);
    }

    /// <summary>Explains the trade-off and, when the rate caps the selected
    /// option, what it actually runs as. After the macOS Console.</summary>
    private string LatencyCaption(byte selected)
    {
        var text = "Lower values reduce the delay from input to output. Higher values may benefit sources exhibiting high jitter in the event of audio stutters.";
        if (Vm!.OutputLatencyOptions.FirstOrDefault(o => o.Id == selected) is { Id: not 0 } option
            && option.Available && option.EffectiveUs != option.LatencyUs)
        {
            text += $" At the current sample rate the output buffer is smaller than this, so it runs as {OutputLatency.FormatMs(option.EffectiveUs)}.";
        }
        text += " Values less than 2ms have no effect upon USB Audio.";
        if (Vm.AnySlotIsPwm)
        {
            text += " Values below 3 ms are unavailable while an output in use is set to PWM.";
            // A stored request from before the switch runs as the first allowed option.
            if (Vm.OutputLatencyOptions.FirstOrDefault(o => o.Id == selected) is { NotPwm: true })
                text += $" The selected value is kept but runs as {OutputLatency.FormatMs(Vm.OutputLatencyStatus.EffectiveUs)} until no output in use is PWM.";
        }
        if (Vm.SpdifDecodeActive)
            text += " While an AC-3 or DTS stream decodes, values below 4 ms run as 4 ms.";
        return text;
    }

    private async void OnLatencyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Vm == null || LatencyCombo.SelectedItem is not ComboBoxItem { Tag: byte id }) return;
        if (id != Vm.OutputLatencyStatus.RequestedId) await Vm.SetOutputLatencyAsync(id);
    }

    // ── Source names ────────────────────────────────────────────────────

    private void RefreshSourceNames()
    {
        bool supported = Vm!.InputSourceNamesSupported;
        SourceNamesSection.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (!supported) return;

        var sources = Vm.InputSourceOptions;
        string layout = string.Join(",", sources);
        if (layout != _sourceRowsLayout)
        {
            _sourceRowsLayout = layout;
            _sourceRows.Clear();
            SourceNameRows.Children.Clear();
            foreach (var s in sources) SourceNameRows.Children.Add(BuildSourceRow(s));
        }
        foreach (var (source, row) in _sourceRows)
        {
            row.Box.Stored = Vm.InputSourceNames[(int)source];
            row.Detail.Text = Vm.InputSourceDetail(source);
            row.Card.Header = Vm.BuiltInInputSourceTitle((int)source);
        }
    }

    private SettingsCard BuildSourceRow(InputSource source)
    {
        var vm = Vm!;
        var box = new DeviceNameBox(vm, $"{vm.BuiltInInputSourceTitle((int)source)} name", name => vm.SetInputSourceNameAsync((int)source, name));
        var detail = new TextBlock();
        var card = new SettingsCard { Description = detail, Content = box };
        _sourceRows[source] = (box, card, detail);
        return card;
    }

    // ── ISettingsPage ──────────────────────────────────────────────────
    public string Id => "general.globals";
    public string Title => "Device";
    public SettingsCategory Category => SettingsCategory.General;
    public string IconGlyph => ""; // Volume
    public int Order => 10;
    public bool IsAvailable(MainViewModel vm) => true;
    public bool IsDevicePage => true;
    public UIElement BuildContent(MainViewModel vm)
    {
        var p = new GeneralVolumePage();
        p.Attach(vm);
        return p;
    }
}
