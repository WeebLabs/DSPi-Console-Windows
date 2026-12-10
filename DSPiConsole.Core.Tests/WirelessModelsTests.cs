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
        Assert.True(c.UdpStored && c.OpenStored);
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
        Assert.Equal(("Connected, signal good (-58 dBm), channel 6", WirelessTint.Secondary), Wireless.NetworkStatus(Joined));
        Assert.Equal(("Connected, waiting for an address from the router", WirelessTint.Orange),
            Wireless.NetworkStatus(Joined with { IpAddress = null }));
        Assert.Equal((Wireless.NotSet, WirelessTint.Secondary), Wireless.NetworkStatus(Joined with { Ssid = null }));
        Assert.Equal("Wi-Fi is off. The device will not join any network.",
            Wireless.NetworkStatus(Joined with { WifiEnabled = false }).Text);
        Assert.Equal("Connecting to ExampleNet...",
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.Joining }).Text);
        Assert.Equal(("Could not join ExampleNet (authentication failed).", WirelessTint.Red),
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.Failed, WifiReason = WifiJoinReason.AuthFailed }));
        Assert.Equal(WirelessTint.Orange,
            Wireless.NetworkStatus(Joined with { WifiState = WifiJoinState.RetryWait, WifiReason = WifiJoinReason.NotFound }).Tint);
        Assert.Equal("Choose...", Wireless.NetworkButton(null));
        Assert.Equal("Change...", Wireless.NetworkButton("ExampleNet"));
        Assert.Equal("Change...", Wireless.NetworkButton(null, reachedOverWifi: true));
    }

    [Fact]
    public void JoiningLines()
    {
        Assert.Equal("Setting the country...", Wireless.JoiningText(WifiJoinStage.SettingCountry, "X"));
        Assert.Equal("Sending the network...", Wireless.JoiningText(WifiJoinStage.SendingNetwork, "X"));
        Assert.Equal("Saving to the device...", Wireless.JoiningText(WifiJoinStage.Saving, "X"));
        Assert.Equal("Connecting to ExampleNet...", Wireless.JoiningText(WifiJoinStage.Connecting, "ExampleNet"));
        Assert.Equal("Connecting to the network...", Wireless.JoiningText(WifiJoinStage.WaitingForAddress, null));
    }

    [Fact]
    public void PillAndControlWarning()
    {
        Assert.Equal(("Active", WirelessTint.Green), Wireless.Pill(live: true, configEnabled: true));
        Assert.Equal(("Inactive", WirelessTint.Orange), Wireless.Pill(live: false, configEnabled: true));
        Assert.Equal(("Disabled", WirelessTint.Secondary), Wireless.Pill(live: false, configEnabled: false));
        Assert.Equal("Inactive until the device joins a network.",
            Wireless.ControlWarning(enabled: true, live: false, WifiJoinState.Joining));
        Assert.Null(Wireless.ControlWarning(enabled: true, live: true, WifiJoinState.Joining));
        Assert.Null(Wireless.ControlWarning(enabled: false, live: false, WifiJoinState.Off));
    }

    [Fact]
    public void TokenRow()
    {
        Assert.Equal(("Set on this PC", WirelessTint.Secondary), Wireless.TokenText(WifiTokenState.SetOnThisPc, false));
        Assert.Equal(WirelessTint.Orange, Wireless.TokenText(WifiTokenState.SetByAnotherComputer, false).Tint);
        Assert.StartsWith("Set by another computer.", Wireless.TokenText(WifiTokenState.SetByAnotherComputer, false).Text);
        Assert.Equal("Not set", Wireless.TokenText(WifiTokenState.NotSet, false).Text);
        // Open mode rewords the row.
        Assert.Equal("Set on this PC. Not needed while any Console is allowed.",
            Wireless.TokenText(WifiTokenState.SetOnThisPc, true).Text);
        Assert.Equal("Not needed while any Console is allowed", Wireless.TokenText(WifiTokenState.NotSet, true).Text);
        Assert.Equal("Not needed while any Console is allowed", Wireless.TokenText(WifiTokenState.SetByAnotherComputer, true).Text);
        Assert.Equal("Set Up", Wireless.TokenButton(WifiTokenState.NotSet));
        Assert.Equal("Regenerate", Wireless.TokenButton(WifiTokenState.SetByAnotherComputer));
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
        Assert.Equal("ExampleNet was not found. Check the name and that the network is in range.", text);
        Assert.Equal(WirelessArea.Network, area);

        var join = Wireless.FailureLine(new WirelessFailure(WirelessErrorKind.JoinFailed, WifiJoinReason.Ioctl), WirelessArea.Network, null);
        Assert.Equal(("Could not join The network.", "the radio refused the request", WirelessArea.Network), join);

        Assert.Equal(WirelessArea.Control,
            Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.TokenUnknownHere), WirelessArea.Reset, null).Area);
        // Anything else goes where the action was.
        Assert.Equal(WirelessArea.Reset,
            Wireless.FailureLine(WirelessFailure.Of(WirelessErrorKind.StillSaving), WirelessArea.Reset, null).Area);
        var refused = new WirelessFailure(WirelessErrorKind.DeviceRefused, Status: LinkStatus.VcState, Refusal: "not allowed in the current state");
        Assert.Equal("The device refused the change: not allowed in the current state.", refused.UserMessage);
        Assert.True(refused.IsRefusal);
    }

    [Fact]
    public void CopyIsPlainAndSaysPc()
    {
        var all = Enum.GetValues<WirelessErrorKind>().Select(k => new WirelessFailure(k).UserMessage)
            .Concat(new[]
            {
                Wireless.OverWifiBanner, Wireless.ControlDetail, Wireless.RegenerateMessage, Wireless.OpenModeAlertMessage,
                Wireless.ResetAlertMessage, Wireless.TokenSetElsewhere, Wireless.TokenKeptText, Wireless.ResetDetail,
                Wireless.Footer, Wireless.RadioAbsentText,
            }).ToList();
        foreach (var s in all)
        {
            Assert.False(string.IsNullOrEmpty(s));
            Assert.DoesNotContain("—", s);
            Assert.DoesNotContain("Mac ", s);
            Assert.DoesNotContain("Mac.", s);
        }
        Assert.Contains("This PC can no longer reach this DSPi", Wireless.ResetAlertMessage);
        Assert.Contains("Wi-Fi control", Wireless.ResetAlertMessage);
    }

    // ── Join dialog ──

    [Theory]
    [InlineData("ExampleNet", "", WifiSecurity.Auto, "", null)]                       // open network
    [InlineData("ExampleNet", "anything", WifiSecurity.Open, "", null)]               // None ignores the password
    [InlineData("ExampleNet", "12345678", WifiSecurity.Wpa2, "gb", null)]
    [InlineData("ExampleNet", "short", WifiSecurity.Wpa2, "", WirelessErrorKind.InvalidPassphrase)]
    [InlineData("ExampleNet", "", WifiSecurity.Wpa3, "", WirelessErrorKind.InvalidPassphrase)]
    [InlineData("", "12345678", WifiSecurity.Auto, "", WirelessErrorKind.InvalidSsid)]
    [InlineData("ExampleNet", "12345678", WifiSecurity.Auto, "G1", WirelessErrorKind.InvalidCountry)]
    [InlineData("ExampleNet", "12345678", WifiSecurity.Auto, "GBR", WirelessErrorKind.InvalidCountry)]
    [InlineData("ExampleNet", "pässwörd-1", WifiSecurity.Auto, "", WirelessErrorKind.InvalidPassphrase)]   // printable ASCII only
    public void JoinValidation(string ssid, string password, WifiSecurity security, string country, WirelessErrorKind? expected)
    {
        Assert.Equal(expected, Wireless.ValidateJoin(ssid, password, security, country));
        Assert.Equal(expected == null, Wireless.CanJoin(ssid, password, security, country));
    }

    [Fact]
    public void NameAndPasswordLengths()
    {
        Assert.Null(Wireless.ValidateJoin(new string('a', 32), "12345678", WifiSecurity.Auto, null));
        Assert.Equal(WirelessErrorKind.InvalidSsid, Wireless.ValidateJoin(new string('a', 33), "12345678", WifiSecurity.Auto, null));
        // 32 bytes of UTF-8 is the limit, not 32 characters.
        Assert.Equal(WirelessErrorKind.InvalidSsid, Wireless.ValidateJoin(new string('é', 17), "12345678", WifiSecurity.Auto, null));
        Assert.Null(Wireless.ValidateJoin(new string('é', 16), "12345678", WifiSecurity.Auto, null));

        Assert.Null(Wireless.ValidateJoin("N", new string('x', 63), WifiSecurity.Wpa2, null));
        Assert.NotNull(Wireless.ValidateJoin("N", new string('x', 64), WifiSecurity.Wpa2, null));   // 64 but not hex
        var hex = string.Concat(Enumerable.Repeat("0123456789abcDEF", 4));
        Assert.Null(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa2, null));
        Assert.Null(Wireless.ValidateJoin("N", hex, WifiSecurity.Auto, null));
        // A PMK cannot do WPA3 (the firmware refuses it at commit).
        Assert.NotNull(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa3, null));
        Assert.NotNull(Wireless.ValidateJoin("N", hex, WifiSecurity.Wpa2Wpa3, null));
        Assert.NotNull(Wireless.ValidateJoin("N", new string('x', 65), WifiSecurity.Wpa2, null));
    }

    [Fact]
    public void CommitSecurityAndCountry()
    {
        // The stage starts from the stored record, so Automatic with no password commits as open.
        Assert.Equal(WifiSecurity.Open, Wireless.CommitSecurity(WifiSecurity.Auto, ""));
        Assert.Equal(WifiSecurity.Auto, Wireless.CommitSecurity(WifiSecurity.Auto, "12345678"));
        Assert.Equal(WifiSecurity.Wpa3, Wireless.CommitSecurity(WifiSecurity.Wpa3, "12345678"));
        Assert.Equal("GB", Wireless.CountryCode(" gb "));
        Assert.Null(Wireless.CountryCode(""));
        Assert.Null(Wireless.CountryCode(null));
    }
}
