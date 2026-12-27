using System;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Applies device-pushed PARAM_CHANGED notifications for parameters that aren't
/// covered by a dedicated typed handler, plus the discrete hardware-state events.
/// This keeps the UI live when a parameter is changed by something other than this
/// app — a control surface (source=GPIO), the OS, another host, or a UART/I2C
/// controller. HostSet echoes (our own writes) are ignored.
///
/// <para>Scalar fields are applied in place (backing field + PropertyChanged, no
/// device write). Feature blocks reuse the existing Fetch* readers (which already
/// update the VM without echoing), run off the notify thread via Task.Run.</para>
/// </summary>
public partial class MainViewModel
{
    /// <summary>Wire the generic PARAM_CHANGED + discrete-event notifications.
    /// Called once from the constructor.</summary>
    private void WireParamNotifications()
    {
        _device.ParamChangedNotified += (_, n) =>
        {
            // Our own writes echo back attributed to our session: ignore them to avoid loops.
            if (_device.IsOwnWrite(n.Origin)) return;
            OnGenericParamChanged(n);
        };

        _device.InputFormatNotified += (_, _channels) =>
        {
            // The device negotiated a new USB input channel count — re-read the
            // authoritative value from Windows immediately (instead of waiting for
            // the periodic poll).
            Task.Run(RefreshUsbInputChannelCount);
        };

        _device.AutomaticChangeNotified += (_, offset) => _dispatcher.TryEnqueue(() => NoteAutomaticChange(offset));

        HookCsAuxNotifications();
        HookCsAutomationNotifications();

        _device.StatusEventNotified += (_, eventId) =>
        {
            switch (eventId)
            {
                case 0x08: Task.Run(() => { var s = _device.GetAdatStatus(); if (s != null) _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(AdatEnabled))); FetchAdatConfig(); }); break;
                case 0x09: Task.Run(RefreshI2sSlaveStatus); break;
                case 0x0B: Task.Run(RefreshAdatInputStatus); break;
                // Siggen start/stop/completion/reconfigure. The Test Signals window
                // also polls while it believes the generator is running, but the push
                // is what catches a stop nothing is watching for (Identify finishing,
                // preset load, duration exhausted with the window closed).
                case 0x07: RefreshSiggenStatus(); break;
            }
        };
    }

    private void OnGenericParamChanged(ParamChangedNotification n)
    {
        int off = n.Offset;
        bool In(int start, int size) => off >= start && off < start + size;

        // ── Feature blocks: reuse the tested Fetch* readers (off the notify thread).
        if (In(BulkParamsParser.OffsetLoudness, 12)) Task.Run(FetchLoudness);
        else if (In(BulkParamsParser.OffsetTone, BulkParamsParser.ToneSize)) Task.Run(FetchTone);
        else if (In(BulkParamsParser.OffsetCrossfeed, 16)) Task.Run(FetchCrossfeed);
        else if (In(BulkParamsParser.OffsetPsybass, 24)) Task.Run(FetchPsybass);
        else if (In(BulkParamsParser.OffsetSubharm, BulkParamsParser.SubharmSize)) Task.Run(FetchSubharm);
        else if (In(BulkParamsParser.OffsetTube, BulkParamsParser.TubeSize)) Task.Run(FetchTube);
        else if (In(BulkParamsParser.OffsetSpatial, BulkParamsParser.SpatialSize)) Task.Run(FetchSpatial);
        else if (In(BulkParamsParser.OffsetUpmix, BulkParamsParser.UpmixConfigSize + BulkParamsParser.Upmix2Size)) Task.Run(FetchUpmix);
        else if (In(BulkParamsParser.OffsetLgSoundSync, 16)) Task.Run(FetchLgSoundSync);
        else if (In(BulkParamsParser.OffsetDacHwMute, 16)) Task.Run(FetchDacHwMute);
        else if (In(BulkParamsParser.OffsetLimiter, BulkParamsParser.LimiterSize)) Task.Run(FetchLimiter);
        else if (In(BulkParamsParser.OffsetDecode, 3))
        {
            if (n.Payload is [var raw, ..]) ApplyNotifiedDecodeParam(off - BulkParamsParser.OffsetDecode, raw);
        }
        else if (off == BulkParamsParser.OffsetPreset + 3)
        {
            if (n.Payload is [var recall, ..])
                _dispatcher.TryEnqueue(() => ActivePresetRecall = (PresetRecall)recall & PresetRecall.All);
        }
        else if (In(BulkParamsParser.OffsetWiring, BulkParamsParser.WiringSize))
            OnWiringChanged(off - BulkParamsParser.OffsetWiring, n.Payload);
        else if (In(BulkParamsParser.OffsetLinks, BulkParamsParser.LinksSize))
            _dispatcher.TryEnqueue(() => ApplyNotifiedLink(off - BulkParamsParser.OffsetLinks, n.Payload));
        // A linked channel moving along with another one.
        else if (n.Source == ParamSource.Internal && IsLinkableValue(off))
            _dispatcher.TryEnqueue(() => HoldLinkedChange(off, () => ApplyScalarParam(n)));
        // Scalars and the matrix apply in place on the UI thread, without a device write.
        else _dispatcher.TryEnqueue(() => ApplyScalarParam(n));
    }

    /// <summary>One field of the wiring record, or all of it. The input source
    /// is a section of its own, with a typed notification.</summary>
    private void OnWiringChanged(int field, byte[] payload)
    {
        if (payload.Length >= BulkParamsParser.WiringSize)
        {
            Task.Run(() => FetchAll());
            return;
        }
        switch (field)
        {
            // The device reverts a PWM type it can no longer run. The payload is
            // the type the slot will run: a GET straight after returns the live
            // type until the main loop applies it (after the DAC mute hold).
            case >= BulkParamsParser.Wiring.OutputTypes and < BulkParamsParser.Wiring.BckPin:
                ApplyNotifiedSlotTypes(field - BulkParamsParser.Wiring.OutputTypes, payload);
                RefetchOutputSlots(readTypes: false);
                break;
            // A left-pin SET may move the right pin to its partner, so any of
            // them re-reads every slot.
            case < BulkParamsParser.Wiring.OutputTypes:
            case >= BulkParamsParser.Wiring.OutputPinsR and < BulkParamsParser.Wiring.OutputBlock:
                RefetchOutputSlots();
                break;
            case BulkParamsParser.Wiring.OutputBlock:
                if (payload is [var block, ..]) ApplyNotifiedOutputBlock(block);
                break;
            case >= BulkParamsParser.Wiring.BckPin and < BulkParamsParser.Wiring.SpdifRxPin:
            case >= BulkParamsParser.Wiring.I2sClockMode and <= BulkParamsParser.Wiring.BckPinSlave:
                Task.Run(() =>
                {
                    FetchI2SBckPin(); FetchMckEnable(); FetchMckPin(); FetchMckMultiplier();
                    FetchI2sClockConfig();
                });
                break;
            case BulkParamsParser.Wiring.I2sInputRateP1:
                Task.Run(FetchI2sInputRate);
                break;
            case BulkParamsParser.Wiring.I2sRxPin:
            case >= BulkParamsParser.Wiring.I2sInputChannels and < BulkParamsParser.Wiring.AdatEnabled:
                Task.Run(FetchI2sInputConfig);
                break;
            case BulkParamsParser.Wiring.AdatEnabled or BulkParamsParser.Wiring.AdatPin:
                Task.Run(FetchAdatConfig);
                break;
            case BulkParamsParser.Wiring.InputBlocks:
                Task.Run(() => { FetchSpdifInputConfig(); FetchI2sInputConfig(); });
                break;
            case BulkParamsParser.Wiring.SpdifRxPin or BulkParamsParser.Wiring.SpdifRxPin4:
            case >= BulkParamsParser.Wiring.SpdifRxPinExt and < BulkParamsParser.Wiring.I2sClockMode:
                Task.Run(FetchSpdifInputConfig);
                break;
            case >= BulkParamsParser.Wiring.AdatInputPin and <= BulkParamsParser.Wiring.AdatInputClockMode:
                Task.Run(FetchAdatInputConfig);
                break;
        }
        RefreshPinMap(force: true);
    }

    private void ApplyScalarParam(ParamChangedNotification n)
    {
        int off = n.Offset;
        var p = n.Payload;

        // Master volume.
        if (off == BulkParamsParser.OffsetMasterVol && p.Length >= 4)
        {
            _masterVolumeDb = BitConverter.ToSingle(p, 0);
            OnPropertyChanged(nameof(MasterVolumeDb));
        }
        else if (off == BulkParamsParser.OffsetBypass && p.Length >= 1)
        {
            _bypass = p[0] != 0;
            OnPropertyChanged(nameof(Bypass));
            BypassChanged?.Invoke(this, EventArgs.Empty);
        }
        // Per-input preamp (first two inputs shown as L/R).
        else if (off >= BulkParamsParser.OffsetPreamp && off < BulkParamsParser.OffsetEq && p.Length >= 4)
        {
            int ch = (off - BulkParamsParser.OffsetPreamp) / 4;
            float v = BitConverter.ToSingle(p, 0);
            if (ch == 0) { _inputPreampLDb = v; OnPropertyChanged(nameof(InputPreampLDb)); }
            else if (ch == 1) { _inputPreampRDb = v; OnPropertyChanged(nameof(InputPreampRDb)); }
            else if (ch < 8) { _inputPreampExtDb[ch - 2] = v; InputPreampExtChanged?.Invoke(ch); }
        }
        // Volume leveller (per-field).
        else if (off >= BulkParamsParser.OffsetLeveller && off < BulkParamsParser.OffsetPsybass)
        {
            ApplyLevellerField(off - BulkParamsParser.OffsetLeveller, p);
        }
        // Output channels: enabled / mute / gain / delay per output slot.
        else if (off >= BulkParamsParser.OffsetOutputs && off < BulkParamsParser.OffsetDelays)
        {
            ApplyOutputField(off - BulkParamsParser.OffsetOutputs, p);
        }
        // Matrix crosspoints: enabled / invert / gain per (input, output),
        // across the full 8-input wire matrix.
        else if (off >= BulkParamsParser.OffsetCrosspoints && off < BulkParamsParser.OffsetOutputs && p.Length >= 8)
        {
            const int outs = BulkParamsParser.WireMaxOutputChannels;
            int flat = (off - BulkParamsParser.OffsetCrosspoints) / 8;
            int inp = flat / outs;
            int outp = flat % outs;
            if (inp < MatrixMaxInputs && outp < outs)
            {
                _matrixRouting[inp, outp] = p[0] != 0;
                _matrixInvert[inp, outp] = p[1] != 0;
                _matrixGain[inp, outp] = BitConverter.ToSingle(p, 4);
                MatrixRouteChanged?.Invoke(inp, outp);
            }
        }
        // Per-channel delays. On an output this is the output delay itself (the
        // firmware's output-delay SET writes both and reports both); on an
        // input it is that input's own delay.
        else if (off >= BulkParamsParser.OffsetDelays && off < BulkParamsParser.OffsetPreamp && p.Length >= 4)
        {
            int wireCh = (off - BulkParamsParser.OffsetDelays) / 4;
            int appId = ChannelMap.WireToApp(wireCh, NumInputChannels);
            float ms = BitConverter.ToSingle(p, 0);
            if (appId < 0) return;
            if (IsInputChannelId(appId)) ApplyNotifiedInputChannelDelay(appId, ms);
            else
            {
                _channelDelays[appId] = ms;
                if (appId >= 2 && appId <= ChannelMap.LastOutputId) MatrixOutputDelayChanged?.Invoke(appId - 2);
            }
        }
    }

    private void ApplyLevellerField(int sub, byte[] p)
    {
        switch (sub)
        {
            case 0 when p.Length >= 1: _levellerEnabled = p[0] != 0; OnPropertyChanged(nameof(LevellerEnabled)); break;
            case 1 when p.Length >= 1: _levellerSpeed = p[0]; OnPropertyChanged(nameof(LevellerSpeed)); break;
            case 2 when p.Length >= 1: _levellerLookahead = p[0] != 0; OnPropertyChanged(nameof(LevellerLookahead)); break;
            case 4 when p.Length >= 4: _levellerAmount = BitConverter.ToSingle(p, 0); OnPropertyChanged(nameof(LevellerAmount)); break;
            case 8 when p.Length >= 4: _levellerMaxGainDb = BitConverter.ToSingle(p, 0); OnPropertyChanged(nameof(LevellerMaxGainDb)); break;
            case 12 when p.Length >= 4: _levellerGateDb = BitConverter.ToSingle(p, 0); OnPropertyChanged(nameof(LevellerGateDb)); break;
            case 16 when p.Length >= 1: _levellerDetectorMask = p[0]; OnPropertyChanged(nameof(LevellerDetectorMask)); break;
            case 17 when p.Length >= 1: _levellerApplyMask = p[0]; OnPropertyChanged(nameof(LevellerApplyMask)); break;
        }
    }

    private void ApplyOutputField(int rel, byte[] p)
    {
        int outIdx = rel / 12;
        int sub = rel % 12;
        int appId = 2 + outIdx;   // outputs occupy app ids 2..10
        switch (sub)
        {
            case 0 when p.Length >= 1:   // enabled
                bool en = p[0] != 0;
                _outputEnabled[outIdx] = en;
                OutputEnabledChanged?.Invoke(outIdx, en);
                break;
            case 1 when p.Length >= 1:   // mute
                bool muted = p[0] != 0;
                _channelMutes[appId] = muted;
                // Output mute is cached twice: by channel id (main window) and by
                // output index (matrix window). A push has to land in both, or the
                // matrix window keeps showing the pre-push state.
                if (outIdx < _outputMuted.Length) _outputMuted[outIdx] = muted;
                OnPropertyChanged(nameof(ChannelMutes));
                MatrixOutputMuteChanged?.Invoke(outIdx);
                break;
            case 4 when p.Length >= 4:   // gain
                _channelGains[appId] = BitConverter.ToSingle(p, 0);
                MatrixOutputGainChanged?.Invoke(outIdx);
                break;
            case 8 when p.Length >= 4:   // delay
                _channelDelays[appId] = BitConverter.ToSingle(p, 0);
                MatrixOutputDelayChanged?.Invoke(outIdx);
                break;
        }
    }
}
