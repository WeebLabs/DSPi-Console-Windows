using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using Xunit;

namespace DSPiConsole.Core.Tests.Protocol;

public class DeviceProtocolTests
{
    private static byte[] MakeLastResult(ushort id, bool isGet, byte status, ushort value) =>
    [
        (byte)(id & 0xFF),
        (byte)(id >> 8),
        (byte)(isGet ? 1 : 0),
        status,
        (byte)(value & 0xFF),
        (byte)(value >> 8),
        0,
        0,
    ];

    [Fact]
    public void VendorLastResult_MatchingRecord_ReturnsVendorStatus()
    {
        var cmd = VC.INPUT.SPDIF_RX_PIN; // 0x0322
        var reply = MakeLastResult(cmd.Id, isGet: false, status: (byte)LinkStatus.VcPinInUse, value: 0x0002);

        var decoded = VendorLastResult.Decode(reply, cmd.Number, cmd.UsbIndex, value: 0x0002, isGet: false);

        Assert.Equal(LinkStatus.VcPinInUse, decoded);
    }

    [Fact]
    public void VendorLastResult_ShortOrMismatchedOrNonVendorStatus_ReturnsError()
    {
        var cmd = VC.INPUT.SPDIF_RX_PIN;
        Assert.Equal(LinkStatus.Error, VendorLastResult.Decode(new byte[5], cmd.Number, cmd.UsbIndex, 2, false));

        var wrongId = MakeLastResult(0x0399, false, (byte)LinkStatus.VcAddress, 2);
        Assert.Equal(LinkStatus.Error, VendorLastResult.Decode(wrongId, cmd.Number, cmd.UsbIndex, 2, false));

        var wrongDir = MakeLastResult(cmd.Id, true, (byte)LinkStatus.VcAddress, 2);
        Assert.Equal(LinkStatus.Error, VendorLastResult.Decode(wrongDir, cmd.Number, cmd.UsbIndex, 2, false));

        var wrongVal = MakeLastResult(cmd.Id, false, (byte)LinkStatus.VcAddress, 3);
        Assert.Equal(LinkStatus.Error, VendorLastResult.Decode(wrongVal, cmd.Number, cmd.UsbIndex, 2, false));

        var nonVendor = MakeLastResult(cmd.Id, false, (byte)LinkStatus.Ok, 2);
        Assert.Equal(LinkStatus.Error, VendorLastResult.Decode(nonVendor, cmd.Number, cmd.UsbIndex, 2, false));
    }

    [Fact]
    public void ProtocolProbe_ValidMagicAndMatchingMajor_ReturnsPaged()
    {
        var calls = new List<(byte Req, ushort Index, ushort Len)>();
        byte[] reply = [0x44, 0x53, 0x50, 0x69, 1, 2, 0, 0];
        var outcome = ProtocolProbe.Run((req, idx, len) =>
        {
            calls.Add((req, idx, len));
            return (LinkStatus.Ok, reply);
        });

        Assert.Equal(ProtocolProbeOutcomeKind.Paged, outcome.Kind);
        Assert.Equal(new ProtocolVersion(1, 2), outcome.Version);
        Assert.Single(calls);
        Assert.Equal((VC.SYS.PROTOCOL_INFO.Number, VC.SYS.PROTOCOL_INFO.UsbIndex, ProtocolProbe.ReplyLength), calls[0]);
    }

    [Fact]
    public void ProtocolProbe_NewerMajor_ReturnsUnsupported()
    {
        byte[] reply = [0x44, 0x53, 0x50, 0x69, 2, 0];
        var outcome = ProtocolProbe.Run((_, _, _) => (LinkStatus.Ok, reply));

        Assert.Equal(ProtocolProbeOutcomeKind.Unsupported, outcome.Kind);
        Assert.Equal((byte)2, outcome.UnsupportedMajor);
    }

    [Fact]
    public void ProtocolProbe_BadMagicOrShortReply_ReturnsNotReady()
    {
        Assert.Equal(ProtocolProbeOutcomeKind.NotReady,
            ProtocolProbe.Run((_, _, _) => (LinkStatus.Ok, new byte[] { 0x44, 0x53, 0x50, 0x69, 1 })).Kind);
        Assert.Equal(ProtocolProbeOutcomeKind.NotReady,
            ProtocolProbe.Run((_, _, _) => (LinkStatus.Ok, new byte[] { 0, 0, 0, 0, 1, 0 })).Kind);
    }

    [Fact]
    public void ProtocolProbe_StallFollowedByValidPlatformReply_ReturnsLegacy()
    {
        var calls = new List<(byte Req, ushort Index, ushort Len)>();
        byte[] platformReply = [0x01, 1, 0x16, 4, 1, 6, 0]; // 1.1.6
        var outcome = ProtocolProbe.Run((req, idx, len) =>
        {
            calls.Add((req, idx, len));
            if (req == VC.SYS.PROTOCOL_INFO.Number && idx == VC.SYS.PROTOCOL_INFO.UsbIndex)
                return (LinkStatus.Error, Array.Empty<byte>());
            if (req == LegacyOpcode.GetPlatform && idx == 2)
                return (LinkStatus.Ok, platformReply);
            return (LinkStatus.Error, Array.Empty<byte>());
        });

        Assert.Equal(ProtocolProbeOutcomeKind.Legacy, outcome.Kind);
        Assert.Equal(platformReply, outcome.LegacyPlatformReply);
        Assert.Equal(2, calls.Count);
        Assert.Equal((LegacyOpcode.GetPlatform, (ushort)2, (ushort)7), calls[1]);
    }

    [Fact]
    public void ProtocolProbe_TimeoutOrNoDevice_ReturnsNotReadyWithoutFallback()
    {
        foreach (var status in new[] { LinkStatus.Timeout, LinkStatus.NoDevice, LinkStatus.Locked })
        {
            var calls = new List<byte>();
            var outcome = ProtocolProbe.Run((req, _, _) =>
            {
                calls.Add(req);
                return (status, Array.Empty<byte>());
            });

            Assert.Equal(ProtocolProbeOutcomeKind.NotReady, outcome.Kind);
            Assert.Single(calls);
        }
    }

    [Fact]
    public void ProtocolGate_Unprobed_AdmitsOnlyProtocolInfoAndGetPlatform()
    {
        var state = ProtocolState.Unprobed;
        Assert.True(ProtocolGate.Admits(VC.SYS.PROTOCOL_INFO.Number, VC.SYS.PROTOCOL_INFO.UsbIndex, isGet: true, state));
        Assert.True(ProtocolGate.Admits(LegacyOpcode.GetPlatform, 2, isGet: true, state));

        Assert.False(ProtocolGate.Admits(LegacyOpcode.GetPlatform, 2, isGet: false, state));
        Assert.False(ProtocolGate.Admits(LegacyOpcode.EnterBootloader, 2, isGet: true, state));
        Assert.False(ProtocolGate.Admits(VC.SYS.PLATFORM.Number, VC.SYS.PLATFORM.UsbIndex, isGet: true, state));
        Assert.False(ProtocolGate.Admits(VC.STORE.FACTORY_RESET.Number, VC.STORE.FACTORY_RESET.UsbIndex, isGet: false, state));
    }

    [Fact]
    public void ProtocolGate_Legacy_AdmitsOnly0x7FAnd0xF0AndProbe()
    {
        var state = ProtocolState.Legacy(new FirmwareVersion(1, 1, 6));
        Assert.True(ProtocolGate.Admits(VC.SYS.PROTOCOL_INFO.Number, VC.SYS.PROTOCOL_INFO.UsbIndex, isGet: true, state));
        Assert.True(ProtocolGate.Admits(LegacyOpcode.GetPlatform, 2, isGet: true, state));
        Assert.True(ProtocolGate.Admits(LegacyOpcode.EnterBootloader, 2, isGet: true, state));

        Assert.False(ProtocolGate.Admits(LegacyOpcode.EnterBootloader, 2, isGet: false, state));
        Assert.False(ProtocolGate.Admits(0xA0, 2, isGet: true, state));
        Assert.False(ProtocolGate.Admits(VC.STORE.FACTORY_RESET.Number, VC.STORE.FACTORY_RESET.UsbIndex, isGet: false, state));
    }

    [Fact]
    public void ProtocolGate_Paged_AdmitsPagedCommandsAndBlocksPage0()
    {
        var state = ProtocolState.Paged(1, 0);
        Assert.True(ProtocolGate.Admits(VC.SYS.PROTOCOL_INFO.Number, VC.SYS.PROTOCOL_INFO.UsbIndex, isGet: true, state));
        Assert.True(ProtocolGate.Admits(VC.STORE.PRESET_LOAD.Number, VC.STORE.PRESET_LOAD.UsbIndex, isGet: false, state));

        Assert.False(ProtocolGate.Admits(LegacyOpcode.GetPlatform, 2, isGet: true, state));
        Assert.False(ProtocolGate.Admits(LegacyOpcode.EnterBootloader, 2, isGet: true, state));
    }

    [Fact]
    public void ProtocolGate_Unsupported_BlocksEverythingExceptProbe()
    {
        var state = ProtocolState.Unsupported(2);
        Assert.True(ProtocolGate.Admits(VC.SYS.PROTOCOL_INFO.Number, VC.SYS.PROTOCOL_INFO.UsbIndex, isGet: true, state));
        Assert.False(ProtocolGate.Admits(LegacyOpcode.GetPlatform, 2, isGet: true, state));
        Assert.False(ProtocolGate.Admits(VC.SYS.PLATFORM.Number, VC.SYS.PLATFORM.UsbIndex, isGet: true, state));
    }

    [Fact]
    public void ProtocolGate_Refusal_MapsStateToExpectedLinkStatus()
    {
        Assert.Equal(LinkStatus.NoDevice, ProtocolGate.Refusal(ProtocolState.Unprobed));
        Assert.Equal(LinkStatus.Unsupported, ProtocolGate.Refusal(ProtocolState.Legacy(new FirmwareVersion(1, 1, 6))));
        Assert.Equal(LinkStatus.Unsupported, ProtocolGate.Refusal(ProtocolState.Unsupported(2)));
        Assert.Equal(LinkStatus.VcUnknown, ProtocolGate.Refusal(ProtocolState.Paged(1, 0)));
    }

    [Fact]
    public void DeviceCommandSet_ReadsBitmapsAndAbsentPages()
    {
        var sysMap = new byte[64];
        // SYS.DEVICE_NAME = 0x0124 -> number 0x24 = 36 (byte 4, bit 4)
        sysMap[36 >> 3] |= 1 << (36 & 7);        // GET
        sysMap[32 + (36 >> 3)] |= 1 << (36 & 7); // SET

        var set = DeviceCommandSet.Read(page =>
        {
            if (page == VC.SYS.Page) return (LinkStatus.Ok, sysMap);
            if (page == VC.STORE.Page) return (LinkStatus.VcAddress, Array.Empty<byte>());
            return (LinkStatus.Timeout, Array.Empty<byte>());
        });

        Assert.True(set.Implements(VC.SYS.DEVICE_NAME, set: false));
        Assert.True(set.Implements(VC.SYS.DEVICE_NAME, set: true));
        Assert.False(set.Implements(VC.SYS.PLATFORM, set: false));
        Assert.False(set.Implements(VC.STORE.PRESET_LOAD, set: true));
        Assert.Null(set.Implements(VC.INPUT.SOURCE, set: false));
    }
}
