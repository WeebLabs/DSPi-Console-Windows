using DSPiConsole.Core.Models;
using Microsoft.UI.Xaml;

namespace DSPiConsole;

/// <summary>
/// Taking over a re-read of the device's tables. The same connection's are
/// merged in: a card the user has not touched follows the device, one with
/// unapplied edits keeps them, and only cards whose record changed are refilled.
/// Another connection's start the page over.
/// </summary>
public sealed partial class ControlSurfacesPanel
{
    // What each draft was seeded from, which tells an edit here from a change there.
    private readonly CsBinding[] _bindingSeeds = new CsBinding[CsLimits.MaxBindings];
    private readonly string[] _nameSeeds = new string[CsLimits.MaxBindings];
    private readonly IrCommand[] _irSeeds = new IrCommand[CsLimits.MaxIrCommands];
    private readonly CsMacro[] _macroSeeds = new CsMacro[CsLimits.MaxMacros];
    private readonly CsAutoTrigger[] _triggerSeeds = new CsAutoTrigger[CsLimits.MaxMacros];
    private CsDisplayCfg _displayCfgShown = new();
    private CsDisplayPage[] _displayPagesShown = Array.Empty<CsDisplayPage>();

    /// <summary>The connection the cards were built from.</summary>
    private ulong? _builtFor;

    private void SeedDraftFrom(int slot)
    {
        _drafts[slot] = _vm.CsBindings[slot].Clone();
        _bindingSeeds[slot] = _vm.CsBindings[slot].Clone();
        _nameEdits[slot] = _nameSeeds[slot] = _vm.CsNames[slot];
        _droppedChannels.Remove(SlotKey(slot));
    }

    private void SeedIrDraftFrom(int sub)
    {
        _irDrafts[sub] = _vm.CsIrCommands[sub].Clone();
        _irSeeds[sub] = _vm.CsIrCommands[sub].Clone();
        _droppedChannels.Remove(IrKey(sub));
    }

    private void SeedMacroDraftFrom(int idx)
    {
        _macroDrafts[idx] = _vm.CsMacros[idx].Clone();
        _triggerDrafts[idx] = _vm.CsTriggers[idx].Clone();
        NoteMacroSeeds(idx);
        foreach (var key in MacroTargetKeys(idx)) _droppedChannels.Remove(key);
    }

    /// <summary>What the drafts are compared with from now on.</summary>
    private void NoteMacroSeeds(int idx)
    {
        _macroSeeds[idx] = _vm.CsMacros[idx].Clone();
        _triggerSeeds[idx] = _vm.CsTriggers[idx].Clone();
    }

    private void SeedDrafts()
    {
        // Nothing of an earlier device carries over, a learn it was running included.
        _learningSub = null;
        _irAdded.Clear();
        _macroAdded.Clear();
        _macroNotices.Clear();
        _pageDrafts.Clear();
        _droppedChannels.Clear();
        for (int i = 0; i < CsLimits.MaxBindings; i++) SeedDraftFrom(i);
        for (int i = 0; i < CsLimits.MaxIrCommands; i++) SeedIrDraftFrom(i);
        for (int i = 0; i < CsLimits.MaxMacros; i++) SeedMacroDraftFrom(i);
    }

    private void TakeReload()
    {
        _seenGeneration = s_reloadGeneration;
        if (_vm.CsConfigRead && _vm.CsGeneration == _builtFor)
        {
            _seenStateGeneration = s_stateGeneration;
            ShowAvailability();
            MergeReload();
            return;
        }
        if (_vm.CsConfigRead) SeedDrafts();
        BuildAll();
    }

    private void MergeReload()
    {
        if (_section is CsSection.Bindings or CsSection.Aux)
        {
            for (int slot = 0; slot < _vm.CsSlotCount; slot++) MergeSlot(slot);
            for (int sub = 0; sub < _vm.CsIrMax; sub++) MergeIrCommand(sub);
            MergeDisplay();
            BuildAddMenu();
            RefreshAuxDrivenBy();
        }
        for (int idx = 0; idx < _vm.CsMacroMax; idx++) MergeMacro(idx);
        if (_section == CsSection.Macros)
        {
            UpdateMacrosChrome();
            RefreshArmSwitch();
        }
        RefreshTargetViews();
        RefreshStatusIndicators();
    }

    private void MergeSlot(int slot)
    {
        var live = _vm.CsBindings[slot];
        string name = _vm.CsNames[slot];
        if (live.WireEquals(_bindingSeeds[slot]) && name == _nameSeeds[slot]) return;
        bool edited = !_drafts[slot].WireEquals(_bindingSeeds[slot]) || _nameEdits[slot] != _nameSeeds[slot];
        if (edited)
        {
            // The edits stay; what they are compared with moves.
            _bindingSeeds[slot] = live.Clone();
            _nameSeeds[slot] = name;
            return;
        }
        bool shown = _slotCards.ContainsKey(slot);
        // Another kind of component is another card: a receiver's or a panel's own
        // sections go with the old one.
        if (shown && live.Type != _drafts[slot].Type)
        {
            RemoveSlotCard(slot);
            shown = false;
        }
        SeedDraftFrom(slot);
        if (shown && !ShowsSlot(slot)) RemoveSlotCard(slot);
        else if (!shown && ShowsSlot(slot)) InsertSlotCard(slot);
        else if (shown)
        {
            PaintBadge(slot);
            PopulateSlotBody(slot);
        }
    }

    private void MergeIrCommand(int sub)
    {
        var live = _vm.CsIrCommands[sub];
        if (live.WireEquals(_irSeeds[sub])) return;
        if (!_irDrafts[sub].WireEquals(_irSeeds[sub]))
        {
            _irSeeds[sub] = live.Clone();
            return;
        }
        SeedIrDraftFrom(sub);
        if (_irSectionPanel == null) return;
        bool shown = _irCommandCards.ContainsKey(sub);
        if (shown && !IrSubShown(sub)) RemoveIrCommandCard(sub);
        else if (!shown && IrSubShown(sub)) InsertIrCommandCard(sub);
        else if (shown) RefreshIrCommandCard(sub);
        UpdateIrCount();
        UpdateAddRemoteButtonState();
    }

    private void MergeMacro(int idx)
    {
        // One being written settles by itself.
        if (_applyingMacro == idx) return;
        if (_vm.CsMacros[idx].WireEquals(_macroSeeds[idx]) && _vm.CsTriggers[idx].WireEquals(_triggerSeeds[idx])) return;
        if (!_macroDrafts[idx].WireEquals(_macroSeeds[idx]) || !_triggerDrafts[idx].WireEquals(_triggerSeeds[idx]))
        {
            NoteMacroSeeds(idx);
            return;
        }
        SeedMacroDraftFrom(idx);
        _macroAdded.Remove(idx);
        if (_section != CsSection.Macros) return;
        bool shown = _macroCards.ContainsKey(idx);
        if (shown && !MacroShown(idx)) RemoveMacroCard(idx);
        else if (!shown && MacroShown(idx)) InsertMacroCard(idx);
        else if (shown) SyncMacroCard(idx);
    }

    private void MergeDisplay()
    {
        if (_displayHost == null) return;
        if (!_displayCfgShown.WireEquals(_vm.CsDisplayCfg)) PopulateDisplayCfgHost();
        foreach (int gone in _pageDrafts.Keys.Where(i => !_vm.CsDisplayPages[i].IsActive && !_pageWriting.Contains(i)).ToList())
            _pageDrafts.Remove(gone);
        var shown = _displayPagesShown;
        if (shown.Length != _vm.CsDisplayPageCount
            || Enumerable.Range(0, shown.Length).Any(i => shown[i].IsActive != _vm.CsDisplayPages[i].IsActive))
            PopulateDisplayPagesHost();
        else
            for (int i = 0; i < shown.Length; i++)
                if (!_pageDrafts.ContainsKey(i) && !shown[i].WireEquals(_vm.CsDisplayPages[i])) RefreshDisplayPageRow(i);
        RelabelDisplayHomePages();
        RefreshDisplayStateRow();
        NoteDisplayPagesShown();
    }

    private void NoteDisplayPagesShown() =>
        _displayPagesShown = _vm.CsDisplayPages.Take(_vm.CsDisplayPageCount).Select(p => p.Clone()).ToArray();

    /// <summary>Show the bar that says why there is nothing to edit, or the body.</summary>
    private bool ShowAvailability()
    {
        bool connected = _vm.IsDeviceConnected, supported = _vm.ControlSurfacesSupported;
        bool read = connected && supported && _vm.CsConfigRead && _vm.CsCaps != null;
        DisconnectedText.Text = _section switch
        {
            CsSection.Macros => "Automations are stored on the device. Connect a DSPi to view and edit them.",
            CsSection.Aux => "Auxiliary outputs are stored on the device. Connect a DSPi to view and edit them.",
            _ => "Control surfaces are stored on the device. Connect a DSPi to view and configure its wired controls.",
        };
        DisconnectedHint.Visibility = Vis(!connected);
        SetBar(UnsupportedBar, connected && !supported);
        SetBar(UnreadBar, connected && supported && !read);
        BodyPanel.Visibility = Vis(read);
        return read;
    }

    private async void OnTryAgainClick(object sender, RoutedEventArgs e)
    {
        TryAgainButton.IsEnabled = false;
        try { await Task.Run(_vm.FetchControlSurfaces); }
        finally { TryAgainButton.IsEnabled = true; }
    }
}
