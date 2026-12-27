namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>Another controller holds a device this PC wanted over Wi-Fi or Bluetooth:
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
        var who = Problem.HolderName ?? "another computer or app";
        return Problem.Kind == WifiAccessProblemKind.ControlTaken
            ? $"Disconnected from {name} because {who} took control."
            : $"{name} is in use by {who}.";
    }

    /// <summary>Tooltip for the Take Control button.</summary>
    public string TakeControlHelp =>
        $"Disconnects {Problem.HolderName ?? "the other computer or app"} and lets this PC control the DSPi.";
}

/// <summary>A short-lived message about a change of link, for the status row
/// (6 s). Port of the macOS Console's LinkChangeNotice (DeviceLinkStatus.swift).</summary>
public sealed record LinkChangeNotice(string Text)
{
    public static readonly LinkChangeNotice BackOnUsb = new("The device is connected over USB again.");
    public static readonly LinkChangeNotice BackOnWifi = new("The device is connected over Wi-Fi again.");
    public static readonly LinkChangeNotice WifiToBluetooth = new("Wi-Fi connection lost. Now connected over Bluetooth.");
    public static readonly LinkChangeNotice BluetoothToWifi = new("Bluetooth connection lost. Now connected over Wi-Fi.");

    /// <summary>How long the status row shows one.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(6);
}
