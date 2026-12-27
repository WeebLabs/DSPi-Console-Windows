using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Settings › Connectivity › Wi-Fi: the device's Wi-Fi network, Wi-Fi and Bluetooth control
/// and the wireless reset, on radio builds (firmware 1.1.7). Port of the macOS
/// Console's WirelessSettingsView (Mac 34ebb84..5b3fab0); shape and copy from
/// Mac Documentation/wifi_device_ux_shape.md sections 2.1 and 3. The Bluetooth
/// input is on Settings › Connectivity › Bluetooth; the reset here clears it too. Every
/// control acts at once over local USB, confirming the destructive ones.
/// Refreshes in place.
/// </summary>
public sealed class ControlWirelessPage : ISettingsPage
{
    public string Id => "control.wireless";
    public string Title => Wireless.PageTitle;
    public SettingsCategory Category => SettingsCategory.Connectivity;
    public string IconGlyph => ""; // Wifi
    public int Order => 10;
    public bool CanUndo => false;
    public bool IsAvailable(MainViewModel vm) => vm.WirelessSupported;
    public UIElement BuildContent(MainViewModel vm) => new WirelessPanel(vm);
}

internal sealed class WirelessPanel : UserControl
{
    private readonly MainViewModel _vm;
    private readonly Brush _secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    private static readonly Color OrangeColor = Color.FromArgb(255, 240, 160, 60);
    private static readonly Color RedColor = Color.FromArgb(255, 240, 100, 100);
    private static readonly Color GreenColor = Color.FromArgb(255, 100, 200, 140);
    private static readonly Brush Orange = new SolidColorBrush(OrangeColor);
    private static readonly Brush Red = new SolidColorBrush(RedColor);
    private static readonly Brush Green = new SolidColorBrush(GreenColor);
    private static readonly FontFamily Numbers = new("Cascadia Code, Consolas");

    private readonly Border _banner;
    private readonly TextBlock _bannerText;

    // Wi-Fi Network
    private readonly ProgressRing _networkRing = Ring();
    private readonly TextBlock _radioAbsent;
    private readonly SettingsCard _networkCard, _addressCard, _countryCard, _joinCard;
    private readonly ProgressRing _joiningRing = Ring(12);
    private readonly TextBlock _networkDetail;
    private readonly TextBlock _ssidText = new() { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextWrapping = TextWrapping.Wrap };
    private readonly Button _networkButton = new();
    private readonly TextBlock _addressText = new() { IsTextSelectionEnabled = true, FontFamily = Numbers, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _countryText = new() { VerticalAlignment = VerticalAlignment.Center }, _countryDetail;
    private readonly ToggleSwitch _join = Switch();
    private readonly TextBlock _networkError;
    private readonly StackPanel _networkSection = new() { Spacing = 4 };

    // Wi-Fi Control
    private readonly ProgressRing _controlRing = Ring();
    private readonly SettingsCard _controlCard, _bluetoothCard, _openCard, _tokenCard, _portCard;
    private readonly TextBlock _controlWarning;
    private readonly Border _pill = Pill(), _bluetoothPill = Pill();
    private readonly ToggleSwitch _control = Switch(), _bluetooth = Switch(), _open = Switch();
    // Why this PC can't use its Bluetooth, under the switch that asks for it.
    private readonly StackPanel _pcBluetooth = new() { Spacing = 2, Margin = new Thickness(2, 0, 2, 0) };
    private readonly TextBlock _pcBluetoothText;
    private readonly HyperlinkButton _pcBluetoothSettings = new() { Content = "Open Windows Bluetooth settings", FontSize = 12, Padding = new Thickness(6, 2, 6, 3) };
    private readonly TextBlock _controlHeader;
    private readonly TextBlock _openCaption, _tokenText, _portText;
    private readonly Button _tokenButton = new();
    private readonly TextBlock _controlError, _controlDone;
    private readonly StackPanel _controlSection = new() { Spacing = 4 };

    // Reset
    private readonly SettingsCard _resetCard;
    private readonly Button _reset = new() { Content = Wireless.ResetButton };
    private readonly ProgressRing _resetRing = Ring();
    private readonly TextBlock _resetError, _resetDone;

    private bool _syncing;

    // Reads the device again while it saves or connects (Wireless.FollowUp).
    private readonly DispatcherTimer _follow = new();
    private int _followed;

    public WirelessPanel(MainViewModel vm)
    {
        _vm = vm;

        _bannerText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var bannerRow = LeadRow(new FontIcon { Glyph = "", FontSize = 14, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }, _bannerText, 10);
        _banner = new Border
        {
            Child = bannerRow, Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(4),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8),
        };

        // ── Wi-Fi Network ──
        _radioAbsent = Caption(Wireless.RadioAbsentText);
        _networkDetail = Caption("");
        var detail = LeadRow(_joiningRing, _networkDetail, 6);
        var networkControl = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _ssidText.Foreground = _secondary;
        networkControl.Children.Add(_ssidText);
        networkControl.Children.Add(_networkButton);
        _networkCard = new SettingsCard
        {
            Header = "Wi-Fi network the device uses", Description = detail, HeaderIcon = new FontIcon { Glyph = "" }, Content = networkControl,
        };
        _addressText.Foreground = _secondary;
        _addressCard = new SettingsCard
        {
            Header = "The device's IP address on this network", HeaderIcon = new FontIcon { Glyph = "" }, Content = _addressText,
        };
        _countryDetail = Caption("");
        _countryText.Foreground = _secondary;
        _countryCard = new SettingsCard
        {
            Header = "Country that sets the Wi-Fi channels", Description = _countryDetail, HeaderIcon = new FontIcon { Glyph = "\uE774" }, Content = _countryText,
        };
        _joinCard = new SettingsCard
        {
            Header = Wireless.JoinSwitchTitle, Description = Wireless.JoinSwitchDetail,
            HeaderIcon = new FontIcon { Glyph = "" }, Content = _join,
        };
        _networkError = ErrorLine();
        _networkSection.Children.Add(_networkCard);
        _networkSection.Children.Add(_addressCard);
        _networkSection.Children.Add(_countryCard);
        _networkSection.Children.Add(_joinCard);
        _networkSection.Children.Add(_networkError);

        // ── Wi-Fi Control ──
        _controlWarning = new TextBlock { Text = Wireless.ControlInactiveUntilJoined, Foreground = Orange, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var controlText = new StackPanel { Spacing = 2 };
        controlText.Children.Add(Caption(Wireless.ControlDetail));
        controlText.Children.Add(_controlWarning);
        var controlContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        controlContent.Children.Add(_pill);
        controlContent.Children.Add(_control);
        _controlCard = new SettingsCard
        {
            Header = Wireless.ControlTitle, Description = controlText, HeaderIcon = new FontIcon { Glyph = "" }, Content = controlContent,
        };
        var bluetoothContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        bluetoothContent.Children.Add(_bluetoothPill);
        bluetoothContent.Children.Add(_bluetooth);
        _bluetoothCard = new SettingsCard
        {
            Header = Wireless.BluetoothControlTitle, Description = Caption(Wireless.BluetoothControlDetail),
            HeaderIcon = new FontIcon { Glyph = "\uE702" }, Content = bluetoothContent,
        };
        // Beside its pill, a switch no longer takes its card's name by itself.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_control, Wireless.ControlTitle);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bluetooth, Wireless.BluetoothControlTitle);
        _pcBluetoothText = Caption("");
        _pcBluetoothText.VerticalAlignment = VerticalAlignment.Center;
        _pcBluetooth.Children.Add(_pcBluetoothText);
        _pcBluetooth.Children.Add(_pcBluetoothSettings);
        _openCaption = Caption("");
        _openCard = new SettingsCard
        {
            Description = _openCaption, HeaderIcon = new FontIcon { Glyph = "" }, Content = _open,
        };
        _tokenText = Caption("");
        _tokenCard = new SettingsCard
        {
            Header = Wireless.TokenTitle, Description = _tokenText, HeaderIcon = new FontIcon { Glyph = "" }, Content = _tokenButton,
        };
        _portText = new TextBlock { FontFamily = Numbers, Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center };
        _portCard = new SettingsCard
        {
            Header = Wireless.PortTitle, Description = Wireless.PortDetail, HeaderIcon = new FontIcon { Glyph = "" }, Content = _portText,
        };
        _controlError = ErrorLine();
        _controlDone = DoneLine();
        _controlSection.Children.Add(_controlCard);
        _controlSection.Children.Add(_bluetoothCard);
        _controlSection.Children.Add(_pcBluetooth);
        _controlSection.Children.Add(_openCard);
        _controlSection.Children.Add(_tokenCard);
        _controlSection.Children.Add(_portCard);
        _controlSection.Children.Add(_controlError);
        _controlSection.Children.Add(_controlDone);

        // ── Reset ──
        var resetBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        resetBox.Children.Add(_resetRing);
        resetBox.Children.Add(_reset);
        _resetCard = new SettingsCard
        {
            Header = Wireless.ResetTitle, Description = Caption(Wireless.ResetDetail),
            HeaderIcon = new FontIcon { Glyph = "" }, Content = resetBox, Margin = new Thickness(0, 12, 0, 0),
        };
        _resetError = ErrorLine();
        _resetDone = DoneLine();

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(_banner);
        root.Children.Add(SectionHeader(Wireless.NetworkSection, "", _networkRing, out _));
        root.Children.Add(_radioAbsent);
        root.Children.Add(_networkSection);
        root.Children.Add(SectionHeader("", "", _controlRing, out _controlHeader, top: 12));
        root.Children.Add(_controlSection);
        root.Children.Add(_resetCard);
        root.Children.Add(_resetError);
        root.Children.Add(_resetDone);
        root.Children.Add(Caption(Wireless.Footer, top: 12));
        Content = root;

        _networkButton.Click += async (_, _) => await ShowJoinDialogAsync();
        _join.Toggled += (_, _) => { if (!_syncing) _ = _vm.SetWifiJoinEnabledAsync(_join.IsOn); };
        _control.Toggled += async (_, _) => { if (!_syncing) await ControlToggledAsync(_control.IsOn); };
        _bluetooth.Toggled += async (_, _) => { if (!_syncing) await BluetoothToggledAsync(_bluetooth.IsOn); };
        _pcBluetoothSettings.Click += async (_, _) => await Windows.System.Launcher.LaunchUriAsync(new Uri(
            _vm.PcBluetooth == BleAvailability.Denied ? "ms-settings:privacy-radios" : "ms-settings:bluetooth"));
        _open.Toggled += async (_, _) => { if (!_syncing) await OpenToggledAsync(_open.IsOn); };
        _tokenButton.Click += async (_, _) => await TokenClickedAsync();
        _reset.Click += async (_, _) => await ConfirmResetAsync();

        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            Render();
            _vm.RefreshPcBluetooth();
            _ = Task.Run(() => _vm.FetchWireless());
        };
        Unloaded += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmChanged;
            _follow.Stop();
        };
        _follow.Tick += (_, _) =>
        {
            _follow.Stop();
            _followed++;
            _ = Task.Run(() => _vm.FetchWireless());
        };
    }

    /// <summary>Books the next read while there is something to wait for. Each
    /// read renders, which books the one after it.</summary>
    private void Follow(RadioSnapshot? snap)
    {
        if (snap == null || _vm.WirelessBusy || Wireless.FollowUp(snap) is not { } next)
        {
            _follow.Stop();
            _followed = 0;
            return;
        }
        if (_follow.IsEnabled || _followed >= next.Times || !IsLoaded) return;
        _follow.Interval = next.Every;
        _follow.Start();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case MainViewModel.WirelessProperty:
            case MainViewModel.BluetoothProperty:   // a pairing reset locks this page too
            case nameof(MainViewModel.IsDeviceConnected):
            case nameof(MainViewModel.WirelessSupported):
                DispatcherQueue.TryEnqueue(Render);
                break;
        }
    }

    // ── Actions ──

    private async Task ControlToggledAsync(bool on)
    {
        if (!on) await _vm.DisableWifiControlAsync();
        else if (_vm.WirelessSnapshot?.TokenState != WifiTokenState.SetByAnotherComputer) await _vm.EnableWifiControlAsync();
        else if (await ConfirmReplaceTokenAsync()) await _vm.EnableWifiControlAsync(allowReplace: true);
    }

    private async Task BluetoothToggledAsync(bool on)
    {
        if (!on) await _vm.DisableBluetoothControlAsync();
        // Open mode needs no token, so another computer's can stay.
        else if (_vm.WirelessSnapshot is not { TokenState: WifiTokenState.SetByAnotherComputer, OpenMode: false }) await _vm.EnableBluetoothControlAsync();
        else if (await ConfirmReplaceTokenAsync()) await _vm.EnableBluetoothControlAsync(allowReplace: true);
    }

    /// <summary>Replacing another computer's token locks it out: ask first.</summary>
    private async Task<bool> ConfirmReplaceTokenAsync()
    {
        if (await ConfirmAsync(Wireless.RegenerateTitle, Wireless.RegenerateMessage, Wireless.RegenerateAction)) return true;
        _vm.DeclineWifiTokenReplace();
        Render();
        return false;
    }

    private async Task OpenToggledAsync(bool on)
    {
        // Turning it on asks first; turning it off does not.
        if (!on) { await _vm.SetWifiOpenModeAsync(false); return; }
        var copy = OpenModeText(_vm.WirelessSnapshot);
        if (await ConfirmAsync(copy.AlertTitle, copy.AlertMessage, Wireless.OpenModeAlertAction))
            await _vm.SetWifiOpenModeAsync(true);
        else Render();
    }

    private static Wireless.OpenModeCopy OpenModeText(RadioSnapshot? snap) =>
        Wireless.OpenModeText(snap?.ControlEnabled == true, snap?.BluetoothControlEnabled == true);

    private async Task TokenClickedAsync()
    {
        if (_vm.WirelessSnapshot is not { } snap) return;
        // With no token set there is nothing to replace, so no question.
        if (snap.TokenState == WifiTokenState.NotSet
            || await ConfirmAsync(Wireless.RegenerateTitle, Wireless.RegenerateMessage, Wireless.RegenerateAction))
            await _vm.RegenerateWifiTokenAsync();
    }

    /// <summary>Reaching the device over Bluetooth proves it, without a read.</summary>
    private bool HasBluetoothControl => _vm.WirelessSnapshot?.BluetoothControlSupported == true || _vm.IsOverBluetooth;

    private async Task ConfirmResetAsync()
    {
        if (await ConfirmAsync(Wireless.ResetAlertTitle, Wireless.ResetAlertMessage(HasBluetoothControl), Wireless.ResetAlertAction))
            await _vm.ResetWirelessSettingsAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception) { return false; }   // another dialog is already open
    }

    private async Task ShowJoinDialogAsync()
    {
        var snap = _vm.WirelessSnapshot;
        var dialog = new WirelessJoinDialog(_vm, snap?.Ssid ?? _vm.WirelessJoinSsid ?? "", canForget: snap?.Ssid != null)
        {
            XamlRoot = XamlRoot,
        };
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception) { return; }
        if (result == ContentDialogResult.Secondary) await _vm.ForgetWifiNetworkAsync();
    }

    // ── Render ──

    /// <summary>Everything from the view model, in place. UI thread.</summary>
    private void Render()
    {
        _syncing = true;
        var snap = _vm.WirelessSnapshot;
        var reason = _vm.WirelessReadOnlyReason;
        bool readOnly = reason != null;
        bool locked = _vm.WirelessLocked;
        // Nothing read yet, but the link itself proves control over it is on.
        bool reachedOverBluetooth = snap == null && _vm.IsOverBluetooth;
        bool reachedOverWifi = snap == null && _vm.WirelessReachedOverWifi && !reachedOverBluetooth;
        var action = _vm.WirelessAction;
        bool absent = _vm.WirelessRadioAbsent;

        _banner.Visibility = Show(readOnly);
        _bannerText.Text = reason ?? "";

        _radioAbsent.Visibility = Show(absent);
        _networkSection.Visibility = _controlSection.Visibility = _resetCard.Visibility = Show(!absent);
        _networkRing.Visibility = Show(action is MainViewModel.WirelessActivity.Joining or MainViewModel.WirelessActivity.ForgettingNetwork
                                           or MainViewModel.WirelessActivity.ChangingJoinSwitch
                                       || (snap == null && !absent && _vm.WirelessSupported && !reachedOverWifi && !reachedOverBluetooth));
        _controlRing.Visibility = Show(action is MainViewModel.WirelessActivity.EnablingControl
                                           or MainViewModel.WirelessActivity.DisablingControl
                                           or MainViewModel.WirelessActivity.EnablingBluetooth
                                           or MainViewModel.WirelessActivity.DisablingBluetooth
                                           or MainViewModel.WirelessActivity.ChangingOpenMode);
        _controlHeader.Text = Wireless.ControlSection(HasBluetoothControl);

        // Network
        var ssidForLines = _vm.WirelessJoinSsid ?? snap?.Ssid;
        _joiningRing.Visibility = Show(_vm.WirelessJoinStage != null);
        if (_vm.WirelessJoinStage is { } stage)
        {
            _networkDetail.Text = Wireless.JoiningText(stage, ssidForLines);
            _networkDetail.Foreground = _secondary;
        }
        else if (reachedOverWifi) { _networkDetail.Text = Wireless.ConnectedOverWifi; _networkDetail.Foreground = _secondary; }
        else if (snap != null)
        {
            var (text, tint) = Wireless.NetworkStatus(snap);
            _networkDetail.Text = text;
            _networkDetail.Foreground = Tint(tint);
        }
        else { _networkDetail.Text = reachedOverBluetooth ? "" : Wireless.NoNetwork; _networkDetail.Foreground = _secondary; }
        _ssidText.Text = snap?.Ssid ?? "";
        _ssidText.Visibility = Show(snap?.Ssid != null);
        _networkButton.Content = Wireless.NetworkButton(snap?.Ssid, reachedOverWifi);
        _networkButton.IsEnabled = !locked;
        var address = snap?.IpAddress ?? (_vm.WirelessReachedOverWifi ? _vm.WifiLinkHost : null);
        _addressText.Text = address ?? "";
        _addressCard.Visibility = Show(address != null);
        var country = snap?.Country;
        _countryCard.Visibility = Show(country != null);
        _countryText.Text = country?.Text ?? "";
        _countryDetail.Text = country?.Refused == true ? Wireless.CountryRefusedNote : Wireless.CountryCaption;
        _countryDetail.Foreground = country?.Refused == true ? Orange : _secondary;
        _join.IsOn = snap?.WifiEnabled ?? reachedOverWifi;
        // Nothing to connect to yet; kept while off, which is what stops a join.
        _joinCard.Visibility = Show(snap is not { Ssid: null, WifiEnabled: true });
        _joinCard.IsEnabled = !locked && snap != null;
        RenderFailure(_networkError, WirelessArea.Network, ssidForLines);

        // Control
        bool enabled = snap?.ControlEnabled ?? reachedOverWifi;
        bool live = snap?.ControlLive ?? reachedOverWifi;
        RenderPill(_pill, live, enabled);
        var warning = Wireless.ControlWarning(enabled, live, snap?.WifiState ?? WifiJoinState.Off);
        _controlWarning.Visibility = Show(warning != null && snap != null);
        _control.IsOn = enabled;
        _controlCard.IsEnabled = !locked && snap != null;

        bool bluetooth = snap?.BluetoothControlEnabled ?? reachedOverBluetooth;
        _bluetoothCard.Visibility = Show(HasBluetoothControl);
        RenderPill(_bluetoothPill, snap?.BluetoothControlLive ?? reachedOverBluetooth, bluetooth);
        _bluetooth.IsOn = bluetooth;
        _bluetoothCard.IsEnabled = !locked && snap != null;
        var pc = bluetooth ? _vm.PcBluetooth : BleAvailability.Unknown;
        _pcBluetooth.Visibility = Show(pc is BleAvailability.Off or BleAvailability.Denied or BleAvailability.None);
        _pcBluetoothText.Text = pc switch
        {
            BleAvailability.Off => Wireless.PcBluetoothOff,
            BleAvailability.Denied => Wireless.PcBluetoothDenied,
            _ => Wireless.PcBluetoothNone,
        };
        _pcBluetoothText.Foreground = pc == BleAvailability.None ? _secondary : Orange;
        _pcBluetoothSettings.Visibility = Show(pc != BleAvailability.None);

        // One token and one open mode serve both control links.
        bool anyControl = enabled || bluetooth;
        var openCopy = OpenModeText(snap);
        _openCard.Header = openCopy.Title;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_open, (string)_openCard.Header);
        _openCaption.Text = openCopy.Caption;
        _openCard.Visibility = Show(anyControl && snap != null);
        _open.IsOn = snap?.OpenMode == true;
        _openCaption.Foreground = snap?.OpenMode == true ? Orange : _secondary;
        _openCard.IsEnabled = !locked;

        var tokenState = snap?.TokenState ?? (reachedOverWifi || reachedOverBluetooth ? WifiTokenState.SetOnThisPc : WifiTokenState.NotSet);
        var (tokenText, tokenTint) = Wireless.TokenText(tokenState, snap?.OpenMode == true);
        _tokenCard.Visibility = Show(anyControl);
        _tokenText.Text = tokenText;
        _tokenText.Foreground = Tint(tokenTint);
        _tokenButton.Content = Wireless.TokenButton(tokenState);
        _tokenButton.IsEnabled = !locked && snap != null;

        _portCard.Visibility = Show(enabled && snap != null);
        _portText.Text = snap != null ? Wireless.PortText(snap.Port, snap.StoredPort) : "";
        RenderFailure(_controlError, WirelessArea.Control, ssidForLines);
        RenderDone(_controlDone, WirelessArea.Control);

        // Reset
        _resetRing.Visibility = Show(action == MainViewModel.WirelessActivity.Resetting);
        _reset.IsEnabled = !locked && snap != null;
        ToolTipService.SetToolTip(_reset, readOnly ? Wireless.WiredOnlyHelp : null);
        RenderFailure(_resetError, WirelessArea.Reset, ssidForLines);
        RenderDone(_resetDone, WirelessArea.Reset);

        // Over a hub, Wi-Fi or Bluetooth every control is off, with the reason on hover.
        foreach (var card in new[] { _networkCard, _joinCard, _controlCard, _bluetoothCard, _openCard, _tokenCard, _resetCard })
            ToolTipService.SetToolTip(card, readOnly ? Wireless.WiredOnlyHelp : null);
        _syncing = false;
        Follow(snap);
    }

    private void RenderPill(Border pill, bool live, bool enabled)
    {
        // The switch beside it already says that it is off.
        pill.Visibility = Show(live || enabled);
        var (word, tint) = Wireless.Pill(live, enabled);
        var color = tint switch
        {
            WirelessTint.Green => GreenColor,
            WirelessTint.Orange => OrangeColor,
            _ => _secondary is SolidColorBrush s ? s.Color : Color.FromArgb(255, 160, 160, 160),
        };
        var text = (TextBlock)pill.Child;
        text.Text = word;
        text.Foreground = new SolidColorBrush(color);
        pill.Background = new SolidColorBrush(Color.FromArgb(38, color.R, color.G, color.B));
    }

    private void RenderFailure(TextBlock line, WirelessArea area, string? ssid)
    {
        if (_vm.WirelessFailure is { } f
            // Read-only pages already say why in the banner.
            && !(f.Kind == WirelessErrorKind.NotOverUsb && _vm.WirelessReadOnlyReason != null))
        {
            var (text, tooltip, owner) = Wireless.FailureLine(f, _vm.WirelessFailureArea, ssid);
            if (owner == area)
            {
                line.Text = text;
                ToolTipService.SetToolTip(line, tooltip);
                line.Visibility = Visibility.Visible;
                return;
            }
        }
        line.Visibility = Visibility.Collapsed;
    }

    private void RenderDone(TextBlock line, WirelessArea area)
    {
        bool show = _vm.WirelessDone is { } d && d.Area == area && !_vm.WirelessBusy;
        line.Text = show ? _vm.WirelessDone!.Value.Message : "";
        line.Visibility = Show(show);
    }

    private Brush Tint(WirelessTint tint) => tint switch
    {
        WirelessTint.Green => Green,
        WirelessTint.Orange => Orange,
        WirelessTint.Red => Red,
        _ => _secondary,
    };

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private static Border Pill() => new()
    {
        CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
    };

    private static ToggleSwitch Switch() => new() { OnContent = "On", OffContent = "Off" };

    private static ProgressRing Ring(double size = 16) => new()
    {
        Width = size, Height = size, IsActive = true, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
    };

    private FrameworkElement SectionHeader(string title, string glyph, ProgressRing ring, out TextBlock text, double top = 0)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(1, top, 0, 4) };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        text = new TextBlock
        {
            Text = title, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(text);
        row.Children.Add(ring);
        return row;
    }

    /// <summary>A symbol before text that wraps, which a horizontal StackPanel would clip.</summary>
    internal static Grid LeadRow(FrameworkElement lead, FrameworkElement text, double spacing)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lead.Margin = new Thickness(lead.Margin.Left, lead.Margin.Top, spacing, lead.Margin.Bottom);
        Grid.SetColumn(text, 1);
        row.Children.Add(lead);
        row.Children.Add(text);
        return row;
    }

    private static TextBlock ErrorLine() => new()
    {
        Foreground = Red, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0),
        Visibility = Visibility.Collapsed,
    };

    private static TextBlock DoneLine() => new()
    {
        Foreground = Green, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0),
        Visibility = Visibility.Collapsed,
    };

    private TextBlock Caption(string text, double top = 0) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _secondary,
        Margin = new Thickness(2, top, 2, 0),
    };
}

/// <summary>
/// The network dialog. The password lives only in the PasswordBox: passed
/// straight to the device, never stored or prefilled, and cleared when the
/// dialog closes whatever the outcome. Stays open while joining, with the
/// progress line, and closes once the device has joined.
/// </summary>
internal sealed class WirelessJoinDialog : ContentDialog
{
    private readonly MainViewModel _vm;
    private readonly TextBox _name = new() { Header = "Network name", PlaceholderText = "As your phone or router shows it" };
    private readonly PasswordBox _password = new() { Header = "Password" };
    private readonly CheckBox _reveal = new() { Content = "Show password" };
    private readonly ComboBox _security = new() { Header = "Wi-Fi security type", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ProgressRing _ring = new() { Width = 14, Height = 14, IsActive = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private bool _started;

    public WirelessJoinDialog(MainViewModel vm, string initialSsid, bool canForget)
    {
        _vm = vm;
        Title = Wireless.JoinTitle;
        PrimaryButtonText = Wireless.JoinAction;
        CloseButtonText = "Cancel";
        if (canForget) SecondaryButtonText = Wireless.ForgetNetworkAction;
        DefaultButton = ContentDialogButton.Primary;

        foreach (var (_, label) in Wireless.SecurityChoices) _security.Items.Add(label);
        _security.SelectedIndex = 0;
        _name.Text = initialSsid;

        var statusRow = WirelessPanel.LeadRow(_ring, _status, 6);
        statusRow.MinHeight = 18;
        var form = new StackPanel { Spacing = 10, Width = 360 };
        form.Children.Add(_name);
        form.Children.Add(_password);
        form.Children.Add(_reveal);
        form.Children.Add(_security);
        form.Children.Add(statusRow);
        Content = form;

        _name.TextChanged += (_, _) => Validate();
        _password.PasswordChanged += (_, _) => Validate();
        _security.SelectionChanged += (_, _) =>
        {
            _password.IsEnabled = Security != WifiSecurity.Open && !_vm.WirelessBusy;
            Validate();
        };
        _reveal.Checked += (_, _) => _password.PasswordRevealMode = PasswordRevealMode.Visible;
        _reveal.Unchecked += (_, _) => _password.PasswordRevealMode = PasswordRevealMode.Hidden;

        PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;   // stays open until the device has joined
            _ = JoinAsync();
        };
        Opened += (_, _) => { _vm.PropertyChanged += OnVmChanged; Validate(); };
        Closed += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmChanged;
            _password.Password = "";
        };
    }

    private WifiSecurity Security => Wireless.SecurityChoices[Math.Max(0, _security.SelectedIndex)].Value;

    private void Validate()
    {
        IsPrimaryButtonEnabled = !_vm.WirelessBusy && !_vm.WirelessLocked
                                 && Wireless.CanJoin(_name.Text, _password.Password, Security);
        IsSecondaryButtonEnabled = !_vm.WirelessBusy;
    }

    private async Task JoinAsync()
    {
        if (!Wireless.CanJoin(_name.Text, _password.Password, Security) || _vm.WirelessBusy) return;
        _started = true;
        var ssid = _name.Text;
        var password = Security == WifiSecurity.Open ? "" : _password.Password;
        SetInputsEnabled(false);
        await _vm.JoinWifiAsync(ssid, password, Security);
        SetInputsEnabled(true);
        if (_vm.WirelessFailure == null)
        {
            _password.Password = "";
            Hide();
            return;
        }
        Render();
    }

    private void SetInputsEnabled(bool on)
    {
        _name.IsEnabled = _reveal.IsEnabled = _security.IsEnabled = on;
        _password.IsEnabled = on && Security != WifiSecurity.Open;
        Validate();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == MainViewModel.WirelessProperty) DispatcherQueue.TryEnqueue(Render);
    }

    private void Render()
    {
        Validate();
        if (!_started) return;
        if (_vm.WirelessJoinStage is { } stage)
        {
            _ring.Visibility = Visibility.Visible;
            _status.Text = Wireless.JoiningText(stage, _name.Text);
            _status.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        }
        else if (_vm.WirelessFailure is { } f)
        {
            _ring.Visibility = Visibility.Collapsed;
            _status.Text = FailureText(f, _name.Text);
            _status.Foreground = new SolidColorBrush(Color.FromArgb(255, 240, 100, 100));
        }
        else
        {
            _ring.Visibility = Visibility.Collapsed;
            _status.Text = "";
        }
    }

    private static string FailureText(WirelessFailure f, string ssid) => f.Kind switch
    {
        WirelessErrorKind.WrongPassphrase => "The password was not accepted. Check it and try again.",
        WirelessErrorKind.NetworkNotFound => $"{ssid} was not found. Check the name and that the network is in range.",
        WirelessErrorKind.NoAddress => $"Joined {ssid} but the router gave no address. Check that DHCP is on.",
        WirelessErrorKind.JoinFailed => $"Could not join {ssid}.",
        _ => f.UserMessage,
    };
}
