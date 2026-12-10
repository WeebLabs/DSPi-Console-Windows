namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>Another controller holds a device this PC wanted over Wi-Fi:
/// refused on connect, or taken from it. Shown with Take Control until a
/// person acts. Port of the macOS Console's WiFiControlConflict (LinkHub.swift).</summary>
/// <param name="Problem"><see cref="WifiAccessProblemKind.InUse"/> or
/// <see cref="WifiAccessProblemKind.ControlTaken"/>.</param>
public sealed record WifiControlConflict(string Serial, WifiAccessProblem Problem)
{
    /// <summary>The status row line; names the unit when its name is known, else says "this DSPi".</summary>
    public string Message(string? deviceName)
    {
        var name = deviceName?.Trim();
        if (string.IsNullOrEmpty(name)) return Problem.UserMessage;
        var who = Problem.HolderName ?? "another controller";
        return Problem.Kind == WifiAccessProblemKind.ControlTaken
            ? $"Disconnected from {name} because {who} took control."
            : $"{name} is in use by {who}.";
    }

    /// <summary>Tooltip for the Take Control button.</summary>
    public string TakeControlHelp =>
        $"Disconnects {Problem.HolderName ?? "the other controller"} and controls this DSPi from this PC.";
}

public enum LinkChangeNoticeKind { Info, Warning }

/// <summary>A short-lived message about a change of link, for the status row
/// (4 s). Port of the macOS Console's LinkChangeNotice (DeviceLinkStatus.swift).</summary>
public sealed record LinkChangeNotice(string Text, LinkChangeNoticeKind Kind)
{
    public static readonly LinkChangeNotice FailedOverToWifi = new("USB disconnected. Continuing over Wi-Fi.", LinkChangeNoticeKind.Info);
    public static readonly LinkChangeNotice BackOnUsb = new("Back on USB.", LinkChangeNoticeKind.Info);

    /// <summary>How long the status row shows one.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);
}
