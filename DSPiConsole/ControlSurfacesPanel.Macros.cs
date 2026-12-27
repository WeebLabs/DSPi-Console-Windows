using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.Settings;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DSPiConsole;

/// <summary>
/// Automations: a sequence of up to eight delayed actions a button, remote key or
/// this page can run (a macro, on the wire), and what starts it by itself, which is
/// in <c>ControlSurfacesPanel.Automations.cs</c>. An Apply writes both halves, which
/// the device stores by itself; what it does while the records go over is in
/// <see cref="ViewModels.MainViewModel.SetCsMacro"/>.
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    private readonly CsMacro[] _macroDrafts = new CsMacro[CsLimits.MaxMacros];

    private readonly HashSet<int> _macroExpanded = new();
    // A slot is "shown" once it holds something or the user just added it, so a
    // freshly added card doesn't vanish before its first Apply.
    private readonly HashSet<int> _macroAdded = new();

    private int? _applyingMacro;

    private readonly Dictionary<int, AutomationCard> _macroCards = new();
    /// <summary>Why the device last refused something about an automation, said on
    /// its card until the next try.</summary>
    private readonly Dictionary<int, string> _macroNotices = new();

    /// <summary>One automation's card. Every edit updates it in place: only adding or
    /// removing a whole automation touches the section panel.</summary>
    private sealed class AutomationCard
    {
        /// <summary>Every part is there, so it can be repainted.</summary>
        public bool Built;
        public Expander Root = null!;
        public Border Badge = null!;
        public FontIcon Icon = null!;
        public (Border Pill, Ellipse Dot, TextBlock Label) Pill;
        public TextBlock Title = null!, Summary = null!;
        /// <summary>A fault or a refusal, under the summary.</summary>
        public TextBlock Notice = null!;
        public FrameworkElement Stopped = null!;
        public Button Resume = null!, Run = null!, Delete = null!, Revert = null!, Apply = null!;
        /// <summary>Beside Apply: what has to change before it can be used.</summary>
        public TextBlock Problem = null!;

        public TextBox Name = null!;
        public StackPanel ActionHost = null!;
        public TextBlock NoActions = null!;
        public TextBlock? ActionsDetail;
        public Button AddAction = null!;
        public readonly List<ActionCard> Actions = new();
        /// <summary>Null on firmware whose automations are only run by hand.</summary>
        public TriggerEditor? Triggers;
    }

    /// <summary>The mutable parts of one action: its editor rows, the ones its
    /// operation decides, and the header whose buttons depend on its position.</summary>
    private sealed class ActionCard
    {
        public TextBlock Summary = null!;
        public StackPanel Rows = null!;
        public StackPanel Operands = null!;
        public Button Up = null!, Down = null!;
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _macroPoll;
    private int _macroPollTicks;
    private const int MacroPollFastMs = 400;
    private const int MacroPollSlowMs = 2000;
    private const int MacroPollFastTicks = 25;   // ~10 s of close watching

    private const string GlyphChevronUp = "", GlyphChevronDown = "", GlyphRemove = "",
        GlyphRunning = "", GlyphBolt = "", GlyphList = "";

    private static readonly Color AutomationPurple = Color.FromArgb(255, 0xC9, 0x9A, 0xF0),
        RunningGreen = Color.FromArgb(255, 100, 200, 140), IdleGrey = Color.FromArgb(255, 140, 160, 180),
        WarningAmber = Color.FromArgb(255, 240, 180, 90);

    private static readonly FontFamily NumberFont = new("Cascadia Code, Consolas, monospace");

    /// <summary>Triggers and actions in words, with this device's names in them.</summary>
    private CsAutomationText AutomationWords => _automationWords ??= new(_vm.CsNounDescFor, _vm.CsTargetsLabel, EnumLabel);
    private CsAutomationText? _automationWords;

    private bool MacroShown(int idx) =>
        _macroDrafts[idx].IsConfigured || _triggerDrafts[idx].IsConfigured || _macroAdded.Contains(idx);

    private bool MacroLive(int idx) => _vm.CsMacros[idx].IsConfigured || _vm.CsTriggers[idx].IsConfigured;

    private int FirstFreeMacro()
    {
        // One still being removed is not free yet.
        for (int i = 0; i < _vm.CsMacroMax; i++)
            if (!MacroShown(i) && _applyingMacro != i) return i;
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
            _targetViews.Clear();
            for (int i = 0; i < _vm.CsMacroMax; i++)
                if (MacroShown(i)) MacrosPanel.Children.Add(BuildMacroCard(i).Root);
        }
        finally { _building = false; }
        UpdateMacrosChrome();
    }

    private void UpdateMacrosChrome()
    {
        MacrosEmptyHint.Visibility = Vis(_macroCards.Count == 0);
        AddMacroButton.IsEnabled = FirstFreeMacro() >= 0 && _vm.IsDeviceConnected;
        MacrosFullText.Text = $"All {_vm.CsMacroMax} automations are in use. Remove one to add another.";
        MacrosFullText.Visibility = Vis(_macroCards.Count > 0 && _macroCards.Count == _vm.CsMacroMax);
    }

    /// <summary>Build one automation's card and insert it at its slot-ordered
    /// position, leaving the other cards untouched.</summary>
    private void InsertMacroCard(int idx)
    {
        int pos = _macroCards.Keys.Count(i => i < idx);
        _building = true;
        try { MacrosPanel.Children.Insert(pos, BuildMacroCard(idx).Root); }
        finally { _building = false; }
        UpdateMacrosChrome();
    }

    private void RemoveMacroCard(int idx)
    {
        if (!_macroCards.Remove(idx, out var card)) return;
        MacrosPanel.Children.Remove(card.Root);
        foreach (var key in MacroTargetKeys(idx)) RemoveTargetView(key);
        UpdateMacrosChrome();
    }

    /// <summary>Every channel row an automation's card can hold.</summary>
    private static IEnumerable<string> MacroTargetKeys(int idx) =>
        Enumerable.Range(0, CsLimits.MaxMacroSteps).Select(s => StepKey(idx, s))
            .Concat(Enumerable.Range(0, CsLimits.MaxAutoEvents).Select(i => TermKey(idx, CsAutoPart.Events, i)))
            .Concat(Enumerable.Range(0, CsLimits.MaxAutoConditions).Select(i => TermKey(idx, CsAutoPart.Conditions, i)));

    private AutomationCard BuildMacroCard(int idx)
    {
        var card = _macroCards[idx] = new AutomationCard();
        var expander = card.Root = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _macroExpanded.Contains(idx),
        };
        expander.Expanding += (_, _) => { _macroExpanded.Add(idx); Reveal.Bring(expander); };
        expander.Collapsed += (_, _) => _macroExpanded.Remove(idx);
        expander.Header = BuildMacroHeader(idx, card);

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };

        // The draft follows the typing, so an Apply never misses the last word.
        var name = card.Name = new TextBox { PlaceholderText = $"Automation {idx + 1}", Text = _macroDrafts[idx].Name, MinWidth = 220 };
        name.TextChanging += (box, _) => FitWhileTyping(box, CsLimits.NameLen - 1);
        name.TextChanged += (_, _) =>
        {
            if (_macroDrafts[idx].Name == name.Text.Trim()) return;
            _macroDrafts[idx].Name = name.Text.Trim();
            RefreshMacroIndicators();
        };
        body.Children.Add(Row("Name", name));

        if (_vm.CsAutomationsSupported) BuildTriggerEditor(idx, card, body);

        card.AddAction = new Button { Content = AddContent(_vm.CsAutomationsSupported ? "Add" : "Add Action"), Padding = AddPadding };
        AutomationProperties.SetName(card.AddAction, "Add Action");
        card.AddAction.Click += (_, _) => AddMacroStep(idx);
        if (_vm.CsAutomationsSupported) body.Children.Add(EditorHeading("Actions", card.AddAction, out card.ActionsDetail));

        // Actions live in their own host panel so one can be appended or dropped
        // without disturbing the rest of the card.
        card.ActionHost = new StackPanel { Spacing = EntrySpacing };
        body.Children.Add(card.ActionHost);
        for (int s = 0; s < _macroDrafts[idx].StepCount; s++) AppendActionCard(idx, card);
        card.NoActions = new TextBlock
        {
            Text = "No actions yet. Each one changes a setting, and can wait a while first.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush,
        };
        body.Children.Add(card.NoActions);
        if (!_vm.CsAutomationsSupported)
        {
            card.AddAction.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(card.AddAction);
        }

        body.Children.Add(BuildMacroApplyRow(idx, card));
        expander.Content = body;
        card.Built = true;
        UpdateMacroStepChrome(idx);
        return card;
    }

    /// <summary>Cut a name to the bytes the device stores as it is typed, keeping the
    /// caret where it was.</summary>
    private static void FitWhileTyping(TextBox box, int maxBytes)
    {
        string fit = ChannelNameLimit.Fit(box.Text, maxBytes);
        if (fit == box.Text) return;
        int caret = box.SelectionStart;
        box.Text = fit;
        box.SelectionStart = Math.Min(caret, fit.Length);
    }

    private static readonly Thickness AddPadding = new(10, 3, 10, 4);

    private static StackPanel AddContent(string text) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children =
        {
            new FontIcon { Glyph = "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    /// <summary>A part's name, a few words on what it does, and its add button, all on
    /// one line.</summary>
    private static Grid EditorHeading(string title, FrameworkElement add, out TextBlock detail)
    {
        var grid = new Grid
        {
            ColumnSpacing = 8, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(0, 14, 0, 2),
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = EntryEdge,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(text, AutomationHeadingLevel.Level3);
        detail = new TextBlock { FontSize = 11, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(detail, 1);
        Grid.SetColumn(add, 2);
        grid.Children.Add(text);
        grid.Children.Add(detail);
        grid.Children.Add(add);
        return grid;
    }

    /// <summary>Refresh what depends on how many actions there are and their order:
    /// the reorder buttons, the empty hint and the add button.</summary>
    private void UpdateMacroStepChrome(int idx)
    {
        if (!_macroCards.TryGetValue(idx, out var card)) return;
        int count = _macroDrafts[idx].StepCount;
        for (int s = 0; s < card.Actions.Count; s++)
        {
            card.Actions[s].Up.IsEnabled = s > 0;
            card.Actions[s].Down.IsEnabled = s < count - 1;
        }
        card.NoActions.Visibility = Vis(count == 0);
        LimitAdd(card.AddAction, count, _vm.CsMacroStepMax, "actions");
        RefreshMacroIndicators();
    }

    private static void LimitAdd(Control add, int count, int limit, string what)
    {
        add.IsEnabled = count < limit;
        // A disabled button shows no tooltip, so its heading does.
        if (add.Parent is Grid heading)
            ToolTipService.SetToolTip(heading, count < limit ? null : $"An automation holds up to {limit} {what}");
    }

    /// <summary>Reflect the drafts back into an existing card, after a Revert or a
    /// change on the device, by adding or dropping actions at the end and refilling
    /// the rest in place, instead of rebuilding the card.</summary>
    private void SyncMacroCard(int idx)
    {
        if (!_macroCards.TryGetValue(idx, out var card)) return;
        var draft = _macroDrafts[idx];
        if (card.Name.Text.Trim() != draft.Name) card.Name.Text = draft.Name;
        while (card.Actions.Count > draft.StepCount) DropLastAction(idx, card);
        for (int s = 0; s < card.Actions.Count; s++) PopulateMacroStepRows(idx, s);
        while (card.Actions.Count < draft.StepCount) AppendActionCard(idx, card);
        SyncTriggerEditor(idx, card);
        UpdateMacroStepChrome(idx);
    }

    private void DropLastAction(int idx, AutomationCard card)
    {
        int last = card.Actions.Count - 1;
        card.ActionHost.Children.RemoveAt(last);
        card.Actions.RemoveAt(last);
        RemoveTargetView(StepKey(idx, last));
    }

    private StackPanel BuildMacroHeader(int idx, AutomationCard card)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        card.Icon = new FontIcon { FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        card.Badge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center, Child = card.Icon,
        };
        grid.Children.Add(card.Badge);

        card.Title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        card.Summary = new TextBlock
        {
            FontSize = 11, Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        card.Notice = WarningLine("");
        // Spoken as it appears: the button that caused it keeps the focus.
        AutomationProperties.SetLiveSetting(card.Notice, AutomationLiveSetting.Polite);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1, Children = { card.Title, card.Summary, card.Notice } };
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);

        // Only what the device already holds can be run: an unapplied draft isn't
        // there yet. While this one is running the button stops it.
        card.Run = new Button { Padding = new Thickness(12, 3, 12, 4), VerticalAlignment = VerticalAlignment.Center };
        card.Run.Click += (_, _) => FireMacro(idx);
        Grid.SetColumn(card.Run, 2);
        grid.Children.Add(card.Run);

        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var pill = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 3, 9, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, label } },
        };
        card.Pill = (pill, dot, label);
        Grid.SetColumn(pill, 3);
        grid.Children.Add(pill);

        card.Delete = StepIconButton(GlyphRemove, "Remove this automation", () => RemoveMacro(idx));
        Grid.SetColumn(card.Delete, 4);
        grid.Children.Add(card.Delete);

        card.Stopped = BuildStoppedRow(idx, card);
        return new StackPanel { Spacing = 6, Padding = new Thickness(0, 8, 0, 8), Children = { grid, card.Stopped } };
    }

    private string MacroTitle(int idx) =>
        _macroDrafts[idx].Name.Length > 0 ? _macroDrafts[idx].Name : $"Automation {idx + 1}";

    // ── Actions ──────────────────────────────────────────────────────────────

    /// <summary>Wider than the gap between the rows inside an entry, so the rows of
    /// one entry hold together.</summary>
    private const double EntrySpacing = 14;

    /// <summary>The faint edge of the dashboard cards. The stock card stroke is
    /// black, which does not show on the dark theme.</summary>
    private static SolidColorBrush EntryEdge => new(Color.FromArgb(0x33, 0x80, 0x80, 0x80));

    /// <summary>One entry of an automation's lists: its number, its summary and its
    /// buttons on a tinted strip, over the rows that edit it.</summary>
    private static Border EntryCard(int number, out TextBlock summary, out StackPanel rows, params Button[] buttons)
    {
        var head = new Grid
        {
            ColumnSpacing = 6, Padding = new Thickness(12, 6, 8, 6), MinHeight = 36,
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            CornerRadius = new CornerRadius(7, 7, 0, 0),
        };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new TextBlock
        {
            Text = $"{number}", FontSize = 12, FontFamily = NumberFont, Foreground = SecondaryBrush, MinWidth = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });
        summary = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(summary, 1);
        head.Children.Add(summary);
        foreach (var b in buttons)
        {
            Grid.SetColumn(b, head.ColumnDefinitions.Count);
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(b);
        }
        rows = new StackPanel { Spacing = 8, Margin = new Thickness(12, 10, 12, 12) };
        return new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = EntryEdge,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            Child = new StackPanel { Children = { head, rows } },
        };
    }

    private void AppendActionCard(int macro, AutomationCard card)
    {
        int step = card.Actions.Count;
        var action = new ActionCard
        {
            Up = StepIconButton(GlyphChevronUp, $"Move action {step + 1} up", () => MoveMacroStep(macro, step, -1), "Move up"),
            Down = StepIconButton(GlyphChevronDown, $"Move action {step + 1} down", () => MoveMacroStep(macro, step, +1), "Move down"),
        };
        var remove = StepIconButton(GlyphRemove, $"Remove action {step + 1}", () => RemoveMacroStep(macro, step), "Remove this action");
        card.ActionHost.Children.Add(EntryCard(step + 1, out action.Summary, out action.Rows, action.Up, action.Down, remove));
        card.Actions.Add(action);
        PopulateMacroStepRows(macro, step);
    }

    /// <summary>Fill (or refill) one action's editor rows in place. The rows edit the
    /// record they were filled from, so a field that commits as its action goes away
    /// cannot write into another one.</summary>
    private void PopulateMacroStepRows(int macro, int step, bool focusFunction = false)
    {
        if (!_macroCards.TryGetValue(macro, out var card) || step >= card.Actions.Count) return;
        var rows = card.Actions[step].Rows;
        var draft = _macroDrafts[macro].Steps[step];
        bool wasBuilding = _building;
        _building = true;
        try
        {
            rows.Children.Clear();
            _targetViews.Remove(StepKey(macro, step));

            var function = NounMenuButton(MacroStepNouns(), CsType.Button, draft.Noun, noun => ChangeStepNoun(macro, step, noun),
                categories: CsNounInfo.AutomationCategories);
            NameFunctionButton(function, "The setting this action changes.");
            rows.Children.Add(Row("What this action changes", function));
            if (focusFunction) FocusSoon(function);

            var operands = card.Actions[step].Operands = new StackPanel { Spacing = 8 };
            if (_vm.CsNounDescFor(draft.Noun) is { } nd)
            {
                var actions = CsMacroStep.ActionsFor(nd);
                if (actions.Count > 1)
                {
                    var operation = Choice(actions.Select(a => (a, OperationName(a, nd))).ToList(), (CsAction)draft.Action, a =>
                    {
                        draft.Action = (byte)a;
                        draft.ResetOperands(nd);
                        PopulateStepOperands(operands, draft, nd);
                    }, 160);
                    ToolTipService.SetToolTip(operation, "What happens to the setting.");
                    rows.Children.Add(Row("What to do", operation));
                }
                if (nd.IsTargeted) rows.Children.Add(BuildTargetRows(StepTargets(macro, step), nd));
                rows.Children.Add(operands);
                PopulateStepOperands(operands, draft, nd);
            }

            var wait = new ValueField("s", (float)draft.PreDelaySeconds, v => { draft.PreDelaySeconds = v; RefreshMacroIndicators(); },
                0, (float)(ushort.MaxValue * CsLimits.MacroDelayUnitSeconds), 0.1f, 2);
            rows.Children.Add(Row("Wait before this action", wait));
        }
        finally { _building = wasBuilding; }
        RefreshMacroIndicators();
    }

    /// <summary>A list is stepped through, not turned up.</summary>
    private static string OperationName(CsAction a, CsNounDesc nd) => a switch
    {
        CsAction.Inc when nd.Kind == CsKind.Enum => "Select the next one",
        CsAction.Dec when nd.Kind == CsKind.Enum => "Select the previous one",
        _ => ActionName(a),
    };

    private void ChangeStepNoun(int macro, int step, int noun)
    {
        var next = _macroDrafts[macro].Steps[step].Clone();
        (next.Targets, next.Index) = Retarget(StepKey(macro, step), next.Noun, noun, next.Targets, next.Index);
        next.Noun = (byte)noun;
        if (_vm.CsNounDescFor(noun) is { } nd)
        {
            var actions = CsMacroStep.ActionsFor(nd);
            if (!actions.Contains((CsAction)next.Action)) next.Action = (byte)actions.FirstOrDefault();
            next.ResetOperands(nd);
        }
        _macroDrafts[macro].Steps[step] = next;
        PopulateMacroStepRows(macro, step, focusFunction: true);
    }

    /// <summary>The value, step size or wrap an operation takes.</summary>
    private void PopulateStepOperands(StackPanel host, CsMacroStep draft, CsNounDesc nd)
    {
        bool wasBuilding = _building;
        _building = true;
        try
        {
            host.Children.Clear();
            if (StepOperand(draft, nd) is { } row) host.Children.Add(row);
            host.Visibility = Vis(host.Children.Count > 0);
        }
        finally { _building = wasBuilding; }
        RefreshMacroIndicators();
    }

    private FrameworkElement? StepOperand(CsMacroStep draft, CsNounDesc nd)
    {
        switch ((CsAction)draft.Action)
        {
            case CsAction.Set when nd.Kind == CsKind.Continuous:
            {
                var field = NumberOf(nd, draft.Value, v => { draft.Value = v; RefreshMacroIndicators(); });
                ToolTipService.SetToolTip(field, $"The value to set ({RangeText(nd)}).");
                return Row("New value", field);
            }
            case CsAction.Set:
            {
                var combo = Choice(SelectionsOf(draft.Noun, nd), draft.Value, v => { draft.Value = v; RefreshMacroIndicators(); });
                ToolTipService.SetToolTip(combo, "The value to set.");
                return Row("New value", combo);
            }
            case CsAction.Inc or CsAction.Dec when nd.Kind == CsKind.Continuous:
            {
                bool octaves = CsWire.UnitStepsInOctaves(nd.Unit);
                double usual = CsWire.DefaultStep(nd.Unit);
                var field = new ValueField(octaves ? "oct" : CsWire.UnitSymbol(nd.Unit),
                    (float)(draft.Step == 0 ? usual : CsWire.DecodeStep(draft.Step, nd.Unit)),
                    v => { draft.Step = CsWire.EncodeStep(v, nd.Unit); RefreshMacroIndicators(); },
                    0, (float)CsWire.DecodeStep(short.MaxValue, nd.Unit), (float)(octaves ? usual : CsWire.FieldStep(nd.Unit)), octaves ? 3 : CsWire.Decimals(nd.Unit));
                ToolTipService.SetToolTip(field, octaves ? "How much it changes each time, in octaves." : "How much it changes each time.");
                return Row("Amount to change it by", field);
            }
            case CsAction.Inc or CsAction.Dec when nd.Kind == CsKind.Enum:
                return FlagBox("Start over after the last one", "Going past either end carries on from the other.", draft.Flags.HasFlag(CsFlags.Wrap), on =>
                {
                    if (on) draft.Flags |= CsFlags.Wrap; else draft.Flags &= ~CsFlags.Wrap;
                    RefreshMacroIndicators();
                });
            default:
                return null;   // Toggle and Trigger take no operand
        }
    }

    /// <summary>What an on/off function or a list can be set to or read as.</summary>
    private List<(short, string)> SelectionsOf(int noun, CsNounDesc nd) => nd.Kind == CsKind.Bool
        ? new List<(short, string)> { (1, CsNounInfo.BoolLabel(noun, true)), (0, CsNounInfo.BoolLabel(noun, false)) }
        : Enumerable.Range(0, Math.Max(1, (int)nd.EnumCount)).Select(i => ((short)i, EnumLabel(noun, i))).ToList();

    private static string RangeText(CsNounDesc nd) =>
        $"{CsWire.FormatValue(CsWire.DecodeValue(nd.MinQ, nd.Unit), nd.Unit)} to {CsWire.FormatValue(CsWire.DecodeValue(nd.MaxQ, nd.Unit), nd.Unit)}";

    /// <summary>A field for a value inside a function's range.</summary>
    private static ValueField NumberOf(CsNounDesc nd, short value, Action<short> commit) =>
        new(CsWire.UnitSymbol(nd.Unit), (float)CsWire.DecodeValue(value, nd.Unit), v => commit(CsWire.EncodeValue(v, nd.Unit)),
            (float)CsWire.DecodeValue(nd.MinQ, nd.Unit), (float)CsWire.DecodeValue(nd.MaxQ, nd.Unit),
            (float)CsWire.FieldStep(nd.Unit), CsWire.Decimals(nd.Unit), 88);

    private ComboBox Choice<T>(IReadOnlyList<(T Value, string Label)> items, T selected, Action<T> pick, double minWidth = 120)
    {
        var combo = new ComboBox { MinWidth = minWidth };
        foreach (var (_, label) in items) combo.Items.Add(label);
        combo.SelectedIndex = items.ToList().FindIndex(i => EqualityComparer<T>.Default.Equals(i.Value, selected));
        combo.SelectionChanged += (_, _) =>
        {
            if (!_building && combo.SelectedIndex >= 0) pick(items[combo.SelectedIndex].Value);
        };
        return combo;
    }

    private CheckBox FlagBox(string label, string tip, bool on, Action<bool> set)
    {
        var box = new CheckBox { Content = label, IsChecked = on };
        void Send(bool value) { if (!_building) set(value); }
        box.Checked += (_, _) => Send(true);
        box.Unchecked += (_, _) => Send(false);
        ToolTipService.SetToolTip(box, tip);
        return box;
    }

    /// <summary>A time with the words that say what it is the time of, so the row
    /// needs no tooltip.</summary>
    private FrameworkElement SentenceRow(string label, ValueField field, string after)
    {
        field.AccessibleName = $"{label}, {after}";
        return Row(label, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                field,
                new TextBlock { Text = after, FontSize = 12, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center },
            },
        });
    }

    /// <summary>Its caption is the choice, so a screen reader needs the row's name
    /// before it.</summary>
    private static void NameFunctionButton(DropDownButton button, string tip)
    {
        AutomationProperties.SetName(button, $"Function, {button.Content}");
        ToolTipService.SetToolTip(button, tip);
    }

    /// <summary>Once the menu it was opened from has closed.</summary>
    private void FocusSoon(Control control) => DispatcherQueue.TryEnqueue(() => control.Focus(FocusState.Programmatic));

    private static Button StepIconButton(string glyph, string name, Action onClick, string? tip = null)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, tip ?? name);
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Append an action that is already valid: one new card joins the list,
    /// nothing else is touched.</summary>
    private void AddMacroStep(int idx)
    {
        var macro = _macroDrafts[idx];
        if (macro.StepCount >= _vm.CsMacroStepMax || !_macroCards.TryGetValue(idx, out var card)) return;
        int at = macro.StepCount;
        var step = new CsMacroStep();
        if (MacroStepNouns() is { Count: > 0 } nouns && _vm.CsNounDescFor(nouns[0]) is { } nd)
        {
            step.Noun = (byte)nouns[0];
            step.Action = (byte)CsMacroStep.ActionsFor(nd)[0];
            (step.Targets, step.Index) = Retarget(StepKey(idx, at), null, nouns[0], 0, 0);
            step.ResetOperands(nd);
        }
        macro.Steps[at] = step;
        macro.StepCount++;
        AppendActionCard(idx, card);
        UpdateMacroStepChrome(idx);
    }

    /// <summary>Remove an action. The ones after it shift up, so their cards are
    /// refilled and the now-surplus last card is dropped.</summary>
    private void RemoveMacroStep(int idx, int step)
    {
        var macro = _macroDrafts[idx];
        if (step >= macro.StepCount || !_macroCards.TryGetValue(idx, out var card)) return;
        Array.Copy(macro.Steps, step + 1, macro.Steps, step, macro.Steps.Length - step - 1);
        macro.Steps[^1] = new CsMacroStep();
        macro.StepCount--;
        DropLastAction(idx, card);
        ClearChannelNotes(idx);
        for (int s = step; s < macro.StepCount; s++) PopulateMacroStepRows(idx, s);
        UpdateMacroStepChrome(idx);
        // The button that did this went with the last card.
        if (step == macro.StepCount) FocusSoon(card.AddAction);
    }

    /// <summary>Swap an action with its neighbour: both cards are refilled in place.</summary>
    private void MoveMacroStep(int idx, int step, int delta)
    {
        var macro = _macroDrafts[idx];
        int dest = step + delta;
        if (step >= macro.StepCount || dest < 0 || dest >= macro.StepCount) return;
        (macro.Steps[step], macro.Steps[dest]) = (macro.Steps[dest], macro.Steps[step]);
        ClearChannelNotes(idx);
        PopulateMacroStepRows(idx, step);
        PopulateMacroStepRows(idx, dest);
        UpdateMacroStepChrome(idx);
    }

    /// <summary>What a function change dropped is noted by position, so the notes go
    /// before positions change, and once the edit is sent.</summary>
    private void ClearChannelNotes(int idx)
    {
        foreach (var key in MacroTargetKeys(idx)) _droppedChannels.Remove(key);
        RefreshTargetViews();
    }

    /// <summary>What an action may change: everything that takes one of its
    /// operations, less running an automation, which cannot nest, and Browse/Adjust,
    /// which acts on whatever is on the display. The device refuses both.</summary>
    private List<int> MacroStepNouns() => Enumerable.Range(0, _vm.CsNounDescs.Count)
        .Where(n => n is not ((int)CsNoun.Macro or (int)CsNoun.PageValue)
                    && _vm.CsNounDescs[n] is { IsBindable: true } nd && CsMacroStep.ActionsFor(nd).Count > 0)
        .ToList();

    // ── Apply, remove, run ───────────────────────────────────────────────────

    private Grid BuildMacroApplyRow(int idx, AutomationCard card)
    {
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.Problem = WarningLine("");
        card.Problem.VerticalAlignment = VerticalAlignment.Center;
        card.Revert = new Button { Content = "Revert" };
        card.Revert.Click += (_, _) =>
        {
            // Nothing to go back to: it was only ever here.
            if (!MacroLive(idx)) { RemoveMacro(idx); return; }
            _macroNotices.Remove(idx);
            SeedMacroDraftFrom(idx);
            SyncMacroCard(idx);
        };
        card.Apply = new Button { Content = "Apply", Style = AccentStyle };
        card.Apply.Click += (_, _) => _ = WriteMacroAsync(idx);
        Grid.SetColumn(card.Revert, 1);
        Grid.SetColumn(card.Apply, 2);
        row.Children.Add(card.Problem);
        row.Children.Add(card.Revert);
        row.Children.Add(card.Apply);
        return row;
    }

    private void OnAddMacroClick(object sender, RoutedEventArgs e)
    {
        int idx = FirstFreeMacro();
        if (idx < 0) return;
        _macroDrafts[idx] = new CsMacro { Name = $"Automation {idx + 1}" };
        _triggerDrafts[idx] = new CsAutoTrigger();
        _macroNotices.Remove(idx);
        _macroAdded.Add(idx);
        _macroExpanded.Add(idx);
        InsertMacroCard(idx);
        Reveal.Bring(_macroCards[idx].Root);
        FocusSoon(_macroCards[idx].Name);
    }

    private void RemoveMacro(int idx)
    {
        if (_applyingMacro != null) return;
        _macroDrafts[idx] = new CsMacro();
        _triggerDrafts[idx] = new CsAutoTrigger();
        _macroNotices.Remove(idx);
        _macroAdded.Remove(idx);
        _macroExpanded.Remove(idx);
        RemoveMacroCard(idx);
        FocusSoon(AddMacroButton);
        if (MacroLive(idx)) _ = WriteMacroAsync(idx, removing: true);
    }

    /// <summary>Send an automation's drafts. A refused edit stays in the card to be
    /// corrected; a refused removal shows the automation again.</summary>
    private async Task WriteMacroAsync(int idx, bool removing = false)
    {
        if (_applyingMacro != null) return;
        _applyingMacro = idx;
        _macroNotices.Remove(idx);
        ClearChannelNotes(idx);
        RefreshMacroIndicators();
        UpdateMacrosChrome();

        ulong? generation = _vm.CsGeneration;
        bool wasEnabled = _vm.CsTriggers[idx].IsEnabled;
        var macro = _macroDrafts[idx].Clone();
        var trigger = _triggerDrafts[idx].Clone();
        byte status;
        try { status = await Task.Run(() => _vm.SetCsMacro(idx, macro, trigger)); }
        finally { _applyingMacro = null; }

        // Another device's records may have arrived meanwhile, and this result is not
        // theirs. None at all means this device would not say what it kept.
        if (_vm.CsGeneration is not { } now || now == generation)
        {
            bool ok = status == CsStatus.Success;
            // What was typed while this was on its way stays staged.
            if ((ok || removing) && _macroDrafts[idx].WireEquals(macro) && _triggerDrafts[idx].WireEquals(trigger))
            {
                // The editor's rows hold on to the drafts, so those stay unless the
                // device kept something else.
                bool kept = !MacroDirty(idx);
                if (kept) NoteMacroSeeds(idx);
                else SeedMacroDraftFrom(idx);
                if (ok) _macroAdded.Remove(idx);
                if (!MacroShown(idx)) RemoveMacroCard(idx);
                else if (!_macroCards.ContainsKey(idx)) InsertMacroCard(idx);
                else if (!kept) SyncMacroCard(idx);
            }
            else NoteMacroSeeds(idx);
            if (!ok)
                _macroNotices[idx] = CsStatus.AutomationMessage(status) + "."
                    + (wasEnabled && !_vm.CsTriggers[idx].IsEnabled ? " It will not start by itself until it is applied again." : "");
        }
        UpdateMacrosChrome();
        // Bindings and remote buttons that run an automation show its name.
        RefreshStatusIndicators();
        RaiseStateChanged();
    }

    private async void FireMacro(int idx)
    {
        // Firing the running one cancels it at its current action; the Run button
        // doubles as Stop while it is the one running.
        bool running = _vm.CsRunningMacro == idx;
        ulong? generation = _vm.CsGeneration;
        _macroNotices.Remove(idx);
        byte status = await Task.Run(() => running ? Cancel() : _vm.CsMacroFire(idx));
        if (_vm.CsGeneration != generation) return;
        if (status != CsStatus.Success) _macroNotices[idx] = CsStatus.AutomationMessage(status) + ".";
        else if (!running) StartMacroPoll();
        RefreshMacroIndicators();

        byte Cancel() { _vm.CsMacroCancel(); return CsStatus.Success; }
    }

    /// <summary>Poll the extended status while an automation runs. Its progress is
    /// the one piece of CS state the firmware doesn't push a notification for, and a
    /// sequence with long waits can run for minutes.</summary>
    private void StartMacroPoll()
    {
        if (!IsLoaded) return;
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

        // An action's wait reaches ~10.9 minutes, so an automation can legitimately
        // run for a long time. Watch it closely at first, then ease off rather
        // than keep a twice-a-second transfer going for minutes.
        if (++_macroPollTicks == MacroPollFastTicks)
            sender.Interval = TimeSpan.FromMilliseconds(MacroPollSlowMs);
    }

    /// <summary>Stop the progress poll when the page goes.</summary>
    private void StopMacroPoll()
    {
        if (_macroPoll == null) return;
        _macroPoll.Stop();
        _macroPoll.Tick -= OnMacroPollTick;
    }

    // ── Status refresh ───────────────────────────────────────────────────────

    private bool MacroDirty(int idx) =>
        !_macroDrafts[idx].WireEquals(_vm.CsMacros[idx]) || !_triggerDrafts[idx].WireEquals(_vm.CsTriggers[idx]);

    private string MacroSummary(int idx)
    {
        if (_vm.CsExtStatus is { } run && _vm.CsRunningMacro == idx) return CsAutomationText.Running(_vm.CsMacros[idx], run.MacroStep);
        var live = _vm.CsAutoStatus;
        return AutomationWords.Automation(_macroDrafts[idx], _triggerDrafts[idx],
            new(_vm.CsTriggers[idx].IsConfigured, live?.IsPending(idx) == true, live?.FireCount[idx] ?? 0));
    }

    private (string Text, Color Color) MacroState(int idx) =>
        _vm.CsRunningMacro == idx ? ("Running", RunningGreen)
        : MacroDirty(idx) ? ("Not applied", WarningAmber)
        : _vm.CsAutomationFault(idx) != null ? ("Needs attention", WarningAmber)
        : MacroStopped(idx) ? ("Stopped", WarningAmber)
        : ("Ready", IdleGrey);

    /// <summary>Restate every card's header, buttons and summaries. The editors are
    /// left alone, so an open one keeps its focus and scroll.</summary>
    private void RefreshMacroIndicators()
    {
        bool connected = _vm.IsDeviceConnected, busy = _applyingMacro != null;
        foreach (var (idx, card) in _macroCards)
        {
            if (!card.Built) continue;
            var macro = _macroDrafts[idx];
            var trigger = _triggerDrafts[idx];
            bool running = _vm.CsRunningMacro == idx, dirty = MacroDirty(idx);

            var (state, color) = MacroState(idx);
            SetPill(card.Pill, state, color);
            card.Title.Text = MacroTitle(idx);
            card.Summary.Text = MacroSummary(idx);
            var tint = running ? RunningGreen : trigger.IsEnabled && _vm.CsAutoStatus?.Armed == false ? IdleGrey : AutomationPurple;
            card.Icon.Glyph = running ? GlyphRunning : trigger.IsEnabled ? GlyphBolt : GlyphList;
            card.Icon.Foreground = new SolidColorBrush(tint);
            card.Badge.Background = new SolidColorBrush(Color.FromArgb(0x2A, tint.R, tint.G, tint.B));
            for (int s = 0; s < card.Actions.Count && s < macro.StepCount; s++)
                card.Actions[s].Summary.Text = AutomationWords.Action(macro.Steps[s]);

            SetNotice(card.Notice, _macroNotices.GetValueOrDefault(idx)
                ?? (_vm.CsAutomationFault(idx) is { } fault ? CsStatus.AutomationMessage(fault) + "." : ""));
            string? problem = dirty ? CsAutomationText.Problem(macro, trigger, (n, t, b) => TargetProblem(n, t, (byte)b)) : null;
            card.Problem.Text = problem == null ? "" : problem + ".";

            // Writing one is up to eleven deferred SETs, which can take a noticeable
            // moment; say so rather than just going grey.
            card.Apply.Content = _applyingMacro == idx ? "Applying…" : "Apply";
            card.Apply.IsEnabled = dirty && !busy && connected && problem == null;
            card.Revert.IsEnabled = dirty && !busy;
            card.Delete.IsEnabled = !busy && (connected || !MacroLive(idx));

            // Run fires what the device holds, not the draft on screen, which is
            // worth saying while the card has edits that haven't been applied.
            card.Run.Content = running ? "Stop" : "Run";
            card.Run.IsEnabled = connected && (running || (!busy && _vm.CsMacros[idx].StepCount > 0));
            string run = running ? "Stop this automation" : "Run this automation now";
            AutomationProperties.SetName(card.Run, run);
            ToolTipService.SetToolTip(card.Run, dirty && !running ? run + ", as it was last applied" : run);

            RefreshTriggerEditor(idx, card);
        }
    }

    /// <summary>Show a line and have a screen reader speak it, or take it away.</summary>
    private static void SetNotice(TextBlock line, string text)
    {
        line.Visibility = Vis(text.Length > 0);
        if (line.Text == text) return;
        line.Text = text;
        if (text.Length > 0) FrameworkElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
