using DSPiConsole.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DSPiConsole.Controls;

/// <summary>
/// The channel selector shared by controls, remote buttons, macro steps and
/// display pages: a button that reads the selection, and a flyout of the mask
/// chips used elsewhere, which stays open while several are ticked. A stereo
/// pair shares a row; channels linked for this function are one chip, because
/// the device moves them together. After the macOS Console.
/// <para>It never owns the selection: a click reports the new mask, and
/// <see cref="Refresh"/> repaints from the record, in place.</para>
/// </summary>
internal sealed class CsChannelPicker
{
    public readonly record struct State(CsChannelLayout Layout, CsNounDesc Nd, int Noun, int Band, ushort Targets);

    private readonly Func<State> _read;
    private readonly Func<int, string> _name;
    private readonly Action<ushort> _changed;
    private readonly TextBlock _caption = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 };
    private readonly StackPanel _content = new() { Spacing = 10 };
    private readonly List<(ButtonBase Button, ushort Mask)> _sets = new();
    private readonly List<(ToggleButton Chip, ushort Mask)> _chips = new();
    /// <summary>What the flyout's chips were built for; a repaint keeps them while
    /// it still holds.</summary>
    private string _built = "";
    private bool _open;

    public DropDownButton Button { get; }

    /// <param name="name">A target's channel name.</param>
    public CsChannelPicker(Func<State> read, Func<int, string> name, Action<ushort> changed)
    {
        (_read, _name, _changed) = (read, name, changed);
        var flyout = new Flyout { Content = _content, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        flyout.Opening += (_, _) => { _open = true; Refresh(); };
        flyout.Closed += (_, _) => _open = false;
        Button = new DropDownButton { Content = _caption, HorizontalContentAlignment = HorizontalAlignment.Left, Flyout = flyout };
        AutomationProperties.SetName(Button, "Channels");
        Refresh();
    }

    public void Refresh()
    {
        var s = _read();
        _caption.Text = s.Layout.Summary(s.Targets, s.Nd, s.Noun, s.Band, _name);
        var moved = CsChannelLayout.List(s.Layout.Moved(s.Targets, s.Nd, s.Noun, s.Band)).Select(_name).ToList();
        ToolTipService.SetToolTip(Button, moved.Count == 0 ? "Choose channels" : string.Join(", ", moved));
        AutomationProperties.SetHelpText(Button, _caption.Text);
        if (!_open) return;

        var choices = s.Layout.Choices(s.Nd, s.Noun, s.Band);
        var linked = s.Layout.Linked(s.Nd, s.Noun, s.Band);
        string wanted = string.Join("|", choices.Select(c => $"{c}:{_name(c)}").Concat(linked.Select(l => $"{l.Targets:X}={l.Name}")))
                        + $"/{CsChannelLayout.IsCrossover(s.Band)}";
        if (wanted != _built)
        {
            Build(s, choices, linked);
            _built = wanted;
        }
        foreach (var (button, mask) in _sets) button.IsEnabled = s.Targets != mask;
        foreach (var (chip, mask) in _chips) chip.IsChecked = (s.Targets & mask) != 0;
    }

    private void Change(ushort targets)
    {
        _changed(targets);
        Refresh();
    }

    private void Build(State s, List<int> choices, List<CsChannelLayout.LinkedTargets> linked)
    {
        _content.Children.Clear();
        _sets.Clear();
        _chips.Clear();

        // As the device numbers them, so a pair never spans the last input and
        // the first output.
        var sections = new List<(string Title, List<int> Channels)>();
        if (s.Nd.TargetKind == CsTarget.InputCh) sections.Add(("Inputs", choices));
        else if (s.Nd.TargetKind == CsTarget.OutputCh) sections.Add(("Outputs", choices));
        else
        {
            sections.Add(("Inputs", choices.Where(c => c < s.Layout.InputCount).ToList()));
            sections.Add(("Outputs", choices.Where(c => c >= s.Layout.InputCount).ToList()));
            sections.RemoveAll(x => x.Channels.Count == 0);
        }

        var sets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void AddSet(string title, ushort mask, string? tip = null)
        {
            var button = new Button { Content = title, FontSize = 12, Height = 30, Padding = new Thickness(12, 0, 12, 0) };
            if (tip != null) ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => Change(mask);
            sets.Children.Add(button);
            _sets.Add((button, mask));
        }
        ushort all = CsChannelLayout.Mask(choices);
        AddSet("All", all);
        // With one section, All already says this.
        if (sections.Count > 1)
            foreach (var (title, channels) in sections)
                AddSet(title, CsChannelLayout.Mask(channels), $"Select only the {title.ToLowerInvariant()}");
        AddSet("None", 0);
        _content.Children.Add(sets);

        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        int row = -1;
        void Place(FrameworkElement e, int column, int span)
        {
            Grid.SetRow(e, row);
            Grid.SetColumn(e, column);
            Grid.SetColumnSpan(e, span);
            grid.Children.Add(e);
        }
        void NewRow()
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row++;
        }
        ToggleButton Chip(object content, string accessibleName, string tip, ushort mask)
        {
            var chip = new ToggleButton
            {
                Content = content, FontSize = 12, Height = 30, MinWidth = 110, MaxWidth = 466,
                Padding = new Thickness(10, 0, 10, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AccentToggle.Apply(chip);
            ToolTipService.SetToolTip(chip, tip);
            AutomationProperties.SetName(chip, accessibleName);
            // A click only: a repaint sets IsChecked too. What this function does
            // not offer goes, or a stored misfit could never be taken out.
            chip.Click += (_, _) =>
            {
                int now = _read().Targets & all;
                Change((ushort)(chip.IsChecked == true ? now | mask : now & ~mask));
            };
            _chips.Add((chip, mask));
            return chip;
        }

        foreach (var (title, channels) in sections)
        {
            NewRow();
            Place(new TextBlock
            {
                Text = title, FontSize = 11, Foreground = Secondary, Margin = new Thickness(0, row == 0 ? 0 : 6, 0, 0),
            }, 0, 2);

            int pairRow = -1;   // the pair whose row is open
            foreach (int c in channels)
            {
                int at = linked.FindIndex(l => (l.Targets & CsChannelLayout.Bit(c)) != 0);
                if (at >= 0)
                {
                    var link = linked[at];
                    if (CsChannelLayout.List(link.Targets)[0] != c) continue;
                    // Ticked when any of its channels is chosen, since that one moves
                    // the rest. Ticking it stores them all, so the control still works
                    // where they are not linked.
                    string names = string.Join(", ", CsChannelLayout.List(link.Targets).Select(_name));
                    var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    content.Children.Add(Name(link.Name.Length > 0 ? link.Name : names, 400));
                    content.Children.Add(new FontIcon { Glyph = "", FontSize = 11 });
                    NewRow();
                    pairRow = -1;
                    Place(Chip(content, $"Linked: {names}", $"Linked: {names}", link.Targets), 0, 2);
                    continue;
                }
                int inSection = s.Nd.TargetKind is CsTarget.InputCh or CsTarget.OutputCh || c < s.Layout.InputCount
                    ? c : c - s.Layout.InputCount;
                if (pairRow != inSection / 2)
                {
                    NewRow();
                    pairRow = inSection / 2;
                }
                Place(Chip(Name(_name(c), 210), _name(c), _name(c), CsChannelLayout.Bit(c)), inSection % 2, 1);
            }
        }
        _content.Children.Add(grid);

        if (s.Nd.HasBand && CsChannelLayout.IsCrossover(s.Band))
            _content.Children.Add(new TextBlock
            {
                Text = $"Inputs have no crossover bands. Choose PEQ 1 to {CsChannelLayout.PeqBandCount} to include them.",
                FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Left,
                Foreground = Secondary,
            });
    }

    private static TextBlock Name(string text, double maxWidth) =>
        new() { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = maxWidth };

    private static Brush Secondary => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
}
