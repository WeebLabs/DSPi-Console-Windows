using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Usb;

/// <summary>
/// Sends <c>FILTER.BAND</c> and <c>FILTER.BAND_BYPASS</c> writes so the device
/// ends up with the latest value of every band, however fast they arrive.
/// Firmware 1.1.7 has one pending band slot and refuses concurrent band writes
/// with <see cref="LinkStatus.VcBusy"/>. Writes are coalesced per band address
/// <c>(channel &lt;&lt; 8) | band</c> and drained sequentially. Port of the macOS
/// Console's <c>BandWriter</c>.
/// </summary>
public sealed class BandWriter : IDisposable
{
    private readonly record struct PendingWrite(bool IsBypass, byte[]? Record, bool Bypass)
    {
        public static PendingWrite FromRecord(byte[] record) => new(false, record, false);
        public static PendingWrite FromBypass(bool bypass) => new(true, null, bypass);
    }

    private readonly IDspTransport _transport;
    private readonly object _lock = new();
    private readonly Dictionary<ushort, PendingWrite> _pending = new();
    private readonly List<ushort> _order = new();
    private bool _draining;
    private bool _disposed;
    private ulong _pendingGeneration;
    private CancellationTokenSource? _backoffCts;

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(1.5);
    public TimeSpan BusyBudget { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan BusyBackoff { get; init; } = TimeSpan.FromMilliseconds(200);

    public BandWriter(IDspTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _pendingGeneration = transport.Generation;
    }

    public bool IsIdle
    {
        get
        {
            lock (_lock) return _pending.Count == 0 && !_draining;
        }
    }

    /// <summary>Queue a whole 16-byte <c>FILTER.BAND</c> record. Replaces anything pending for that band.</summary>
    public void Write(ushort address, byte[] record) =>
        Enqueue(address, PendingWrite.FromRecord((byte[])record.Clone()));

    /// <summary>Queue a bypass change. Folded into a pending whole record if one exists for that band.</summary>
    public void WriteBypass(ushort address, bool bypass)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_pending.TryGetValue(address, out var existing) && !existing.IsBypass && existing.Record is { Length: >= 2 } r)
            {
                r[1] = bypass ? (byte)1 : (byte)0;
                StartDrainingLocked();
                return;
            }
        }
        Enqueue(address, PendingWrite.FromBypass(bypass));
    }

    private void Enqueue(ushort address, PendingWrite write)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_transport.Generation != _pendingGeneration)
            {
                _pending.Clear();
                _order.Clear();
                _pendingGeneration = _transport.Generation;
            }
            if (!_pending.ContainsKey(address)) _order.Add(address);
            _pending[address] = write;
            StartDrainingLocked();
        }
    }

    private void StartDrainingLocked()
    {
        if (_draining || _disposed) return;
        _draining = true;
        ThreadPool.QueueUserWorkItem(_ => Drain());
    }

    private void Drain()
    {
        while (TakeNext() is var (address, write))
        {
            var started = DateTime.UtcNow;
            var current = write;
            while (true)
            {
                var status = Send(address, current);
                if (status != LinkStatus.VcBusy)
                {
                    if (status != LinkStatus.Ok)
                    {
                        var cmd = current.IsBypass ? VC.FILTER.BAND_BYPASS : VC.FILTER.BAND;
                        DeviceRefusalNotice.Post(new VendorRefusal(cmd, address, status));
                    }
                    break;
                }

                Thread.Sleep(RetryDelay);
                if (TakeIfPending(address) is { } newer) current = newer;
                if (DateTime.UtcNow - started > BusyBudget)
                {
                    KeepPending(address, current);
                    FinishDraining(BusyBackoff);
                    return;
                }
            }
        }
        FinishDraining(null);
    }

    private (ushort Address, PendingWrite Write)? TakeNext()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                _pending.Clear();
                _order.Clear();
                return null;
            }
            if (_transport.Generation != _pendingGeneration)
            {
                _pending.Clear();
                _order.Clear();
                return null;
            }
            while (_order.Count > 0)
            {
                ushort address = _order[0];
                _order.RemoveAt(0);
                if (_pending.Remove(address, out var write))
                    return (address, write);
            }
            return null;
        }
    }

    private PendingWrite? TakeIfPending(ushort address)
    {
        lock (_lock)
        {
            if (!_pending.Remove(address, out var write)) return null;
            _order.RemoveAll(a => a == address);
            return write;
        }
    }

    private void KeepPending(ushort address, PendingWrite write)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (!_pending.ContainsKey(address))
            {
                _pending[address] = write;
                _order.Insert(0, address);
            }
        }
    }

    private void FinishDraining(TimeSpan? retryAfter)
    {
        bool more;
        CancellationToken token = default;
        lock (_lock)
        {
            _draining = false;
            more = !_disposed && _pending.Count > 0;
            if (more && retryAfter.HasValue)
            {
                _backoffCts?.Cancel();
                _backoffCts?.Dispose();
                _backoffCts = new CancellationTokenSource();
                token = _backoffCts.Token;
            }
        }
        if (!more) return;
        if (retryAfter is { } delay)
        {
            _ = Task.Delay(delay, token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                lock (_lock) StartDrainingLocked();
            }, TaskScheduler.Default);
        }
        else
        {
            lock (_lock) StartDrainingLocked();
        }
    }

    private LinkStatus Send(ushort address, PendingWrite write) =>
        write.IsBypass
            ? _transport.ControlOut(VC.FILTER.BAND_BYPASS, address, new[] { write.Bypass ? (byte)1 : (byte)0 })
            : _transport.ControlOut(VC.FILTER.BAND, address, write.Record!);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _pending.Clear();
            _order.Clear();
            _backoffCts?.Cancel();
            _backoffCts?.Dispose();
            _backoffCts = null;
        }
    }
}
