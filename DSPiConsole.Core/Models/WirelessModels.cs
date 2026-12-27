using System;
using System.Globalization;
using System.Linq;
using System.Text;
using DSPiConsole.Core.Link;

namespace DSPiConsole.Core.Models;

// Settings > Wireless on radio builds (firmware 1.1.7): the device's Wi-Fi
// network, Wi-Fi control and the wireless reset. Port of the macOS Console's
// WiFiAdoption.swift (reply layouts, errors) and WirelessSettingsView.swift
// (copy), Mac 34ebb84..5b3fab0. Wire layouts follow the firmware
// (vendor/vc_page_radio.c, wireless.c, radio/wifi_join.c). Copy follows Mac
// Documentation/wifi_device_ux_shape.md sections 2.1 and 3 with "Mac" changed
// to "PC" (or "computer" where the other party may be either).

/// <summary>RADIO.WIFI_STATUS byte 0 (radio/wifi_join.h, append only).</summary>
public enum WifiJoinState : byte { Off = 0, WaitRadio = 1, Joining = 2, Joined = 3, RetryWait = 4, Failed = 5 }

/// <summary>RADIO.WIFI_STATUS byte 1 (radio/wifi_join.h, append only).</summary>
public enum WifiJoinReason : byte
{
    None = 0, NotFound = 1, AuthFailed = 2, Handshake = 3, JoinFailed = 4, Timeout = 5,
    LinkLost = 6, Ioctl = 7, BadConfig = 8, Radio = 9,
}

/// <summary>RADIO.WIFI_COMMIT security byte.</summary>
public enum WifiSecurity : byte { Auto = 0, Open = 1, Wpa2 = 2, Wpa3 = 3, Wpa2Wpa3 = 4 }

/// <summary>Whether the device holds a control token, and whether this PC has
/// it. The token cannot be read back, so "this PC" means the token store holds
/// one for the serial, not that the two were compared.</summary>
public enum WifiTokenState { NotSet, SetOnThisPc, SetByAnotherComputer }

/// <summary>Where a join is up to, for the progress line.</summary>
public enum WifiJoinStage { SendingNetwork, Saving, Connecting, WaitingForAddress }

/// <summary>Text colours the page maps to brushes.</summary>
public enum WirelessTint { Secondary, Green, Orange, Red }

/// <summary>The page section a failure shows under.</summary>
public enum WirelessArea { Network, Control, Reset }

public static class WifiJoinReasonText
{
    public static string Text(this WifiJoinReason reason) => reason switch
    {
        WifiJoinReason.None => "the device gave no reason",
        WifiJoinReason.NotFound => "the network was not found",
        WifiJoinReason.AuthFailed => "the network did not accept the password",
        WifiJoinReason.Handshake => "the security check with the router failed",
        WifiJoinReason.JoinFailed => "the router refused the connection",
        WifiJoinReason.Timeout => "connecting took too long",
        WifiJoinReason.LinkLost => "the connection was lost",
        WifiJoinReason.Ioctl => "the device's Wi-Fi radio refused the request",
        WifiJoinReason.BadConfig => "the saved network settings cannot be used",
        WifiJoinReason.Radio => "the device's Wi-Fi radio restarted",
        _ => $"error code {(byte)reason}",
    };
}

/// <summary>RADIO.WIFI_STATUS (40 B): u8 state, reason, security, flags; i8
/// RSSI; u8 channel; u8[6] BSSID; u16 attempts, joins, losses; ...</summary>
public sealed record WifiStatus(WifiJoinState State, WifiJoinReason Reason, byte Flags, sbyte Rssi, byte Channel,
    ushort Attempts, ushort Joins, ushort Losses)
{
    public const int Length = 40;

    /// <summary>Flag 1: a network is stored.</summary>
    public bool NetworkStored => (Flags & 0x01) != 0;
    /// <summary>Flag 2: the join logic is enabled.</summary>
    public bool Enabled => (Flags & 0x02) != 0;
    /// <summary>Flag 4: a radio settings flash write is queued.</summary>
    public bool WritePending => (Flags & 0x04) != 0;
    /// <summary>Flag 8: a WIFI_SSID / WIFI_PASSPHRASE stage is open (wiped after 10 s).</summary>
    public bool StageOpen => (Flags & 0x08) != 0;

    public static WifiStatus? FromReply(ReadOnlySpan<byte> b)
    {
        if (b.Length < Length) return null;
        return new WifiStatus((WifiJoinState)b[0], (WifiJoinReason)b[1], b[3], unchecked((sbyte)b[4]), b[5],
            (ushort)(b[12] | b[13] << 8), (ushort)(b[14] | b[15] << 8), (ushort)(b[16] | b[17] << 8));
    }
}

/// <summary>RADIO.CTRL_CONFIG (GET 8 B): u8 stored enable bits, flags; u16
/// stored port (0 default), port in use; u8 queued bits, 0. SET 4 B: u8 enable
/// bits, u8 0, u16 port (0 default, else 1024 or above).</summary>
public sealed record WifiControlConfig(byte Bits, byte Flags, ushort StoredPort, ushort PortInUse)
{
    public const int Length = 8;
    /// <summary>Enable bits: 1 UDP, 2 BLE, 4 open mode (no token check).</summary>
    public const byte UdpBit = 0x01, BleBit = 0x02, OpenBit = 0x04;
    /// <summary>The firmware's UDP control port (ctrl_wire.h CTRL_WIRE_PORT_DEFAULT).</summary>
    public const ushort DefaultPort = 43715;

    public bool TokenProvisioned => (Flags & 0x01) != 0;
    public bool WritePending => (Flags & 0x02) != 0;
    public bool UdpLive => (Flags & 0x04) != 0;
    public bool OpenLive => (Flags & 0x08) != 0;
    public bool BleLive => (Flags & 0x10) != 0;

    /// <summary>Byte 6: the switches of a write still queued (meaningful only
    /// while <see cref="WritePending"/>). The queued port is not reported.</summary>
    public byte QueuedBits { get; init; }

    /// <summary>The switches the device will hold: a queued write's while one
    /// is waiting, else the stored ones (as Bluetooth and AirPlay read).</summary>
    public byte BitsToHold => WritePending ? QueuedBits : Bits;

    public static WifiControlConfig? FromReply(ReadOnlySpan<byte> b)
    {
        if (b.Length < Length) return null;
        return new WifiControlConfig(b[0], b[1], (ushort)(b[2] | b[3] << 8), (ushort)(b[4] | b[5] << 8)) { QueuedBits = b[6] };
    }

    public static byte[] Payload(byte bits, ushort port) => new[] { bits, (byte)0, (byte)port, (byte)(port >> 8) };
}

/// <summary>RADIO.BLE_STATUS (52 B): u8 flags, ...; u8[6] the device's own
/// Bluetooth address at 4, most significant byte first; ...</summary>
/// <param name="Address">12 hex digits; null until the device has made one,
/// which it does when Bluetooth control first goes on.</param>
public sealed record BleControlStatus(byte Flags, string? Address)
{
    public const int Length = 52;

    public static BleControlStatus? FromReply(ReadOnlySpan<byte> b) =>
        b.Length < Length ? null
        : new BleControlStatus(b[0], (b[0] & 0x20) != 0 ? Convert.ToHexString(b.Slice(4, 6)) : null);
}

/// <summary>RADIO.WIFI_COUNTRY (6 B): char[2] stored, which means nothing since
/// the firmware fixes the country, char[2] in use, u8 flags, 0.</summary>
/// <param name="Refused">The radio refused the firmware's country and runs on
/// the worldwide channels (XX).</param>
public sealed record WifiCountry(string InUse, bool Refused)
{
    public const int Length = 6;

    public static WifiCountry? FromReply(ReadOnlySpan<byte> b) =>
        b.Length < Length || !char.IsAsciiLetterUpper((char)b[2]) || !char.IsAsciiLetterUpper((char)b[3]) ? null
        : new WifiCountry(Encoding.ASCII.GetString(b.Slice(2, 2)), (b[4] & 0x01) != 0);

    /// <summary>"Germany (DE)", or "Worldwide (XX)".</summary>
    public string Text
    {
        get
        {
            if (InUse == "XX") return "Worldwide (XX)";
            try { return $"{new RegionInfo(InUse).EnglishName} ({InUse})"; }
            catch (ArgumentException) { return InUse; }
        }
    }
}

/// <summary>Reply layouts of the other RADIO reads Settings > Wireless makes.</summary>
public static class RadioReplies
{
    public const int StatusLength = 32, SsidLength = 33, NetStatusLength = 68, SerialLength = 16;

    /// <summary>RADIO.STATUS bytes 12-17: the radio MAC, lower-case, colon separated.</summary>
    public static string? Mac(ReadOnlySpan<byte> status) =>
        status.Length < 18 ? null : MacString(status.Slice(12, 6));

    public static string MacString(ReadOnlySpan<byte> six)
    {
        var parts = new string[six.Length];
        for (int i = 0; i < six.Length; i++) parts[i] = six[i].ToString("x2");
        return string.Join(":", parts);
    }

    public static string NormalizedMac(string mac) => mac.Trim().ToLowerInvariant().Replace('-', ':');

    /// <summary>RADIO.WIFI_SSID GET: u8 length, SSID[32]. Null when none is stored.</summary>
    public static string? Ssid(ReadOnlySpan<byte> b)
    {
        if (b.Length < 1 || b[0] == 0) return null;
        int n = Math.Min(b[0], (byte)32);
        if (b.Length < 1 + n) return null;
        return Encoding.UTF8.GetString(b.Slice(1, n));
    }

    /// <summary>RADIO.NET_STATUS: the address in use (flags byte 1 bit 2), dotted.</summary>
    public static string? IpAddress(ReadOnlySpan<byte> b)
    {
        if (b.Length < 8 || (b[1] & 0x02) == 0) return null;
        return $"{b[4]}.{b[5]}.{b[6]}.{b[7]}";
    }

    /// <summary>SYS.SERIAL: ASCII, NUL padded.</summary>
    public static string? Serial(ReadOnlySpan<byte> b)
    {
        int end = b.IndexOf((byte)0);
        var s = Encoding.ASCII.GetString(end < 0 ? b : b[..end]).Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>What Settings > Wireless shows for one device's radio.</summary>
public sealed record RadioSnapshot
{
    public string Serial { get; init; } = "";
    /// <summary>Lower-case, colon separated.</summary>
    public string Mac { get; init; } = "";
    public WifiJoinState WifiState { get; init; }
    public WifiJoinReason WifiReason { get; init; }
    /// <summary>The stored "join this network" switch (RADIO.WIFI_ENABLE).</summary>
    public bool WifiEnabled { get; init; }
    /// <summary>The stored network, null when none.</summary>
    public string? Ssid { get; init; }
    /// <summary>Only while joined.</summary>
    public int? Rssi { get; init; }
    public int? Channel { get; init; }
    /// <summary>Only while the device holds a DHCP address.</summary>
    public string? IpAddress { get; init; }
    /// <summary>The country in use; null when not answered.</summary>
    public WifiCountry? Country { get; init; }
    /// <summary>A radio settings write is not in flash yet.</summary>
    public bool Saving { get; init; }
    /// <summary>The UDP enable bit, and whether the UDP service is running.</summary>
    public bool ControlEnabled { get; init; }
    public bool ControlLive { get; init; }
    public WifiTokenState TokenState { get; init; }
    /// <summary>Port in use, and the stored one (0 means the default).</summary>
    public ushort Port { get; init; }
    public ushort StoredPort { get; init; }
    /// <summary>The open mode bit (any client, no token) and whether it is live.</summary>
    public bool OpenMode { get; init; }
    public bool OpenModeLive { get; init; }
    /// <summary>The Bluetooth LE control bit, which another Console may have
    /// set, and whether the service is running.</summary>
    public bool BluetoothControlEnabled { get; init; }
    public bool BluetoothControlLive { get; init; }
    /// <summary>The firmware offers it at all.</summary>
    public bool BluetoothControlSupported { get; init; }
    /// <summary>The device's own Bluetooth address (<see cref="BleControlStatus.Address"/>).</summary>
    public string? BluetoothAddress { get; init; }

    /// <summary>The device is on its way onto its network, or waits for an address there.</summary>
    public bool Connecting => WifiEnabled && Ssid != null
        && (WifiState is WifiJoinState.Joining or WifiJoinState.WaitRadio
            || (WifiState == WifiJoinState.Joined && IpAddress == null));
}

public enum WirelessErrorKind
{
    WrongPassphrase, NetworkNotFound, NoAddress, JoinFailed, RadioAbsent, TokenUnknownHere, DeviceRefused,
    TimedOut, NotOverUsb, InvalidSsid, InvalidPassphrase, InvalidPort, TokenStoreUnavailable,
    /// <summary>The device went away (unplugged, reset) before the action finished.</summary>
    Disconnected,
    /// <summary>The SET was accepted but the flash write was still queued at the deadline.</summary>
    StillSaving,
    /// <summary>"Join this network" is off, so the device will not try to join.</summary>
    WifiOff,
    BluetoothUnsupported,
}

/// <summary>Why a Wireless action failed. <see cref="Refusal"/> is the device's
/// reason in words, for <see cref="WirelessErrorKind.DeviceRefused"/>.</summary>
public sealed record WirelessFailure(WirelessErrorKind Kind, WifiJoinReason JoinReason = WifiJoinReason.None,
    LinkStatus? Status = null, string? Refusal = null)
{
    public static WirelessFailure Of(WirelessErrorKind kind) => new(kind);

    public string UserMessage => Kind switch
    {
        WirelessErrorKind.WrongPassphrase => "The network did not accept the password. Check it and try again.",
        WirelessErrorKind.NetworkNotFound => "The device could not find that network. Check the network name, and that the device is in range of it.",
        WirelessErrorKind.NoAddress => "The device connected to the network, but the router gave it no IP address.",
        WirelessErrorKind.JoinFailed => $"The device could not connect to the network: {JoinReason.Text()}.",
        WirelessErrorKind.RadioAbsent => "This device has no Wi-Fi, or its firmware does not support it.",
        WirelessErrorKind.TokenUnknownHere =>
            "Wireless control of this device was set up on another computer. Replace the access key to control it from this PC.",
        WirelessErrorKind.DeviceRefused => $"The device refused the change: {Refusal ?? "it gave no reason"}.",
        WirelessErrorKind.TimedOut => "The device did not finish the change in time. Try again.",
        WirelessErrorKind.NotOverUsb => "Connect the device over USB to change its Wi-Fi settings.",
        WirelessErrorKind.InvalidSsid => "A network name can have up to 32 characters, and cannot be empty. Accented letters and symbols count as two or more.",
        WirelessErrorKind.InvalidPassphrase =>
            "A Wi-Fi password has 8 to 63 characters (unaccented letters, digits, spaces and symbols), or exactly 64 hexadecimal digits (0 to 9 and A to F).",
        WirelessErrorKind.InvalidPort => "The network port must be 1024 or higher.",
        WirelessErrorKind.TokenStoreUnavailable => "The access key could not be saved on this PC.",
        WirelessErrorKind.Disconnected =>
            "The device was disconnected before the change finished. Reconnect it over USB and check this page.",
        WirelessErrorKind.StillSaving => "The device is still saving the change. Check this page again in a moment.",
        WirelessErrorKind.WifiOff => $"The network was saved, but \"{Wireless.JoinSwitchTitle}\" is off, so the device does not use it. Turn it on to connect.",
        WirelessErrorKind.BluetoothUnsupported => "This device's firmware does not support control over Bluetooth.",
        _ => "Something went wrong.",
    };

    /// <summary>The device answered the request with a refusal (nothing queued).</summary>
    public bool IsRefusal => Kind == WirelessErrorKind.DeviceRefused;
}

/// <summary>Copy, wording rules and validation for Settings > Wireless.</summary>
public static class Wireless
{
    // ── Page copy ──
    public const string PageTitle = "Wi-Fi";
    public const string NetworkSection = "Wi-Fi network";
    /// <summary>The control section, wider where the firmware has Bluetooth control too.</summary>
    public static string ControlSection(bool bluetooth) => bluetooth ? "Control over Wi-Fi and Bluetooth" : "Control over Wi-Fi";
    public const string OverWifiBanner =
        "Connect the device over USB to change these settings. A change made over Wi-Fi could cut off this PC's own connection.";
    public const string OverBluetoothBanner =
        "Connect the device over USB to change these settings. A change made over Bluetooth could cut off this PC's own connection.";
    /// <summary>Reached through a hub.</summary>
    public static string NotOverUsbBanner(bool bluetoothControl) => bluetoothControl
        ? "Connect the device over USB to change its wireless settings."
        : WirelessFailure.Of(WirelessErrorKind.NotOverUsb).UserMessage;
    public const string RadioAbsentText =
        "The device's Wi-Fi and Bluetooth radio did not start. Restart the device. If that does not help, reinstall the firmware.";
    public const string Footer =
        "These settings can only be changed over USB. While the device is connected over Wi-Fi or Bluetooth you can only view them, so a change can never cut off the connection.";
    public const string WiredOnlyHelp = "This is only possible while the device is connected over USB.";
    /// <summary>Heads a section whose every write the device refuses over Wi-Fi.</summary>
    public const string WiredOnlySectionCaption = "Connect the device over USB to change these settings.";
    /// <summary>The firmware install, disabled over Wi-Fi.</summary>
    public const string FirmwareOverWifiHelp = "Connect the device over USB to install firmware.";
    public const string NoNetwork = "The device has no Wi-Fi network set up";
    public const string NoToken = "No access key has been created yet";
    public const string ConnectedOverWifi = "Connected over Wi-Fi";
    public const string ConnectedOverBluetooth = "Connected over Bluetooth";
    public const string JoinSwitchTitle = "Connect to this Wi-Fi network";
    public const string JoinSwitchDetail = "When off, the device stops using Wi-Fi but remembers the network.";
    public const string ControlTitle = "Allow control over Wi-Fi";
    public const string ControlDetail = "Lets DSPi Console on this PC control the device over Wi-Fi.";
    public const string ControlInactiveUntilJoined = "This starts working once the device is connected to a Wi-Fi network.";
    public const string BluetoothControlTitle = "Allow control over Bluetooth";
    public const string BluetoothControlDetail =
        "Lets DSPi Console on this PC control the device over Bluetooth when neither USB nor Wi-Fi is available.";
    public const string PcBluetoothOff = "Bluetooth is turned off on this PC, so it cannot reach the device that way.";
    public const string PcBluetoothDenied = "Windows does not allow DSPi Console to use Bluetooth.";
    public const string PcBluetoothNone = "This PC does not have Bluetooth Low Energy, so it can only reach the device over USB or Wi-Fi.";
    public const string TokenTitle = "Access key for wireless control";
    public const string TokenSetHere = "This PC has the key and can control the device";
    public const string TokenSetElsewhere =
        "The key was created on another computer. Replace it to control the device from this PC; the other computer then loses access.";
    public const string TokenOpenText = "No key is needed while any computer or app is allowed";
    public const string TokenKeptText = "This PC has the key, but none is needed while any computer or app is allowed";
    public const string PortTitle = "Network port for Wi-Fi control";
    public const string PortDetail = "The UDP port number at which the device accepts control over Wi-Fi.";
    public const string ResetTitle = "Reset all wireless settings";
    public const string ResetDetail =
        "Removes the Wi-Fi network, the access key and every Bluetooth pairing. Also turns off control over Wi-Fi and Bluetooth, and the Bluetooth input.";
    public const string ResetButton = "Reset wireless settings...";
    public const string SavedToDevice = "The change was saved to the device";
    public const string SavingToDevice = "Saving the change to the device...";
    public const string ResetDone = "The wireless settings were reset";

    // ── Confirmations ──
    public const string RegenerateTitle = "Replace the access key for wireless control?";
    public const string RegenerateMessage =
        "Any other computer that uses the current key can no longer control this device wirelessly until it is set up again over USB.";
    public const string RegenerateAction = "Replace access key";
    public const string OpenModeAlertAction = "Allow without a key";
    public const string ResetAlertTitle = "Reset all wireless settings?";
    public static string ResetAlertMessage(bool bluetoothControl) =>
        "This removes the saved Wi-Fi network, the access key and every Bluetooth pairing. It also turns off control over Wi-Fi and Bluetooth, and the Bluetooth input.\n\nThis PC can no longer reach this DSPi over "
        + (bluetoothControl ? "Wi-Fi or Bluetooth until control over them" : "Wi-Fi until control over Wi-Fi")
        + " is turned on again over USB. Once it is, any computer or app can control this DSPi until you require the access key again. Each phone or other device that was paired must also forget this DSPi in its own Bluetooth settings before it can pair again.";
    public const string ResetAlertAction = "Reset wireless settings";

    // ── Join dialog ──
    public const string JoinTitle = "Connect the device to a Wi-Fi network";
    public const string JoinAction = "Connect to network";
    public const string ForgetNetworkAction = "Forget this network";

    /// <summary>The Security picker's entries, in order.</summary>
    public static readonly (WifiSecurity Value, string Label)[] SecurityChoices =
    {
        (WifiSecurity.Auto, "Detect automatically"), (WifiSecurity.Open, "No password (open network)"), (WifiSecurity.Wpa2, "WPA2"),
        (WifiSecurity.Wpa3, "WPA3"), (WifiSecurity.Wpa2Wpa3, "WPA2 or WPA3"),
    };

    // ── Wording rules ──

    public const string CountryCaption = "Fixed in the firmware. It decides which Wi-Fi channels the device may use.";
    public const string CountryRefusedNote =
        "The device could not use the country set in its firmware, so it uses only the channels allowed worldwide. It may not find networks on other channels.";

    /// <summary>Copy for the open mode row and its question. Open mode covers
    /// every control link that is on.</summary>
    public sealed record OpenModeCopy(string Title, string Caption, string AlertTitle, string AlertMessage);

    public static OpenModeCopy OpenModeText(bool wifi, bool bluetooth)
    {
        var where = (wifi, bluetooth) switch
        {
            (false, true) => "in Bluetooth range",
            (true, true) => "on the same network or in Bluetooth range",
            _ => "on the same network",
        };
        return new OpenModeCopy("Let any computer or app control this device",
            $"When on, no access key is needed: any computer or app {where} can control this DSPi.",
            $"Let any computer or app {where} control this DSPi?",
            $"Any computer or app {where} can then control this DSPi without an access key. Only one can control it at a time, and any of them can take control from another.\n\nTurn this off to require the access key again.");
    }

    /// <summary>How the page reads the device again on its own: soon while a
    /// write waits for flash, slowly while it connects, since the device does
    /// not announce the address. Null once there is nothing to wait for.</summary>
    public static (TimeSpan Every, int Times)? FollowUp(RadioSnapshot s) =>
        s.Saving ? (TimeSpan.FromMilliseconds(250), 24)
        : s.Connecting ? (TimeSpan.FromSeconds(2), 15)
        : null;

    /// <summary>A failed join the device has completed since.</summary>
    public static bool JoinedAfterAll(WirelessFailure failure, RadioSnapshot s) =>
        failure.Kind is WirelessErrorKind.WrongPassphrase or WirelessErrorKind.NetworkNotFound
            or WirelessErrorKind.NoAddress or WirelessErrorKind.JoinFailed
        && s.WifiState == WifiJoinState.Joined && s.IpAddress != null;

    /// <summary>good at -60 dBm or better, fair -61 to -72, weak below.</summary>
    public static string SignalWord(int rssi) => rssi >= -60 ? "good" : rssi >= -72 ? "fair" : "weak";

    public static string JoiningText(WifiJoinStage stage, string? ssid) => stage switch
    {
        WifiJoinStage.SendingNetwork => "Sending the network details to the device...",
        WifiJoinStage.Saving => SavingToDevice,
        _ => $"Connecting to {ssid ?? "the network"}...",
    };

    /// <summary>The Network row's status line.</summary>
    public static (string Text, WirelessTint Tint) NetworkStatus(RadioSnapshot s)
    {
        if (s.Ssid is not { } ssid) return (NoNetwork, WirelessTint.Secondary);
        if (!s.WifiEnabled) return ("Wi-Fi is off, so the device is not connected to any network.", WirelessTint.Secondary);
        switch (s.WifiState)
        {
            case WifiJoinState.Joined:
                if (s.IpAddress == null) return ("Connected, waiting for an IP address from the router", WirelessTint.Orange);
                var text = "Connected.";
                if (s.Rssi is { } rssi) text += $" Signal strength: {SignalWord(rssi)} ({rssi} dBm).";
                if (s.Channel is { } ch) text += $" Wi-Fi channel: {ch}.";
                return (text, WirelessTint.Secondary);
            case WifiJoinState.Joining:
            case WifiJoinState.WaitRadio:
                return ($"Connecting to {ssid}...", WirelessTint.Secondary);
            case WifiJoinState.RetryWait:
                return ($"Trying to connect to {ssid} again: {s.WifiReason.Text()}.", WirelessTint.Orange);
            case WifiJoinState.Failed:
                return ($"Could not connect to {ssid}: {s.WifiReason.Text()}.", WirelessTint.Red);
            default:
                return (ssid, WirelessTint.Secondary);
        }
    }

    /// <summary>"Choose network..." with none stored, else "Change network...".</summary>
    public static string NetworkButton(string? ssid, bool reachedOverWifi = false) =>
        ssid == null && !reachedOverWifi ? "Choose network..." : "Change network...";

    /// <summary>A control switch's pill: green while the service runs,
    /// orange while stored on but not running.</summary>
    public static (string Word, WirelessTint Tint) Pill(bool live, bool configEnabled) =>
        live ? ("Ready to use", WirelessTint.Green)
        : configEnabled ? ("Not ready yet", WirelessTint.Orange)
        : ("Turned off", WirelessTint.Secondary);

    /// <summary>The orange line under the control switch, or null.</summary>
    public static string? ControlWarning(bool enabled, bool live, WifiJoinState state) =>
        enabled && !live && state != WifiJoinState.Joined ? ControlInactiveUntilJoined : null;

    /// <summary>The Access Token row's text.</summary>
    public static (string Text, WirelessTint Tint) TokenText(WifiTokenState state, bool openMode)
    {
        if (openMode && state != WifiTokenState.SetOnThisPc) return (TokenOpenText, WirelessTint.Secondary);
        return state switch
        {
            WifiTokenState.SetOnThisPc => (openMode ? TokenKeptText : TokenSetHere, WirelessTint.Secondary),
            WifiTokenState.SetByAnotherComputer => (TokenSetElsewhere, WirelessTint.Orange),
            _ => (NoToken, WirelessTint.Secondary),
        };
    }

    /// <summary>What the Access key button does.</summary>
    public static string TokenButton(WifiTokenState state) => state == WifiTokenState.NotSet ? "Create access key" : "Replace access key";

    /// <summary>"43715 (default)" for the default port, else the number.</summary>
    public static string PortText(ushort port, ushort storedPort)
    {
        int p = port != 0 ? port : WifiControlConfig.DefaultPort;
        return storedPort == 0 ? $"{p} (default)" : $"{p}";
    }

    /// <summary>The red line for a failure, and the section it belongs under.
    /// <paramref name="lastAction"/> places failures that could come from any
    /// action; a reset's failure goes under the reset row.</summary>
    public static (string Text, string? Tooltip, WirelessArea Area) FailureLine(WirelessFailure failure, WirelessArea lastAction,
        string? ssid)
    {
        var name = ssid ?? "the network";
        return failure.Kind switch
        {
            WirelessErrorKind.WrongPassphrase =>
                (failure.UserMessage, null, WirelessArea.Network),
            WirelessErrorKind.NetworkNotFound =>
                ($"The device could not find {name}. Check the network name, and that the device is in range of it.", null, WirelessArea.Network),
            WirelessErrorKind.NoAddress =>
                ($"The device connected to {name}, but the router gave it no IP address. Check that the router gives out addresses automatically (DHCP).", null, WirelessArea.Network),
            WirelessErrorKind.JoinFailed => ($"Could not connect to {name}: {failure.JoinReason.Text()}.", null, WirelessArea.Network),
            WirelessErrorKind.InvalidSsid or WirelessErrorKind.InvalidPassphrase =>
                (failure.UserMessage, null, WirelessArea.Network),
            WirelessErrorKind.TokenUnknownHere or WirelessErrorKind.TokenStoreUnavailable or WirelessErrorKind.InvalidPort =>
                (failure.UserMessage, null, WirelessArea.Control),
            _ => (failure.UserMessage, null, lastAction),
        };
    }

    // ── Join dialog validation (firmware wifi_creds_check, radio_store_finish) ──

    /// <summary>Why the join dialog's values cannot be sent, or null when they
    /// can. Name: 1 to 32 UTF-8 bytes. Password: empty (an open network, with
    /// Automatic or None), 8 to 63 printable ASCII characters, or 64 hex digits
    /// (a PMK, which WPA3 cannot use).</summary>
    public static WirelessErrorKind? ValidateJoin(string ssid, string password, WifiSecurity security)
    {
        int n = Encoding.UTF8.GetByteCount(ssid);
        if (n < 1 || n > 32) return WirelessErrorKind.InvalidSsid;
        if (security != WifiSecurity.Open && !PassphraseOk(password, security)) return WirelessErrorKind.InvalidPassphrase;
        return null;
    }

    public static bool CanJoin(string ssid, string password, WifiSecurity security) =>
        ValidateJoin(ssid, password, security) == null;

    private static bool PassphraseOk(string password, WifiSecurity security)
    {
        if (password.Length == 0) return security == WifiSecurity.Auto;
        if (password.Length is >= 8 and <= 63) return password.All(c => c is >= ' ' and <= '~');
        // 64 hex digits become a PMK, which only WPA2 (or Automatic, stored as WPA2) can use.
        return password.Length == 64 && password.All(Uri.IsHexDigit)
               && security is WifiSecurity.Auto or WifiSecurity.Wpa2;
    }

    /// <summary>The security byte to commit. The firmware's stage starts from the
    /// stored record, so Automatic with no password keeps the stored key. That is
    /// right for the same network; any other is joined as open, which clears it.</summary>
    public static WifiSecurity CommitSecurity(WifiSecurity security, string password, bool sameNetwork) =>
        security == WifiSecurity.Auto && password.Length == 0 && !sameNetwork ? WifiSecurity.Open : security;
}
