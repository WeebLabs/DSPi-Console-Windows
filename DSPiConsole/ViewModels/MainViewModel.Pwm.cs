using System;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// PWM output slots (firmware 1.1.7, Mac 589e136). A PWM slot drives the A and
/// B outputs of one hardware PWM slice: its data pin is the left channel and
/// OUTPUT.PIN_R the right. The right pin and the quality level are stored for
/// every slot type, so a slot switched back to PWM keeps them.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Factory right pins: each slot's data-pin partner (pin XOR 1).</summary>
    public static readonly byte[] OutputPinRDefaults = { 7, 6, 9, 8 };

    public const byte PwmLevelLow = 0, PwmLevelMedium = 1, PwmLevelHigh = 2;

    private readonly byte[] _outputPinsR = (byte[])OutputPinRDefaults.Clone();
    private readonly byte[] _pwmLevels = { PwmLevelHigh, PwmLevelHigh, PwmLevelHigh, PwmLevelHigh };

    /// <summary>The PWM slot type, its right pins and levels (wire V38).</summary>
    public bool PwmSupported => Has(VC.OUTPUT.PWM_LEVEL);

    public bool AnySlotIsPwm => _outputSlotTypes.Take(NumOutputSlots).Any(t => t == OutputSlotType.Pwm);

    public byte GetOutputPinR(int slot) => slot >= 0 && slot < _outputPinsR.Length ? _outputPinsR[slot] : (byte)0;
    public byte GetPwmLevel(int slot) => slot >= 0 && slot < _pwmLevels.Length ? _pwmLevels[slot] : PwmLevelHigh;

    public static string PwmLevelName(byte level) => level switch
    {
        PwmLevelLow => "Low",
        PwmLevelMedium => "Medium",
        _ => "High",
    };

    public static string OutputTypeName(OutputSlotType type) => type switch
    {
        OutputSlotType.I2S => "I2S",
        OutputSlotType.Pwm => "PWM",
        _ => "S/PDIF",
    };

    public void FetchOutputPinR(int slot)
    {
        if (slot < 0 || slot >= _outputPinsR.Length) return;
        if (_device.GetOutputPinR(slot) is { } pin) _outputPinsR[slot] = pin;
    }

    public void FetchPwmLevel(int slot)
    {
        if (slot < 0 || slot >= _pwmLevels.Length) return;
        if (_device.GetPwmLevel(slot) is { } level) _pwmLevels[slot] = level;
    }

    /// <summary>Set a slot's PWM right pin. It must pair with the left pin
    /// whatever the slot type; 0xFF resets it to the partner.</summary>
    public byte SetOutputPinR(int slot, byte pin)
    {
        if (slot < 0 || slot >= _outputPinsR.Length) return PinConfigResult.InvalidOutput;
        byte before = _outputPinsR[slot];
        var status = _device.SetOutputPinR(slot, pin);
        if (status == PinConfigResult.Success)
        {
            if (pin == 0xFF) FetchOutputPinR(slot);
            else _outputPinsR[slot] = pin;
            byte now = _outputPinsR[slot];
            if (before != now)
                RecordIoUndo(() => SetOutputPinR(slot, before),
                    c => { if (c.OutputPinsR is { } a && slot < a.Length) a[slot] = before; });
            CheckDirty();
        }
        return status;
    }

    /// <summary>Set a slot's PWM quality (stored for every slot type).</summary>
    public byte SetPwmLevel(int slot, byte level)
    {
        if (slot < 0 || slot >= _pwmLevels.Length || level > PwmLevelHigh) return PinConfigResult.InvalidPin;
        byte before = _pwmLevels[slot];
        if (!_device.SetPwmLevel(slot, level)) return PIN_IO_NO_ANSWER;
        _pwmLevels[slot] = level;
        if (before != level)
            RecordIoUndo(() => SetPwmLevel(slot, before),
                c => { if (c.PwmLevels is { } a && slot < a.Length) a[slot] = before; });
        CheckDirty();
        return PinConfigResult.Success;
    }

    private const byte PIN_IO_NO_ANSWER = 0xFF;

    private void SeedPwmFromBulk(BulkParams bp)
    {
        for (int i = 0; i < Math.Min(bp.PinsR.Length, _outputPinsR.Length); i++) _outputPinsR[i] = bp.PinsR[i];
        for (int i = 0; i < Math.Min(bp.PwmLevels.Length, _pwmLevels.Length); i++) _pwmLevels[i] = bp.PwmLevels[i];
    }

    /// <summary>The device moved a slot on its own (a PARAM_CHANGED for a type,
    /// a right pin or a level: a left-pin SET that moved the partner, a type it
    /// reverted). Re-read every slot and tell the Outputs page.</summary>
    private void RefetchOutputSlots(bool readTypes = true)
    {
        Task.Run(() =>
        {
            for (int s = 0; s < NumOutputSlots; s++)
            {
                if (readTypes) FetchOutputSlotType(s);
                FetchOutputPin(s);
                FetchOutputPinR(s);
                FetchPwmLevel(s);
            }
            _dispatcher.TryEnqueue(() =>
            {
                UpdateDynamicChannelNames();
                OnPropertyChanged(nameof(AnySlotIsI2S));
                OnPropertyChanged(nameof(AnySlotIsPwm));
                OnPropertyChanged(OutputSlotsProperty);
            });
        });
    }

    /// <summary>Slot types from a PARAM_CHANGED payload starting at slot
    /// <paramref name="first"/>: the types the slots will run.</summary>
    private void ApplyNotifiedSlotTypes(int first, byte[]? payload)
    {
        if (payload == null) return;
        for (int i = 0; i < payload.Length; i++)
        {
            int slot = first + i;
            if (slot < 0 || slot >= _outputSlotTypes.Length || slot >= 4) break;
            if (Enum.IsDefined(typeof(OutputSlotType), payload[i]))
                _outputSlotTypes[slot] = (OutputSlotType)payload[i];
        }
    }

    /// <summary>Raised (as a property name) when slot types, pins or PWM levels
    /// changed behind the Outputs page.</summary>
    public const string OutputSlotsProperty = "OutputSlots";
}
