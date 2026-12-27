using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Tone controls: one set of knobs for every output in the mask. The device
/// keeps each knob's value whatever the mode, so a mode that lacks one, or has a
/// narrower range, leaves it alone.
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty] private bool _toneEnabled = true;
    [ObservableProperty] private ToneMode _toneMode;
    [ObservableProperty] private float _toneBassDb;
    [ObservableProperty] private float _toneTrebleDb;
    [ObservableProperty] private float _toneTiltDb;
    /// <summary>Bit k runs the filters on output k.</summary>
    [ObservableProperty] private int _toneOutputMask = 0xFFFF;

    public enum ToneKnob { Bass, Treble, Tilt }

    partial void OnToneEnabledChanged(bool value) => UserWrite(() => _device.SetToneEnabled(value));
    partial void OnToneModeChanged(ToneMode value) => UserWrite(() => _device.SetToneMode((byte)value));
    partial void OnToneBassDbChanged(float value) => UserWrite(() => _device.SetToneBass(value));
    partial void OnToneTrebleDbChanged(float value) => UserWrite(() => _device.SetToneTreble(value));
    partial void OnToneTiltDbChanged(float value) => UserWrite(() => _device.SetToneTilt(value));
    partial void OnToneOutputMaskChanged(int value) => UserWrite(() => _device.SetToneMask((ushort)value));

    public void SetTone(ToneKnob knob, float db)
    {
        db = Math.Clamp(db, -ToneModes.RangeDb, ToneModes.RangeDb);
        switch (knob)
        {
            case ToneKnob.Bass: ToneBassDb = db; break;
            case ToneKnob.Treble: ToneTrebleDb = db; break;
            default: ToneTiltDb = db; break;
        }
    }

    /// <summary>A knob's value during a drag; <see cref="SetTone"/> commits it.</summary>
    public void SendToneLive(ToneKnob knob, float db)
    {
        db = Math.Clamp(db, -ToneModes.RangeDb, ToneModes.RangeDb);
        DeviceWrite(() => _ = knob switch
        {
            ToneKnob.Bass => _device.SetToneBass(db),
            ToneKnob.Treble => _device.SetToneTreble(db),
            _ => _device.SetToneTilt(db),
        });
    }

    private void SeedToneFromBulk(BulkParams bp)
    {
        ToneEnabled = bp.ToneEnabled;
        ToneMode = (ToneMode)bp.ToneMode;
        ToneOutputMask = bp.ToneOutputMask;
        ToneBassDb = bp.ToneBassDb;
        ToneTrebleDb = bp.ToneTrebleDb;
        ToneTiltDb = bp.ToneTiltDb;
    }

    private void FetchTone()
    {
        var enabled = _device.GetToneEnabled();
        var mode = _device.GetToneMode();
        var mask = _device.GetToneMask();
        var bass = _device.GetToneBass();
        var treble = _device.GetToneTreble();
        var tilt = _device.GetToneTilt();
        _dispatcher.TryEnqueue(() => ApplyFromDevice(() =>
        {
            if (enabled is { } e) ToneEnabled = e;
            if (mode is { } m) ToneMode = (ToneMode)m;
            if (mask is { } o) ToneOutputMask = o;
            if (bass is { } b) ToneBassDb = b;
            if (treble is { } t) ToneTrebleDb = t;
            if (tilt is { } i) ToneTiltDb = i;
        }));
    }
}
