using System.Runtime.InteropServices;
using DSPiConsole.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DSPiConsole.Controls;

/// <summary>
/// Gives a <see cref="Slider"/> the macOS Console's drag delivery. While the
/// pointer holds the slider, values go to <c>live</c> (device only, coalesced
/// to 30 a second with one pending value, see <see cref="ValueDelivery"/>) and
/// the model is left alone; on release the final value is committed once
/// through <c>commit</c>. A keyboard step or any change outside a drag commits
/// at once. Model echoes shown through <see cref="Show"/> are ignored while a
/// drag runs, so a late echo cannot pull the thumb back.
/// </summary>
public sealed class SliderDrag
{
    private readonly Slider _slider;
    private readonly ValueDelivery _delivery;
    private readonly Action<float> _commit;
    private readonly bool _hasLive;
    private bool _dragging;
    private bool _showing;

    /// <summary>Every value the slider takes, drag or not, for a readout.</summary>
    public event Action<float>? Moved;

    /// <summary>The pointer took hold of the slider.</summary>
    public event Action? DragStarted;

    /// <summary>The drag is over and its value committed, or the slider went away.</summary>
    public event Action? DragEnded;

    /// <param name="snap">Applied to every value before it is shown, sent or
    /// committed, for sliders whose step the control itself does not enforce.</param>
    public SliderDrag(Slider slider, Action<float>? live, Action<float> commit, Func<float, float>? snap = null)
    {
        _slider = slider;
        _commit = commit;
        _hasLive = live != null;
        Snap = snap ?? (v => v);
        _delivery = new ValueDelivery(new DispatcherScheduler(slider.DispatcherQueue)) { OnValue = live };
        // The slider jumps to a press on its track before its own handlers hear of
        // the press; the parts inside it hear of it first.
        slider.Loaded += (_, _) => HearPressFirst();
        // handledEventsToo: the slider's own template handles the press.
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnReleased), true);
        slider.ValueChanged += OnValueChanged;
        slider.Unloaded += (_, _) =>
        {
            _delivery.Cancel();
            if (!_dragging) return;
            _dragging = false;
            DragEnded?.Invoke();
        };
    }

    public Func<float, float> Snap { get; }

    public bool IsDragging => _dragging;

    /// <summary>Shows a model value. Ignored while a drag is in progress.</summary>
    public void Show(double value)
    {
        if (_dragging) return;
        _showing = true;
        try { _slider.Value = value; }
        finally { _showing = false; }
    }

    /// <summary>The value a double click returns to; null for none.</summary>
    public float? ResetValue { get; set; }

    // The slider takes the pointer, so it never raises DoubleTapped.
    private ulong _lastPress;
    private Point _lastPressAt;
    private bool _doublePress, _pressIsDouble;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private readonly HashSet<UIElement> _heard = [];

    /// <summary>The part named SliderContainer makes the slider jump; what is inside it
    /// hears of the press before.</summary>
    private void HearPressFirst()
    {
        if (Part(_slider, "SliderContainer") is not { } container) return;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(container); i++)
            if (VisualTreeHelper.GetChild(container, i) is UIElement inside && _heard.Add(inside))
                inside.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), true);
    }

    private static FrameworkElement? Part(DependencyObject parent, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (Part(child, name) is { } found) return found;
        }
        return null;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging && sender == _slider)
        {
            // The same press again, after the jump it may have caused.
            _doublePress = _pressIsDouble;
            return;
        }
        var point = e.GetCurrentPoint(_slider);
        if (!_slider.IsEnabled || !point.Properties.IsLeftButtonPressed) return;
        _dragging = true;
        DragStarted?.Invoke();
        // Timestamps are in microseconds.
        _doublePress = ResetValue != null && point.Timestamp - _lastPress <= GetDoubleClickTime() * 1000UL
            && Math.Abs(point.Position.X - _lastPressAt.X) < 8;
        _pressIsDouble = _doublePress;
        (_lastPress, _lastPressAt) = (_doublePress ? 0 : point.Timestamp, point.Position);
        _delivery.Synchronize(Snap((float)_slider.Value));
    }

    private void OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_showing) return;
        float v = Snap((float)e.NewValue);
        // A press that turns into a drag is no double click.
        if (_dragging && Math.Abs(e.NewValue - e.OldValue) > 0) _doublePress = false;
        Moved?.Invoke(v);
        if (_dragging)
        {
            if (_hasLive) _delivery.Submit(v);
        }
        else
        {
            _commit(v);
        }
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        // The release value goes to the device now, replacing any live value
        // still waiting. The commit may send nothing: a model setter skips a
        // value equal to the one it holds, which is what a drag that ends
        // where it began commits, and the device would keep the last live one.
        if (_doublePress) Show(ResetValue!.Value);
        _doublePress = false;
        float final = Snap((float)_slider.Value);
        if (_hasLive) _delivery.Finish(final); else _delivery.Cancel();
        _commit(final);
        DragEnded?.Invoke();
    }
}
