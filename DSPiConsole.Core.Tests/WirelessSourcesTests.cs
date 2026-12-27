using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>RADIO.WL_SOURCES and RADIO.VBAN_NAME (firmware
/// wireless_sources_spec.md).</summary>
public class WirelessSourcesTests
{
    private static readonly byte[] Reply =
    {
        3, 4, 0x01, 0x02,
        0x0D, 0x0D, 0x0F, 0x03,   // Bluetooth: on, connectable, auto switch; the input
        0x01, 0x00, 0x0B, 0x00,   // AirPlay: being turned on
        0x00, 0x00, 0x00, 0x00,   // VBAN: not built
    };

    [Fact]
    public void TheReplyReadsRowByRow()
    {
        var s = WirelessSources.FromReply(Reply)!;
        Assert.True(s.RadioWriteQueued);
        Assert.Equal(3, s.Rows.Count);

        var bt = s.Built(WirelessSources.Bluetooth)!.Value;
        Assert.True(bt is { Enabled: true, AutoSwitch: true, WriteQueued: false });
        Assert.Equal(WirelessSourceLive.IsInput | WirelessSourceLive.Reachable, bt.Live);
        Assert.Equal(0x0F, bt.WritableBits);

        var airPlay = s.Built(WirelessSources.AirPlay)!.Value;
        Assert.True(airPlay is { Enabled: true, Stored: 0, WriteQueued: true });
        Assert.Equal(0x09, airPlay.WritableBits);

        Assert.Null(s.Built(WirelessSources.Vban));
        Assert.Null(s.Built(3));
    }

    [Fact]
    public void ALaterFirmwaresLongerAndExtraRowsStillRead()
    {
        // Four rows of six bytes, the last one cut off by the reply's length.
        var d = new byte[4 + 3 * 6 + 2];
        d[0] = 4; d[1] = 6; d[3] = 0x04;
        for (int i = 0; i < 3; i++) { d[4 + i * 6] = (byte)(i + 1); d[4 + i * 6 + 2] = 0x01; }
        var s = WirelessSources.FromReply(d)!;
        Assert.Equal(new byte[] { 1, 2, 3 }, s.Rows.Select(r => r.InEffect));
        Assert.Equal(new[] { false, false, true }, s.Rows.Select(r => r.WriteQueued));
        Assert.Equal("Wireless source 3", WirelessSources.Name(3));

        Assert.Null(WirelessSources.FromReply(new byte[] { 3, 4, 0 }));
        Assert.Null(WirelessSources.FromReply(new byte[] { 3, 3, 0, 0, 1, 1, 1 }));
        Assert.Empty(WirelessSources.FromReply(new byte[] { 0, 4, 0, 0 })!.Rows);
    }

    [Fact]
    public void RefusalsAreWorded()
    {
        Assert.Equal(new byte[] { 2, 0x09 }, WirelessSources.SetPayload(WirelessSources.Vban, 0x09));
        Assert.Equal(Bluetooth.InputSourceHoldsMessage, WirelessSources.RefusalText(LinkStatus.VcState, 0, turningOff: true));
        Assert.StartsWith("AirPlay is the selected input.", WirelessSources.RefusalText(LinkStatus.VcState, 1, turningOff: true));
        Assert.Null(WirelessSources.RefusalText(LinkStatus.VcState, 0, turningOff: false));
        Assert.Equal("This device's firmware does not include the VBAN input.", WirelessSources.RefusalText(LinkStatus.VcUnsupported, 2, false));
        Assert.Equal("This device's firmware does not accept that setting for the AirPlay input.", WirelessSources.RefusalText(LinkStatus.VcValue, 1, false));
        Assert.Null(WirelessSources.RefusalText(LinkStatus.Timeout, 0, true));
    }

    [Fact]
    public void ATypedVbanNameLosesTheSpacesAroundIt()
    {
        Assert.Equal("Stage left", VbanStreamName.Typed("  Stage left "));
        Assert.Equal("", VbanStreamName.Typed("   "));
        // A backup keeps the name as the device had it.
        Assert.Equal(" Stage ", VbanStreamName.Sanitize(" Stage "));
    }

    [Fact]
    public void TheVbanNameReadsUpToItsFirstNul()
    {
        var d = new byte[VbanStreamName.ReplyLength];
        d[0] = 1;
        "Sixteen letters!"u8.CopyTo(d.AsSpan(2));
        "Old"u8.CopyTo(d.AsSpan(18));
        d[21] = 0;
        d[22] = (byte)'x';
        Assert.Equal(new VbanStreamName("Sixteen letters!", "Old", true), VbanStreamName.FromReply(d));
        d[3] = 0xE9;
        Assert.StartsWith("S?xteen", VbanStreamName.FromReply(d)!.InEffect);
        Assert.Null(VbanStreamName.FromReply(d.AsSpan(1)));
    }

    [Fact]
    public void TheVbanNameIsSentAsSixteenPlainCharactersOrOneNul()
    {
        Assert.Equal(new byte[] { 0 }, VbanStreamName.SetPayload(""));
        Assert.Equal(new byte[] { 0 }, VbanStreamName.SetPayload("\u00e9\n"));
        Assert.Equal("Caf 1"u8.ToArray(), VbanStreamName.SetPayload("Caf\u00e9 1"));
        Assert.Equal(16, VbanStreamName.SetPayload(new string('a', 40)).Length);
    }
}
