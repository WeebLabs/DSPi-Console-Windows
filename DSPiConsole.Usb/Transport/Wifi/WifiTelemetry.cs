using System.Buffers.Binary;
using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// Telemetry push over Wi-Fi: one RADIO.TELEMETRY subscription per held link,
/// and a cache of the latest push that answers the display polls it covers.
/// Each section is byte for byte the GET reply it replaces, so the pollers and
/// their decoders run unchanged. When pushes stop for
/// <see cref="UdpControlTuning.TelemetryStallAfter"/> the cache stops
/// answering (the reads go back to polling) and the subscription is tried
/// again after a backoff. Wire format and lifetime: firmware
/// current_architecture.md "Telemetry push". Port of the macOS Console's WiFiTelemetry.
/// </summary>
public sealed class WifiTelemetry : IDisposable
{
    /// <summary>One display read: a command and its wValue (the channel for RTA_BANDS).</summary>
    public readonly record struct Key(VendorCommand Command, ushort Value);

    /// <summary>Section id per command, as the firmware numbers them (CW_TS_*).</summary>
    public static readonly IReadOnlyDictionary<VendorCommand, byte> SectionOf = new Dictionary<VendorCommand, byte>
    {
        [VC.MEAS.LEVELS] = 1, [VC.MEAS.RTA_BANDS] = 2, [VC.MEAS.RTA_STATUS] = 3, [VC.DYN.LIMITER_METERS] = 4,
        [VC.FX.SUBHARM_METER] = 5, [VC.FX.UPMIX_STATUS] = 6, [VC.SYS.SYSTEM_STATUS] = 7, [VC.MEAS.SIGGEN_STATUS] = 8,
    };
    public static readonly IReadOnlyDictionary<byte, VendorCommand> CommandOf = SectionOf.ToDictionary(p => p.Value, p => p.Key);
    /// <summary>Status reads polled at 0.3 s or slower ride the slow divider.</summary>
    public const ushort SlowSections = 1 << 3 | 1 << 7 | 1 << 8;
    public const byte RtaSection = 2;
    public const byte RtaStatusSection = 3;
    /// <summary>CTRL_WIRE_TELEM_GET_LEN.</summary>
    public const int StateLength = 24;

    /// <summary>The RADIO.TELEMETRY SET payload, 10 bytes.</summary>
    public readonly record struct Subscription(ushort IntervalMs, ushort SectionMask, ushort RtaChannelMask, ushort SlowMask, byte SlowDivider)
    {
        public static readonly Subscription Off = default;
        public const int Length = 10;

        public byte[] Encode()
        {
            var d = new byte[Length];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0), IntervalMs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), SectionMask);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), RtaChannelMask);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), SlowMask);
            d[8] = SlowDivider;
            return d;
        }
    }

    /// <summary>Within one epoch the sequence only moves forward; a repeat or a
    /// step back is a duplicate or a late datagram. u16 wrap aware.</summary>
    public struct Sequencer
    {
        private ushort? _last;

        public void Reset() => _last = null;

        /// <summary>The device's next sequence (GET bytes 12-13) is behind what
        /// was taken: it restarted at 0 under an epoch value that happens to match.</summary>
        public readonly bool Restarted(ushort deviceNext) =>
            _last is { } l && (short)(ushort)(deviceNext - l) < 0;

        public bool Accept(ushort seq)
        {
            if (_last is { } l && (short)(ushort)(seq - l) <= 0) return false;
            _last = seq;
            return true;
        }
    }

    public enum EpochKind
    {
        /// <summary>No subscription of ours: every push is dropped.</summary>
        None,
        /// <summary>A new subscription's SET is unanswered: anything arriving is older.</summary>
        AwaitingReply,
        /// <summary>Answered: the first push names the epoch, which the GET that follows confirms or corrects.</summary>
        AwaitingFirst,
        Known,
    }

    public sealed record Stats
    {
        public int Pushes { get; init; }
        /// <summary>Duplicate or out-of-order datagrams dropped within the epoch.</summary>
        public int Stale { get; init; }
        /// <summary>Datagrams of another epoch (an earlier subscription) dropped.</summary>
        public int OtherEpoch { get; init; }
        public int EpochCorrections { get; init; }
        /// <summary>Display polls answered from a push instead of the network.</summary>
        public int Served { get; init; }
        public int Subscribes { get; init; }
        public int Unsubscribes { get; init; }
        public int Failures { get; init; }
        /// <summary>Subscriptions that went quiet and fell back to polling.</summary>
        public int Stalls { get; init; }
    }

    private sealed class Demand { public TimeSpan Last; public TimeSpan? Period; }
    private sealed record Entry(byte[] Payload, TimeSpan At);

    private readonly UdpControlLink _engine;
    private readonly UdpControlTuning _tuning;
    private readonly IWifiClock _clock;
    private readonly Func<ulong> _generation;
    private readonly object _lock = new();

    private readonly Dictionary<Key, Demand> _demand = new();
    private readonly Dictionary<Key, Entry> _cache = new();
    private Sequencer _sequencer;
    private EpochKind _epochKind = EpochKind.None;
    private byte _epoch;
    /// <summary>The last part 0 taken, to tell whether a refresh carried any band frame.</summary>
    private (ushort Seq, bool HadBands)? _lastPart0;
    private TimeSpan? _lastPush;
    private ulong? _gen;
    /// <summary>RADIO.TELEMETRY in the board's SYS.PAGE_COMMANDS; null until read.</summary>
    private bool? _supported;
    private bool _busy;
    /// <summary>What the device holds for us as far as we know; null means nothing.</summary>
    private Subscription? _active;
    private TimeSpan? _subscribedAt;
    private TimeSpan? _lastSetAt;
    private int _failures;
    private TimeSpan _retryAt = TimeSpan.MinValue;
    private IDisposable? _timer;
    private bool _disposed;
    private int _pushes, _stale, _otherEpoch, _corrections, _served, _subscribes, _unsubscribes, _failCount, _stalls;

    public WifiTelemetry(UdpControlLink engine, Func<ulong> generation, IWifiClock? clock = null)
    {
        _engine = engine;
        _tuning = engine.Tuning;
        _generation = generation;
        _clock = clock ?? SystemWifiClock.Instance;
    }

    public Stats Counters
    {
        get
        {
            lock (_lock)
                return new Stats
                {
                    Pushes = _pushes, Stale = _stale, OtherEpoch = _otherEpoch, EpochCorrections = _corrections,
                    Served = _served, Subscribes = _subscribes, Unsubscribes = _unsubscribes, Failures = _failCount, Stalls = _stalls,
                };
        }
    }

    public Subscription? Active { get { lock (_lock) return _active; } }
    public EpochKind EpochState { get { lock (_lock) return _epochKind; } }
    public byte Epoch { get { lock (_lock) return _epoch; } }

    /// <summary>Pushes are arriving for the current subscription.</summary>
    public bool IsFlowing
    {
        get
        {
            if (!_engine.HoldsControl) return false;
            lock (_lock) return LiveLocked(_clock.Now);
        }
    }

    // ── Display polls ──

    /// <summary>The latest pushed reply for a display poll, or null to poll the
    /// device. Every call counts as demand, so the subscription follows what is read.</summary>
    public byte[]? Serve(VendorCommand command, ushort value, ushort length)
    {
        if (!_tuning.TelemetryEnabled || !SectionOf.TryGetValue(command, out var section)) return null;
        if (section == RtaSection && value >= 16) return null;
        var key = new Key(command, value);
        var now = _clock.Now;
        // A displaced or released link never answers from what it was sent before.
        bool holding = _engine.HoldsControl;
        byte[]? payload = null;
        bool isNew;
        lock (_lock)
        {
            if (_disposed) return null;
            _demand.TryGetValue(key, out var before);
            _demand[key] = new Demand { Last = now, Period = before != null ? now - before.Last : null };
            isNew = before == null || !WantedLocked(before, now);
            if (holding && LiveLocked(now) && _cache.TryGetValue(key, out var e) && now - e.At < MaxAge(section))
            {
                _served++;
                payload = length > 0 && e.Payload.Length > length ? e.Payload[..length] : e.Payload;
            }
        }
        if (isNew) Kick();
        return payload;
    }

    private bool LiveLocked(TimeSpan now) =>
        _active != null && _lastPush is { } p && now - p < _tuning.TelemetryStallAfter;

    private TimeSpan MaxAge(byte section)
    {
        bool slow = (SlowSections & (1 << section)) != 0;
        return _tuning.TelemetryStallAfter + (slow ? _tuning.TelemetryInterval * _tuning.TelemetrySlowDivider : TimeSpan.Zero);
    }

    /// <summary>A read keeps its section wanted for three of its periods, at least 1 s.</summary>
    private static bool WantedLocked(Demand d, TimeSpan now)
    {
        double period = d.Period?.TotalSeconds ?? 1;
        var window = TimeSpan.FromSeconds(Math.Max(1.0, Math.Min(10, 3 * period)));
        return now - d.Last < window;
    }

    // ── Pushes ──

    /// <summary>A push from the engine.</summary>
    public void Receive(WifiTelemetryPacket t)
    {
        if (!_tuning.TelemetryEnabled) return;
        var now = _clock.Now;
        lock (_lock)
        {
            switch (_epochKind)
            {
                case EpochKind.None:
                case EpochKind.AwaitingReply:
                    _otherEpoch++;
                    return;
                case EpochKind.AwaitingFirst:
                    _epochKind = EpochKind.Known;
                    _epoch = t.Epoch;
                    _sequencer.Reset();
                    _lastPart0 = null;
                    break;
                case EpochKind.Known:
                    if (t.Epoch != _epoch) { _otherEpoch++; return; }
                    break;
            }
            if (!_sequencer.Accept(t.Seq)) { _stale++; return; }
            _pushes++;
            _lastPush = now;
            _failures = 0;
            bool hasBands = false, hasStatus = false;
            foreach (var s in t.Sections)
            {
                if (!CommandOf.TryGetValue(s.Id, out var command)) continue;
                ushort value = 0;
                if (s.Id == RtaSection)
                {
                    // An RtaBandFrame names its channel in byte 1.
                    if (s.Payload.Length < 2) continue;
                    value = s.Payload[1];
                    hasBands = true;
                }
                if (s.Id == RtaStatusSection) hasStatus = true;
                _cache[new Key(command, value)] = new Entry(s.Payload, now);
            }
            NoteAnalyserLocked(t, hasBands, hasStatus);
        }
    }

    /// <summary>The device leaves section 2 out while the analyser is idle, so
    /// a band read must reach the device as a GET, which arms it exactly as
    /// polling did. Section 3 follows every section 2 of its refresh, so a
    /// refresh that reaches it with no band frame says idle: the band copies go at once.</summary>
    private void NoteAnalyserLocked(WifiTelemetryPacket t, bool hasBands, bool hasStatus)
    {
        if (t.Part == 0) _lastPart0 = (t.Seq, hasBands);
        if (!hasStatus || _active is not { } a || (a.SectionMask & (1 << RtaSection)) == 0) return;
        bool bands = hasBands;
        if (t.Part == 1)
        {
            // Without its part 0 the refresh is not known whole.
            if (_lastPart0 is not { } p0 || p0.Seq != (ushort)(t.Seq - 1)) return;
            bands = bands || p0.HadBands;
        }
        if (!bands)
            foreach (var k in _cache.Keys.Where(k => k.Command == VC.MEAS.RTA_BANDS).ToList()) _cache.Remove(k);
    }

    /// <summary>The device counts us as a new holder, which starts unsubscribed.</summary>
    public void Claimed()
    {
        lock (_lock) ForgetSubscriptionLocked();
        Kick();
    }

    /// <summary>The link stopped: nothing is subscribed and nothing cached.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            ForgetSubscriptionLocked();
            _demand.Clear();
            _supported = null;
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void ForgetSubscriptionLocked()
    {
        _active = null;
        _subscribedAt = null;
        _lastPush = null;
        _cache.Clear();
        _sequencer.Reset();
        _epochKind = EpochKind.None;
        _lastPart0 = null;
        _failures = 0;
        _retryAt = TimeSpan.MinValue;
    }

    // ── Subscription ──

    /// <summary>False in tests: nothing evaluates unless <see cref="Evaluate"/> is called.</summary>
    internal bool AutoEvaluate { get; set; } = true;

    private void Kick()
    {
        if (!AutoEvaluate) return;
        lock (_lock)
        {
            if (_disposed || _timer != null) return;
            ScheduleLocked();
        }
        _ = Task.Run(Evaluate);
    }

    private void ScheduleLocked()
    {
        _timer = _clock.Schedule(_tuning.TelemetryEvaluateInterval, () =>
        {
            lock (_lock)
            {
                if (_disposed || _timer == null) return;
                ScheduleLocked();
            }
            Evaluate();
        });
    }

    private enum ActionKind { None, ReadCapability, Send }

    /// <summary>Compares what the display reads with what is subscribed, and acts. Tests call it directly.</summary>
    internal void Evaluate()
    {
        var now = _clock.Now;
        ulong g = _generation();
        bool holding = _engine.IsRunning && _engine.HoldsControl && _engine.AccessProblem == null;
        ActionKind action = ActionKind.None;
        Subscription sub = default;
        bool fresh = false;
        lock (_lock)
        {
            if (_disposed) return;
            if (_gen != g)
            {
                _gen = g;
                ForgetSubscriptionLocked();
                _supported = null;
            }
            foreach (var k in _demand.Where(p => !WantedLocked(p.Value, now)).Select(p => p.Key).ToList()) _demand.Remove(k);
            if (!holding)
            {
                // Any holder change already ended it on the device.
                if (_active != null) ForgetSubscriptionLocked();
                return;
            }
            if (_busy || _supported == false || now < _retryAt) return;
            var want = DesiredLocked();
            if (want == null)
            {
                if (_active == null) return;
                _busy = true;
                action = ActionKind.Send;
                sub = Subscription.Off;
            }
            else if (_supported != true)
            {
                _busy = true;
                action = ActionKind.ReadCapability;
            }
            else if (_active == null || _active != want)
            {
                _busy = true;
                action = ActionKind.Send;
                sub = want.Value;
                fresh = _active == null;
            }
            else
            {
                var quietSince = Max(_lastPush, _subscribedAt) ?? now;
                if (now - quietSince >= _tuning.TelemetryStallAfter)
                {
                    _stalls++;
                    BackOffLocked(now);
                    _active = null;
                    return;
                }
                if (_lastSetAt is not { } set || now - set >= _tuning.TelemetryKeepalive)
                {
                    _busy = true;
                    action = ActionKind.Send;
                    sub = want.Value;
                }
            }
            // A new subscription starts a new epoch; nothing is taken until it is answered.
            if (action == ActionKind.Send && fresh) _epochKind = EpochKind.AwaitingReply;
        }
        if (action == ActionKind.ReadCapability) ReadCapability();
        else if (action == ActionKind.Send) SendSubscription(sub);
    }

    private static TimeSpan? Max(TimeSpan? a, TimeSpan? b) =>
        a is { } x && b is { } y ? (x > y ? x : y) : a ?? b;

    /// <summary>The sections and channels read lately, null when none.</summary>
    private Subscription? DesiredLocked()
    {
        ushort mask = 0, rta = 0;
        foreach (var key in _demand.Keys)
        {
            if (!SectionOf.TryGetValue(key.Command, out var s)) continue;
            mask |= (ushort)(1 << s);
            if (s == RtaSection) rta |= (ushort)(1 << key.Value);
        }
        if (mask == 0) return null;
        ushort slow = (ushort)(mask & SlowSections);
        var ms = (ushort)Math.Max(33, Math.Min(5000, Math.Round(_tuning.TelemetryInterval.TotalMilliseconds)));
        return new Subscription(ms, mask, rta, slow, slow == 0 ? (byte)0 : _tuning.TelemetrySlowDivider);
    }

    private void BackOffLocked(TimeSpan now)
    {
        var steps = _tuning.TelemetryRetryBackoff;
        var wait = steps.Count == 0 ? TimeSpan.FromSeconds(1) : steps[Math.Min(_failures, steps.Count - 1)];
        _failures++;
        _retryAt = now + wait;
    }

    private void ReadCapability()
    {
        var cmd = VC.SYS.PAGE_COMMANDS;
        byte page = VC.RADIO.TELEMETRY.Page;
        _engine.Send(WifiPacketType.Get, cmd.Number, page, WifiWire.WireIndex(cmd.WIndex(0)), VendorCommandSet.BitmapLength,
            completion: result =>
            {
                bool again;
                lock (_lock)
                {
                    _busy = false;
                    if (result.Reply is { Status: 0 } r)
                    {
                        var set = VendorCommandSet.From(new[] { (page, (byte)0, (byte[]?)r.Payload) });
                        _supported = set.Lookup(VC.RADIO.TELEMETRY, get: false) ?? false;
                    }
                    else if (result.Reply is { } bad && WifiWire.LinkStatusOf(bad.Status) is LinkStatus.VcAddress or LinkStatus.VcUnknown)
                    {
                        _supported = false;
                    }
                    else
                    {
                        BackOffLocked(_clock.Now);
                    }
                    again = _supported == true;
                }
                if (again && AutoEvaluate) _ = Task.Run(Evaluate);
            });
    }

    private void SendSubscription(Subscription sub)
    {
        var cmd = VC.RADIO.TELEMETRY;
        var payload = sub.Encode();
        _engine.Send(WifiPacketType.Set, cmd.Number, 0, WifiWire.WireIndex(cmd.WIndex(0)), (ushort)payload.Length, payload,
            completion: result =>
            {
                var now = _clock.Now;
                bool readEpoch = false;
                lock (_lock)
                {
                    _busy = false;
                    _lastSetAt = now;
                    var status = result.Reply is { } r ? WifiWire.LinkStatusOf(r.Status) : result.Failure;
                    switch (status)
                    {
                        case LinkStatus.Ok:
                            if (sub == Subscription.Off)
                            {
                                _active = null;
                                _epochKind = EpochKind.None;
                                _unsubscribes++;
                                return;
                            }
                            if (_active == null) _subscribedAt = now;
                            _active = sub;
                            _subscribes++;
                            if (_epochKind == EpochKind.AwaitingReply) _epochKind = EpochKind.AwaitingFirst;
                            readEpoch = true;
                            break;
                        case LinkStatus.VcUnknown or LinkStatus.VcDirection or LinkStatus.VcAddress
                            or LinkStatus.VcBlocked or LinkStatus.Unsupported:
                            // This board cannot push to us: poll for the rest of the connection.
                            _supported = false;
                            _active = null;
                            break;
                        default:
                            _failCount++;
                            // A lost unsubscribe is retried; a lost subscribe starts over.
                            if (sub != Subscription.Off) _active = null;
                            BackOffLocked(now);
                            break;
                    }
                }
                if (readEpoch) ReadEpoch();
            });
    }

    /// <summary>After every subscribing SET: the GET's epoch (byte 11) is the
    /// device's own word. It also catches a subscription the device restarted
    /// unseen, such as a keepalive SET that met a rebooted device.</summary>
    private void ReadEpoch()
    {
        var cmd = VC.RADIO.TELEMETRY;
        _engine.Send(WifiPacketType.Get, cmd.Number, 0, WifiWire.WireIndex(cmd.WIndex(0)), StateLength, completion: result =>
        {
            if (result.Reply is not { Status: 0 } r || r.Payload.Length < 12) return;
            var b = r.Payload;
            byte flags = b[0], e = b[11];
            ushort? next = b.Length >= 14 ? (ushort)(b[12] | b[13] << 8) : null;
            lock (_lock)
            {
                if (_active == null) return;
                if ((flags & 1) == 0)
                {
                    // Ended between the SET and this read: subscribe again.
                    ForgetSubscriptionLocked();
                    return;
                }
                bool known = _epochKind == EpochKind.Known && _epoch == e;
                if (!known || (next is { } n && _sequencer.Restarted(n)))
                {
                    if (_epochKind == EpochKind.Known) _corrections++;
                    _epochKind = EpochKind.Known;
                    _epoch = e;
                    _sequencer.Reset();
                    _lastPart0 = null;
                    _cache.Clear();
                }
            }
        });
    }
}
