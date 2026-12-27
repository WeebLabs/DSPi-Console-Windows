using System;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Settings.Pages;

/// <summary>What the Wi-Fi page and the Bluetooth page's control section share.</summary>
internal static class WirelessParts
{
    private static readonly Color OrangeColor = Color.FromArgb(255, 240, 160, 60);
    private static readonly Color GreenColor = Color.FromArgb(255, 100, 200, 140);
    public static readonly Brush Orange = new SolidColorBrush(OrangeColor);
    public static readonly Brush Red = new SolidColorBrush(Color.FromArgb(255, 240, 100, 100));
    public static readonly Brush Green = new SolidColorBrush(GreenColor);

    public static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    public static ToggleSwitch Switch() => new() { OnContent = "On", OffContent = "Off" };

    public static ProgressRing Ring(double size = 16) => new()
    {
        Width = size, Height = size, IsActive = true, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
    };

    /// <summary>The state of a control link, beside its switch.</summary>
    public static Border Pill() => new()
    {
        CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
    };

    public static void RenderPill(Border pill, bool live, bool enabled)
    {
        // The switch beside it already says that it is off.
        pill.Visibility = Show(live || enabled);
        var (word, tint) = Wireless.Pill(live, enabled);
        var color = tint switch
        {
            WirelessTint.Green => GreenColor,
            WirelessTint.Orange => OrangeColor,
            _ => Application.Current.Resources["TextFillColorSecondaryBrush"] is SolidColorBrush s ? s.Color : Color.FromArgb(255, 160, 160, 160),
        };
        var text = (TextBlock)pill.Child;
        text.Text = word;
        text.Foreground = new SolidColorBrush(color);
        pill.Background = new SolidColorBrush(Color.FromArgb(38, color.R, color.G, color.B));
    }

    public static TextBlock ErrorLine() => ResultLine(Red);
    public static TextBlock DoneLine() => ResultLine(Green);

    private static TextBlock ResultLine(Brush tint) => new()
    {
        Foreground = tint, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0),
        Visibility = Visibility.Collapsed,
    };

    public static void RenderFailure(MainViewModel vm, TextBlock line, WirelessArea area, string? ssid = null)
    {
        if (vm.WirelessFailure is { } f
            // Read-only pages already say why at the top.
            && !(f.Kind == WirelessErrorKind.NotOverUsb && vm.WirelessReadOnlyReason != null))
        {
            var (text, tooltip, owner) = Wireless.FailureLine(f, vm.WirelessFailureArea, ssid);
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

    public static void RenderDone(MainViewModel vm, TextBlock line, WirelessArea area)
    {
        bool show = vm.WirelessDone is { } d && d.Area == area && !vm.WirelessBusy;
        line.Text = show ? vm.WirelessDone!.Value.Message : "";
        line.Visibility = Show(show);
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception) { return false; }   // another dialog is already open
    }

    /// <summary>Replacing another computer's token locks it out: ask first.</summary>
    public static async Task<bool> ConfirmReplaceKeyAsync(MainViewModel vm, XamlRoot root, WirelessArea area)
    {
        if (await ConfirmAsync(root, Wireless.RegenerateTitle, Wireless.RegenerateMessage, Wireless.RegenerateAction)) return true;
        vm.DeclineWifiTokenReplace(area);
        return false;
    }
}

/// <summary>Reads the device again while it saves or connects
/// (<see cref="Wireless.FollowUp"/>), for as long as the page is in view.</summary>
internal sealed class WirelessFollower
{
    private readonly MainViewModel _vm;
    private readonly FrameworkElement _page;
    private readonly DispatcherTimer _timer = new();
    private int _reads;

    public WirelessFollower(MainViewModel vm, FrameworkElement page)
    {
        _vm = vm;
        _page = page;
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _reads++;
            _ = Task.Run(_vm.FetchWireless);
        };
        page.Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>Books the next read while there is something to wait for. Each
    /// read renders, which books the one after it.</summary>
    public void Update()
    {
        if (_vm.WirelessSnapshot is not { } snap || _vm.WirelessBusy || Wireless.FollowUp(snap) is not { } next)
        {
            _timer.Stop();
            _reads = 0;
            return;
        }
        if (_timer.IsEnabled || _reads >= next.Times || !_page.IsLoaded) return;
        _timer.Interval = next.Every;
        _timer.Start();
    }
}
