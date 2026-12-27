using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class InputSourceMasksTests
{
    [Fact]
    public void ReplyIsTwoLittleEndianMasks()
    {
        // USB, S/PDIF, I2S, Bluetooth, AirPlay and VBAN exist; USB, S/PDIF and VBAN are on.
        var m = InputSourceMasks.FromReply(new byte[] { 0x87, 0x03, 0x03, 0x02 })!.Value;
        Assert.Equal((0x0387, 0x0203), (m.Valid, m.Selectable));
        Assert.True(m.Exists(8));
        Assert.False(m.IsSelectable(8));
        Assert.True(m.IsSelectable(9));
        Assert.False(m.Exists(3));
        Assert.False(m.Exists(-1));
        Assert.False(m.Exists(16));
    }

    [Fact]
    public void SelectableStaysWithinValid() =>
        Assert.Equal(0x0001, InputSourceMasks.FromReply(new byte[] { 0x01, 0x00, 0xFF, 0xFF })!.Value.Selectable);

    [Fact]
    public void ShortReplyIsNoMasks() => Assert.Null(InputSourceMasks.FromReply(new byte[3]));

    [Fact]
    public void NotificationCarriesTheReplyAfterItsHeader()
    {
        byte[] packet = { 0x02, 0x16, 0, 9, 0x87, 0x03, 0x03, 0x02 };
        Assert.Equal(new InputSourceMasks(0x0387, 0x0203), InputSourceMasks.FromNotification(packet));
        Assert.Null(InputSourceMasks.FromNotification(packet.AsSpan(0, 7)));
        packet[1] = 0x15;
        Assert.Null(InputSourceMasks.FromNotification(packet));
    }

    [Fact]
    public void WithNoReplyTheInputSettingsSayWhichSourcesThereAre()
    {
        const WirelessSourceCaps input = WirelessSourceCaps.Built | WirelessSourceCaps.Input;
        WirelessSourceRow Row(int i, byte settings, WirelessSourceCaps caps) => new(i, settings, settings, caps, 0);
        var wireless = new WirelessSources { Rows = new[] { Row(0, 1, input), Row(1, 0, input), Row(2, 1, WirelessSourceCaps.Built) } };

        // Four S/PDIF inputs, two on; I2S off, ADAT on; Bluetooth on, AirPlay off, no VBAN input.
        var m = InputSourceMasks.FromSettings(4, 2, i2sOn: false, adatOn: true, wireless);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 }, Enumerable.Range(0, 16).Where(m.Exists));
        Assert.Equal(new[] { 0, 1, 3, 4, 7 }, Enumerable.Range(0, 16).Where(m.IsSelectable));

        // A board with USB and one S/PDIF input, switched off.
        Assert.Equal(new InputSourceMasks(0x0003, 0x0001), InputSourceMasks.FromSettings(1, 0, null, null, null));
    }

    [Theory]
    [InlineData(7, WirelessSources.Bluetooth)]
    [InlineData(8, WirelessSources.AirPlay)]
    [InlineData(9, WirelessSources.Vban)]
    public void WirelessInputsMapToTheirRow(int source, int row)
    {
        Assert.Equal(row, WirelessSources.RowOf(source));
        Assert.Equal(source, WirelessSources.InputSourceOf(row));
    }

    [Fact]
    public void WiredInputsHaveNoRow()
    {
        Assert.Null(WirelessSources.RowOf(6));
        Assert.Null(WirelessSources.RowOf(10));
        Assert.Null(WirelessSources.SourceSkip(3, exists: true));
    }

    [Fact]
    public void SwitchedOffSourcesSayWhere()
    {
        Assert.Equal("The AirPlay input is turned off. Turn it on in Settings > Connectivity > Wi-Fi Inputs.",
            WirelessSources.SourceOffMessage(WirelessSources.AirPlay));
        Assert.Equal("The Bluetooth input is turned off. Turn it on in Settings > Connectivity > Bluetooth.",
            WirelessSources.SourceOffMessage(WirelessSources.Bluetooth));
        Assert.Contains("is turned off", WirelessSources.SourceSkip(9, exists: true));
        Assert.Contains("no VBAN input", WirelessSources.SourceSkip(9, exists: false));
    }
}
