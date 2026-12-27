using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole;

/// <summary>
/// The channels a record acts on, edited the same way for a control, a remote
/// button, an automation's actions and triggers, and a display page: the channel picker, the band, and a
/// line for what is missing or was dropped. Ticking a channel repaints these in
/// place and never refills the card, which would close the open picker.
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    /// <summary>One record's channel fields, wherever it is kept.</summary>
    /// <param name="StoredEmpty">The device itself holds this record without any
    /// channel, which only a settings upgrade leaves behind.</param>
    /// <param name="Subject">"this control", as the tooltips name it.</param>
    private sealed record TargetFields(
        string Key, Func<int> Noun, Func<(ushort Targets, byte Band)> Read, Action<ushort, byte> Write,
        Func<bool> StoredEmpty, string Subject, string Verb = "affects");

    /// <summary>The controls of one record, for the caller to lay out.</summary>
    private sealed class TargetView
    {
        public FrameworkElement Picker = null!;
        /// <summary>The names behind a count.</summary>
        public TextBlock Names = null!;
        public ComboBox? Band;
        public TextBlock BandNote = null!;
        /// <summary>What a function change took out.</summary>
        public TextBlock Dropped = null!;
        public TextBlock Problem = null!;
        public Action Refresh = null!;
    }

    private readonly Dictionary<string, TargetView> _targetViews = new();
    private readonly Dictionary<string, string> _droppedChannels = new();

    private static string SlotKey(int slot) => $"slot {slot}";
    private static string IrKey(int sub) => $"key {sub}";
    private static string StepKey(int macro, int step) => $"step {macro} {step}";
    private static string PageKey(int page) => $"page {page}";

    private const string NoChannelsStored =
        "No channels are selected, so this does nothing. It used a channel group that was empty or did not fit.";

    // ── Records ──

    private TargetFields SlotTargets(int slot) => new(SlotKey(slot),
        () => _drafts[slot].Noun, () => (_drafts[slot].Targets, _drafts[slot].Index),
        (targets, band) =>
        {
            _drafts[slot].Targets = targets;
            _drafts[slot].Index = band;
            SanitizeDraft(slot);
            if (_channelOptions.TryGetValue(slot, out var refresh)) refresh();
            RefreshStatusIndicators();
        },
        () => _vm.CsBindings[slot] is { IsConfigured: true, Targets: 0 } live && live.Noun == _drafts[slot].Noun,
        "this control");

    private TargetFields IrTargets(int sub) => new(IrKey(sub),
        () => _irDrafts[sub].Noun, () => (_irDrafts[sub].Targets, _irDrafts[sub].Index),
        (targets, band) =>
        {
            _irDrafts[sub].Targets = targets;
            _irDrafts[sub].Index = band;
            UpdateIrTitle(sub);
            RefreshIrApply(sub);
        },
        () => _vm.CsIrCommands[sub] is { IsConfigured: true, Targets: 0 } live && live.Noun == _irDrafts[sub].Noun,
        "this button");

    private TargetFields StepTargets(int macro, int step) => new(StepKey(macro, step),
        () => _macroDrafts[macro].Steps[step].Noun,
        () => (_macroDrafts[macro].Steps[step].Targets, _macroDrafts[macro].Steps[step].Index),
        (targets, band) =>
        {
            _macroDrafts[macro].Steps[step].Targets = targets;
            _macroDrafts[macro].Steps[step].Index = band;
            RefreshMacroIndicators();
        },
        () => step < _vm.CsMacros[macro].StepCount && _vm.CsMacros[macro].Steps[step] is { Targets: 0 } live
              && live.Noun == _macroDrafts[macro].Steps[step].Noun,
        "this action");

    private TargetFields PageTargets(int page) => new(PageKey(page),
        () => PageAt(page).Noun, () => (PageAt(page).Targets, PageAt(page).Index),
        (targets, band) =>
        {
            var next = PageAt(page).Clone();
            next.Targets = targets;
            next.Index = band;
            _ = ApplyDisplayPageAsync(page, next);
        },
        () => _vm.CsDisplayPages[page] is { IsActive: true, Targets: 0 } live && live.Noun == PageAt(page).Noun,
        "this page", "shows");

    // ── Controls ──

    private TargetView CreateTargetView(TargetFields f, CsNounDesc nd)
    {
        var view = new TargetView
        {
            Names = Note(), BandNote = Note(), Dropped = Note(), Problem = WarningLine(""),
        };
        view.BandNote.Text = "Crossover bands appear when only outputs are selected.";

        void Set(ushort targets, byte band)
        {
            _droppedChannels.Remove(f.Key);
            f.Write(targets, band);
            view.Refresh();
        }

        Action refreshPicker;
        if (nd.TargetKind == CsTarget.Aux)
        {
            var combo = new ComboBox { MinWidth = 180, PlaceholderText = "Choose..." };
            combo.SelectionChanged += (_, _) =>
            {
                if (_building || combo.SelectedItem is not ComboBoxItem { Tag: int slot }) return;
                Set(CsChannelLayout.Bit(slot), 0);
            };
            view.Picker = combo;
            ToolTipService.SetToolTip(combo, $"Which auxiliary output {f.Subject} {f.Verb}.");
            refreshPicker = () =>
            {
                var chosen = CsChannelLayout.List(f.Read().Targets);
                // One no longer on the list still shows, so what the record holds can be seen.
                FillCombo(combo, AuxSlots(f.Noun()).Union(chosen).Order().Select(s => (s, ChannelLabel(CsTarget.Aux, s))).ToList(),
                    chosen.Count == 1 ? chosen[0] : -1);
            };
        }
        else
        {
            var picker = new CsChannelPicker(
                () => new(_vm.CsLayout, nd, f.Noun(), f.Read().Band, f.Read().Targets),
                t => ChannelLabel(nd.TargetKind, t), targets => Set(targets, f.Read().Band));
            view.Picker = picker.Button;
            refreshPicker = picker.Refresh;
        }

        if (nd.HasBand)
        {
            var combo = new ComboBox { MinWidth = 180 };
            combo.SelectionChanged += (_, _) =>
            {
                if (_building || combo.SelectedItem is not ComboBoxItem { Tag: int band }) return;
                Set(f.Read().Targets, (byte)band);
            };
            view.Band = combo;
        }

        view.Refresh = () =>
        {
            var (targets, band) = f.Read();
            int noun = f.Noun();
            var layout = _vm.CsLayout;
            refreshPicker();
            Show(view.Names, layout.CollapsedNames(targets, nd, noun, band, t => ChannelLabel(nd.TargetKind, t)));
            if (view.Band is { } combo)
            {
                FillCombo(combo, layout.Bands(nd, noun, targets).Select(b => (b, CsNounInfo.BandName(b))).ToList(), band);
                ToolTipService.SetToolTip(combo, $"Which filter band {f.Subject} {f.Verb}"
                    + (CsChannelLayout.Count(targets) > 1 ? ", on every selected channel." : "."));
            }
            view.BandNote.Visibility = Vis(layout.InputsHideCrossover(targets, nd, noun));
            Show(view.Dropped, _droppedChannels.GetValueOrDefault(f.Key));
            Show(view.Problem, layout.Problem(targets, nd, noun, band) is not { } problem ? null
                : nd.TargetKind == CsTarget.Aux && AuxSlots(noun).Count == 0 ? NoAuxOutput(noun)
                : targets == 0 && f.StoredEmpty() ? NoChannelsStored
                : problem + ".");
        };
        view.Refresh();
        _targetViews[f.Key] = view;
        return view;

        static TextBlock Note() => new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush };
        static void Show(TextBlock line, string? text)
        {
            line.Text = text ?? "";
            line.Visibility = Vis(!string.IsNullOrEmpty(text));
        }
    }

    /// <summary>The channel and band rows of a card.</summary>
    private FrameworkElement BuildTargetRows(TargetFields f, CsNounDesc nd)
    {
        var view = CreateTargetView(f, nd);
        bool aux = nd.TargetKind == CsTarget.Aux;
        // Under the control, past the label column.
        view.Names.Margin = view.BandNote.Margin = new Thickness(LabelWidth + 12, -4, 0, 0);

        var panel = new StackPanel { Spacing = 8 };
        var row = Row(aux ? "Auxiliary output" : "Channels", view.Picker);
        ToolTipService.SetToolTip((TextBlock)row.Children[0],
            $"Which {(aux ? "auxiliary output" : "channels")} {f.Subject} {f.Verb}.");
        panel.Children.Add(row);
        panel.Children.Add(view.Names);
        if (view.Band != null)
        {
            panel.Children.Add(Row("EQ band", view.Band));
            panel.Children.Add(view.BandNote);
        }
        panel.Children.Add(view.Dropped);
        panel.Children.Add(view.Problem);
        return panel;
    }

    /// <summary>Make a combo list these items and select one, touching only what
    /// differs so an open list stays put.</summary>
    private void FillCombo(ComboBox combo, List<(int Tag, string Label)> items, int selected)
    {
        bool wasBuilding = _building;
        _building = true;
        try
        {
            if (!combo.Items.OfType<ComboBoxItem>().Select(i => (int)i.Tag).SequenceEqual(items.Select(i => i.Tag)))
            {
                combo.Items.Clear();
                foreach (var (tag, label) in items) combo.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
            }
            for (int i = 0; i < items.Count; i++)
                if (combo.Items[i] is ComboBoxItem item && !Equals(item.Content, items[i].Label)) item.Content = items[i].Label;
            combo.SelectedIndex = items.FindIndex(i => i.Tag == selected);
        }
        finally { _building = wasBuilding; }
    }

    private void RefreshTargetViews()
    {
        foreach (var view in _targetViews.Values) view.Refresh();
    }

    private void RemoveTargetView(string key)
    {
        _targetViews.Remove(key);
        _droppedChannels.Remove(key);
    }

    // ── Rules ──

    /// <summary>Slots holding a live aux output this noun can drive (a level needs
    /// a dimmable one).</summary>
    private List<int> AuxSlots(int noun)
    {
        var slots = new List<int>();
        for (int s = 0; s < _vm.CsSlotCount; s++)
        {
            var t = _vm.CsBindings[s].Type;
            if (t == CsType.AuxPwm || (t == CsType.AuxOut && noun != (int)CsNoun.AuxLevel)) slots.Add(s);
        }
        return slots;
    }

    private static string NoAuxOutput(int noun) =>
        $"No {(noun == (int)CsNoun.AuxLevel ? "dimmable" : "auxiliary")} output to point at yet. "
        + "Add one on the Auxiliary Outputs page, then choose it here.";

    /// <summary>A record's channels and band after its function changes: what still
    /// fits, or a first choice where the old function had none. Says what had to
    /// go. A null <paramref name="oldNoun"/> is a new record.</summary>
    private (ushort Targets, byte Band) Retarget(string key, int? oldNoun, int noun, ushort targets, byte band)
    {
        _droppedChannels.Remove(key);
        if (_vm.CsNounDescFor(noun) is not { } nd) return (0, 0);
        var old = oldNoun is int o ? _vm.CsNounDescFor(o) : null;
        var next = _vm.CsLayout.Retarget(targets, band, old, nd, noun);
        if (nd.TargetKind == CsTarget.Aux)
        {
            var slots = AuxSlots(noun);
            next.Targets &= CsChannelLayout.Mask(slots);
            if (next.Targets == 0) next.Targets = CsChannelLayout.Mask(slots.Take(1));
        }
        if (old != null && next.Dropped.Count > 0)
            _droppedChannels[key] = $"{string.Join(", ", next.Dropped.Select(t => ChannelLabel(old.TargetKind, t)))} removed. "
                                    + $"{CsNounInfo.Name(noun)} does not apply there.";
        return (next.Targets, next.Band);
    }

    /// <summary>Why a record can't be applied because of its channels, or null.</summary>
    private string? TargetProblem(int noun, ushort targets, byte band) =>
        _vm.CsNounDescFor(noun) is { } nd ? _vm.CsLayout.Problem(targets, nd, noun, band) : null;
}
