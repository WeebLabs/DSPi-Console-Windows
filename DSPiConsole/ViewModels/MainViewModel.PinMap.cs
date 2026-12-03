using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Settings;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

public partial class MainViewModel
{
    private PinMapStore? _pinMap;
    public PinMapStore PinMap => _pinMap ??= CreatePinMapStore();

    public PinMapSnapshot PinMapSnapshot => PinMap.Snapshot;

    public string? PinMapUnavailableReason => PinOwnership.UnavailableReason(PinMap.Snapshot.Support);

    private PinMapStore CreatePinMapStore()
    {
        var store = new PinMapStore(_device.PinMapTransport);
        store.SnapshotChanged += _ => _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(PinMapSnapshot));
            OnPropertyChanged(nameof(PinMapUnavailableReason));
            HardwarePins.RaisePinAssignmentsChanged();
        });
        return store;
    }

    public PinMapShape CurrentPinMapShape
    {
        get
        {
            var csTypes = new List<int>();
            if (ControlSurfacesSupported && _csCaps is { } caps)
            {
                for (int t = 1; t < caps.TypeCount; t++)
                {
                    if (caps.Types[t].PinCount > 0) csTypes.Add(t);
                }
            }

            return new PinMapShape(
                PinOutputs: NumOutputSlots + 1,
                SpdifInputs: InputSourceSupported ? Math.Max(1, SpdifInputCount) : 0,
                I2sPairs: InputI2sSupported ? I2sMaxPairs : 0,
                CsTypes: csTypes);
        }
    }

    public void RefreshPinMap(bool force = false)
    {
        PinMap.UpdateShape(CurrentPinMapShape);
        PinMap.RequestRefresh(force);
    }

    public PinNamingOptions PinNamingOpts => new(
        MultiSpdif: MultiSpdifSupported,
        SpdifInputCount: SpdifInputCount,
        I2sMaxPairs: I2sMaxPairs,
        CsNameLookup: s => s >= 0 && s < CsNames.Count && !string.IsNullOrWhiteSpace(CsNames[s]) ? CsNames[s] : null);

    public IReadOnlyList<PinChoice> BuildPinChoices(
        PinAvailKey key,
        PinPickerMode mode,
        PinFunction function,
        int index = 0,
        int role = 0,
        int? group = null,
        byte? current = null,
        ulong extraFree = 0)
    {
        var snap = PinMap.Snapshot;
        snap.Avail.TryGetValue(key, out var avail);
        return PinOwnership.BuildChoices(avail, snap, mode, function, PinNamingOpts, index, role, group, current, extraFree);
    }

    public IReadOnlyList<PinChoice> BuildCsPinChoices(int slot, int type, byte? current = null, ulong extraFree = 0)
    {
        var snap = PinMap.Snapshot;
        snap.Cs.TryGetValue(new CsAvailKey(slot, type), out var avail);
        return PinOwnership.BuildChoices(avail, snap, PinPickerMode.Claim, PinFunction.ControlSurface, PinNamingOpts,
            slot, 0, null, current, extraFree);
    }

    public IReadOnlyList<PinDisplayClaim> PinClaimsForDisplay(byte pin) =>
        PinOwnership.ClaimsForDisplay(PinMap.Snapshot, pin, PinNamingOpts);

    public string? DescribePinConflict(PinFunction? function = null, int index = 0, params byte[] pins)
    {
        if (_device.PinMapTransport.ControlIn(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var data) != LinkStatus.Ok)
            return null;
        var reply = PinClaimsReply.Decode(data);
        if (reply == null) return null;
        return PinOwnership.DescribePinConflict(reply.Claims, PinNamingOpts, function, index, pins);
    }

    public byte[] ActiveI2sClockPins
    {
        get
        {
            byte bck = I2sClockPinMode == PinIOConfig.ClockPinModeSplit && I2sClockMode == PinIOConfig.ClockModeSlave
                ? I2sBckPinSlave
                : I2SBckPin;
            return new[] { bck, (byte)(bck + 1) };
        }
    }

    /// <summary>
    /// Pre-checks required pins before switching an output slot to I2S.
    /// Returns null if all required pins are free, or a human-readable conflict description.
    /// </summary>
    public string? PreCheckI2sOutputSlot(int slot)
    {
        if (PinMap.Snapshot.Support != PinMapSupport.Supported) return null;
        var clockPins = ActiveI2sClockPins;
        var needed = new List<byte>(3) { clockPins[0], clockPins[1] };
        byte slotPin = GetOutputPinValue(slot);
        if (slotPin != 0xFF) needed.Add(slotPin);
        return PinOwnership.DescribePinConflict(
            PinMap.Snapshot.Claims, PinNamingOpts, PinFunction.Output, slot, needed);
    }

    /// <summary>
    /// Pre-checks required pins before switching the input source to I2S.
    /// Returns null if all required pins are free, or a human-readable conflict description.
    /// </summary>
    public string? PreCheckI2sInputSource()
    {
        if (PinMap.Snapshot.Support != PinMapSupport.Supported) return null;
        var needed = new List<byte>();
        if (!AnySlotIsI2S) needed.AddRange(ActiveI2sClockPins);
        for (int p = 0; p < I2sActivePairs; p++) needed.Add(I2sRxPinAt(p));
        return PinOwnership.DescribePinConflict(
            PinMap.Snapshot.Claims, PinNamingOpts, PinFunction.I2sRx, 0, needed);
    }

    private void ReportPinSubstitutions()
    {
        if (_device.PinMapTransport.ControlIn(VC.SYS.PIN_STATE, 0, PinStateReply.WireSize, out var data) != LinkStatus.Ok)
            return;
        var state = PinStateReply.Decode(data);
        if (state == null) return;
        if (PinOwnership.FormatSubstitutedNotice(state) is { } msg)
        {
            _dispatcher.TryEnqueue(() =>
                DeviceRefusalNotice.Post(new VendorRefusal(VC.SYS.PIN_STATE, 0, LinkStatus.VcPinInUse)));
            System.Diagnostics.Debug.WriteLine(msg);
        }
    }

    public PinIOConfig CapturePinIOConfig()
    {
        int slots = NumOutputSlots;
        var slotTypes = new byte[slots];
        for (int s = 0; s < slots; s++) slotTypes[s] = (byte)GetOutputSlotType(s);

        var pinOutputs = HardwarePins.AllPinOutputs(Platform);
        var outPins = new byte[pinOutputs.Count];
        for (int i = 0; i < pinOutputs.Count; i++) outPins[i] = GetOutputPinValue(pinOutputs[i].Id);

        int pdmMatrixIdx = ActiveOutputs.Count - 1;
        bool? pdmOn = pdmMatrixIdx >= 0 ? IsOutputEnabled(pdmMatrixIdx) : null;

        var c = new PinIOConfig
        {
            SlotTypes = slotTypes,
            OutputPins = outPins,
            PdmEnabled = pdmOn,
            InputSource = InputSourceSupported ? (int)ActiveInputSource : null,
        };

        if (!Platform.StartsWith("STM32", StringComparison.Ordinal))
        {
            c.BckPins = new[] { I2SBckPin, I2sBckPinSlave };
            c.MckEnabled = MckEnabled;
            c.MckPin = MckPin;
            c.MckMultiplier = MckMultiplier;
        }
        if (I2sClockPinModeSupported) c.ClockPinMode = I2sClockPinMode;
        if (I2sClockModeSupported) c.ClockMode = I2sClockMode;

        if (InputSourceSupported)
        {
            int limit = MultiSpdifSupported ? SpdifInputCount : 1;
            var spdifPins = new byte[limit];
            for (int i = 0; i < limit; i++) spdifPins[i] = SpdifRxPinAt(i);
            c.SpdifPins = spdifPins;
            c.SpdifEnabled = true;
            if (MultiSpdifSupported) c.SpdifCount = limit;
        }

        if (InputI2sSupported)
        {
            int maxPairs = I2sMaxPairs;
            var rxPins = new byte[maxPairs];
            for (int p = 0; p < maxPairs; p++) rxPins[p] = I2sRxPinAt(p);
            c.I2sEnabled = true;
            c.I2sChannels = I2sInputChannels;
            c.I2sRxPins = rxPins;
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
            c.AdatInClockMode = AdatInputClockMode;
            c.AdatInEnabled = AdatInputEnabled;
        }

        return c;
    }

    public PinIOConfig TargetFromSnapshot(PresetSnapshot snap)
    {
        int slots = NumOutputSlots;
        var slotTypes = new byte[slots];
        for (int s = 0; s < slots; s++)
            slotTypes[s] = s < snap.OutputSlotTypes.Length ? snap.OutputSlotTypes[s] : (byte)0;

        var pinOutputs = HardwarePins.AllPinOutputs(Platform);
        var outPins = new byte[pinOutputs.Count];
        for (int i = 0; i < pinOutputs.Count; i++)
            outPins[i] = snap.OutputPins.TryGetValue(pinOutputs[i].Id, out var p) ? p : pinOutputs[i].DefaultPin;

        int pdmMatrixIdx = ActiveOutputs.Count - 1;
        bool? pdmOn = pdmMatrixIdx >= 0 && snap.OutputEnabled.TryGetValue(pdmMatrixIdx, out var en) ? en : null;

        var c = new PinIOConfig
        {
            SlotTypes = slotTypes,
            OutputPins = outPins,
            PdmEnabled = pdmOn,
            InputSource = null, // Revert leaves the active input source untouched
        };

        if (!Platform.StartsWith("STM32", StringComparison.Ordinal))
        {
            c.BckPins = new[] { snap.I2SBckPin, snap.I2sBckPinSlave };
            c.MckEnabled = snap.MckEnabled;
            c.MckPin = snap.MckPin;
            c.MckMultiplier = snap.MckMultiplier;
        }
        if (I2sClockPinModeSupported) c.ClockPinMode = snap.I2sClockPinMode;
        if (I2sClockModeSupported) c.ClockMode = snap.I2sClockMode;

        if (InputSourceSupported)
        {
            int limit = MultiSpdifSupported ? SpdifInputCount : 1;
            var spdifPins = new byte[limit];
            spdifPins[0] = snap.SpdifRxPin;
            for (int i = 1; i < limit; i++)
                spdifPins[i] = i - 1 < snap.SpdifRxPinsExt.Length ? snap.SpdifRxPinsExt[i - 1] : (byte)0;
            c.SpdifPins = spdifPins;
            if (MultiSpdifSupported)
            {
                int count = 1;
                for (int i = 1; i < limit; i++)
                {
                    if ((snap.SpdifEnabledExt & (1 << (i - 1))) != 0) count = i + 1;
                }
                c.SpdifCount = count;
            }
        }

        if (InputI2sSupported)
        {
            int maxPairs = I2sMaxPairs;
            var rxPins = new byte[maxPairs];
            rxPins[0] = snap.I2sRxPin;
            for (int p = 1; p < maxPairs; p++)
                rxPins[p] = p - 1 < snap.I2sRxPinsExt.Length ? snap.I2sRxPinsExt[p - 1] : (byte)0;
            c.I2sChannels = snap.I2sInputChannels;
            c.I2sRxPins = rxPins;
            c.I2sRate = snap.I2sInputRateHz;
        }

        if (AdatSupported)
        {
            c.AdatPin = snap.AdatPin;
            c.AdatEnabled = snap.AdatEnabled;
        }

        if (AdatInputSupported)
        {
            c.AdatInPin = snap.AdatInputPin;
            c.AdatInClockMode = snap.AdatInputClockMode;
            c.AdatInEnabled = snap.AdatInputEnabled;
        }

        return c;
    }

    public PinIOApply ApplyPinIO(PinIOConfig current, PinIOConfig target, bool interactive = false)
    {
        ulong gen = _device.PinMapTransport.Generation;
        var routine = new PinIOApply(new ViewModelPinIODevice(this), current, target, interactive)
        {
            StillCurrent = () => _device.PinMapTransport.Generation == gen,
        };
        routine.Run();
        _dispatcher.TryEnqueue(() => RefreshPinMap());
        return routine;
    }

    private sealed class ViewModelPinIODevice : IPinIODevice
    {
        private readonly MainViewModel _vm;

        public ViewModelPinIODevice(MainViewModel vm) => _vm = vm;

        public byte Perform(PinIOOp op) => op.Kind switch
        {
            PinIOOpKind.SlotType => _vm.SetOutputSlotType(op.Index, (OutputSlotType)op.ByteArg),
            PinIOOpKind.OutputPin => _vm.SetOutputPinValue(op.Index, op.ByteArg),
            PinIOOpKind.PdmEnable => SetPdmEnable(op.BoolArg),
            PinIOOpKind.BckPin => op.Index == 0 ? _vm.SetI2SBckPin(op.ByteArg) : _vm.SetI2sBckPinSlave(op.ByteArg),
            PinIOOpKind.ClockPinMode => _vm.SetI2sClockPinMode(op.ByteArg),
            PinIOOpKind.ClockMode => SetClockMode(op.ByteArg),
            PinIOOpKind.MckEnable => _vm.SetMckEnable(op.BoolArg),
            PinIOOpKind.MckPin => _vm.SetMckPin(op.ByteArg),
            PinIOOpKind.MckMultiplier => _vm.SetMckMultiplier(op.IntArg),
            PinIOOpKind.SpdifPin => _vm.SetSpdifRxPin(op.ByteArg, op.Index),
            PinIOOpKind.SpdifEnable => PinIOApply.StatusSuccess,
            PinIOOpKind.SpdifCount => SetSpdifCount(op.IntArg),
            PinIOOpKind.I2sEnable => PinIOApply.StatusSuccess,
            PinIOOpKind.I2sChannels => _vm.SetI2sInputChannels(op.IntArg),
            PinIOOpKind.I2sRxPin => _vm.SetI2sRxPin(op.ByteArg, op.Index),
            PinIOOpKind.I2sRate => _vm.SetI2sInputRate(op.UintArg) ? PinIOApply.StatusSuccess : (byte)0xFF,
            PinIOOpKind.InputSource => _vm.Device.SetInputSource((InputSource)op.IntArg) ? PinIOApply.StatusSuccess : (byte)0xFF,
            PinIOOpKind.AdatPin => _vm.SetAdatPin(op.ByteArg),
            PinIOOpKind.AdatEnable => _vm.SetAdatEnable(op.BoolArg),
            PinIOOpKind.AdatInPin => _vm.SetAdatInputPin(op.ByteArg),
            PinIOOpKind.AdatInClockMode => _vm.SetAdatInputClockMode(op.ByteArg),
            PinIOOpKind.AdatInEnable => _vm.SetAdatInputEnable(op.BoolArg),
            _ => PinIOApply.StatusSuccess,
        };

        private byte SetPdmEnable(bool on)
        {
            int pdmIdx = _vm.ActiveOutputs.Count - 1;
            if (pdmIdx < 0) return PinIOApply.StatusInvalidOutput;
            return _vm.Device.SetOutputEnable(pdmIdx, on) ? PinIOApply.StatusSuccess : PinIOApply.StatusPinInUse;
        }

        private byte SetClockMode(byte mode)
        {
            _vm.SetI2sClockMode(mode);
            return PinIOApply.StatusSuccess;
        }

        private byte SetSpdifCount(int count)
        {
            if (!_vm.MultiSpdifSupported) return PinIOApply.StatusSuccess;
            byte last = PinIOApply.StatusSuccess;
            for (int i = 1; i < _vm.SpdifInputCount; i++)
            {
                byte st = _vm.SetSpdifInputEnable(i, i < count);
                if (st != PinIOApply.StatusSuccess) last = st;
            }
            return last;
        }

        public bool WaitForApply(PinIOOp op)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                switch (op.Kind)
                {
                    case PinIOOpKind.SlotType:
                        if (_vm.Device.GetOutputType(op.Index) is { } ot && (byte)ot == op.ByteArg) return true;
                        break;
                    case PinIOOpKind.InputSource:
                        if (_vm.Device.GetInputSource() is { } src && (int)src == op.IntArg) return true;
                        break;
                    case PinIOOpKind.ClockMode:
                        if (_vm.Device.GetI2SClockMode() is { } cm && cm == (op.ByteArg == 1 ? 1 : 0)) return true;
                        break;
                    default:
                        return true;
                }
                Thread.Sleep(20);
            }
            return false;
        }

        public bool WaitForPdmStop()
        {
            int pdmIdx = _vm.NumOutputSlots;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                var st = _vm.Device.PinMapTransport.ControlIn(
                    VC.OUTPUT.PIN_AVAIL, (ushort)pdmIdx, PinAvailability.MaxReplySize, out var data);
                if (st == LinkStatus.Ok)
                {
                    var a = PinAvailability.Decode(data);
                    if (a == null) return false;
                    if (a.Status != PinAvailability.VcErrStateStatus && a.Status != PinAvailability.VcErrBusyStatus)
                        return true;
                }
                else if (st == LinkStatus.VcUnknown)
                {
                    Thread.Sleep(300);
                    return true;
                }
                else
                {
                    return false;
                }
                Thread.Sleep(50);
            }
            return false;
        }

        private ulong? FreeMask(VendorCommand cmd, int value)
        {
            if (_vm.Device.PinMapTransport.ControlIn(cmd, (ushort)value, PinAvailability.MaxReplySize, out var data) != LinkStatus.Ok)
                return null;
            var a = PinAvailability.Decode(data);
            return a != null && a.Masks.Count > 0 && a.Masks[0].Count > 0 ? a.Masks[0][0].Free : null;
        }

        public ulong? FreeMaskForOutput(int outputIndex) => FreeMask(VC.OUTPUT.PIN_AVAIL, outputIndex);
        public ulong? FreeMaskForSpdif(int spdifInput) => FreeMask(VC.INPUT.SPDIF_RX_PIN_AVAIL, spdifInput);
        public ulong? FreeMaskForI2sPair(int i2sPair) => FreeMask(VC.INPUT.I2S_RX_PIN_AVAIL, i2sPair);

        public IReadOnlySet<byte>? ClaimedPins()
        {
            if (_vm.Device.PinMapTransport.ControlIn(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var data) != LinkStatus.Ok)
                return null;
            var reply = PinClaimsReply.Decode(data);
            return reply == null ? null : new HashSet<byte>(reply.Claims.Select(c => c.Gpio));
        }

        public string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins) =>
            _vm.DescribePinConflict(pins: pins.ToArray());
    }
}
