using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport;

/// <summary>A write the device, or the hub in front of it, turned down.</summary>
public readonly record struct VendorRefusal(VendorCommand Command, ushort WValue, LinkStatus Status)
{
    /// <summary>Worth telling the user: every final refusal (Link spec 8.1),
    /// retryable codes included once their retries ran out, since the write
    /// is lost. Not a lost link, which the connection state shows, or a lock,
    /// which has its own notice.</summary>
    public bool IsReportable => Status is not (LinkStatus.Ok or LinkStatus.NoDevice or LinkStatus.Locked);

    /// <summary>Plain words for the reason (the macOS app's wording).</summary>
    public string Reason => Status switch
    {
        LinkStatus.VcValue => "value out of range",
        LinkStatus.VcState => "not allowed in the current state",
        LinkStatus.VcUnsupported => "not supported on this board",
        LinkStatus.VcAddress => "no such channel, output or slot",
        LinkStatus.VcUnknown => "not supported by this firmware",
        LinkStatus.VcLength or LinkStatus.VcDirection => "the device could not read the request",
        LinkStatus.VcBlocked => "available over USB only",
        LinkStatus.VcPinInvalid => "that pin cannot be used for this",
        LinkStatus.VcPinInUse => "that pin is already in use",
        LinkStatus.VcBusy or LinkStatus.Busy or LinkStatus.BulkLocked => "the device stayed busy",
        LinkStatus.RateLimited => "the hub was overloaded",
        LinkStatus.Denied => "this Console is only allowed to look, not to change settings",
        LinkStatus.Unsupported => "not supported by this hub",
        LinkStatus.TooLarge or LinkStatus.Oversize => "too large for this connection",
        LinkStatus.Blocked => "not allowed over this connection",
        LinkStatus.Timeout => "no answer in time; it may not have been applied",
        LinkStatus.CrcError or LinkStatus.FrameError or LinkStatus.BadFrame => "it was damaged on the way",
        // A firmware or Link code this build does not name (spec 8.1).
        _ => $"unknown reason (code 0x{(byte)Status:X2})",
    };

    /// <summary>The status row's line.</summary>
    public string Message => $"Device refused a change: {Reason}";

    /// <summary>The status row's tooltip: which command, at which address.</summary>
    public string Detail => $"{Command} (wValue {WValue}): {Reason}";
}

/// <summary>One line for the status row, beside the lock notice.</summary>
public sealed record DeviceRefusalMessage(string Text, string Detail, TimeSpan Duration);

/// <summary>
/// Where refused writes are reported. 1.1.6 accepted most bad writes silently;
/// 1.1.7 refuses them, after the UI has already shown the new value. A refusal
/// is logged, shown for a few seconds in the status row, and raised on
/// <see cref="Refused"/> so the view model re-reads the device and the control
/// springs back to what the board really holds.
/// </summary>
public static class DeviceRefusal
{
    public static readonly TimeSpan RefusalDuration = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan OutcomeDuration = TimeSpan.FromSeconds(8);

    /// <summary>A reportable refusal. Raised on the refusing thread.</summary>
    public static event Action<VendorRefusal>? Refused;

    /// <summary>A line for the status row. Raised on the posting thread.</summary>
    public static event Action<DeviceRefusalMessage>? Shown;

    /// <summary>Reports <paramref name="refusal"/> if the user should hear of it.</summary>
    public static void Post(VendorRefusal refusal)
    {
        if (!refusal.IsReportable) return;
        System.Diagnostics.Debug.WriteLine($"[VENDOR] {refusal.Detail}");
        Shown?.Invoke(new DeviceRefusalMessage(refusal.Message, refusal.Detail, RefusalDuration));
        Refused?.Invoke(refusal);
    }

    /// <summary>Shows an outcome that is not one refused write (a revert that
    /// could not restore everything, pins a load replaced) in the same place.</summary>
    public static void Show(string message, string? detail = null, TimeSpan? duration = null) =>
        Shown?.Invoke(new DeviceRefusalMessage(message, detail ?? message, duration ?? OutcomeDuration));
}
