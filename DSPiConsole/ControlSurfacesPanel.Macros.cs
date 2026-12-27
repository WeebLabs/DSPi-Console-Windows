using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Settings;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// Macros: a sequence of up to eight delayed steps a button, remote key or this
/// page can run. An Apply writes the whole macro, which the device stores by
/// itself; what it does while the records go over is in
/// <see cref="ViewModels.MainViewModel.SetCsMacro"/>.
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    private readonly CsMacro[] _macroDrafts = new CsMacro[CsLimits.MaxMacros];

    private readonly HashSet<int> _macroExpanded = new();
    // A slot is "shown" once it holds something or the user just added it, so a
    // freshly added (still empty) card doesn't vanish before its first Apply.
    private readonly HashSet<int> _macroAdded = new();

    private int? _applyingMacro;

    // Live handles refreshed without a section rebuild: the pieces that change on
    // every edit (pill, title, summary, Apply) and the macro Run button.
    private readonly Dictionary<int, (Border Pill, Ellipse Dot, TextBlock Label)> _macroPills = new();
    private readonly Dictionary<int, (TextBlock Title, TextBlock Summary)> _macroLabels = new();
    private readonly Dictionary<int, Button> _macroApply = new();
    private readonly Dictionary<int, Button> _macroFireButtons = new();

    // Macro card internals. Every edit inside a card updates these in place: only
    // adding or removing a whole macro touches the section panel.
    private readonly Dictionary<int, FrameworkElement> _macroCards = new();
    private readonly Dictionary<int, TextBox> _macroNameBoxes = new();
    private readonly Dictionary<int, StackPanel> _macroStepHosts = new();
    private readonly Dictionary<int, TextBlock> _macroEmptyHints = new();
    private readonly Dictionary<int, Button> _macroAddStep = new();
    private readonly Dictionary<(int Macro, int Step), MacroStepCard> _macroStepCards = new();

    /// <summary>The mutable parts of one macro-step card: its editor rows (refilled
    /// on a noun/action change) and the header chrome whose enabled state depends on
    /// the step's position in the sequence.</summary>
    private sealed class MacroStepCard
    {
        public FrameworkElement Card = null!;
        public StackPanel Rows = null!;
        public Button Up = null!;
        public Button Down = null!;
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _macroPoll;
    private int _macroPollTicks;
    private const int MacroPollFastMs = 400;
    private const int MacroPollSlowMs = 2000;
    private const int MacroPollFastTicks = 25;   // ~10 s of close watching

    // Segoe Fluent Icons: reorder chevrons on a macro step.
    private const string GlyphChevronUp = "";
    private const string GlyphChevronDown = "";

    private bool MacroShown(int idx) => _macroDrafts[idx].IsConfigured || _macroAdded.Contains(idx);

    private int FirstFreeMacro()
    {
        for (int i = 0; i < _vm.CsMacroMax; i++)
            if (!MacroShown(i)) return i;
        return -1;
    }

    // ── Cards ────────────────────────────────────────────────────────────────

    private void RebuildMacroCards()
    {
        _building = true;
        try
        {
            MacrosPanel.Children.Clear();
            _macroCards.Clear();
            _macroPills.Clear();
            _macroLabels.Clear();
            _macroApply.Clear();
            _macroFireButtons.Clear();
            _macroNameBoxes.Clear();
            _macroStepHosts.Clear();
            _macroEmptyHints.Clear();
            _macroAddStep.Clear();
            _macroStepCards.Clear();
            _targetViews.Clear();
            for (int i = 0; i < _vm.CsMacroMax; i++)
                if (MacroShown(i)) MacrosPanel.Children.Add(BuildMacroCard(i));
        }
        finally { _building = false; }
        UpdateMacrosChrome();
    }

    private void UpdateMacrosChrome()
    {
        int shown = _macroCards.Count;
        MacrosHeading.Text = shown > 0 ? $"{shown} of {_vm.CsMacroMax} macros in use" : "";
        MacrosEmptyHint.Visibility = Vis(shown == 0);
        AddMacroButton.IsEnabled = FirstFreeMacro() >= 0;
    }

    /// <summary>Build one macro's card and insert it at its slot-ordered position,
    /// leaving the other cards untouched.</summary>
    private void InsertMacroCard(int idx)
    {
        int pos = 0;
        for (int i = 0; i < idx; i++) if (_macroCards.ContainsKey(i)) pos++;
        _building = true;
        try { MacrosPanel.Children.Insert(pos, BuildMacroCard(idx)); }
        finally { _building = false; }
        UpdateMacrosChrome();
    }

    /// <summary>Remove one macro's card element and drop its handles.</summary>
    private void RemoveMacroCard(int idx)
    {
        if (_macroCards.TryGetValue(idx, out var card)) MacrosPanel.Children.Remove(card);
        _macroCards.Remove(idx);
        _macroPills.Remove(idx);
        _macroLabels.Remove(idx);
        _macroApply.Remove(idx);
        _macroFireButtons.Remove(idx);
        _macroNameBoxes.Remove(idx);
        _macroStepHosts.Remove(idx);
        _macroEmptyHints.Remove(idx);
        _macroAddStep.Remove(idx);
        foreach (var key in _macroStepCards.Keys.Where(k => k.Macro == idx).ToList())
            RemoveStepHandles(idx, key.Step);
        UpdateMacrosChrome();
    }

    private void RemoveStepHandles(int idx, int step)
    {
        _macroStepCards.Remove((idx, step));
        RemoveTargetView(StepKey(idx, step));
    }

    private FrameworkElement BuildMacroCard(int idx)
    {
        var draft = _macroDrafts[idx];
        var expander = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _macroExpanded.Contains(idx),
        };
        expander.Expanding += (_, _) => { _macroExpanded.Add(idx); Reveal.Bring(expander); };
        expander.Collapsed += (_, _) => _macroExpanded.Remove(idx);

        expander.Header = BuildMacroHeader(idx);

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };

        var nameBox = new TextBox { PlaceholderText = "Name", Text = draft.Name, MinWidth = 220 };
        nameBox.LostFocus += (_, _) => CommitMacroName(idx, nameBox.Text);
        nameBox.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) CommitMacroName(idx, nameBox.Text); };
        _macroNameBoxes[idx] = nameBox;
        body.Children.Add(Row("Name", nameBox));

        // Steps live in their own host panel so one can be appended or dropped
        // without disturbing the rest of the card.
        var stepHost = new StackPanel { Spacing = 8 };
        _macroStepHosts[idx] = stepHost;
        for (int s = 0; s < draft.StepCount; s++)
            stepHost.Children.Add(BuildMacroStepCard(idx, s));
        body.Children.Add(stepHost);

        var hint = new TextBlock
        {
            Text = "No steps yet. Each step fires one parameter change after its own delay.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = SecondaryBrush,
        };
        _macroEmptyHints[idx] = hint;
        body.Children.Add(hint);

        var addStep = new Button { Content = "Add Step", HorizontalAlignment = HorizontalAlignment.Left };
        addStep.Click += (_, _) => AddMacroStep(idx);
        _macroAddStep[idx] = addStep;
        body.Children.Add(addStep);

        body.Children.Add(BuildMacroApplyRow(idx));
        expander.Content = body;
        _macroCards[idx] = expander;
        UpdateMacroStepChrome(idx);
        return expander;
    }

    /// <summary>Refresh what depends on a macro's step count and step positions:
    /// the reorder buttons, the empty hint, the Add Step button, and the header.
    /// Nothing is rebuilt.</summary>
    private void UpdateMacroStepChrome(int idx)
    {
        int count = _macroDrafts[idx].StepCount;
        for (int s = 0; s < count; s++)
        {
            if (!_macroStepCards.TryGetValue((idx, s), out var step)) continue;
            step.Up.IsEnabled = s > 0;
            step.Down.IsEnabled = s < count - 1;
        }
        if (_macroEmptyHints.TryGetValue(idx, out var hint))
            hint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_macroAddStep.TryGetValue(idx, out var add))
            add.IsEnabled = count < _vm.CsMacroStepMax;
        RefreshMacroIndicators();
    }

    /// <summary>Reflect the draft back into an existing macro card — after an Apply
    /// or a Revert — by adding or dropping step cards at the end and refilling the
    /// rest in place, instead of rebuilding the card.</summary>
    private void SyncMacroCard(int idx)
    {
        if (!_macroCards.ContainsKey(idx) || !_macroStepHosts.TryGetValue(idx, out var host))
        {
            RebuildMacroCards();
            return;
        }
        var draft = _macroDrafts[idx];
        bool wasBuilding = _building;
        _building = true;
        try
        {
            if (_macroNameBoxes.TryGetValue(idx, out var nameBox) && nameBox.Text != draft.Name)
                nameBox.Text = draft.Name;

            while (host.Children.Count > draft.StepCount)
            {
                int last = host.Children.Count - 1;
                host.Children.RemoveAt(last);
                RemoveStepHandles(idx, last);
            }
            while (host.Children.Count < draft.StepCount)
                host.Children.Add(BuildMacroStepCard(idx, host.Children.Count));
        }
        finally { _building = wasBuilding; }

        for (int s = 0; s < draft.StepCount; s++) PopulateMacroStepRows(idx, s);
        UpdateMacroStepChrome(idx);
    }

    private FrameworkElement BuildMacroHeader(int idx)
    {
        // Only what the device already holds can be fired: an unapplied draft isn't
        // there yet. While this macro is the running one the button stops it.
        var fire = new Button { Content = _vm.CsRunningMacro == idx ? "Stop" : "Run", Padding = new Thickness(12, 3, 12, 4) };
        fire.IsEnabled = (_vm.CsMacros[idx].StepCount > 0 || _vm.CsRunningMacro == idx);
        fire.Click += (_, _) => FireMacro(idx);
        _macroFireButtons[idx] = fire;

        var header = BuildRecordHeader(
            glyph: "",                                  // play
            accent: Color.FromArgb(255, 0xC9, 0x9A, 0xF0),    // soft purple
            title: MacroTitle(idx),
            summary: MacroSummary(idx),
            statusText: MacroStatusText(idx),
            statusColor: MacroStatusColor(idx),
            onDelete: () => RemoveMacro(idx),
            extra: fire,
            pill: out var pill,
            labels: out var labels);
        _macroPills[idx] = pill;
        _macroLabels[idx] = labels;
        return header;
    }

    private string MacroTitle(int idx) =>
        _macroDrafts[idx].Name.Length > 0 ? _macroDrafts[idx].Name : $"Macro {idx + 1}";

    private FrameworkElement BuildMacroStepCard(int macro, int step)
    {
        var draft = _macroDrafts[macro].Steps[step];
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var sb) && sb is Brush sbr
                ? sbr : new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            Padding = new Thickness(10, 8, 10, 10),
        };
        var panel = new StackPanel { Spacing = 8 };

        // Step header: ordinal, reorder, remove.
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new TextBlock
        {
            Text = $"Step {step + 1}",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 0);
        head.Children.Add(label);
        var up = StepIconButton(GlyphChevronUp, "Move up", step > 0, () => MoveMacroStep(macro, step, -1), 1);
        var down = StepIconButton(GlyphChevronDown, "Move down", step < _macroDrafts[macro].StepCount - 1,
            () => MoveMacroStep(macro, step, +1), 2);
        head.Children.Add(up);
        head.Children.Add(down);
        head.Children.Add(StepIconButton("", "Remove this step", true, () => RemoveMacroStep(macro, step), 3));
        panel.Children.Add(head);

        // The editable rows live in their own panel so a noun or action change can
        // refill just this step in place, the way a binding card refills its body.
        var rows = new StackPanel { Spacing = 8 };
        panel.Children.Add(rows);
        _macroStepCards[(macro, step)] = new MacroStepCard
        {
            Card = card, Rows = rows, Up = up, Down = down,
        };
        PopulateMacroStepRows(macro, step);

        card.Child = panel;
        return card;
    }

    /// <summary>Fill (or refill) one macro step's editor rows in place. Used instead
    /// of rebuilding the macro card when only this step's own options change, so the
    /// card keeps its scroll position and the other steps are left alone.</summary>
    private void PopulateMacroStepRows(int macro, int step)
    {
        if (!_macroStepCards.TryGetValue((macro, step), out var card)) return;
        var panel = card.Rows;
        bool wasBuilding = _building;
        _building = true;
        try
        {
            panel.Children.Clear();
            _targetViews.Remove(StepKey(macro, step));
            var draft = _macroDrafts[macro].Steps[step];

            TextBox delayBox = null!;
            delayBox = NumberField(draft.PreDelaySeconds, CsUnit.None, v =>
            {
                var s = _macroDrafts[macro].Steps[step];
                s.PreDelaySeconds = v;
                // The wire field is 10 ms units capped at ~10.9 minutes, so echo
                // what was actually stored instead of leaving a typed -5 or 9999
                // on screen that the step doesn't hold.
                if (Math.Abs(s.PreDelaySeconds - v) > 0.0005)
                    delayBox.Text = FormatNumber(s.PreDelaySeconds);
                RefreshMacroIndicators();
            });
            ToolTipService.SetToolTip(delayBox,
                "Wait this long before running the step (10 ms resolution, up to 655 s)");
            panel.Children.Add(Row("Delay (s)", delayBox));

            panel.Children.Add(BuildMacroStepNounRow(macro, step, draft));

            var nd = _vm.CsNounDescFor(draft.Noun);
            if (nd != null)
            {
                var actions = MacroStepActions(nd);
                if (actions.Count > 1)
                    panel.Children.Add(BuildMacroStepActionRow(macro, step, draft, actions));

                if (nd.IsTargeted) panel.Children.Add(BuildTargetRows(StepTargets(macro, step), nd));
                var operand = BuildMacroStepOperand(macro, step, nd);
                if (operand != null) panel.Children.Add(operand);
                if (nd.Kind == CsKind.Enum && (CsAction)draft.Action is CsAction.Inc or CsAction.Dec)
                {
                    var wrap = new CheckBox
                    {
                        Content = "Wrap around at the ends",
                        IsChecked = (draft.Flags & CsFlags.Wrap) != 0,
                    };
                    wrap.Checked += (_, _) =>
                    { _macroDrafts[macro].Steps[step].Flags |= CsFlags.Wrap; RefreshMacroIndicators(); };
                    wrap.Unchecked += (_, _) =>
                    { _macroDrafts[macro].Steps[step].Flags &= ~CsFlags.Wrap; RefreshMacroIndicators(); };
                    panel.Children.Add(wrap);
                }
            }
        }
        finally { _building = wasBuilding; }
        RefreshMacroIndicators();
    }

    private FrameworkElement BuildMacroStepNounRow(int macro, int step, CsMacroStep draft)
    {
        var nounCombo = new ComboBox { MinWidth = 200 };
        int selected = -1, i2 = 0;
        foreach (var (noun, _) in MacroStepNouns())
        {
            nounCombo.Items.Add(new ComboBoxItem { Content = CsNounInfo.Name(noun), Tag = noun });
            if (noun == draft.Noun) selected = i2;
            i2++;
        }
        nounCombo.SelectedIndex = selected;
        nounCombo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (nounCombo.SelectedItem is ComboBoxItem it && it.Tag is int noun)
            {
                var s = _macroDrafts[macro].Steps[step];
                (s.Targets, s.Index) = Retarget(StepKey(macro, step), s.Noun, noun, s.Targets, s.Index);
                s.Noun = (byte)noun;
                var acts = _vm.CsNounDescFor(noun) is { } nd2 ? MacroStepActions(nd2) : new List<CsAction>();
                s.Action = acts.Count > 0 ? (byte)acts[0] : (byte)0;
                s.Value = 0; s.Step = 0;
                s.Flags &= ~CsFlags.Wrap;
                PopulateMacroStepRows(macro, step);
            }
        };
        return Row("Controls", nounCombo);
    }

    private FrameworkElement BuildMacroStepActionRow(int macro, int step, CsMacroStep draft,
                                                     List<CsAction> actions)
    {
        var actionCombo = new ComboBox { MinWidth = 160 };
        int sel = 0;
        for (int i = 0; i < actions.Count; i++)
        {
            actionCombo.Items.Add(new ComboBoxItem { Content = ActionName(actions[i]), Tag = actions[i] });
            if ((byte)actions[i] == draft.Action) sel = i;
        }
        actionCombo.SelectedIndex = sel;
        actionCombo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (actionCombo.SelectedItem is ComboBoxItem it && it.Tag is CsAction a)
            {
                var s = _macroDrafts[macro].Steps[step];
                s.Action = (byte)a;
                s.Value = 0; s.Step = 0;
                if (a is not (CsAction.Inc or CsAction.Dec)) s.Flags &= ~CsFlags.Wrap;
                PopulateMacroStepRows(macro, step);
            }
        };
        return Row("Action", actionCombo);
    }

    private static Button StepIconButton(string glyph, string tip, bool enabled, Action onClick, int column)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2, 6, 2),
            IsEnabled = enabled,
        };
        ToolTipService.SetToolTip(b, tip);
        b.Click += (_, _) => onClick();
        Grid.SetColumn(b, column);
        return b;
    }

    private FrameworkElement? BuildMacroStepOperand(int macro, int step, CsNounDesc nd)
    {
        var draft = _macroDrafts[macro].Steps[step];
        var action = (CsAction)draft.Action;

        // Every one of these writes the draft, so each has to re-run the dirty
        // check: the card's Apply button is enabled from it.
        if (action is CsAction.Inc or CsAction.Dec)
        {
            string label = CsWire.UnitStepsInOctaves(nd.Unit) ? "Step (octaves)"
                : nd.Unit == CsUnit.None ? "Step (positions)" : StepLabel(nd.Unit);
            var box = NumberField(CsWire.DecodeStep(draft.Step, nd.Unit), CsUnit.None, v =>
            {
                _macroDrafts[macro].Steps[step].Step = CsWire.EncodeStep(v, nd.Unit);
                RefreshMacroIndicators();
            });
            return Row(label, box);
        }
        if (action != CsAction.Set) return null;   // Toggle / Trigger take no operand

        if (nd.Kind == CsKind.Bool)
        {
            var combo = new ComboBox { MinWidth = 120 };
            combo.Items.Add(new ComboBoxItem { Content = "Off", Tag = (short)0 });
            combo.Items.Add(new ComboBoxItem { Content = "On", Tag = (short)1 });
            combo.SelectedIndex = draft.Value != 0 ? 1 : 0;
            combo.SelectionChanged += (_, _) =>
            {
                if (_building) return;
                if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v)
                {
                    _macroDrafts[macro].Steps[step].Value = v;
                    RefreshMacroIndicators();
                }
            };
            return Row("Value", combo);
        }
        if (nd.Kind == CsKind.Enum)
        {
            var combo = new ComboBox { MinWidth = 120 };
            for (int i = 0; i < Math.Max(1, (int)nd.EnumCount); i++)
                combo.Items.Add(new ComboBoxItem { Content = EnumLabel(draft.Noun, i), Tag = (short)i });
            combo.SelectedIndex = Math.Clamp((int)draft.Value, 0, Math.Max(0, nd.EnumCount - 1));
            combo.SelectionChanged += (_, _) =>
            {
                if (_building) return;
                if (combo.SelectedItem is ComboBoxItem it && it.Tag is short v)
                {
                    _macroDrafts[macro].Steps[step].Value = v;
                    RefreshMacroIndicators();
                }
            };
            return Row("Value", combo);   // a step's noun is never the macro noun
        }
        var num = NumberField(CsWire.DecodeValue(draft.Value, nd.Unit), nd.Unit, v =>
        {
            _macroDrafts[macro].Steps[step].Value = CsWire.EncodeValue(v, nd.Unit);
            RefreshMacroIndicators();
        });
        return Row(ValueLabel(nd.Unit), num);
    }

    private FrameworkElement BuildMacroApplyRow(int idx)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var revert = new Button { Content = "Revert" };
        revert.Click += (_, _) =>
        {
            SeedMacroDraftFrom(idx);
            SyncMacroCard(idx);
        };
        var apply = new Button { Content = "Apply", Style = AccentStyle };
        apply.Click += (_, _) => _ = ApplyMacroAsync(idx);
        _macroApply[idx] = apply;
        panel.Children.Add(revert);
        panel.Children.Add(apply);
        return panel;
    }

    private void CommitMacroName(int idx, string text)
    {
        _macroDrafts[idx].Name = (text ?? "").Trim();
        RefreshMacroIndicators();
    }

    private void OnAddMacroClick(object sender, RoutedEventArgs e)
    {
        int idx = FirstFreeMacro();
        if (idx < 0) return;
        _macroDrafts[idx] = new CsMacro();
        _macroAdded.Add(idx);
        _macroExpanded.Add(idx);
        InsertMacroCard(idx);
        if (_macroCards.TryGetValue(idx, out var card)) Reveal.Bring(card);
    }

    private async void RemoveMacro(int idx)
    {
        bool wasLive = _vm.CsMacros[idx].IsConfigured;
        _macroDrafts[idx] = new CsMacro();
        _macroAdded.Remove(idx);
        _macroExpanded.Remove(idx);
        RemoveMacroCard(idx);
        if (!wasLive) return;

        byte status = await Task.Run(() => _vm.SetCsMacro(idx, new CsMacro()));
        SeedMacroDraftFrom(idx);
        if (MacroShown(idx) && !_macroCards.ContainsKey(idx)) InsertMacroCard(idx);
        RefreshStatusIndicators();
        RaiseStateChanged();
        if (status != CsStatus.Success) ShowToast(CsStatus.Message(status));
    }

    /// <summary>Append a step: one new card joins the step host, nothing else in the
    /// macro card is touched.</summary>
    private void AddMacroStep(int idx)
    {
        var macro = _macroDrafts[idx];
        if (macro.StepCount >= _vm.CsMacroStepMax) return;
        if (!_macroStepHosts.TryGetValue(idx, out var host)) { SyncMacroCard(idx); return; }

        var step = new CsMacroStep();
        var noun = MacroStepNouns().FirstOrDefault();
        if (noun.nd != null)
        {
            step.Noun = (byte)noun.noun;
            var acts = MacroStepActions(noun.nd);
            step.Action = acts.Count > 0 ? (byte)acts[0] : (byte)0;
            (step.Targets, step.Index) = Retarget(StepKey(idx, macro.StepCount), null, noun.noun, 0, 0);
        }
        int at = macro.StepCount;
        macro.Steps[at] = step;
        macro.StepCount++;

        _building = true;
        try { host.Children.Add(BuildMacroStepCard(idx, at)); }
        finally { _building = false; }
        UpdateMacroStepChrome(idx);
    }

    /// <summary>Remove a step. The steps after it shift up one, so their cards are
    /// refilled with the shifted data and the now-surplus last card is dropped —
    /// the cards above the removal never move.</summary>
    private void RemoveMacroStep(int idx, int step)
    {
        var macro = _macroDrafts[idx];
        if (step < 0 || step >= macro.StepCount) return;
        if (!_macroStepHosts.TryGetValue(idx, out var host)) { SyncMacroCard(idx); return; }

        ClearStepNotes(idx);
        for (int s = step; s < macro.StepCount - 1; s++)
            macro.Steps[s] = macro.Steps[s + 1];
        macro.Steps[macro.StepCount - 1] = new CsMacroStep();
        macro.StepCount--;

        int last = host.Children.Count - 1;
        if (last >= 0)
        {
            host.Children.RemoveAt(last);
            RemoveStepHandles(idx, last);
        }
        for (int s = step; s < macro.StepCount; s++) PopulateMacroStepRows(idx, s);
        UpdateMacroStepChrome(idx);
    }

    /// <summary>Swap a step with its neighbour: both cards are refilled with the
    /// swapped data in place, so neither card is recreated.</summary>
    private void MoveMacroStep(int idx, int step, int delta)
    {
        var macro = _macroDrafts[idx];
        int dest = step + delta;
        if (step < 0 || step >= macro.StepCount || dest < 0 || dest >= macro.StepCount) return;
        ClearStepNotes(idx);
        (macro.Steps[step], macro.Steps[dest]) = (macro.Steps[dest], macro.Steps[step]);
        PopulateMacroStepRows(idx, step);
        PopulateMacroStepRows(idx, dest);
        UpdateMacroStepChrome(idx);
    }

    /// <summary>What a function change dropped is noted by a step's position, which
    /// is about to change.</summary>
    private void ClearStepNotes(int idx)
    {
        for (int s = 0; s < CsLimits.MaxMacroSteps; s++) _droppedChannels.Remove(StepKey(idx, s));
        RefreshTargetViews();
    }

    private async Task ApplyMacroAsync(int idx)
    {
        if (_applyingMacro != null) return;
        _applyingMacro = idx;
        RefreshMacroIndicators();

        var macro = _macroDrafts[idx].Clone();
        byte status = await Task.Run(() => _vm.SetCsMacro(idx, macro));

        _applyingMacro = null;
        // A refused one is put back as it was on the device; the draft stays, so
        // the user still has their whole sequence to correct.
        if (status == CsStatus.Success) SeedMacroDraftFrom(idx);
        SyncMacroCard(idx);
        // Bindings and remote buttons that fire a macro show its name.
        RefreshStatusIndicators();
        RaiseStateChanged();
        if (status != CsStatus.Success) ShowToast(CsStatus.Message(status));
    }

    private async void FireMacro(int idx)
    {
        // Firing the running macro cancels it at its current step boundary; the
        // Run button doubles as Stop while it is the one running.
        bool running = _vm.CsRunningMacro == idx;
        byte status = await Task.Run(() => running ? Cancel() : _vm.CsMacroFire(idx));
        RefreshMacroIndicators();
        if (!running)
        {
            if (status != CsStatus.Success) ShowToast(CsStatus.Message(status));
            else StartMacroPoll();
        }

        byte Cancel() { _vm.CsMacroCancel(); return CsStatus.Success; }
    }

    /// <summary>Poll the extended status while a macro runs. Macro progress is the
    /// one piece of CS state the firmware doesn't push a notification for, and a
    /// sequence with long pre-delays can run for minutes.</summary>
    private void StartMacroPoll()
    {
        _macroPoll ??= DispatcherQueue.CreateTimer();
        if (_macroPoll.IsRunning) return;
        _macroPollTicks = 0;
        _macroPoll.Interval = TimeSpan.FromMilliseconds(MacroPollFastMs);
        _macroPoll.Tick += OnMacroPollTick;
        _macroPoll.Start();
    }

    private readonly DSPiConsole.Core.InFlightGate _macroPollGate = new();

    private async void OnMacroPollTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        // One read at a time: the timer keeps ticking while this one awaits.
        if (!_macroPollGate.TryEnter()) return;
        bool alive;
        // A read that fails (unplugged mid-run, device wedged) would otherwise
        // leave the last "running" reading in place and poll forever.
        try { alive = await Task.Run(() => _vm.RefreshCsExtStatus()); }
        finally { _macroPollGate.Exit(); }
        RefreshMacroIndicators();
        if (!alive || _vm.CsRunningMacro == null) { StopMacroPoll(); return; }

        // A step's pre-delay reaches ~10.9 minutes, so a macro can legitimately
        // run for a long time. Watch it closely at first, then ease off rather
        // than keep a twice-a-second transfer going for minutes.
        if (++_macroPollTicks == MacroPollFastTicks)
            sender.Interval = TimeSpan.FromMilliseconds(MacroPollSlowMs);
    }

    private bool MacroDirty(int idx) => !_macroDrafts[idx].WireEquals(_vm.CsMacros[idx]);

    /// <summary>A step the device would refuse for its channels.</summary>
    private bool MacroHasProblem(int idx) =>
        _macroDrafts[idx].Steps.Take(_macroDrafts[idx].StepCount).Any(s => TargetProblem(s.Noun, s.Targets, s.Index) != null);

    private string MacroSummary(int idx)
    {
        var m = _macroDrafts[idx];
        if (m.StepCount == 0) return "No steps";
        double total = 0;
        for (int s = 0; s < m.StepCount; s++) total += m.Steps[s].PreDelaySeconds;
        string steps = $"{m.StepCount} step{(m.StepCount == 1 ? "" : "s")}";
        return total > 0 ? $"{steps}  ·  {FormatNumber(total)} s total delay" : steps;
    }

    private string MacroStatusText(int idx)
    {
        if (_vm.CsRunningMacro == idx) return "Running";
        if (MacroDirty(idx)) return "Pending";
        byte health = _vm.CsExtStatus?.MacroHealth(idx) ?? CsStatus.Success;
        return health == CsStatus.Success ? "Ready" : "Invalid";
    }

    private Color MacroStatusColor(int idx) => MacroStatusText(idx) switch
    {
        "Running" => Color.FromArgb(255, 100, 200, 140),
        "Ready" => Color.FromArgb(255, 140, 160, 180),
        _ => Color.FromArgb(255, 240, 180, 90),
    };

    /// <summary>Nouns a macro step may drive: everything accepting one of the step
    /// actions, minus the macro noun itself (steps may not fire macros) and
    /// Browse/Adjust (a stored sequence that edits whatever happens to be on the
    /// display's screen is non-deterministic, and the firmware rejects it at step
    /// validation for exactly that reason).</summary>
    private IEnumerable<(int noun, CsNounDesc nd)> MacroStepNouns()
    {
        for (int n = 0; n < _vm.CsNounDescs.Count; n++)
        {
            if (n is (int)CsNoun.Macro or (int)CsNoun.PageValue) continue;
            var nd = _vm.CsNounDescs[n];
            if (nd == null || !nd.IsBindable) continue;
            if (MacroStepActions(nd).Count == 0) continue;
            yield return (n, nd);
        }
    }

    /// <summary>The macro-step action subset a noun accepts: SET, TOGGLE, INC, DEC
    /// or TRIGGER.</summary>
    private static List<CsAction> MacroStepActions(CsNounDesc nd)
    {
        var subset = new[] { CsAction.Set, CsAction.Toggle, CsAction.Inc, CsAction.Dec, CsAction.Trigger };
        return subset.Where(nd.SupportsAction).ToList();
    }

    // ── Shared card chrome ───────────────────────────────────────────────────

    /// <summary>The macro card header: tinted glyph badge, title + summary,
    /// an optional inline action button, a status pill and a delete button. Same
    /// shape as a binding card's header so the sections read as one list.
    /// The pill and the two text blocks come back out so an edit can refresh them
    /// in place instead of rebuilding the card (which would drop typing focus).</summary>
    private FrameworkElement BuildRecordHeader(string glyph, Color accent, string title, string summary,
                                               string statusText, Color statusColor, Action onDelete,
                                               FrameworkElement? extra,
                                               out (Border Pill, Ellipse Dot, TextBlock Label) pill,
                                               out (TextBlock Title, TextBlock Summary) labels)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 8, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x2A, accent.R, accent.G, accent.B)),
            Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 15,
                Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var summaryText = new TextBlock
        {
            Text = summary,
            FontSize = 11,
            Foreground = SecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        stack.Children.Add(titleText);
        stack.Children.Add(summaryText);
        labels = (titleText, summaryText);
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        if (extra != null)
        {
            extra.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(extra, 2);
            grid.Children.Add(extra);
        }

        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(dot);
        content.Children.Add(label);
        var capsule = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
        pill = (capsule, dot, label);
        SetPill(pill, statusText, statusColor);
        Grid.SetColumn(capsule, 3);
        grid.Children.Add(capsule);

        var del = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6),
        };
        ToolTipService.SetToolTip(del, "Remove");
        del.Click += (_, _) => onDelete();
        Grid.SetColumn(del, 4);
        grid.Children.Add(del);

        return grid;
    }

    // ── Status refresh ───────────────────────────────────────────────────────

    /// <summary>Refresh the macro cards' status pills and buttons. Card
    /// bodies are left alone, so an open editor keeps its focus and scroll.</summary>
    private void RefreshMacroIndicators()
    {
        foreach (var (idx, pill) in _macroPills)
            SetPill(pill, MacroStatusText(idx), MacroStatusColor(idx));
        foreach (var (idx, labels) in _macroLabels)
        {
            labels.Title.Text = MacroTitle(idx);
            labels.Summary.Text = MacroSummary(idx);
        }
        foreach (var (idx, apply) in _macroApply)
        {
            // Writing a macro is up to eight deferred SETs, which can take a
            // noticeable moment; say so rather than just going grey.
            bool inFlight = _applyingMacro == idx;
            apply.Content = inFlight ? "Applying…" : "Apply";
            apply.IsEnabled = MacroDirty(idx) && _applyingMacro == null && !MacroHasProblem(idx);
        }
        foreach (var (idx, fire) in _macroFireButtons)
        {
            // Running a macro mid-write would fire a half-written sequence.
            bool running = _vm.CsRunningMacro == idx;
            fire.IsEnabled = (_vm.CsMacros[idx].StepCount > 0 || running)
                             && _applyingMacro == null;
            fire.Content = running ? "Stop" : "Run";
            // Run fires what the device holds, not the draft on screen — worth
            // saying while the card has edits that haven't been applied.
            ToolTipService.SetToolTip(fire, running ? "Stop the running macro"
                : MacroDirty(idx) ? "Runs the version on the device — apply your changes first"
                : "Run this macro on the device");
        }
    }

    /// <summary>Stop the macro-progress poll when the window closes.</summary>
    private void StopMacroPoll()
    {
        if (_macroPoll == null) return;
        _macroPoll.Stop();
        _macroPoll.Tick -= OnMacroPollTick;
    }
}
