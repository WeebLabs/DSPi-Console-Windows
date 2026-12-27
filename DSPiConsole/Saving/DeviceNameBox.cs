using DSPiConsole.Controls;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DSPiConsole.Saving;

/// <summary>
/// A name the device stores, sent when the field is left or Enter is pressed.
/// Escape puts the stored name back.
/// </summary>
public sealed class DeviceNameBox : UserControl
{
    private readonly MainViewModel _vm;
    private readonly Func<string, Task<bool>> _commit;
    private readonly TextBox _box = new() { Width = 220, PlaceholderText = "Add a name" };
    private string _stored = "", _shown = "";
    /// <summary>The connection the text is typed for. Another device must not get it.</summary>
    private ulong _generation;

    public DeviceNameBox(MainViewModel vm, string label, Func<string, Task<bool>> commit)
    {
        (_vm, _commit) = (vm, commit);
        NameField.Attach(_box);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_box, label);
        _box.GotFocus += (_, _) => { if (!Edited) _generation = _vm.Device.Generation; };
        _box.LostFocus += (_, _) => Commit();
        _box.KeyDown += OnKeyDown;
        Content = _box;
    }

    private bool Edited => _box.Text != _shown;

    /// <summary>What the device stores. Text being typed stays.</summary>
    public string Stored
    {
        set
        {
            _stored = value;
            if (!Edited || _box.FocusState == FocusState.Unfocused || _generation != _vm.Device.Generation) Show(value);
        }
    }

    private void Show(string text)
    {
        _shown = text;
        if (_box.Text != text) _box.Text = text;
    }

    /// <summary>Send what was typed, if anything was.</summary>
    public void Commit()
    {
        if (!Edited) return;
        var name = DeviceNameText.Sanitize(_box.Text).Trim();
        if (_generation != _vm.Device.Generation || !_vm.IsDeviceConnected) Show(_stored);
        else
        {
            Show(name);
            if (name != _stored) _ = _commit(name);
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) Commit();
        else if (e.Key == VirtualKey.Escape) Show(_stored);
        else return;
        e.Handled = true;
        _box.SelectAll();
    }
}
