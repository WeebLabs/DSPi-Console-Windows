using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Settings › Connectivity › Bluetooth: the Bluetooth input on radio builds (firmware 1.1.7).
/// Port of the macOS Console's BluetoothInputSection, which the Mac shows on its
/// Inputs page after ADAT; on Windows each input has its own page, so it sits
/// beside ADAT. Edits are staged and stored with Apply, over USB only.
/// Refreshes in place.
/// </summary>
public sealed class HardwareBluetoothPage : ISettingsPage
{
    public string Id => "hardware.bluetooth";
    public string Title => "Bluetooth";
    public SettingsCategory Category => SettingsCategory.Connectivity;
    public string IconGlyph => ""; // Bluetooth
    public int Order => 20;
    public bool CanUndo => false;
    public bool IsAvailable(MainViewModel vm) => vm.BluetoothInputSupported;
    public UIElement BuildContent(MainViewModel vm) => new BluetoothPanel(vm);
}

internal sealed class BluetoothPanel : UserControl
{
    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private static readonly Brush Orange = new SolidColorBrush(Color.FromArgb(255, 240, 160, 60));
    private static readonly Brush Red = new SolidColorBrush(Color.FromArgb(255, 240, 100, 100));
    private static readonly Brush Green = new SolidColorBrush(Color.FromArgb(255, 100, 200, 140));

    private readonly TextBlock _usbOnly;
    private readonly ToggleSwitch _sink = Switch();
    private readonly TextBlock _heldWarning;
    private readonly SettingsCard _sinkCard;
    private readonly SettingsCard _statusCard;
    private readonly TextBlock _statusDetail;
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _statusDot = new() { Width = 8, Height = 8 };
    private readonly TextBlock _statusWord = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleSwitch _discoverable = Switch(), _connectable = Switch(), _autoSwitch = Switch();
    private readonly SettingsCard _discoverableCard, _connectableCard, _autoSwitchCard, _pairedCard;
    private readonly Button _forget = new() { Content = "Forget paired devices..." };
    private readonly ProgressRing _forgetRing = new() { Width = 16, Height = 16, IsActive = true };
    private readonly TextBlock _errorLine, _forgottenLine, _applyText;
    private readonly ProgressRing _applyRing = new() { Width = 16, Height = 16, IsActive = true };
    private readonly Button _revert = new() { Content = "Discard changes" };
    private readonly Button _apply = new() { Content = "Apply changes", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private bool _syncing;

    public BluetoothPanel(MainViewModel vm)
    {
        _vm = vm;
        _usbOnly = Caption(Bluetooth.UsbOnlyCaption);
        _heldWarning = new TextBlock
        {
            Text = Bluetooth.InputSourceHoldsMessage, Foreground = Orange, FontSize = 12, TextWrapping = TextWrapping.Wrap,
        };
        var sinkText = new StackPanel { Spacing = 2 };
        sinkText.Children.Add(Caption(Bluetooth.EnableCaption));
        sinkText.Children.Add(_heldWarning);
        _sinkCard = new SettingsCard
        {
            Header = "Turn on the Bluetooth input", Description = sinkText,
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _sink,
        };

        _statusDetail = Caption("");
        var pill = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _statusDot.VerticalAlignment = VerticalAlignment.Center;
        pill.Children.Add(_statusDot);
        pill.Children.Add(_statusWord);
        _statusWord.Foreground = _secondary;
        _statusCard = new SettingsCard
        {
            Header = "Bluetooth input status", Description = _statusDetail,
            HeaderIcon = new FontIcon { Glyph = "" }, Content = pill,
        };

        _discoverableCard = new SettingsCard
        {
            Header = "Let new devices find this DSPi", Description = "Nearby phones and other devices can see this DSPi and pair with it.",
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _discoverable,
        };
        _connectableCard = new SettingsCard
        {
            Header = "Let paired devices connect", Description = "Devices already paired with this DSPi can connect to it.",
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _connectable,
        };
        _autoSwitchCard = new SettingsCard
        {
            Header = "Switch to Bluetooth when a device starts playing", Description = Caption(Bluetooth.AutoSwitchDetail),
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _autoSwitch,
        };

        var forgetBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        forgetBox.Children.Add(_forgetRing);
        forgetBox.Children.Add(_forget);
        _pairedCard = new SettingsCard
        {
            Header = "Devices paired with this DSPi", HeaderIcon = new FontIcon { Glyph = "" }, Content = forgetBox,
        };

        _errorLine = new TextBlock { Foreground = Red, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0) };
        _forgottenLine = new TextBlock
        {
            Text = Bluetooth.PairingsForgotten, Foreground = Green, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 4, 2, 0),
        };

        _applyText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var applyRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        applyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        applyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        applyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        applyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        applyRow.Children.Add(_applyText);
        Grid.SetColumn(_applyRing, 1); applyRow.Children.Add(_applyRing);
        Grid.SetColumn(_revert, 2); applyRow.Children.Add(_revert);
        Grid.SetColumn(_apply, 3); applyRow.Children.Add(_apply);

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(new TextBlock
        {
            Text = "Audio input over Bluetooth", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            Margin = new Thickness(1, 0, 0, 4),
        });
        root.Children.Add(_usbOnly);
        root.Children.Add(_sinkCard);
        root.Children.Add(_statusCard);
        root.Children.Add(_discoverableCard);
        root.Children.Add(_connectableCard);
        root.Children.Add(_autoSwitchCard);
        root.Children.Add(_pairedCard);
        root.Children.Add(_errorLine);
        root.Children.Add(_forgottenLine);
        root.Children.Add(applyRow);
        root.Children.Add(Caption(Bluetooth.Footer, top: 8));
        Content = root;

        _sink.Toggled += (_, _) => Edit(c => c with { Sink = _sink.IsOn });
        _discoverable.Toggled += (_, _) => Edit(c => c with { Discoverable = _discoverable.IsOn });
        _connectable.Toggled += (_, _) => Edit(c => c with { Connectable = _connectable.IsOn });
        _autoSwitch.Toggled += (_, _) => Edit(c => c with { AutoSwitch = _autoSwitch.IsOn });
        _revert.Click += (_, _) => _vm.RevertBluetooth();
        _apply.Click += async (_, _) => await _vm.ApplyBluetoothAsync();
        _forget.Click += async (_, _) => await ConfirmForgetAsync();

        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            Render();
            _ = Task.Run(() => _vm.FetchBluetooth());
        };
        Unloaded += (_, _) => _vm.PropertyChanged -= OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case MainViewModel.BluetoothProperty:
            case MainViewModel.WirelessProperty:   // a wireless reset locks this section too
            case nameof(MainViewModel.IsDeviceConnected):
            case nameof(MainViewModel.ActiveInputSource):
            case nameof(MainViewModel.BluetoothInputSupported):
                DispatcherQueue.TryEnqueue(Render);
                break;
        }
    }

    private void Edit(System.Func<BluetoothConfig, BluetoothConfig> change)
    {
        if (_syncing) return;
        _vm.EditBluetooth(change(_vm.BluetoothDraft));
    }

    private async Task ConfirmForgetAsync()
    {
        var dialog = new ContentDialog
        {
            Title = Bluetooth.ForgetTitle,
            Content = new TextBlock { Text = Bluetooth.ForgetMessage, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Bluetooth.ForgetAction,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await _vm.ForgetBluetoothPairingsAsync();
    }

    /// <summary>Everything from the view model, in place. UI thread.</summary>
    private void Render()
    {
        _syncing = true;
        var stored = _vm.BluetoothStored;
        var draft = _vm.BluetoothDraft;
        var row = _vm.BluetoothRow;
        var live = _vm.BluetoothLive;
        bool locked = _vm.BluetoothLocked;
        bool held = _vm.BluetoothSinkHeld;
        bool dirty = _vm.BluetoothDirty;

        _usbOnly.Visibility = Show(_vm.IsDeviceConnected && !_vm.BluetoothWritable);

        _sink.IsOn = draft.Sink;
        _sinkCard.IsEnabled = !locked && stored != null && !(held && draft.Sink);
        _heldWarning.Visibility = Show(held);
        ToolTipService.SetToolTip(_sinkCard, held ? Bluetooth.InputSourceHoldsMessage : null);

        _statusCard.Visibility = Show(stored?.Sink == true);
        var (word, tint, detail) = live.Pill(row);
        _statusWord.Text = word;
        _statusDot.Fill = tint switch
        {
            BluetoothLive.Tint.Green => Green,
            BluetoothLive.Tint.Yellow => new SolidColorBrush(Color.FromArgb(255, 230, 200, 60)),
            BluetoothLive.Tint.Orange => Orange,
            _ => _secondary,
        };
        if (detail != null) { _statusDetail.Text = detail; _statusDetail.Foreground = _secondary; }
        else if (live.MemoryHeldElsewhere) { _statusDetail.Text = Bluetooth.MemoryHeldText; _statusDetail.Foreground = Orange; }
        else _statusDetail.Text = "";
        _statusDetail.Visibility = Show(_statusDetail.Text.Length > 0);

        _discoverable.IsOn = draft.Discoverable;
        _connectable.IsOn = draft.Connectable;
        _autoSwitch.IsOn = draft.AutoSwitch;
        _discoverableCard.Visibility = _connectableCard.Visibility =
            Show(draft.Sink && row?.Caps.HasFlag(WirelessSourceCaps.ScanModes) == true);
        _autoSwitchCard.Visibility = Show(draft.Sink && _vm.BluetoothAutoSwitchSupported);
        _discoverableCard.IsEnabled = _connectableCard.IsEnabled = _autoSwitchCard.IsEnabled = !locked;

        // Pairings outlive the sink switch, so the row stays while any are stored.
        _pairedCard.Visibility = Show(draft.Sink || live.Bonds > 0);
        _pairedCard.Description = Bluetooth.PairedText(live.Bonds) + (live.DeviceConnected ? ", one is connected now" : "");
        _forget.IsEnabled = Bluetooth.CanForgetPairings(live.Bonds, locked || stored == null);
        _forgetRing.Visibility = Show(_vm.BluetoothForgetting);

        _errorLine.Text = _vm.BluetoothError ?? "";
        // A refused draft stays unapplied, and the line beside Apply says that instead.
        _errorLine.Visibility = Show(_vm.BluetoothError != null && (dirty || _vm.BluetoothApplyStatus == null));
        _forgottenLine.Visibility = Show(_vm.BluetoothPairingsForgotten);

        if (dirty) { _applyText.Text = "Your changes have not been applied yet"; _applyText.Foreground = _secondary; }
        else if (_vm.BluetoothApplyStatus is { IsError: true } failed) { _applyText.Text = failed.Message; _applyText.Foreground = Red; }
        else if (row is { WriteQueued: true }) { _applyText.Text = Bluetooth.SavingText; _applyText.Foreground = _secondary; }
        else if (_vm.BluetoothApplyStatus is { } done) { _applyText.Text = done.Message; _applyText.Foreground = Green; }
        else _applyText.Text = "";
        _applyRing.Visibility = Show(_vm.BluetoothBusy);
        _revert.IsEnabled = dirty && !_vm.BluetoothBusy;
        _apply.IsEnabled = dirty && !locked && !(held && !draft.Sink);
        _syncing = false;
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private static ToggleSwitch Switch() => new() { OnContent = "On", OffContent = "Off" };

    private TextBlock Caption(string text, double top = 0) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _secondary,
        Margin = new Thickness(2, top, 2, 0),
    };
}
