using DSPiConsole.Core.Firmware;

namespace DSPiConsole.Usb.Transport;

/// <summary>
/// The board this PC expects back on USB: it caused the drop itself (a restart
/// into the bootloader, a firmware install), or the computer slept. While the
/// board is away USB opens no other one and nothing is picked automatically,
/// until it returns, the time runs out or a person picks a device. Port of the
/// macOS Console's LinkHub.expectReturn. Thread safe.
/// </summary>
public sealed class ExpectedReturn
{
    /// <summary>How long the board may stay away. A firmware install extends
    /// this until it ends.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(15);

    private readonly Func<DateTime> _now;
    private readonly Func<bool> _installing;
    private readonly object _lock = new();
    private string? _serial;
    private DateTime _until;
    private bool _away;

    public ExpectedReturn(Func<DateTime>? now = null, Func<bool>? installing = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _installing = installing ?? (() => FirmwareInstaller.IsAnyActive);
    }

    /// <summary>The serial being waited for; null while it is present or none is expected.</summary>
    public string? Awaited { get { lock (_lock) return _away ? _serial : null; } }

    /// <summary><see cref="Awaited"/> changed. Any thread.</summary>
    public event EventHandler? AwaitedChanged;

    /// <summary>A firmware install is running in this Console.</summary>
    public bool IsInstalling => _installing();

    public void Expect(string? serial) => Set(serial, _now() + Window);

    /// <summary>Every board re-enumerates on wake, so the one in use is waited
    /// for from sleep until the window after wake.</summary>
    public void ExpectThroughSleep(string? serial) => Set(serial, DateTime.MaxValue);

    public void Woke(string? serial)
    {
        string? expected;
        lock (_lock) expected = _serial ?? serial;
        Expect(expected);
    }

    /// <summary>A person picked a device: nothing is waited for any more.</summary>
    public void End() => Change(() => { _serial = null; _away = false; });

    /// <summary>What a USB scan found: the board that is open, if any, and the
    /// selected one if it has gone.</summary>
    public void Scanned(string? open, string? dropped)
    {
        bool installing = _installing();
        Change(() =>
        {
            if (_serial == null && dropped != null && installing)
            {
                _serial = dropped;
                _until = _now() + Window;
            }
            if (_serial == null) return;
            bool live = installing || _now() < _until;
            // Expected but not gone yet: the restart takes a moment.
            if (open == _serial ? _away || !live : !live) { _serial = null; _away = false; }
            else _away = open != _serial;
        });
    }

    /// <summary>The board to open next: the awaited one or none, else the last
    /// one used, else the first listed.</summary>
    public DSPiDeviceInfo? Choose(IReadOnlyList<DSPiDeviceInfo> boards, string? last) =>
        Awaited is { } awaited
            ? boards.FirstOrDefault(b => b.Serial == awaited)
            : boards.FirstOrDefault(b => b.Serial == last) ?? boards.FirstOrDefault();

    private void Set(string? serial, DateTime until)
    {
        if (serial == null) return;
        Change(() =>
        {
            _away &= _serial == serial;
            _serial = serial;
            _until = until;
        });
    }

    private void Change(Action change)
    {
        bool changed;
        lock (_lock)
        {
            var before = _away ? _serial : null;
            change();
            changed = before != (_away ? _serial : null);
        }
        if (changed) AwaitedChanged?.Invoke(this, EventArgs.Empty);
    }
}
