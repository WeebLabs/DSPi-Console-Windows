namespace DSPiConsole.Usb.Transport;

/// <summary>
/// The device lock as the user sees it (spec 7.7): one wording for "another
/// session holds the device", posted by the transports whenever a command or
/// a flow's lock request is refused, so no command needs its own error path.
/// The status row shows it for a few seconds after the last refusal.
/// </summary>
public static class LinkLockNotice
{
    public const string Message = "Another console is applying changes";

    /// <summary>A viewer session asked for the lock: the hub refuses it as
    /// denied (spec 7.7), and no other console is to blame.</summary>
    public const string DeniedMessage = "This console has view-only access to this device and cannot make changes";

    /// <summary>Hubs cap a lock at 60 s (spec 7.7).</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Raised on whatever thread saw the refusal.</summary>
    public static event EventHandler? Posted;

    private static readonly object Gate = new();
    private static string _lastRefusal = Message;

    /// <summary>Why the last lock or command was refused, for a flow's own
    /// alert: set on the poster's thread, so a flow turned away can word its
    /// alert from it at once.</summary>
    public static string LastRefusal { get { lock (Gate) return _lastRefusal; } }

    /// <summary>Called at each lock attempt, so an alert never repeats an older
    /// refusal from another hub.</summary>
    public static void Reset() { lock (Gate) _lastRefusal = Message; }

    /// <summary>"; try again in a moment" after an outcome, unless the refusal
    /// was a viewer's, which waiting does not change.</summary>
    public static string RetryHint => LastRefusal == DeniedMessage ? "" : "; try again in a moment";

    public static void Post(string text = Message)
    {
        lock (Gate) _lastRefusal = text;
        Posted?.Invoke(null, EventArgs.Empty);
    }
}

/// <summary>A flow that takes the device lock (spec 7.7): its reason as the
/// hub shows it, and how long the hub should hold it at most.</summary>
public sealed record LinkLockFlow(string Reason, TimeSpan Timeout)
{
    public static readonly LinkLockFlow ApplyingConfiguration = new("Applying configuration", TimeSpan.FromSeconds(60));
    public static readonly LinkLockFlow SavingPreset = new("Saving preset", TimeSpan.FromSeconds(5));
    public static readonly LinkLockFlow CopyingPreset = new("Copying preset", TimeSpan.FromSeconds(10));
    public static readonly LinkLockFlow SavingOutputConfiguration = new("Saving output configuration", TimeSpan.FromSeconds(5));
    public static readonly LinkLockFlow SavingToFlash = new("Saving to flash", TimeSpan.FromSeconds(5));
    public static readonly LinkLockFlow LearningIrCode = new("Learning an IR code", TimeSpan.FromSeconds(15));
    public static readonly LinkLockFlow InstallingFirmware = new("Installing firmware", TimeSpan.FromSeconds(60));
    // A backup or restore can outlast the hubs' 60 s cap: it hands the lock
    // back and takes it again between steps (DeviceBackupService).
    public static readonly LinkLockFlow BackingUpDevice = new("Backing up the device", TimeSpan.FromSeconds(60));
    public static readonly LinkLockFlow RestoringBackup = new("Restoring a device backup", TimeSpan.FromSeconds(60));
}
