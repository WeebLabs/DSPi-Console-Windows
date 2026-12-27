using System;
using System.Linq;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

/// <summary>Settings > Wireless models: reply layouts (firmware vc_page_radio.c),
/// wording (Mac WirelessSettingsView, wifi_device_ux_shape.md section 3) and
/// the join dialog's rules (firmware wifi_creds_check).</summary>
public class WirelessModelsTests
{
    // ── Replies ──

    [Fact]
    public void WifiStatusDecodes()
    {
        Assert.Null(WifiStatus.FromReply(new byte[39]));
        var d = new byte[40];
        d[0] = 3; d[1] = 0; d[3] = 0x02 | 0x04 | 0x08; d[4] = unchecked((byte)-58); d[5] = 6;
        d[12] = 7; d[14] = 2; d[15] = 1;
        var s = WifiStatus.FromReply(d)!;
        Assert.Equal(WifiJoinState.Joined, s.State);
        Assert.Equal(-58, s.Rssi);
        Assert.Equal(6, s.Channel);
        Assert.Equal(7, s.Attempts);
        Assert.Equal(0x0102, s.Joins);
        Assert.True(s.Enabled && s.WritePending && s.StageOpen);
        Assert.False(s.NetworkStored);
    }

    [Fact]
    public void ControlConfigDecodesAndEncodes()
    {
        var c = WifiControlConfig.FromReply(new byte[] { 0x05, 0x0D, 0x50, 0xC3, 0x50, 0xC3, 0, 0 })!;
        Assert.Equal(WifiControlConfig.UdpBit | WifiControlConfig.OpenBit, c.BitsToHold);
        Assert.True(c.TokenProvisioned && c.UdpLive && c.OpenLive);
        Assert.False(c.WritePending);
        Assert.Equal(50000, c.StoredPort);
        Assert.Equal(50000, c.PortInUse);
        Assert.Null(WifiControlConfig.FromReply(new byte[7]));
        Assert.Equal(new byte[] { 1, 0, 0x50, 0xC3 }, WifiControlConfig.Payload(1, 50000));
        Assert.Equal(43715, WifiControlConfig.DefaultPort);
    }

    [Fact]
    public void OtherRepliesDecode()
    {
        var status = new byte[32];
        new byte[] { 0x02, 0, 0, 0, 0xAB, 0x01 }.CopyTo(status, 12);
        Assert.Equal("02:00:00:00:ab:01", RadioReplies.Mac(status));
        Assert.Equal("02:00:00:00:ab:01", RadioReplies.NormalizedMac("02-00-00-00-AB-01"));

        var ssid = new byte[33];
        Assert.Null(RadioReplies.Ssid(ssid));
        ssid[0] = 10; "ExampleNet"u8.ToArray().CopyTo(ssid, 1);
        Assert.Equal("ExampleNet", RadioReplies.Ssid(ssid));

        var net = new byte[68];
        net[4] = 192; net[5] = 0; net[6] = 2; net[7] = 40;
        Assert.Null(RadioReplies.IpAddress(net));   // flag 2 (address in use) clear
        net[1] = 0x03;
        Assert.Equal("192.0.2.40", RadioReplies.IpAddress(net));

        var serial = new byte[16];
        "4BA1DDB9D1443D6A"u8.ToArray().CopyTo(serial, 0);
        Assert.Equal("4BA1DDB9D1443D6A", RadioReplies.Serial(serial));
        Assert.Null(RadioReplies.Serial(new byte[16]));
    }

    // ── Wording ──

    [Theory]
    [InlineData(-40, "good")]
    [InlineData(-60, "good")]
    [InlineData(-61, "fair")]
    [InlineData(-72, "fair")]
    [InlineData(-73, "weak")]
    public void SignalWords(int rssi, string word) => Assert.Equal(word, Wireless.SignalWord(rssi));

    private static RadioSnapshot Joined => new()
    {
        Serial = "0123456789ABCDEF", Mac = "02:00:00:00:00:01", WifiState = WifiJoinState.Joined, WifiEnabled = true,
        Ssid = "ExampleNet", Rssi = -58, Channel = 6, IpAddress = "192.0.2.40",
    };

    [Fact]
    public void NetworkStatusLines()
    {
        Assert.Equal(("Connected. Signal strength: good (-58 dBm). Wi-Fi channel: 6.", WirelessTint.Secondary), Wireless.NetworkStatus(Joined));
        Assert.Equal(("Connected, waiting for an IP address from the router", WirelessTint.Orange),
            Wireless.NetworkStatus(Joined with { IpAddress = null }));
        Assert.Equal((Wireless.NoNetwork, WirelessTint.Secondary), Wireless.NetworkStatus(Joined with { Ssid = null }));
        Assert.Equal("Wi-Fi is off, so the device is not connected to any network.",
            Wireless.NetworkStatus(Joined with { WifiEnabled = false }).Text);
        Assert.Equal("Connecting to ExampleNet...",
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.Joining }).Text);
        Assert.Equal(("Could not connect to ExampleNet: the network did not accept the password.", WirelessTint.Red),
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.Failed, WifiReason = WifiJoinReason.AuthFailed }));
        Assert.Equal(WirelessTint.Orange,
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.RetryWait, WifiReason = WifiJoinReason.NotFound }).Tint);
        Assert.Equal("Choose network...", Wireless.NetworkButton(null));
        Assert.Equal("Change network...", Wireless.NetworkButton("ExampleNet"));
        Assert.Equal("Change network...", Wireless.NetworkButton(null, reachedOverWifi: true));
    }

    [Fact]
    public void JoiningLines()
    {
        Assert.Equal("Sending the network details to the device...", Wireless.JoiningText(WifiJoinStage.SendingNetwork, "X"));
        Assert.Equal("Saving the change to the device...", Wireless.JoiningText(WifiJoinStage.Saving, "X"));
        Assert.Equal("Connecting to ExampleNet...", Wireless.JoiningText(WifiJoinStage.Connecting, "ExampleNet"));
        Assert.Equal("Connecting to the network...", Wireless.JoiningText(WifiJoinStage.WaitingForAddress, null));
    }

    [Fact]
    public void PillAndControlWarning()
    {
        Assert.Equal(("Ready to use", WirelessTint.Green), Wireless.Pill(live: true, configEnabled: true));
        Assert.Equal(("Not ready yet", WirelessTint.Orange), Wireless.Pill(live: false, configEnabled: true));
        Assert.Equal(("Turned off", WirelessTint.Secondary), Wireless.Pill(live: false, configEnabled: false));
        Assert.Equal("This starts working once the device is connected to a Wi-Fi network.",
            Wireless.ControlWarning(enabled: true, live: false, WifiJoinState.Joining));
        Assert.Null(Wireless.ControlWarning(enabled: true, live: true, WifiJoinState.Joining));
        Assert.Null(Wireless.ControlWarning(enabled: false, live: false, WifiJoinState.Off));
    }

    [Fact]
    public void TokenRow()
    {
        Assert.Equal(("This PC has the key and can control the device", WirelessTint.Secondary), Wireless.TokenText(WifiTokenState.SetOnThisPc, false));
        Assert.Equal(WirelessTint.Orange, Wireless.TokenText(WifiTokenState.SetByAnotherComputer, false).Tint);
        Assert.StartsWith("The key was created on another computer.", Wireless.TokenText(WifiTokenState.SetByAnotherComputer, false).Text);
        Assert.Equal("No access key has been created yet", Wireless.TokenText(WifiTokenState.NotSet, false).Text);
        // Open mode rewords the row.
        Assert.Equal("This PC has the key, but none is needed while any computer or app is allowed",
            Wireless.TokenText(WifiTokenState.SetOnThisPc, true).Text);
        Assert.Equal("No key is needed while any computer or app is allowed", Wireless.TokenText(WifiTokenState.NotSet, true).Text);
        Assert.Equal("No key is needed while any computer or app is allowed", Wireless.TokenText(WifiTokenState.SetByAnotherComputer, true).Text);
        Assert.Equal("Create access key", Wireless.TokenButton(WifiTokenState.NotSet));
        Assert.Equal("Replace access key", Wireless.TokenButton(WifiTokenState.SetByAnotherComputer));
    }

    [Fact]
    public void PortText()
    {
        Assert.Equal("43715 (default)", Wireless.PortText(43715, 0));
        Assert.Equal("43715 (default)", Wireless.PortText(0, 0));
        Assert.Equal("50000", Wireless.PortText(50000, 50000));
    }

    [Fact]
    public void FailuresGoUnderTheirSection()
    {
        var (text, _, area) = Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.NetworkNotFound), WirelessArea.Control, "ExampleNet");
        Assert.Equal("The device could not find ExampleNet. Check the network name, and that the device is in range of it.", text);
        Assert.Equal(WirelessArea.Network, area);

        var join = Wireless.FailureLine(new WirelessFailure(WirelessErrorKind.JoinFailed, WifiJoinReason.Ioctl), WirelessArea.Network, null);
        Assert.Equal(("Could not connect to the network: the device's Wi-Fi radio refused the request.", null, WirelessArea.Network), join);

        Assert.Equal(WirelessArea.Control,
            Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere), WirelessArea.Reset, null).Area);
        // Anything else goes where the action was.
        // Bluetooth control is on another page, so its failures stay there.
        Assert.Equal(WirelessArea.BluetoothControl,
            Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere), WirelessArea.BluetoothControl, null).Area);

        Assert.Equal(WirelessArea.Reset,
            Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.StillSaving), WirelessArea.Reset, null).Area);
        var refused = new WirelessFailure(WirelessErrorKind.DeviceRefused, Status: LinkStatus.VcState, Refusal: "not allowed in the current state");
        Assert.Equal("The device refused the change: not allowed in the current state.", refused.UserMessage);
        Assert.True(refused.IsRefusal);
    }

    [Fact]
    public void BleStatusHasTheAddressOnceTheDeviceMadeOne()
    {
        var b = new byte[BleControlStatus.Length];
        new byte[] { 0xC0, 0xA1, 0xB2, 0xC3, 0xD4, 0xE5 }.CopyTo(b, 4);
        Assert.Null(BleControlStatus.FromReply(b)!.Address);
        b[0] = 0x20;
        Assert.Equal("C0A1B2C3D4E5", BleControlStatus.FromReply(b)!.Address);
        Assert.Null(BleControlStatus.FromReply(b.AsSpan(1)));
    }

    [Fact]
    public void CopyIsPlainAndSaysPc()
    {
        var all = Enum.GetValues<WirelessErrorKind>().Select(k => new WirelessFailure(k).UserMessage)
            .Concat(new[]
            {
                Wireless.OverWifiBanner, Wireless.ControlDetail, Wireless.RegenerateMessage, Wireless.OpenModeText(true, true).AlertMessage,
                Wireless.ResetAlertMessage(false), Wireless.ResetAlertMessage(true), Wireless.OverBluetoothBanner,
                Wireless.BluetoothControlDetail, Wireless.PcBluetoothOff, Wireless.PcBluetoothDenied, Wireless.PcBluetoothNone, Wireless.TokenSetElsewhere, Wireless.TokenKeptText, Wireless.ResetDetail,
                Wireless.Footer, Wireless.RadioAbsentText, Wireless.AccessCoversBluetooth, Wireless.BluetoothKeyNote,
            }).ToList();
        foreach (var s in all)
        {
            Assert.False(string.IsNullOrEmpty(s));
            Assert.DoesNotContain("—", s);
            Assert.DoesNotContain("Mac ", s);
            Assert.DoesNotContain("Mac.", s);
        }
        Assert.Contains("only over USB until you set up Wi-Fi again.", Wireless.ResetAlertMessage(false));
        Assert.Contains("only over USB until you set up Wi-Fi or Bluetooth again.", Wireless.ResetAlertMessage(true));
    }

    // ── Join dialog ──

    [Theory]
    [InlineData("ExampleNet", "", WifiSecurity.Auto, null)]                       // open network
    [InlineData("ExampleNet", "anything", WifiSecurity.Open, null)]               // None ignores the password
    [InlineData("ExampleNet", "12345678", WifiSecurity.Wpa2, null)]
    [InlineData("ExampleNet", "short", WifiSecurity.Wpa2, WirelessErrorKind.InvalidPassphrase)]
    [InlineData("ExampleNet", "", WifiSecurity.Wpa3, WirelessErrorKind.InvalidPassphrase)]
    [InlineData("", "12345678", WifiSecurity.Auto, WirelessErrorKind.InvalidSsid)]
    [InlineData("ExampleNet", "pässwörd-1", WifiSecurity.Auto, WirelessErrorKind.InvalidPassphrase)]   // printable ASCII only
    public void JoinValidation(string ssid, string password, WifiSecurity security, WirelessErrorKind? expected)
    {
        Assert.Equal(expected, Wireless.ValidateJoin(ssid, password, security));
        Assert.Equal(expected == null, Wireless.CanJoin(ssid, password, security));
    }

    [Fact]
    public void NameAndPasswordLengths()
    {
        Assert.Null(Wireless.ValidateJoin(new string('a', 32), "12345678", WifiSecurity.Auto));
        Assert.Equal(WirelessErrorKind.InvalidSsid, Wireless.ValidateJoin(new string('a', 33), "12345678", WifiSecurity.Auto));
        // 32 bytes of UTF-8 is the limit, not 32 characters.
        Assert.Equal(WirelessErrorKind.InvalidSsid, Wireless.ValidateJoin(new string('é', 17), "12345678", WifiSecurity.Auto));
        Assert.Null(Wireless.ValidateJoin(new string('é', 16), "12345678", WifiSecurity.Auto));

        Assert.Null(Wireless.ValidateJoin("N", new string('x', 63), WifiSecurity.Wpa2));
        Assert.NotNull(Wireless.ValidateJoin("N", new string('x', 64), WifiSecurity.Wpa2));   // 64 but not hex
        var hex = string.Concat(Enumerable.Repeat("0123456789abcDEF", 4));
        Assert.Null(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa2));
        Assert.Null(Wireless.ValidateJoin("N", hex, WifiSecurity.Auto));
        // A PMK cannot do WPA3 (the firmware refuses it at commit).
        Assert.NotNull(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa3));
        Assert.NotNull(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa2Wpa3));
        Assert.NotNull(Wireless.ValidateJoin("N", new string('x', 65), WifiSecurity.Wpa2));
    }

    [Fact]
    public void AutomaticWithNoPasswordCommitsAsOpenExceptForTheSameNetwork()
    {
        Assert.Equal(WifiSecurity.Open, Wireless.CommitSecurity(WifiSecurity.Auto, "", sameNetwork: false));
        Assert.Equal(WifiSecurity.Auto, Wireless.CommitSecurity(WifiSecurity.Auto, "", sameNetwork: true));
        Assert.Equal(WifiSecurity.Auto, Wireless.CommitSecurity(WifiSecurity.Auto, "12345678", sameNetwork: false));
        Assert.Equal(WifiSecurity.Wpa3, Wireless.CommitSecurity(WifiSecurity.Wpa3, "12345678", sameNetwork: false));
    }

    // ── Country, open mode, reading again ──

    [Fact]
    public void CountryReadsTheCodeInUse()
    {
        var c = WifiCountry.FromReply(new byte[] { 0, 0, (byte)'D', (byte)'E', 0, 0 })!;
        Assert.Equal("Germany (DE)", c.Text);
        Assert.False(c.Refused);
        var refused = WifiCountry.FromReply(new byte[] { 0, 0, (byte)'X', (byte)'X', 1, 0 })!;
        Assert.Equal(("Worldwide (XX)", true), (refused.Text, refused.Refused));
        Assert.Null(WifiCountry.FromReply(new byte[6]));
        Assert.Null(WifiCountry.FromReply(new byte[5]));
    }

    [Fact]
    public void OpenModeCopyNamesTheLinksThatAreOn()
    {
        Assert.Equal("Let any computer or app on the same network control this DSPi?", Wireless.OpenModeText(true, false).AlertTitle);
        Assert.Equal("Let any computer or app in Bluetooth range control this DSPi?", Wireless.OpenModeText(false, true).AlertTitle);
        Assert.Equal("When on, no access key is needed: any computer or app on the same network or in Bluetooth range can control this DSPi.",
            Wireless.OpenModeText(true, true).Caption);
    }

    [Fact]
    public void ThePageReadsAgainWhileTheDeviceSavesOrConnects()
    {
        var idle = new RadioSnapshot { Ssid = "N", WifiEnabled = true, WifiState = WifiJoinState.Joined, IpAddress = "192.0.2.1" };
        Assert.Null(Wireless.FollowUp(idle));
        Assert.Equal((TimeSpan.FromMilliseconds(250), 24), Wireless.FollowUp(idle with { Saving = true }));
        var connecting = idle with { IpAddress = null };
        Assert.Equal((TimeSpan.FromSeconds(2), 15), Wireless.FollowUp(connecting));
        Assert.NotNull(Wireless.FollowUp(idle with { WifiState = WifiJoinState.Joining, IpAddress = null }));
        Assert.Null(Wireless.FollowUp(connecting with { WifiEnabled = false }));
        Assert.Null(Wireless.FollowUp(connecting with { WifiState = WifiJoinState.Failed }));

        var missed = WirelessFailure.Of(WirelessErrorKind.NetworkNotFound);
        Assert.True(Wireless.JoinedAfterAll(missed, idle));
        Assert.False(Wireless.JoinedAfterAll(missed, connecting));
        Assert.False(Wireless.JoinedAfterAll(WirelessFailure.Of(WirelessErrorKind.StillSaving), idle));
    }
}
