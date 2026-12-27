using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;

namespace DSPiConsole.Settings.Pages;

/// <summary>
/// Control › Automations: lists of actions run from a button, a remote key or the
/// page itself, and since caps v28 by triggers of their own. The wire and this
/// class call them macros. Renders the Macros section of
/// <see cref="ControlSurfacesPanel"/>; see <see cref="ControlSurfacesPage"/> for why
/// these pages aren't SettingsModules.
/// </summary>
public sealed class ControlMacrosPage : ISettingsPage
{
    public string Id => "control.macros";
    public string Title => "Automations";
    public SettingsCategory Category => SettingsCategory.Control;
    public string IconGlyph => "\uE945"; // LightningBolt
    public int Order => 10;
    public bool IsAvailable(MainViewModel vm) => vm.ControlSurfacesSupported && vm.CsMacrosSupported;
    public UIElement BuildContent(MainViewModel vm)
        => new ControlSurfacesPanel(vm, CsSection.Macros);
}
