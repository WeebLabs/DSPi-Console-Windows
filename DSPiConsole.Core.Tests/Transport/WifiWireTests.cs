using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The UDP control framing, the DISCOVER and DNS-SD parsers, the
/// holder fields, and which commands are refused over Wi-Fi. Pure values.
/// Port of the Mac's WiFiWireTests and the pure half of WiFiControlHolderTests.</summary>
public class WifiWireTests
{
    private const string Serial = "0123456789ABCDEF";
    private static readonly byte[] Mac = { 0x02, 0, 0, 0, 0, 0x01 };

    /// <summary>A DISCOVER reply payload of <paramref name="length"/> bytes, 48
    /// at least. Bytes past 48 carry <paramref name="serial"/> first, then 0xEE filler.</summary>
    internal static byte[] DiscoverPayload(int length = 48, byte wire = 1, byte[]? serial = null,
        string name = "DSPi-Test", ushort port = WifiTuning.DefaultPort)
    {
        var p = new byte[length];
        p[0] = wire; p[1] = 1;
        p[2] = 1; p[3] = 1; p[4] = 7; p[5] = 3;
        p[6] = 1; p[7] = 0x03;
        Mac.CopyTo(p, 8);
        p[14] = (byte)port; p[15] = (byte)(port >> 8);
        Encoding.UTF8.GetBytes(name).CopyTo(p, 16);
        for (int i = 48; i < length; i++) p[i] = 0xEE;
        if (serial != null && length > 48) serial.AsSpan(0, Math.Min(serial.Length, length - 48)).CopyTo(p.AsSpan(48));
        return p;
    }

    internal static byte[] DiscoverReply(byte[] payload, byte status = 0) =>
        new WifiReply(WifiPacketType.Discover, 0x5150, status, payload).Encode();

    // ── Requests ──

    [Fact]
    public void DiscoverRequestExactBytes()
    {
        var d = WifiWire.DiscoverRequest(0x5150);
        Assert.Equal(new byte[] { 0xA5, 0x10, 0x50, 0x51 }.Concat(new byte[16]).ToArray(), d);
        Assert.Equal(WifiWire.RequestHeaderSize, d.Length);
    }

    [Fact]
    public void RequestRoundTrip()
    {
        var r = new WifiRequest(WifiPacketType.Set, 0x1234, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 0x50, 3, 0x0500, 2, new byte[] { 0xAA, 0xBB });
        var d = r.Encode();
        Assert.Equal(22, d.Length);
        var back = WifiRequest.TryDecode(d)!;
        Assert.Equal(r.Type, back.Type);
        Assert.Equal(r.Seq, back.Seq);
        Assert.Equal(r.Token, back.Token);
        Assert.Equal((r.BRequest, r.WValue, r.WIndex, r.WLength), (back.BRequest, back.WValue, back.WIndex, back.WLength));
        Assert.Equal(r.Payload, back.Payload);
        Assert.Equal(new VendorCommand(0x0550), back.Command);
    }

    [Fact]
    public void ShortTokenIsZeroPadded()
    {
        var d = new WifiRequest(WifiPacketType.Get, 1, new byte[] { 9, 9 }).Encode();
        Assert.Equal(new byte[] { 9, 9, 0, 0, 0, 0, 0, 0 }, d[4..12]);
    }

    [Fact]
    public void RequestDecodeRejectsGarbage()
    {
        Assert.Null(WifiRequest.TryDecode(new byte[] { 0xA5, 0x10 }));
        Assert.Null(WifiRequest.TryDecode(new byte[] { 0x00, 0x10 }.Concat(new byte[18]).ToArray()));
        Assert.Null(WifiRequest.TryDecode(new byte[] { 0xA5, 0x77 }.Concat(new byte[18]).ToArray()));
    }

    [Fact]
    public void WireIndexDropsTheInterface() => Assert.Equal(0x0700, WifiWire.WireIndex(0x0702));

    // ── Replies, notifications, notices ──

    [Fact]
    public void ReplyRoundTrip()
    {
        var r = new WifiReply(WifiPacketType.Get, 7, 0x16, new byte[] { 1, 2, 3 });
        var back = Assert.IsType<WifiDatagram.Reply>(WifiWire.Decode(r.Encode())).Value;
        Assert.Equal((r.Type, r.Seq, r.Status), (back.Type, back.Seq, back.Status));
        Assert.Equal(r.Payload, back.Payload);
    }

    [Fact]
    public void TruncatedReplyRejected()
    {
        var d = new WifiReply(WifiPacketType.Get, 7, 0, new byte[] { 1, 2, 3 }).Encode();
        Assert.Null(WifiWire.Decode(d[..^1]));
        Assert.Null(WifiWire.Decode(d[..5]));
    }

    [Fact]
    public void GarbageRejected()
    {
        Assert.Null(WifiWire.Decode(Array.Empty<byte>()));
        Assert.Null(WifiWire.Decode(new byte[] { 0x00, 0x82, 0, 0, 0, 0, 0, 0 }));
        // A request type without the reply bit is not a reply.
        Assert.Null(WifiWire.Decode(new byte[] { 0xA5, 0x02, 0, 0, 0, 0, 0, 0 }));
        Assert.Null(WifiWire.Decode(new byte[] { 0xA5, 0xFF, 0, 0, 0, 0, 0, 0 }));
    }

    [Fact]
    public void NotificationDecode()
    {
        var d = new byte[] { 0xA5, 0x40, 0x01, 0x00, 0x03, 0x00, 0xAA, 0xBB, 0xCC };
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, Assert.IsType<WifiDatagram.Notification>(WifiWire.Decode(d)).Packet);
        Assert.Null(WifiWire.Decode(d[..^1]));
        Assert.Null(WifiWire.Decode(new byte[] { 0xA5, 0x40, 0x01 }));
    }

    [Fact]
    public void ControlTakenNoticeDecodes()
    {
        var d = new byte[30];
        d[0] = 0xA5; d[1] = 0x41; d[4] = 24;
        Encoding.UTF8.GetBytes("Studio Mac").CopyTo(d, 6);
        Assert.Equal("Studio Mac", Assert.IsType<WifiDatagram.ControlTaken>(WifiWire.Decode(d)).Holder);
        // Anonymous: an empty name.
        var anon = new byte[30];
        anon[0] = 0xA5; anon[1] = 0x41; anon[4] = 24;
        Assert.Equal("", Assert.IsType<WifiDatagram.ControlTaken>(WifiWire.Decode(anon)).Holder);
    }

    // ── DISCOVER replies ──

    [Fact]
    public void Discover48ByteReplyHasNoSerial()
    {
        var a = WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload()), "192.0.2.10")!;
        Assert.Equal(WifiAdvertSource.Discover, a.Source);
        Assert.Null(a.Serial);
        Assert.Equal("02:00:00:00:00:01", a.Mac);
        Assert.Equal("DSPi-Test", a.Name);
        Assert.Equal(WifiTuning.DefaultPort, a.Port);
        Assert.Equal("192.0.2.10", a.Host);
        Assert.Equal((byte)1, a.Platform);
        Assert.Equal(new FirmwareVersion(1, 1, 7, 3), a.Firmware);
        Assert.Equal((byte)1, a.VendorMajor);
        Assert.Equal((byte)1, a.WireVersion);
        Assert.True(a.TokenProvisioned);
        Assert.Null(a.Control);
    }

    [Fact]
    public void Discover64ByteReplyCarriesSerial()
    {
        var p = DiscoverPayload(64, serial: Encoding.ASCII.GetBytes(Serial), port: 50000);
        var a = WifiWire.ParseDiscoverReply(DiscoverReply(p), "192.0.2.10")!;
        Assert.Equal(Serial, a.Serial);
        Assert.Equal(50000, a.Port);
        Assert.Null(a.Control);
    }

    [Fact]
    public void BadSerialFieldIgnored()
    {
        Assert.Null(WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload(64, serial: Encoding.ASCII.GetBytes("0123456789abcdef"))), "h")!.Serial);
        Assert.Null(WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload(64, serial: Encoding.ASCII.GetBytes("0123456789ABCDEZ"))), "h")!.Serial);
        var a = WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload(58, serial: Encoding.ASCII.GetBytes("0123456789"))), "h")!;
        Assert.Null(a.Serial);
        Assert.Equal("02:00:00:00:00:01", a.Mac);
    }

    [Fact]
    public void DiscoverRejects()
    {
        Assert.Null(WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload(wire: 2)), "h"));
        Assert.Null(WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload(), 0x09), "h"));
        Assert.Null(WifiWire.ParseDiscoverReply(DiscoverReply(DiscoverPayload()[..47]), "h"));
        var notDiscover = new WifiReply(WifiPacketType.Get, 1, 0, DiscoverPayload()).Encode();
        Assert.Null(WifiWire.ParseDiscoverReply(notDiscover, "h"));
    }

    [Fact]
    public void FullDiscoverReplyCarriesTheHolder()
    {
        var p = DiscoverPayload(97, serial: Encoding.ASCII.GetBytes(Serial));
        for (int i = 64; i < 97; i++) p[i] = 0;
        p[64] = 0x02;
        for (int i = 0; i < 8; i++) p[65 + i] = (byte)(i + 1);
        Encoding.UTF8.GetBytes("Studio Mac").CopyTo(p, 73);
        var a = WifiWire.ParseDiscoverReply(DiscoverReply(p), "h")!;
        Assert.Equal(Serial, a.Serial);
        Assert.False(a.Control!.OpenMode);
        Assert.Equal("Studio Mac", a.Control.Holder!.Name);
        Assert.False(a.Control.Holder.IsAnonymous);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, a.Control.Holder.ClientId);

        // Free, open: no holder.
        p[64] = 0x01;
        var free = WifiWire.ParseDiscoverReply(DiscoverReply(p), "h")!;
        Assert.True(free.Control!.OpenMode);
        Assert.Null(free.Control.Holder);

        // Held by an anonymous client.
        p[64] = 0x02;
        p.AsSpan(65, 32).Clear();
        var anon = WifiWire.ParseDiscoverReply(DiscoverReply(p), "h")!;
        Assert.True(anon.Control!.Holder!.IsAnonymous);
        Assert.Equal("", anon.Control.Holder.Name);
    }

    [Fact]
    public void OpenModeReadFromOffset64WhateverByte7Says()
    {
        var p = DiscoverPayload(97);
        for (int i = 64; i < 97; i++) p[i] = 0;
        p[7] = 0x03;   // "token required" left set
        p[64] = 0x01;
        Assert.True(WifiWire.ParseDiscoverReply(DiscoverReply(p), "h")!.Control!.OpenMode);
        // A reply that stops inside the holder tail still says open mode, but no holder.
        var shortTail = DiscoverPayload(70);
        shortTail[64] = 0x03;
        var a = WifiWire.ParseDiscoverReply(DiscoverReply(shortTail), "h")!;
        Assert.True(a.Control!.OpenMode);
        Assert.Null(a.Control.Holder);
    }

    // ── DNS-SD ──

    [Fact]
    public void DnsSdWithSerial()
    {
        var a = WifiWire.ParseDnsSd("DSPi-0001", "192.0.2.10", WifiTuning.DefaultPort, new Dictionary<string, string>
        {
            ["txtvers"] = "1", ["wire"] = "1", ["vc"] = "1", ["plat"] = "rp2350", ["fw"] = "1.1.7-beta3", ["sn"] = Serial,
        })!;
        Assert.Equal(WifiAdvertSource.DnsSd, a.Source);
        Assert.Equal(Serial, a.Serial);
        Assert.Equal((byte)1, a.Platform);
        Assert.Equal(new FirmwareVersion(1, 1, 7, 3), a.Firmware);
        Assert.Equal((byte)1, a.VendorMajor);
        Assert.Equal("DSPi-0001", a.Instance);
        Assert.Null(a.Mac);
    }

    [Fact]
    public void DnsSdWithoutSerial()
    {
        var a = WifiWire.ParseDnsSd("DSPi-0001", "192.0.2.10", WifiTuning.DefaultPort, new Dictionary<string, string>
        {
            ["wire"] = "1", ["vc"] = "1", ["plat"] = "rp2040", ["fw"] = "1.1.7",
        })!;
        Assert.Null(a.Serial);
        Assert.Equal((byte)0, a.Platform);
        Assert.Equal(new FirmwareVersion(1, 1, 7), a.Firmware);
    }

    [Fact]
    public void DnsSdOtherWireVersionRejected() =>
        Assert.Null(WifiWire.ParseDnsSd("x", "h", 1, new Dictionary<string, string> { ["wire"] = "2" }));

    // ── HELLO and names ──

    [Fact]
    public void HelloPayloadLayout()
    {
        var id = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var p = WifiWire.HelloPayload(id, "Studio PC", take: true);
        Assert.Equal(33, p.Length);
        Assert.Equal(id, p[..8]);
        Assert.Equal("Studio PC", Encoding.UTF8.GetString(p, 8, 9));
        Assert.All(p[17..32], b => Assert.Equal(0, b));
        Assert.Equal(1, p[32]);
        Assert.Equal(0, WifiWire.HelloPayload(id, "x", take: false)[32]);
        Assert.Equal(p, new WifiClientIdentity(id, "Studio PC").HelloPayload(take: true));
    }

    [Fact]
    public void NameTruncatesOnACharacterBoundary()
    {
        // 23 ASCII bytes then a 2-byte character: the character does not fit.
        var name = new string('a', 23) + "é";
        Assert.Equal(new string('a', 23), WifiWire.TruncatedName(name, 24));
        // Emoji (4 bytes, a surrogate pair) is never split.
        var emoji = new string('b', 21) + "\U0001F3B5";
        Assert.Equal(new string('b', 21), WifiWire.TruncatedName(emoji, 24));
        Assert.Equal("short", WifiWire.TruncatedName("short", 24));
        Assert.True(Encoding.UTF8.GetByteCount(WifiClientIdentity.PcName(new string('ü', 40))) <= 24);
    }

    [Fact]
    public void HolderNameDropsControlCharacters()
    {
        var b = Encoding.UTF8.GetBytes("Stu\u0001dio\n PC").Concat(new byte[] { 0, 0x41 }).ToArray();
        Assert.Equal("Studio PC", WifiWire.HolderName(b));
        Assert.Equal("", WifiWire.HolderName(new byte[24]));
        // Bad UTF-8 is replaced, never fatal.
        Assert.NotNull(WifiWire.HolderName(new byte[] { 0xFF, 0xFE, 0x41 }));
    }

    // ── Status and access ──

    [Fact]
    public void LinkStatusOf()
    {
        Assert.Equal(LinkStatus.NoDevice, WifiWire.LinkStatusOf(0x08));
        Assert.Equal(LinkStatus.NoDevice, WifiWire.LinkStatusOf(0x09));
        Assert.Equal(LinkStatus.NoDevice, WifiWire.LinkStatusOf(0x0A));
        Assert.Equal(LinkStatus.VcBlocked, WifiWire.LinkStatusOf(0x16));
        Assert.Equal(LinkStatus.Ok, WifiWire.LinkStatusOf(0x00));
        Assert.Equal(LinkStatus.Error, WifiWire.LinkStatusOf(0x3F));
    }

    [Fact]
    public void AccessMessages()
    {
        Assert.Equal("This DSPi is in use by Studio Mac.", WifiAccessProblem.InUse("Studio Mac").UserMessage);
        Assert.Equal("This DSPi is in use by another computer or app.", WifiAccessProblem.InUse("").UserMessage);
        Assert.Equal("Disconnected because Studio Mac took control of this DSPi.", WifiAccessProblem.ControlTaken("Studio Mac").UserMessage);
        Assert.Equal("Disconnected because another computer or app took control of this DSPi.", WifiAccessProblem.ControlTaken(null).UserMessage);
        Assert.Contains("this PC's access key", WifiAccessProblem.TokenRejected.UserMessage);
        Assert.Contains("from this PC", WifiAccessProblem.OpenModeOff.UserMessage);
        Assert.DoesNotContain("Mac", WifiAccessProblem.TokenRejected.UserMessage + WifiAccessProblem.OpenModeOff.UserMessage + WifiAccessProblem.ControlDisabled.UserMessage);
        Assert.Equal("In use by Studio Mac", WifiAccessProblem.InUseText("Studio Mac"));
        Assert.Equal("In use by another computer or app", WifiAccessProblem.InUseText(null));
        Assert.True(WifiAccessProblem.ControlTaken("x").IsTerminal);
        Assert.False(WifiAccessProblem.ControlDisabled.IsTerminal);
        Assert.True(WifiAccessProblem.InUse(null).IsHeldElsewhere);
        Assert.False(WifiAccessProblem.TokenRejected.IsHeldElsewhere);
        Assert.Equal("Bench", WifiAccessProblem.InUse(null).Naming("Bench").HolderName);
        Assert.Equal("A", WifiAccessProblem.InUse("A").Naming("B").HolderName);
    }

    // ── Wired-only ──

    [Fact]
    public void RefusedOverWifi()
    {
        Assert.True(WifiWire.IsRefusedOverWifi(VC.XPORT.UART_CONFIG, isSet: true));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.XPORT.UART_CONFIG, isSet: false));
        // Allowed over Wi-Fi since firmware 0ae2558 (outputs) and 908d029 (the
        // rest): the registry no longer flags them.
        foreach (var pin in new[] { VC.OUTPUT.PIN, VC.OUTPUT.PIN_R, VC.OUTPUT.ADAT_TX_PIN, VC.OUTPUT.DAC_MUTE_CONFIG,
                     VC.INPUT.SPDIF_RX_PIN, VC.CLOCK.MCK_PIN, VC.CS.BINDING, VC.STORE.RESET_SOUND })
            Assert.False(WifiWire.IsRefusedOverWifi(pin, isSet: true), pin.ToString());
        // USB only and bulk: refused both ways (vc_bulk_ext_check admits only ALL_PARAMS_CHUNK).
        Assert.True(WifiWire.IsRefusedOverWifi(VC.MEAS.RTA_BANDS_ALL, isSet: false));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.STORE.ALL_PARAMS, isSet: true));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.STORE.ALL_PARAMS, isSet: false));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.STORE.ALL_PARAMS_CHUNK, isSet: false));
        Assert.True(WifiWire.IsRefusedOverWifi(VC.RADIO.CTRL_TOKEN, isSet: true));
        Assert.True(WifiWire.IsRefusedOverWifi(VC.RADIO.CTRL_CONFIG, isSet: true));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.RADIO.CTRL_CONFIG, isSet: false));
        Assert.True(WifiWire.IsRefusedOverWifi(VC.SYS.ENTER_BOOTLOADER, isSet: true));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.ROUTE.MASTER_VOLUME, isSet: true));
        Assert.False(WifiWire.IsRefusedOverWifi(VC.STORE.PRESET_SAVE, isSet: true));
    }

    [Fact]
    public void EveryWiredOnlySetIsRefusedAndItsGetIsNot()
    {
        var wired = VendorCommandRegistry.All.Where(i => (i.Flags & VendorCommandFlags.WiredOnly) != 0).ToList();
        Assert.NotEmpty(wired);   // the bootloader entry, since firmware 908d029
        foreach (var info in wired)
        {
            Assert.True(WifiWire.IsRefusedOverWifi(info.Command, isSet: true), info.QualifiedName);
            bool usbOnly = (info.Flags & (VendorCommandFlags.UsbOnly | VendorCommandFlags.Bulk)) != 0;
            if (info.HasGet && !usbOnly) Assert.False(WifiWire.IsRefusedOverWifi(info.Command, isSet: false), info.QualifiedName);
        }
    }

    // ── Telemetry framing ──

    [Fact]
    public void TelemetryHeaderLayoutAndRoundTrip()
    {
        var t = new WifiTelemetryPacket(0x1234, 0xAABBCCDD, 0, 2, 7, new[]
        {
            new WifiTelemetrySection(1, new byte[] { 1, 2, 3 }),
            new WifiTelemetrySection(3, new byte[24]),
        });
        var d = t.Encode();
        Assert.Equal(new byte[] { 0xA5, 0x42, 0x34, 0x12 }, d[..4]);
        Assert.Equal(d.Length - 13, d[4] | d[5] << 8);
        Assert.Equal(new byte[] { 0xDD, 0xCC, 0xBB, 0xAA, 0, 2, 7 }, d[6..13]);
        var back = Assert.IsType<WifiDatagram.Telemetry>(WifiWire.Decode(d)).Packet;
        Assert.Equal((t.Seq, t.DeviceTimeUs, t.Part, t.PartCount, t.Epoch), (back.Seq, back.DeviceTimeUs, back.Part, back.PartCount, back.Epoch));
        Assert.Equal(2, back.Sections.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, back.Sections[0].Payload);
    }

    [Fact]
    public void MalformedTelemetryRejectedWhole()
    {
        var good = new WifiTelemetryPacket(1, 0, 0, 1, 1, new[] { new WifiTelemetrySection(1, new byte[] { 9, 9 }) }).Encode();
        Assert.Null(WifiWire.Decode(good[..^1]));                          // body length mismatch
        var badCount = good.ToArray(); badCount[11] = 3;
        Assert.Null(WifiWire.Decode(badCount));
        var badPart = good.ToArray(); badPart[10] = 1;                      // part 1 of 1
        Assert.Null(WifiWire.Decode(badPart));
        var overrun = good.ToArray(); overrun[14] = 5;                      // section longer than the body
        Assert.Null(WifiWire.Decode(overrun));
    }

    [Fact]
    public void APushIsNeverAReply() => Assert.Equal(0, WifiWire.TelemetryType & WifiWire.ReplyBit);
}
