using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DSPiConsole.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DSPiConsole.Settings;

/// <summary>
/// Fills a GPIO ComboBox from the board's answer (the Mac's PinPopUpButton):
/// one row per pin the function may use, "GPIO n" with the owner or reason in
/// a second column; held pins are disabled for a function that is on and
/// marked "held by" for one that is off. Every Hardware page and the Control
/// Surfaces editors use it, so no page keeps a pin rule of its own.
///
/// <para>WinUI's ComboBox throws "Element not found" when its Items are rebuilt
/// on a tick that races the popup dismissing a user's choice, and a rebuild
/// while the drop-down is open drops its highlight. So the items are replaced
/// only when the rows actually changed, and a change that arrives while the
/// drop-down is open waits for it to close.</para>
/// </summary>
internal static class PinPicker
{
    /// <summary>The Tag of the "no pin" row.</summary>
    public const byte NoPin = 0xFF;

    private sealed class State
    {
        public string Signature = "";
        public bool Rebuilding;
        public (IReadOnlyList<PinChoice> Rows, int? Current, string? Disabled, string? None, Func<byte, string>? Title)? Pending;
        public bool Hooked;
    }

    private static readonly ConditionalWeakTable<ComboBox, State> States = new();

    private static State StateOf(ComboBox combo) => States.GetValue(combo, _ => new State());

    /// <summary>
    /// Show <paramref name="rows"/> with <paramref name="current"/> selected.
    /// <paramref name="disabledReason"/> non-null makes the picker read-only with
    /// that reason as its tooltip (the board can't answer, or the function's
    /// pin can't change now). <paramref name="noneLabel"/> adds a first row for
    /// "no pin" (Tag <see cref="NoPin"/>). Never raises a selection a page acts
    /// on: read the choice with <see cref="SelectedPin"/>.
    /// </summary>
    public static void Bind(ComboBox combo, IReadOnlyList<PinChoice> rows, int? current, string? disabledReason = null,
        string? noneLabel = null, Func<byte, string>? rowTitle = null)
    {
        var state = StateOf(combo);
        if (!state.Hooked)
        {
            state.Hooked = true;
            combo.DropDownClosed += (_, _) =>
            {
                if (state.Pending is not { } p) return;
                state.Pending = null;
                // The chosen item's SelectionChanged runs first; rebuild after it.
                combo.DispatcherQueue.TryEnqueue(() => Bind(combo, p.Rows, p.Current, p.Disabled, p.None, p.Title));
            };
        }

        combo.IsEnabled = disabledReason == null;
        ToolTipService.SetToolTip(combo, disabledReason);

        var signature = noneLabel + "|" + string.Join("|", rows.Select(r => $"{r.Pin}:{r.Enabled}:{r.Note}:{rowTitle?.Invoke(r.Pin)}")) + $"#{current}";
        if (signature == state.Signature) return;
        if (combo.IsDropDownOpen)
        {
            state.Pending = (rows, current, disabledReason, noneLabel, rowTitle);
            return;
        }
        state.Signature = signature;
        state.Pending = null;

        state.Rebuilding = true;
        try
        {
            combo.Items.Clear();
            if (noneLabel != null) combo.Items.Add(new ComboBoxItem { Tag = NoPin, Content = noneLabel });
            foreach (var row in rows)
                combo.Items.Add(new ComboBoxItem { Tag = row.Pin, IsEnabled = row.Enabled, Content = RowContent(row, rowTitle) });
            Select(combo, current);
        }
        finally { state.Rebuilding = false; }
    }

    /// <summary>Select the row for <paramref name="pin"/> (a revert after a
    /// refused SET) without the page seeing a choice.</summary>
    public static void Select(ComboBox combo, int? pin)
    {
        var state = StateOf(combo);
        bool was = state.Rebuilding;
        state.Rebuilding = true;
        try
        {
            int index = -1;
            for (int i = 0; i < combo.Items.Count; i++)
                if (combo.Items[i] is ComboBoxItem { Tag: byte p } && p == pin) { index = i; break; }
            combo.SelectedIndex = index;
        }
        finally { state.Rebuilding = was; }
    }

    /// <summary>The pin the user picked, or null while the picker is being
    /// filled or reverted (so a SelectionChanged handler can ignore it).</summary>
    public static byte? SelectedPin(ComboBox combo)
    {
        if (StateOf(combo).Rebuilding) return null;
        return combo.SelectedItem is ComboBoxItem { Tag: byte pin } ? pin : null;
    }

    /// <summary>Forget the rows, so the next <see cref="Bind"/> rebuilds (a page
    /// re-attached to another board).</summary>
    public static void Reset(ComboBox combo) => StateOf(combo).Signature = "";

    private static UIElement RowContent(PinChoice row, Func<byte, string>? rowTitle)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = rowTitle?.Invoke(row.Pin) ?? $"GPIO {row.Pin}", MinWidth = 64 });
        if (row.Note is { } note)
        {
            var text = new TextBlock { Text = note, Opacity = row.Enabled ? 0.65 : 1 };
            if (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var brush) && brush is Brush b)
                text.Foreground = b;
            panel.Children.Add(text);
        }
        return panel;
    }
}
