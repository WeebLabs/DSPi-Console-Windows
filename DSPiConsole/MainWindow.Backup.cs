using System.Globalization;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;
using DSPiConsole.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DSPiConsole;

/// <summary>
/// Export › Device Backup and Import › Device Backup: everything the device
/// stores, to one file and back (DeviceBackupService). Both runs change the
/// sound and hold the device lock for their whole length, so each one sits
/// behind a modal progress dialog that only the end of the run closes: its
/// Cancel asks the run to stop and the dialog stays until it has, so the
/// device is never left mid-run with nobody watching.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>A backup or restore's dialogs are under way, from the first to
    /// the last.</summary>
    private bool _deviceBackupDialogsOpen;

    /// <summary>A backup or restore is under way: its dialogs are up, or the
    /// run itself holds the device (MainViewModel.DeviceFlowRunning). A second
    /// click, the menu reached again by keyboard between two dialogs, or a
    /// quit, does nothing meanwhile.</summary>
    private bool DeviceBackupRunning => _deviceBackupDialogsOpen || ViewModel.DeviceFlowRunning;

    /// <summary>Called as the main menu opens.</summary>
    private void UpdateDeviceBackupMenuItems()
    {
        bool enabled = ViewModel.IsDeviceConnected && !DeviceBackupRunning;
        ExportBackupMenuItem.IsEnabled = enabled;
        ImportBackupMenuItem.IsEnabled = enabled;
    }

    // ── Export › Device Backup ──

    private async void OnExportBackupClick(object sender, RoutedEventArgs e)
    {
        if (DeviceBackupRunning) return;
        _deviceBackupDialogsOpen = true;
        try
        {
            await ExportDeviceBackupAsync();
        }
        catch (Exception ex)
        {
            await ReportDeviceBackupCrashAsync("MainWindow.ExportDeviceBackup", ex);
        }
        finally
        {
            _deviceBackupDialogsOpen = false;
        }
    }

    private async Task ExportDeviceBackupAsync()
    {
        if (!ViewModel.IsDeviceConnected)
        {
            await ShowErrorDialog("Not connected to device");
            return;
        }

        if (!await ConfirmDeviceBackupAsync()) return;

        // Where to save comes first, so a cancelled picker costs nothing.
        var picker = new FileSavePicker();
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        picker.SuggestedFileName = SuggestedBackupFileName();
        picker.FileTypeChoices.Add("DSPi Device Backup", new List<string> { DeviceBackupService.FileExtension });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        // The picker can leave an empty file behind for a new name. Only a
        // finished backup is written; anything else takes the empty file away.
        bool placeholder = await IsEmptyFileAsync(file);
        bool written = false;
        async Task DiscardPlaceholderAsync()
        {
            if (!placeholder || written) return;
            placeholder = false;
            try
            {
                if (await IsEmptyFileAsync(file)) await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
            catch
            {
                // Best effort: an empty file left behind holds nothing.
            }
        }

        try
        {
            using var cts = new CancellationTokenSource();
            DeviceBackupDocument doc;
            string? putBackProblem = null;
            try
            {
                doc = await RunDeviceBackupWithProgressAsync(
                    "Backing Up Device", "Cancelling, putting the device back...", cts,
                    (progress, ct) => DeviceBackupService.CaptureAsync(ViewModel, progress, ct));
            }
            catch (DeviceBackupNotStartedException ex)
            {
                await DiscardPlaceholderAsync();
                await ShowDeviceBackupMessageAsync("Information", $"The backup did not start: {ex.Message} Nothing was changed.");
                return;
            }
            catch (DeviceBackupException ex) when (ex.Document != null)
            {
                // Every preset was read; only the put-back failed. Still worth keeping.
                doc = ex.Document;
                putBackProblem = ex.Message;
            }
            catch (DeviceBackupException ex) when (ex.LockRefused)
            {
                await DiscardPlaceholderAsync();
                await ShowDeviceBackupMessageAsync("Information",
                    $"{Usb.Transport.LinkLockNotice.LastRefusal}. Nothing was backed up{Usb.Transport.LinkLockNotice.RetryHint}.");
                return;
            }
            catch (DeviceBackupException ex)
            {
                await DiscardPlaceholderAsync();
                await ShowDeviceBackupMessageAsync("Error", ex.Message);
                return;
            }
            catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
            {
                await DiscardPlaceholderAsync();
                // The service adds what could not be put back, if anything.
                const string plain = "The backup was cancelled.";
                string extra = ex.Message.StartsWith(plain + " ", StringComparison.Ordinal)
                    ? $"\n\n{ex.Message[(plain.Length + 1)..]}"
                    : "";
                await ShowDeviceBackupMessageAsync("Information", $"Backup cancelled, nothing was saved.{extra}");
                return;
            }
            catch (Exception ex)
            {
                await DiscardPlaceholderAsync();
                await ShowDeviceBackupMessageAsync("Error", $"The backup could not be completed: {ex.Message}");
                return;
            }

            try
            {
                await FileIO.WriteTextAsync(file, DeviceBackupService.Serialize(doc));
                written = true;
            }
            catch (Exception ex)
            {
                await DiscardPlaceholderAsync();
                await ShowDeviceBackupMessageAsync("Error", $"Failed to write file: {ex.Message}");
                return;
            }

            await ShowDeviceBackupSavedAsync(doc, file.Name, putBackProblem);
        }
        finally
        {
            await DiscardPlaceholderAsync();
        }
    }

    /// <summary>Before anything touches the device: what the backup does to
    /// the sound, and what it can't take.</summary>
    private async Task<bool> ConfirmDeviceBackupAsync()
    {
        var panel = new StackPanel { Spacing = 12 };
        void Paragraph(string text, bool secondary = false)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            if (secondary) block.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            panel.Children.Add(block);
        }

        Paragraph("A device backup saves everything this device stores to one file: every stored preset, "
                  + "the startup preset, the device's names and settings, and its Control Surfaces, "
                  + "control interface and wireless settings.");
        Paragraph("To read the stored presets, the device switches to each one in turn for a moment, so the "
                  + "sound will change briefly while the backup runs. Pause playback or turn the amplifier "
                  + "down first.");
        Paragraph("When it finishes, the preset you are on and any unsaved changes are put back.");
        Paragraph("Not included: the Wi-Fi password and Bluetooth pairings, which cannot be read from the device.",
                  secondary: true);

        var dialog = new ContentDialog
        {
            Title = "Back Up Device",
            Content = panel,
            PrimaryButtonText = "Back Up",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowDeviceBackupSavedAsync(DeviceBackupDocument doc, string fileName, string? putBackProblem)
    {
        var sections = new List<string>();
        if (putBackProblem != null)
            sections.Add($"The backup was saved, but the device may not be back on its previous preset.\n\n{putBackProblem}");
        else
            sections.Add($"Device backup saved to \"{fileName}\".");

        int presets = doc.Presets?.Count ?? 0;
        string count = presets == 1 ? "1 stored preset" : $"{presets} stored presets";
        sections.Add(doc.Live != null
            ? $"{count} backed up, and the unsaved changes you had."
            : $"{count} backed up.");

        var warnings = doc.Meta.Warnings ?? new List<string>();
        if (warnings.Count > 0)
            sections.Add(BulletList("Not everything could be read:", warnings));

        var text = string.Join("\n\n", sections);
        if (putBackProblem == null && warnings.Count == 0)
            await ShowDeviceBackupMessageAsync("Success", text);
        else
            await ShowDeviceBackupDetailsAsync("Information", text);
    }

    // ── Import › Device Backup (restore) ──

    private async void OnImportBackupClick(object sender, RoutedEventArgs e)
    {
        if (DeviceBackupRunning) return;
        _deviceBackupDialogsOpen = true;
        try
        {
            await RestoreDeviceBackupAsync();
        }
        catch (Exception ex)
        {
            await ReportDeviceBackupCrashAsync("MainWindow.RestoreDeviceBackup", ex);
        }
        finally
        {
            _deviceBackupDialogsOpen = false;
        }
    }

    private async Task RestoreDeviceBackupAsync()
    {
        if (!ViewModel.IsDeviceConnected)
        {
            await ShowErrorDialog("Not connected to device");
            return;
        }

        var picker = new FileOpenPicker();
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        picker.FileTypeFilter.Add(DeviceBackupService.FileExtension);
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        DeviceBackupDocument doc;
        try
        {
            var json = await FileIO.ReadTextAsync(file);
            doc = DeviceBackupService.Deserialize(json);
        }
        catch (Exception ex)
        {
            await ShowErrorDialog($"Failed to read file: {ex.Message}");
            return;
        }

        var options = await AskDeviceBackupRestoreOptionsAsync(doc);
        if (options == null) return;

        // Unplugged while the options were up.
        if (!ViewModel.IsDeviceConnected)
        {
            await ShowErrorDialog("Not connected to device");
            return;
        }

        using var cts = new CancellationTokenSource();
        DeviceBackupRestoreReport report;
        try
        {
            report = await RunDeviceBackupWithProgressAsync(
                "Restoring Device Backup", "Cancelling, finishing the current step...", cts,
                (progress, ct) => DeviceBackupService.RestoreAsync(doc, ViewModel, options, progress, ct));
        }
        catch (DeviceBackupNotStartedException ex)
        {
            await ShowDeviceBackupMessageAsync("Information", $"The restore did not start: {ex.Message} Nothing was changed.");
            return;
        }
        catch (Exception ex)
        {
            // RestoreAsync reports device problems rather than throwing; this
            // is anything else, after which nothing is known about the device.
            await ShowDeviceBackupMessageAsync("Error",
                $"The restore stopped partway through: {ex.Message}\n\n" +
                "The device may now hold a mix of its previous settings and the restored ones. " +
                "Reconnect and restore again, or load a stored preset to get back to a known state.");
            return;
        }

        await ShowDeviceBackupRestoreResultAsync(report);
    }

    /// <summary>
    /// Where the backup came from, what restoring it does, and what to
    /// restore. Every part is ticked; a part the file doesn't hold is shown
    /// off and greyed. Restore is not the default button: Enter must not
    /// replace a device's presets.
    /// </summary>
    private async Task<DeviceBackupRestoreOptions?> AskDeviceBackupRestoreOptionsAsync(DeviceBackupDocument doc)
    {
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var panel = new StackPanel { Spacing = 8 };

        var meta = doc.Meta;
        var provenance = new List<string>();
        string? source = !string.IsNullOrWhiteSpace(meta.DeviceName) ? meta.DeviceName!.Trim() : SerialTailName(meta.Serial);
        if (source != null) provenance.Add(source);
        if (!string.IsNullOrWhiteSpace(meta.Platform)) provenance.Add(meta.Platform!);
        if (!string.IsNullOrWhiteSpace(meta.FirmwareVersion)) provenance.Add($"firmware {meta.FirmwareVersion}");
        if (meta.SavedUtc != default) provenance.Add(meta.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = provenance.Count > 0
                ? $"Backup of {string.Join(", ", provenance)}."
                : "A device backup.",
        });

        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Restoring replaces the presets and settings on the connected device with the ones ticked below. "
                   + "The sound will change while it runs, so pause playback or turn the amplifier down first.",
        });

        // A backup from newer firmware or another board still restores; say
        // up front that some of it won't, rather than only in the result.
        // Only when both sides are known: Platform is "" until the device
        // reports in, and "" is not a mismatch worth warning about.
        var reasons = new List<string>();
        if (FirmwareVersion.Parse(meta.FirmwareVersion) is { } backupFirmware
            && ViewModel.DeviceFirmwareVersion is { } deviceFirmware && backupFirmware > deviceFirmware)
            reasons.Add($"was made on firmware {backupFirmware}, newer than the {deviceFirmware} this device runs");
        if (!string.IsNullOrWhiteSpace(meta.Platform) && !string.IsNullOrWhiteSpace(ViewModel.Platform)
            && !string.Equals(meta.Platform, ViewModel.Platform, StringComparison.OrdinalIgnoreCase))
            reasons.Add($"came from an {meta.Platform} board and this one is an {ViewModel.Platform}");
        if (reasons.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"This backup {string.Join(", and ", reasons)}. Settings the connected device does not have "
                       + "will be skipped and listed afterwards.",
                Foreground = secondary,
            });
        }

        // ── What to restore ──
        CheckBox Option(string label, bool available) => new()
        {
            Content = available ? label : $"{label} (not in this backup)",
            IsChecked = available,
            IsEnabled = available,
        };

        int presetCount = doc.Presets?.Count(p => p.Document != null) ?? 0;
        string presetLabel = doc.Presets == null ? "Presets"
            : presetCount == 1 ? "Presets (1 preset)"
            : presetCount == 0 ? "Presets (no stored presets)"
            : $"Presets ({presetCount} presets)";
        // The presets option also carries the startup slot, the persistence
        // modes and the unsaved changes, so it is offered when any of those is in.
        bool presetsAvailable = doc.Presets != null || doc.Directory != null || doc.Live != null;
        var presetsCheck = Option(presetLabel, presetsAvailable);

        // Removal compares against the backup's list, so needs one.
        bool removeAvailable = doc.Presets != null;
        var removeCheck = Option("Remove presets that are not in the backup", removeAvailable);
        removeCheck.Margin = new Thickness(28, 0, 0, 0);

        bool hardwareAvailable = doc.Live != null || doc.Presets?.Any(p => p.Document != null) == true;
        var hardwareCheck = Option("Hardware configuration (pins, clocks, inputs and outputs)", hardwareAvailable);
        var deviceCheck = Option("Device settings (device and input names, output latency)", doc.DeviceSettings != null);
        var surfacesCheck = Option("Control Surfaces", doc.ControlSurfaces != null);
        var interfacesCheck = Option("Control interfaces (UART / I2C)", doc.ControlInterfaces != null);
        var wirelessCheck = Option("Wireless settings", doc.Wireless != null);

        var main = new[] { presetsCheck, hardwareCheck, deviceCheck, surfacesCheck, interfacesCheck, wirelessCheck };

        var optionsPanel = new StackPanel { Spacing = 0, Margin = new Thickness(0, 4, 0, 0) };
        optionsPanel.Children.Add(presetsCheck);
        optionsPanel.Children.Add(removeCheck);
        for (int i = 1; i < main.Length; i++) optionsPanel.Children.Add(main[i]);
        panel.Children.Add(optionsPanel);

        var dialog = new ContentDialog
        {
            Title = "Restore Device Backup",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = DetailsMaxHeight(),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(0, 0, 12, 0),
            },
            PrimaryButtonText = "Restore",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.None,
            XamlRoot = Content.XamlRoot,
        };

        void Refresh()
        {
            removeCheck.IsEnabled = removeAvailable && presetsCheck.IsChecked == true;
            dialog.IsPrimaryButtonEnabled = main.Any(c => c.IsChecked == true);
        }
        foreach (var check in main)
        {
            check.Checked += (_, _) => Refresh();
            check.Unchecked += (_, _) => Refresh();
        }
        Refresh();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        return new DeviceBackupRestoreOptions
        {
            Presets = presetsCheck.IsChecked == true,
            RemovePresetsNotInBackup = presetsCheck.IsChecked == true && removeCheck.IsChecked == true,
            HardwareIo = hardwareCheck.IsChecked == true,
            DeviceSettings = deviceCheck.IsChecked == true,
            ControlSurfaces = surfacesCheck.IsChecked == true,
            ControlInterfaces = interfacesCheck.IsChecked == true,
            Wireless = wirelessCheck.IsChecked == true,
        };
    }

    private async Task ShowDeviceBackupRestoreResultAsync(DeviceBackupRestoreReport report)
    {
        if (report.LockRefused)
        {
            await ShowDeviceBackupMessageAsync("Information",
                $"{Usb.Transport.LinkLockNotice.LastRefusal}. Nothing was restored{Usb.Transport.LinkLockNotice.RetryHint}.");
            return;
        }

        var sections = new List<string>();
        if (report.Cancelled && !report.WroteAnything)
            sections.Add("The restore was cancelled before anything was written. The device is as it was.");
        else if (report.Cancelled)
            sections.Add("The restore was cancelled. The device now holds a mix of restored and previous settings. "
                         + "Restore again to finish, or load a stored preset to get back to a known state.");
        else if (report.AbortReason != null && !report.WroteAnything)
            sections.Add($"{report.AbortReason}\n\nNothing had been written to the device yet.");
        else if (report.AbortReason != null)
            sections.Add($"{report.AbortReason}\n\nThe device may now hold a mix of restored and previous settings. "
                         + "Reconnect and restore again to finish.");
        else if (report.Completed)
            sections.Add("Device backup restored.");

        if (report.PresetsRestored.Count > 0)
            sections.Add(report.PresetsRestored.Count == 1
                ? $"Restored 1 preset: {report.PresetsRestored[0]}."
                : $"Restored {report.PresetsRestored.Count} presets: {string.Join(", ", report.PresetsRestored)}.");
        if (report.PresetsRemoved.Count > 0)
            sections.Add(report.PresetsRemoved.Count == 1
                ? $"Removed 1 preset that was not in the backup: {report.PresetsRemoved[0]}."
                : $"Removed {report.PresetsRemoved.Count} presets that were not in the backup: {string.Join(", ", report.PresetsRemoved)}.");

        var skipped = report.PresetSkips.Concat(report.Skipped).ToList();
        if (skipped.Count > 0) sections.Add(BulletList("Skipped:", skipped));
        if (report.Failed.Count > 0) sections.Add(BulletList("The device did not accept:", report.Failed));
        if (report.Notes.Count > 0) sections.Add(BulletList("Notes:", report.Notes));

        // Anything skipped, refused or cut short isn't a success, so don't
        // put a "Success" heading over it.
        bool clean = report.Completed && !report.HasProblems;
        var text = string.Join("\n\n", sections);
        if (clean && report.Notes.Count == 0)
            await ShowDeviceBackupMessageAsync("Success", text);
        else
            await ShowDeviceBackupDetailsAsync(clean ? "Success" : "Information", text);
    }

    // ── Shared ──

    /// <summary>
    /// Run a backup or restore behind a modal progress dialog. Only the end of
    /// the run closes it: Cancel (or Escape) cancels <paramref name="cts"/>,
    /// says so, and leaves the dialog up until the run has stopped and put
    /// the device back, so a run is never left going unseen. The run starts
    /// only once the dialog is on screen.
    /// </summary>
    private async Task<T> RunDeviceBackupWithProgressAsync<T>(
        string title, string cancellingText, CancellationTokenSource cts,
        Func<IProgress<DeviceBackupProgress>, CancellationToken, Task<T>> work)
    {
        // Only one ContentDialog may be open on the window.
        if (!await WaitForNoDialogAsync(TimeSpan.FromSeconds(3)))
            throw new DeviceBackupNotStartedException("another dialog is open; close it and try again.");

        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Width = 320 };
        var status = new TextBlock { Text = "Starting...", TextWrapping = TextWrapping.Wrap, Width = 320 };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new StackPanel { Spacing = 12, Children = { status, bar } },
            CloseButtonText = "Cancel",
            XamlRoot = Content.XamlRoot,
        };

        bool finished = false, cancelling = false;
        dialog.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            if (cancelling) return;
            cancelling = true;
            status.Text = cancellingText;
            bar.IsIndeterminate = true;
            try { cts.Cancel(); }
            catch (Exception ex) { Settings.SettingsWindow.WriteCrashLog("MainWindow.DeviceBackupCancel", ex); }
            // Nothing more to press; the dialog goes when the run has stopped.
            DispatcherQueue.TryEnqueue(() => { if (!finished) dialog.CloseButtonText = ""; });
        };

        var progress = new Progress<DeviceBackupProgress>(p =>
        {
            if (finished || cancelling) return;
            bar.Value = Math.Clamp(p.Fraction, 0, 1);
            status.Text = p.Status;
        });

        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Opened += (_, _) => opened.TrySetResult();
        Task<ContentDialogResult> shown;
        try
        {
            shown = dialog.ShowAsync().AsTask();
        }
        catch (Exception ex)
        {
            throw new DeviceBackupNotStartedException("its progress window could not be shown (another dialog took its place).", ex);
        }
        if (await Task.WhenAny(opened.Task, shown) != opened.Task)
        {
            // Nothing has run yet, whatever stopped the dialog.
            try { await shown; }
            catch (Exception ex)
            {
                throw new DeviceBackupNotStartedException("its progress window could not be shown (another dialog took its place).", ex);
            }
            throw new DeviceBackupNotStartedException("its progress window closed before it could start.");
        }

        try
        {
            return await work(progress, cts.Token);
        }
        finally
        {
            finished = true;
            dialog.Hide();
            // Only one dialog may be open at a time: let this one go first.
            try { await shown; } catch { }
        }
    }

    /// <summary>The run never began: its progress dialog could not be put up,
    /// so nothing was sent to the device.</summary>
    private sealed class DeviceBackupNotStartedException : Exception
    {
        public DeviceBackupNotStartedException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>A result that can run to dozens of lines: scrolls inside the
    /// dialog rather than growing past the window, and can be selected and
    /// copied.</summary>
    private Task ShowDeviceBackupDetailsAsync(string title, string text) =>
        ShowDeviceBackupDialogAsync(() => new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                MaxHeight = DetailsMaxHeight(),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(0, 0, 12, 0),
            },
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot,
        });

    /// <summary>A short result, as ShowInfoDialog and its siblings show one,
    /// but never lost to another dialog (ShowDeviceBackupDialogAsync).</summary>
    private Task ShowDeviceBackupMessageAsync(string title, string text) =>
        ShowDeviceBackupDialogAsync(() => new ContentDialog
        {
            Title = title,
            Content = text,
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot,
        });

    /// <summary>
    /// Show the outcome of a run that has changed the device. Only one dialog
    /// may be open on the window, and another (an update offer, a link notice)
    /// can take the slot as the progress dialog goes; ShowAsync then throws.
    /// The outcome matters too much to drop, so wait for the other dialog to
    /// close and try again.
    /// </summary>
    private async Task ShowDeviceBackupDialogAsync(Func<ContentDialog> make)
    {
        for (int attempt = 0; ; attempt++)
        {
            await WaitForNoDialogAsync(TimeSpan.FromMinutes(10));
            try
            {
                await make().ShowAsync();
                return;
            }
            catch (Exception) when (attempt < 30)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    }

    /// <summary>Leaves room for the dialog's title and buttons in a short window.</summary>
    private double DetailsMaxHeight()
    {
        double window = Content.XamlRoot?.Size.Height ?? 0;
        return window > 0 ? Math.Clamp(window - 240, 160, 480) : 400;
    }

    /// <summary>An async void handler must not let an exception escape: log
    /// it, and say so if a dialog can still be shown.</summary>
    private async Task ReportDeviceBackupCrashAsync(string context, Exception ex)
    {
        Settings.SettingsWindow.WriteCrashLog(context, ex);
        try
        {
            if (!IsContentDialogOpen())
                await ShowErrorDialog($"Something went wrong: {ex.Message}");
        }
        catch
        {
            // Already logged.
        }
    }

    private static string BulletList(string heading, IEnumerable<string> lines) =>
        heading + "\n" + string.Join("\n", lines.Select(l => "• " + l));

    private static async Task<bool> IsEmptyFileAsync(StorageFile file)
    {
        try
        {
            return (await file.GetBasicPropertiesAsync()).Size == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>"DSPi Backup Living Room 2026-12-10": the board's name, or the
    /// tail of its serial when it has none, made safe for a file name.</summary>
    private string SuggestedBackupFileName()
    {
        string? label = ViewModel.DeviceNameSupported && !string.IsNullOrWhiteSpace(ViewModel.DeviceName)
            ? ViewModel.DeviceName.Trim()
            : SerialTail(ViewModel.Device.SelectedDeviceInfo?.Serial);
        string date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string name = label == null ? $"DSPi Backup {date}" : $"DSPi Backup {label} {date}";

        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray());
        safe = string.Join(' ', safe.Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
        return safe.Length > 0 ? safe : "DSPi Backup";
    }

    private static string? SerialTail(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? null : serial.Length > 8 ? serial[^8..] : serial;

    /// <summary>How the main window names an unnamed board: "DSPi (…last 8)".</summary>
    private static string? SerialTailName(string? serial) =>
        SerialTail(serial) is { } tail ? $"DSPi ({tail})" : null;
}
