using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>Timings of one link. Defaults are <see cref="WifiTuning"/>; tests shrink them.</summary>
public sealed record UdpControlTuning
{
    /// <summary>Waits before each resend of a reliable request; its count is the sends.</summary>
    public IReadOnlyList<TimeSpan> ResendSchedule { get; init; } = WifiTuning.ResendSchedule;
    /// <summary>How long a disposable poll waits for its one reply.</summary>
    public TimeSpan PollDeadline { get; init; } = WifiTuning.PollDeadline;
    public TimeSpan HelloInterval { get; init; } = WifiTuning.HelloInterval;
    public TimeSpan DegradedAfter { get; init; } = WifiTuning.DegradedAfter;
    public TimeSpan OfflineAfter { get; init; } = WifiTuning.OfflineAfter;
    /// <summary>Silence after which the next request is preceded by HELLO (device lapse: 10 s).</summary>
    public TimeSpan ReclaimAfter { get; init; } = WifiTuning.ReclaimAfter;
    public TimeSpan ReliableBudget => ResendSchedule.Aggregate(TimeSpan.Zero, (a, b) => a + b);
    /// <summary>How often liveness is re-evaluated from the last reply's age.</summary>
    public TimeSpan LivenessCheckInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>Pause and window for a bulk chunk the device answered busy.</summary>
    public TimeSpan BusyRetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan BusyRetryWindow { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>False keeps every display read a poll (no telemetry subscription).</summary>
    public bool TelemetryEnabled { get; init; } = true;
    public TimeSpan TelemetryInterval { get; init; } = WifiTuning.TelemetryInterval;
    public byte TelemetrySlowDivider { get; init; } = WifiTuning.TelemetrySlowDivider;
    public TimeSpan TelemetryStallAfter { get; init; } = WifiTuning.TelemetryStallAfter;
    public TimeSpan TelemetryKeepalive { get; init; } = WifiTuning.TelemetryKeepalive;
    public IReadOnlyList<TimeSpan> TelemetryRetryBackoff { get; init; } = WifiTuning.TelemetryRetryBackoff;
    /// <summary>How often the subscription is compared with what the display reads.</summary>
    public TimeSpan TelemetryEvaluateInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The largest bulk piece either way.</summary>
    public int ChunkSize { get; init; } = WifiTuning.ChunkSize;

    // ── Bluetooth (Ble/BleTuning) ──

    /// <summary>The carrier is a Bluetooth connection: one request on the air at
    /// a time, polls included; nothing is sent before it is up; and a drop is
    /// known at once and waits for the next connect.</summary>
    public bool OverBluetooth { get; init; }
    /// <summary>How long the carrier may take to open.</summary>
    public TimeSpan ConnectTimeout { get; init; }
    /// <summary>A display poll repeated sooner than this is answered from the last reply.</summary>
    public TimeSpan PollFloor { get; init; }
    /// <summary>With one request at a time: after an answer polls wait this
    /// long, so the caller's next write (queued a moment later) goes first. A
    /// poll that has waited <see cref="PollDeadline"/> goes ahead of the
    /// writes, so the meters still move during a drag.</summary>
    public TimeSpan PollHold { get; init; }
}

/// <summary>How a request is delivered.</summary>
public enum UdpDelivery
{
    /// <summary>Resent on the same seq until answered or the schedule runs out.
    /// SETs stay one at a time on this lane: the device keeps one SET dedupe record.</summary>
    Reliable,
    /// <summary>A display poll (GET only): sent once, dropped silently after the
    /// poll deadline. Its own lane, so it never waits behind a reliable resend.</summary>
    Disposable,
}

/// <summary>One answered request. <see cref="Status"/> is the raw wire status.</summary>
public sealed record UdpControlReply(byte Status, byte[] Payload, int Sends);

/// <summary>A reply, or why there is none (TIMEOUT, NO_DEVICE).</summary>
public readonly record struct UdpControlResult(UdpControlReply? Reply, LinkStatus Failure)
{
    public static UdpControlResult Of(UdpControlReply reply) => new(reply, LinkStatus.Ok);
    public static UdpControlResult Fail(LinkStatus status) => new(null, status);
    public bool HasReply => Reply != null;
}

/// <summary>
/// The datagram engine for one device's control port, over Wi-Fi or Bluetooth
/// (<see cref="IControlCarrier"/>): a reliable lane (one
/// request in flight, resends on the same seq at 150/300/600/1200 ms) and a
/// disposable lane for display polls (one send, 200 ms deadline, never resent),
/// access refusals, notification, control-taken and telemetry datagrams,
/// liveness, and this PC's claim on the device's one network controller
/// (HELLO with identity, the take flag, BYE). The device side is the
/// firmware's radio/ctrl_wire.c. Over Bluetooth the lanes share one request in
/// flight, with longer waits. Port of the macOS Console's UDPControlLink.
///
/// All state changes run under one lock; sends and completions are collected
/// while it is held and run after it is released, in order, so a completion
/// may call back in. Events and the notification, telemetry and claim
/// handlers are posted to a serial queue instead (<see cref="WifiEventQueue"/>):
/// never run on the socket's receive thread, so a handler may block on a
/// request whose reply that thread has to deliver.
/// </summary>
public sealed class UdpControlLink : IDisposable
{
    /// <summary>Empty over Bluetooth.</summary>
    public string Host { get; }
    public ushort Port { get; }
    public UdpControlTuning Tuning { get; }

    private readonly object _gate = new();
    private readonly IWifiClock _clock;
    private readonly Func<IControlCarrier> _makeCarrier;
    /// <summary>Null: a client from before the one-controller rule (no HELLO first).</summary>
    private readonly WifiClientIdentity? _identity;
    // Memory only: never logged or persisted.
    private byte[] _token;

    /// <summary>Events of any other carrier are ignored.</summary>
    private IControlCarrier? _carrier;
    private bool _carrierOpen;
    /// <summary>The Bluetooth connection failed or dropped: everything is
    /// refused until <see cref="Start"/> is asked to try again.</summary>
    private bool _carrierDown;
    private TimeSpan _carrierRetryAt;
    /// <summary>The last carrier's close. A new Bluetooth connection waits for
    /// it: a BYE still on its way would end the new one's claim.</summary>
    private volatile Task _closing = Task.CompletedTask;
    private bool _running;
    private bool _paused;
    private TaskCompletionSource? _drained;
    private ushort _seq;
    /// <summary>The next request goes after a HELLO: a fresh carrier is a new client to the device.</summary>
    private bool _helloDue = true;
    /// <summary>The next HELLO carries the take flag (a person pressed Take Control).</summary>
    private bool _takeNext;
    /// <summary>Held control since the last connect or take: IN_USE then means displaced.</summary>
    private bool _everHeld;
    private bool _holding;
    /// <summary>When a HELLO last met DISABLED: no guard HELLO goes out again
    /// until <see cref="UdpControlTuning.HelloInterval"/> has passed, and the
    /// requests that would need one fail at once.</summary>
    private TimeSpan? _disabledHelloAt;
    private readonly WifiEventQueue _events;

    private readonly List<Pending> _queue = new();
    private InFlight? _inFlight;
    private IDisposable? _resendTimer;
    private readonly List<Pending> _polls = new();
    private InFlight? _pollInFlight;
    private IDisposable? _pollTimer;
    private TimeSpan _pollHoldUntil;
    private IDisposable? _pollHoldTimer;
    private IDisposable? _livenessTimer;

    private TimeSpan? _lastReply;
    /// <summary>Pushes prove the device alive for liveness, but are not replies:
    /// the device lapses a holder that sends no requests, so HELLO timing ignores them.</summary>
    private TimeSpan? _lastPush;
    private TimeSpan _startedAt;
    private WifiLiveness _liveness = WifiLiveness.Idle;
    private WifiAccessProblem? _access;
    private int _sent, _droppedPolls, _stale;

    private sealed class Pending
    {
        public WifiPacketType Type;
        public byte BRequest;
        public ushort WValue, WIndex, WLength;
        public byte[] Payload = Array.Empty<byte>();
        public Action<UdpControlResult> Completion = _ => { };
        /// <summary>A HELLO put ahead of a request; its failure fails that request.</summary>
        public bool GuardHello;
        public UdpDelivery Delivery = UdpDelivery.Reliable;
        /// <summary>A HELLO sent when the device may not count us as holder (see <see cref="OnClaim"/>).</summary>
        public bool Claims;
        /// <summary>A HELLO that carried the take flag.</summary>
        public bool Take;
        public TimeSpan QueuedAt;
    }

    private sealed class InFlight
    {
        public required Pending Pending;
        public ushort Seq;
        public required byte[] Datagram;
        public int Sends;
    }

    /// <summary>Sends and completions gathered under the lock and run after it,
    /// in order; events gathered the same way and posted to the event queue.</summary>
    private sealed class Outbox
    {
        private readonly List<Action> _actions = new();
        private readonly List<Action> _events = new();
        public void Send(IControlCarrier carrier, byte[] datagram) => _actions.Add(() => carrier.Send(datagram));
        /// <summary>A completion: runs on the flushing thread. It must not block.</summary>
        public void Call(Action action) => _actions.Add(action);
        /// <summary>An event or handler: runs on the event queue, in order.</summary>
        public void Raise(Action action) => _events.Add(action);
        public void Flush(WifiEventQueue events)
        {
            foreach (var a in _actions)
            {
                try { a(); }
                catch (Exception ex) { LinkLog.Write($"link: callback threw {ex.GetType().Name}: {ex.Message}"); }
            }
            foreach (var e in _events) events.Post(e);
        }
    }

    public UdpControlLink(string host, ushort port, byte[]? token, WifiClientIdentity? identity = null,
        UdpControlTuning? tuning = null, WifiSocketFactory? socketFactory = null, IWifiClock? clock = null)
        : this(() => new UdpCarrier(host, port, socketFactory ?? UdpWifiSocket.Create, clock?.RunsEventsInline == true),
            token, identity, tuning, clock)
    {
        Host = host;
        Port = port;
    }

    /// <param name="makeCarrier">A fresh carrier to the device, not yet opened.</param>
    public UdpControlLink(Func<IControlCarrier> makeCarrier, byte[]? token, WifiClientIdentity? identity = null,
        UdpControlTuning? tuning = null, IWifiClock? clock = null)
    {
        Host = "";
        _makeCarrier = makeCarrier;
        _token = token ?? Array.Empty<byte>();
        _identity = identity;
        Tuning = tuning ?? new UdpControlTuning();
        _clock = clock ?? SystemWifiClock.Instance;
        _events = new WifiEventQueue(_clock.RunsEventsInline);
        // A random start keeps a seq from an earlier run from reading as a resend.
        _seq = (ushort)Random.Shared.Next(0, 0x10000);
    }

    // ── Observers ──

    /// <summary>v2 notification packets, while this PC holds control.</summary>
    public Action<byte[]>? OnNotification { get; set; }
    /// <summary>Telemetry pushes, only while this PC holds control.</summary>
    public Action<WifiTelemetryPacket>? OnTelemetry { get; set; }
    /// <summary>A HELLO that may have changed the holder was answered OK
    /// (connect, reclaim, take, or one after a silence). The device then has
    /// no telemetry subscription for us.</summary>
    public Action? OnClaim { get; set; }

    public event EventHandler<WifiLiveness>? LivenessChanged;
    public event EventHandler<WifiAccessProblem?>? AccessProblemChanged;

    public WifiLiveness Liveness { get { lock (_gate) return _liveness; } }
    public WifiAccessProblem? AccessProblem { get { lock (_gate) return _access; } }
    /// <summary>Datagrams put on the wire since creation, resends included.</summary>
    public int DatagramsSent { get { lock (_gate) return _sent; } }
    /// <summary>Disposable polls that met their deadline unanswered.</summary>
    public int PollsDropped { get { lock (_gate) return _droppedPolls; } }
    /// <summary>Replies whose seq matched nothing in flight (late, duplicate or stray).</summary>
    public int StaleReplies { get { lock (_gate) return _stale; } }
    public TimeSpan? TimeSinceLastReply { get { lock (_gate) return _lastReply is { } t ? _clock.Now - t : null; } }
    public bool IsRunning { get { lock (_gate) return _running; } }
    /// <summary>Connected or connecting: false once stopped, or over Bluetooth once the connection dropped.</summary>
    public bool HasCarrier { get { lock (_gate) return _running && !_carrierDown; } }
    /// <summary>True once a HELLO was answered OK, until BYE, a stop or a displacement.</summary>
    public bool HoldsControl { get { lock (_gate) return _holding; } }
    /// <summary>The token in use is empty or all zero: open mode.</summary>
    public bool IsOpenMode { get { lock (_gate) return _token.All(b => b == 0); } }

    private void Run(Action<Outbox> body)
    {
        var o = new Outbox();
        lock (_gate) body(o);
        o.Flush(_events);
    }

    private T Run<T>(Func<Outbox, T> body)
    {
        var o = new Outbox();
        T result;
        lock (_gate) result = body(o);
        o.Flush(_events);
        return result;
    }

    // ── Lifecycle ──

    /// <summary>Opens the carrier. True when it was not already running.
    /// <paramref name="again"/> also opens a new one after a Bluetooth drop,
    /// which no mere request does.</summary>
    public bool Start(bool again = false) => Run(o =>
    {
        if (_running && !(again && _carrierDown)) return false;
        _running = true;
        _carrierDown = false;
        _paused = false;
        _lastReply = null;
        _lastPush = null;
        _startedAt = _clock.Now;
        _disabledHelloAt = null;
        _helloDue = true;
        _carrier = null;
        _carrierOpen = false;
        EnsureCarrier(o);
        ScheduleLiveness();
        EvaluateLiveness(o);
        return true;
    });

    /// <summary>Closes the carrier and answers everything outstanding NO_DEVICE.
    /// While holding control it says BYE first (once, unacknowledged), so the
    /// next client needs no takeover. The task ends once the BYE has left:
    /// over Wi-Fi before this returns, over Bluetooth a moment later.</summary>
    public Task Stop()
    {
        var closed = Task.CompletedTask;
        Run(o =>
        {
            if (!_running) return;
            _running = false;
            _paused = false;
            var carrier = _carrier;
            _carrier = null;
            bool sayBye = _holding && _identity != null && _carrierOpen;
            _holding = false;
            _carrierOpen = false;
            byte[]? bye = null;
            if (sayBye)
            {
                _seq++;
                _sent++;
                bye = new WifiRequest(WifiPacketType.Bye, _seq, _token).Encode();
            }
            if (carrier != null) o.Call(() => _closing = closed = carrier.Close(bye));
            _livenessTimer?.Dispose();
            _livenessTimer = null;
            FailAll(LinkStatus.NoDevice, o);
            SetLiveness(WifiLiveness.Idle, o);
        });
        return closed;
    }

    /// <summary>Before the device's other link claims it with this PC's client
    /// ID, which would answer this link's next request IN_USE: requests wait
    /// from here on, polls are dropped, and this returns once nothing is on the
    /// air (or after <paramref name="wait"/>). <see cref="Resume"/> or <see cref="Stop"/> ends it.</summary>
    public void Pause(TimeSpan wait)
    {
        var drained = Run<Task?>(_ =>
        {
            if (!_running) return null;
            _paused = true;
            if (_inFlight == null && _pollInFlight == null) return null;
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task;
        });
        drained?.Wait(wait);
    }

    /// <summary>The other link did not come up: claim the device again and go on.</summary>
    public void Resume() => Run(o =>
    {
        if (!_paused) return;
        _paused = false;
        _helloDue = true;
        Pump(o);
        PumpPoll(o);
    });

    private void NoteDrained()
    {
        if (_drained == null || _inFlight != null || _pollInFlight != null) return;
        _drained.TrySetResult();
        _drained = null;
    }

    /// <summary>A take that was not sent is not sent later by an attempt nobody asked for.</summary>
    public void CancelTake() { lock (_gate) _takeNext = false; }

    /// <summary>A person pressed Take Control: clear a displacement and make
    /// the next HELLO carry the take flag. Nothing is sent until a request is.</summary>
    public void TakeControl() => Run(o =>
    {
        if (_access?.IsHeldElsewhere == true) SetAccess(null, o);
        _takeNext = true;
        _helloDue = true;
        _everHeld = false;
    });

    /// <summary>A person picked the device again: one more plain HELLO is
    /// allowed, so a device that became free connects and a held one reports IN_USE again.</summary>
    public void PrepareToConnect() => Run(o =>
    {
        if (_access?.IsHeldElsewhere == true) SetAccess(null, o);
        _takeNext = false;
        _helloDue = true;
        _everHeld = false;
    });

    /// <summary>Takes a new token and clears any access refusal; the engine restarts.</summary>
    public void Reset(byte[]? token)
    {
        Stop();
        Run(o =>
        {
            _token = token ?? Array.Empty<byte>();
            SetAccess(null, o);
        });
        Start();
    }

    public void Dispose() => Stop();

    // ── Requests ──

    /// <summary>Queues one request; <paramref name="completion"/> runs once,
    /// possibly before this returns. Only a GET may be disposable.</summary>
    public void Send(WifiPacketType type, byte bRequest = 0, ushort wValue = 0, ushort wIndex = 0,
        ushort wLength = 0, byte[]? payload = null, UdpDelivery delivery = UdpDelivery.Reliable,
        Action<UdpControlResult>? completion = null)
    {
        var p = new Pending
        {
            Type = type, BRequest = bRequest, WValue = wValue, WIndex = wIndex, WLength = wLength,
            Payload = payload ?? Array.Empty<byte>(),
            Completion = completion ?? (_ => { }),
            Delivery = type == WifiPacketType.Get ? delivery : UdpDelivery.Reliable,
        };
        Enqueue(p);
    }

    private void Enqueue(Pending p)
    {
        Run(o =>
        {
            // After AUTH the device mutes bad-token replies, and after IN_USE this
            // PC is not the controller: nothing more is sent until a person acts.
            if (!_running || _carrierDown || _access?.IsTerminal == true)
            {
                o.Call(() => p.Completion(UdpControlResult.Fail(LinkStatus.NoDevice)));
                return;
            }
            p.QueuedAt = _clock.Now;
            // The keepalive too: it would only be answered IN_USE after the handover.
            if (_paused && (p.Delivery == UdpDelivery.Disposable || p.Type == WifiPacketType.Hello))
            {
                o.Call(() => p.Completion(UdpControlResult.Fail(LinkStatus.Timeout)));
                return;
            }
            if (p.Delivery == UdpDelivery.Disposable)
            {
                _polls.Add(p);
                PumpPoll(o);
            }
            else
            {
                ReplaceOlderWrite(p);
                _queue.Add(p);
                Pump(o);
            }
        });
    }

    /// <summary>A value write takes the place of one still waiting for the same
    /// address, which then gets this one's answer, so a drag never lags behind
    /// a slow link. Not across another kind of write (a save stores what the
    /// writes before it set).</summary>
    private void ReplaceOlderWrite(Pending p)
    {
        if (!Coalesces(p)) return;
        for (int i = _queue.Count - 1; i >= 0; i--)
        {
            var older = _queue[i];
            if (older.Type != WifiPacketType.Set) continue;
            if (!Coalesces(older)) return;
            if (older.BRequest != p.BRequest || older.WIndex != p.WIndex || older.WValue != p.WValue) continue;
            _queue.RemoveAt(i);
            var completion = p.Completion;
            p.Completion = result =>
            {
                completion(result);
                older.Completion(result);
            };
            return;
        }
    }

    private static bool Coalesces(Pending p) => p.Type == WifiPacketType.Set
        && LinkCommandIds.CoalescesRepeats(LinkDirection.Set, VendorGate.CommandId(p.BRequest, p.WIndex), p.Payload.Length);

    public Task<UdpControlResult> SendAsync(WifiPacketType type, byte bRequest = 0, ushort wValue = 0, ushort wIndex = 0,
        ushort wLength = 0, byte[]? payload = null, UdpDelivery delivery = UdpDelivery.Reliable) =>
        SendTracked(type, bRequest, wValue, wIndex, wLength, payload, delivery).Task;

    private (Pending Pending, Task<UdpControlResult> Task) SendTracked(WifiPacketType type, byte bRequest, ushort wValue,
        ushort wIndex, ushort wLength, byte[]? payload, UdpDelivery delivery)
    {
        var done = new TaskCompletionSource<UdpControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new Pending
        {
            Type = type, BRequest = bRequest, WValue = wValue, WIndex = wIndex, WLength = wLength,
            Payload = payload ?? Array.Empty<byte>(),
            Completion = r => done.TrySetResult(r),
            Delivery = type == WifiPacketType.Get ? delivery : UdpDelivery.Reliable,
        };
        Enqueue(p);
        return (p, done.Task);
    }

    /// <summary>One request, blocking the caller until the engine answers. The
    /// engine always answers; the bound only guards against a wedged timer, and
    /// a request it gives up on is taken out of the queue, so it is never sent
    /// after the caller was told it timed out.</summary>
    public UdpControlResult RoundTrip(WifiPacketType type, byte bRequest = 0, ushort wValue = 0, ushort wIndex = 0,
        ushort wLength = 0, byte[]? payload = null, UdpDelivery delivery = UdpDelivery.Reliable) =>
        RoundTrip(type, bRequest, wValue, wIndex, wLength, payload, delivery,
            Tuning.ConnectTimeout + Tuning.ReliableBudget + TimeSpan.FromSeconds(5));

    internal UdpControlResult RoundTrip(WifiPacketType type, byte bRequest, ushort wValue, ushort wIndex,
        ushort wLength, byte[]? payload, UdpDelivery delivery, TimeSpan bound)
    {
        var (pending, task) = SendTracked(type, bRequest, wValue, wIndex, wLength, payload, delivery);
        if (task.Wait(bound)) return task.Result;
        Abandon(pending);
        return UdpControlResult.Fail(LinkStatus.Timeout);
    }

    /// <summary>The caller stopped waiting: unqueue the request, or stop resending it.</summary>
    private void Abandon(Pending p) => Run(o =>
    {
        var result = UdpControlResult.Fail(LinkStatus.Timeout);
        if (_queue.Remove(p) || _polls.Remove(p))
            o.Call(() => p.Completion(result));
        else if (ReferenceEquals(_inFlight?.Pending, p))
            Finish(result, o);
        else if (ReferenceEquals(_pollInFlight?.Pending, p))
            FinishPoll(result, o);
    });

    /// <summary>A HELLO met DISABLED a moment ago: wait before the next one.</summary>
    private bool DisabledBackoff =>
        _disabledHelloAt is { } at && _clock.Now - at < Tuning.HelloInterval;

    /// <summary>A HELLO is due on a new carrier and after a silence the device
    /// may have lapsed us in; without it a GET from a new port would meet
    /// IN_USE, or claim control anonymously when free.</summary>
    private bool NeedsHello =>
        _helloDue || _lastReply is not { } last || _clock.Now - last >= Tuning.ReclaimAfter;

    /// <summary>The disposable lane. A poll never says HELLO itself: while one
    /// is due the polls are dropped and the reliable lane is given a HELLO.</summary>
    private void PumpPoll(Outbox o)
    {
        if (_pollInFlight != null || !_running || _paused || _polls.Count == 0) return;
        if (Tuning.OverBluetooth)
        {
            if (_inFlight != null) return;
            if (!PollStarved && (_queue.Count > 0 || _clock.Now < _pollHoldUntil)) return;
        }
        if (_identity != null && NeedsHello)
        {
            bool helloQueued = _inFlight?.Pending.Type == WifiPacketType.Hello || _queue.Any(q => q.Type == WifiPacketType.Hello);
            if (!helloQueued && !DisabledBackoff)
            {
                _queue.Add(new Pending { Type = WifiPacketType.Hello });
                Pump(o);
            }
            var dropped = _polls.ToArray();
            _polls.Clear();
            _droppedPolls += dropped.Length;
            foreach (var d in dropped) o.Call(() => d.Completion(UdpControlResult.Fail(LinkStatus.Timeout)));
            return;
        }
        var p = _polls[0];
        _polls.RemoveAt(0);
        _seq++;
        var datagram = new WifiRequest(p.Type, _seq, _token, p.BRequest, p.WValue, p.WIndex, p.WLength).Encode();
        _pollInFlight = new InFlight { Pending = p, Seq = _seq, Datagram = datagram, Sends = 1 };
        _sent++;
        SendOrOpen(datagram, o);
        ushort sent = _seq;
        _pollTimer?.Dispose();
        _pollTimer = _clock.Schedule(Tuning.PollDeadline, () => Run(o2 =>
        {
            if (_pollInFlight?.Seq != sent) return;
            _droppedPolls++;
            FinishPoll(UdpControlResult.Fail(LinkStatus.Timeout), o2);
        }));
    }

    private void FinishPoll(UdpControlResult result, Outbox o)
    {
        if (_pollInFlight is not { } f) return;
        _pollTimer?.Dispose();
        _pollTimer = null;
        _pollInFlight = null;
        NoteDrained();
        o.Call(() => f.Pending.Completion(result));
        if (Tuning.OverBluetooth) Pump(o);
        PumpPoll(o);
    }

    /// <summary>Over Bluetooth: the oldest poll has waited its whole deadline behind writes.</summary>
    private bool PollStarved => _polls.Count > 0 && _clock.Now - _polls[0].QueuedAt >= Tuning.PollDeadline;

    private void Pump(Outbox o)
    {
        if (_inFlight != null || !_running || _paused || _queue.Count == 0) return;
        if (Tuning.OverBluetooth)
        {
            if (_pollInFlight != null) return;
            // Waits for the connection rather than spend its resends on it.
            if (!_carrierOpen) { EnsureCarrier(o); return; }
        }
        if (_identity != null && NeedsHello && _queue[0].Type is not (WifiPacketType.Hello or WifiPacketType.Bye))
        {
            // Control is off on the device: answer what needs a HELLO now
            // rather than send one per request (the keepalive tries again).
            if (DisabledBackoff)
            {
                FailQueued(LinkStatus.NoDevice, o);
                return;
            }
            _queue.Insert(0, new Pending { Type = WifiPacketType.Hello, GuardHello = true });
        }
        var p = _queue[0];
        _queue.RemoveAt(0);
        if (p.Type == WifiPacketType.Hello)
        {
            p.Take = _takeNext;
            p.Claims = NeedsHello || _takeNext || !_holding;
            if (_identity != null)
            {
                p.Payload = _identity.HelloPayload(_takeNext);
                p.WLength = (ushort)p.Payload.Length;
            }
        }
        _seq++;
        var datagram = new WifiRequest(p.Type, _seq, _token, p.BRequest, p.WValue, p.WIndex, p.WLength, p.Payload).Encode();
        _inFlight = new InFlight { Pending = p, Seq = _seq, Datagram = datagram, Sends = 0 };
        Transmit(o);
    }

    private void Transmit(Outbox o)
    {
        if (_inFlight is not { } f) return;
        f.Sends++;
        _sent++;
        SendOrOpen(f.Datagram, o);
        var schedule = Tuning.ResendSchedule;
        var wait = schedule[Math.Min(f.Sends, schedule.Count) - 1];
        ushort seq = f.Seq;
        _resendTimer?.Dispose();
        _resendTimer = _clock.Schedule(wait, () => Run(o2 => ResendDue(seq, o2)));
    }

    private void ResendDue(ushort seq, Outbox o)
    {
        if (_inFlight is not { } f || f.Seq != seq) return;
        if (f.Sends < Tuning.ResendSchedule.Count) Transmit(o);
        else Finish(UdpControlResult.Fail(LinkStatus.Timeout), o);
    }

    private void Finish(UdpControlResult result, Outbox o)
    {
        if (_inFlight is not { } f) return;
        _resendTimer?.Dispose();
        _resendTimer = null;
        _inFlight = null;
        NoteDrained();
        o.Call(() => f.Pending.Completion(result));
        // The device did not answer the HELLO: the request it guarded fails the same way.
        if (f.Pending.GuardHello && !result.HasReply && _queue.Count > 0)
        {
            var guarded = _queue[0];
            _queue.RemoveAt(0);
            o.Call(() => guarded.Completion(result));
        }
        if (Tuning.OverBluetooth)
        {
            if (PollStarved) PumpPoll(o);
            else HoldPolls();
        }
        Pump(o);
        if (Tuning.OverBluetooth) PumpPoll(o);
    }

    private void HoldPolls()
    {
        _pollHoldUntil = _clock.Now + Tuning.PollHold;
        _pollHoldTimer?.Dispose();
        _pollHoldTimer = _clock.Schedule(Tuning.PollHold, () => Run(PumpPoll));
    }

    /// <summary>Answers the reliable queue and the polls waiting (not those in flight).</summary>
    private void FailQueued(LinkStatus status, Outbox o)
    {
        var waiting = _queue.Concat(_polls).ToList();
        _queue.Clear();
        _polls.Clear();
        foreach (var p in waiting) o.Call(() => p.Completion(UdpControlResult.Fail(status)));
    }

    private void FailAll(LinkStatus status, Outbox o)
    {
        _resendTimer?.Dispose();
        _resendTimer = null;
        _pollTimer?.Dispose();
        _pollTimer = null;
        _pollHoldTimer?.Dispose();
        _pollHoldTimer = null;
        var waiting = new List<Pending>();
        if (_inFlight != null) waiting.Add(_inFlight.Pending);
        waiting.AddRange(_queue);
        if (_pollInFlight != null) waiting.Add(_pollInFlight.Pending);
        waiting.AddRange(_polls);
        _inFlight = null;
        _queue.Clear();
        _pollInFlight = null;
        _polls.Clear();
        NoteDrained();
        foreach (var p in waiting) o.Call(() => p.Completion(UdpControlResult.Fail(status)));
    }

    /// <summary>The device refused this PC for good: answer everything, go offline.</summary>
    private void BecomeTerminal(WifiAccessProblem problem, Outbox o)
    {
        _holding = false;
        _takeNext = false;
        SetAccess(problem, o);
        if (Tuning.OverBluetooth) { BluetoothDown(o); return; }
        SetLiveness(WifiLiveness.Offline, o);
        FailAll(LinkStatus.NoDevice, o);
    }

    // ── Carrier ──

    private void SendOrOpen(byte[] datagram, Outbox o)
    {
        if (_carrierOpen) o.Send(_carrier!, datagram);
        else EnsureCarrier(o);
    }

    /// <summary>Asks for a carrier if there is none. Called under the lock; it
    /// opens after the lock is released (looking a name up may block). A socket
    /// that failed is tried again a second later, on the next send; a Bluetooth
    /// connection only by <see cref="Start"/>.</summary>
    private void EnsureCarrier(Outbox o)
    {
        if (_carrier != null || _carrierDown || !_running) return;
        if (!Tuning.OverBluetooth && _clock.Now < _carrierRetryAt) return;
        var c = _carrier = _makeCarrier();
        o.Call(() =>
        {
            var closing = _closing;
            if (closing.IsCompleted) Open();
            else closing.ContinueWith(_ => Open(), TaskScheduler.Default);
        });
        void Open() => c.Open(() => CarrierOpened(c), data => OnDatagram(c, data), reason => CarrierLost(c, reason));
    }

    private void CarrierOpened(IControlCarrier c) => Run(o =>
    {
        if (!ReferenceEquals(c, _carrier)) return;
        _carrierOpen = true;
        _helloDue = true;
        if (Tuning.OverBluetooth)
        {
            _startedAt = _clock.Now;
            Pump(o);
        }
        // Whatever went out while there was no socket was lost: send it now.
        else if (_inFlight != null && _inFlight.Sends > 0) o.Send(c, _inFlight.Datagram);
    });

    private void CarrierLost(IControlCarrier c, string reason)
    {
        LinkLog.Write($"{(Tuning.OverBluetooth ? "bluetooth" : "wifi")}: {reason}");
        Run(o =>
        {
            if (!ReferenceEquals(c, _carrier)) return;
            _carrier = null;
            _carrierOpen = false;
            if (!Tuning.OverBluetooth)
            {
                _carrierRetryAt = _clock.Now + TimeSpan.FromSeconds(1);
                return;
            }
            BluetoothDown(o);
        });
    }

    /// <summary>Lets go of the Bluetooth connection, if it is still up, and
    /// refuses everything until the next connect. A refused or silent one goes
    /// too: the device serves one connection, and does not advertise during it.</summary>
    private void BluetoothDown(Outbox o)
    {
        if (_carrier is { } c) o.Call(() => c.Close());
        _carrier = null;
        _carrierOpen = false;
        _carrierDown = true;
        _holding = false;
        _helloDue = true;
        SetLiveness(WifiLiveness.Offline, o);
        FailAll(LinkStatus.NoDevice, o);
    }

    private void OnDatagram(IControlCarrier from, byte[] data) => Run(o =>
    {
        if (!_running || !ReferenceEquals(from, _carrier)) return;
        Handle(data, o);
    });

    private void Handle(byte[] data, Outbox o)
    {
        switch (WifiWire.Decode(data))
        {
            case WifiDatagram.Notification n:
                if (n.Packet.Length == 0 || n.Packet[0] != 0x02) return;
                if (OnNotification is { } nh) o.Raise(() => nh(n.Packet));
                return;
            case WifiDatagram.Telemetry t:
                if (!_holding || _access != null) return;
                _lastPush = _clock.Now;
                if (OnTelemetry is { } th) o.Raise(() => th(t.Packet));
                return;
            case WifiDatagram.ControlTaken taken:
            {
                // A notice racing this PC's own take is from before it.
                bool taking = _inFlight is { } x && x.Pending.Type == WifiPacketType.Hello && _takeNext;
                if (!_holding || taking || _paused) return;
                BecomeTerminal(WifiAccessProblem.ControlTaken(taken.Holder), o);
                return;
            }
            case WifiDatagram.Reply { Value: var r }:
                HandleReply(r, o);
                return;
        }
    }

    private void HandleReply(WifiReply r, Outbox o)
    {
        // Seqs are never reused across requests, so a late reply to a dropped
        // poll matches nothing and cannot answer a later request.
        bool reliable;
        InFlight f;
        if (_inFlight is { } a && r.Seq == a.Seq && r.Type == a.Pending.Type) { reliable = true; f = a; }
        else if (_pollInFlight is { } b && r.Seq == b.Seq && r.Type == b.Pending.Type) { reliable = false; f = b; }
        else
        {
            _stale++;
            return;
        }
        switch (r.Status)
        {
            case WifiAccessStatus.Auth:
                BecomeTerminal(_token.All(x => x == 0) ? WifiAccessProblem.OpenModeOff : WifiAccessProblem.TokenRejected, o);
                return;
            case WifiAccessStatus.Disabled:
            {
                // Control is off on the device. It answers every request so
                // while it stays off; nothing is resent, and the next request
                // says HELLO again (control coming back starts a new claim).
                SetAccess(WifiAccessProblem.ControlDisabled, o);
                SetLiveness(WifiLiveness.Offline, o);
                _holding = false;
                _helloDue = true;
                if (reliable && f.Pending.Type == WifiPacketType.Hello)
                {
                    _disabledHelloAt = _clock.Now;
                    var answer = UdpControlResult.Of(new UdpControlReply(r.Status, r.Payload, f.Sends));
                    _resendTimer?.Dispose();
                    _resendTimer = null;
                    _inFlight = null;
                    o.Call(() => f.Pending.Completion(answer));
                    // The guarded request and those behind it would only meet DISABLED.
                    FailQueued(LinkStatus.NoDevice, o);
                    return;
                }
                break;
            }
            case WifiAccessStatus.InUse when _takeNext && !(f.Pending.Type == WifiPacketType.Hello && f.Pending.Take):
                // A person pressed Take Control after this went out: it met
                // the other holder, but the take is still to be sent.
                RetryWithTake(f, reliable, r, o);
                return;
            case WifiAccessStatus.InUse:
            {
                // Only a HELLO's IN_USE names the holder.
                string? name = r.Type == WifiPacketType.Hello ? WifiWire.HolderName(r.Payload) : null;
                BecomeTerminal(_everHeld ? WifiAccessProblem.ControlTaken(name) : WifiAccessProblem.InUse(name), o);
                return;
            }
            default:
                if (_access?.Kind == WifiAccessProblemKind.ControlDisabled) SetAccess(null, o);
                _disabledHelloAt = null;
                _lastReply = _clock.Now;
                if (r.Type == WifiPacketType.Hello && r.Status == 0)
                {
                    _helloDue = false;
                    _takeNext = false;
                    _everHeld = true;
                    _holding = true;
                    if (f.Pending.Claims && OnClaim is { } claim) o.Raise(claim);
                }
                EvaluateLiveness(o);
                break;
        }
        var reply = UdpControlResult.Of(new UdpControlReply(r.Status, r.Payload, f.Sends));
        if (reliable) Finish(reply, o);
        else FinishPoll(reply, o);
    }

    /// <summary>An IN_USE that predates a take: the request goes again behind a take HELLO.</summary>
    private void RetryWithTake(InFlight f, bool reliable, WifiReply r, Outbox o)
    {
        _helloDue = true;
        if (!reliable)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
            _pollInFlight = null;
            o.Call(() => f.Pending.Completion(UdpControlResult.Fail(LinkStatus.Timeout)));
            if (!_queue.Any(q => q.Type == WifiPacketType.Hello) && _inFlight?.Pending.Type != WifiPacketType.Hello)
                _queue.Insert(0, new Pending { Type = WifiPacketType.Hello });
            Pump(o);
            PumpPoll(o);
            return;
        }
        _resendTimer?.Dispose();
        _resendTimer = null;
        _inFlight = null;
        var p = f.Pending;
        if (p.Type == WifiPacketType.Hello)
        {
            // A guard HELLO is simply replaced by the take; an asked-for one is answered.
            if (!p.GuardHello)
            {
                var answer = UdpControlResult.Of(new UdpControlReply(r.Status, r.Payload, f.Sends));
                o.Call(() => p.Completion(answer));
                if (_queue.Count == 0) _queue.Add(new Pending { Type = WifiPacketType.Hello });
            }
        }
        else
        {
            // Refused with IN_USE, so not run: safe to send again on a new seq.
            p.GuardHello = false;
            _queue.Insert(0, p);
        }
        Pump(o);
    }

    // ── Liveness ──

    private void ScheduleLiveness()
    {
        _livenessTimer?.Dispose();
        _livenessTimer = _clock.Schedule(Tuning.LivenessCheckInterval, () => Run(o =>
        {
            if (!_running) return;
            EvaluateLiveness(o);
            ScheduleLiveness();
        }));
    }

    /// <summary>Before the first reply the link is idle, and offline once the offline time passes.</summary>
    private void EvaluateLiveness(Outbox o)
    {
        if (!_running) return;
        if (_access != null || _carrierDown)
        {
            SetLiveness(WifiLiveness.Offline, o);
            return;
        }
        // Still connecting; the attempt has its own time limit.
        if (Tuning.OverBluetooth && !_carrierOpen)
        {
            SetLiveness(WifiLiveness.Idle, o);
            return;
        }
        var now = _clock.Now;
        TimeSpan? heard = (_lastReply, _lastPush) switch
        {
            ({ } a, { } b) => a > b ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
        WifiLiveness next;
        if (heard is { } last)
        {
            var age = now - last;
            next = age < Tuning.DegradedAfter ? WifiLiveness.Online
                : age < Tuning.OfflineAfter ? WifiLiveness.Degraded : WifiLiveness.Offline;
        }
        else
        {
            next = now - _startedAt < Tuning.OfflineAfter ? WifiLiveness.Idle : WifiLiveness.Offline;
        }
        if (next == WifiLiveness.Offline && Tuning.OverBluetooth)
        {
            LinkLog.Write("bluetooth: the device stopped answering");
            BluetoothDown(o);
            return;
        }
        SetLiveness(next, o);
    }

    private void SetLiveness(WifiLiveness value, Outbox o)
    {
        if (_liveness == value) return;
        _liveness = value;
        o.Raise(() => LivenessChanged?.Invoke(this, value));
    }

    private void SetAccess(WifiAccessProblem? value, Outbox o)
    {
        if (Tuning.OverBluetooth && value != null) value = value with { OverBluetooth = true };
        if (Equals(_access, value)) return;
        _access = value;
        o.Raise(() => AccessProblemChanged?.Invoke(this, value));
    }
}
