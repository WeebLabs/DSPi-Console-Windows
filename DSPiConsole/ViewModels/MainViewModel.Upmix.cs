using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Stereo Upmixer v2 (firmware wire V35, RP2350 only; Mac 718ea45 / d6883b3).
/// Two profiles share one engine; each takes a source pair, serves a set of
/// active input counts and routes seven generated channels to outputs in place
/// of the source rows. The matrix keeps its rows: a routed output carries the
/// generated channels while the upmixer runs and falls back to its crosspoints
/// when it parks.
///
/// Every edit changes the local copy, then sends one per-field write on the
/// ordered device queue (wValue = profile). Templates and preset applies write
/// whole profiles. Bulk seeds and fetches replace the local copy.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Raised when either profile changes.</summary>
    public const string UpmixProfilesProperty = "UpmixProfiles";

    /// <summary>RP2350 firmware with the v2 upmixer (wire V35+). Gates the
    /// Upmixer window and the matrix claim badges.</summary>
    [ObservableProperty]
    private bool _upmixSupported;

    private UpmixProfile[] _upmixProfiles = { UpmixProfile.Defaults, UpmixProfile.Defaults };

    /// <summary>Both profiles; read-only snapshots, edit through the setters.</summary>
    public IReadOnlyList<UpmixProfile> UpmixProfiles => _upmixProfiles;

    /// <summary>Latest telemetry (null before the first poll).</summary>
    [ObservableProperty]
    private UpmixStatus? _upmixStatus;

    public bool UpmixAnyEnabled => _upmixProfiles.Any(p => p.Enabled);

    /// <summary>The profile that runs for the active input count, or null when
    /// the engine parks (spec 3.2).</summary>
    public int? UpmixRunningProfile =>
        UpmixSupported ? UpmixRules.RunningProfile(_upmixProfiles, ActiveInputChannelCount) : null;

    public bool UpmixCountsOverlap => UpmixRules.CountsOverlap(_upmixProfiles);

    /// <summary>Generated channels of the running profile routed to
    /// <paramref name="output"/> when matrix <paramref name="row"/> is one of
    /// that profile's sources: the output then carries those channels in place
    /// of the row while the upmixer runs (v2 spec 6.2).</summary>
    public IReadOnlyList<int> UpmixClaims(int row, int output)
    {
        if (UpmixRunningProfile is not { } p) return Array.Empty<int>();
        var prof = _upmixProfiles[p];
        if (row != prof.SrcA && row != prof.SrcB) return Array.Empty<int>();
        return Enumerable.Range(0, Upmix.NumGen).Where(g => (prof.Routes[g].OutMask & (1 << output)) != 0).ToArray();
    }

    /// <summary>The running profile and the claim marks follow the active
    /// input set; called from <see cref="RaiseActiveInputsChanged"/>.</summary>
    private void RaiseUpmixRowsChanged()
    {
        OnPropertyChanged(nameof(UpmixRunningProfile));
    }

    private void SetUpmixLocal(int profile, UpmixProfile p)
    {
        if (profile is < 0 or >= Upmix.NumProfiles || _upmixProfiles[profile] == p) return;
        var next = (UpmixProfile[])_upmixProfiles.Clone();
        next[profile] = p;
        PublishUpmixProfiles(next);
        CheckDirty();
    }

    private void PublishUpmixProfiles(UpmixProfile[] next)
    {
        if (next.AsSpan().SequenceEqual(_upmixProfiles)) return;
        _upmixProfiles = next;
        OnPropertyChanged(UpmixProfilesProperty);
        OnPropertyChanged(nameof(UpmixAnyEnabled));
        OnPropertyChanged(nameof(UpmixCountsOverlap));
        OnPropertyChanged(nameof(UpmixRunningProfile));
    }

    private void SetUpmix(int profile, ushort id, float value, Func<UpmixProfile, UpmixProfile> change)
    {
        if (profile is < 0 or >= Upmix.NumProfiles) return;
        SetUpmixLocal(profile, change(_upmixProfiles[profile]));
        DeviceWrite(() => _device.SetUpmixParam(profile, id, value));
    }

    /// <summary>Device-only send for a slider drag; the setter commits on release.</summary>
    public void SendUpmixLive(int profile, ushort id, float value) =>
        DeviceWrite(() => _device.SetUpmixParam(profile, id, value));

    public void SetUpmixEnabled(int p, bool on) => SetUpmix(p, UpmixParam.Enabled, on ? 1 : 0, x => x with { Enabled = on });
    public void SetUpmixCenterMode(int p, int mode) => SetUpmix(p, UpmixParam.CenterMode, mode, x => x with { CenterMode = mode });
    public void SetUpmixSurroundMode(int p, int mode) => SetUpmix(p, UpmixParam.SurroundMode, mode, x => x with { SurroundMode = mode });
    public void SetUpmixStrength(int p, float v) => SetUpmix(p, UpmixParam.Strength, v, x => x with { StrengthPct = v });
    public void SetUpmixCenterWidth(int p, float v) => SetUpmix(p, UpmixParam.CenterWidth, v, x => x with { CenterWidthPct = v });
    public void SetUpmixThreshold(int p, float v) => SetUpmix(p, UpmixParam.Threshold, v, x => x with { ThresholdPct = v });
    public void SetUpmixAttack(int p, float v) => SetUpmix(p, UpmixParam.Attack, v, x => x with { AttackMs = v });
    public void SetUpmixRelease(int p, float v) => SetUpmix(p, UpmixParam.Release, v, x => x with { ReleaseMs = v });
    public void SetUpmixDetectorHpf(int p, float v) => SetUpmix(p, UpmixParam.DetectorHpf, v, x => x with { DetectorHpfHz = v });
    public void SetUpmixSurroundDelay(int p, float v) => SetUpmix(p, UpmixParam.SurroundDelay, v, x => x with { SurroundDelayMs = v });
    public void SetUpmixSurroundHpf(int p, float v) => SetUpmix(p, UpmixParam.SurroundHpf, v, x => x with { SurroundHpfHz = v });
    public void SetUpmixSurroundLpf(int p, float v) => SetUpmix(p, UpmixParam.SurroundLpf, v, x => x with { SurroundLpfHz = v });
    public void SetUpmixDecorr(int p, float v) => SetUpmix(p, UpmixParam.Decorr, v, x => x with { DecorrPct = v });

    /// <summary>The device stores presence in 0.5 dB steps; the local copy keeps
    /// the rounded value so it matches a read-back.</summary>
    public void SetUpmixPresence(int p, float db)
    {
        float q = MathF.Round(db * 2) / 2;
        SetUpmix(p, UpmixParam.Presence, q, x => x with { PresenceDb = q });
    }

    public void SetUpmixSourceA(int p, int ch) => SetUpmix(p, UpmixParam.SourceA, ch, x => x with { SrcA = ch });
    public void SetUpmixSourceB(int p, int ch) => SetUpmix(p, UpmixParam.SourceB, ch, x => x with { SrcB = ch });

    public void SetUpmixActiveCounts(int p, byte mask)
    {
        byte m = (byte)(mask & Upmix.CountsMask);
        SetUpmix(p, UpmixParam.ActiveCounts, m, x => x with { ActiveCounts = m });
    }

    public void SetUpmixBackOffset(int p, float ms)
    {
        float c = Math.Clamp(ms, UpmixLimits.BackOffsetMinMs, UpmixLimits.BackOffsetMaxMs);
        SetUpmix(p, UpmixParam.BackOffset, c, x => x with { BackOffsetMs = c });
    }

    /// <summary>Route generated channel <paramref name="g"/> of profile
    /// <paramref name="p"/>. Bits above the device's output count are dropped:
    /// the firmware refuses them.</summary>
    public void SetUpmixRoute(int p, int g, UpmixRoute route)
    {
        if (p is < 0 or >= Upmix.NumProfiles || g is < 0 or >= Upmix.NumGen) return;
        var r = route with
        {
            OutMask = (ushort)(route.OutMask & ((1 << _device.NumOutputChannels) - 1)),
            TrimQ1 = Math.Clamp(route.TrimQ1, UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1),
        };
        SetUpmixLocal(p, _upmixProfiles[p].WithRoute(g, r));
        DeviceWrite(() => _device.SetUpmixRoute(p, g, r));
    }

    /// <summary>Write a whole profile (template or preset apply).</summary>
    public void ApplyUpmixProfile(UpmixProfile prof, int p)
    {
        if (p is < 0 or >= Upmix.NumProfiles) return;
        var q = prof.MaskedTo(_device.NumOutputChannels);
        SetUpmixLocal(p, q);
        DeviceWrite(() => _device.SetUpmixProfile(p, q));
    }

    /// <summary>Seed both profiles from a bulk fetch. RP2040 carries the
    /// sections as zeros, so gate on the platform too.</summary>
    internal void SeedUpmixFromBulk(BulkParams bp)
    {
        UpmixSupported = Platform == "RP2350" && Has(VC.FX.UPMIX_CONFIG_EXT);
        if (!UpmixSupported || bp.Upmix == null) return;
        if (UpmixProfile.FromBulk(bp.Upmix.ToBytes(), bp.Upmix2) is { } profiles) PublishUpmixProfiles(profiles);
    }

    /// <summary>Re-read both profiles (four transfers). Blocking: call off the
    /// UI thread.</summary>
    public void FetchUpmix()
    {
        if (!UpmixSupported) return;
        var read = new UpmixProfile[Upmix.NumProfiles];
        for (int p = 0; p < Upmix.NumProfiles; p++)
            if (_device.GetUpmixProfile(p) is { } prof) read[p] = prof; else return;
        _dispatcher.TryEnqueue(() => { if (UpmixSupported) PublishUpmixProfiles(read); });
    }

    /// <summary>Poll live telemetry into <see cref="UpmixStatus"/>.</summary>
    public async Task PollUpmixStatusAsync()
    {
        var status = await Task.Run(() => _device.GetUpmixStatus());
        if (status != null) UpmixStatus = status;
    }
}
