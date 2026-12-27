using DSPiConsole.Core.Models;
using DSPiConsole.Saving;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole.Controls;

/// <summary>
/// What the channel page's link button opens: it links the page's channel with
/// others, or edits the links the channel is in. Every change is stored at once.
/// One that would overwrite a channel, or take a setting from another link, asks
/// first, on a page of its own.
/// </summary>
internal sealed class ChannelLinkPanel : UserControl
{
    private const double PanelWidth = 340;

    private readonly MainViewModel _vm;
    private readonly int _channel;
    private readonly Action _close;
    private readonly bool _input;
    private readonly StackPanel _page = new() { Spacing = 12, Width = PanelWidth };
    /// <summary>Repaint the page's controls from the links. The controls stay, so the
    /// keyboard keeps its place.</summary>
    private readonly List<Action> _repaint = new();
    private string _built = "";

    private int? _editing;
    private bool _creating;
    /// <summary>The channels ticked for a new link, or null until one is changed.</summary>
    private ushort? _picked;
    /// <summary>A question that stands in for the page, or null.</summary>
    private Action? _question;
    private int _questions;
    /// <summary>The links the question was asked about.</summary>
    private ChannelLinkTable _asked = ChannelLinkTable.Empty;
    private TextBox? _name;
    private int _nameIndex = -1;

    /// <param name="channel">The device's own channel number.</param>
    public ChannelLinkPanel(MainViewModel vm, int channel, Action close)
    {
        (_vm, _channel, _close, _input) = (vm, channel, close, vm.IsLinkInput(channel));
        Content = _page;
        Refresh();
    }

    private List<int> Holding => _vm.ChannelLinks.Holding(_channel);

    /// <summary>The link shown, or null on the page that makes one.</summary>
    private int? Current
    {
        get
        {
            if (_creating) return null;
            var holding = Holding;
            return _editing is { } e && holding.Contains(e) ? e : holding.Count > 0 ? holding[0] : null;
        }
    }

    /// <summary>Shows the links as they are now.</summary>
    public void Refresh()
    {
        // Its answers were worked out from links that another preset or console has since changed.
        if (_question != null && _asked != _vm.ChannelLinks) _question = null;
        string Channels(ushort including) => string.Join(",", _vm.LinkableChannels(_channel, including));
        string page = _question != null ? $"question {_questions}"
            : Current is { } i ? $"edit {i} {Channels(_vm.ChannelLinks[i].Channels)} {string.Join(",", Holding)}"
            : $"new {_creating} {Channels(0)}";
        if (page != _built)
        {
            _built = page;
            _page.Children.Clear();
            _repaint.Clear();
            _name = null;
            if (_question != null) _question();
            else if (Current is { } index) BuildEdit(index);
            else BuildNew();
        }
        foreach (var repaint in _repaint.ToList()) repaint();
    }

    // ── New link ──

    private void BuildNew()
    {
        Heading($"Link {_vm.LinkChannelName(_channel)} with other channels");
        var choices = _vm.LinkableChannels(_channel);
        if (choices.Count < 2)
        {
            Text(_input ? "There is no other active input to link." : "There is no other output switched on to link.");
            if (_creating) Buttons(Command("Back", () => { _creating = false; Refresh(); }));
            return;
        }
        Text("Linked channels share the settings you choose, so changing one changes the others.");
        // A first link is nearly always the stereo pair, so its partner starts ticked.
        ushort first = Holding.Count == 0 && _vm.StereoPartner(_channel) is { } partner ? CsChannelLayout.Bit(partner) : (ushort)0;
        ushort Selected() => (ushort)((_picked ?? first) | CsChannelLayout.Bit(_channel));

        Section("Channels to link");
        ChannelGrid(choices, Selected, picked => _picked = picked, locked: _channel);
        var link = Command("Link these channels", () =>
        {
            if (_vm.ChannelLinks.FreeIndex is not { } index) return;
            ushort channels = Selected();
            (_creating, _picked, _editing) = (false, null, index);
            Commit(_vm.ChannelLinks.Starting(channels, _input), index);
        }, accent: true);
        _repaint.Add(() => link.IsEnabled = CsChannelLayout.Count(Selected()) > 1);
        Buttons(_creating ? Command("Back", () => { (_creating, _picked) = (false, null); Refresh(); }) : null, link);
    }

    // ── Edit ──

    private void BuildEdit(int index)
    {
        ChannelLink Link() => _vm.ChannelLinks[index];
        var holding = Holding;

        Heading("Linked channels");
        if (holding.Count > 1)
        {
            var choose = new ComboBox
            {
                Header = $"{_vm.LinkChannelName(_channel)} is in {holding.Count} links. Choose which one to show:",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            foreach (int i in holding) choose.Items.Add(_vm.LinkTitle(_vm.ChannelLinks[i]));
            choose.SelectedIndex = holding.IndexOf(index);
            choose.SelectionChanged += (_, _) =>
            {
                if (choose.SelectedIndex < 0 || holding[choose.SelectedIndex] == index) return;
                SaveName();
                _editing = holding[choose.SelectedIndex];
                Refresh();
            };
            _page.Children.Add(choose);
        }

        var name = new TextBox { Header = "Name of this link (optional)", Text = Link().Name, MaxLength = ChannelLink.NameChars };
        name.TextChanging += (box, _) =>
        {
            string cut = ChannelLink.CutName(box.Text);
            if (cut == box.Text) return;
            box.Text = cut;
            box.SelectionStart = cut.Length;
        };
        name.LostFocus += (_, _) => SaveName();
        name.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            SaveName();
        };
        (_name, _nameIndex) = (name, index);
        _page.Children.Add(name);
        _repaint.Add(() =>
        {
            name.PlaceholderText = _vm.LinkChannelList(Link().Channels);
            if (name.FocusState == FocusState.Unfocused) name.Text = Link().Name;
        });

        var differsText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var match = Command("Make them match…", () => AskWhichToKeep(Link(), index, _vm.LinkMismatch(Link())));
        var differs = new Grid { ColumnSpacing = 8 };
        differs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        differs.ColumnDefinitions.Add(new ColumnDefinition());
        differs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        differs.Children.Add(new FontIcon { Glyph = "", FontSize = 14, Foreground = SaveUi.Warning });
        Grid.SetColumn(differsText, 1);
        differs.Children.Add(differsText);
        Grid.SetColumn(match, 2);
        differs.Children.Add(match);
        _page.Children.Add(differs);
        _repaint.Add(() =>
        {
            var settings = _vm.LinkMismatch(Link());
            differs.Visibility = settings == 0 ? Visibility.Collapsed : Visibility.Visible;
            differsText.Text = $"These channels have different {ChannelLink.SettingList(settings, _input)}.";
        });

        Section("Channels in this link");
        ChannelGrid(_vm.LinkableChannels(_channel, Link().Channels), () => Link().Channels, channels =>
        {
            if (CsChannelLayout.Count(channels) < 2) AskToRemove(index, "A link needs at least two channels.");
            else Commit(Link() with { Channels = channels }, index);
        });

        Section("Settings they share");
        var rows = new StackPanel { Spacing = 4 };
        _page.Children.Add(rows);
        foreach (var setting in ChannelLink.Ordered)
            if (((_input ? ChannelLink.InputSettings : ChannelLink.OutputSettings) & setting) != 0)
                AddSetting(rows, setting, index);
        if (!_input && _vm.LimiterSupported) AddLimiter(rows, index);

        var alone = Caption("To move one channel on its own, hold Alt while you drag its slider.");
        _page.Children.Add(alone);
        _repaint.Add(() => alone.Visibility = Link().Keep != 0 ? Visibility.Visible : Visibility.Collapsed);

        var remove = Command("Remove this link", () => Remove(index));
        ToolTipService.SetToolTip(remove, "Every channel keeps its current settings.");
        var another = Command("Add another link", () => { SaveName(); _creating = true; Refresh(); });
        _repaint.Add(() =>
        {
            another.IsEnabled = _vm.ChannelLinks.FreeIndex != null;
            ToolTipService.SetToolTip(another, another.IsEnabled ? "Share other settings of this channel with different channels."
                : $"All {ChannelLinkTable.Count} links are in use.");
        });
        Buttons(remove, another);
    }

    private void AddSetting(StackPanel rows, CsLinkSettings setting, int index)
    {
        ChannelLink Link() => _vm.ChannelLinks[index];
        var check = Check(setting == CsLinkSettings.Eq ? "EQ bands" : ChannelLink.SettingName(setting, _input));
        check.Click += (_, _) =>
        {
            var link = Link();
            bool on = check.IsChecked == true;
            Change(!on ? link with { Settings = link.Settings & ~setting }
                : link with
                {
                    Settings = link.Settings | setting,
                    EqBands = setting == CsLinkSettings.Eq ? ChannelLink.AllBands : link.EqBands,
                    Keep = link.Keep | setting & ChannelLink.Keepable,
                }, index);
        };
        _repaint.Add(() => check.IsChecked = (Link().Settings & setting) != 0);

        if ((ChannelLink.Keepable & setting) == 0)
        {
            rows.Children.Add(check);
            if (setting != CsLinkSettings.Eq) return;
            var bands = new MaskChipGrid(MaskChipGrid.AllBits(ChannelLink.ShownBands), b => $"Band {b + 1}",
                (band, on) => Change(Link().WithBand(band, on), index), stretch: true);
            bands.Root.Margin = new Thickness(0, 0, 0, 4);
            rows.Children.Add(bands.Root);
            _repaint.Add(() =>
            {
                bands.Root.Visibility = (Link().Settings & CsLinkSettings.Eq) != 0 ? Visibility.Visible : Visibility.Collapsed;
                bands.SetMask(Link().EqBands);
            });
            return;
        }

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(check);
        var how = new ComboBox { FontSize = 12, Width = 225, VerticalAlignment = VerticalAlignment.Center };
        how.Items.Add("Move together, keep differences");
        how.Items.Add("Same value on every channel");
        AutomationProperties.SetName(how, $"How the channels share {ChannelLink.SettingName(setting, _input).ToLowerInvariant()}");
        Grid.SetColumn(how, 1);
        row.Children.Add(how);
        rows.Children.Add(row);
        bool painting = false;
        how.SelectionChanged += (_, _) =>
        {
            if (painting || how.SelectedIndex < 0) return;
            var link = Link();
            Commit(link with { Keep = how.SelectedIndex == 0 ? link.Keep | setting : link.Keep & ~setting }, index);
        };
        _repaint.Add(() =>
        {
            painting = true;
            how.SelectedIndex = (Link().Keep & setting) != 0 ? 0 : 1;
            how.Visibility = (Link().Settings & setting) != 0 ? Visibility.Visible : Visibility.Collapsed;
            painting = false;
        });
    }

    /// <summary>The limiter keeps groups of its own, a device setting, because its outputs
    /// share gain reduction too. This sets the group of the link's outputs.</summary>
    private void AddLimiter(StackPanel rows, int index)
    {
        List<int> Outputs() => _vm.ChannelLinks[index].List.Select(c => c - _vm.Device.NumInputChannels)
            .Where(o => o >= 0 && o < _vm.LimiterOutputs.Count).ToList();
        int? Group()
        {
            int own = Outputs().Select(o => _vm.LimiterOutputs[o].LinkGroup).FirstOrDefault(g => g != 0);
            if (own != 0) return own;
            var used = _vm.LimiterOutputs.Take(_vm.ActiveOutputs.Count).Select(o => o.LinkGroup).ToHashSet();
            for (int g = 1; g <= 4; g++) if (!used.Contains(g)) return g;
            return null;
        }

        var check = Check("Limiter");
        var note = Caption("");
        note.Margin = new Thickness(28, 0, 0, 0);
        check.Click += (_, _) =>
        {
            int group = check.IsChecked == true ? Group() ?? 0 : 0;
            foreach (int output in Outputs()) _vm.SetLimiterLinkGroup(output, group);
            Refresh();
        };
        rows.Children.Add(check);
        rows.Children.Add(note);
        _repaint.Add(() =>
        {
            var groups = Outputs().Select(o => _vm.LimiterOutputs[o].LinkGroup).ToList();
            bool on = groups.Count > 0 && groups[0] != 0 && groups.All(g => g == groups[0]);
            check.IsChecked = on;
            check.IsEnabled = on || Group() != null;
            note.Text = check.IsEnabled ? "The limiters turn these outputs down together. Saved on the device, not in the preset."
                : "All four limiter groups are in use.";
        });
    }

    // ── Storing a change ──

    /// <summary>Stores the name typed so far. The window calls it when the panel closes.</summary>
    public void SaveName()
    {
        if (_name == null || _question != null || !_vm.IsDeviceConnected || Current != _nameIndex) return;
        var link = _vm.ChannelLinks[_nameIndex];
        string text = _name.Text.Trim();
        if (link.IsActive && link.Name != text)
            _vm.SetChannelLinks(_vm.ChannelLinks.Placing(link with { Name = text }, _nameIndex));
    }

    /// <summary>Stores <paramref name="next"/>, or asks when it shares nothing any more,
    /// which removes the link.</summary>
    private void Change(ChannelLink next, int index)
    {
        next = next.Tidy();
        if (next.IsActive) Commit(next, index);
        else AskToRemove(index, "A link needs at least one shared setting.");
    }

    /// <summary>Stores a link, asking first when it takes settings from another link or has
    /// to overwrite some channels.</summary>
    private void Commit(ChannelLink link, int index, bool moving = false)
    {
        // A name still being typed would go with its field when a question replaces it.
        if (_question == null && _name != null && _nameIndex == index) link = link with { Name = _name.Text.Trim() };
        _question = null;
        var old = _vm.ChannelLinks[index];
        if (!moving && _vm.ChannelLinks.Conflicts(link, index).Links.Count > 0) { AskToMove(link, index); return; }
        bool grows = (link.Channels & ~old.Channels) != 0 || (link.Identical & ~old.Identical) != 0 || (link.EqBands & ~old.EqBands) != 0;
        var differs = grows ? _vm.LinkMismatch(link) : 0;
        if (differs != 0) { AskWhichToKeep(link, index, differs); return; }
        _vm.SetChannelLinks(_vm.ChannelLinks.Placing(link, index));
        Refresh();
    }

    private void Remove(int index)
    {
        _name = null;
        _vm.SetChannelLinks(_vm.ChannelLinks.Placing(ChannelLink.None, index));
        _close();
    }

    // ── Questions ──

    private void Ask(Action build)
    {
        SaveName();
        (_question, _asked) = (build, _vm.ChannelLinks);
        _questions++;
        Refresh();
    }

    private Button Cancel() => Command("Cancel", () => { _question = null; Refresh(); });

    private void AskToMove(ChannelLink link, int index) => Ask(() =>
    {
        var clash = _vm.ChannelLinks.Conflicts(link, index);
        string settings = ChannelLink.SettingList(clash.Settings, _input);
        bool several = System.Numerics.BitOperations.PopCount((uint)clash.Settings) > 1;
        Heading("Move settings to this link?");
        Text($"{char.ToUpperInvariant(settings[0])}{settings[1..]} {(several ? "are" : "is")} already shared in another link: "
             + $"{ChannelLink.JoinList(clash.Links.Select(i => _vm.LinkTitle(_vm.ChannelLinks[i])).ToList())}. "
             + "Each setting of a channel can be in only one link.");
        Buttons(Cancel(), Command("Move to this link", () => Commit(link, index, moving: true), accent: true));
    });

    private void AskWhichToKeep(ChannelLink link, int index, CsLinkSettings differs) => Ask(() =>
    {
        Heading("Which channel's settings should they all use?");
        Text($"These channels have different {ChannelLink.SettingList(differs, _input)}. The settings of the channel you choose "
             + $"replace those of the {(link.Count > 2 ? "others" : "other")}."
             + ((link.Settings & link.Keep & CsLinkSettings.Gain) != 0 ? $" {ChannelLink.SettingName(CsLinkSettings.Gain, _input)} is not changed." : ""));
        foreach (int c in link.List)
        {
            var keep = Command($"Use {_vm.LinkChannelName(c)}", () =>
            {
                _question = null;
                _vm.SetChannelLinks(_vm.ChannelLinks.Placing(link, index), (index, c));
                Refresh();
            });
            keep.HorizontalAlignment = HorizontalAlignment.Stretch;
            _page.Children.Add(keep);
        }
        Buttons(Cancel());
    });

    private void AskToRemove(int index, string reason) => Ask(() =>
    {
        Heading("Remove this link?");
        Text($"{reason} Every channel keeps its current settings.");
        Buttons(Cancel(), Command("Remove this link", () => { _question = null; Remove(index); }));
    });

    // ── Parts ──

    private void Heading(string text) =>
        _page.Children.Add(new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

    private void Text(string text) => _page.Children.Add(Caption(text));

    private void Section(string text)
    {
        var title = Caption(text);
        title.Margin = new Thickness(0, 4, 0, -6);
        _page.Children.Add(title);
    }

    private static TextBlock Caption(string text) =>
        new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = SaveUi.Secondary };

    private static CheckBox Check(string text) =>
        new() { Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis }, MinWidth = 0 };

    private static Button Command(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>The page's last row: a way back on the left, the way on at the right.</summary>
    private void Buttons(Button? left, Button? right = null)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        if (left != null) { left.HorizontalAlignment = HorizontalAlignment.Left; row.Children.Add(left); }
        if (right != null) { right.HorizontalAlignment = HorizontalAlignment.Right; row.Children.Add(right); }
        _page.Children.Add(row);
    }

    private void ChannelGrid(List<int> channels, Func<ushort> selected, Action<ushort> set, int locked = -1)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < channels.Count; i++)
        {
            if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int channel = channels[i];
            ushort bit = CsChannelLayout.Bit(channel);
            var check = Check(_vm.LinkChannelName(channel));
            check.IsEnabled = channel != locked;
            ToolTipService.SetToolTip(check, _vm.LinkChannelName(channel));
            check.Click += (_, _) =>
            {
                set((ushort)(check.IsChecked == true ? selected() | bit : selected() & ~bit));
                Refresh();
            };
            _repaint.Add(() => check.IsChecked = (selected() & bit) != 0);
            Grid.SetColumn(check, i % 2);
            Grid.SetRow(check, i / 2);
            grid.Children.Add(check);
        }
        _page.Children.Add(grid);
    }
}
