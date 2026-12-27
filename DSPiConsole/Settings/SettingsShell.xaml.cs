using System;
using System.Collections.Generic;
using System.Linq;
using DSPiConsole.Saving;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole.Settings;

/// <summary>
/// The Settings window's main layout host. Reads pages from
/// <see cref="SettingsRegistry"/>, builds a NavigationView with one
/// collapsible group per <see cref="SettingsCategory"/>, and swaps the
/// content area when the user picks a page.
///
/// <para>
/// The save bar at the foot follows the page in view.
/// </para>
///
/// <para>
/// Page content is built lazily on first navigation and cached for the
/// lifetime of the window. Initial page selection is deferred to the
/// Loaded event — selecting items during construction can race the
/// NavigationView's template application and trigger XAML failures.
/// </para>
/// </summary>
public sealed partial class SettingsShell : UserControl
{
    private readonly MainViewModel _vm;
    private readonly DeviceSaveBar _saveBar;
    private readonly Dictionary<string, UIElement> _pageCache = new();
    private readonly Dictionary<string, ISettingsPage> _pageById;

    /// <summary>The pages in the menu now.</summary>
    private readonly HashSet<string> _listed = new();

    /// <summary>The groups that are open, those without a page just now included.
    /// System starts open: it holds the landing page (Overview, see
    /// <see cref="OnShellLoaded"/>) and is the most visited group.</summary>
    private readonly HashSet<SettingsCategory> _open = new() { SettingsCategory.System };

    /// <summary>The page in view. It stays there while its menu item is gone,
    /// as while the device is disconnected.</summary>
    private string? _pageId;

    private bool _initialSelectionDone;

    public SettingsShell(MainViewModel vm)
    {
        try
        {
            _vm = vm;
            HardwarePins.Attach(vm);
            InitializeComponent();
            SaveBarHost.Child = _saveBar = new DeviceSaveBar(vm);

            _pageById = SettingsRegistry.Pages.ToDictionary(p => p.Id);

            BuildNavMenu();
            Nav.SelectionChanged += OnNavSelectionChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;

            Loaded += OnShellLoaded;
            NavigationRequested += OnNavigationRequested;
            Unloaded += (_, _) =>
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                NavigationRequested -= OnNavigationRequested;
            };

            // The Control Interfaces page gates on a device probe (0xF9) that
            // nothing in the connect flow performs — without this kick the flag
            // stays false and the page can never appear in the nav. When the
            // probe confirms support, OnVmPropertyChanged rebuilds the menu.
            ProbeControlInterfaces();
            ProbeControlSurfaces();
        }
        catch (Exception ex)
        {
            SettingsWindow.WriteCrashLog("SettingsShell ctor", ex);
            throw;
        }
    }

    private void OnShellLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialSelectionDone) return;
        _initialSelectionDone = true;
        try
        {
            // Default landing page is System › Overview — it answers "what is
            // the device doing with its pins" before you have picked a page,
            // and every claim on it is a link to the page that sets it, so it
            // works as a table of contents for the rest of the category.
            // Fall back to the first registry-ordered available page if the
            // overview isn't registered (e.g. its XAML failed to parse).
            const string DefaultPageId = "hardware.overview";
            var landing = SettingsRegistry.Pages.FirstOrDefault(p =>
                              p.Id == DefaultPageId && p.IsAvailable(_vm))
                          ?? SettingsRegistry.Pages.FirstOrDefault(p =>
                              p.Category != SettingsCategory.About && p.IsAvailable(_vm));
            if (landing != null)
            {
                var item = FindMenuItem(landing.Id);
                if (item != null) Nav.SelectedItem = item;
            }
        }
        catch (Exception ex)
        {
            SettingsWindow.WriteCrashLog("SettingsShell.OnShellLoaded", ex);
            throw;
        }
    }

    /// <summary>
    /// Populate the NavigationView with one expandable parent per category
    /// (except About, which goes into FooterMenuItems). Each parent's
    /// children are the registry pages in that category, in Order. Pages
    /// whose <see cref="ISettingsPage.IsAvailable"/> returns false are
    /// elided — including the parent if the whole category empties out.
    /// </summary>
    private void BuildNavMenu()
    {
        var byCategory = SettingsRegistry.Pages
            .Where(p => p.IsAvailable(_vm))
            .GroupBy(p => p.Category)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Order).ToList());

        foreach (SettingsCategory cat in Enum.GetValues(typeof(SettingsCategory)))
        {
            if (cat == SettingsCategory.About) continue;
            if (!byCategory.TryGetValue(cat, out var pages) || pages.Count == 0) continue;

            var (title, glyph) = SettingsCategoryInfo.For(cat);

            var parent = new NavigationViewItem
            {
                Content = MakeNavContent(title, isCategory: true),
                Icon = new FontIcon { Glyph = glyph },
                Tag = cat,
                SelectsOnInvoked = false,
                IsExpanded = _open.Contains(cat),
            };

            foreach (var page in pages)
            {
                parent.MenuItems.Add(new NavigationViewItem
                {
                    Content = MakeNavContent(page.Title, isCategory: false),
                    Tag = page.Id,
                });
                _listed.Add(page.Id);
            }

            Nav.MenuItems.Add(parent);
        }

        // About and Software Update, each under its own name and icon.
        if (byCategory.TryGetValue(SettingsCategory.About, out var aboutPages))
        {
            foreach (var page in aboutPages.OrderBy(p => p.Order))
            {
                Nav.FooterMenuItems.Add(new NavigationViewItem
                {
                    Content = MakeNavContent(page.Title, isCategory: false),
                    Tag = page.Id,
                    Icon = new FontIcon { Glyph = page.IconGlyph },
                });
            }
        }
    }

    private static TextBlock MakeNavContent(string label, bool isCategory) => new()
    {
        Text = label,
        FontWeight = isCategory ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsDeviceConnected))
        {
            DispatcherQueue.TryEnqueue(ProbeControlInterfaces); // re-probe on (re)connect
            DispatcherQueue.TryEnqueue(ProbeControlSurfaces);
        }
        else if (e.PropertyName == nameof(MainViewModel.ControlInterfacesSupported)
                 || e.PropertyName == nameof(MainViewModel.ControlSurfacesSupported)
                 || e.PropertyName == nameof(MainViewModel.BluetoothInputSupported)
                 || e.PropertyName == nameof(MainViewModel.WifiInputsSupported)
                 || e.PropertyName == nameof(MainViewModel.WirelessSupported)
                 || e.PropertyName == MainViewModel.WirelessProperty)   // control over Bluetooth brings its page
        {
            DispatcherQueue.TryEnqueue(RebuildNavMenu);
        }
    }

    /// <summary>Probe support and re-read the UART / I2C config + live status.
    /// Runs on every (re)connect, not just while support is still unknown — the
    /// flag being true says the last device answered 0xF9, not that the cached
    /// configs still describe the device now on the bus.</summary>
    private void ProbeControlInterfaces()
    {
        if (_vm.IsDeviceConnected)
            _ = System.Threading.Tasks.Task.Run(_vm.FetchControlInterfaces);
    }

    /// <summary>Probe caps and read the whole live control-surface config. Unlike
    /// the other capability flags this one is never seeded from the bulk blob, so
    /// without this probe ControlSurfacesSupported stays false, the three Control
    /// pages never appear, and nothing would ever trigger the fetch. Reading the
    /// config here (not just the caps) also means the pages build populated.</summary>
    private void ProbeControlSurfaces()
    {
        if (_vm.IsDeviceConnected)
            _ = System.Threading.Tasks.Task.Run(_vm.FetchControlSurfaces);
    }

    /// <summary>Rebuild the nav after a page's availability changed (e.g. the
    /// control-interfaces probe answered), keeping the open groups and the page
    /// in view.
    /// No-op when the set of shown pages is already correct.</summary>
    private void RebuildNavMenu()
    {
        var available = SettingsRegistry.Pages
            .Where(p => p.Category != SettingsCategory.About && p.IsAvailable(_vm))
            .Select(p => p.Id)
            .ToHashSet();
        if (available.SetEquals(_listed)) return;

        foreach (var group in Nav.MenuItems.OfType<NavigationViewItem>())
            if (group.Tag is SettingsCategory cat)
            {
                if (group.IsExpanded) _open.Add(cat);
                else _open.Remove(cat);
            }
        Nav.MenuItems.Clear();
        Nav.FooterMenuItems.Clear();
        _listed.Clear();
        BuildNavMenu();
        if (_pageId != null && FindMenuItem(_pageId) is { } item)
            Nav.SelectedItem = item;
    }

    /// <summary>Send what is still being typed. The window is closing.</summary>
    public void CommitEdits()
    {
        foreach (var module in _pageCache.Values.OfType<SettingsModule>()) module.CommitEdits();
    }

    /// <summary>Raised when something asks to be shown where a GPIO is set —
    /// the Overview's map, which is read-only and so has nowhere to send a click
    /// except the page that owns the pin — or for a page alone. Static
    /// because the settings window is single-instance, the same reason <see cref="HardwarePins"/> broadcasts its
    /// pin changes that way.</summary>
    internal static event Action<string, byte?>? NavigationRequested;

    /// <summary>Ask the open settings window to show where <paramref name="pin"/>
    /// is set. Does nothing if no shell is listening.</summary>
    internal static void RequestPin(string pageId, byte pin) =>
        NavigationRequested?.Invoke(pageId, pin);

    /// <summary>Ask the open settings window for another page.</summary>
    internal static void RequestPage(string pageId) => NavigationRequested?.Invoke(pageId, null);

    private void OnNavigationRequested(string pageId, byte? pin) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (FindMenuItem(pageId) is not { } item) return;
            // Selecting the item builds (or reuses) the page through the same
            // path a click down the sidebar takes.
            Nav.SelectedItem = item;
            if (pin is { } gpio) HighlightWhenReady(gpio, attempts: 8);
        });

    /// <summary>Flash the control that sets the pin, once the page has one to
    /// flash. A page that was just built has not laid out yet, and one that
    /// fills itself from the device — Control Surfaces — is not merely late but
    /// waiting on a read, so this retries briefly rather than asking once and
    /// giving up on the answer it was always going to get.</summary>
    private void HighlightWhenReady(byte pin, int attempts)
    {
        if (PageHost.Content is IPinHighlightPage page && page.HighlightPin(pin)) return;
        if (attempts <= 0) return;
        var retry = DispatcherQueue.CreateTimer();
        retry.Interval = TimeSpan.FromMilliseconds(150);
        retry.IsRepeating = false;
        retry.Tick += (_, _) => HighlightWhenReady(pin, attempts - 1);
        retry.Start();
    }

    private NavigationViewItem? FindMenuItem(string pageId)
    {
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
        {
            if ((item.Tag as string) == pageId) return item;
            foreach (var child in item.MenuItems.OfType<NavigationViewItem>())
                if ((child.Tag as string) == pageId) return child;
        }
        foreach (var item in Nav.FooterMenuItems.OfType<NavigationViewItem>())
            if ((item.Tag as string) == pageId) return item;
        return null;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        try
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            if (item.Tag is not string pageId) return;
            if (!_pageById.TryGetValue(pageId, out var page)) return;
            if (pageId == _pageId) return;   // only its menu item is new
            _pageId = pageId;

            if (!_pageCache.TryGetValue(pageId, out var content))
            {
                content = page.BuildContent(_vm);
                _pageCache[pageId] = content;
            }

            HeaderIcon.Glyph = page.IconGlyph;
            HeaderTitle.Text = page.Title;
            // The old page may still have a reveal steering the shared
            // scroller; whatever it was bringing into view is not on the page
            // the user just asked for.
            Reveal.Cancel(PageScroll);
            PageHost.Content = content;
            _saveBar.SetPage(page);
            // Every page shares this one scroller, so a page opens wherever the
            // last one was left unless it is sent back to the top. The layout is
            // flushed first: the swap only invalidates it, and scroll requests
            // are queued for the pass that runs it — resetting before that pass
            // let the old page's last request land after the reset, which is how
            // the Overview kept turning up scrolled. Instant, not animated: an
            // animation here would be the new page sliding up from an offset
            // that was never its own.
            PageScroll.UpdateLayout();
            PageScroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (Exception ex)
        {
            SettingsWindow.WriteCrashLog("SettingsShell.OnNavSelectionChanged", ex);
        }
    }
}
