namespace DSPiConsole.Usb.Transport.Ble;

// What Bluetooth control needs from the operating system, so everything above
// it runs against a simulated board in the tests. The Windows side is
// WinRtBleCentral.cs. It has not been proven over the air: no PC with a
// Bluetooth radio was at hand when it was written.

/// <summary>Whether this PC can use Bluetooth LE now.</summary>
public enum BleAvailability
{
    /// <summary>Not looked at yet.</summary>
    Unknown,
    /// <summary>No adapter, or one that cannot connect to LE devices.</summary>
    None,
    /// <summary>Windows does not let this app use Bluetooth.</summary>
    Denied,
    /// <summary>The adapter is switched off.</summary>
    Off,
    On,
}

/// <summary>What a connection tells its owner. Any thread.</summary>
/// <param name="Ready">Connected, and notifications are on.</param>
/// <param name="Notified">One fragment from the device.</param>
/// <param name="Closed">Once, with a reason for the log, when the connection
/// failed or dropped; never after <see cref="IBleConnection.Close"/>.</param>
public sealed record BleConnectionHandler(Action Ready, Action<byte[]> Notified, Action<string> Closed);

/// <summary>One connection attempt and the connection it makes.</summary>
public interface IBleConnection
{
    /// <summary>Connects, finds the service and turns notifications on, all
    /// within <paramref name="timeout"/>. Returns at once.</summary>
    void Open(TimeSpan timeout, BleConnectionHandler handler);

    /// <summary>Message bytes a fragment may carry on this connection.</summary>
    int FragmentData { get; }

    /// <summary>Writes the fragments in order, after any earlier ones. With
    /// <paramref name="confirmLast"/> the task ends once the device has
    /// acknowledged the last. False when the connection is gone.</summary>
    Task<bool> Write(IReadOnlyList<byte[]> fragments, bool confirmLast);

    /// <summary>Disconnects. Returns at once; may be called more than once.</summary>
    void Close();
}

/// <summary>This PC's Bluetooth radio, as a client of LE devices.</summary>
public interface IBleCentral : IDisposable
{
    BleAvailability Availability { get; }
    event EventHandler? AvailabilityChanged;
    /// <summary>The control service was advertised, by the device with this
    /// address, while scanning. Any thread; often several times a second.</summary>
    event EventHandler<ulong>? Sighted;

    /// <summary>Looks at the adapter (again): after waking, or when a person asks. Returns at once.</summary>
    void Refresh();
    void StartScan();
    void StopScan();
    IBleConnection Connection(ulong address);
}
