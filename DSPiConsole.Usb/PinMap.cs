using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>One availability query, by function and address.</summary>
public readonly record struct PinAvailKey(PinFunction Function, int Index = 0)
{
    /// <summary>Output pin by OUTPUT.PIN index.</summary>
    public static PinAvailKey Output(int slot) => new(PinFunction.Output, slot);
    /// <summary>PWM pair of an output slot; both roles carry the same masks.</summary>
    public static PinAvailKey Pwm(int slot) => new(PinFunction.PwmOut, slot);
    /// <summary>0 master or unified pair, 1 slave pair.</summary>
    public static PinAvailKey Bck(int pair) => new(PinFunction.I2sClock, pair);
    public static PinAvailKey SpdifRx(int input) => new(PinFunction.SpdifRx, input);
    public static PinAvailKey I2sRx(int pair) => new(PinFunction.I2sRx, pair);
    public static readonly PinAvailKey Mck = new(PinFunction.Mck);
    public static readonly PinAvailKey DacMute = new(PinFunction.DacMute);
    public static readonly PinAvailKey AdatTx = new(PinFunction.AdatTx);
    public static readonly PinAvailKey AdatRx = new(PinFunction.AdatRx);
    public static readonly PinAvailKey Uart = new(PinFunction.UartCtrl);
    public static readonly PinAvailKey I2c = new(PinFunction.I2cCtrl);

    public VendorCommand Command => Function switch
    {
        PinFunction.Output => VC.OUTPUT.PIN_AVAIL,
        PinFunction.PwmOut => VC.OUTPUT.PWM_PIN_AVAIL,
        PinFunction.I2sClock => VC.CLOCK.I2S_BCK_PIN_AVAIL,
        PinFunction.Mck => VC.CLOCK.MCK_PIN_AVAIL,
        PinFunction.SpdifRx => VC.INPUT.SPDIF_RX_PIN_AVAIL,
        PinFunction.I2sRx => VC.INPUT.I2S_RX_PIN_AVAIL,
        PinFunction.DacMute => VC.OUTPUT.DAC_MUTE_PIN_AVAIL,
        PinFunction.AdatTx => VC.OUTPUT.ADAT_TX_PIN_AVAIL,
        PinFunction.AdatRx => VC.INPUT.ADAT_RX_PIN_AVAIL,
        PinFunction.UartCtrl => VC.XPORT.UART_PIN_AVAIL,
        PinFunction.I2cCtrl => VC.XPORT.I2C_PIN_AVAIL,
        _ => throw new InvalidOperationException($"{Function} has no availability GET of its own."),
    };

    public ushort Address => Function is PinFunction.Output or PinFunction.PwmOut or PinFunction.I2sClock
        or PinFunction.SpdifRx or PinFunction.I2sRx ? (ushort)Index : (ushort)0;
}

/// <summary>A Control Surfaces availability query: slot and binding type.</summary>
public readonly record struct CsAvailKey(int Slot, int Type);

/// <summary>What the board's shape says to sweep.</summary>
public sealed record PinMapShape(int PinOutputs = 0, int SpdifInputs = 0, int I2sPairs = 0, IReadOnlyList<int>? CsTypes = null)
{
    public IReadOnlyList<int> CsTypeList => CsTypes ?? Array.Empty<int>();

    public IEnumerable<PinAvailKey> Keys
    {
        get
        {
            for (int i = 0; i < PinOutputs; i++) yield return PinAvailKey.Output(i);
            for (int i = 0; i < PinOutputs; i++) yield return PinAvailKey.Pwm(i);
            yield return PinAvailKey.Bck(0);
            yield return PinAvailKey.Bck(1);
            yield return PinAvailKey.Mck;
            for (int i = 0; i < SpdifInputs; i++) yield return PinAvailKey.SpdifRx(i);
            for (int i = 0; i < I2sPairs; i++) yield return PinAvailKey.I2sRx(i);
            yield return PinAvailKey.DacMute;
            yield return PinAvailKey.AdatTx;
            yield return PinAvailKey.AdatRx;
            yield return PinAvailKey.Uart;
            yield return PinAvailKey.I2c;
        }
    }

    public bool Equals(PinMapShape? other) =>
        other is not null && PinOutputs == other.PinOutputs && SpdifInputs == other.SpdifInputs
        && I2sPairs == other.I2sPairs && CsTypeList.SequenceEqual(other.CsTypeList);

    public override int GetHashCode() => HashCode.Combine(PinOutputs, SpdifInputs, I2sPairs, CsTypeList.Count);
}

/// <summary>Whether the board answers pin queries.</summary>
public enum PinMapSupport
{
    Unknown,
    Supported,
    /// <summary>The firmware predates the queries: pin changes need a firmware update.</summary>
    Absent,
    /// <summary>The DSPi Link hub refused the reads (its policy for this session).</summary>
    Denied,
    /// <summary>The board refused the read for another reason.</summary>
    Failed,
}

/// <summary>One consistent picture of the board's pin map.</summary>
public sealed record PinMapSnapshot
{
    public static readonly PinMapSnapshot Empty = new();

    public PinMapSupport Support { get; init; }
    public PinStateReply? State { get; init; }
    public IReadOnlyList<PinClaim> Claims { get; init; } = Array.Empty<PinClaim>();
    public IReadOnlyDictionary<PinAvailKey, PinAvailability> Avail { get; init; } = new Dictionary<PinAvailKey, PinAvailability>();
    public IReadOnlyDictionary<CsAvailKey, PinAvailability> Cs { get; init; } = new Dictionary<CsAvailKey, PinAvailability>();
    /// <summary>The pin generation the availability entries were read at; null
    /// when never swept (or the sweep is stale).</summary>
    public uint? SweptGeneration { get; init; }

    public uint? PinGeneration => State?.Generation;

    public PinAvailability? this[PinAvailKey key] => Avail.TryGetValue(key, out var a) ? a : null;
    public PinAvailability? CsAvail(int slot, int type) => Cs.TryGetValue(new CsAvailKey(slot, type), out var a) ? a : null;

    public IEnumerable<PinClaim> ClaimsOn(int pin) => Claims.Where(c => c.Gpio == pin);

    /// <summary>Why every pin picker is read-only, when the board can't answer.</summary>
    public string? UnavailableReason => Support switch
    {
        PinMapSupport.Absent => "Update the firmware to change pins",
        PinMapSupport.Denied => "Pin changes need an admin session on this DSPi Link hub",
        PinMapSupport.Failed => "The device did not report its pins; reconnect to try again",
        _ => null,
    };

    /// <summary>Snapshots compare by content, so an unchanged re-read raises nothing.</summary>
    public bool Equals(PinMapSnapshot? o) =>
        o is not null && Support == o.Support && Equals(State, o.State) && SweptGeneration == o.SweptGeneration
        && Claims.SequenceEqual(o.Claims) && SameAvail(Avail, o.Avail) && SameAvail(Cs, o.Cs);

    public override int GetHashCode() => HashCode.Combine(Support, State, SweptGeneration, Claims.Count, Avail.Count, Cs.Count);

    private static bool SameAvail<TKey>(IReadOnlyDictionary<TKey, PinAvailability> a, IReadOnlyDictionary<TKey, PinAvailability> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var w) || !SameReply(v, w)) return false;
        return true;
    }

    private static bool SameReply(PinAvailability a, PinAvailability b) =>
        a.Status == b.Status && a.Flags == b.Flags && a.Generation == b.Generation && a.Shareable == b.Shareable
        && a.Masks.Count == b.Masks.Count && a.Masks.Zip(b.Masks).All(p => p.First.SequenceEqual(p.Second));
}

/// <summary>
/// The board's answer to "which GPIOs may each function use", cached per
/// connection (port of the Mac's PinMap). SYS.PIN_STATE and SYS.PIN_CLAIMS are
/// read whenever the pin generation may have moved; the per-function
/// availability GETs (about 23 on RP2350) only while a pin view is on screen,
/// so a front-panel source change doesn't cost a sweep over DSPi Link when
/// nobody is looking. Reads run on the thread pool; <see cref="Changed"/> is
/// raised there too.
/// </summary>
public sealed class PinMap
{
    /// <summary>A paged GET: the status, and the reply when OK.</summary>
    public delegate LinkStatus Reader(VendorCommand command, ushort wValue, int length, out byte[] data);

    private readonly Reader _read;
    private readonly Func<ulong> _connection;
    private readonly object _lock = new();

    private PinMapSnapshot _snapshot = PinMapSnapshot.Empty;
    private int _watchers;
    private readonly Dictionary<int, int> _csWatchers = new();
    private PinMapShape _shape = new();
    private bool _running, _again, _forceNext, _retryScheduled;
    private int _busyRetries, _transientRetries;

    /// <summary>How many times a sweep reruns when the generation moves under it.</summary>
    private const int MaxReruns = 3;
    private const int BusyRetryLimit = 20;
    private const int TransientRetryLimit = 5;

    internal TimeSpan BusyRetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    internal TimeSpan TransientRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    public PinMap(Reader read, Func<ulong> connection)
    {
        _read = read;
        _connection = connection;
    }

    /// <summary>The newest snapshot; raised whenever it changes.</summary>
    public event EventHandler<PinMapSnapshot>? Changed;

    public PinMapSnapshot Snapshot { get { lock (_lock) return _snapshot; } }

    public bool IsWatched { get { lock (_lock) return _watchers > 0 || _csWatchers.Count > 0; } }

    /// <summary>A pin view appeared: sweep now if the cached answers are stale.</summary>
    public void Watch(PinMapShape shape)
    {
        lock (_lock) { _watchers++; _shape = shape; }
        RequestRefresh();
    }

    public void Unwatch() { lock (_lock) _watchers = Math.Max(0, _watchers - 1); }

    /// <summary>A Control Surfaces slot editor appeared: fetch every type for it.</summary>
    public void WatchCs(int slot, PinMapShape shape)
    {
        lock (_lock)
        {
            _csWatchers[slot] = _csWatchers.GetValueOrDefault(slot) + 1;
            _shape = shape;
        }
        RequestRefresh();
    }

    public void UnwatchCs(int slot)
    {
        lock (_lock)
        {
            if (!_csWatchers.TryGetValue(slot, out var n)) return;
            if (n <= 1) _csWatchers.Remove(slot); else _csWatchers[slot] = n - 1;
        }
    }

    /// <summary>Update the board shape without changing watchers (after a connect).</summary>
    public void UpdateShape(PinMapShape shape) { lock (_lock) _shape = shape; }

    /// <summary>Drop everything: a new connection starts with no answers.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _busyRetries = 0;
            _transientRetries = 0;
            if (_snapshot.Equals(PinMapSnapshot.Empty)) return;
            _snapshot = PinMapSnapshot.Empty;
        }
        Changed?.Invoke(this, PinMapSnapshot.Empty);
    }

    /// <summary>Tests only: install a snapshot as if the board had sent it.</summary>
    internal void Inject(PinMapSnapshot snapshot) { lock (_lock) _snapshot = snapshot; }

    /// <summary>
    /// Re-read what may have changed. <paramref name="force"/> re-reads even when
    /// the pin generation looks unchanged: a board that rebooted behind a hub
    /// restarts the counter at 0, so an equal number proves nothing after a
    /// RESYNC or BULK_INVALIDATED. Coalesced; any thread.
    /// </summary>
    public void RequestRefresh(bool force = false)
    {
        Job job;
        lock (_lock)
        {
            if (force) _forceNext = true;
            if (_running) { _again = true; return; }
            _running = true;
            job = new Job(_forceNext, _watchers > 0, _csWatchers.Keys.ToArray(), _shape, _snapshot, _connection());
            _forceNext = false;
        }
        Task.Run(() =>
        {
            Outcome outcome;
            try { outcome = Run(job); }
            catch (Exception) { outcome = Outcome.Deferred; }
            Finish(job, outcome);
        });
    }

    /// <summary>Completes when no refresh is running or queued (tests).</summary>
    internal async Task IdleAsync(int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            lock (_lock) if (!_running && !_again) return;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The pin map stayed busy.");
            await Task.Delay(5);
        }
    }

    private sealed record Job(bool Force, bool Sweep, int[] CsSlots, PinMapShape Shape, PinMapSnapshot Previous, ulong Connection);

    private enum Kind { Updated, Deferred, Gone, Unchanged }

    private readonly record struct Outcome(Kind Kind, PinMapSnapshot? Snapshot = null, bool Busy = false)
    {
        public static readonly Outcome Deferred = new(Kind.Deferred);
        public static readonly Outcome Gone = new(Kind.Gone);
        public static readonly Outcome Unchanged = new(Kind.Unchanged);
        public static Outcome Updated(PinMapSnapshot s, bool busy) => new(Kind.Updated, s, busy);
    }

    private void Finish(Job job, Outcome outcome)
    {
        PinMapSnapshot? changed = null;
        bool retry = false, retryBusy = false, again;
        lock (_lock)
        {
            _running = false;
            if (_connection() == job.Connection)
            {
                switch (outcome.Kind)
                {
                    case Kind.Updated:
                        if (!outcome.Snapshot!.Equals(_snapshot)) changed = _snapshot = outcome.Snapshot;
                        _transientRetries = 0;
                        if (outcome.Busy)
                        {
                            if (++_busyRetries <= BusyRetryLimit) { retry = true; retryBusy = true; }
                        }
                        else _busyRetries = 0;
                        break;
                    case Kind.Deferred:
                        // Bounded: a lock held for long would otherwise post the
                        // lock notice every two seconds. The next 0x11 retries.
                        if (++_transientRetries <= TransientRetryLimit) retry = true;
                        break;
                }
            }
            again = _again;
            _again = false;
            if (retry && _retryScheduled) retry = false;
            if (retry) _retryScheduled = true;
        }
        if (changed != null) Changed?.Invoke(this, changed);
        if (retry)
        {
            _ = Task.Delay(retryBusy ? BusyRetryDelay : TransientRetryDelay).ContinueWith(_ =>
            {
                lock (_lock) _retryScheduled = false;
                RequestRefresh(force: true);
            }, TaskScheduler.Default);
        }
        if (again) RequestRefresh();
    }

    /// <summary>Statuses that end a sweep early and keep the cached data.</summary>
    private static bool IsTransient(LinkStatus s) =>
        s is LinkStatus.Locked or LinkStatus.Timeout or LinkStatus.RateLimited or LinkStatus.Busy;

    private Outcome Run(Job job)
    {
        var snap = job.Previous;
        for (int rerun = 0; ; rerun++)
        {
            if (_connection() != job.Connection) return Outcome.Unchanged;

            // 1. Generation, GPIO set and substitutions.
            var status = _read(VC.SYS.PIN_STATE, 0, PinStateReply.Size, out var data);
            PinStateReply state;
            switch (status)
            {
                case LinkStatus.Ok:
                    if (PinStateReply.Decode(data) is not { } s) return Outcome.Deferred;
                    state = s;
                    break;
                case LinkStatus.VcUnknown or LinkStatus.VcDirection:
                    return Outcome.Updated(new PinMapSnapshot { Support = PinMapSupport.Absent }, busy: false);
                case LinkStatus.Denied:
                    return Outcome.Updated(new PinMapSnapshot { Support = PinMapSupport.Denied }, busy: false);
                case LinkStatus.NoDevice:
                    return Outcome.Gone;
                default:
                    if (IsTransient(status)) return Outcome.Deferred;
                    // Often passing (a Link board whose protocol isn't known yet,
                    // a one-off STALL), so try once more shortly.
                    return Outcome.Updated(new PinMapSnapshot { Support = PinMapSupport.Failed }, busy: true);
            }

            bool moved = job.Force || rerun > 0 || snap.PinGeneration != state.Generation;
            bool needSweep = job.Sweep && (moved || snap.SweptGeneration != state.Generation);
            bool needCs = job.CsSlots.Length > 0
                && (moved || job.CsSlots.Any(slot => job.Shape.CsTypeList.Any(t => !snap.Cs.ContainsKey(new CsAvailKey(slot, t)))));
            if (!moved && !needSweep && !needCs && snap.Support == PinMapSupport.Supported) return Outcome.Unchanged;

            bool busy = false, mismatch = false;
            var claims = snap.Claims;
            var avail = snap.Avail;
            var cs = moved ? new Dictionary<CsAvailKey, PinAvailability>() : new Dictionary<CsAvailKey, PinAvailability>(snap.Cs);
            uint? swept = snap.SweptGeneration;

            // 2. Owners. BUSY while a Control Surfaces revert holds two sets of
            // bindings: keep the old list and retry rather than fail.
            if (moved || claims.Count == 0)
            {
                status = _read(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out data);
                if (status == LinkStatus.Ok)
                {
                    if (PinClaimsReply.Decode(data) is { } r)
                    {
                        claims = r.Claims;
                        if (r.Generation != state.Generation) mismatch = true;
                    }
                }
                else if (status == LinkStatus.VcBusy) busy = true;
                else if (status == LinkStatus.NoDevice) return Outcome.Gone;
                else if (IsTransient(status)) return Outcome.Deferred;
            }

            // 3. Availability, only while watched.
            if (needSweep)
            {
                var fresh = new Dictionary<PinAvailKey, PinAvailability>();
                foreach (var key in job.Shape.Keys)
                {
                    status = _read(key.Command, key.Address, PinAvailability.MaxReplySize, out data);
                    if (status == LinkStatus.Ok)
                    {
                        if (PinAvailability.Decode(data) is not { } a) continue;
                        if (a.Status == PinAvailability.StatusBusy) busy = true;
                        if (a.Generation != state.Generation) mismatch = true;
                        fresh[key] = a;
                    }
                    else if (status == LinkStatus.NoDevice) return Outcome.Gone;
                    else if (IsTransient(status)) return Outcome.Deferred;
                    // A command or address this build lacks is simply absent.
                }
                avail = fresh;
                swept = state.Generation;
            }
            else if (moved)
            {
                // Stale answers must not outlive the generation they describe.
                avail = new Dictionary<PinAvailKey, PinAvailability>();
                swept = null;
            }

            // 4. Control Surfaces: every offered type of each watched slot.
            foreach (var slot in job.CsSlots)
            {
                foreach (var type in job.Shape.CsTypeList)
                {
                    status = _read(VC.CS.BINDING_PIN_AVAIL, (ushort)(type << 8 | slot), PinAvailability.CsReplySize, out data);
                    if (status == LinkStatus.Ok)
                    {
                        if (PinAvailability.DecodeCs(data) is not { } a) continue;
                        if (a.Status == CsStatus.Busy) busy = true;
                        if (a.Generation != state.Generation) mismatch = true;
                        cs[new CsAvailKey(slot, type)] = a;
                    }
                    else if (status == LinkStatus.NoDevice) return Outcome.Gone;
                    else if (IsTransient(status)) return Outcome.Deferred;
                }
            }

            snap = new PinMapSnapshot
            {
                Support = PinMapSupport.Supported, State = state, Claims = claims,
                Avail = avail, Cs = cs, SweptGeneration = swept,
            };

            // The map moved mid-sweep: read it all again so one snapshot never
            // mixes two generations.
            if (mismatch)
            {
                snap = snap with { SweptGeneration = null };
                if (rerun < MaxReruns) continue;
                // Still moving: publish what there is, marked stale, and retry.
                return Outcome.Updated(snap, busy: true);
            }
            return Outcome.Updated(snap, busy);
        }
    }
}
