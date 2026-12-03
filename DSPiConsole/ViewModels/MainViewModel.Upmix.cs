using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Stereo upmixer v2 (firmware wire V35+, RP2350 only): two independent profiles
/// with per-profile source pairs, active input-count masks, and 7 generated-channel
/// routes (A', B', C, SA, SB, BA, BB). No longer borrows matrix rows 2-4; instead
/// the matrix marks crosspoints claimed by the running profile.
/// </summary>
public partial class MainViewModel
{
    /// <summary>True when the firmware carries the upmix v2 section (wire V35+)
    /// on an RP2350.</summary>
    [ObservableProperty]
    private bool _upmixSupported;

    private readonly UpmixProfile[] _upmixProfiles = { new(), new() };

    /// <summary>Latest 32-byte FX.UPMIX_STATUS telemetry snapshot.</summary>
    [ObservableProperty]
    private UpmixStatus? _upmixStatus;

    /// <summary>Raised whenever any upmix profile or route changes (device seed,
    /// fetch, or user edit) so both UpmixerWindow and MatrixMixerWindow refresh.</summary>
    public event Action? UpmixChanged;

    private bool _upmixSuppress;

    public UpmixProfile GetUpmixProfile(int profile) =>
        profile >= 0 && profile < UpmixLimits.NumProfiles ? _upmixProfiles[profile] : _upmixProfiles[0];

    /// <summary>The profile whose routes claim outputs at the current active input
    /// count, judged from config so routing can be inspected while parked.</summary>
    public int? UpmixRunningProfile
    {
        get
        {
            if (!UpmixSupported) return null;
            int n = ActiveInputChannelCount;
            for (int i = 0; i < UpmixLimits.NumProfiles; i++)
            {
                if (_upmixProfiles[i].Enabled && _upmixProfiles[i].Serves(n))
                    return i;
            }
            return null;
        }
    }

    /// <summary>Generated channels of the running profile routed to <paramref name="output"/>
    /// when matrix <paramref name="row"/> is one of that profile's sources.</summary>
    public IReadOnlyList<int> UpmixClaims(int row, int output)
    {
        if (UpmixRunningProfile is not { } p) return Array.Empty<int>();
        var prof = _upmixProfiles[p];
        if (row != prof.SrcA && row != prof.SrcB) return Array.Empty<int>();
        var gens = new List<int>();
        for (int g = 0; g < UpmixLimits.NumGen; g++)
        {
            if ((prof.Routes[g].OutMask & (1 << output)) != 0)
                gens.Add(g);
        }
        return gens;
    }

    private void PushUpmixParam(int profile, ushort id, float value)
    {
        if (_upmixSuppress) return;
        DeviceWrite(() => _device.SetUpmixParam(profile, id, value));
        CheckDirty();
    }

    /// <summary>An upmix parameter during a drag (device only); commit writes the profile.</summary>
    public void SendUpmixLive(int profile, ushort id, float value) =>
        DeviceWrite(() => _device.SetUpmixParam(profile, id, value));

    private void SetUpmix(int profile, ushort paramId, float value, Action<UpmixProfile> mutate)
    {
        if (profile < 0 || profile >= UpmixLimits.NumProfiles) return;
        mutate(_upmixProfiles[profile]);
        PushUpmixParam(profile, paramId, value);
        UpmixChanged?.Invoke();
    }

    public void SetUpmixEnabled(int profile, bool enabled) =>
        SetUpmix(profile, UpmixParam.Enabled, enabled ? 1f : 0f, p => p.Enabled = enabled);

    public void SetUpmixCenterMode(int profile, byte mode) =>
        SetUpmix(profile, UpmixParam.CenterMode, mode, p => p.CenterMode = mode);

    public void SetUpmixSurroundMode(int profile, byte mode) =>
        SetUpmix(profile, UpmixParam.SurroundMode, mode, p => p.SurroundMode = mode);

    public void SetUpmixStrength(int profile, float pct) =>
        SetUpmix(profile, UpmixParam.Strength, pct, p => p.StrengthPct = pct);

    public void SetUpmixCenterWidth(int profile, float pct) =>
        SetUpmix(profile, UpmixParam.CenterWidth, pct, p => p.CenterWidthPct = pct);

    public void SetUpmixThreshold(int profile, float pct) =>
        SetUpmix(profile, UpmixParam.Threshold, pct, p => p.CorrThresholdPct = pct);

    public void SetUpmixAttack(int profile, float ms) =>
        SetUpmix(profile, UpmixParam.Attack, ms, p => p.AttackMs = ms);

    public void SetUpmixRelease(int profile, float ms) =>
        SetUpmix(profile, UpmixParam.Release, ms, p => p.ReleaseMs = ms);

    public void SetUpmixDetectorHpf(int profile, float hz) =>
        SetUpmix(profile, UpmixParam.DetectorHpf, hz, p => p.DetectorHpfHz = hz);

    public void SetUpmixSurroundDelay(int profile, float ms) =>
        SetUpmix(profile, UpmixParam.SurroundDelay, ms, p => p.SurroundDelayMs = ms);

    public void SetUpmixSurroundHpf(int profile, float hz) =>
        SetUpmix(profile, UpmixParam.SurroundHpf, hz, p => p.SurroundHpfHz = hz);

    public void SetUpmixSurroundLpf(int profile, float hz) =>
        SetUpmix(profile, UpmixParam.SurroundLpf, hz, p => p.SurroundLpfHz = hz);

    public void SetUpmixDecorr(int profile, float pct) =>
        SetUpmix(profile, UpmixParam.Decorr, pct, p => p.DecorrPct = pct);

    public void SetUpmixPresence(int profile, float db)
    {
        float q = MathF.Round(db * 2f) / 2f;
        SetUpmix(profile, UpmixParam.Presence, q, p => p.PresenceDb = q);
    }

    public void SetUpmixSourceA(int profile, int ch) =>
        SetUpmix(profile, UpmixParam.SrcA, ch, p => p.SrcA = ch);

    public void SetUpmixSourceB(int profile, int ch) =>
        SetUpmix(profile, UpmixParam.SrcB, ch, p => p.SrcB = ch);

    public void SetUpmixActiveCounts(int profile, byte mask)
    {
        byte m = (byte)(mask & UpmixLimits.CountsMask);
        SetUpmix(profile, UpmixParam.ActiveCounts, m, p => p.ActiveCounts = m);
    }

    public void SetUpmixBackOffset(int profile, float ms)
    {
        float c = Math.Clamp(ms, UpmixLimits.BackOffsetMinMs, UpmixLimits.BackOffsetMaxMs);
        SetUpmix(profile, UpmixParam.BackOffset, c, p => p.BackOffsetMs = c);
    }

    public void SetUpmixRoute(int profile, int gen, UpmixRoute route)
    {
        if (profile < 0 || profile >= UpmixLimits.NumProfiles || gen < 0 || gen >= UpmixLimits.NumGen) return;
        ushort validMask = (ushort)((1 << Math.Max(NumOutputChannels, 0)) - 1);
        var clamped = new UpmixRoute(
            (ushort)(route.OutMask & validMask),
            Math.Clamp(route.TrimQ1, UpmixLimits.TrimMinQ1, UpmixLimits.TrimMaxQ1),
            route.Invert);
        _upmixProfiles[profile].Routes[gen] = clamped;
        if (!_upmixSuppress)
        {
            DeviceWrite(() => _device.SetUpmixRoute(profile, gen, clamped));
            CheckDirty();
        }
        UpmixChanged?.Invoke();
    }

    /// <summary>Writes a whole profile in two transfers (extension first so sources
    /// and routes are in place before the base enable lands).</summary>
    public void ApplyUpmixProfile(int profile, UpmixProfile p)
    {
        if (profile < 0 || profile >= UpmixLimits.NumProfiles) return;
        var q = p.Clone();
        ushort validMask = (ushort)((1 << Math.Max(NumOutputChannels, 0)) - 1);
        for (int g = 0; g < q.Routes.Length; g++)
            q.Routes[g] = q.Routes[g] with { OutMask = (ushort)(q.Routes[g].OutMask & validMask) };
        _upmixProfiles[profile] = q;
        if (!_upmixSuppress)
        {
            DeviceWrite(() =>
            {
                _device.SetUpmixConfigExt(profile, q);
                _device.SetUpmixConfig(profile, q);
            });
            CheckDirty();
        }
        UpmixChanged?.Invoke();
    }

    private void ApplyUpmixProfilesFromDevice(UpmixProfile[] profiles)
    {
        _upmixSuppress = true;
        try
        {
            for (int i = 0; i < UpmixLimits.NumProfiles && i < profiles.Length; i++)
                _upmixProfiles[i] = profiles[i].Clone();
        }
        finally { _upmixSuppress = false; }
        UpmixChanged?.Invoke();
    }

    /// <summary>Seed upmix v2 state from a bulk fetch (UI-thread dispatcher block).</summary>
    internal void SeedUpmixFromBulk(BulkParams bp)
    {
        UpmixSupported = bp.HasUpmix2 && bp.FormatVersion >= 35 && Platform == "RP2350";
        if (!UpmixSupported || bp.UpmixProfiles.Length < UpmixLimits.NumProfiles) return;
        ApplyUpmixProfilesFromDevice(bp.UpmixProfiles);
    }

    /// <summary>Re-read both upmix profiles from the device. Blocking — call off UI thread.</summary>
    public void FetchUpmix()
    {
        if (!_device.GetUpmixProfile(0, out var p0) || !_device.GetUpmixProfile(1, out var p1))
            return;
        _dispatcher.TryEnqueue(() =>
        {
            if (UpmixSupported) ApplyUpmixProfilesFromDevice(new[] { p0, p1 });
        });
    }

    /// <summary>Poll 32-byte live telemetry (FX.UPMIX_STATUS) into <see cref="UpmixStatus"/>.</summary>
    public async Task PollUpmixStatusAsync()
    {
        var status = await Task.Run(() => _device.GetUpmixStatus());
        if (status != null) UpmixStatus = status;
    }

    /// <summary>Current upmix profiles as cloned wire configs (preset dirty tracking).</summary>
    internal UpmixProfile[] CaptureUpmixProfiles() =>
        new[] { _upmixProfiles[0].Clone(), _upmixProfiles[1].Clone() };
}
