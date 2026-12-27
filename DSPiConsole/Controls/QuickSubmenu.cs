using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DSPiConsole.Controls;

/// <summary>Opens a submenu soon after the pointer rests on it. By itself it
/// waits for the Windows menu delay, 400 ms unless changed, which is slow in a
/// menu made of nothing but submenus.</summary>
internal static class QuickSubmenu
{
    /// <summary>Long enough to move down the menu without opening each one.</summary>
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(100);

    public static void Attach(MenuFlyoutSubItem item)
    {
        var timer = item.DispatcherQueue.CreateTimer();
        timer.Interval = Delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Open(item);

        // The item handles these events itself, so ask for handled ones too.
        item.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) timer.Start();   // a tap opens it
        }), true);
        item.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => timer.Stop()), true);
        item.Unloaded += (_, _) => timer.Stop();
    }

    /// <summary>There is no method for it but the one for assistive technology,
    /// which does nothing when the submenu is open already.</summary>
    private static void Open(MenuFlyoutSubItem item)
    {
        if (item.IsLoaded && item.IsEnabled
            && FrameworkElementAutomationPeer.CreatePeerForElement(item)?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider menu)
            menu.Expand();
    }
}
