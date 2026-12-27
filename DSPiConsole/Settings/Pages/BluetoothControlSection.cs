using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DSPiConsole.Settings.Pages.WirelessParts;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Control over Bluetooth LE, on the Bluetooth page. The Mac has the switch
/// beside Wi-Fi control; both use one access key, which stays on the Wi-Fi
/// page. Shown where the firmware has it. Refreshes in place.
/// </summary>
internal sealed class BluetoothControlSection : UserControl
{
    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private readonly ProgressRing _ring = Ring();
    private readonly SettingsCard _card;
    private readonly Border _pill = Pill();
    private readonly ToggleSwitch _switch = Switch();
    // Why this PC can't use its Bluetooth, under the switch that asks for it.
    private readonly StackPanel _pcBluetooth = new() { Spacing = 2, Margin = new Thickness(2, 0, 2, 0) };
    private readonly TextBlock _pcText;
    private readonly HyperlinkButton _pcSettings = Link("Open Windows Bluetooth settings");
    private readonly StackPanel _key = new() { Spacing = 2, Margin = new Thickness(2, 4, 2, 0) };
    private readonly TextBlock _error = ErrorLine(), _done = DoneLine();
    private readonly WirelessFollower _follow;
    private bool _syncing;

    public BluetoothControlSection(MainViewModel vm)
    {
        _vm = vm;
        _follow = new WirelessFollower(vm, this);

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(1, 0, 0, 4) };
        title.Children.Add(new TextBlock { Text = Wireless.BluetoothControlSection, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        title.Children.Add(_ring);

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        content.Children.Add(_pill);
        content.Children.Add(_switch);
        _card = new SettingsCard
        {
            Header = Wireless.BluetoothControlTitle, Description = Caption(Wireless.BluetoothControlDetail),
            HeaderIcon = new FontIcon { Glyph = "" }, Content = content,
        };
        // Beside its pill, a switch no longer takes its card's name by itself.
        AutomationProperties.SetName(_switch, Wireless.BluetoothControlTitle);

        _pcText = Caption("");
        _pcBluetooth.Children.Add(_pcText);
        _pcBluetooth.Children.Add(_pcSettings);

        var openWifi = Link("Open the Wi-Fi page");
        _key.Children.Add(Caption(Wireless.BluetoothKeyNote));
        _key.Children.Add(openWifi);

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(title);
        root.Children.Add(_card);
        root.Children.Add(_pcBluetooth);
        root.Children.Add(_key);
        root.Children.Add(_error);
        root.Children.Add(_done);
        Content = root;

        _switch.Toggled += async (_, _) => { if (!_syncing) await ToggledAsync(_switch.IsOn); };
        _pcSettings.Click += async (_, _) => await Windows.System.Launcher.LaunchUriAsync(new Uri(
            _vm.PcBluetooth == BleAvailability.Denied ? "ms-settings:privacy-radios" : "ms-settings:bluetooth"));
        openWifi.Click += (_, _) => SettingsShell.RequestPage(ControlWirelessPage.PageId);

        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            Render();
            _vm.RefreshPcBluetooth();
            _ = Task.Run(_vm.FetchWireless);
        };
        Unloaded += (_, _) => _vm.PropertyChanged -= OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case MainViewModel.WirelessProperty:
            case MainViewModel.BluetoothProperty:   // a change of the inputs locks this too
            case nameof(MainViewModel.IsDeviceConnected):
                DispatcherQueue.TryEnqueue(Render);
                break;
        }
    }

    private async Task ToggledAsync(bool on)
    {
        if (!on) await _vm.DisableBluetoothControlAsync();
        // Open mode needs no token, so another computer's can stay.
        else if (_vm.WirelessSnapshot is not { TokenState: WifiTokenState.SetByAnotherComputer, OpenMode: false }) await _vm.EnableBluetoothControlAsync();
        else if (await ConfirmReplaceKeyAsync(_vm, XamlRoot, WirelessArea.BluetoothControl)) await _vm.EnableBluetoothControlAsync(allowReplace: true);
        else Render();
    }

    /// <summary>Everything from the view model, in place. UI thread.</summary>
    private void Render()
    {
        _syncing = true;
        var snap = _vm.WirelessSnapshot;
        // Nothing read yet, but the link itself proves that it is on.
        bool reached = snap == null && _vm.IsOverBluetooth;
        bool on = snap?.BluetoothControlEnabled ?? reached;

        _ring.Visibility = Show(_vm.WirelessAction is MainViewModel.WirelessActivity.EnablingBluetooth
            or MainViewModel.WirelessActivity.DisablingBluetooth);
        RenderPill(_pill, snap?.BluetoothControlLive ?? reached, on);
        _switch.IsOn = on;
        _card.IsEnabled = !_vm.WirelessLocked && snap != null;
        ToolTipService.SetToolTip(_card, _vm.WirelessReadOnlyReason);

        var pc = on ? _vm.PcBluetooth : BleAvailability.Unknown;
        _pcBluetooth.Visibility = Show(pc is BleAvailability.Off or BleAvailability.Denied or BleAvailability.None);
        _pcText.Text = pc switch
        {
            BleAvailability.Off => Wireless.PcBluetoothOff,
            BleAvailability.Denied => Wireless.PcBluetoothDenied,
            _ => Wireless.PcBluetoothNone,
        };
        _pcText.Foreground = pc == BleAvailability.None ? _secondary : Orange;
        _pcSettings.Visibility = Show(pc != BleAvailability.None);

        _key.Visibility = Show(on);
        RenderFailure(_vm, _error, WirelessArea.BluetoothControl);
        RenderDone(_vm, _done, WirelessArea.BluetoothControl);
        _syncing = false;
        _follow.Update();
    }

    private static HyperlinkButton Link(string text) => new()
    {
        Content = text, FontSize = 12, Padding = new Thickness(6, 2, 6, 3), Margin = new Thickness(-6, 0, 0, 0),
    };

    private TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _secondary,
    };
}
