namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// Which known device to connect to over this PC's own Wi-Fi, or its
/// Bluetooth, when nothing is attached: the last
/// attached one, then the others by serial. Port of the choice in the macOS
/// Console's LinkHub.autoConnectIfIdle. Not thread safe.
/// </summary>
public sealed class WifiAutoConnect
{
    /// <summary>One miss of the last attached device should not hand the
    /// Console to another; after this many in a row it may.</summary>
    public const int PreferredMisses = 3;

    private readonly Dictionary<string, (int Misses, DateTime At)> _failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The device this PC last drove itself (USB, Wi-Fi or Bluetooth).</summary>
    public string? LastAttached { get; set; }

    /// <summary>Each miss in a row doubles the pause, up to four minutes: over
    /// Bluetooth a device heard faintly may never connect, and each attempt
    /// keeps the radio busy for seconds.</summary>
    public bool BacksOff { get; init; }

    /// <summary>The device may be tried now.</summary>
    public bool MayTry(string serial, DateTime now) => !CoolingDown(serial, now);

    /// <param name="eligible">Devices that answered just now, are free and have
    /// not refused this PC. One in open mode, which may belong to anyone on the
    /// network, counts only when it is the last attached.</param>
    public string? Choose(IEnumerable<WifiReachableDevice> eligible, DateTime now)
    {
        var serials = eligible.Where(d => !d.OpenMode || IsLast(d.Serial)).Select(d => d.Serial).ToList();
        if (serials.FirstOrDefault(IsLast) is { } last && CoolingDown(last, now) && _failures[last].Misses < PreferredMisses)
            return null;
        return serials.Where(s => !CoolingDown(s, now))
            .OrderBy(s => IsLast(s) ? 0 : 1).ThenBy(s => s, StringComparer.Ordinal).FirstOrDefault();
    }

    public void Failed(string serial, DateTime now) =>
        _failures[serial] = (_failures.GetValueOrDefault(serial).Misses + 1, now);

    public void Succeeded(string serial) => _failures.Remove(serial);

    private bool IsLast(string serial) => string.Equals(serial, LastAttached, StringComparison.OrdinalIgnoreCase);

    private bool CoolingDown(string serial, DateTime now) =>
        _failures.TryGetValue(serial, out var f)
        && now - f.At < WifiTuning.AutoConnectCooldown * (BacksOff ? 1 << Math.Min(f.Misses - 1, 4) : 1);
}
