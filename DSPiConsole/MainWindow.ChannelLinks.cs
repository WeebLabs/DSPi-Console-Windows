using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Saving;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Core;

namespace DSPiConsole;

/// <summary>
/// Channel links on the channel pages: the button that names a channel's
/// link and opens <see cref="ChannelLinkPanel"/>, one band's menu, and the
/// Alt-drag that moves one channel of a link alone.
/// </summary>
public sealed partial class MainWindow
{
    private Button? _linkButton;
    private Channel? _linkButtonChannel;
    /// <summary>What the button shows, so that a drag does not rebuild it at every step.</summary>
    private (string Text, string Help)? _linkButtonShows;
    private Flyout? _linkFlyout;
    private ChannelLinkPanel? _linkPanel;
    /// <summary>Each sidebar row's mark for a channel linked with the open one, by app id.</summary>
    private readonly Dictionary<int, Border> _linkedMarks = new();

    private void InitializeChannelLinks()
    {
        ViewModel.ChannelLinksChanged += () =>
        {
            UpdateChannelListSelection();
            ViewModel.ShowLinkedWithSelected();
            RefreshLinkViews();
        };
        ViewModel.FiltersChanged += (_, _) => RefreshLinkViews();
        ViewModel.LimiterChanged += (_, _) => _linkPanel?.Refresh();
        ViewModel.InputPreampExtChanged += _ => RefreshLinkViews();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModel.ChannelGains) or nameof(ViewModel.ChannelDelays) or nameof(ViewModel.ChannelMutes)
                or nameof(ViewModel.InputPreampLDb) or nameof(ViewModel.InputPreampRDb))
                RefreshLinkViews();
        };
    }

    private void RefreshLinkViews()
    {
        RefreshLinkButton();
        _linkPanel?.Refresh();
    }

    /// <summary>The same whatever the button reads, so nothing beside it moves. Holds 12
    /// ordinary characters, capitals too; only the widest letters are cut with an ellipsis.</summary>
    private const double LinkButtonWidth = 148;

    /// <summary>The page's link button, or null when the firmware has no links.</summary>
    private Button? CreateLinkButton(Channel channel, double height)
    {
        (_linkButton, _linkButtonChannel, _linkButtonShows) = (null, null, null);
        if (!ViewModel.ChannelLinksSupported) return null;
        var button = new Button
        {
            Width = LinkButtonWidth, Height = height, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) => OpenLinkPanel(channel, button);
        (_linkButton, _linkButtonChannel) = (button, channel);
        RefreshLinkButton();
        return button;
    }

    private void RefreshLinkButton()
    {
        if (_linkButton is not { } button || _linkButtonChannel is not { } channel) return;
        var partners = ViewModel.LinkedChannelIds((int)channel.Id)
            .Select(id => ViewModel.GetChannelName(Channel.FromId((ChannelId)id))).ToList();
        var links = ViewModel.ChannelLinks;
        int linkChannel = ViewModel.LinkChannel((int)channel.Id);
        var holding = links.Holding(linkChannel);
        bool linked = holding.Count > 0;
        bool differs = holding.Any(i => ViewModel.LinkMismatch(links[i]) != 0);
        string text = links.ButtonLabel(linkChannel);
        int off = CsChannelLayout.Count(links.PartnersOf(linkChannel)) - partners.Count;
        if (off > 0) partners.Add(off == 1 ? "a channel that is switched off" : $"{off} channels that are switched off");
        string help = !linked ? "Choose channels that share settings with this one"
            : (holding.Count == 1 && links[holding[0]].Name.Trim() is { Length: > 0 } name ? $"{name}: shares" : "Shares") + " settings with " + ChannelLink.JoinList(partners)
              + (differs ? ". Some of the settings they share are different." : "");
        if (_linkButtonShows == (text, help)) return;
        _linkButtonShows = (text, help);
        var secondary = SaveUi.Secondary;
        var icon = !linked ? (FrameworkElement)BrokenLinkIcon.Create(14, secondary) : new FontIcon { Glyph = differs ? "" : "", FontSize = 13 };
        if (differs && icon is FontIcon warning) warning.Foreground = SaveUi.Warning;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var label = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new FontIcon { Glyph = "", FontSize = 8 };
        Grid.SetColumn(label, 1);
        Grid.SetColumn(chevron, 2);
        button.Content = new Grid
        {
            ColumnSpacing = 6,
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(14) },
                new ColumnDefinition(),
                new ColumnDefinition { Width = GridLength.Auto },
            },
            Children = { icon, label, chevron },
        };
        button.Foreground = linked ? (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"] : secondary;
        ToolTipService.SetToolTip(button, help);
        AutomationProperties.SetName(button, linked ? $"Channel link, {text}" : "Link channels");
        AutomationProperties.SetHelpText(button, help);
    }

    /// <summary>Opens the panel beside its button, but anchored to the row that holds it:
    /// the page is rebuilt, button and all, when a link copies bands.</summary>
    private void OpenLinkPanel(Channel channel, Button button)
    {
        if (!ViewModel.IsDeviceConnected) return;
        CloseLinkPanel();
        FrameworkElement host = channel.IsOutput ? FilterStatusBarHost : ChannelHeaderHost;
        var flyout = new Flyout();
        var panel = new ChannelLinkPanel(ViewModel, ViewModel.LinkChannel((int)channel.Id), flyout.Hide);
        flyout.Content = panel;
        flyout.FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
        {
            Setters = { new Setter(FrameworkElement.MaxWidthProperty, 400.0) },
        };
        flyout.Closed += (_, _) =>
        {
            panel.SaveName();
            if (_linkFlyout == flyout) (_linkFlyout, _linkPanel) = (null, null);
        };
        (_linkFlyout, _linkPanel) = (flyout, panel);
        var at = button.TransformToVisual(host).TransformPoint(new(0, channel.IsOutput ? 0 : button.ActualHeight));
        flyout.ShowAt(host, new FlyoutShowOptions
        {
            Position = at, ShowMode = FlyoutShowMode.Standard,
            Placement = channel.IsOutput ? FlyoutPlacementMode.TopEdgeAlignedLeft : FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    private void CloseLinkPanel() => _linkFlyout?.Hide();

    /// <summary>A slider of a linked channel: Alt held at the press moves that channel alone.</summary>
    private void FollowLinkDrag(SliderDrag drag)
    {
        drag.DragStarted += () => ViewModel.BeginLinkDrag(solo: InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down));
        drag.DragEnded += () =>
        {
            ViewModel.EndLinkDrag();
            RefreshLinkViews();
        };
    }

    /// <summary>A band row's right-click menu, on a channel whose link shares EQ.</summary>
    private void AttachBandLinkMenu(Border row, Channel channel, int band)
    {
        row.RightTapped += (_, e) =>
        {
            if (e.Handled || ViewModel.BandLinkState((int)channel.Id, band) is not { } shared) return;
            e.Handled = true;
            var item = new MenuFlyoutItem
            {
                Text = shared ? $"Stop sharing band {band + 1} with the linked channels" : $"Share band {band + 1} with the linked channels",
            };
            item.Click += async (_, _) =>
            {
                if (shared) ViewModel.UnlinkBand((int)channel.Id, band);
                else await ShareBand(channel, band);
            };
            var menu = new MenuFlyout();
            menu.Items.Add(item);
            menu.ShowAt(row, e.GetPosition(row));
        };
    }

    private async Task ShareBand(Channel channel, int band)
    {
        if (ViewModel.PlanBandLink((int)channel.Id, band) is not { } plan) return;
        if (plan.Differs || plan.Owners.Count > 0)
        {
            var text = new List<string>();
            if (plan.Owners.Count > 0)
                text.Add($"This band is already shared in another link: {ChannelLink.JoinList(plan.Owners)}. It will leave that link.");
            if (plan.Differs)
            {
                // The device copies everything the link holds identical, not only this band.
                var channels = plan.Table[plan.Index].List.Select(ViewModel.LinkChannelName).ToList();
                text.Add((plan.OtherDifferences == 0 ? $"Band {band + 1} is set differently on " : "")
                         + ChannelLink.JoinList(channels)
                         + (plan.OtherDifferences == 0 ? ". " : $" have different {ChannelLink.SettingList(plan.OtherDifferences | CsLinkSettings.Eq, !channel.IsOutput)}. ")
                         + $"The settings of {ViewModel.GetChannelName(channel)} will replace those of the {(channels.Count > 2 ? "others" : "other")}.");
            }
            var dialog = new ContentDialog
            {
                Title = plan.Differs ? $"Copy band {band + 1} to the linked channels?" : $"Move band {band + 1} to this link?",
                Content = string.Join(" ", text),
                PrimaryButtonText = plan.Differs ? "Copy and share" : "Move band",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            // The links may have changed while the question was up.
            if (ViewModel.PlanBandLink((int)channel.Id, band) is not { } now) return;
            plan = now;
        }
        ViewModel.SetChannelLinks(plan.Table, plan.Differs ? (plan.Index, plan.From) : null);
    }
}
