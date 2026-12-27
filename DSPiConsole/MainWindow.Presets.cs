using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DSPiConsole;

/// <summary>
/// Saving, loading, copying, clearing and undoing presets. The device says
/// what is unsaved; the list of what changed is this app's own and may be
/// incomplete.
/// </summary>
public sealed partial class MainWindow
{
    // ── Loading ──

    private bool _presetSwitchInProgress;

    private async void OnPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingPresetCombo) return;
        if (PresetComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not int slot) return;
        if (!ViewModel.IsDeviceConnected) return;

        // A second pick while the first one's dialog or load is under way.
        if (_presetSwitchInProgress) { RevertPresetCombo(); return; }
        _presetSwitchInProgress = true;
        try
        {
            if (await ResolveUnsavedSoundAsync("") == UnsavedAction.Cancel) RevertPresetCombo();
            else if (!await LoadPresetReportingAsync(slot)) RevertPresetCombo();
        }
        catch (Exception ex)
        {
            Settings.SettingsWindow.WriteCrashLog("MainWindow.OnPresetSelectionChanged", ex);
            RevertPresetCombo();
        }
        finally
        {
            _presetSwitchInProgress = false;
        }
    }

    private void RevertPresetCombo()
    {
        _isUpdatingPresetCombo = true;
        PresetComboBox.SelectedIndex = ViewModel.ActivePreset >= 0 && ViewModel.ActivePreset < PresetComboBox.Items.Count
            ? ViewModel.ActivePreset : -1;
        _isUpdatingPresetCombo = false;
    }

    private async Task<bool> LoadPresetReportingAsync(int slot)
    {
        byte status = await ViewModel.LoadPreset(slot);
        if (status == PresetResult.Ok) return true;
        await ShowPresetProblemAsync("Load Failed", status == PresetResult.CrcFailure
            ? "The preset is damaged. Nothing was changed."
            : $"The preset could not be loaded ({PresetResult.Describe(status)}).");
        return false;
    }

    // ── Unsaved changes ──

    private async Task<UnsavedAction> ShowUnsavedChangesDialogAsync(string text)
    {
        var dialog = new ContentDialog
        {
            Title = "Unsaved Changes",
            Content = PresetDialogText(text),
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Discard",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => UnsavedAction.Save,
            ContentDialogResult.Secondary => UnsavedAction.Discard,
            _ => UnsavedAction.Cancel,
        };
    }

    /// <summary>Asks about unsaved changes to the sound, if there are any, and
    /// saves them when told to. Cancel also when that save failed, which adds
    /// <paramref name="aborted"/>: what did not happen then.</summary>
    private async Task<UnsavedAction> ResolveUnsavedSoundAsync(string aborted)
    {
        await ViewModel.SettleUnsavedStateAsync();
        if (!ViewModel.PresetsDirty && !ViewModel.HasAutomaticChanges) return UnsavedAction.Discard;
        ulong generation = ViewModel.Device.Generation;
        var action = await ShowUnsavedChangesDialogAsync(ViewModel.UnsavedChangesText());
        // The question was about another board.
        if (ViewModel.Device.Generation != generation) return UnsavedAction.Cancel;
        return action == UnsavedAction.Save && !await SaveActivePresetAsync(aborted) ? UnsavedAction.Cancel : action;
    }

    // ── Saving ──

    private void OnSavePresetClick(object sender, RoutedEventArgs e) => RunPresetAction(async () =>
    {
        if (!ViewModel.IsDeviceConnected) await ShowErrorDialog("Not connected to device");
        else await QuickSavePreset();
    });

    /// <summary>A click's work. It can wait on a slow device while another
    /// dialog opens, and nothing it runs into may take the app down.</summary>
    private static async void RunPresetAction(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { Settings.SettingsWindow.WriteCrashLog("MainWindow.PresetAction", ex); }
    }

    /// <summary>Save Preset. Asks first when an automation changed the sound.</summary>
    private async Task QuickSavePreset()
    {
        if (!ViewModel.IsDeviceConnected || ViewModel.ActivePreset < 0) return;
        string title = ViewModel.GetPresetName(ViewModel.ActivePreset);
        if (ViewModel.AutomaticChangesText() is { } automatic
            && !await ConfirmPresetAsync($"Save \"{title}\"?", automatic, "Save", ContentDialogButton.Primary))
            return;
        if (await SaveActivePresetAsync(""))
            DeviceRefusal.Show($"Saved \"{title}\"", null, TimeSpan.FromSeconds(3));
    }

    /// <summary>The save itself, with a dialog when it fails.</summary>
    private async Task<bool> SaveActivePresetAsync(string aborted)
    {
        byte status = await ViewModel.SavePreset(ViewModel.ActivePreset);
        if (status == PresetResult.Ok) return true;
        await ShowPresetProblemAsync("Save Failed",
            $"The preset could not be saved ({PresetResult.Describe(status)}). {aborted}".TrimEnd());
        return false;
    }

    /// <summary>Save to another slot under a name of its own, and go on from
    /// there. The preset that was active stays as it was last saved.</summary>
    private async Task SavePresetToSlot(int slot)
    {
        bool occupied = ViewModel.IsPresetOccupied(slot);
        var nameBox = NewPresetNameBox(ViewModel.GetPresetName(ViewModel.ActivePreset));
        var panel = new StackPanel { Spacing = 8, Children = { nameBox } };
        void Paragraph(string text)
        {
            var block = PresetDialogText(text);
            block.FontSize = 12;
            block.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            panel.Children.Add(block);
        }
        if (ViewModel.AutomaticChangesText() is { } automatic) Paragraph(automatic);
        if (occupied) Paragraph($"This replaces \"{ViewModel.GetPresetName(slot)}\".");

        var dialog = new ContentDialog
        {
            Title = $"Save to Preset {slot + 1}",
            Content = panel,
            PrimaryButtonText = occupied ? "Replace" : "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        ulong generation = ViewModel.Device.Generation;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || ViewModel.Device.Generation != generation) return;

        string name = nameBox.Text.Trim() is { Length: > 0 } typed ? typed : $"Preset {slot + 1}";
        byte status = await ViewModel.SavePreset(slot, name);
        if (status != PresetResult.Ok)
            await ShowPresetProblemAsync("Save Failed", $"The preset could not be saved ({PresetResult.Describe(status)}).");
    }

    /// <summary>The active preset into another slot; it stays active.</summary>
    private async Task CopyPresetToSlot(int slot)
    {
        int source = ViewModel.ActivePreset;
        if (slot == source || !ViewModel.IsDeviceConnected) return;
        string sourceTitle = ViewModel.GetPresetName(source);
        if (ViewModel.IsPresetOccupied(slot)
            && !await ConfirmPresetAsync($"Replace \"{ViewModel.GetPresetName(slot)}\"?",
                $"Preset {slot + 1} becomes a copy of \"{sourceTitle}\" and keeps its name.", "Replace"))
            return;

        // An automation may have changed the sound since the menu opened. A
        // discard goes back to the saved preset, so that the copy is of that.
        bool unsaved = ViewModel.PresetsDirty || ViewModel.HasAutomaticChanges;
        switch (await ResolveUnsavedSoundAsync("Nothing was copied."))
        {
            case UnsavedAction.Cancel:
            case UnsavedAction.Discard when unsaved && !await LoadPresetReportingAsync(source):
                return;
        }

        byte status = await ViewModel.CopyToPreset(slot);
        if (status == PresetResult.Ok) return;
        // A save makes its slot active, so the copy itself was made.
        if (ViewModel.ActivePreset == slot)
            await ShowPresetProblemAsync($"Preset {slot + 1} Is Now Active",
                $"The copy was made, but \"{sourceTitle}\" could not be loaded again ({PresetResult.Describe(status)}).");
        else
            await ShowPresetProblemAsync("Copy Failed", $"The preset could not be copied ({PresetResult.Describe(status)}).");
    }

    // ── Undo ──

    private void OnUndoPresetClick(object sender, RoutedEventArgs e) => RunPresetAction(UndoPresetAsync);

    private async Task UndoPresetAsync()
    {
        if (!ViewModel.IsDeviceConnected || ViewModel.OfferedPresetUndo is not { } undo) return;
        string text = undo.IsSave
            ? "The preset goes back to what it was before that save, or to empty if that was its first. The version saved then is lost."
            : "The preset comes back with its name, as it was before you cleared it.";
        if (undo.Slot == ViewModel.ActivePreset)
            text += ViewModel.PresetsDirty
                ? " An earlier version is loaded at once, so your unsaved changes are lost too."
                : " An earlier version is loaded at once.";
        if (!await ConfirmPresetAsync(
                undo.IsSave ? $"Undo the last save of \"{ViewModel.GetPresetName(undo.Slot)}\"?" : $"Bring back preset {undo.Slot + 1}?",
                text, undo.IsSave ? "Undo Save" : "Bring Back", ContentDialogButton.Primary))
            return;

        switch (await ViewModel.UndoPresetChange(undo))
        {
            case PresetUndoResult.Superseded:
                await ShowPresetProblemAsync("Nothing Was Undone",
                    "Another preset was saved or cleared in the meantime. Open the menu again to undo that instead.");
                break;
            case PresetUndoResult.Failed:
                await ShowPresetProblemAsync("Undo Failed", "The device did not bring the earlier version back.");
                break;
        }
    }

    // ── Going back ──

    private void OnRevertPresetClick(object sender, RoutedEventArgs e) => RunPresetAction(RevertPresetAsync);

    private async Task RevertPresetAsync()
    {
        if (!ViewModel.IsDeviceConnected)
        {
            await ShowErrorDialog("Not connected to device");
            return;
        }
        string text = "Go back to the preset as it was last saved?\n\n"
            + (ViewModel.ActivePresetRecall.HasFlag(PresetRecall.Wiring)
                ? "Changes to the sound and to this preset's own wiring since then will be lost. Other device settings stay as they are."
                : "Changes to the sound since then will be lost. Device settings stay as they are.");
        if (ViewModel.GetChangeSummary() is { } summary) text += $"\n\nUnsaved changes:\n{summary}";
        if (await ConfirmPresetAsync("Revert to Saved", text, "Revert", ContentDialogButton.Primary))
            await LoadPresetReportingAsync(ViewModel.ActivePreset);
    }

    private void OnResetSoundClick(object sender, RoutedEventArgs e) => RunPresetAction(ResetSoundAsync);

    private async Task ResetSoundAsync()
    {
        if (!await ConfirmPresetAsync("Reset Sound",
                "Reset filters, mixer and effects to their defaults?\n\nYour saved presets stay as they are until you use "
                + "Save Preset. Pins, controls and other device settings are not changed.", "Reset"))
            return;
        if (!ViewModel.IsDeviceConnected)
            await ShowErrorDialog("Not connected to device");
        else if (!ViewModel.CanResetSound)
            await ShowErrorDialog(Core.Models.Wireless.WiredOnlyHelp);
        else if (await ViewModel.ResetSound() == FlashResult.Ok)
            DeviceRefusal.Show("The sound was reset", null, TimeSpan.FromSeconds(3));
        else
            await ShowErrorDialog("The sound could not be reset.");
    }

    private async Task ClearActivePresetAsync()
    {
        int slot = ViewModel.ActivePreset;
        if (!await ConfirmPresetAsync("Clear Preset?",
                $"Clear \"{ViewModel.GetPresetName(slot)}\" and return it to the default sound? You can bring it back with Undo "
                + "until you save or clear another preset.", "Clear"))
            return;
        byte status = await ViewModel.DeletePreset(slot);
        if (status != PresetResult.Ok)
            await ShowPresetProblemAsync("Clear Failed", $"The preset could not be cleared ({PresetResult.Describe(status)}).");
    }

    private async Task ClearAllPresetsAsync()
    {
        if (!await ConfirmPresetAsync("Clear All Presets?",
                "This clears every preset and its name. Only the last one can be brought back with Undo.", "Clear All"))
            return;
        byte status = await ViewModel.ClearAllPresets();
        if (status != PresetResult.Ok)
            await ShowPresetProblemAsync("Clear Failed", $"Not every preset could be cleared ({PresetResult.Describe(status)}).");
    }

    // ── The preset box's menu ──

    private void OnPresetComboRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!ViewModel.IsDeviceConnected) return;
        int active = ViewModel.ActivePreset;
        var flyout = new MenuFlyout();
        MenuFlyoutItem Add(string text, string glyph, RoutedEventHandler click)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += click;
            flyout.Items.Add(item);
            return item;
        }

        Add("Save", "\uE74E", (_, _) => RunPresetAction(QuickSavePreset));
        if (ViewModel.OfferedPresetUndo is { } undo) Add(undo.Title, "\uE7A7", OnUndoPresetClick);
        flyout.Items.Add(new MenuFlyoutSeparator());

        Add("Rename…", "\uE8AC", (_, _) => RunPresetAction(() => ShowRenamePresetDialog(active)));
        Add("Set as Default", "\uE735", (_, _) => RunPresetAction(() => ViewModel.SetPresetStartup(0, (byte)active)))
            .IsEnabled = ViewModel.PresetStartupMode != 0 || ViewModel.PresetDefaultSlot != active;

        // With unsaved changes the live sound can go to another slot under its
        // own name, leaving this preset as it was saved; otherwise the preset
        // is copied and stays active. The label the user saw decides.
        bool dirty = ViewModel.PresetsDirty;
        var copyTo = new MenuFlyoutSubItem { Text = dirty ? "Save to" : "Copy to", Icon = new FontIcon { Glyph = "\uE8C8" } };
        for (int i = 0; i < MainViewModel.PresetSlotCount; i++)
        {
            if (i == active) continue;
            int slot = i;
            var item = new MenuFlyoutItem
            {
                Text = ViewModel.IsPresetOccupied(slot) ? $"{slot + 1}: {ViewModel.GetPresetName(slot)}" : $"{slot + 1}: Empty",
            };
            item.Click += (_, _) => RunPresetAction(() => dirty ? SavePresetToSlot(slot) : CopyPresetToSlot(slot));
            copyTo.Items.Add(item);
        }
        flyout.Items.Add(copyTo);

        if (ViewModel.IsPresetOccupied(active))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            Add("Reload", "\uE72C", (_, _) => RunPresetAction(() => LoadPresetReportingAsync(active)));
            Add($"Clear \"{ViewModel.GetPresetName(active)}\"…", "\uE74D", (_, _) => RunPresetAction(ClearActivePresetAsync));
        }
        if (ViewModel.PresetOccupiedMask != 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            Add("Clear All Slots…", "\uE750", (_, _) => RunPresetAction(ClearAllPresetsAsync));
        }

        flyout.ShowAt(PresetComboBox, new FlyoutShowOptions { Position = e.GetPosition(PresetComboBox) });
    }

    private async Task ShowRenamePresetDialog(int slot)
    {
        var nameBox = NewPresetNameBox(ViewModel.GetPresetName(slot));
        var dialog = new ContentDialog
        {
            Title = "Rename Preset",
            Content = nameBox,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        ulong generation = ViewModel.Device.Generation;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || ViewModel.Device.Generation != generation) return;
        if (nameBox.Text.Trim() is { Length: > 0 } name && !await ViewModel.RenamePreset(slot, name))
            await ShowErrorDialog("The preset could not be renamed.");
    }

    // ── Quitting ──

    /// <summary>What is not saved yet, before the app closes. True to close.</summary>
    private async Task<bool> ConfirmQuitUnsavedAsync()
    {
        switch (await ShowUnsavedOnQuitAsync())
        {
            case UnsavedAction.Cancel: return false;
            // Saving a preset stores the waiting device settings too.
            case UnsavedAction.Save: return true;
        }
        if (!ViewModel.IsDeviceConnected || !ViewModel.DeviceWaitsForSilence) return true;

        // Stored without this app, so this only offers not to wait.
        var dialog = new ContentDialog
        {
            Title = "Some settings are not saved yet",
            Content = PresetDialogText("The device saves them by itself when the audio stops, as long as it stays switched on.\n\n"
                                       + "Save Now mutes the audio for a moment."),
            PrimaryButtonText = "Quit",
            SecondaryButtonText = "Save Now and Quit",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary) await Task.Run(() => ViewModel.Device.SaveNow());
        return result != ContentDialogResult.None;
    }

    private async Task<UnsavedAction> ShowUnsavedOnQuitAsync()
    {
        // Changes an automation made are not worth a question here.
        if (!ViewModel.PresetsDirty) return UnsavedAction.Discard;
        var action = await ShowUnsavedChangesDialogAsync(ViewModel.UnsavedChangesText());
        if (action != UnsavedAction.Save) return action;
        byte status = await ViewModel.SavePreset(ViewModel.ActivePreset);
        if (status == PresetResult.Ok) return UnsavedAction.Save;
        return await ConfirmPresetAsync("Save Failed",
            $"The preset could not be saved ({PresetResult.Describe(status)}). Quit anyway?", "Quit")
            ? UnsavedAction.Discard : UnsavedAction.Cancel;
    }

    // ── Dialogs ──

    private static TextBlock PresetDialogText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static TextBox NewPresetNameBox(string name)
    {
        var box = new TextBox { Text = name, MaxLength = 31 };
        box.SelectAll();
        return box;
    }

    /// <summary>Cancel is the default button unless <paramref name="defaultButton"/> says otherwise.</summary>
    private async Task<bool> ConfirmPresetAsync(string title, string text, string action,
        ContentDialogButton defaultButton = ContentDialogButton.Close)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = PresetDialogText(text),
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = defaultButton,
            XamlRoot = Content.XamlRoot,
        };
        if (IsContentDialogOpen()) return false;
        // The answer is about the board that was connected when it was asked.
        ulong generation = ViewModel.Device.Generation;
        return await dialog.ShowAsync() == ContentDialogResult.Primary && ViewModel.Device.Generation == generation;
    }

    /// <summary>An operation that did not work, or was turned away by another
    /// console's device lock.</summary>
    private async Task ShowPresetProblemAsync(string title, string text)
    {
        if (ViewModel.Device.LockRefusedRecently)
        {
            await ShowErrorDialog(text);
            return;
        }
        // Only one dialog can be open: the status row says it then.
        if (IsContentDialogOpen())
        {
            DeviceRefusal.Show(text, null);
            return;
        }
        var dialog = new ContentDialog
        {
            Title = title,
            Content = PresetDialogText(text),
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }
}
