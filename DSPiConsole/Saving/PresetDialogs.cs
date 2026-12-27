using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DSPiConsole.Saving;

/// <summary>Save Preset and its questions, for any window that offers it.</summary>
internal static class PresetDialogs
{
    /// <summary>Asks first when an automation changed the sound.</summary>
    public static async Task QuickSaveAsync(MainViewModel vm, XamlRoot root)
    {
        if (!vm.IsDeviceConnected || vm.ActivePreset < 0) return;
        string title = vm.GetPresetName(vm.ActivePreset);
        if (vm.AutomaticChangesText() is { } automatic
            && !await ConfirmAsync(vm, root, $"Save \"{title}\"?", automatic, "Save", ContentDialogButton.Primary))
            return;
        if (await SaveAsync(vm, root, ""))
            DeviceRefusal.Show($"Saved \"{title}\"", null, TimeSpan.FromSeconds(3));
    }

    /// <summary>The save itself. When it fails a dialog says so, and adds
    /// <paramref name="aborted"/>: what did not happen then.</summary>
    public static async Task<bool> SaveAsync(MainViewModel vm, XamlRoot root, string aborted)
    {
        byte status = await vm.SavePreset(vm.ActivePreset);
        if (status == PresetResult.Ok) return true;
        await ProblemAsync(vm, root, "Save Failed",
            $"The preset could not be saved ({PresetResult.Describe(status)}). {aborted}".TrimEnd());
        return false;
    }

    /// <summary>Cancel is the default button unless <paramref name="defaultButton"/>
    /// says otherwise. False too when another dialog is open, and when the board
    /// changed meanwhile: the question was about the one before.</summary>
    public static async Task<bool> ConfirmAsync(MainViewModel vm, XamlRoot root, string title, string text, string action,
        ContentDialogButton defaultButton = ContentDialogButton.Close)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Text(text),
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = defaultButton,
            XamlRoot = root,
        };
        if (IsDialogOpen(root)) return false;
        ulong generation = vm.Device.Generation;
        return await dialog.ShowAsync() == ContentDialogResult.Primary && vm.Device.Generation == generation;
    }

    /// <summary>An operation that did not work, or was turned away by another
    /// console's device lock.</summary>
    public static async Task ProblemAsync(MainViewModel vm, XamlRoot root, string title, string text)
    {
        bool locked = vm.Device.LockRefusedRecently;
        // Only one dialog can be open: the status row says it then.
        if (IsDialogOpen(root))
        {
            DeviceRefusal.Show(locked ? $"{LinkLockNotice.LastRefusal}. Nothing was changed." : text, null);
            return;
        }
        await new ContentDialog
        {
            Title = locked ? "Device in use" : title,
            Content = Text(locked ? $"{LinkLockNotice.LastRefusal}. Nothing was changed{LinkLockNotice.RetryHint}." : text),
            CloseButtonText = "OK",
            XamlRoot = root,
        }.ShowAsync();
    }

    public static bool IsDialogOpen(XamlRoot root) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog);

    public static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
