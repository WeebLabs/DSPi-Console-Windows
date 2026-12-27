using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using DSPiConsole.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DSPiConsole.Settings;

/// <summary>
/// The modeless Settings window. Owns one <see cref="SettingsShell"/>
/// instance bound to the application's <see cref="MainViewModel"/>.
///
/// <para>
/// Title-bar styling matches the main window verbatim:
/// <c>ExtendsContentIntoTitleBar=true</c> + a transparent drag-region
/// Grid + a <see cref="DesktopAcrylicController"/> backdrop with the
/// same dark tint. This is the proven pattern in this codebase —
/// alternatives (Mica via <c>SystemBackdrop</c>, manual
/// <c>AppWindowTitleBar</c> color overrides) were tried and produced
/// inconsistent results across Win10/Win11.
/// </para>
///
/// <para>
/// Single-instance is enforced by <c>MainWindow</c> — it tracks an
/// optional reference and activates the existing window instead of
/// creating a duplicate.
/// </para>
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private const int DefaultWidth = 1000;
    private const int DefaultHeight = 680;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // Acrylic backdrop — mirror MainWindow. The controller must live
    // as long as the window does; disposing it on Closed releases the
    // composition resources.
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    public SettingsWindow(MainViewModel vm)
    {
        try
        {
            InitializeComponent();
            Title = "DSPi Console — Settings";

            // Title bar wiring — matches MainWindow.cs lines 103/105/106:
            //   ExtendsContentIntoTitleBar=true makes our content draw to
            //   the top of the window. The acrylic backdrop tints the
            //   whole window (including the title-bar strip) dark.
            //   SetTitleBar(AppTitleBar) tells the OS which area of our
            //   content is the drag region; caption buttons are drawn
            //   by Windows on the right edge of that area, with glyph
            //   colors picked from the App's RequestedTheme (Dark per
            //   App.xaml).
            this.ExtendsContentIntoTitleBar = true;
            SetupAcrylicBackdrop();
            this.SetTitleBar(AppTitleBar);

            // Build the shell first; any XAML-load or VM-binding failure
            // surfaces here rather than mid-Activate.
            var shell = new SettingsShell(vm);
            ContentHost.Children.Add(shell);

            // Size the window to a comfortable default. Anything that
            // depends on the HWND (size / icon) happens AFTER the
            // visual tree is set up.
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);

            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi == 0 ? 1.0 : dpi / 96.0;
            appWindow.Resize(new SizeInt32(
                (int)(DefaultWidth * scale),
                (int)(DefaultHeight * scale)));

            try { appWindow.SetIcon("Assets/Icon.ico"); }
            catch { /* asset missing in some configs — not fatal */ }

            // A name or value still being typed is sent, as when its field is left.
            Closed += (_, _) =>
            {
                try { shell.CommitEdits(); }
                catch (Exception ex) { WriteCrashLog("SettingsWindow.Closed", ex); }
                // Taken out of the window, the pages unload and stop listening.
                Content = null;
            };
        }
        catch (Exception ex)
        {
            WriteCrashLog("SettingsWindow ctor", ex);
            throw;
        }
    }

    /// <summary>
    /// Stand up the desktop-acrylic backdrop. Copy of
    /// <c>MainWindow.SetupAcrylicBackdrop</c> — same tint, same opacity,
    /// same lifecycle pattern. Keeps the two windows' chrome visually
    /// indistinguishable.
    /// </summary>
    private void SetupAcrylicBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported())
            return;

        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true  // Keep translucency visible even when unfocused
        };

        this.Closed += (_, _) =>
        {
            _acrylicController?.Dispose();
            _acrylicController = null;
            _backdropConfig = null;
        };

        _acrylicController = new DesktopAcrylicController
        {
            TintColor = Windows.UI.Color.FromArgb(255, 32, 32, 32),
            TintOpacity = 0.5f,
            LuminosityOpacity = 0.8f
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    /// <summary>Append a crash entry to <c>%LOCALAPPDATA%\DSPiConsole\settings-crash.log</c>.
    /// Best-effort — IO errors here are swallowed (we're already in a
    /// failing path; we just want a breadcrumb when we can leave one).</summary>
    internal static void WriteCrashLog(string context, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DSPiConsole");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "settings-crash.log");
            File.AppendAllText(path,
                $"---- {DateTime.Now:yyyy-MM-dd HH:mm:ss} {context} ----\n{ex}\n\n");
        }
        catch { /* nothing to do */ }
    }
}
