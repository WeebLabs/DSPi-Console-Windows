using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace DSPiConsole.Controls;

/// <summary>
/// The editing rules of an inline value field: Enter or leaving the field
/// applies what was typed, Escape puts the current value back. Leaving it
/// untouched applies nothing. The field shows a rounded value, so sending that
/// back would change the stored one, or undo a change made elsewhere while the
/// field had the focus.
/// </summary>
public sealed class TypedText
{
    private readonly TextBox _box;
    private readonly Func<string> _current;
    private string _shown;

    /// <param name="box">The field.</param>
    /// <param name="current">The value as the field shows it.</param>
    /// <param name="apply">Takes the typed text; ignores what it cannot read.</param>
    /// <param name="leave">Moves the focus out of the field.</param>
    public TypedText(TextBox box, Func<string> current, Action<string> apply, Action leave)
    {
        (_box, _current, _shown) = (box, current, box.Text);
        box.GotFocus += (_, _) => _shown = box.Text;
        box.LostFocus += (_, _) =>
        {
            if (box.Text != _shown) apply(box.Text);
            Refresh();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) Refresh();
            else if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            leave();
        };
    }

    /// <summary>Show the current value, also while the field has the focus.</summary>
    public void Refresh()
    {
        _shown = _current();
        _box.Text = _shown;
    }
}
