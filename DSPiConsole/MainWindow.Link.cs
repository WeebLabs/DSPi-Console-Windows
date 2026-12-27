using DSPiConsole.Services;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole;

/// <summary>
/// DSPi Link in the main window: the pairing prompt a hub's PIN mode asks
/// for, and the status-row notices: another console holding the device, a
/// refused write, and this PC's Wi-Fi link (another controller holding the
/// device, the device refusing this PC, failover and return to USB).
/// </summary>
public sealed partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private DispatcherTimer? _lockNoticeTimer;
    private readonly SemaphoreSlim _pairingPromptGate = new(1, 1);

    private void InitializeLink()
    {
        LinkLockNotice.Posted += (_, _) => DispatcherQueue.TryEnqueue(ShowLockNotice);
        DeviceRefusal.Shown += m => DispatcherQueue.TryEnqueue(() => ShowRefusalNotice(m));
        LinkNetwork.Shared.Start(PromptForHubPinAsync);
        SaveReminderHost.Child = new Saving.DeviceSaveReminder(ViewModel);
    }

    /// <summary>"Another console is applying changes", for 4 s after the last
    /// refusal (spec 7.7).</summary>
    private void ShowLockNotice()
    {
        LockNoticeText.Text = LinkLockNotice.LastRefusal;
        _lockNoticeActive = true;
        UpdateStatusNotices();
        _lockNoticeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _lockNoticeTimer.Tick -= HideLockNotice;
        _lockNoticeTimer.Tick += HideLockNotice;
        _lockNoticeTimer.Stop();
        _lockNoticeTimer.Start();
    }

    private void HideLockNotice(object? sender, object e)
    {
        _lockNoticeTimer?.Stop();
        _lockNoticeActive = false;
        UpdateStatusNotices();
    }

    private DispatcherTimer? _refusalNoticeTimer;
    private bool _refusalNoticeActive;

    /// <summary>"Device refused a change: reason" for 5 s, with the command in
    /// the tooltip, or an outcome such as a partial revert for 8 s.</summary>
    private void ShowRefusalNotice(DeviceRefusalMessage message)
    {
        RefusalNoticeText.Text = message.Text;
        ToolTipService.SetToolTip(RefusalNotice, message.Detail);
        _refusalNoticeActive = true;
        UpdateStatusNotices();
        _refusalNoticeTimer ??= new DispatcherTimer();
        _refusalNoticeTimer.Tick -= HideRefusalNotice;
        _refusalNoticeTimer.Tick += HideRefusalNotice;
        _refusalNoticeTimer.Stop();
        _refusalNoticeTimer.Interval = message.Duration;
        _refusalNoticeTimer.Start();
    }

    private void HideRefusalNotice(object? sender, object e)
    {
        _refusalNoticeTimer?.Stop();
        _refusalNoticeActive = false;
        UpdateStatusNotices();
    }

    private bool _lockNoticeActive;

    /// <summary>One notice at a time in the status row, by rank: the Wi-Fi
    /// conflict (it holds until the user acts), the device refusing this PC
    /// or the Wi-Fi link lost, the lock notice, a refused write, the
    /// informational link change, then the reminder of what is not saved. After the macOS ConnectionStatusIndicator.</summary>
    private void UpdateStatusNotices()
    {
        var vm = ViewModel;
        string? conflict = vm.WifiConflictMessage;
        string? problem = !vm.IsOverWifi ? null
            : vm.WifiLinkProblem?.UserMessage
              ?? (vm.WifiLinkLiveness == WifiLiveness.Offline ? CompositeTransport.WifiLostMessage : null);
        int shown = conflict != null ? 0
            : problem != null ? 1
            : _lockNoticeActive ? 2
            : _refusalNoticeActive ? 3
            : vm.LinkNotice != null ? 4
            : Saving.DeviceSaveReminder.IsDue(vm) ? 5
            : -1;

        WifiConflictNotice.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shown == 0)
        {
            WifiConflictText.Text = conflict;
            ToolTipService.SetToolTip(WifiConflictText, conflict);
            ToolTipService.SetToolTip(TakeControlButton, vm.WifiConflict?.TakeControlHelp);
        }
        WifiProblemNotice.Visibility = shown == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (shown == 1)
        {
            WifiProblemText.Text = problem;
            ToolTipService.SetToolTip(WifiProblemText, problem);
        }
        LockNoticeText.Visibility = shown == 2 ? Visibility.Visible : Visibility.Collapsed;
        RefusalNotice.Visibility = shown == 3 ? Visibility.Visible : Visibility.Collapsed;
        SaveReminderHost.Visibility = shown == 5 ? Visibility.Visible : Visibility.Collapsed;
        LinkChangePanel.Visibility = shown == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (shown == 4)
        {
            LinkChangeText.Text = vm.LinkNotice!.Text;
            ToolTipService.SetToolTip(LinkChangeText, vm.LinkNotice.Text);
        }
    }

    private async void OnTakeWifiControlClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.TakeWifiControlAsync();
    }

    /// <summary>
    /// Asks for a hub's PIN, worded from its pin_source (spec 6.2). Called from
    /// a background thread; one prompt at a time, shown once no other dialog
    /// is open. Null when the user cancels.
    /// </summary>
    private async Task<string?> PromptForHubPinAsync(LinkPairingRequest request)
    {
        await _pairingPromptGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(async () =>
                {
                    try { done.TrySetResult(await ShowPinDialogAsync(request)); }
                    catch (Exception) { done.TrySetResult(null); }
                }))
                return null;
            return await done.Task.ConfigureAwait(false);
        }
        finally
        {
            _pairingPromptGate.Release();
        }
    }

    private async Task<string?> ShowPinDialogAsync(LinkPairingRequest request)
    {
        // The hub is waiting: from the notification area the window comes
        // back, or the prompt would open unseen and the pairing lapse.
        if (BackgroundMode.Shared.IsMinimised) BackgroundMode.Shared.Restore();
        // Only one ContentDialog may be open; wait for another to close.
        if (!await WaitForNoDialogAsync(TimeSpan.FromMinutes(2))) return null;
        // Paired from Settings (its Networking page's Pair button): ask there,
        // not behind it in this window.
        var root = Content.XamlRoot;
        if (_settingsWindow is { } settings && settings.Content?.XamlRoot is { } settingsRoot
            && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(settings))
        {
            var until = DateTime.UtcNow.AddMinutes(2);
            while (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(settingsRoot).Any(p => p.Child is ContentDialog))
            {
                if (DateTime.UtcNow >= until) return null;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            root = settingsRoot;
        }

        var fixedPin = request.PinSource == Core.Link.LinkPinSource.Fixed;
        var box = new TextBox
        {
            PlaceholderText = "6-digit PIN",
            InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.NumericPin) } },
            Width = 160,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var body = new StackPanel { Spacing = 10 };
        if (request.RetryAfterWrongPin)
        {
            body.Children.Add(new TextBlock
            {
                Text = "That PIN wasn't accepted. Try again.",
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
        }
        body.Children.Add(new TextBlock
        {
            Text = fixedPin
                ? $"Enter the PIN set on {request.HubName}."
                : $"Enter the PIN shown on {request.HubName}. To get one, allow a new client in its DSPi Link settings.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = $"Pair with {request.HubName}",
            Content = body,
            PrimaryButtonText = "Pair",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = root,
        };
        box.TextChanged += (_, _) =>
        {
            // A pasted "123 456" or "PIN: 123456" keeps its digits; no MaxLength,
            // which would cut a paste before the filter sees it.
            var digits = new string(box.Text.Where(char.IsAsciiDigit).Take(6).ToArray());
            if (digits != box.Text)
            {
                box.Text = digits;
                box.SelectionStart = digits.Length;
            }
            dialog.IsPrimaryButtonEnabled = digits.Length == 6;
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary && box.Text.Length == 6 ? box.Text : null;
    }
}
