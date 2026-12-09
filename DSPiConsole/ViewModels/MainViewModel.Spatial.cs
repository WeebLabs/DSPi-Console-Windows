using System;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Stereo Spatializer (firmware 1.1.7, wire V36; Mac 718ea45). One global
/// configuration, saved with the preset, run on the output pairs in its mask.
/// Each edit is a single-field SET; templates and preset applies write the
/// whole section. Values are clamped here as the firmware clamps them, so the
/// local copy matches a read-back.
/// </summary>
public partial class MainViewModel
{
    private SpatialConfig _spatial = SpatialConfig.Defaults;

    public bool SpatialSupported => Has(VC.FX.SPATIAL_CONFIG);

    /// <summary>The live configuration. Raised as <c>Spatial</c>.</summary>
    public SpatialConfig Spatial => _spatial;

    /// <summary>The pair mask's meaningful bits: one per output slot.</summary>
    public byte SpatialAllPairsMask => (byte)((1 << NumOutputSlots) - 1);

    public void FetchSpatial()
    {
        if (!SpatialSupported) return;
        if (_device.GetSpatialConfig() is { } c) _dispatcher.TryEnqueue(() => SetSpatialLocal(c));
    }

    private void SeedSpatialFromBulk(BulkParams bp)
    {
        // Runs inside the bulk block on the UI thread: set it now, so the saved
        // baseline captured right after the fetch includes it.
        if (SpatialConfig.FromBytes(bp.Spatial) is { } c) SetSpatialLocal(c);
    }

    private void SetSpatialLocal(SpatialConfig c)
    {
        if (c == _spatial) return;
        _spatial = c;
        OnPropertyChanged(nameof(Spatial));
        CheckDirty();
    }

    public void SetSpatialEnabled(bool on)
    {
        SetSpatialLocal(_spatial with { Enabled = on });
        SpatialSend(() => _device.SetSpatialByte(VC.FX.SPATIAL_ENABLE, (byte)(on ? 1 : 0)));
    }

    public void SetSpatialMode(int mode)
    {
        SetSpatialLocal(_spatial with { Mode = mode });
        SpatialSend(() => _device.SetSpatialByte(VC.FX.SPATIAL_MODE, (byte)mode));
    }

    /// <summary>The firmware masks the pair mask to its own pair count.</summary>
    public void SetSpatialPairMask(byte mask)
    {
        byte m = (byte)(mask & SpatialAllPairsMask);
        SetSpatialLocal(_spatial with { PairMask = m });
        SpatialSend(() => _device.SetSpatialByte(VC.FX.SPATIAL_PAIRS, m));
    }

    public void SetSpatialPair(int pair, bool on)
    {
        if (pair is < 0 or > 7) return;
        byte bit = (byte)(1 << pair);
        SetSpatialPairMask((byte)(on ? _spatial.PairMask | bit : _spatial.PairMask & ~bit));
    }

    public void SetSpatialWidth(float v) => SpatialFloat(VC.FX.SPATIAL_WIDTH, Math.Clamp(v, SpatialLimits.WidthMin, SpatialLimits.WidthMax), (c, x) => c with { WidthPct = x });
    public void SetSpatialBassWidth(float v) => SpatialFloat(VC.FX.SPATIAL_BASS_WIDTH, Math.Clamp(v, SpatialLimits.WidthMin, SpatialLimits.WidthMax), (c, x) => c with { BassWidthPct = x });
    public void SetSpatialShelf(float v) => SpatialFloat(VC.FX.SPATIAL_SHELF, Math.Clamp(v, SpatialLimits.ShelfMin, SpatialLimits.ShelfMax), (c, x) => c with { ShelfHz = x });
    public void SetSpatialSpan(float v) => SpatialFloat(VC.FX.SPATIAL_SPAN, Math.Clamp(v, SpatialLimits.SpanMin, SpatialLimits.SpanMax), (c, x) => c with { SpanDeg = x });
    public void SetSpatialAtten(float v) => SpatialFloat(VC.FX.SPATIAL_ATTEN, Math.Clamp(v, SpatialLimits.AttenMin, SpatialLimits.AttenMax), (c, x) => c with { AttenDb = x });
    public void SetSpatialMid(float v) => SpatialFloat(VC.FX.SPATIAL_MID, Math.Clamp(v, SpatialLimits.MidMin, SpatialLimits.MidMax), (c, x) => c with { MidPct = x });
    public void SetSpatialTrim(float v) => SpatialFloat(VC.FX.SPATIAL_TRIM, Math.Clamp(v, SpatialLimits.TrimMin, SpatialLimits.TrimMax), (c, x) => c with { TrimDb = x });

    /// <summary>Write the whole section in one transfer (starting points,
    /// preset apply).</summary>
    public void ApplySpatialConfig(SpatialConfig c)
    {
        var q = c with { PairMask = (byte)(c.PairMask & SpatialAllPairsMask) };
        SetSpatialLocal(q);
        SpatialSend(() => _device.SetSpatialConfig(q));
    }

    private void SpatialFloat(VendorCommand command, float value, Func<SpatialConfig, float, SpatialConfig> with)
    {
        SetSpatialLocal(with(_spatial, value));
        SpatialSend(() => _device.SetSpatialFloat(command, value));
    }

    // Slider drags send many writes; keep them in order on one background chain.
    private Task _spatialChain = Task.CompletedTask;
    private readonly object _spatialChainLock = new();

    private void SpatialSend(Func<bool> write)
    {
        if (!IsDeviceConnected) return;
        lock (_spatialChainLock) _spatialChain = _spatialChain.ContinueWith(_ => write(), TaskScheduler.Default);
    }
}
