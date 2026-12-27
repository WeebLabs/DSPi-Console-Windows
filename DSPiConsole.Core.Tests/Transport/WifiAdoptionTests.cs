using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;
using Xunit;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>
/// Settings > Wireless's device sequences (DspDevice.Radio.cs) against an
/// in-process fake of a radio build's RADIO page. No USB, no network. Port of
/// the Mac's WiFiAdoptionTests; the token store and records use test files.
/// </summary>
public sealed class WifiAdoptionTests : IDisposable
{
    /// <summary>Answers the RADIO page like firmware with DSPI_RADIO, from
    /// in-memory state, and records every SET. Deferred writes show as pending
    /// for a few reads.</summary>
    private sealed class FakeRadio : IDspTransport
    {
        public record SetRecord(ushort Command, ushort Value, byte[] Data);
        public enum Outcome { Joins, JoinsNoAddress, Fails, Retries }

        public bool RadioFitted = true;
        public string Serial = "0123456789ABCDEF";
        public byte[] Mac = { 0x02, 0, 0, 0, 0, 0x01 };
        public byte[] Ip = { 192, 0, 2, 10 };
        public Outcome JoinOutcome = Outcome.Joins;
        public byte FailReason;
        public byte[]? DeviceToken;
        public byte CtrlBits;
        public ushort StoredPort;
        public byte Bonds, BtConfig;
        public bool BleRefused;
        /// <summary>CTRL_CONFIG byte 6 while a write waits, until the next one.</summary>
        public byte? QueuedBits;
        public bool WifiEnable = true;
        public bool WriteNeverLands;
        /// <summary>Statuses to answer SETs of a command with, in order, before applying one.</summary>
        public readonly Dictionary<ushort, Queue<LinkStatus>> Script = new();
        /// <summary>Answer every request NO_DEVICE once this many more SETs have been applied.</summary>
        public int? UnplugAfterSets;
        private bool _unplugged;

        private byte[] _staged = Array.Empty<byte>(), _ssid = Array.Empty<byte>();
        private byte _state, _reason;
        private ushort _joins, _attempts;
        private bool _committed, _landing, _switched, _settled;
        /// <summary>The next commit carries the record the device already holds.</summary>
        public bool SameRecordAsStored;
        /// <summary>The reason shown during the first join attempt (1 = NOT_FOUND: a scan that missed).</summary>
        public byte FirstTryReason;
        public void Preset(byte state, ushort attempts, ushort joins, string ssid, byte reason = 0)
        {
            _state = state; _reason = reason; _attempts = attempts; _joins = joins; _ssid = Encoding.UTF8.GetBytes(ssid); _committed = state != 0;
            _settled = state == 5;   // FAILED stays until something restarts the join
        }
        private int _joinPollsLeft, _pendingReads, _netPolls;
        public readonly List<SetRecord> Sets = new();
        public int Reads;

        public IEnumerable<SetRecord> SetsOf(VendorCommand c) => Sets.Where(s => s.Command == c.Id);

        public VendorProtocolState Protocol => VendorProtocolState.Paged;
        public ushort Session => 1;
        public ulong Generation => 1;
        public bool IsConnected => true;
        public string? ErrorMessage => null;
        public DSPiDeviceInfo? SelectedDevice => null;
        public IReadOnlyList<DSPiDeviceInfo> AvailableDevices => Array.Empty<DSPiDeviceInfo>();
#pragma warning disable CS0067
        public event EventHandler<DSPiDeviceInfo>? Connected;
        public event EventHandler? Disconnected;
        public event EventHandler? AvailableDevicesChanged;
        public event EventHandler? ErrorMessageChanged;
        public event EventHandler? SelectedDeviceChanged;
        public event EventHandler<LinkNotification>? NotificationReceived;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
        public void SelectDevice(DSPiDeviceInfo device) { }
        public void Reconnect() { }
        public void Disconnect() { }
        public T Exclusive<T>(Func<T> body) => body();
        public byte[]? ReadBulkParams() => null;
        public void MarkDisconnected() { }
        public void Dispose() { }

        private static ushort Id(byte request, ushort index) => (ushort)((index & 0xFF00) | request);

        public LinkStatus ControlIn(byte request, ushort value, ushort index, int length, out byte[] data)
        {
            data = new byte[length];
            var id = Id(request, index);
            Reads++;
            if (UnplugAfterSets is <= 0) _unplugged = true;
            if (_unplugged) return LinkStatus.NoDevice;
            if (id == VC.RADIO.PRESENCE.Id) { data[0] = (byte)(RadioFitted ? 0 : 1); return LinkStatus.Ok; }
            if (id >> 8 == 0x0D && !RadioFitted) return LinkStatus.VcUnsupported;
            var o = data;
            if (id == VC.SYS.SERIAL.Id) Encoding.ASCII.GetBytes(Serial).CopyTo(o, 0);
            else if (id == VC.RADIO.STATUS.Id) Mac.CopyTo(o, 12);
            else if (id == VC.RADIO.WIFI_STATUS.Id)
            {
                bool pending = _pendingReads > 0 || (WriteNeverLands && Sets.Count > 0);
                if (_pendingReads > 0) { if (--_pendingReads == 0) { if (_landing) { pending = false; Land(); } if (_switched) { pending = false; _switched = false; Rejoin(); } } }
                else if (!pending) StepJoin();
                o[0] = _state; o[1] = _reason; o[2] = 2;
                o[3] = (byte)((_ssid.Length == 0 ? 0 : 0x11) | (WifiEnable ? 0x02 : 0) | (pending ? 0x04 : 0));
                o[4] = unchecked((byte)-50); o[5] = 6;
                Put16(o, 12, _attempts); Put16(o, 14, _joins);
            }
            else if (id == VC.RADIO.WIFI_SSID.Id) { o[0] = (byte)_ssid.Length; _ssid.CopyTo(o, 1); }
            else if (id == VC.RADIO.WIFI_ENABLE.Id) o[0] = (byte)(WifiEnable ? 1 : 0);
            else if (id == VC.RADIO.BLE_STATUS.Id)
            {
                o[0] = (byte)((CtrlBits & 2) != 0 ? 0x27 : 0);
                if (o[0] != 0) new byte[] { 0xC0, 0xA1, 0xB2, 0xC3, 0xD4, 0xE5 }.CopyTo(o, 4);
            }
            else if (id == VC.RADIO.NET_STATUS.Id)
            {
                if (_state == 3 && JoinOutcome == Outcome.Joins && ++_netPolls >= 1) { o[1] = 0x03; Ip.CopyTo(o, 4); }
            }
            else if (id == VC.RADIO.CTRL_CONFIG.Id)
            {
                o[0] = CtrlBits;
                o[1] = (byte)((DeviceToken != null ? 1 : 0) | (_pendingReads > 0 || QueuedBits != null ? 2 : 0) | ((CtrlBits & 1) != 0 ? 4 : 0)
                              | ((CtrlBits & 5) == 5 ? 8 : 0) | ((CtrlBits & 2) != 0 && !BleRefused ? 16 : 0));
                Put16(o, 2, StoredPort);
                Put16(o, 4, StoredPort == 0 ? WifiControlConfig.DefaultPort : StoredPort);
                o[6] = QueuedBits ?? CtrlBits;
            }
            return LinkStatus.Ok;
        }

        public LinkStatus ControlOut(byte request, ushort value, ushort index, ReadOnlySpan<byte> data)
        {
            var id = Id(request, index);
            if (UnplugAfterSets is <= 0) _unplugged = true;
            if (_unplugged) return LinkStatus.NoDevice;
            var b = data.ToArray();
            Sets.Add(new SetRecord(id, value, b));
            if (id >> 8 == 0x0D && !RadioFitted) return LinkStatus.VcUnsupported;
            if (Script.TryGetValue(id, out var q) && q.Count > 0)
            {
                var st = q.Dequeue();
                if (st != LinkStatus.Ok) return st;
            }
            var status = Apply(id, value, b);
            if (UnplugAfterSets is { } n) UnplugAfterSets = n - 1;
            return status;
        }

        private LinkStatus Apply(ushort id, ushort value, byte[] b)
        {
            if (id == VC.RADIO.WIFI_SSID.Id) _staged = b;
            else if (id == VC.RADIO.WIFI_COMMIT.Id)
            {
                _pendingReads = 2; _landing = true;
            }
            else if (id == VC.RADIO.WIFI_ENABLE.Id) { _switched = WifiEnable != (b[0] != 0); WifiEnable = b[0] != 0; _pendingReads = 2; }
            else if (id == VC.RADIO.WIFI_FORGET.Id)
            {
                switch (b[0])
                {
                    case 0: _ssid = Array.Empty<byte>(); _committed = false; _state = 0; _reason = 0; _pendingReads = 2; break;
                    case 1:
                        _ssid = Array.Empty<byte>(); _committed = false; _state = 0; _reason = 0; WifiEnable = true;
                        DeviceToken = null; CtrlBits = 0; StoredPort = 0; BtConfig = 0; Bonds = 0; _pendingReads = 2;
                        break;
                    case 2: if (Bonds > 0) { Bonds = 0; _pendingReads = 2; } break;
                    default: return LinkStatus.VcValue;
                }
            }
            else if (id == VC.RADIO.CTRL_TOKEN.Id) { DeviceToken = b.All(x => x == 0) ? null : b; _pendingReads = 2; }
            else if (id == VC.RADIO.CTRL_CONFIG.Id) { CtrlBits = b[0]; QueuedBits = null; StoredPort = (ushort)(b[2] | b[3] << 8); _pendingReads = 2; }
            return LinkStatus.Ok;
        }

        /// <summary>The committed record reaches flash (wireless_store_write):
        /// join_apply runs only when the record changed, and wifi_join_set zeroes
        /// the attempt count and settles to OFF with the join switch off.</summary>
        private void Land()
        {
            _landing = false;
            if (SameRecordAsStored) return;
            _ssid = _staged;
            Rejoin();
        }

        private void Rejoin()
        {
            _netPolls = 0; _attempts = 0; _reason = 0; _settled = false;
            if (!WifiEnable) { _state = 0; _committed = false; return; }
            _state = 1; _committed = true; _joinPollsLeft = 1;
        }

        private void StepJoin()
        {
            if (!_committed || _settled) return;
            if (_joinPollsLeft > 0) { _joinPollsLeft--; _state = 2; _reason = FirstTryReason; _attempts++; return; }
            switch (JoinOutcome)
            {
                case Outcome.Joins:
                case Outcome.JoinsNoAddress:
                    if (_state != 3) { _state = 3; _reason = 0; _joins++; }
                    break;
                case Outcome.Fails: _state = 5; _reason = FailReason; break;
                case Outcome.Retries: _state = 4; _reason = FailReason; _attempts++; break;
            }
        }

        private static void Put16(byte[] b, int i, ushort v) { b[i] = (byte)v; b[i + 1] = (byte)(v >> 8); }
    }

    private const string Serial = "0123456789ABCDEF";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dspi-wifi-adopt-" + Guid.NewGuid().ToString("N"));
    private readonly WifiTokenStore _tokens;
    private readonly WifiDeviceRecords _records;
    private FakeRadio _fake = new();

    public WifiAdoptionTests()
    {
        Directory.CreateDirectory(_dir);
        _tokens = new WifiTokenStore(Path.Combine(_dir, "tokens.dat"));
        _records = new WifiDeviceRecords(Path.Combine(_dir, "devices.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private DspDevice Device() => new(_fake)
    {
        RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero },
        TimeoutRetryDelay = TimeSpan.Zero,
        WifiTiming = new WifiAdoptionTiming
        {
            WriteTimeout = TimeSpan.FromSeconds(1), WritePoll = TimeSpan.FromMilliseconds(1),
            JoinTimeout = TimeSpan.FromSeconds(1), JoinPoll = TimeSpan.FromMilliseconds(1),
            AddressTimeout = TimeSpan.FromMilliseconds(200), AddressPoll = TimeSpan.FromMilliseconds(1),
            LiveTimeout = TimeSpan.FromSeconds(1), LivePoll = TimeSpan.FromMilliseconds(1),
            BusyAttempts = 10, BusyInterval = TimeSpan.FromMilliseconds(1),
        },
    };

    private static WirelessErrorKind Fails(Action action) =>
        Assert.Throws<WirelessException>(action).Failure.Kind;

    private static string NewPassphrase() => "pw-" + Guid.NewGuid().ToString("N") + "-xyz";   // 38 bytes: both halves

    // ── Happy path ──

    [Fact]
    public void JoinThenEnableControl()
    {
        var d = Device();
        var first = d.ReadRadioSnapshot(_tokens.HasToken);
        Assert.Equal(Serial, first.Serial);
        Assert.Equal("02:00:00:00:00:01", first.Mac);
        Assert.Equal(WifiTokenState.NotSet, first.TokenState);
        Assert.Null(first.IpAddress);
        Assert.Null(first.Ssid);

        var pass = NewPassphrase();
        var stages = new List<WifiJoinStage>();
        var joined = d.JoinWifi("ExampleNet", pass, WifiSecurity.Wpa2, _tokens.HasToken, stages.Add);
        Assert.Equal("192.0.2.10", joined.IpAddress);
        Assert.Equal("ExampleNet", joined.Ssid);
        Assert.Equal(-50, joined.Rssi);
        Assert.Equal(6, joined.Channel);
        Assert.Equal(new[] { WifiJoinStage.SendingNetwork, WifiJoinStage.Saving,
            WifiJoinStage.Connecting, WifiJoinStage.WaitingForAddress }, stages);

        Assert.Equal(new[] { VC.RADIO.WIFI_SSID.Id, VC.RADIO.WIFI_PASSPHRASE.Id,
            VC.RADIO.WIFI_PASSPHRASE.Id, VC.RADIO.WIFI_COMMIT.Id }, _fake.Sets.Select(s => s.Command));
        Assert.Equal("ExampleNet"u8.ToArray(), _fake.SetsOf(VC.RADIO.WIFI_SSID).Single().Data);
        var halves = _fake.SetsOf(VC.RADIO.WIFI_PASSPHRASE).ToList();
        Assert.Equal(new ushort[] { 0, 1 }, halves.Select(h => h.Value));
        Assert.Equal(Encoding.ASCII.GetBytes(pass)[..32], halves[0].Data);
        Assert.Equal(Encoding.ASCII.GetBytes(pass)[32..], halves[1].Data);
        Assert.Equal(new byte[] { 2 }, _fake.SetsOf(VC.RADIO.WIFI_COMMIT).Single().Data);

        var on = d.ProvisionWifiControl(_tokens, _records, null, allowReplace: false, deviceName: "Living Room");
        var tokenSet = _fake.SetsOf(VC.RADIO.CTRL_TOKEN).Single();
        Assert.Equal(8, tokenSet.Data.Length);
        Assert.Equal(tokenSet.Data, _tokens.TokenFor(Serial));
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Single().Data);
        Assert.Equal(WifiTokenState.SetOnThisPc, on.TokenState);
        Assert.True(on.ControlLive);

        var rec = _records.RecordFor(Serial)!;
        Assert.Equal("02:00:00:00:00:01", rec.Mac);
        Assert.Equal(WifiControlConfig.DefaultPort, rec.Port);
        Assert.Equal("192.0.2.10", rec.LastHost);
        Assert.Equal("Living Room", rec.Name);
        Assert.True(rec.TokenSetHere);
        Assert.Equal(Serial, _records.RecordForMac("02:00:00:00:00:01")?.Serial);
        var recordsFile = File.ReadAllText(Path.Combine(_dir, "devices.json"));
        Assert.DoesNotContain(Convert.ToBase64String(tokenSet.Data), recordsFile);
        Assert.DoesNotContain(pass, recordsFile);
    }

    [Fact]
    public void CustomPortAndDisableKeepsIt()
    {
        var d = Device();
        d.ProvisionWifiControl(_tokens, _records, 50000, false);
        Assert.Equal(new byte[] { 1, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.Equal(50000, _records.RecordFor(Serial)!.Port);

        var off = d.DisableWifiControl(_tokens.HasToken);
        Assert.Equal(new byte[] { 0, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.False(off.ControlEnabled);
        Assert.True(_tokens.HasToken(Serial));
    }

    [Fact]
    public void OpenModeSetsOnlyItsBitAndKeepsThePort()
    {
        var d = Device();
        d.ProvisionWifiControl(_tokens, _records, 50000, false);
        _fake.CtrlBits |= 0x02;   // BLE control, which open mode must not touch

        var on = d.SetWifiOpenMode(true, _tokens.HasToken);
        Assert.Equal(new byte[] { 0x07, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.True(on.OpenMode);
        Assert.True(on.OpenModeLive);

        var off = d.SetWifiOpenMode(false, _tokens.HasToken);
        Assert.Equal(new byte[] { 0x03, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.False(off.OpenMode);
        Assert.True(_tokens.HasToken(Serial));
    }

    [Fact]
    public void OpenModeOutlivesTheControlSwitch()
    {
        _fake.CtrlBits = 0x04;
        var d = Device();
        var on = d.ProvisionWifiControl(_tokens, _records, null, false);
        Assert.Equal(new byte[] { 0x05, 0, 0, 0 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.True(on.OpenMode);

        var off = d.DisableWifiControl(_tokens.HasToken);
        Assert.Equal(new byte[] { 0x04, 0, 0, 0 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.True(off.OpenMode);
    }

    [Fact]
    public void AControlChangeStartsFromTheQueuedSwitches()
    {
        _fake.CtrlBits = 0x04;
        _fake.QueuedBits = 0x07;   // another host's write, not in flash yet
        Assert.True(Device().ReadRadioSnapshot(_tokens.HasToken).ControlEnabled);
        Device().SetWifiOpenMode(false, _tokens.HasToken);
        Assert.Equal(new byte[] { 0x03, 0, 0, 0 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
    }

    [Theory]
    [InlineData(0x04)]
    [InlineData(0x06)]   // only Bluetooth control is on
    public void ANewTokenAloneLeavesControlOff(byte bits)
    {
        _fake.CtrlBits = bits;
        var snap = Device().RegenerateWifiToken(_tokens, _records);
        Assert.Equal(WifiTokenState.SetOnThisPc, snap.TokenState);
        Assert.False(snap.ControlEnabled);
        Assert.Empty(_fake.SetsOf(VC.RADIO.CTRL_CONFIG));
        Assert.Equal(_fake.DeviceToken, _tokens.TokenFor(Serial));
    }

    // ── Bluetooth control ──

    [Fact]
    public void BluetoothControlSetsATokenWhereNoneIsAndKeepsTheRest()
    {
        _fake.StoredPort = 50000;
        var d = Device();
        var on = d.EnableBluetoothControl(_tokens, _records, false);
        Assert.Equal(new byte[] { 0x02, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
        Assert.Equal(_fake.DeviceToken, _tokens.TokenFor(Serial));
        Assert.True(on is { BluetoothControlSupported: true, BluetoothControlEnabled: true, BluetoothControlLive: true, ControlEnabled: false });
        Assert.Equal("C0A1B2C3D4E5", on.BluetoothAddress);
        Assert.Null(_records.RecordFor(Serial));   // Wi-Fi control is off

        var token = _fake.DeviceToken;
        d.ProvisionWifiControl(_tokens, _records, null, false);
        d.DisableBluetoothControl(_tokens.HasToken);
        Assert.Equal(0x01, _fake.CtrlBits);
        token = _fake.DeviceToken;
        d.EnableBluetoothControl(_tokens, _records, false);
        Assert.Equal(0x03, _fake.CtrlBits);
        Assert.Equal(token, _fake.DeviceToken);   // the one here serves both links
    }

    [Fact]
    public void BluetoothControlAsksBeforeReplacingAnotherComputersToken()
    {
        _fake.DeviceToken = new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 };
        _fake.CtrlBits = 0x01;
        var d = Device();
        Assert.Equal(WirelessErrorKind.TokenUnknownHere, Fails(() => d.EnableBluetoothControl(_tokens, _records, false)));
        Assert.Empty(_fake.Sets);
        d.EnableBluetoothControl(_tokens, _records, true);
        Assert.Equal(_fake.DeviceToken, _tokens.TokenFor(Serial));
        Assert.NotNull(_records.RecordFor(Serial));   // the token opens Wi-Fi control as well

        // Open mode needs none, so another computer's stays.
        _tokens.Remove(Serial);
        _fake.DeviceToken = new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 };
        _fake.CtrlBits = 0x04;
        d.EnableBluetoothControl(_tokens, _records, false);
        Assert.Equal(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, _fake.DeviceToken);
        Assert.Equal(0x06, _fake.CtrlBits);
    }

    [Fact]
    public void BluetoothControlThatNeverStartsIsSaid()
    {
        _fake.BleRefused = true;
        Assert.Equal(WirelessErrorKind.TimedOut, Fails(() => Device().EnableBluetoothControl(_tokens, _records, false)));
    }

    [Fact]
    public void ForgetNetworkAndJoinSwitch()
    {
        var d = Device();
        d.JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken);
        var forgot = d.ForgetWifiNetwork(_tokens.HasToken);
        Assert.Equal(new byte[] { 0 }, _fake.SetsOf(VC.RADIO.WIFI_FORGET).Single().Data);
        Assert.Null(forgot.Ssid);

        var off = d.SetWifiJoin(false, _tokens.HasToken);
        Assert.Equal(new byte[] { 0 }, _fake.SetsOf(VC.RADIO.WIFI_ENABLE).Single().Data);
        Assert.False(off.WifiEnabled);
    }

    // ── Join failures ──

    [Theory]
    [InlineData(2)]   // AUTH_FAILED
    [InlineData(3)]   // HANDSHAKE
    public void WrongPassphrase(byte reason)
    {
        _fake.JoinOutcome = FakeRadio.Outcome.Fails;
        _fake.FailReason = reason;
        var pass = NewPassphrase();
        var e = Assert.Throws<WirelessException>(() => Device().JoinWifi("ExampleNet", pass, WifiSecurity.Wpa2, _tokens.HasToken));
        Assert.Equal(WirelessErrorKind.WrongPassphrase, e.Failure.Kind);
        Assert.DoesNotContain(pass, e.ToString());
        Assert.DoesNotContain(pass, e.Failure.ToString());
    }

    [Fact]
    public void NetworkNotFound()
    {
        _fake.JoinOutcome = FakeRadio.Outcome.Retries;
        _fake.FailReason = 1;
        Assert.Equal(WirelessErrorKind.NetworkNotFound,
            Fails(() => Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken)));
    }

    [Fact]
    public void ControlIsNotLiveUntilTheDeviceHasJoined()
    {
        var on = Device().ProvisionWifiControl(_tokens, _records, null, false);
        Assert.True(on.ControlEnabled);
        Assert.False(on.ControlLive);
        Assert.Equal(("Not ready yet", WirelessTint.Orange), Wireless.Pill(on.ControlLive, on.ControlEnabled));
        Assert.NotNull(Wireless.ControlWarning(on.ControlEnabled, on.ControlLive, on.WifiState));
    }

    [Fact]
    public void StaleAttemptCountDoesNotCutTheJoinShort()
    {
        // The old network had failed many times; the new one misses once, then joins.
        _fake.Preset(state: 4, attempts: 9, joins: 1, ssid: "OldNet");
        _fake.JoinOutcome = FakeRadio.Outcome.Joins;
        _fake.FirstTryReason = 1;
        var joined = Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken);
        Assert.Equal("192.0.2.10", joined.IpAddress);
    }

    [Fact]
    public void JoinSwitchOffFailsAtOnce()
    {
        _fake.WifiEnable = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(WirelessErrorKind.WifiOff,
            Fails(() => Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken)));
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(900));   // well inside the 1 s join timeout
    }

    [Fact]
    public void ReenteringTheJoinedNetworkSucceeds()
    {
        _fake.Preset(state: 3, attempts: 0, joins: 4, ssid: "ExampleNet");
        _fake.SameRecordAsStored = true;
        var joined = Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken);
        Assert.Equal("192.0.2.10", joined.IpAddress);
    }

    [Fact]
    public void OtherJoinFailure()
    {
        _fake.JoinOutcome = FakeRadio.Outcome.Fails;
        _fake.FailReason = 8;
        var e = Assert.Throws<WirelessException>(() => Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken));
        Assert.Equal(new WirelessFailure(WirelessErrorKind.JoinFailed, WifiJoinReason.BadConfig), e.Failure);
    }

    [Fact]
    public void JoinedButNoAddress()
    {
        _fake.JoinOutcome = FakeRadio.Outcome.JoinsNoAddress;
        Assert.Equal(WirelessErrorKind.NoAddress,
            Fails(() => Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken)));
    }

    [Fact]
    public void InvalidInputWritesNothing()
    {
        var d = Device();
        Assert.Equal(WirelessErrorKind.InvalidSsid, Fails(() => d.JoinWifi("", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken)));
        Assert.Equal(WirelessErrorKind.InvalidPassphrase, Fails(() => d.JoinWifi("ExampleNet", "short", WifiSecurity.Wpa2, _tokens.HasToken)));
        Assert.Equal(WirelessErrorKind.InvalidPassphrase, Fails(() => d.JoinWifi("ExampleNet", "", WifiSecurity.Wpa3, _tokens.HasToken)));
        Assert.Equal(WirelessErrorKind.InvalidPort, Fails(() => d.ProvisionWifiControl(_tokens, _records, 80, false)));
        Assert.Empty(_fake.Sets);
    }

    [Fact]
    public void OpenNetworkSendsNoPassphrase()
    {
        var d = Device();
        d.JoinWifi("ExampleNet", "ignored-for-open", WifiSecurity.Open, _tokens.HasToken);
        Assert.Empty(_fake.SetsOf(VC.RADIO.WIFI_PASSPHRASE));
        Assert.Equal(new byte[] { 1 }, _fake.SetsOf(VC.RADIO.WIFI_COMMIT).Single().Data);
    }

    /// <summary>The firmware starts no new join for a record it already holds: the
    /// old FAILED is not this attempt's, and Wi-Fi off and on tries again.</summary>
    [Fact]
    public void ReenteringANetworkThatHadFailedTriesItAgain()
    {
        _fake.Preset(state: 5, attempts: 4, joins: 0, ssid: "ExampleNet", reason: 1);
        _fake.SameRecordAsStored = true;
        var joined = Device().JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken);
        Assert.Equal("192.0.2.10", joined.IpAddress);
        Assert.Equal(new byte[] { 0, 1 }, _fake.SetsOf(VC.RADIO.WIFI_ENABLE).Select(s => s.Data[0]));
    }

    [Fact]
    public void TheStoredNetworkKeepsItsKeyWithNoPassword()
    {
        _fake.Preset(state: 5, attempts: 4, joins: 0, ssid: "ExampleNet", reason: 1);
        Device().JoinWifi("ExampleNet", "", WifiSecurity.Auto, _tokens.HasToken);
        Assert.Empty(_fake.SetsOf(VC.RADIO.WIFI_PASSPHRASE));
        Assert.Equal(new byte[] { 0 }, _fake.SetsOf(VC.RADIO.WIFI_COMMIT).Single().Data);
    }

    [Fact]
    public void ARefusedCommandIsNotAMissingRadio()
    {
        _fake.Script[VC.RADIO.WIFI_ENABLE.Id] = new Queue<LinkStatus>(new[] { LinkStatus.VcUnknown });
        Assert.Equal(WirelessErrorKind.DeviceRefused, Fails(() => Device().SetWifiJoin(false, _tokens.HasToken)));
    }

    [Fact]
    public void AutomaticWithNoPasswordCommitsAsOpen()
    {
        // The firmware's stage starts from the stored record: Automatic with no
        // key would reuse the previous network's key.
        Device().JoinWifi("Cafe", "", WifiSecurity.Auto, _tokens.HasToken);
        Assert.Empty(_fake.SetsOf(VC.RADIO.WIFI_PASSPHRASE));
        Assert.Equal(new byte[] { 1 }, _fake.SetsOf(VC.RADIO.WIFI_COMMIT).Single().Data);
    }

    // ── Radio ──

    [Fact]
    public void NoRadioFitted()
    {
        _fake.RadioFitted = false;
        var d = Device();
        Assert.Equal(WirelessErrorKind.RadioAbsent, Fails(() => d.ReadRadioSnapshot(_tokens.HasToken)));
        Assert.Equal(WirelessErrorKind.RadioAbsent, Fails(() => d.JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken)));
        Assert.Empty(_fake.Sets);
    }

    // ── Token ──

    [Fact]
    public void TokenFromAnotherComputerNeedsConsent()
    {
        _fake.DeviceToken = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        _fake.CtrlBits = 1;
        var d = Device();
        Assert.Equal(WifiTokenState.SetByAnotherComputer, d.ReadRadioSnapshot(_tokens.HasToken).TokenState);

        Assert.Equal(WirelessErrorKind.TokenUnknownHere, Fails(() => d.ProvisionWifiControl(_tokens, _records, null, false)));
        Assert.Empty(_fake.Sets);
        Assert.False(_tokens.HasToken(Serial));

        var on = d.ProvisionWifiControl(_tokens, _records, null, allowReplace: true);
        var sent = _fake.SetsOf(VC.RADIO.CTRL_TOKEN).Single().Data;
        Assert.Equal(sent, _tokens.TokenFor(Serial));
        Assert.NotEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, sent);
        Assert.Equal(WifiTokenState.SetOnThisPc, on.TokenState);
    }

    [Fact]
    public void FailedTokenWriteRestoresTheStore()
    {
        var previous = WifiTokenStore.MakeToken();
        _tokens.Store(Serial, previous);
        _fake.Script[VC.RADIO.CTRL_TOKEN.Id] = new Queue<LinkStatus>(new[] { LinkStatus.VcState });
        var e = Assert.Throws<WirelessException>(() => Device().ProvisionWifiControl(_tokens, _records, null, true));
        Assert.Equal(WirelessErrorKind.DeviceRefused, e.Failure.Kind);
        Assert.Equal(LinkStatus.VcState, e.Failure.Status);
        Assert.Equal(previous, _tokens.TokenFor(Serial));
        Assert.Empty(_fake.SetsOf(VC.RADIO.CTRL_CONFIG));
        Assert.Null(_records.RecordFor(Serial));
    }

    [Fact]
    public void FailedTokenWriteWithNoPreviousTokenLeavesNone()
    {
        _fake.Script[VC.RADIO.CTRL_TOKEN.Id] = new Queue<LinkStatus>(new[] { LinkStatus.VcValue });
        Assert.Equal(WirelessErrorKind.DeviceRefused, Fails(() => Device().ProvisionWifiControl(_tokens, _records, null, false)));
        Assert.False(_tokens.HasToken(Serial));
    }

    [Fact]
    public void BusyTokenWriteIsRetriedWithTheSameToken()
    {
        _fake.Script[VC.RADIO.CTRL_TOKEN.Id] = new Queue<LinkStatus>(Enumerable.Repeat(LinkStatus.VcBusy, 6));
        Device().ProvisionWifiControl(_tokens, _records, null, false);
        var writes = _fake.SetsOf(VC.RADIO.CTRL_TOKEN).ToList();
        Assert.Equal(7, writes.Count);
        Assert.Single(writes.Select(w => Convert.ToHexString(w.Data)).Distinct());
        Assert.Equal(writes.Last().Data, _tokens.TokenFor(Serial));
    }

    [Fact]
    public void RegenerateReplacesTheTokenAndKeepsThePort()
    {
        var d = Device();
        d.ProvisionWifiControl(_tokens, _records, 50000, false);
        var first = _tokens.TokenFor(Serial);
        d.ProvisionWifiControl(_tokens, _records, null, allowReplace: true);
        Assert.NotEqual(first, _tokens.TokenFor(Serial));
        Assert.Equal(_fake.SetsOf(VC.RADIO.CTRL_TOKEN).Last().Data, _tokens.TokenFor(Serial));
        Assert.Equal(new byte[] { 1, 0, 0x50, 0xC3 }, _fake.SetsOf(VC.RADIO.CTRL_CONFIG).Last().Data);
    }

    // ── Reset (WIFI_FORGET scope 1) ──

    private DspDevice Adopted()
    {
        _fake.Bonds = 2;
        _fake.BtConfig = 0x07;
        var d = Device();
        d.JoinWifi("ExampleNet", NewPassphrase(), WifiSecurity.Auto, _tokens.HasToken);
        d.ProvisionWifiControl(_tokens, _records, null, false);
        Assert.True(_tokens.HasToken(Serial));
        Assert.NotNull(_records.RecordFor(Serial));
        return d;
    }

    [Fact]
    public void ResetClearsEverythingAndDropsTheTokenAndRecord()
    {
        var d = Adopted();
        var ble = new BleDeviceRecords(Path.Combine(_dir, "ble.json"));
        ble.Save(new BleDeviceRecord { Serial = Serial, ControlOn = true });
        var snap = d.ResetWirelessSettings(_tokens, _records, ble);
        Assert.Null(ble.RecordFor(Serial));
        Assert.Equal(new byte[] { 1 }, _fake.SetsOf(VC.RADIO.WIFI_FORGET).Single().Data);
        Assert.Null(snap.Ssid);
        Assert.False(snap.ControlEnabled);
        Assert.Equal(WifiTokenState.NotSet, snap.TokenState);
        Assert.Equal(0, _fake.Bonds);
        Assert.Equal(0, _fake.BtConfig);
        Assert.False(_tokens.HasToken(Serial));
        Assert.Null(_records.RecordFor(Serial));
    }

    [Fact]
    public void BusyResetIsRetried()
    {
        var d = Adopted();
        _fake.Script[VC.RADIO.WIFI_FORGET.Id] = new Queue<LinkStatus>(Enumerable.Repeat(LinkStatus.VcBusy, 5));
        d.ResetWirelessSettings(_tokens, _records);
        Assert.Equal(6, _fake.SetsOf(VC.RADIO.WIFI_FORGET).Count());
        Assert.False(_tokens.HasToken(Serial));
    }

    [Fact]
    public void RefusedResetKeepsTheToken()
    {
        var d = Adopted();
        _fake.Script[VC.RADIO.WIFI_FORGET.Id] = new Queue<LinkStatus>(new[] { LinkStatus.VcState });
        var e = Assert.Throws<WirelessException>(() => d.ResetWirelessSettings(_tokens, _records));
        Assert.True(e.Failure.IsRefusal);
        Assert.True(_tokens.HasToken(Serial));   // nothing was queued, so the device still holds it
        Assert.NotNull(_records.RecordFor(Serial));
    }

    [Fact]
    public void WriteStillPendingAtTheDeadline()
    {
        var d = Adopted();
        _fake.WriteNeverLands = true;
        Assert.Equal(WirelessErrorKind.StillSaving, Fails(() => d.ResetWirelessSettings(_tokens, _records)));
        Assert.False(_tokens.HasToken(Serial));   // accepted means queued: the token goes anyway
        Assert.Null(_records.RecordFor(Serial));
    }

    [Fact]
    public void UnpluggedMidReset()
    {
        var d = Adopted();
        _fake.UnplugAfterSets = 1;
        Assert.Equal(WirelessErrorKind.Disconnected, Fails(() => d.ResetWirelessSettings(_tokens, _records)));
        Assert.False(_tokens.HasToken(Serial));
    }
}
