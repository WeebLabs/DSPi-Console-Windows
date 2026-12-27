using DSPiConsole.Core.Models;
using DSPiConsole.Saving;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole;

/// <summary>Erase Device: empties chosen parts of the device, which then restarts.</summary>
public sealed partial class MainWindow
{
    private async void OnEraseDeviceClick(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsDeviceConnected)
        {
            await ShowErrorDialog("Not connected to device");
            return;
        }
        // The dialog can stay open while another device takes this one's place.
        ulong generation = ViewModel.Device.Generation;
        var parts = new List<(CheckBox Box, EraseScope Part)>
        {
            (new CheckBox { Content = "Presets" }, EraseScope.Presets),
            (new CheckBox { Content = "Device settings, with pins and controls" }, EraseScope.DeviceSettings),
        };
        if (ViewModel.Device.Implements(VC.RADIO.WL_SOURCES, get: false))
            parts.Add((new CheckBox { Content = "Wireless settings, with networks and paired devices" }, EraseScope.Wireless));

        var boxes = new StackPanel();
        var dialog = new ContentDialog
        {
            Title = "Erase Device",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    PresetDialogs.Text("Choose what goes back to its defaults. The device restarts afterwards. This cannot be "
                                       + "undone, so make a backup first if you may want something back (Export > Device Backup)."),
                    boxes,
                },
            },
            PrimaryButtonText = "Erase",
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        EraseScope Chosen() => parts.Where(p => p.Box.IsChecked == true).Aggregate(EraseScope.None, (all, p) => all | p.Part);
        foreach (var (box, _) in parts)
        {
            box.Click += (_, _) => dialog.IsPrimaryButtonEnabled = Chosen() != EraseScope.None;
            boxes.Children.Add(box);
        }
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || Chosen() is not (not EraseScope.None and var chosen)) return;

        if (ViewModel.Device.Generation != generation || !ViewModel.IsDeviceConnected)
        {
            await PresetDialogs.ProblemAsync(ViewModel, Content.XamlRoot, "Nothing Was Erased",
                "The device was disconnected or replaced while this dialog was open.");
            return;
        }
        var status = await Task.Run(() => ViewModel.Device.Erase(chosen));
        if (status == Core.Link.LinkStatus.Ok)
            DeviceRefusal.Show("Erased. The device is restarting.", null, TimeSpan.FromSeconds(6));
        else
            await PresetDialogs.ProblemAsync(ViewModel, Content.XamlRoot, "Erase Failed",
                $"Nothing was erased ({new VendorRefusal(VC.STORE.ERASE, 0, status).Reason}).");
    }
}
