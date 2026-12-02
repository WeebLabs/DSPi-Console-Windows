using DSPiConsole.Core.Link;

namespace DSPiConsole.Core.Protocol;

/// <summary>
/// A non-retryable Refused write outcome: a SET request that was rejected by
/// firmware (with a <c>VC_ERR_*</c> status) or turned away at the protocol
/// boundary. Lost links (<see cref="LinkStatus.NoDevice"/>) and device locks
/// (<see cref="LinkStatus.Locked"/>) have their own notices and are excluded.
/// </summary>
public readonly record struct VendorRefusal(VendorCommand Command, ushort Value, LinkStatus Status)
{
    public bool IsReportable => Status is not (LinkStatus.Ok or LinkStatus.NoDevice or LinkStatus.Locked);

    public string CommandName =>
        VendorCommandRegistry.Info(Command) is { } info
            ? $"{info.PageName}.{info.Name}"
            : $"0x{Command.Id:X4}";

    public string Reason => Status switch
    {
        LinkStatus.VcUnknown => "unknown command",
        LinkStatus.VcDirection => "wrong transfer direction",
        LinkStatus.VcLength => "wrong payload length",
        LinkStatus.VcAddress => "invalid channel or index",
        LinkStatus.VcValue => "value out of range",
        LinkStatus.VcUnsupported => "not supported on this hardware",
        LinkStatus.VcBlocked => "blocked in the current mode",
        LinkStatus.VcBusy => "device is busy",
        LinkStatus.VcState => "not allowed in the current state",
        LinkStatus.VcPinInvalid => "invalid GPIO pin",
        LinkStatus.VcPinInUse => "GPIO pin is already in use",
        LinkStatus.Denied => "permission denied",
        LinkStatus.Unsupported => "not supported",
        LinkStatus.TooLarge or LinkStatus.Oversize => "payload too large",
        LinkStatus.RateLimited => "rate limited",
        LinkStatus.Busy or LinkStatus.BulkLocked => "device is busy",
        LinkStatus.Blocked => "blocked",
        LinkStatus.Timeout => "device did not respond",
        LinkStatus.CrcError => "checksum mismatch",
        LinkStatus.FrameError or LinkStatus.BadFrame => "malformed frame",
        LinkStatus.Error => "device refused the request",
        _ => $"status 0x{(byte)Status:X2}",
    };

    public string Message => $"Device refused a change: {Reason}";

    public string Detail => $"{CommandName} (wValue {Value}): {Reason}";
}

/// <summary>
/// Publishes reportable <see cref="VendorRefusal"/> outcomes from any transport
/// or device write path so the UI can show the refusal reason and resync
/// controls back to the device's confirmed state.
/// </summary>
public static class DeviceRefusalNotice
{
    public static event EventHandler<VendorRefusal>? Posted;

    public static void Post(VendorRefusal refusal)
    {
        if (!refusal.IsReportable) return;
        LinkLog.Write($"[VENDOR] {refusal.Detail}");
        Posted?.Invoke(null, refusal);
    }
}
