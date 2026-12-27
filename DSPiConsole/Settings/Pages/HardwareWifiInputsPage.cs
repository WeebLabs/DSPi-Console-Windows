using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Settings › Connectivity › Wi-Fi Inputs: AirPlay and VBAN. Port of the macOS
/// Console's WiFiInputsSection. Changes are written at once, over USB only.
/// Refreshes in place.
/// </summary>
public sealed class HardwareWifiInputsPage : ISettingsPage
{
    public string Id => "hardware.wifi-inputs";
    public string Title => "Wi-Fi Inputs";
    public SettingsCategory Category => SettingsCategory.Connectivity;
    public string IconGlyph => ""; // Wi-Fi
    public int Order => 25;
    public bool CanUndo => false;
    public bool IsAvailable(MainViewModel vm) => vm.WifiInputsSupported;
    public UIElement BuildContent(MainViewModel vm) => new WifiInputsPanel(vm);
}

internal sealed class WifiInputsPanel : UserControl
{
    private sealed record ProtocolRow(SettingsCard Card, StackPanel Pill, Ellipse Dot, TextBlock Word,
        TextBlock Note, TextBlock Refusal, ToggleSwitch Switch, TextBlock Unavailable);

    private static readonly Brush Green = new SolidColorBrush(Color.FromArgb(255, 48, 209, 88));
    private static readonly Brush Yellow = new SolidColorBrush(Color.FromArgb(255, 255, 214, 10));
    private static readonly Brush Amber = new SolidColorBrush(Color.FromArgb(255, 255, 159, 10));

    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly Dictionary<int, ProtocolRow> _rows = new();
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly ProgressRing _saving = new() { Width = 14, Height = 14 };
    private readonly TextBlock _usbOnly, _nameNote, _nameError, _autoScope;
    private readonly SettingsCard _nameCard, _autoCard;
    private readonly TextBox _name = new() { Width = 180, PlaceholderText = "No stream name set" };
    private readonly ToggleSwitch _auto = new() { OnContent = "On", OffContent = "Off" };
    // The device announces a source switch, but not that a protocol became reachable.
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _syncing, _reading;
    private ulong _nameConnection;   // the one the name is being typed for

    public WifiInputsPanel(MainViewModel vm)
    {
        _vm = vm;
        _usbOnly = Caption(Bluetooth.UsbOnlyCaption);

        NameField.Attach(_name);
        _name.MaxLength = VbanStreamName.MaxLength;
        AutomationProperties.SetName(_name, "Name of the VBAN stream that can switch the input");
        _nameNote = Caption("");
        _nameError = Caption("", Amber);
        _nameCard = new SettingsCard
        {
            Header = "Name of the VBAN stream that can switch the input", Description = Column(_nameNote, _nameError),
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _name,
        };

        _autoScope = Caption("");
        _autoCard = new SettingsCard
        {
            Header = WifiInputs.AutoSwitchTitle, Description = Column(Caption(WifiInputs.AutoSwitchCaption), _autoScope),
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _auto, Margin = new Thickness(0, 12, 0, 0),
        };
        AutomationProperties.SetName(_auto, WifiInputs.AutoSwitchTitle);

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(1, 0, 0, 4) };
        title.Children.Add(new TextBlock { Text = "Audio inputs over Wi-Fi", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        AutomationProperties.SetName(_saving, Bluetooth.SavingText);
        title.Children.Add(_saving);

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(title);
        root.Children.Add(_usbOnly);
        root.Children.Add(_list);
        root.Children.Add(_autoCard);
        var footer = Caption(WifiInputs.Footer);
        footer.Margin = new Thickness(2, 8, 2, 0);
        root.Children.Add(footer);
        Content = root;

        _auto.Toggled += (_, _) => Write(m => m.SetAutoSwitch(_auto.IsOn));
        _name.GotFocus += (_, _) => _nameConnection = _vm.ConnectionGeneration;
        _name.LostFocus += (_, _) => CommitName();
        _name.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) _name.Text = StoredName(_vm.WifiInputs);
            else if (e.Key == VirtualKey.Enter) CommitName();
            else return;
            e.Handled = true;
        };

        _poll.Tick += (_, _) => Read();
        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            Render();
            Read();
            _poll.Start();
        };
        Unloaded += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmChanged;
            _poll.Stop();
        };
    }

    private async void Read()
    {
        if (_reading || !_vm.IsDeviceConnected) return;
        _reading = true;
        await Task.Run(() => _vm.FetchBluetooth());
        _reading = false;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case MainViewModel.BluetoothProperty:
            case MainViewModel.WirelessProperty:   // a wireless reset locks these too
            case nameof(MainViewModel.IsDeviceConnected):
            case nameof(MainViewModel.ActiveInputSource):
                DispatcherQueue.TryEnqueue(Render);
                break;
        }
    }

    private void Write(Func<WifiInputs, IReadOnlyList<(int Index, byte Settings)>> change)
    {
        if (!_syncing) _ = _vm.WriteWifiInputsAsync(change(_vm.WifiInputs));
    }

    private void CommitName()
    {
        bool sameDevice = _nameConnection == _vm.ConnectionGeneration;
        _nameConnection = _vm.ConnectionGeneration;
        var name = sameDevice ? VbanStreamName.Typed(_name.Text) : StoredName(_vm.WifiInputs);
        if (_name.Text != name) _name.Text = name;
        if (sameDevice) _ = _vm.WriteVbanNameAsync(name);
    }

    private static string StoredName(WifiInputs model) => model.Items.Select(i => i.StreamName).FirstOrDefault(n => n != null) ?? "";

    /// <summary>Everything from the view model, in place. UI thread.</summary>
    private void Render()
    {
        _syncing = true;
        var model = _vm.WifiInputs;
        bool locked = _vm.WifiInputsLocked;
        bool readOnly = _vm.IsDeviceConnected && !_vm.BluetoothWritable;
        _usbOnly.Visibility = Show(readOnly);
        _saving.IsActive = _vm.WifiInputsSaving;
        _saving.Visibility = Show(_vm.WifiInputsSaving);

        foreach (var item in model.Items)
        {
            int index = item.Protocol.Index;
            if (!_rows.TryGetValue(index, out var row)) _rows[index] = row = AddRow(item);
            row.Card.IsEnabled = item.IsAvailable;
            row.Switch.Visibility = Show(item.IsAvailable);
            row.Switch.IsOn = item.Enabled;
            row.Switch.IsEnabled = !locked && !item.Locked;
            row.Unavailable.Visibility = Show(!item.IsAvailable);
            row.Unavailable.Text = item.Unavailable ?? "";
            ToolTipService.SetToolTip(row.Card, readOnly ? Wireless.WiredOnlyHelp : item.Locked ? item.LockMessage : null);

            var status = item.Status;
            row.Pill.Visibility = Show(status != null);
            row.Word.Text = status?.Word ?? "";
            row.Dot.Fill = status?.Tone switch
            {
                WifiInputs.Tone.Good => Green,
                WifiInputs.Tone.Pending => Yellow,
                WifiInputs.Tone.Warning => Amber,
                _ => _secondary,
            };
            Set(row.Note, item.Note);
            Set(row.Refusal, _vm.WifiInputsError is { } refused && refused.Index == index ? refused.Message : null);

            if (index != WirelessSources.Vban) continue;
            _nameCard.Visibility = Show(item.ShowsStreamName);
            _nameCard.IsEnabled = !locked;
            ToolTipService.SetToolTip(_nameCard, readOnly ? Wireless.WiredOnlyHelp
                : $"A stream name can have up to {VbanStreamName.MaxLength} letters, digits or symbols");
            if (_name.FocusState == FocusState.Unfocused) _name.Text = item.StreamName ?? "";
            _nameNote.Text = item.StreamNameMissing ? WifiInputs.StreamNameMissingNote : WifiInputs.StreamNameNote;
            _nameNote.Foreground = item.StreamNameMissing ? Amber : _secondary;
            Set(_nameError, _vm.VbanNameError);
        }

        _autoCard.Visibility = Show(model.HasAutoSwitch);
        _autoCard.IsEnabled = !locked;
        ToolTipService.SetToolTip(_autoCard, readOnly ? Wireless.WiredOnlyHelp : null);
        _auto.IsOn = model.AutoSwitchOn;
        _autoScope.Text = model.AutoSwitchScope;
        _syncing = false;
    }

    private ProtocolRow AddRow(WifiInputs.Item item)
    {
        int index = item.Protocol.Index;
        var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var word = new TextBlock { FontSize = 12, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center };
        var pill = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pill.Children.Add(dot);
        pill.Children.Add(word);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        header.Children.Add(new TextBlock { Text = $"{item.Protocol.Name} input" });
        header.Children.Add(pill);

        var note = Caption("");
        var refusal = Caption("", Amber);
        var toggle = new ToggleSwitch { OnContent = "On", OffContent = "Off" };
        AutomationProperties.SetName(toggle, $"{item.Protocol.Name} input");
        toggle.Toggled += (_, _) => Write(m => m.Enable(index, toggle.IsOn));
        var unavailable = new TextBlock { FontSize = 12 };
        var card = new SettingsCard
        {
            Header = header, Description = Column(Caption(item.Protocol.Detail), note, refusal),
            HeaderIcon = new FontIcon { Glyph = index == WirelessSources.AirPlay ? "" : "" },
            Content = new Grid { Children = { toggle, unavailable } },
        };
        _list.Children.Add(card);
        if (index == WirelessSources.Vban) _list.Children.Add(_nameCard);
        return new ProtocolRow(card, pill, dot, word, note, refusal, toggle, unavailable);
    }

    private static void Set(TextBlock block, string? text)
    {
        block.Text = text ?? "";
        block.Visibility = Show(text != null);
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private static StackPanel Column(params UIElement[] lines)
    {
        var column = new StackPanel { Spacing = 2 };
        foreach (var line in lines) column.Children.Add(line);
        return column;
    }

    private TextBlock Caption(string text, Brush? tint = null) =>
        new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = tint ?? _secondary };
}
