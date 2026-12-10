using System;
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
public enum WifiJoinStage { SettingCountry, SendingNetwork, Saving, Connecting, WaitingForAddress }

/// <summary>Text colours the page maps to brushes.</summary>
public enum WirelessTint { Secondary, Green, Orange, Red }

/// <summary>The page section a failure shows under.</summary>
public enum WirelessArea { Network, Control, Reset }

public static class WifiJoinReasonText
{
    public static string Text(this WifiJoinReason reason) => reason switch
    {
        WifiJoinReason.None => "no reason given",
        WifiJoinReason.NotFound => "network not found",
        WifiJoinReason.AuthFailed => "authentication failed",
        WifiJoinReason.Handshake => "the security handshake failed",
        WifiJoinReason.JoinFailed => "the network refused the join",
        WifiJoinReason.Timeout => "the join took too long",
        WifiJoinReason.LinkLost => "the connection was lost",
        WifiJoinReason.Ioctl => "the radio refused the request",
        WifiJoinReason.BadConfig => "the stored settings are unusable",
        WifiJoinReason.Radio => "the radio restarted",
        _ => $"reason {(byte)reason}",
    };
}

/// <summary>RADIO.WIFI_STATUS (40 B): u8 state, reason, security, flags; i8
/// RSSI; u8 channel; u8[6] BSSID; u16 attempts, joins, losses; ...</summary>
public sealed record WifiStatus(WifiJoinState State, WifiJoinReason Reason, byte Flags, sbyte Rssi, byte Channel,
    ushort Attempts, ushort Joins)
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
            (ushort)(b[12] | b[13] << 8), (ushort)(b[14] | b[15] << 8));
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
    public bool UdpStored => (Bits & UdpBit) != 0;
    public bool OpenStored => (Bits & OpenBit) != 0;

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
    /// <summary>The stored UDP enable bit, and whether the UDP service is running.</summary>
    public bool ControlEnabled { get; init; }
    public bool ControlLive { get; init; }
    public WifiTokenState TokenState { get; init; }
    /// <summary>Port in use, and the stored one (0 means the default).</summary>
    public ushort Port { get; init; }
    public ushort StoredPort { get; init; }
    /// <summary>The stored open mode bit (any client, no token) and whether it is live.</summary>
    public bool OpenMode { get; init; }
    public bool OpenModeLive { get; init; }
}

public enum WirelessErrorKind
{
    WrongPassphrase, NetworkNotFound, NoAddress, JoinFailed, RadioAbsent, TokenUnknownHere, DeviceRefused,
    TimedOut, NotOverUsb, InvalidSsid, InvalidPassphrase, InvalidCountry, InvalidPort, TokenStoreUnavailable,
    /// <summary>The device went away (unplugged, reset) before the action finished.</summary>
    Disconnected,
    /// <summary>The SET was accepted but the flash write was still queued at the deadline.</summary>
    StillSaving,
    /// <summary>"Join this network" is off, so the device will not try to join.</summary>
    WifiOff,
}

/// <summary>Why a Wireless action failed. <see cref="Refusal"/> is the device's
/// reason in words, for <see cref="WirelessErrorKind.DeviceRefused"/>.</summary>
public sealed record WirelessFailure(WirelessErrorKind Kind, WifiJoinReason JoinReason = WifiJoinReason.None,
    LinkStatus? Status = null, string? Refusal = null)
{
    public static WirelessFailure Of(WirelessErrorKind kind) => new(kind);

    public string UserMessage => Kind switch
    {
        WirelessErrorKind.WrongPassphrase => "The network rejected the passphrase. Check it and try again.",
        WirelessErrorKind.NetworkNotFound => "The device could not find that network. Check the name and that it is in range.",
        WirelessErrorKind.NoAddress => "The device joined the network but did not get an address from it.",
        WirelessErrorKind.JoinFailed => $"The device could not join the network ({JoinReason.Text()}).",
        WirelessErrorKind.RadioAbsent => "This device has no Wi-Fi radio, or its firmware was built without one.",
        WirelessErrorKind.TokenUnknownHere =>
            "Wi-Fi control on this device was set up from another computer. Replace its access token to control it from this PC.",
        WirelessErrorKind.DeviceRefused => $"The device refused the change: {Refusal ?? "status unknown"}.",
        WirelessErrorKind.TimedOut => "The device did not finish in time. Try again.",
        WirelessErrorKind.NotOverUsb => "Connect the device over USB to change its Wi-Fi settings.",
        WirelessErrorKind.InvalidSsid => "A network name is 1 to 32 bytes long.",
        WirelessErrorKind.InvalidPassphrase =>
            "A passphrase is 8 to 63 characters (letters, digits, spaces and symbols), or 64 hexadecimal digits.",
        WirelessErrorKind.InvalidCountry => "A country code is two letters.",
        WirelessErrorKind.InvalidPort => "The port must be 1024 or above.",
        WirelessErrorKind.TokenStoreUnavailable => "The access token could not be saved on this PC.",
        WirelessErrorKind.Disconnected =>
            "The device was disconnected before the change finished. Reconnect it over USB and check this page.",
        WirelessErrorKind.StillSaving => "The device is still saving. Check this page again in a moment.",
        WirelessErrorKind.WifiOff => "The network was saved, but Join this network is off, so the device will not join it. Turn it on to connect.",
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
    public const string NetworkSection = "Wi-Fi Network";
    public const string ControlSection = "Wi-Fi Control";
    public const string OverWifiBanner =
        "Connect the device over USB to change wireless settings. Changes made over Wi-Fi could cut off the connection they travel on.";
    public const string RadioAbsentText =
        "The radio did not start. Restart the device; if this persists, reinstall the firmware.";
    public const string Footer =
        "Wireless settings change only over USB. Over Wi-Fi this page is read-only, so a setting can never cut off the link it travels on.";
    public const string WiredOnlyHelp = "Available over USB only.";
    /// <summary>Heads a section whose every write the device refuses over Wi-Fi.</summary>
    public const string WiredOnlySectionCaption = "Connect over USB to change these settings.";
    /// <summary>The firmware install, disabled over Wi-Fi.</summary>
    public const string FirmwareOverWifiHelp = "Connect the device over USB to install firmware.";
    public const string NotSet = "Not set";
    public const string ConnectedOverWifi = "Connected over Wi-Fi";
    public const string JoinSwitchTitle = "Join This Network";
    public const string JoinSwitchDetail = "Off keeps the network stored but leaves Wi-Fi idle.";
    public const string ControlTitle = "Enable Wi-Fi Control";
    public const string ControlDetail = "Lets this PC control the device over Wi-Fi.";
    public const string ControlInactiveUntilJoined = "Inactive until the device joins a network.";
    public const string OpenModeTitle = "Allow Any Console on This Network";
    public const string OpenModeCaption = "No access token is needed, so anything on this network can control this DSPi.";
    public const string TokenTitle = "Access Token";
    public const string TokenSetHere = "Set on this PC";
    public const string TokenSetElsewhere =
        "Set by another computer. Regenerate to control it from this PC; the other computer then loses access.";
    public const string TokenOpenText = "Not needed while any Console is allowed";
    public const string TokenKeptText = "Set on this PC. Not needed while any Console is allowed.";
    public const string PortTitle = "Port";
    public const string PortDetail = "UDP port the device listens on.";
    public const string ResetTitle = "Reset Wireless Settings";
    public const string ResetDetail =
        "Removes the network, turns off Wi-Fi control and the Bluetooth input, and forgets every Bluetooth pairing.";
    public const string ResetButton = "Reset...";
    public const string SavedToDevice = "Saved to the device";
    public const string SavingToDevice = "Saving to the device...";
    public const string ResetDone = "Wireless settings reset";

    // ── Confirmations ──
    public const string RegenerateTitle = "Replace the access token?";
    public const string RegenerateMessage =
        "Any other computer using the current token loses Wi-Fi access to this device until it is set up again over USB.";
    public const string RegenerateAction = "Replace";
    public const string OpenModeAlertTitle = "Allow any Console on this network?";
    public const string OpenModeAlertMessage =
        "Any computer or app on this network can then control this DSPi without an access token. Only one can control it at a time, and any of them can take control from another.\n\nTurn this off to require the access token again.";
    public const string OpenModeAlertAction = "Allow";
    public const string ResetAlertTitle = "Reset wireless settings?";
    public const string ResetAlertMessage =
        "This removes the stored Wi-Fi network, turns off Wi-Fi control and the Bluetooth input, forgets every Bluetooth pairing and sets the country back to automatic.\n\nThis PC can no longer reach this DSPi over Wi-Fi until Wi-Fi control is turned on again over USB. Each Bluetooth device must also forget this DSPi in its own Bluetooth settings before it can pair again.";
    public const string ResetAlertAction = "Reset";

    // ── Join dialog ──
    public const string JoinTitle = "Join a Wi-Fi Network";
    public const string JoinAction = "Join";
    public const string ForgetNetworkAction = "Forget Network";
    public const string CountryHelp = "Two-letter country code, for the channels the radio may use.";

    /// <summary>The Security picker's entries, in order.</summary>
    public static readonly (WifiSecurity Value, string Label)[] SecurityChoices =
    {
        (WifiSecurity.Auto, "Automatic"), (WifiSecurity.Open, "None"), (WifiSecurity.Wpa2, "WPA2"),
        (WifiSecurity.Wpa3, "WPA3"), (WifiSecurity.Wpa2Wpa3, "WPA2/WPA3"),
    };

    // ── Wording rules ──

    /// <summary>good at -60 dBm or better, fair -61 to -72, weak below.</summary>
    public static string SignalWord(int rssi) => rssi >= -60 ? "good" : rssi >= -72 ? "fair" : "weak";

    public static string JoiningText(WifiJoinStage stage, string? ssid) => stage switch
    {
        WifiJoinStage.SettingCountry => "Setting the country...",
        WifiJoinStage.SendingNetwork => "Sending the network...",
        WifiJoinStage.Saving => SavingToDevice,
        _ => $"Connecting to {ssid ?? "the network"}...",
    };

    /// <summary>The Network row's status line.</summary>
    public static (string Text, WirelessTint Tint) NetworkStatus(RadioSnapshot s)
    {
        if (s.Ssid is not { } ssid) return (NotSet, WirelessTint.Secondary);
        if (!s.WifiEnabled) return ("Wi-Fi is off. The device will not join any network.", WirelessTint.Secondary);
        switch (s.WifiState)
        {
            case WifiJoinState.Joined:
                if (s.IpAddress == null) return ("Connected, waiting for an address from the router", WirelessTint.Orange);
                var text = "Connected";
                if (s.Rssi is { } rssi) text += $", signal {SignalWord(rssi)} ({rssi} dBm)";
                if (s.Channel is { } ch) text += $", channel {ch}";
                return (text, WirelessTint.Secondary);
            case WifiJoinState.Joining:
            case WifiJoinState.WaitRadio:
                return ($"Connecting to {ssid}...", WirelessTint.Secondary);
            case WifiJoinState.RetryWait:
                return ($"Retrying {ssid}: {s.WifiReason.Text()}", WirelessTint.Orange);
            case WifiJoinState.Failed:
                return ($"Could not join {ssid} ({s.WifiReason.Text()}).", WirelessTint.Red);
            default:
                return (ssid, WirelessTint.Secondary);
        }
    }

    /// <summary>"Choose..." with no network stored, else "Change...".</summary>
    public static string NetworkButton(string? ssid, bool reachedOverWifi = false) =>
        ssid == null && !reachedOverWifi ? "Choose..." : "Change...";

    /// <summary>The Wi-Fi Control pill: Active (green) while the UDP service
    /// runs, Inactive (orange) while stored on but not running, else Disabled.</summary>
    public static (string Word, WirelessTint Tint) Pill(bool live, bool configEnabled) =>
        live ? ("Active", WirelessTint.Green)
        : configEnabled ? ("Inactive", WirelessTint.Orange)
        : ("Disabled", WirelessTint.Secondary);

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
            _ => (NotSet, WirelessTint.Secondary),
        };
    }

    /// <summary>"Set Up" while no token is set, else "Regenerate".</summary>
    public static string TokenButton(WifiTokenState state) => state == WifiTokenState.NotSet ? "Set Up" : "Regenerate";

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
        var name = ssid ?? "The network";
        return failure.Kind switch
        {
            WirelessErrorKind.WrongPassphrase =>
                ("The password was not accepted. Check it and try again.", null, WirelessArea.Network),
            WirelessErrorKind.NetworkNotFound =>
                ($"{name} was not found. Check the name and that the network is in range.", null, WirelessArea.Network),
            WirelessErrorKind.NoAddress =>
                ($"Joined {name} but the router gave no address. Check that DHCP is on.", null, WirelessArea.Network),
            WirelessErrorKind.JoinFailed => ($"Could not join {name}.", failure.JoinReason.Text(), WirelessArea.Network),
            WirelessErrorKind.InvalidSsid or WirelessErrorKind.InvalidPassphrase or WirelessErrorKind.InvalidCountry =>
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
    /// (a PMK, which WPA3 cannot use). Country: empty or two letters.</summary>
    public static WirelessErrorKind? ValidateJoin(string ssid, string password, WifiSecurity security, string? country)
    {
        int n = Encoding.UTF8.GetByteCount(ssid);
        if (n < 1 || n > 32) return WirelessErrorKind.InvalidSsid;
        if (security != WifiSecurity.Open && !PassphraseOk(password, security)) return WirelessErrorKind.InvalidPassphrase;
        var cc = (country ?? "").Trim();
        if (cc.Length != 0 && !(cc.Length == 2 && cc.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')))
            return WirelessErrorKind.InvalidCountry;
        return null;
    }

    public static bool CanJoin(string ssid, string password, WifiSecurity security, string? country) =>
        ValidateJoin(ssid, password, security, country) == null;

    private static bool PassphraseOk(string password, WifiSecurity security)
    {
        if (password.Length == 0) return security == WifiSecurity.Auto;
        if (password.Length is >= 8 and <= 63) return password.All(c => c is >= ' ' and <= '~');
        // 64 hex digits become a PMK, which only WPA2 (or Automatic, stored as WPA2) can use.
        return password.Length == 64 && password.All(Uri.IsHexDigit)
               && security is WifiSecurity.Auto or WifiSecurity.Wpa2;
    }

    /// <summary>The security byte to commit. The firmware's stage starts from the
    /// stored record, so an empty password with Automatic would keep the previous
    /// network's key: send None (open) instead, which clears it.</summary>
    public static WifiSecurity CommitSecurity(WifiSecurity security, string password) =>
        security == WifiSecurity.Auto && password.Length == 0 ? WifiSecurity.Open : security;

    /// <summary>A country code as sent (upper case), or null for Automatic.</summary>
    public static string? CountryCode(string? country)
    {
        var cc = (country ?? "").Trim().ToUpperInvariant();
        return cc.Length == 0 ? null : cc;
    }
}
