using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;

namespace DSPiConsole.Core.Models;

/// <summary>
/// Minimal transport surface needed by <see cref="PinMapStore"/>.
/// </summary>
public interface IPinMapTransport
{
    ulong Generation { get; }
    LinkStatus ControlIn(VendorCommand command, ushort value, int length, out byte[] data);
}

public enum PinAvailKind
{
    Output,
    Bck,
    Mck,
    SpdifRx,
    I2sRx,
    DacMute,
    AdatTx,
    AdatRx,
    Uart,
    I2c,
}

/// <summary>
/// One pin-availability query, identified by function kind and index.
/// </summary>
public readonly record struct PinAvailKey(PinAvailKind Kind, int Index = 0)
{
    public static PinAvailKey Output(int index) => new(PinAvailKind.Output, index);
    public static PinAvailKey Bck(int role) => new(PinAvailKind.Bck, role);
    public static PinAvailKey Mck => new(PinAvailKind.Mck);
    public static PinAvailKey SpdifRx(int index) => new(PinAvailKind.SpdifRx, index);
    public static PinAvailKey I2sRx(int pair) => new(PinAvailKind.I2sRx, pair);
    public static PinAvailKey DacMute => new(PinAvailKind.DacMute);
    public static PinAvailKey AdatTx => new(PinAvailKind.AdatTx);
    public static PinAvailKey AdatRx => new(PinAvailKind.AdatRx);
    public static PinAvailKey Uart => new(PinAvailKind.Uart);
    public static PinAvailKey I2c => new(PinAvailKind.I2c);

    public VendorCommand Command => Kind switch
    {
        PinAvailKind.Output => VC.OUTPUT.PIN_AVAIL,
        PinAvailKind.Bck => VC.CLOCK.I2S_BCK_PIN_AVAIL,
        PinAvailKind.Mck => VC.CLOCK.MCK_PIN_AVAIL,
        PinAvailKind.SpdifRx => VC.INPUT.SPDIF_RX_PIN_AVAIL,
        PinAvailKind.I2sRx => VC.INPUT.I2S_RX_PIN_AVAIL,
        PinAvailKind.DacMute => VC.OUTPUT.DAC_MUTE_PIN_AVAIL,
        PinAvailKind.AdatTx => VC.OUTPUT.ADAT_TX_PIN_AVAIL,
        PinAvailKind.AdatRx => VC.INPUT.ADAT_RX_PIN_AVAIL,
        PinAvailKind.Uart => VC.XPORT.UART_PIN_AVAIL,
        PinAvailKind.I2c => VC.XPORT.I2C_PIN_AVAIL,
        _ => VC.OUTPUT.PIN_AVAIL,
    };

    public ushort Address => Kind switch
    {
        PinAvailKind.Output or PinAvailKind.Bck or PinAvailKind.SpdifRx or PinAvailKind.I2sRx => (ushort)Index,
        _ => 0,
    };
}

public readonly record struct CsAvailKey(int Slot, int Type);

/// <summary>
/// Board shape describing which <see cref="PinAvailKey"/>s to sweep while watched.
/// </summary>
public sealed record PinMapShape(
    int PinOutputs = 0,
    int SpdifInputs = 0,
    int I2sPairs = 0,
    IReadOnlyList<int>? CsTypes = null)
{
    public IReadOnlyList<int> CsTypesList => CsTypes ?? Array.Empty<int>();

    public IReadOnlyList<PinAvailKey> Keys
    {
        get
        {
            var keys = new List<PinAvailKey>(PinOutputs + SpdifInputs + I2sPairs + 8);
            for (int i = 0; i < PinOutputs; i++) keys.Add(PinAvailKey.Output(i));
            keys.Add(PinAvailKey.Bck(0));
            keys.Add(PinAvailKey.Bck(1));
            keys.Add(PinAvailKey.Mck);
            for (int i = 0; i < SpdifInputs; i++) keys.Add(PinAvailKey.SpdifRx(i));
            for (int i = 0; i < I2sPairs; i++) keys.Add(PinAvailKey.I2sRx(i));
            keys.Add(PinAvailKey.DacMute);
            keys.Add(PinAvailKey.AdatTx);
            keys.Add(PinAvailKey.AdatRx);
            keys.Add(PinAvailKey.Uart);
            keys.Add(PinAvailKey.I2c);
            return keys;
        }
    }
}

public enum PinMapSupport
{
    Unknown,
    Supported,
    /// <summary>Firmware predates pin availability queries.</summary>
    Absent,
    /// <summary>DSPi Link hub refused the read (e.g. non-admin policy).</summary>
    Denied,
    /// <summary>Device refused the read for another reason.</summary>
    Failed,
}

/// <summary>
/// Immutable snapshot of the device's pin state, claims, and per-function availability masks.
/// </summary>
public sealed record PinMapSnapshot
{
    public PinMapSupport Support { get; init; } = PinMapSupport.Unknown;
    public PinStateReply? State { get; init; }
    public IReadOnlyList<PinClaim> Claims { get; init; } = Array.Empty<PinClaim>();
    public IReadOnlyDictionary<PinAvailKey, PinAvailability> Avail { get; init; } =
        new Dictionary<PinAvailKey, PinAvailability>();
    public IReadOnlyDictionary<CsAvailKey, PinAvailability> Cs { get; init; } =
        new Dictionary<CsAvailKey, PinAvailability>();
    public uint? SweptGeneration { get; init; }

    public uint? PinGeneration => State?.Generation;

    public IReadOnlyList<PinClaim> ClaimsOn(byte pin) =>
        Claims.Where(c => c.Gpio == pin).ToList();
}

/// <summary>
/// Per-connection cache of <c>SYS.PIN_STATE</c>, <c>SYS.PIN_CLAIMS</c>, and
/// per-function <c>*_PIN_AVAIL</c> replies. Sweeps availability only while watched.
/// </summary>
public sealed class PinMapStore
{
    private const int MaxReruns = 3;
    private const int BusyRetryLimit = 20;
    private const int TransientRetryLimit = 5;

    private readonly IPinMapTransport _transport;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _runLock = new(1, 1);

    private int _watchers;
    private readonly Dictionary<int, int> _csWatchers = new();
    private PinMapShape _shape = new();
    private bool _running;
    private bool _again;
    private bool _forceNext;
    private int _busyRetries;
    private int _transientRetries;
    private ulong _connectionGen;

    public PinMapSnapshot Snapshot { get; private set; } = new();

    public event Action<PinMapSnapshot>? SnapshotChanged;

    public PinMapStore(IPinMapTransport transport)
    {
        _transport = transport;
        _connectionGen = transport.Generation;
    }

    public bool IsWatched
    {
        get { lock (_gate) return _watchers > 0 || _csWatchers.Count > 0; }
    }

    public void ResetForConnection(ulong? generation = null)
    {
        lock (_gate)
        {
            _connectionGen = generation ?? _transport.Generation;
            _busyRetries = 0;
            _transientRetries = 0;
            _again = false;
            _forceNext = false;
        }
        Publish(new PinMapSnapshot());
    }

    public void UpdateShape(PinMapShape shape)
    {
        lock (_gate) _shape = shape;
    }

    public void Watch(PinMapShape shape)
    {
        lock (_gate)
        {
            _watchers++;
            _shape = shape;
        }
        RequestRefresh();
    }

    public void Unwatch()
    {
        lock (_gate) _watchers = Math.Max(0, _watchers - 1);
    }

    public void WatchCs(int slot, PinMapShape shape)
    {
        lock (_gate)
        {
            _csWatchers[slot] = _csWatchers.GetValueOrDefault(slot) + 1;
            _shape = shape;
        }
        RequestRefresh();
    }

    public void UnwatchCs(int slot)
    {
        lock (_gate)
        {
            if (!_csWatchers.TryGetValue(slot, out int count)) return;
            if (count <= 1) _csWatchers.Remove(slot);
            else _csWatchers[slot] = count - 1;
        }
    }

    public void NotifyGeneration(uint generation)
    {
        if (Snapshot.PinGeneration != generation) RequestRefresh();
    }

    public void Invalidate() => RequestRefresh(force: true);

    public void RequestRefresh(bool force = false)
    {
        lock (_gate)
        {
            if (force) _forceNext = true;
            if (_running)
            {
                _again = true;
                return;
            }
            _running = true;
        }

        _ = Task.Run(DrainLoopAsync);
    }

    public async Task WatchAndRefreshAsync(PinMapShape shape)
    {
        lock (_gate)
        {
            _watchers++;
            _shape = shape;
        }
        await RefreshNowAsync(force: true);
    }

    public async Task WatchCsAndRefreshAsync(int slot, PinMapShape shape)
    {
        lock (_gate)
        {
            _csWatchers[slot] = _csWatchers.GetValueOrDefault(slot) + 1;
            _shape = shape;
        }
        await RefreshNowAsync(force: true);
    }

    public async Task RefreshNowAsync(bool force = false, ulong? expectedGeneration = null)
    {
        await _runLock.WaitAsync();
        try
        {
            ulong gen = expectedGeneration ?? _transport.Generation;
            var job = CaptureJob(force, gen);
            var outcome = ExecuteSweep(job, Snapshot);
            if (_transport.Generation != job.ConnectionGen) return;
            if (outcome.Kind == SweepOutcomeKind.Updated && outcome.Snapshot != null)
            {
                Publish(outcome.Snapshot);
            }
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task DrainLoopAsync()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                job = CaptureJob(_forceNext, _transport.Generation);
                _forceNext = false;
                _again = false;
            }

            await _runLock.WaitAsync();
            SweepOutcome outcome;
            try
            {
                outcome = ExecuteSweep(job, Snapshot);
            }
            finally
            {
                _runLock.Release();
            }

            if (_transport.Generation != job.ConnectionGen)
            {
                lock (_gate) _running = false;
                return;
            }

            if (outcome.Kind == SweepOutcomeKind.Updated && outcome.Snapshot != null)
            {
                Publish(outcome.Snapshot);
            }

            bool scheduleRetry = false;
            int delayMs = 0;
            lock (_gate)
            {
                if (outcome.Kind == SweepOutcomeKind.Deferred && _transientRetries < TransientRetryLimit)
                {
                    _transientRetries++;
                    scheduleRetry = true;
                    delayMs = 150;
                }
                else if (outcome.Busy && _busyRetries < BusyRetryLimit)
                {
                    _busyRetries++;
                    scheduleRetry = true;
                    delayMs = 100;
                }
                else
                {
                    _busyRetries = 0;
                    _transientRetries = 0;
                }

                if (!_again && !scheduleRetry)
                {
                    _running = false;
                    return;
                }
            }

            if (scheduleRetry && delayMs > 0)
            {
                await Task.Delay(delayMs);
            }
        }
    }

    private Job CaptureJob(bool force, ulong connectionGen)
    {
        lock (_gate)
        {
            return new Job(
                ConnectionGen: connectionGen,
                Force: force,
                Sweep: _watchers > 0,
                CsSlots: _csWatchers.Keys.OrderBy(k => k).ToArray(),
                Shape: _shape);
        }
    }

    private void Publish(PinMapSnapshot snapshot)
    {
        Snapshot = snapshot;
        SnapshotChanged?.Invoke(snapshot);
    }

    private static bool IsTransient(LinkStatus status) =>
        status is LinkStatus.Locked or LinkStatus.Timeout or LinkStatus.Busy or LinkStatus.BulkLocked;

    private SweepOutcome ExecuteSweep(Job job, PinMapSnapshot current)
    {
        var snap = current;
        int rerun = 0;

        while (true)
        {
            if (_transport.Generation != job.ConnectionGen) return SweepOutcome.Gone;

            var stateStatus = _transport.ControlIn(VC.SYS.PIN_STATE, 0, PinStateReply.WireSize, out var stateBytes);
            if (stateStatus != LinkStatus.Ok)
            {
                if (stateStatus == LinkStatus.NoDevice) return SweepOutcome.Gone;
                if (IsTransient(stateStatus)) return SweepOutcome.Deferred;
                var support = stateStatus switch
                {
                    LinkStatus.VcUnknown or LinkStatus.Unsupported => PinMapSupport.Absent,
                    LinkStatus.Denied => PinMapSupport.Denied,
                    _ => PinMapSupport.Failed,
                };
                if (support == PinMapSupport.Failed)
                {
                    return SweepOutcome.Updated(new PinMapSnapshot { Support = PinMapSupport.Failed }, busy: true);
                }
                return SweepOutcome.Updated(new PinMapSnapshot { Support = support }, busy: false);
            }

            var state = PinStateReply.Decode(stateBytes);
            if (state == null)
            {
                return SweepOutcome.Updated(new PinMapSnapshot { Support = PinMapSupport.Failed }, busy: true);
            }

            bool moved = job.Force || snap.PinGeneration != state.Generation;
            bool needSweep = job.Sweep && (moved || snap.SweptGeneration != state.Generation);
            bool needCs = job.CsSlots.Count > 0 &&
                          (moved || job.CsSlots.Any(slot =>
                              job.Shape.CsTypesList.Any(type => !snap.Cs.ContainsKey(new CsAvailKey(slot, type)))));

            if (!moved && !needSweep && !needCs && snap.Support == PinMapSupport.Supported)
            {
                return SweepOutcome.Unchanged;
            }

            var claims = snap.Claims;
            var avail = new Dictionary<PinAvailKey, PinAvailability>(snap.Avail);
            var cs = moved ? new Dictionary<CsAvailKey, PinAvailability>() : new Dictionary<CsAvailKey, PinAvailability>(snap.Cs);
            uint? sweptGen = snap.SweptGeneration;
            bool busy = false;
            bool mismatch = false;

            if (moved || claims.Count == 0)
            {
                var csStatus = _transport.ControlIn(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var claimsBytes);
                if (csStatus == LinkStatus.Ok)
                {
                    if (PinClaimsReply.Decode(claimsBytes) is { } r)
                    {
                        claims = r.Claims;
                        if (r.Generation != state.Generation) mismatch = true;
                    }
                }
                else if (csStatus == LinkStatus.VcBusy)
                {
                    busy = true;
                }
                else if (csStatus == LinkStatus.NoDevice)
                {
                    return SweepOutcome.Gone;
                }
                else if (IsTransient(csStatus))
                {
                    return SweepOutcome.Deferred;
                }
            }

            if (needSweep)
            {
                avail = new Dictionary<PinAvailKey, PinAvailability>();
                foreach (var key in job.Shape.Keys)
                {
                    var st = _transport.ControlIn(key.Command, key.Address, PinAvailability.MaxReplySize, out var bytes);
                    if (st == LinkStatus.Ok)
                    {
                        var a = PinAvailability.Decode(bytes);
                        if (a == null) continue;
                        if (a.Status == PinAvailability.VcErrBusyStatus) busy = true;
                        if (a.Generation != state.Generation) mismatch = true;
                        avail[key] = a;
                    }
                    else if (st == LinkStatus.NoDevice)
                    {
                        return SweepOutcome.Gone;
                    }
                    else if (IsTransient(st))
                    {
                        return SweepOutcome.Deferred;
                    }
                }
                sweptGen = state.Generation;
            }
            else if (moved)
            {
                avail = new Dictionary<PinAvailKey, PinAvailability>();
                sweptGen = null;
            }

            if (job.CsSlots.Count > 0)
            {
                foreach (int slot in job.CsSlots)
                {
                    foreach (int type in job.Shape.CsTypesList)
                    {
                        var key = new CsAvailKey(slot, type);
                        ushort val = (ushort)((type << 8) | slot);
                        var st = _transport.ControlIn(VC.CS.BINDING_PIN_AVAIL, val, PinAvailability.CsReplySize, out var bytes);
                        if (st == LinkStatus.Ok)
                        {
                            var a = PinAvailability.DecodeCs(bytes);
                            if (a == null) continue;
                            if (a.Status == 2 /* CS_STATUS_BUSY */) busy = true;
                            if (a.Generation != state.Generation) mismatch = true;
                            cs[key] = a;
                        }
                        else if (st == LinkStatus.NoDevice)
                        {
                            return SweepOutcome.Gone;
                        }
                        else if (IsTransient(st))
                        {
                            return SweepOutcome.Deferred;
                        }
                    }
                }
            }

            snap = new PinMapSnapshot
            {
                Support = PinMapSupport.Supported,
                State = state,
                Claims = claims,
                Avail = avail,
                Cs = cs,
                SweptGeneration = sweptGen,
            };

            if (mismatch)
            {
                if (rerun < MaxReruns)
                {
                    rerun++;
                    snap = snap with { SweptGeneration = null };
                    continue;
                }
                snap = snap with { SweptGeneration = null };
                return SweepOutcome.Updated(snap, busy: true);
            }

            return SweepOutcome.Updated(snap, busy: busy);
        }
    }

    private readonly record struct Job(
        ulong ConnectionGen,
        bool Force,
        bool Sweep,
        IReadOnlyList<int> CsSlots,
        PinMapShape Shape);

    private enum SweepOutcomeKind { Updated, Unchanged, Deferred, Gone }

    private readonly record struct SweepOutcome(SweepOutcomeKind Kind, PinMapSnapshot? Snapshot, bool Busy)
    {
        public static SweepOutcome Unchanged => new(SweepOutcomeKind.Unchanged, null, false);
        public static SweepOutcome Deferred => new(SweepOutcomeKind.Deferred, null, false);
        public static SweepOutcome Gone => new(SweepOutcomeKind.Gone, null, false);
        public static SweepOutcome Updated(PinMapSnapshot snap, bool busy) => new(SweepOutcomeKind.Updated, snap, busy);
    }
}
