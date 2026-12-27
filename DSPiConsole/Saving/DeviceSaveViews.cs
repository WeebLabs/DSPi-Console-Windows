using System.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DSPiConsole.Saving;

/// <summary>What the save status looks like, wherever it is shown.</summary>
internal static class SaveUi
{
    public const string SaveNowHelp = "Save without waiting. Audio is muted for a moment.";
    /// <summary>The app's warning orange, as in the main window's notices.</summary>
    public static readonly Brush Warning = new SolidColorBrush(Color.FromArgb(255, 0xF7, 0x63, 0x0C));
    public static Brush Secondary => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    public static Brush Primary => (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    public static string Glyph(SaveStatusKind kind) => kind switch
    {
        SaveStatusKind.Failed => "\uE7BA",      // Warning
        SaveStatusKind.AtSilence => "\uE823",   // Clock
        SaveStatusKind.Saved => "\uE930",       // Completed
        _ => "\uE74E",                          // Save
    };

    public static string Glyph(TemporaryChanges changes) => changes.ByAutomation ? "\uE945" : "\uE9E9";   // Lightning, faders

    /// <summary>Beside text that says the same, so screen readers skip it.</summary>
    public static FontIcon Icon(string glyph = "", double size = 12)
    {
        var icon = new FontIcon
        {
            Glyph = glyph, FontSize = size, Width = size + 4, Foreground = Secondary, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return icon;
    }

    public static TextBlock Caption(string text = "", bool secondary = true) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = secondary ? Secondary : Primary,
    };

    public static Button SmallButton(string text, Action click, string? help = null)
    {
        var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(10, 3, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => click();
        if (help != null) ToolTipService.SetToolTip(button, help);
        return button;
    }

    /// <summary>Icon, text that takes the space, and buttons.</summary>
    public static Grid Row(FontIcon icon, FrameworkElement text, params UIElement[] buttons)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(icon);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        foreach (var button in buttons)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)button, row.ColumnDefinitions.Count - 1);
            row.Children.Add(button);
        }
        return row;
    }

    public static Border Divider() => new()
    {
        Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
    };

    public static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Follows the view model while it is on screen.</summary>
public abstract class SavingView : UserControl
{
    protected MainViewModel Vm { get; }
    private bool _attached;

    protected SavingView(MainViewModel vm)
    {
        Vm = vm;
        // Loaded can repeat without an Unloaded between.
        Loaded += (_, _) =>
        {
            if (!_attached) { _attached = true; Vm.PropertyChanged += OnVmChanged; }
            Refresh();
        };
        Unloaded += (_, _) => Detach();
    }

    private void Detach()
    {
        if (_attached) { _attached = false; Vm.PropertyChanged -= OnVmChanged; }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Follows(e.PropertyName)) return;
        // Unloaded does not always come when a window closes.
        if (DispatcherQueue.HasThreadAccess && XamlRoot == null) { Detach(); return; }
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else DispatcherQueue.TryEnqueue(Refresh);
    }

    protected virtual bool Follows(string? property) => property is nameof(MainViewModel.SaveState)
        or nameof(MainViewModel.TemporarySettings) or nameof(MainViewModel.PresetsDirty) or nameof(MainViewModel.ActivePreset)
        or nameof(MainViewModel.ActivePresetRecall) or nameof(MainViewModel.IsDeviceConnected);

    protected abstract void Refresh();
}

/// <summary>The foot of the Settings pages that edit the device: what it is
/// doing about the changes, and a way not to wait.</summary>
public sealed class DeviceSaveBar : SavingView
{
    private readonly FontIcon _icon = SaveUi.Icon();
    private readonly TextBlock _title = SaveUi.Caption();
    private readonly TextBlock _detail = SaveUi.Caption();
    private readonly Button _undo, _saveNow;
    private readonly StackPanel _wiring, _temporary;
    private readonly TextBlock _wiringTitle = SaveUi.Caption(secondary: false);
    private readonly Button _savePreset;
    private bool _onDevicePage, _onWiringPage, _pageUndoes;

    public DeviceSaveBar(MainViewModel vm) : base(vm)
    {
        Typography.SetNumeralAlignment(_title, FontNumeralAlignment.Tabular);
        _undo = SaveUi.SmallButton("Undo", async () =>
        {
            try
            {
                if (await vm.UndoSettingsAsync() is { Count: > 0 } problems)
                    await PresetDialogs.ProblemAsync(vm, XamlRoot, "Not Everything Was Put Back", string.Join("\n", problems));
            }
            catch (Exception ex) { Settings.SettingsWindow.WriteCrashLog("DeviceSaveBar.Undo", ex); }
        });
        _saveNow = SaveUi.SmallButton("", vm.SaveDeviceSettingsNow, SaveUi.SaveNowHelp);
        _savePreset = SaveUi.SmallButton("Save Preset", async () =>
        {
            // The main window may have a dialog of its own open.
            try { await PresetDialogs.QuickSaveAsync(vm, XamlRoot); }
            catch (Exception ex) { Settings.SettingsWindow.WriteCrashLog("DeviceSaveBar.SavePreset", ex); }
        });

        _wiring = Section(SaveUi.Row(SaveUi.Icon("\uE703"),
            new StackPanel { Children = { _wiringTitle, SaveUi.Caption("Pin, output and input changes are saved with the preset.") } },
            _savePreset));
        _temporary = Section(new TemporaryChangesRow(vm));

        var status = SaveUi.Row(_icon, new StackPanel { Children = { _title, _detail } }, _undo, _saveNow);
        // The buttons come and go; the bar keeps its height.
        status.MinHeight = 28;
        status.Margin = new Thickness(24, 6, 24, 6);
        Content = new StackPanel { Children = { SaveUi.Divider(), _wiring, _temporary, status } };
        Refresh();
    }

    private static StackPanel Section(FrameworkElement row)
    {
        row.Margin = new Thickness(24, 8, 24, 8);
        return new StackPanel { Children = { row, SaveUi.Divider() } };
    }

    /// <summary>What the page in view edits.</summary>
    public void SetPage(Settings.ISettingsPage page)
    {
        (_onDevicePage, _onWiringPage, _pageUndoes) = (page.IsDevicePage, page.HoldsWiring, page.CanUndo);
        Refresh();
    }

    protected override bool Follows(string? property) => base.Follows(property) || property is nameof(MainViewModel.SettingsUndo)
        or nameof(MainViewModel.IsUndoingSettings) or nameof(MainViewModel.DeviceFlowRunning);

    protected override void Refresh()
    {
        Visibility = SaveUi.Show(_onDevicePage && Vm.IsDeviceConnected && Vm.SaveState != null);
        if (Vm.SaveState is not { } state) return;
        bool wiring = _onWiringPage && Vm.WiringIsPresets;
        _wiring.Visibility = SaveUi.Show(wiring);
        _wiringTitle.Text = $"\"{Vm.GetPresetName(Vm.ActivePreset)}\" uses its own wiring";
        _savePreset.Visibility = SaveUi.Show(Vm.PresetsDirty);
        _temporary.Visibility = SaveUi.Show(!Vm.TemporarySettings.IsEmpty);

        var status = SaveStatus.From(state);
        bool failed = status.Kind == SaveStatusKind.Failed, saved = status.Kind == SaveStatusKind.Saved;
        _icon.Glyph = SaveUi.Glyph(status.Kind);
        _icon.Foreground = failed ? SaveUi.Warning : SaveUi.Secondary;
        _title.Text = wiring && saved ? "Device settings saved" : status.Title;
        _title.Foreground = saved ? SaveUi.Secondary : SaveUi.Primary;
        _detail.Text = failed ? status.Detail : "";
        _detail.Visibility = SaveUi.Show(failed);
        ToolTipService.SetToolTip(_title, failed || (wiring && saved) ? null : status.Detail);
        _saveNow.Content = failed ? "Try Again" : "Save Now";
        _saveNow.Visibility = SaveUi.Show(status.CanSaveNow);

        _undo.Visibility = SaveUi.Show(_pageUndoes && (Vm.SettingsUndo != null || Vm.IsUndoingSettings));
        _undo.IsEnabled = Vm.CanUndoSettings;
        ToolTipService.SetToolTip(_undo, Vm.SettingsUndo switch
        {
            SettingsUndoKind.Wiring => "Put back the last change to the inputs, outputs and pins",
            SettingsUndoKind.Controls => "Put back the last change to the controls",
            SettingsUndoKind.Device => "Put back the last change to the device settings",
            _ => null,
        });
    }
}

/// <summary>Settings that a control or an automation changed, with the choice to
/// keep them. Keep and Discard act on all of them.</summary>
public sealed class TemporaryChangesRow : SavingView
{
    private readonly FontIcon _icon = SaveUi.Icon();
    private readonly TextBlock _title = SaveUi.Caption(secondary: false);

    /// <summary>Beside the only setting that changed, naming it again is noise.</summary>
    public Func<bool> NamesSubject { get; init; } = () => true;

    public TemporaryChangesRow(MainViewModel vm) : base(vm)
    {
        var discard = SaveUi.SmallButton("Discard", () => vm.ResolveTemporarySettings(keep: false), "Go back to the stored settings");
        var keep = SaveUi.SmallButton("Keep", () => vm.ResolveTemporarySettings(keep: true), "Store these settings on the device");
        Content = SaveUi.Row(_icon,
            new StackPanel { Children = { _title, SaveUi.Caption("Lasts until the device restarts, unless you keep it.") } },
            discard, keep);
    }

    protected override void Refresh()
    {
        var changes = Vm.TemporarySettings;
        if (changes.IsEmpty) return;
        _icon.Glyph = SaveUi.Glyph(changes);
        _title.Text = (NamesSubject() ? changes.Subject(Vm.OutputName) + " changed by " : "Changed by ") + changes.Origin;
    }
}

/// <summary>The main window's reminder. Only for what would be lost with the
/// power off and what went wrong; a waiting volume is not worth a glance.</summary>
public sealed class DeviceSaveReminder : SavingView
{
    private readonly FontIcon _icon = SaveUi.Icon(size: 11);
    private readonly TextBlock _label = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Flyout _flyout;

    public DeviceSaveReminder(MainViewModel vm) : base(vm)
    {
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _icon, _label } },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(6, 2, 6, 3),
        };
        ToolTipService.SetToolTip(button, "Show details");
        _flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top };
        _flyout.Content = new DeviceSaveDetails(vm, () => _flyout.Hide());
        button.Flyout = _flyout;
        Content = button;
    }

    /// <summary>Whether there is something to remind of.</summary>
    public static bool IsDue(MainViewModel vm) => vm.IsDeviceConnected && Label(vm) != null;

    private static (string Text, string Glyph)? Label(MainViewModel vm)
    {
        if (vm.SaveState is not { } state) return null;
        if (state.Has(SaveFlags.WriteFailed)) return ("Not saved", SaveUi.Glyph(SaveStatusKind.Failed));
        if (!vm.TemporarySettings.IsEmpty) return ("Temporary change", SaveUi.Glyph(vm.TemporarySettings));
        return vm.DeviceWaitsForSilence ? ("Not saved yet", SaveUi.Glyph(SaveStatusKind.AtSilence)) : null;
    }

    protected override void Refresh()
    {
        if (Label(Vm) is not { } label || !Vm.IsDeviceConnected)
        {
            _flyout.Hide();
            return;
        }
        (_label.Text, _icon.Glyph) = label;
        _label.Foreground = _icon.Foreground = Vm.SaveState?.Has(SaveFlags.WriteFailed) == true ? SaveUi.Warning : SaveUi.Secondary;
    }
}

/// <summary>What the reminder opens.</summary>
internal sealed class DeviceSaveDetails : SavingView
{
    private readonly TextBlock _title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detail = SaveUi.Caption();
    private readonly Button _saveNow;
    private readonly StackPanel _status;
    private readonly Border _divider = SaveUi.Divider();
    private readonly TemporaryChangesRow _temporary;

    public DeviceSaveDetails(MainViewModel vm, Action close) : base(vm)
    {
        _saveNow = SaveUi.SmallButton("", () => { vm.SaveDeviceSettingsNow(); close(); }, SaveUi.SaveNowHelp);
        _saveNow.Margin = new Thickness(0, 6, 0, 0);
        _status = new StackPanel { Spacing = 2, Children = { _title, _detail, _saveNow } };
        _temporary = new TemporaryChangesRow(vm);
        Content = new StackPanel { Width = 320, Spacing = 12, Children = { _status, _divider, _temporary } };
        Refresh();
    }

    protected override void Refresh()
    {
        if (Vm.SaveState is not { } state) return;
        var status = SaveStatus.From(state);
        bool temporary = !Vm.TemporarySettings.IsEmpty;
        _title.Text = status.Title;
        _detail.Text = status.Detail;
        _saveNow.Content = status.Kind == SaveStatusKind.Failed ? "Try Again" : "Save Now";
        _status.Visibility = SaveUi.Show(status.CanSaveNow);
        _temporary.Visibility = SaveUi.Show(temporary);
        _divider.Visibility = SaveUi.Show(status.CanSaveNow && temporary);
    }
}

/// <summary>What the active preset brings back besides its sound.</summary>
internal sealed class PresetOptionsPanel : SavingView
{
    private readonly TextBlock _intro = SaveUi.Caption();
    private readonly TextBlock _wiringDetail = SaveUi.Caption();
    private readonly List<(CheckBox Box, PresetRecall Part)> _options = new();
    /// <summary>The preset the boxes show.</summary>
    private int _slot = -1;
    private readonly StackPanel _save;
    private bool _refreshing, _busy;

    public PresetOptionsPanel(MainViewModel vm, Action close, Func<Task> savePreset) : base(vm)
    {
        var options = new StackPanel();
        void Add(PresetRecall part, object content)
        {
            var box = new CheckBox { Content = content, MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Top };
            box.Click += OnClick;
            _options.Add((box, part));
            options.Children.Add(box);
        }
        Add(PresetRecall.Input, "Input");
        Add(PresetRecall.ListeningVolume, "Listening volume");
        Add(PresetRecall.MasterVolume, "Master volume");
        Add(PresetRecall.Wiring, new StackPanel
        {
            Spacing = 2, Children = { new TextBlock { Text = "Wiring" }, _wiringDetail },
        });
        AutomationProperties.SetName(_options[^1].Box, "Wiring");

        var save = SaveUi.SmallButton("Save Preset", async () => { close(); await savePreset(); });
        var stored = SaveUi.Caption("Stored when you save the preset.");
        stored.VerticalAlignment = VerticalAlignment.Center;
        var saveRow = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        Grid.SetColumn(save, 1);
        saveRow.Children.Add(stored);
        saveRow.Children.Add(save);
        _save = new StackPanel { Spacing = 12, Children = { SaveUi.Divider(), saveRow } };

        Content = new StackPanel
        {
            Width = 300, Spacing = 12,
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "Preset Options", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        _intro,
                    },
                },
                options, _save,
            },
        };
        Refresh();
    }

    protected override void Refresh()
    {
        _refreshing = true;
        _slot = Vm.ActivePreset;
        _intro.Text = $"What \"{Vm.GetPresetName(Math.Max(0, Vm.ActivePreset))}\" brings back besides its sound. "
                      + "Whatever is off stays as it is when you load it.";
        foreach (var (box, part) in _options)
        {
            box.IsChecked = Vm.ActivePresetRecall.HasFlag(part);
            box.IsEnabled = Vm.IsDeviceConnected && !_busy;
        }
        _wiringDetail.Text = Vm.ActivePresetRecall.HasFlag(PresetRecall.Wiring)
            ? "Changes to pins, output types and inputs belong to this preset. Turning this off goes back to the device's wiring at once."
            : "Pins, output types and inputs. The preset starts with a copy of what is in use now.";
        _save.Visibility = SaveUi.Show(Vm.PresetsDirty);
        _refreshing = false;
    }

    /// <summary>One at a time: a change of the wiring takes the device a moment.</summary>
    private async void OnClick(object sender, RoutedEventArgs e)
    {
        if (_refreshing || _busy) return;
        var (box, part) = _options.First(o => ReferenceEquals(o.Box, sender));
        _busy = true;
        try { await Vm.SetActivePresetRecallAsync(_slot, part, box.IsChecked == true); }
        finally { _busy = false; }
        Refresh();
    }
}
