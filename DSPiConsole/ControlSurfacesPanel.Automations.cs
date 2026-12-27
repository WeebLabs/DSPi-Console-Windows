using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DSPiConsole;

/// <summary>
/// What starts an automation by itself (caps v28): its triggers, the conditions
/// that must also be true, how they count, and the Automatic Runs switch over all
/// of them. After the macOS Console. On older firmware none of this shows, and an
/// automation is only run by hand.
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    private readonly CsAutoTrigger[] _triggerDrafts = new CsAutoTrigger[CsLimits.MaxMacros];

    /// <summary>The trigger half of an automation's card.</summary>
    private sealed class TriggerEditor
    {
        public readonly TermList Events = new(), Conditions = new();
        public TextBlock EventsDetail = null!, Unused = null!;
        public StackPanel EventOptions = null!;
        public FrameworkElement StartOnRow = null!;
        public ComboBox StartOn = null!;
        public ValueField MustLast = null!, ResetAfter = null!;
        public CheckBox AtPowerOn = null!, ByItself = null!, GateManual = null!;

        public TermList List(CsAutoPart part) => part == CsAutoPart.Events ? Events : Conditions;
    }

    private sealed class TermList
    {
        public readonly StackPanel Host = new() { Spacing = 8 };
        public readonly List<TermCard> Cards = new();
        public DropDownButton Add = null!;
    }

    private sealed class TermCard
    {
        public TextBlock Summary = null!;
        public StackPanel Rows = null!;
        /// <summary>Offered only on two channels or more.</summary>
        public CheckBox RequireAll = null!;
    }

    private static string TermKey(int macro, CsAutoPart part, int index) => $"{part} {macro} {index}";

    private const string AutomationsHelp =
        "An automation runs a short list of actions for you. Triggers start it: a DTS signal arriving, Bluetooth "
        + "connecting, a level falling. Conditions are checked at that moment, and if one is not true it does not run. "
        + "With or without triggers, a button, switch or remote key set to \"Run Automation\" can start it too.\n\n"
        + "One automation runs at a time. One that starts by itself waits its turn, and one you start by hand takes over "
        + "from whatever is running. A setting that an automation changes does not start another one, but what follows "
        + "from it can, such as a signal locking.\n\n"
        + "The device stores automations by itself, together with the controls.";

    private const string ManualAutomationsHelp =
        "An automation runs a short sequence of changes from a single press: select an input and load a preset, switch "
        + "monitors, mute after a delay. Set a button, switch, or remote key to \"Run Automation\" to start one.\n\n"
        + "Each action can wait before it runs, and can change several channels at once. One automation runs at a time - "
        + "starting another cancels the first at its current action.\n\n"
        + "The device stores automations by itself, together with the controls. Starting one by itself needs newer firmware.";

    private void ApplyAutomationsText()
    {
        bool automatic = _vm.CsAutomationsSupported;
        MacrosEmptyText.Text = automatic
            ? "Have the DSPi act by itself: load a preset when a DTS signal arrives, or switch input when Bluetooth connects."
            : "Run a short sequence of changes from a single press: select an input and load a preset, switch monitors, mute after a delay.";
        MacrosHelp.Text = automatic ? AutomationsHelp : ManualAutomationsHelp;
    }

    // ── The editor ───────────────────────────────────────────────────────────

    private void BuildTriggerEditor(int idx, AutomationCard card, StackPanel body)
    {
        var e = card.Triggers = new TriggerEditor();

        e.Events.Add = AddTermButton(idx, CsAutoPart.Events, "Add Trigger");
        body.Children.Add(EditorHeading("Triggers", e.Events.Add, out e.EventsDetail));
        body.Children.Add(e.Events.Host);
        body.Children.Add(BuildEventOptions(idx, e));

        e.Conditions.Add = AddTermButton(idx, CsAutoPart.Conditions, "Add Condition");
        body.Children.Add(EditorHeading("Conditions", e.Conditions.Add, out var detail));
        detail.Text = "Optional. The automation runs only if all of these are true at that moment.";
        body.Children.Add(e.Conditions.Host);
        e.GateManual = TriggerFlag(idx, CsAutoFlags.GateManual, "Also check these when I start it by hand",
            "Starting it with a button, a remote key or Run then does nothing unless all of these are true.");
        body.Children.Add(e.GateManual);
        e.Unused = WarningLine("These conditions are not used yet. Add a trigger, or tick \"Also check these when I start it by hand\".");
        body.Children.Add(e.Unused);

        foreach (var part in new[] { CsAutoPart.Events, CsAutoPart.Conditions })
            for (int i = 0; i < TermCount(idx, part); i++) AppendTermCard(idx, part, e.List(part));
        SyncTriggerOptions(idx, e);
    }

    private int TermCount(int idx, CsAutoPart part) =>
        part == CsAutoPart.Events ? _triggerDrafts[idx].EventCount : _triggerDrafts[idx].ConditionCount;

    private StackPanel BuildEventOptions(int idx, TriggerEditor e)
    {
        e.StartOn = Choice(new[] { (false, "Any one trigger happens"), (true, "All triggers are true at once") }, false, all =>
        {
            _triggerDrafts[idx].SetFlag(CsAutoFlags.AllEvents, all);
            RefreshMacroIndicators();
        }, 200);
        e.StartOnRow = Row("Start the automation when", e.StartOn);

        const float unit = (float)CsLimits.TriggerDelayUnitSeconds, longest = ushort.MaxValue * unit;
        e.MustLast = new ValueField("s", 0, v => { _triggerDrafts[idx].HoldOffSeconds = v; RefreshMacroIndicators(); }, 0, longest, 0.1f, 2);
        e.ResetAfter = new ValueField("s", 0, v => { _triggerDrafts[idx].ReleaseSeconds = v; RefreshMacroIndicators(); }, unit, longest, 0.1f, 2);

        e.AtPowerOn = TriggerFlag(idx, CsAutoFlags.FireAtBoot, "Also run if a trigger is already true at power-on",
            "Otherwise the trigger has to happen while the DSPi is on.");
        e.ByItself = TriggerFlag(idx, CsAutoFlags.Enabled, "Run by itself when triggered",
            "Untick to keep these triggers without using them. The automation then runs only by hand.");
        return e.EventOptions = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                e.StartOnRow,
                SentenceRow("Wait before starting", e.MustLast, "Starts only if the trigger is still true by then."),
                SentenceRow("Time before it can run again", e.ResetAfter, "Counted from when the trigger ends."),
                e.AtPowerOn, e.ByItself,
            },
        };
    }

    private CheckBox TriggerFlag(int idx, CsAutoFlags flag, string label, string tip) => FlagBox(label, tip, false, on =>
    {
        _triggerDrafts[idx].SetFlag(flag, on);
        RefreshMacroIndicators();
    });

    /// <summary>Write the draft's options into their controls, and which of them mean
    /// something now.</summary>
    private void SyncTriggerOptions(int idx, TriggerEditor e)
    {
        var t = _triggerDrafts[idx];
        bool wasBuilding = _building;
        _building = true;
        try
        {
            e.StartOn.SelectedIndex = (t.Flags & CsAutoFlags.AllEvents) != 0 ? 1 : 0;
            e.MustLast.Value = (float)t.HoldOffSeconds;
            e.ResetAfter.Value = (float)t.ReleaseSeconds;
            e.AtPowerOn.IsChecked = (t.Flags & CsAutoFlags.FireAtBoot) != 0;
            e.ByItself.IsChecked = t.IsEnabled;
            e.GateManual.IsChecked = (t.Flags & CsAutoFlags.GateManual) != 0;
        }
        finally { _building = wasBuilding; }
        e.EventOptions.Visibility = Vis(t.EventCount > 0);
        e.StartOnRow.Visibility = Vis(t.EventCount > 1);
        e.GateManual.Visibility = Vis(t.ConditionCount > 0);
        LimitAdd(e.Events.Add, t.EventCount, CsLimits.MaxAutoEvents, "triggers");
        LimitAdd(e.Conditions.Add, t.ConditionCount, CsLimits.MaxAutoConditions, "conditions");
        RefreshMacroIndicators();
    }

    /// <summary>Take over a draft that was replaced as a whole.</summary>
    private void SyncTriggerEditor(int idx, AutomationCard card)
    {
        if (card.Triggers is not { } e) return;
        foreach (var part in new[] { CsAutoPart.Events, CsAutoPart.Conditions })
        {
            var list = e.List(part);
            int count = TermCount(idx, part);
            while (list.Cards.Count > count) DropLastTerm(idx, part, list);
            for (int i = 0; i < list.Cards.Count; i++) PopulateTermRows(idx, part, i);
            while (list.Cards.Count < count) AppendTermCard(idx, part, list);
        }
        SyncTriggerOptions(idx, e);
    }

    /// <summary>The words and warnings that follow from the drafts, with no control
    /// touched.</summary>
    private void RefreshTriggerEditor(int idx, AutomationCard card)
    {
        card.Stopped.Visibility = Vis(MacroStopped(idx));
        card.Resume.IsEnabled = _vm.IsDeviceConnected && !_armWriting;
        if (card.Triggers is not { } e) return;
        var t = _triggerDrafts[idx];
        e.EventsDetail.Text = t.EventCount > 1 && (t.Flags & CsAutoFlags.AllEvents) != 0
            ? "Optional. The automation runs by itself when all of these are true at once."
            : "Optional. The automation runs by itself when any one of these happens.";
        // An automatic run holds the one sequencer for as long as its waits last.
        double wait = CsAutomationText.TotalWait(_macroDrafts[idx]);
        card.ActionsDetail!.Text = wait > 10 && t.IsEnabled
            ? $"Done from top to bottom. Other automations have to wait {CsAutomationText.Delay(wait)} for this one." : "Done from top to bottom.";
        e.Unused.Visibility = Vis(t.ConditionsUnused);
        foreach (var part in new[] { CsAutoPart.Events, CsAutoPart.Conditions })
            for (int i = 0; i < e.List(part).Cards.Count; i++)
                if (t.Terms(part)[i] is { IsConfigured: true } term) e.List(part).Cards[i].Summary.Text = AutomationWords.Term(term);
    }

    // ── Triggers and conditions ──────────────────────────────────────────────

    /// <summary>Picking the function is the first step of adding, so a term never
    /// starts out as something the user did not choose.</summary>
    private DropDownButton AddTermButton(int idx, CsAutoPart part, string name)
    {
        var button = new DropDownButton
        {
            Content = AddContent("Add"), Padding = AddPadding,
            Flyout = NounFlyout(CsNounInfo.WatchableNouns(_vm.CsNounDescs), CsType.Led, null, noun => AddTerm(idx, part, noun),
                CsNounInfo.AutomationCategories),
        };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void AddTerm(int idx, CsAutoPart part, int noun)
    {
        if (!_macroCards.TryGetValue(idx, out var card) || card.Triggers is not { } e || _vm.CsNounDescFor(noun) is not { } nd) return;
        int at = TermCount(idx, part);
        if (at >= _triggerDrafts[idx].Terms(part).Length) return;
        var term = new CsAutoTerm { Noun = (byte)noun };
        (term.Targets, term.Index) = Retarget(TermKey(idx, part, at), null, noun, 0, 0);
        term.ResetComparison(nd);
        _triggerDrafts[idx].Add(part, term);
        AppendTermCard(idx, part, e.List(part), focusFunction: true);
        SyncTriggerOptions(idx, e);
    }

    private void RemoveTerm(int idx, CsAutoPart part, int index)
    {
        if (!_macroCards.TryGetValue(idx, out var card) || card.Triggers is not { } e) return;
        var list = e.List(part);
        _triggerDrafts[idx].Remove(part, index);
        DropLastTerm(idx, part, list);
        ClearChannelNotes(idx);
        for (int i = index; i < list.Cards.Count; i++) PopulateTermRows(idx, part, i);
        SyncTriggerOptions(idx, e);
        // The button that did this went with the last card.
        if (index == list.Cards.Count) FocusSoon(list.Add);
    }

    private void DropLastTerm(int idx, CsAutoPart part, TermList list)
    {
        int last = list.Cards.Count - 1;
        list.Host.Children.RemoveAt(last);
        list.Cards.RemoveAt(last);
        RemoveTargetView(TermKey(idx, part, last));
    }

    private void AppendTermCard(int idx, CsAutoPart part, TermList list, bool focusFunction = false)
    {
        int index = list.Cards.Count;
        string what = part == CsAutoPart.Events ? "trigger" : "condition";
        var card = new TermCard();
        var remove = StepIconButton(GlyphRemove, $"Remove {what} {index + 1}", () => RemoveTerm(idx, part, index), $"Remove this {what}");
        list.Host.Children.Add(EntryCard(index + 1, out card.Summary, out card.Rows, remove));
        list.Cards.Add(card);
        PopulateTermRows(idx, part, index, focusFunction);
    }

    /// <summary>Fill (or refill) one trigger or condition: what to read, on which
    /// channels, and the state it waits for. As with an action, the rows edit the
    /// record they were filled from.</summary>
    private void PopulateTermRows(int idx, CsAutoPart part, int index, bool focusFunction = false)
    {
        if (!_macroCards.TryGetValue(idx, out var owner) || owner.Triggers?.List(part).Cards[index] is not { } card) return;
        var term = _triggerDrafts[idx].Terms(part)[index];
        bool isEvent = part == CsAutoPart.Events;
        bool wasBuilding = _building;
        _building = true;
        try
        {
            card.Rows.Children.Clear();
            _targetViews.Remove(TermKey(idx, part, index));

            var function = NounMenuButton(CsNounInfo.WatchableNouns(_vm.CsNounDescs), CsType.Led, term.Noun,
                noun => ChangeTermNoun(idx, part, index, noun), categories: CsNounInfo.AutomationCategories);
            NameFunctionButton(function, isEvent ? "What this trigger waits for." : "What this condition reads.");
            card.Rows.Children.Add(Row(isEvent ? "What to watch" : "What to check", function));
            if (focusFunction) FocusSoon(function);

            card.RequireAll = FlagBox("Every chosen channel must match", "Otherwise one matching channel is enough.",
                term.Flags.HasFlag(CsFlags.RequireAll), on =>
                {
                    term.Flags = on ? CsFlags.RequireAll : CsFlags.None;
                    RefreshMacroIndicators();
                });
            card.RequireAll.Visibility = Vis(CsChannelLayout.Count(term.Targets) > 1);
            if (_vm.CsNounDescFor(term.Noun) is { } nd)
            {
                if (nd.IsTargeted) card.Rows.Children.Add(BuildTargetRows(TermTargets(idx, part, index), nd));
                card.Rows.Children.Add(ComparisonRow(term, nd, isEvent ? "Start when it is" : "Run only if it is"));
            }
            card.Rows.Children.Add(card.RequireAll);
        }
        finally { _building = wasBuilding; }
        RefreshMacroIndicators();
    }

    private void ChangeTermNoun(int idx, CsAutoPart part, int index, int noun)
    {
        if (_vm.CsNounDescFor(noun) is not { } nd) return;
        var terms = _triggerDrafts[idx].Terms(part);
        var next = new CsAutoTerm { Noun = (byte)noun };
        (next.Targets, next.Index) = Retarget(TermKey(idx, part, index), terms[index].Noun, noun, terms[index].Targets, terms[index].Index);
        next.ResetComparison(nd);
        terms[index] = next;
        PopulateTermRows(idx, part, index, focusFunction: true);
    }

    /// <summary>A state, a selection, or a threshold.</summary>
    private FrameworkElement ComparisonRow(CsAutoTerm term, CsNounDesc nd, string label)
    {
        if (nd.Kind == CsKind.Bool)
        {
            var state = Choice(new[] { (true, CsNounInfo.BoolLabel(term.Noun, true)), (false, CsNounInfo.BoolLabel(term.Noun, false)) },
                term.State, on => { term.State = on; RefreshMacroIndicators(); });
            ToolTipService.SetToolTip(state, "The state that counts.");
            return Row(label, state);
        }

        bool list = nd.Kind == CsKind.Enum;
        var op = Choice(list ? new[] { (CsAutoOp.Eq, "exactly"), (CsAutoOp.Ne, "anything except") } : new[] { (CsAutoOp.Ge, "at least"), (CsAutoOp.Lt, "below") },
            term.Op, o => { term.Op = o; RefreshMacroIndicators(); }, list ? 130 : 90);
        AutomationProperties.SetName(op, "Comparison");
        void Keep(short v) { term.Value = v; RefreshMacroIndicators(); }
        string name = list ? "Selection" : "Threshold";
        FrameworkElement value;
        if (list)
        {
            value = Choice(SelectionsOf(term.Noun, nd), term.Value, Keep);
            AutomationProperties.SetName(value, name);
        }
        else value = NumberOf(nd, term.Value, Keep);
        if (value is ValueField field) field.AccessibleName = name;
        var row = Row(label, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { op, value } });
        ToolTipService.SetToolTip(value, list ? "The selection that counts." : $"From {RangeText(nd)}.");
        return row;
    }

    private TargetFields TermTargets(int idx, CsAutoPart part, int index)
    {
        CsAutoTerm Term() => _triggerDrafts[idx].Terms(part)[index];
        return new(TermKey(idx, part, index), () => Term().Noun, () => (Term().Targets, Term().Index),
            (targets, band) =>
            {
                var term = Term();
                (term.Targets, term.Index) = (targets, band);
                term.Sanitize();
                if (_macroCards.TryGetValue(idx, out var card) && card.Triggers?.List(part).Cards.ElementAtOrDefault(index) is { } shown)
                {
                    shown.RequireAll.Visibility = Vis(CsChannelLayout.Count(targets) > 1);
                    shown.RequireAll.IsChecked = term.Flags.HasFlag(CsFlags.RequireAll);
                }
                RefreshMacroIndicators();
            },
            () => _vm.CsTriggers[idx].Terms(part)[index] is { IsConfigured: true, Targets: 0 } live && live.Noun == Term().Noun,
            part == CsAutoPart.Events ? "this trigger" : "this condition", "reads");
    }

    // ── Automatic Runs ───────────────────────────────────────────────────────

    private bool _armSync, _armWriting, _armWanted;

    /// <summary>Stopped by the device's run limit. Not said while everything is
    /// paused, since resuming one would unpause them all.</summary>
    private bool MacroStopped(int idx) => _vm.CsAutoStatus is { Armed: true } s && s.IsTripped(idx);

    private FrameworkElement BuildStoppedRow(int idx, AutomationCard card)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var why = WarningLine("Stopped after running too often. Something may be starting it over and over.");
        why.VerticalAlignment = VerticalAlignment.Center;
        card.Resume = new Button { Content = "Resume", Padding = new Thickness(12, 3, 12, 4) };
        ToolTipService.SetToolTip(card.Resume, "Let stopped automations start by themselves again");
        card.Resume.Click += async (_, _) =>
        {
            if (!await SetArmedAsync(true)) _macroNotices[idx] = ArmRefused;
            else _macroNotices.Remove(idx);
            RefreshMacroIndicators();
        };
        Grid.SetColumn(card.Resume, 1);
        row.Children.Add(why);
        row.Children.Add(card.Resume);
        return row;
    }

    private const string ArmRefused = "The device did not accept the change. Try again.";

    private async void OnArmToggled(object sender, RoutedEventArgs e)
    {
        if (_armSync) return;
        bool ok = await SetArmedAsync(ArmToggle.IsOn);
        SetNotice(ArmFailed, ok ? "" : ArmRefused);
        RefreshArmSwitch();
    }

    /// <summary>Applied at once, like the device's own switch for it. The last of
    /// several quick changes is the one that stays.</summary>
    private async Task<bool> SetArmedAsync(bool on)
    {
        _armWanted = on;
        if (_armWriting) return true;
        _armWriting = true;
        RefreshMacroIndicators();
        try
        {
            while (true)
            {
                bool sent = _armWanted;
                bool ok = await Task.Run(() => _vm.SetCsAutoArmed(sent));
                if (sent == _armWanted || !ok) return ok;
            }
        }
        finally
        {
            _armWriting = false;
            RefreshArmSwitch();
            RefreshMacroIndicators();
        }
    }

    /// <summary>Show the switch as the device has it. It is only in the way until
    /// something could start by itself.</summary>
    private void RefreshArmSwitch()
    {
        if (_section != CsSection.Macros || _armWriting) return;
        var status = _vm.CsAutoStatus;
        ArmCard.Visibility = Vis(status != null && (!status.Armed || _vm.CsTriggers.Any(t => t.IsConfigured)));
        if (ArmCard.Visibility == Visibility.Collapsed) SetNotice(ArmFailed, "");
        if (status != null)
        {
            _armSync = true;
            ArmToggle.IsOn = status.Armed;
            _armSync = false;
            ArmCard.Description = status.Armed
                ? "Automations start by themselves when they are triggered."
                : "Paused. Automations run only from a button, a remote key or Run.";
        }
        ArmToggle.IsEnabled = _vm.IsDeviceConnected;
        UpdateAutomationPoll();
    }

    // ── Live state ───────────────────────────────────────────────────────────

    private DispatcherQueueTimer? _automationPoll;
    private readonly DSPiConsole.Core.InFlightGate _automationPollGate = new();

    /// <summary>Follow the device while the page is shown and something could start by
    /// itself. A run that starts is announced; one that waits, and the switch being
    /// moved by a control, are not.</summary>
    private void UpdateAutomationPoll()
    {
        bool want = _section == CsSection.Macros && IsLoaded && _vm.IsDeviceConnected && _vm.CsAutomationsSupported
                    && ArmCard.Visibility == Visibility.Visible;
        if (want && _automationPoll == null)
        {
            _automationPoll = DispatcherQueue.CreateTimer();
            _automationPoll.Interval = TimeSpan.FromSeconds(1);
            _automationPoll.Tick += (_, _) => ReadAutomations();
        }
        if (want) { if (!_automationPoll!.IsRunning) _automationPoll.Start(); }
        else _automationPoll?.Stop();
    }

    private void ReadAutomations() => _automationPollGate.RunInBackground(() =>
    {
        _vm.RefreshCsAutoStatus();
        _vm.RefreshCsExtStatus();
    });
}
