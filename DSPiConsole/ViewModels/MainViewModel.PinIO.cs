using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Applying many pin settings at once (the Mac's PinIOApplyDevice). Firmware
/// 1.1.7 lets a function hold its pins only while it is in use, so a sequence
/// of plain SETs in the old order is refused part-way; the preset import,
/// Settings Revert and Reset Pins go through <see cref="PinIOApply"/> instead,
/// which releases, stores, moves and starts in the order the board accepts.
/// </summary>
public partial class MainViewModel
{
    /// <summary>The board's IO configuration as this view model holds it. Null
    /// fields are features this board lacks.</summary>
    public PinIOConfig CurrentPinIOConfig()
    {
        int slots = NumOutputSlots;
        var c = new PinIOConfig
        {
            SlotTypes = Enumerable.Range(0, slots).Select(s => (byte)GetOutputSlotType(s)).ToArray(),
            OutputPins = Enumerable.Range(0, slots).Select(GetOutputPinValue).ToArray(),
            OutputPinsR = PwmSupported ? Enumerable.Range(0, slots).Select(GetOutputPinR).ToArray() : null,
            PwmLevels = PwmSupported ? Enumerable.Range(0, slots).Select(GetPwmLevel).ToArray() : null,
            BckPins = I2sClockPinModeSupported ? new[] { I2SBckPin, I2sBckPinSlave } : new[] { I2SBckPin, I2SBckPin },
            ClockPinMode = I2sClockPinModeSupported ? I2sClockPinMode : null,
            ClockMode = I2sClockModeSupported ? I2sClockMode : null,
            MckEnabled = MckEnabled,
            MckPin = MckPin,
            MckMultiplier = MckMultiplier,
        };
        if (InputSourceSupported)
        {
            int inputs = MultiSpdifSupported ? SpdifInputCount : 1;
            c.SpdifPins = Enumerable.Range(0, inputs).Select(SpdifRxPinAt).ToArray();
            c.SpdifEnabled = SpdifRxEnabled;
            c.SpdifCount = MultiSpdifSupported ? SpdifEnabledCount : null;
            c.InputSource = (int)ActiveInputSource;
        }
        if (InputI2sSupported)
        {
            c.I2sEnabled = I2sInputEnabled;
            c.I2sChannels = I2sInputChannels;
            c.I2sRxPins = Enumerable.Range(0, I2sMaxPairs).Select(I2sRxPinAt).ToArray();
            c.I2sRate = I2sInputRateHz;
        }
        if (AdatSupported)
        {
            c.AdatPin = AdatPin;
            c.AdatEnabled = AdatEnabled;
        }
        if (AdatInputSupported)
        {
            c.AdatInPin = AdatInputPin;
            c.AdatInEnabled = AdatInputEnabled;
            c.AdatInClockMode = AdatInputClockMode;
        }
        return c;
    }

    /// <summary>
    /// Move the board to <paramref name="target"/> (null fields: leave alone).
    /// Blocking; call off the UI thread. Returns what was refused and what the
    /// routine did on the way (a temporary pin, a source it kept).
    /// </summary>
    public (IReadOnlyList<string> Problems, IReadOnlyList<string> Notes) ApplyPinIO(PinIOConfig target)
    {
        var device = new VmPinIODevice(this);
        ulong connection = _device.Transport.Generation;
        var current = CurrentPinIOConfig();
        // Over Wi-Fi the wired-only fields (clocks, MCK, input pins) stay as the
        // board has them: never tried, so nothing is refused part-way, and each
        // one the target wanted changed is reported.
        var held = new List<string>();
        target = WiredOnlyGate.HoldRefused(current, target, IsOverWifi, held);
        var run = new PinIOApply(device, current, target)
        {
            StillCurrent = () => IsDeviceConnected && _device.Transport.Generation == connection,
        };
        run.Run();
        RefreshPinMap(force: true);
        return (held.Count == 0 ? run.Problems : held.Concat(run.Problems).ToArray(), run.Notes);
    }

    /// <summary>The view model's setters as the routine's device: each SET is
    /// recorded and notified exactly as a Settings edit would be.</summary>
    private sealed class VmPinIODevice(MainViewModel vm) : IPinIODevice
    {
        private static readonly TimeSpan ApplyTimeout = TimeSpan.FromMilliseconds(1500);

        public byte Perform(PinIOOp op) => op switch
        {
            PinIOOp.SlotType o => vm.SetOutputSlotType(o.Slot, (OutputSlotType)o.Type),
            PinIOOp.OutputPin o => vm.SetOutputPinValue(o.Index, o.Pin),
            PinIOOp.BckPin { Role: 0 } o => vm.SetI2SBckPin(o.Pin),
            PinIOOp.BckPin o => vm.SetI2sBckPinSlave(o.Pin),
            PinIOOp.ClockPinMode o => vm.SetI2sClockPinMode(o.Mode),
            PinIOOp.ClockMode o => ClockMode(o.Mode),
            PinIOOp.MckEnable o => vm.SetMckEnable(o.On),
            PinIOOp.MckPin o => vm.SetMckPin(o.Pin),
            PinIOOp.MckMultiplier o => vm.SetMckMultiplier(o.Multiplier),
            PinIOOp.SpdifPin o => vm.SetSpdifRxPin(o.Pin, o.Index),
            PinIOOp.SpdifEnable o => vm.SetSpdifRxEnable(o.On),
            PinIOOp.SpdifCount o => vm.SetSpdifInputCount(o.Count),
            PinIOOp.I2sEnable o => vm.SetI2sInputEnable(o.On),
            PinIOOp.I2sChannels o => vm.SetI2sInputChannels(o.Channels),
            PinIOOp.I2sRxPin o => vm.SetI2sRxPin(o.Pin, o.Pair),
            PinIOOp.I2sRate o => vm.SetI2sInputRate(o.Rate) ? PinIO.PinConfigSuccess : PinIO.NoAnswer,
            PinIOOp.InputSource o => vm._device.SetInputSource((InputSource)o.Source) ? PinIO.PinConfigSuccess : PinIO.NoAnswer,
            PinIOOp.AdatPin o => vm.SetAdatPin(o.Pin),
            PinIOOp.AdatEnable o => vm.SetAdatEnable(o.On),
            PinIOOp.AdatInPin o => vm.SetAdatInputPin(o.Pin),
            PinIOOp.AdatInClockMode o => vm.SetAdatInputClockMode(o.Mode),
            PinIOOp.AdatInEnable o => vm.SetAdatInputEnable(o.On),
            PinIOOp.OutputPinR o => vm.SetOutputPinR(o.Index, o.Pin),
            PinIOOp.PwmLevel o => vm.SetPwmLevel(o.Index, o.Level),
            _ => PinIO.PinConfigInvalidOutput,
        };

        /// <summary>The clock mode SET reads the live mode back itself.</summary>
        private byte ClockMode(byte mode)
        {
            vm.SetI2sClockMode(mode);
            return vm.I2sClockMode == mode ? PinIO.PinConfigSuccess : PinIO.NoAnswer;
        }

        public bool WaitForApply(PinIOOp op)
        {
            Func<bool> landed = op switch
            {
                PinIOOp.SlotType o => () => vm._device.GetOutputType(o.Slot) is { } t && (byte)t == o.Type,
                PinIOOp.InputSource o => () => vm._device.GetInputSource() is { } s && (int)s == o.Source,
                _ => () => true,   // the clock mode SET already read it back
            };
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < ApplyTimeout)
            {
                if (landed()) return true;
                Thread.Sleep(25);
            }
            return landed();
        }

        public ulong? FreeMaskForOutput(int outputIndex) => FreeMask(PinAvailKey.Output(outputIndex));
        public ulong? FreeMaskForSpdifInput(int spdifInput) => FreeMask(PinAvailKey.SpdifRx(spdifInput));
        public ulong? FreeMaskForI2sPair(int i2sPair) => FreeMask(PinAvailKey.I2sRx(i2sPair));

        /// <summary>A fresh availability GET, not the cached map: the routine
        /// asks mid-apply, after its own SETs moved things.</summary>
        private ulong? FreeMask(PinAvailKey key)
        {
            if (vm._device.Get(key.Command, key.Address, PinAvailability.MaxReplySize, out var data) != LinkStatus.Ok
                || PinAvailability.Decode(data) is not { } a || a.Masks.Count == 0 || a.Masks[0].Count == 0) return null;
            return a.Masks[0][0].Free;
        }

        public IReadOnlySet<byte>? ClaimedPins()
        {
            if (vm._device.Get(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var data) != LinkStatus.Ok
                || PinClaimsReply.Decode(data) is not { } reply) return null;
            return reply.Claims.Select(c => c.Gpio).ToHashSet();
        }

        public string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins)
        {
            var (function, index) = op switch
            {
                PinIOOp.OutputPin o when vm.GetOutputSlotType(o.Index) == OutputSlotType.Pwm => ((PinFunction?)PinFunction.PwmOut, o.Index),
                PinIOOp.OutputPin o => ((PinFunction?)PinFunction.Output, o.Index),
                PinIOOp.OutputPinR o => (PinFunction.PwmOut, o.Index),
                PinIOOp.SlotType { Type: PinIO.OutputTypePwm } o => (PinFunction.PwmOut, o.Slot),
                PinIOOp.SlotType o => (PinFunction.Output, o.Slot),
                PinIOOp.BckPin o => (PinFunction.I2sClock, o.Role),
                PinIOOp.MckEnable or PinIOOp.MckPin => (PinFunction.Mck, 0),
                PinIOOp.SpdifPin o => (PinFunction.SpdifRx, o.Index),
                PinIOOp.SpdifEnable or PinIOOp.SpdifCount => (PinFunction.SpdifRx, -1),
                PinIOOp.I2sRxPin o => (PinFunction.I2sRx, o.Pair),
                PinIOOp.I2sEnable or PinIOOp.I2sChannels => (PinFunction.I2sRx, -1),
                PinIOOp.AdatPin or PinIOOp.AdatEnable => (PinFunction.AdatTx, 0),
                PinIOOp.AdatInPin or PinIOOp.AdatInEnable => (PinFunction.AdatRx, 0),
                _ => ((PinFunction?)null, 0),
            };
            return vm.DescribePinConflict(pins.Select(p => (int)p), function, index);
        }
    }
}
