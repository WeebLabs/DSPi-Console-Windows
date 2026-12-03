using System;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Stereo Spatializer (wire V36, FX 0x08B0-0x08BA, both platforms) state and
/// device orchestration. Controls Width and Crosstalk Cancellation modes on
/// selected output pairs.
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty]
    private bool _spatialSupported;

    [ObservableProperty]
    private bool _spatialEnabled;

    [ObservableProperty]
    private int _spatialMode = Core.Models.SpatialMode.Width;

    [ObservableProperty]
    private byte _spatialPairMask = SpatialLimits.DefaultPairs;

    [ObservableProperty]
    private float _spatialWidthPct = SpatialLimits.DefaultWidthPct;

    [ObservableProperty]
    private float _spatialBassWidthPct = SpatialLimits.DefaultBassWidthPct;

    [ObservableProperty]
    private float _spatialShelfHz = SpatialLimits.DefaultShelfHz;

    [ObservableProperty]
    private float _spatialSpanDeg = SpatialLimits.DefaultSpanDeg;

    [ObservableProperty]
    private float _spatialAttenDb = SpatialLimits.DefaultAttenDb;

    [ObservableProperty]
    private float _spatialMidPct = SpatialLimits.DefaultMidPct;

    [ObservableProperty]
    private float _spatialTrimDb = SpatialLimits.DefaultTrimDb;

    private bool _spatialSuppress;

    private int SpatialMaxPairMask => (1 << Math.Max((NumOutputChannels + 1) / 2, 1)) - 1;

    private void PushSpatial(Action send)
    {
        if (_spatialSuppress) return;
        DeviceWrite(send);
        CheckDirty();
    }

    private void SendSpatialLive(float value, float min, float max, Func<float, bool> send) =>
        DeviceWrite(() => send(Math.Clamp(value, min, max)));

    private void PushSpatialClamped(float value, float min, float max, Func<float, bool> send) =>
        PushSpatial(() => send(Math.Clamp(value, min, max)));

    public void SendSpatialWidthLive(float pct) => SendSpatialLive(pct, SpatialLimits.WidthMinPct, SpatialLimits.WidthMaxPct, _device.SetSpatialWidth);
    public void SendSpatialBassWidthLive(float pct) => SendSpatialLive(pct, SpatialLimits.BassWidthMinPct, SpatialLimits.BassWidthMaxPct, _device.SetSpatialBassWidth);
    public void SendSpatialShelfLive(float hz) => SendSpatialLive(hz, SpatialLimits.ShelfMinHz, SpatialLimits.ShelfMaxHz, _device.SetSpatialShelf);
    public void SendSpatialSpanLive(float deg) => SendSpatialLive(deg, SpatialLimits.SpanMinDeg, SpatialLimits.SpanMaxDeg, _device.SetSpatialSpan);
    public void SendSpatialAttenLive(float db) => SendSpatialLive(db, SpatialLimits.AttenMinDb, SpatialLimits.AttenMaxDb, _device.SetSpatialAtten);
    public void SendSpatialMidLive(float pct) => SendSpatialLive(pct, SpatialLimits.MidMinPct, SpatialLimits.MidMaxPct, _device.SetSpatialMid);
    public void SendSpatialTrimLive(float db) => SendSpatialLive(db, SpatialLimits.TrimMinDb, SpatialLimits.TrimMaxDb, _device.SetSpatialTrim);

    partial void OnSpatialEnabledChanged(bool value) => PushSpatial(() => _device.SetSpatialEnabled(value));
    partial void OnSpatialModeChanged(int value) => PushSpatial(() => _device.SetSpatialMode((byte)Math.Clamp(value, 0, 1)));
    partial void OnSpatialPairMaskChanged(byte value)
    {
        byte m = (byte)(value & SpatialMaxPairMask);
        if (m != value) { SpatialPairMask = m; return; }
        PushSpatial(() => _device.SetSpatialPairs(m));
    }

    partial void OnSpatialWidthPctChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.WidthMinPct, SpatialLimits.WidthMaxPct, _device.SetSpatialWidth);

    partial void OnSpatialBassWidthPctChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.BassWidthMinPct, SpatialLimits.BassWidthMaxPct, _device.SetSpatialBassWidth);

    partial void OnSpatialShelfHzChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.ShelfMinHz, SpatialLimits.ShelfMaxHz, _device.SetSpatialShelf);

    partial void OnSpatialSpanDegChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.SpanMinDeg, SpatialLimits.SpanMaxDeg, _device.SetSpatialSpan);

    partial void OnSpatialAttenDbChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.AttenMinDb, SpatialLimits.AttenMaxDb, _device.SetSpatialAtten);

    partial void OnSpatialMidPctChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.MidMinPct, SpatialLimits.MidMaxPct, _device.SetSpatialMid);

    partial void OnSpatialTrimDbChanged(float value) =>
        PushSpatialClamped(value, SpatialLimits.TrimMinDb, SpatialLimits.TrimMaxDb, _device.SetSpatialTrim);

    public void SetSpatialPair(int pair, bool enabled)
    {
        if (pair < 0 || pair >= 8) return;
        byte m = SpatialPairMask;
        if (enabled) m |= (byte)(1 << pair);
        else m &= (byte)~(1 << pair);
        SpatialPairMask = (byte)(m & SpatialMaxPairMask);
    }

    /// <summary>Writes the whole 32-byte section in one transfer (starting points &amp; presets).</summary>
    public void ApplySpatialConfig(SpatialConfig cfg)
    {
        var q = cfg.Clone();
        q.PairMask = (byte)(q.PairMask & SpatialMaxPairMask);
        ApplySpatialFromDevice(q, suppressWrite: true);
        DeviceWrite(() => _device.SetSpatialConfig(q));
        CheckDirty();
    }

    private void ApplySpatialFromDevice(SpatialConfig cfg, bool suppressWrite = true)
    {
        _spatialSuppress = suppressWrite;
        try
        {
            SpatialEnabled = cfg.Enabled;
            SpatialMode = cfg.Mode;
            SpatialPairMask = (byte)(cfg.PairMask & SpatialMaxPairMask);
            SpatialWidthPct = cfg.WidthPct;
            SpatialBassWidthPct = cfg.BassWidthPct;
            SpatialShelfHz = cfg.ShelfHz;
            SpatialSpanDeg = cfg.SpanDeg;
            SpatialAttenDb = cfg.AttenDb;
            SpatialMidPct = cfg.MidPct;
            SpatialTrimDb = cfg.TrimDb;
        }
        finally { _spatialSuppress = false; }
    }

    internal void SeedSpatialFromBulk(BulkParams bp)
    {
        SpatialSupported = bp.HasSpatial && bp.FormatVersion >= 36;
        if (!SpatialSupported || bp.Spatial == null) return;
        ApplySpatialFromDevice(bp.Spatial);
    }

    public void FetchSpatial()
    {
        var cfg = _device.GetSpatialConfig();
        if (cfg == null) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (SpatialSupported) ApplySpatialFromDevice(cfg);
        });
    }

    internal SpatialConfig CaptureSpatialConfig() => new()
    {
        Enabled = SpatialEnabled,
        Mode = (byte)Math.Clamp(SpatialMode, 0, 1),
        PairMask = SpatialPairMask,
        WidthPct = SpatialWidthPct,
        BassWidthPct = SpatialBassWidthPct,
        ShelfHz = SpatialShelfHz,
        SpanDeg = SpatialSpanDeg,
        AttenDb = SpatialAttenDb,
        MidPct = SpatialMidPct,
        TrimDb = SpatialTrimDb,
    };
}
