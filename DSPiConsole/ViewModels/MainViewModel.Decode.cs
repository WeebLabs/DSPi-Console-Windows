using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// AC-3 / DTS bitstream decoding on the S/PDIF input (firmware 1.1.7, wire V37).
/// <see cref="DecodeConfigSupported"/> is set by a successful INPUT.DECODE_CONFIG
/// read (or V37 bulk packet), which answers on both platforms; only RP2350
/// actually decodes (<see cref="BitstreamDecodeCapable"/>).
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty]
    private bool _decodeConfigSupported;

    [ObservableProperty]
    private DecodeConfig _decodeConfig = DecodeConfig.Defaults;

    [ObservableProperty]
    private SpdifBitstreamStatus _bitstreamStatus = new();

    /// <summary>The device decodes AC-3 and DTS (RP2350), rather than only muting them.</summary>
    public bool BitstreamDecodeCapable => DecodeConfigSupported && Platform == "RP2350";

    /// <summary>An S/PDIF input is selected and inputs 0-5 carry a decoded stream.</summary>
    public bool SpdifDecodeActive => IsSpdifSource(ActiveInputSource) && BitstreamStatus.IsDecoding;

    public static bool IsSpdifSource(InputSource source) =>
        source is InputSource.Spdif or InputSource.Spdif2 or InputSource.Spdif3 or InputSource.Spdif4;

    partial void OnDecodeConfigSupportedChanged(bool value) =>
        OnPropertyChanged(nameof(BitstreamDecodeCapable));

    partial void OnBitstreamStatusChanged(SpdifBitstreamStatus value) =>
        OnPropertyChanged(nameof(SpdifDecodeActive));

    /// <summary>Read INPUT.DECODE_CONFIG. A failed read on firmware older than V37
    /// means no feature; on V37 it is transient and changes nothing. Also
    /// refreshes the bitstream status.</summary>
    public void FetchDecodeConfig()
    {
        var config = _device.GetDecodeConfig();
        if (config == null)
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_device.WireFormatVersion >= BitstreamDecodeWire.WireFormatVersionV37) return;
                DecodeConfigSupported = false;
                PublishBitstreamStatus(new SpdifBitstreamStatus());
            });
            return;
        }
        _dispatcher.TryEnqueue(() =>
        {
            DecodeConfigSupported = true;
            if (DecodeConfig != config) DecodeConfig = config;
        });
        FetchBitstreamStatus();
    }

    /// <summary>Write all three decode settings. The UI updates immediately; a
    /// refusal re-reads the device through DeviceRefusalNotice.</summary>
    public void SetDecodeConfig(DecodeConfig config)
    {
        if (!DecodeConfigSupported || config == DecodeConfig) return;
        DecodeConfig = config;
        DeviceWrite(() => _device.SetDecodeConfig(config));
        CheckDirty();
    }

    /// <summary>Read INPUT.SPDIF_RX_BITSTREAM_STATUS. Any thread.</summary>
    public void FetchBitstreamStatus()
    {
        var status = _device.GetSpdifBitstreamStatus();
        if (status == null) return;
        _dispatcher.TryEnqueue(() => PublishBitstreamStatus(status));
    }

    /// <summary>Publish a new status, re-deriving the input layout and default
    /// S/PDIF labels when decoding starts or stops (2 &lt;-&gt; 6 inputs). UI thread.</summary>
    public void PublishBitstreamStatus(SpdifBitstreamStatus status)
    {
        if (status == BitstreamStatus) return;
        bool wasDecoding = BitstreamStatus.IsDecoding;
        BitstreamStatus = status;
        if (wasDecoding != status.IsDecoding && IsSpdifSource(ActiveInputSource))
        {
            RaiseActiveInputsChanged();
            for (int i = 0; i < BitstreamDecodeWire.DecodedInputChannels && i < Channel.AllInputs.Count; i++)
                ChannelNameChanged?.Invoke((int)Channel.AllInputs[i].Id);
        }
    }

    /// <summary>Restore decode settings to the saved baseline (independent mode Revert).</summary>
    internal bool RevertDecodeTo(DecodeConfig saved)
    {
        if (!DecodeConfigSupported || DecodeConfig == saved) return false;
        SetDecodeConfig(saved);
        return true;
    }

    /// <summary>Apply a decode setting announced via PARAM_CHANGED at
    /// BULK_DECODE_OFFSET..+2 (stored plus one).</summary>
    internal bool ApplyNotifiedDecodeParam(int offset, byte[] payload)
    {
        if (!DecodeConfig.TryApplyNotifiedParam(offset, payload, out var updated))
            return false;
        _dispatcher.TryEnqueue(() =>
        {
            DecodeConfigSupported = true;
            if (DecodeConfig != updated)
            {
                DecodeConfig = updated;
                CheckDirty();
            }
        });
        return true;
    }
}
