using System;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// AC-3 / DTS decoding on the S/PDIF input (firmware 1.1.7, wire V37; Mac
/// 9726bf2). The settings follow output_config_mode like the output limiter:
/// an edit in independent mode marks the output configuration dirty and is kept
/// with "Save Output Config". A decoding stream makes S/PDIF a 6-channel input.
/// </summary>
public partial class MainViewModel
{
    private DecodeConfig _decodeConfig = DecodeConfig.Defaults;
    private SpdifBitstreamStatus _bitstreamStatus = SpdifBitstreamStatus.Idle;
    private int _decodePollTick;

    /// <summary>INPUT.DECODE_CONFIG answers on both platforms (wire V37).</summary>
    public bool DecodeConfigSupported => Has(VC.INPUT.DECODE_CONFIG);

    /// <summary>The device decodes AC-3 and DTS (RP2350), rather than only muting them.</summary>
    public bool BitstreamDecodeCapable => DecodeConfigSupported && Platform == "RP2350";

    public DecodeConfig DecodeConfig => _decodeConfig;

    /// <summary>Live receiver view, from event 0x0E and status reads.</summary>
    public SpdifBitstreamStatus BitstreamStatus => _bitstreamStatus;

    public static bool IsSpdifSource(InputSource source) =>
        source is InputSource.Spdif or InputSource.Spdif2 or InputSource.Spdif3 or InputSource.Spdif4;

    /// <summary>A S/PDIF input is the source and inputs 1-6 carry a decoded stream.</summary>
    public bool SpdifDecodeActive => IsSpdifSource(ActiveInputSource) && _bitstreamStatus.IsDecoding;

    public void FetchDecodeConfig()
    {
        if (!DecodeConfigSupported) return;
        if (_device.GetDecodeConfig() is { } c && c != _decodeConfig)
        {
            _decodeConfig = c;
            _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(DecodeConfig)));
        }
        FetchBitstreamStatus();
    }

    public void FetchBitstreamStatus()
    {
        if (!Has(VC.INPUT.SPDIF_RX_BITSTREAM_STATUS)) return;
        if (_device.GetBitstreamStatus() is { } s) _dispatcher.TryEnqueue(() => PublishBitstreamStatus(s));
    }

    /// <summary>Write all three settings. The view model updates first; a
    /// refused SET re-reads the device through the refusal resync.</summary>
    public Task<bool> SetDecodeConfigAsync(DecodeConfig config)
    {
        if (!DecodeConfigSupported || config == _decodeConfig) return Task.FromResult(true);
        _decodeConfig = config;
        OnPropertyChanged(nameof(DecodeConfig));
        CheckDirty();
        return DecodeSend(config);
    }

    private readonly object _decodeChainLock = new();
    private Task _decodeChain = Task.CompletedTask;

    /// <summary>Writes go out one at a time in the order made, so quick edits
    /// can't land out of order. A failed write re-reads the device, so the
    /// view model never keeps a value the board refused.</summary>
    private Task<bool> DecodeSend(DecodeConfig config)
    {
        lock (_decodeChainLock)
        {
            var t = _decodeChain.ContinueWith(_ =>
            {
                bool ok = _device.SetDecodeConfig(config);
                if (!ok) FetchDecodeConfig();
                return ok;
            }, TaskScheduler.Default);
            _decodeChain = t;
            return t;
        }
    }

    /// <summary>Revert to a saved config (Settings Revert in independent mode).</summary>
    internal void RevertDecodeTo(DecodeConfig saved)
    {
        if (!DecodeConfigSupported || saved == _decodeConfig) return;
        _decodeConfig = saved;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(DecodeConfig)));
        _ = DecodeSend(saved);   // off the UI thread (Discard runs on it)
    }

    /// <summary>Publish a new status. Decoding starting or stopping turns two
    /// S/PDIF inputs into six or back. UI thread.</summary>
    private void PublishBitstreamStatus(SpdifBitstreamStatus status)
    {
        if (status == _bitstreamStatus) return;
        bool wasDecoding = _bitstreamStatus.IsDecoding;
        _bitstreamStatus = status;
        OnPropertyChanged(nameof(BitstreamStatus));
        if (wasDecoding != status.IsDecoding)
        {
            OnPropertyChanged(nameof(SpdifDecodeActive));
            if (IsSpdifSource(ActiveInputSource)) RaiseActiveInputsChanged();
        }
    }

    private void SeedDecodeFromBulk(BulkParams bp)
    {
        var c = DecodeConfig.FromBulk(bp.DecodeEnabledP1, bp.DecodeDrcModeP1, bp.DecodeDialnormModeP1);
        if (c == _decodeConfig) return;
        _decodeConfig = c;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(DecodeConfig)));
    }

    /// <summary>A decode setting the device announced (PARAM_CHANGED at the
    /// decode section +0..+2, stored plus one). False for any other offset.</summary>
    private bool ApplyNotifiedDecodeParam(int offset, byte raw)
    {
        int field = offset - BulkParamsParser.OffsetDecode;
        if (field is < 0 or > 2) return false;
        if (_decodeConfig.WithNotified(field, raw) is { } c && c != _decodeConfig)
        {
            _decodeConfig = c;
            _dispatcher.TryEnqueue(() => { OnPropertyChanged(nameof(DecodeConfig)); CheckDirty(); });
        }
        return true;
    }

    /// <summary>Event 0x0E. The four state bytes apply at once so the badge
    /// and the 2/6 input layout follow; a status read fills in the rest. A raw
    /// DTS CD that starts from PCM reads "other, muted" for about one frame
    /// before it is confirmed, so that state alone is not shown.</summary>
    private void OnSpdifFormatNotified(SpdifFormatNotification n)
    {
        _dispatcher.TryEnqueue(() =>
        {
            bool probing = n.Format == BitstreamDecode.FormatOther && n.Muted && !_bitstreamStatus.IsBitstream;
            if (!probing) PublishBitstreamStatus(_bitstreamStatus.Apply(n.Format, n.DataType, n.Muted, n.Flags));
            Task.Run(async () =>
            {
                if (probing) await Task.Delay(50);
                FetchBitstreamStatus();
            });
        });
    }

    /// <summary>From the meter poll. A lost event would leave the 2/6 input
    /// layout stuck, so re-read when the device's live input count disagrees;
    /// while decoding also re-read now and then, since the firmware pushes
    /// nothing when a stream's layout or dialnorm changes.</summary>
    private void CheckDecodeAgainstMeters(SystemStatus status)
    {
        if (!DecodeConfigSupported || !IsSpdifSource(ActiveInputSource) || status.ActiveInputChannels == 0) return;
        int tick = Interlocked.Increment(ref _decodePollTick) & 0x3F;
        bool mismatch = (status.ActiveInputChannels >= BitstreamDecode.DecodedInputChannels) != _bitstreamStatus.IsDecoding;
        if ((mismatch && (tick & 0x0F) == 0) || (_bitstreamStatus.IsDecoding && tick == 0))
            Task.Run(FetchBitstreamStatus);
    }
}
