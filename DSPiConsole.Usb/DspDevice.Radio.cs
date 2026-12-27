using System.Diagnostics;
using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Usb;

/// <summary>Every wait and poll the Wi-Fi set-up does. Tests pass short ones.</summary>
public sealed record WifiAdoptionTiming
{
    /// <summary>A queued radio settings flash write (WIFI_STATUS flag 4) to finish.</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan WritePoll { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>From the settings write to JOINED or FAILED.</summary>
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan JoinPoll { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>NOT_FOUND attempts in a row before giving up early; the
    /// firmware itself keeps retrying a missing network.</summary>
    public int NotFoundAttempts { get; init; } = 3;
    /// <summary>From JOINED to a DHCP address in use.</summary>
    public TimeSpan AddressTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan AddressPoll { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>From the CTRL_CONFIG write to the token and UDP flags reading back.</summary>
    public TimeSpan LiveTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LivePoll { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>VC_ERR_BUSY resends of the radio settings SETs, beyond
    /// <see cref="DspDevice.Set"/>'s own short retries. The stage stays busy while open.</summary>
    public int BusyAttempts { get; init; } = 50;
    public TimeSpan BusyInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public static WifiAdoptionTiming Standard { get; } = new();
}

/// <summary>A Wi-Fi set-up step failed; carries what to tell the user.</summary>
public sealed class WirelessException(WirelessFailure failure) : Exception(failure.Kind.ToString())
{
    public WirelessFailure Failure { get; } = failure;
}

/// <summary>
/// The RADIO page's Wi-Fi commands (firmware 1.1.7 radio builds) and the
/// set-up sequences Settings > Wireless runs over local USB: joining a
/// network, provisioning the control token, the control switches and the
/// wireless reset. Port of the macOS Console's WiFiAdoption (Mac 34ebb84,
/// b311366, 50eb397), with the sequences of the firmware's
/// tools/radio/wifi_setup.py and udp_ctrl.py. Every method blocks: call off
/// the UI thread. The sequences throw <see cref="WirelessException"/>.
/// The caller checks the link is local USB first: the passphrase and token
/// SETs are USB only on the device as well.
/// </summary>
public partial class DspDevice
{
    /// <summary>NOTIFY_EVT_RADIO (0x12, radio builds): a Wi-Fi state or reason
    /// changed; re-read RADIO.WIFI_STATUS.</summary>
    public event EventHandler? RadioStateNotified;

    private void RaiseRadioStateNotified() => RadioStateNotified?.Invoke(this, EventArgs.Empty);

    internal WifiAdoptionTiming WifiTiming { get; set; } = WifiAdoptionTiming.Standard;

    // ── Single reads and writes ──

    public WifiStatus? GetWifiStatus() =>
        Get(VC.RADIO.WIFI_STATUS, 0, WifiStatus.Length, out var d) == LinkStatus.Ok ? WifiStatus.FromReply(d) : null;

    public WifiControlConfig? GetWifiControlConfig() =>
        Get(VC.RADIO.CTRL_CONFIG, 0, WifiControlConfig.Length, out var d) == LinkStatus.Ok ? WifiControlConfig.FromReply(d) : null;

    /// <summary>RADIO.BLE_STATUS, or null where the firmware has no Bluetooth control.</summary>
    public BleControlStatus? GetBleControlStatus() =>
        Implements(VC.RADIO.BLE_STATUS, get: true)
        && Get(VC.RADIO.BLE_STATUS, 0, BleControlStatus.Length, out var d) == LinkStatus.Ok ? BleControlStatus.FromReply(d) : null;

    /// <summary>RADIO.WIFI_SSID GET: the stored network, or null.</summary>
    public string? GetWifiSsid() =>
        Get(VC.RADIO.WIFI_SSID, 0, RadioReplies.SsidLength, out var d) == LinkStatus.Ok ? RadioReplies.Ssid(d) : null;

    /// <summary>RADIO.NET_STATUS: the DHCP address in use, or null.</summary>
    public string? GetWifiAddress() =>
        Get(VC.RADIO.NET_STATUS, 0, RadioReplies.NetStatusLength, out var d) == LinkStatus.Ok ? RadioReplies.IpAddress(d) : null;

    /// <summary>RADIO.WIFI_ENABLE GET: the stored "join this network" switch.</summary>
    public bool? GetWifiJoinEnabled() =>
        Get(VC.RADIO.WIFI_ENABLE, 0, 1, out var d) == LinkStatus.Ok && d.Length >= 1 ? d[0] != 0 : null;

    /// <summary>RADIO.WIFI_SSID SET: opens (or refreshes) the 10 s stage.</summary>
    public LinkStatus SetWifiSsid(ReadOnlySpan<byte> ssid) => SetAndWait(VC.RADIO.WIFI_SSID, 0, ssid);

    /// <summary>RADIO.WIFI_PASSPHRASE SET: half 0 is bytes 0 to 31 (and starts
    /// the key over), half 1 bytes 32 to 63. Never readable.</summary>
    public LinkStatus SetWifiPassphrase(int half, ReadOnlySpan<byte> bytes) => SetAndWait(VC.RADIO.WIFI_PASSPHRASE, (ushort)half, bytes);

    /// <summary>RADIO.WIFI_COMMIT: store the staged network and join.</summary>
    public LinkStatus CommitWifi(WifiSecurity security) => SetAndWait(VC.RADIO.WIFI_COMMIT, 0, new[] { (byte)security });

    /// <summary>RADIO.WIFI_ENABLE SET (deferred flash write).</summary>
    public LinkStatus SetWifiJoinEnabled(bool on) => SetAndWait(VC.RADIO.WIFI_ENABLE, 0, new[] { (byte)(on ? 1 : 0) });

    /// <summary>RADIO.CTRL_CONFIG SET: u8 enable bits, u8 0, u16 port.</summary>
    public LinkStatus SetWifiControlConfig(byte bits, ushort port) =>
        SetAndWait(VC.RADIO.CTRL_CONFIG, 0, WifiControlConfig.Payload(bits, port));

    /// <summary>RADIO.CTRL_TOKEN SET: the 8-byte control token (all zero removes
    /// it). SET only: the device never returns it; CTRL_CONFIG flags bit 0 says
    /// whether one is provisioned.</summary>
    public LinkStatus SetWifiControlToken(ReadOnlySpan<byte> token) => SetAndWait(VC.RADIO.CTRL_TOKEN, 0, token);

    // ── Sequences ──

    /// <summary>Everything the Wireless page shows. GETs only, so it also runs
    /// over a hub or Wi-Fi. <paramref name="hasToken"/> says whether this PC
    /// holds a token for a serial.</summary>
    public RadioSnapshot ReadRadioSnapshot(Func<string, bool> hasToken)
    {
        EnsureRadio();
        var mac = RadioReplies.Mac(RadioRead(VC.RADIO.STATUS, RadioReplies.StatusLength));
        var serial = RadioReplies.Serial(RadioRead(VC.SYS.SERIAL, RadioReplies.SerialLength));
        if (mac == null || serial == null) throw Refused(VC.RADIO.STATUS, LinkStatus.Error);
        var wifi = ReadWifiStatus();
        var ssid = RadioReplies.Ssid(RadioRead(VC.RADIO.WIFI_SSID, RadioReplies.SsidLength));
        var ip = RadioReplies.IpAddress(RadioRead(VC.RADIO.NET_STATUS, RadioReplies.NetStatusLength));
        var ctrl = ReadControlConfig();
        // The stored switch; WIFI_STATUS flag 2 is the join logic's live state.
        bool enabled = Get(VC.RADIO.WIFI_ENABLE, 0, 1, out var en) == LinkStatus.Ok && en.Length >= 1 ? en[0] != 0 : wifi.Enabled;
        var token = !ctrl.TokenProvisioned ? WifiTokenState.NotSet
            : hasToken(serial) ? WifiTokenState.SetOnThisPc : WifiTokenState.SetByAnotherComputer;
        bool joined = wifi.State == WifiJoinState.Joined;
        byte bits = ctrl.BitsToHold;
        // Only a line of the page: a refusal hides it.
        var country = Get(VC.RADIO.WIFI_COUNTRY, 0, WifiCountry.Length, out var cc) == LinkStatus.Ok ? WifiCountry.FromReply(cc) : null;
        var ble = GetBleControlStatus();
        return new RadioSnapshot
        {
            Serial = serial, Mac = mac, WifiState = wifi.State, WifiReason = wifi.Reason, WifiEnabled = enabled,
            Ssid = ssid, Rssi = joined ? wifi.Rssi : null, Channel = joined ? wifi.Channel : null, IpAddress = ip,
            Country = country, Saving = wifi.WritePending,
            // CTRL_CONFIG flag 2 only mirrors the stored switch (ctrl_wire_config);
            // control is reachable once the device is also joined with an address.
            ControlEnabled = (bits & WifiControlConfig.UdpBit) != 0, ControlLive = ctrl.UdpLive && joined && ip != null, TokenState = token,
            Port = ctrl.PortInUse, StoredPort = ctrl.StoredPort, OpenMode = (bits & WifiControlConfig.OpenBit) != 0, OpenModeLive = ctrl.OpenLive,
            BluetoothControlEnabled = (bits & WifiControlConfig.BleBit) != 0, BluetoothControlLive = ctrl.BleLive,
            BluetoothControlSupported = Implements(VC.RADIO.BLE_STATUS, get: true), BluetoothAddress = ble?.Address,
        };
    }

    /// <summary>
    /// Send a network and wait for the join and an address. The password goes
    /// to the device and is wiped here; nothing keeps it. An empty password
    /// with Automatic keeps the stored key for the stored network, and joins
    /// any other as open.
    /// </summary>
    public RadioSnapshot JoinWifi(string ssid, string password, WifiSecurity security,
        Func<string, bool> hasToken, Action<WifiJoinStage>? progress = null)
    {
        if (Wireless.ValidateJoin(ssid, password, security) is { } invalid)
            throw new WirelessException(WirelessFailure.Of(invalid));
        byte[] key = security == WifiSecurity.Open ? Array.Empty<byte>() : Encoding.ASCII.GetBytes(password);
        try
        {
            EnsureRadio();
            progress?.Invoke(WifiJoinStage.SendingNetwork);
            var commit = Wireless.CommitSecurity(security, password,
                sameNetwork: RadioReplies.Ssid(RadioRead(VC.RADIO.WIFI_SSID, RadioReplies.SsidLength)) == ssid);
            Write(VC.RADIO.WIFI_SSID, SetWifiSsid(Encoding.UTF8.GetBytes(ssid)));
            if (key.Length > 0)
            {
                Write(VC.RADIO.WIFI_PASSPHRASE, SetWifiPassphrase(0, key.AsSpan(0, Math.Min(32, key.Length))));
                if (key.Length > 32) Write(VC.RADIO.WIFI_PASSPHRASE, SetWifiPassphrase(1, key.AsSpan(32)));
            }
            Array.Clear(key);
            Write(VC.RADIO.WIFI_COMMIT, CommitWifi(commit));
            progress?.Invoke(WifiJoinStage.Saving);
            // Read at once: the reply reuses the control buffer the passphrase went
            // through, and its join count tells the new join from the old.
            var baseline = ReadWifiStatus();
            WaitForRadioWrite();
            progress?.Invoke(WifiJoinStage.Connecting);
            WaitForJoin(baseline);
            progress?.Invoke(WifiJoinStage.WaitingForAddress);
            WaitForAddress();
            return ReadRadioSnapshot(hasToken);
        }
        finally
        {
            Array.Clear(key);
        }
    }

    /// <summary>RADIO.WIFI_FORGET scope 0: forget the stored network only.</summary>
    public RadioSnapshot ForgetWifiNetwork(Func<string, bool> hasToken)
    {
        EnsureRadio();
        Write(VC.RADIO.WIFI_FORGET, ForgetWireless(0));
        WaitForRadioWrite();
        return ReadRadioSnapshot(hasToken);
    }

    /// <summary>The "join this network" switch, then the device's new state.</summary>
    public RadioSnapshot SetWifiJoin(bool on, Func<string, bool> hasToken)
    {
        EnsureRadio();
        WriteRetryingBusy(VC.RADIO.WIFI_ENABLE, () => SetWifiJoinEnabled(on));
        WaitForRadioWrite();
        return ReadRadioSnapshot(hasToken);
    }

    /// <summary>
    /// Provision a fresh token and switch UDP control on (adoption). Port 0 is
    /// the firmware default. With
    /// <paramref name="allowReplace"/> false a token this PC does not hold is
    /// left alone (<see cref="WirelessErrorKind.TokenUnknownHere"/>): replacing it
    /// locks its holder out, so the page asks first.
    /// </summary>
    public RadioSnapshot ProvisionWifiControl(WifiTokenStore tokens, WifiDeviceRecords records, ushort? port,
        bool allowReplace, string? deviceName = null)
    {
        var snap = ReadRadioSnapshot(tokens.HasToken);
        ushort p = port ?? snap.StoredPort;
        if (p != 0 && p < 1024) throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.InvalidPort));
        if (snap.TokenState == WifiTokenState.SetByAnotherComputer && !allowReplace)
            throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere));

        ReplaceToken(tokens, snap.Serial);
        // Bluetooth and open mode bits are kept: a new token does not change who may connect.
        var before = ReadControlConfig();
        WriteRetryingBusy(VC.RADIO.CTRL_CONFIG, () => SetWifiControlConfig((byte)(before.BitsToHold | WifiControlConfig.UdpBit), p));
        WaitForRadioWrite();
        var ctrl = Poll(WifiTiming.LiveTimeout, WifiTiming.LivePoll, () =>
        {
            var c = ReadControlConfig();
            return c.TokenProvisioned && c.UdpLive ? c : null;
        });
        SaveWifiRecord(records, snap, ctrl.PortInUse, deviceName);
        return ReadRadioSnapshot(tokens.HasToken);
    }

    private static void SaveWifiRecord(WifiDeviceRecords records, RadioSnapshot snap, ushort port, string? deviceName)
    {
        var existing = records.RecordFor(snap.Serial);
        records.Save(new WifiDeviceRecord
        {
            Serial = snap.Serial, Mac = snap.Mac,
            Name = !string.IsNullOrWhiteSpace(deviceName) ? deviceName! : existing?.Name ?? "",
            Port = port != 0 ? port : WifiControlConfig.DefaultPort,
            LastHost = snap.IpAddress ?? existing?.LastHost,
            TokenSetHere = true,
            AdoptedAt = existing?.AdoptedAt ?? DateTimeOffset.Now,
        });
    }

    /// <summary>
    /// Switch Bluetooth control on. It shares the token with Wi-Fi control, so
    /// one this PC holds is kept; with none set, a fresh one goes in first
    /// (none is needed in open mode). A token another computer set is replaced
    /// only with <paramref name="allowReplace"/>, as for Wi-Fi control.
    /// </summary>
    public RadioSnapshot EnableBluetoothControl(WifiTokenStore tokens, WifiDeviceRecords records, bool allowReplace,
        string? deviceName = null)
    {
        var snap = ReadRadioSnapshot(tokens.HasToken);
        if (!snap.BluetoothControlSupported) throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.BluetoothUnsupported));
        if (!snap.OpenMode && snap.TokenState != WifiTokenState.SetOnThisPc)
        {
            if (snap.TokenState == WifiTokenState.SetByAnotherComputer && !allowReplace)
                throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere));
            ReplaceToken(tokens, snap.Serial);
            // The new token opens Wi-Fi control too, where that is on.
            if (snap.ControlEnabled) SaveWifiRecord(records, snap, snap.Port, deviceName);
        }
        var before = ReadControlConfig();
        WriteRetryingBusy(VC.RADIO.CTRL_CONFIG,
            () => SetWifiControlConfig((byte)(before.BitsToHold | WifiControlConfig.BleBit), before.StoredPort));
        WaitForRadioWrite();
        Poll(WifiTiming.LiveTimeout, WifiTiming.LivePoll, () => ReadControlConfig() is { BleLive: true } c ? c : null);
        return ReadRadioSnapshot(tokens.HasToken);
    }

    /// <summary>Bluetooth control off; the token, open mode and Wi-Fi control stay.</summary>
    public RadioSnapshot DisableBluetoothControl(Func<string, bool> hasToken) =>
        ChangeControlBits(b => (byte)(b & ~WifiControlConfig.BleBit), hasToken);

    /// <summary>A new token; any other holder loses access. Which control links
    /// are on does not change: with Wi-Fi control off it stays off.</summary>
    public RadioSnapshot RegenerateWifiToken(WifiTokenStore tokens, WifiDeviceRecords records, string? deviceName = null)
    {
        var snap = ReadRadioSnapshot(tokens.HasToken);
        if (snap.ControlEnabled) return ProvisionWifiControl(tokens, records, null, allowReplace: true, deviceName);
        ReplaceToken(tokens, snap.Serial);
        return ReadRadioSnapshot(tokens.HasToken);
    }

    /// <summary>A fresh token, without touching the enable bits. It goes into
    /// <paramref name="tokens"/> before the device, since a token on the device
    /// that no store holds locks everyone out; a failed device write puts the
    /// store back.</summary>
    private void ReplaceToken(WifiTokenStore tokens, string serial)
    {
        var saved = tokens.SaveState(serial);
        var token = WifiTokenStore.MakeToken();
        try
        {
            if (!tokens.Store(serial, token))
                throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.TokenStoreUnavailable));
            try
            {
                WriteRetryingBusy(VC.RADIO.CTRL_TOKEN, () => SetWifiControlToken(token));
            }
            catch
            {
                tokens.Restore(saved);
                throw;
            }
        }
        finally
        {
            Array.Clear(token);
        }
        WaitForRadioWrite();
    }

    /// <summary>Switch UDP control off, keeping the stored port, open mode and
    /// the token, so switching back on restores the same access.</summary>
    public RadioSnapshot DisableWifiControl(Func<string, bool> hasToken) =>
        ChangeControlBits(b => (byte)(b & ~WifiControlConfig.UdpBit), hasToken);

    /// <summary>Open mode on or off; the other enable bits and the port are kept.
    /// The device drops its current network controller when the bit changes.</summary>
    public RadioSnapshot SetWifiOpenMode(bool on, Func<string, bool> hasToken) =>
        ChangeControlBits(b => on ? (byte)(b | WifiControlConfig.OpenBit) : (byte)(b & ~WifiControlConfig.OpenBit), hasToken);

    private RadioSnapshot ChangeControlBits(Func<byte, byte> change, Func<string, bool> hasToken)
    {
        EnsureRadio();
        var ctrl = ReadControlConfig();
        WriteRetryingBusy(VC.RADIO.CTRL_CONFIG, () => SetWifiControlConfig(change(ctrl.BitsToHold), ctrl.StoredPort));
        WaitForRadioWrite();
        return ReadRadioSnapshot(hasToken);
    }

    /// <summary>
    /// RADIO.WIFI_FORGET scope 1: every radio setting, the control token and all
    /// Bluetooth pairings. Accepted means queued, so this PC's token and record
    /// for the device go as soon as the device accepts it, whatever the wait
    /// for the flash write says.
    /// </summary>
    public RadioSnapshot ResetWirelessSettings(WifiTokenStore tokens, WifiDeviceRecords records, BleDeviceRecords? bleRecords = null)
    {
        EnsureRadio();
        var serial = RadioReplies.Serial(RadioRead(VC.SYS.SERIAL, RadioReplies.SerialLength))
                     ?? throw Refused(VC.SYS.SERIAL, LinkStatus.Error);
        WriteRetryingBusy(VC.RADIO.WIFI_FORGET, () => ForgetWireless(Bluetooth.ForgetEverything));
        tokens.Remove(serial);
        records.Remove(serial);
        bleRecords?.Remove(serial);
        WaitForRadioWrite(WirelessErrorKind.StillSaving);
        return ReadRadioSnapshot(tokens.HasToken);
    }

    // ── Steps ──

    private void EnsureRadio()
    {
        if (!Implements(VC.RADIO.WIFI_STATUS, get: true) || GetRadioPresent() == false)
            throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.RadioAbsent));
    }

    private WifiStatus ReadWifiStatus() =>
        WifiStatus.FromReply(RadioRead(VC.RADIO.WIFI_STATUS, WifiStatus.Length))
        ?? throw Refused(VC.RADIO.WIFI_STATUS, LinkStatus.VcLength);

    private WifiControlConfig ReadControlConfig() =>
        WifiControlConfig.FromReply(RadioRead(VC.RADIO.CTRL_CONFIG, WifiControlConfig.Length))
        ?? throw Refused(VC.RADIO.CTRL_CONFIG, LinkStatus.VcLength);

    private byte[] RadioRead(VendorCommand command, int length)
    {
        var status = Get(command, 0, length, out var data);
        if (status != LinkStatus.Ok) throw Failure(command, status);
        if (data.Length < length) throw Refused(command, LinkStatus.VcLength);
        return data;
    }

    private static void Write(VendorCommand command, LinkStatus status)
    {
        if (status != LinkStatus.Ok) throw Failure(command, status);
    }

    private void WriteRetryingBusy(VendorCommand command, Func<LinkStatus> send)
    {
        var status = LinkStatus.VcBusy;
        for (int attempt = 0; attempt < Math.Max(1, WifiTiming.BusyAttempts); attempt++)
        {
            if (attempt > 0) Pause(WifiTiming.BusyInterval);
            status = send();
            if (status is not (LinkStatus.VcBusy or LinkStatus.Busy)) break;
        }
        Write(command, status);
    }

    /// <summary>Until no radio settings write is queued. A failed read is
    /// retried, as the firmware tools do: the flash write can stall a transfer.
    /// A gone device is not.</summary>
    private void WaitForRadioWrite(WirelessErrorKind deadline = WirelessErrorKind.TimedOut)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < WifiTiming.WriteTimeout)
        {
            var status = Get(VC.RADIO.WIFI_STATUS, 0, WifiStatus.Length, out var d);
            if (status == LinkStatus.NoDevice) throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.Disconnected));
            if (status == LinkStatus.Ok && WifiStatus.FromReply(d) is { WritePending: false }) return;
            Pause(WifiTiming.WritePoll);
        }
        throw new WirelessException(WirelessFailure.Of(deadline));
    }

    /// <summary>Until this commit's join succeeds or fails. <paramref name="baseline"/>
    /// is from before the write landed: what it already counted is not this join's doing.</summary>
    private void WaitForJoin(WifiStatus baseline)
    {
        int firstAttempt = baseline.Attempts;
        if (CommitChangedNothing(baseline))
        {
            if (baseline.State == WifiJoinState.Joined) return;
            RestartJoin();
            firstAttempt = 0;
        }
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var w = ReadWifiStatus();
            // A new join counts its attempts from zero.
            if (w.Attempts < firstAttempt) firstAttempt = 0;
            if (w.State == WifiJoinState.Joined && w.Joins != baseline.Joins) return;
            if (w.State == WifiJoinState.Failed) throw new WirelessException(JoinFailure(w.Reason));
            // Join switch off: the device will never try (settle enters OFF).
            if (w.State == WifiJoinState.Off) throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.WifiOff));
            if (w.Reason == WifiJoinReason.NotFound && w.Attempts - firstAttempt >= WifiTiming.NotFoundAttempts)
                throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.NetworkNotFound));
            if (clock.Elapsed >= WifiTiming.JoinTimeout)
                throw new WirelessException(w.Reason switch
                {
                    WifiJoinReason.AuthFailed or WifiJoinReason.Handshake => WirelessFailure.Of(WirelessErrorKind.WrongPassphrase),
                    WifiJoinReason.NotFound => WirelessFailure.Of(WirelessErrorKind.NetworkNotFound),
                    _ => WirelessFailure.Of(WirelessErrorKind.TimedOut),
                });
            Pause(WifiTiming.JoinPoll);
        }
    }

    /// <summary>The device joins again only when the stored settings changed: the
    /// same network and key leave JOINED or FAILED as it was. Read a few times,
    /// since the write shows as finished just before the new join starts.</summary>
    private bool CommitChangedNothing(WifiStatus baseline)
    {
        if (baseline.State is not (WifiJoinState.Joined or WifiJoinState.Failed)) return false;
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) Pause(WifiTiming.JoinPoll);
            var w = ReadWifiStatus();
            if (w.State != baseline.State || w.Joins != baseline.Joins || w.Attempts != baseline.Attempts) return false;
        }
        return true;
    }

    /// <summary>Wi-Fi off and on again, which makes the device leave FAILED and
    /// try the stored network. Both writes queued at once would merge into no
    /// change; whatever the wait between them says, Wi-Fi goes back on.</summary>
    private void RestartJoin()
    {
        WriteRetryingBusy(VC.RADIO.WIFI_ENABLE, () => SetWifiJoinEnabled(false));
        try { WaitForRadioWrite(); }
        finally { WriteRetryingBusy(VC.RADIO.WIFI_ENABLE, () => SetWifiJoinEnabled(true)); }
        WaitForRadioWrite();
    }

    private void WaitForAddress()
    {
        try
        {
            Poll(WifiTiming.AddressTimeout, WifiTiming.AddressPoll,
                () => RadioReplies.IpAddress(RadioRead(VC.RADIO.NET_STATUS, RadioReplies.NetStatusLength)));
        }
        catch (WirelessException e) when (e.Failure.Kind == WirelessErrorKind.TimedOut)
        {
            throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.NoAddress));
        }
    }

    private static T Poll<T>(TimeSpan timeout, TimeSpan interval, Func<T?> check) where T : class
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (check() is { } v) return v;
            if (clock.Elapsed >= timeout) throw new WirelessException(WirelessFailure.Of(WirelessErrorKind.TimedOut));
            Pause(interval);
        }
    }

    private static WirelessFailure JoinFailure(WifiJoinReason reason) => reason switch
    {
        WifiJoinReason.AuthFailed or WifiJoinReason.Handshake => WirelessFailure.Of(WirelessErrorKind.WrongPassphrase),
        WifiJoinReason.NotFound => WirelessFailure.Of(WirelessErrorKind.NetworkNotFound),
        _ => new WirelessFailure(WirelessErrorKind.JoinFailed, reason),
    };

    private static WirelessException Failure(VendorCommand command, LinkStatus status) => status switch
    {
        LinkStatus.Timeout => new WirelessException(WirelessFailure.Of(WirelessErrorKind.TimedOut)),
        LinkStatus.NoDevice => new WirelessException(WirelessFailure.Of(WirelessErrorKind.Disconnected)),
        _ => Refused(command, status),
    };

    private static WirelessException Refused(VendorCommand command, LinkStatus status) =>
        new(new WirelessFailure(WirelessErrorKind.DeviceRefused, Status: status,
            Refusal: new VendorRefusal(command, 0, status).Reason));
}
