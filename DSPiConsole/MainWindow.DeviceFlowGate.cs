using System.ComponentModel;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DSPiConsole;

/// <summary>
/// While a device backup or restore runs (MainViewModel.DeviceFlowRunning),
/// the rest of the app must not write to the device, save, or change what a
/// step is about to capture. The main window is behind the run's modal
/// progress dialog, which takes the mouse but not the keyboard accelerators,
/// so those are turned away here; every other window this one opened has its
/// content disabled until the run ends, including one opened meanwhile. The
/// run's own writes go through the view model and are not affected.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>What a gated window had, to put back as it was.</summary>
    private sealed class FlowGateState
    {
        public required UIElement Root { get; init; }
        public double Opacity { get; init; }
        public bool HitTest { get; init; }
        public List<(Control Control, bool Enabled)> Controls { get; } = new();
        public KeyEventHandler? SwallowKeys { get; set; }
        public TypedEventHandler<UIElement, ProcessKeyboardAcceleratorEventArgs>? SwallowAccelerators { get; set; }
    }

    private readonly Dictionary<Window, FlowGateState> _flowGated = new();
    private DispatcherTimer? _flowGateTimer;

    private void InstallDeviceFlowGate()
    {
        ViewModel.PropertyChanged += OnDeviceFlowChanged;
        GuardAccelerators(MainMenu.Items);
    }

    /// <summary>Every accelerator in the main menu does nothing while a run
    /// holds the device: a handled Invoked skips the item's Click.</summary>
    private void GuardAccelerators(IEnumerable<MenuFlyoutItemBase> items)
    {
        foreach (var item in items)
        {
            foreach (var accelerator in item.KeyboardAccelerators)
                accelerator.Invoked += (_, args) =>
                {
                    if (ViewModel.DeviceFlowRunning) args.Handled = true;
                };
            if (item is MenuFlyoutSubItem sub) GuardAccelerators(sub.Items);
        }
    }

    private void OnDeviceFlowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.DeviceFlowRunning)) return;
        if (ViewModel.DeviceFlowRunning)
        {
            GateOtherWindows();
            // A window opened during the run (none of this app's paths does,
            // but a notification could) is gated on the next tick.
            _flowGateTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _flowGateTimer.Tick -= OnFlowGateTick;
            _flowGateTimer.Tick += OnFlowGateTick;
            _flowGateTimer.Start();
        }
        else
        {
            _flowGateTimer?.Stop();
            UngateOtherWindows();
        }
    }

    private void OnFlowGateTick(object? sender, object e)
    {
        if (ViewModel.DeviceFlowRunning) GateOtherWindows();
        else _flowGateTimer?.Stop();
    }

    /// <summary>The windows this one opens, whichever are open now.</summary>
    private IEnumerable<Window> OtherWindows()
    {
        Window?[] all =
        {
            _statsWindow, _interruptMonitorWindow, _graphWindow, _loudnessWindow, _toneWindow, _crossfeedWindow, _psybassWindow,
            _subharmWindow, _tubeWindow, _spectrumWindow, _upmixerWindow, _spatializerWindow, _levellerWindow,
            _matrixMixerWindow, _testSignalsWindow, _settingsWindow, _firmwareUpdateWindow, _whatsNewWindow,
        };
        return all.Where(w => w != null)!;
    }

    private void GateOtherWindows()
    {
        foreach (var window in OtherWindows())
        {
            if (_flowGated.ContainsKey(window) || window.Content is not UIElement root) continue;
            try
            {
                var state = new FlowGateState { Root = root, Opacity = root.Opacity, HitTest = root.IsHitTestVisible };
                DisableControls(root, state);
                GatePopups(root, state);
                root.IsHitTestVisible = false;
                root.Opacity = Math.Min(root.Opacity, 0.5);
                // Keys and accelerators that reach the window anyway (focus
                // already in a text box) stop at its root.
                state.SwallowKeys = (_, args) => args.Handled = true;
                state.SwallowAccelerators = (_, args) => args.Handled = true;
                root.PreviewKeyDown += state.SwallowKeys;
                root.ProcessKeyboardAccelerators += state.SwallowAccelerators;
                // Some windows write as they close (a test signal stops):
                // closing waits for the run too.
                window.AppWindow.Closing += OnGatedWindowClosing;
                _flowGated[window] = state;
                window.Closed += OnGatedWindowClosed;
            }
            catch (Exception ex)
            {
                Settings.SettingsWindow.WriteCrashLog("MainWindow.GateOtherWindows", ex);
            }
        }
    }

    private void OnGatedWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (ViewModel.DeviceFlowRunning) args.Cancel = true;
    }

    private void OnGatedWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is Window window)
        {
            window.Closed -= OnGatedWindowClosed;
            _flowGated.Remove(window);
        }
    }

    private void UngateOtherWindows()
    {
        foreach (var (window, state) in _flowGated.ToList())
        {
            try
            {
                window.Closed -= OnGatedWindowClosed;
                window.AppWindow.Closing -= OnGatedWindowClosing;
                foreach (var (control, enabled) in state.Controls) control.IsEnabled = enabled;
                state.Root.IsHitTestVisible = state.HitTest;
                state.Root.Opacity = state.Opacity;
                if (state.SwallowKeys != null) state.Root.PreviewKeyDown -= state.SwallowKeys;
                if (state.SwallowAccelerators != null) state.Root.ProcessKeyboardAccelerators -= state.SwallowAccelerators;
            }
            catch (Exception ex)
            {
                Settings.SettingsWindow.WriteCrashLog("MainWindow.UngateOtherWindows", ex);
            }
        }
        _flowGated.Clear();
    }

    /// <summary>Disable the outermost controls under <paramref name="element"/>:
    /// IsEnabled carries down to everything inside a control, and panels have
    /// none of their own.</summary>
    private static void DisableControls(UIElement element, FlowGateState state)
    {
        if (element is Control control)
        {
            state.Controls.Add((control, control.IsEnabled));
            control.IsEnabled = false;
            return;
        }
        int count = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < count; i++)
            if (VisualTreeHelper.GetChild(element, i) is UIElement child)
                DisableControls(child, state);
    }

    /// <summary>A window's open popups belong to its XamlRoot, not its tree: a
    /// dialog is disabled like the rest, anything else (a flyout, a combo
    /// box's list) is closed.</summary>
    private static void GatePopups(UIElement root, FlowGateState state)
    {
        if (root.XamlRoot is not { } xamlRoot) return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (popup.Child is ContentDialog dialog)
            {
                state.Controls.Add((dialog, dialog.IsEnabled));
                dialog.IsEnabled = false;
            }
            else
            {
                popup.IsOpen = false;
            }
        }
    }
}
