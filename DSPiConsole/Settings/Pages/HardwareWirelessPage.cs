using System.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DSPiConsole.Settings.Pages.WirelessParts;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Settings › System › Wireless: the inputs of radio builds, Bluetooth and those
/// over Wi-Fi (AirPlay and VBAN), beside the wired ones. The network, and
/// control over Wi-Fi and Bluetooth, are under Connectivity.
/// </summary>
public sealed class HardwareWirelessPage : ISettingsPage
{
    public string Id => "hardware.wireless";
    public string Title => "Wireless";
    public SettingsCategory Category => SettingsCategory.System;
    public string IconGlyph => ""; // Streaming
    public int Order => 45;
    public bool CanUndo => false;
    public bool IsAvailable(MainViewModel vm) => vm.BluetoothInputSupported || vm.WifiInputsSupported;
    public UIElement BuildContent(MainViewModel vm) => new WirelessInputsPanel(vm);
}

internal sealed class WirelessInputsPanel : UserControl
{
    private readonly MainViewModel _vm;
    private readonly TextBlock _usbOnly;
    private readonly BluetoothInputSection _bluetooth;
    private readonly WifiInputsSection _wifi;

    public WirelessInputsPanel(MainViewModel vm)
    {
        _vm = vm;
        _usbOnly = Caption(Bluetooth.UsbOnlyCaption);
        _bluetooth = new BluetoothInputSection(vm);
        _wifi = new WifiInputsSection(vm);

        var root = new StackPanel { Spacing = 16 };
        root.Children.Add(_usbOnly);
        root.Children.Add(_bluetooth);
        root.Children.Add(_wifi);
        root.Children.Add(Caption(WifiInputs.Footer));
        Content = root;

        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            Render();
        };
        Unloaded += (_, _) => _vm.PropertyChanged -= OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsDeviceConnected):
            case nameof(MainViewModel.BluetoothWritable):
            case nameof(MainViewModel.BluetoothInputSupported):
            case nameof(MainViewModel.WifiInputsSupported):
                DispatcherQueue.TryEnqueue(Render);
                break;
        }
    }

    private void Render()
    {
        _usbOnly.Visibility = Show(_vm.IsDeviceConnected && !_vm.BluetoothWritable);
        // With no device both stay, disabled.
        bool none = !_vm.BluetoothInputSupported && !_vm.WifiInputsSupported;
        _bluetooth.Visibility = Show(_vm.BluetoothInputSupported || none);
        _wifi.Visibility = Show(_vm.WifiInputsSupported || none);
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 0),
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
    };
}
