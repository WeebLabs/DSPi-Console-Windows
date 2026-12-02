using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb.Transport;
using LibUsbDotNet;
using Xunit;

namespace DSPiConsole.Core.Tests.Transport;

public class UsbTransportProtocolTests
{
    private sealed class ScriptedUsbChannel : IUsbControlChannel
    {
        public readonly List<(byte RequestType, byte Request, ushort Value, ushort Index, int Length, uint TimeoutMs, byte[] Data)> Calls = new();
        public Func<byte, byte, ushort, ushort, byte[], uint, (int Transferred, Error? Error)> Handler =
            (_, _, _, _, _, _) => (0, Error.Pipe);

        public (int Transferred, Error? Error) ControlTransfer(
            byte requestType,
            byte request,
            ushort value,
            ushort index,
            byte[] buffer,
            int length,
            uint timeoutMs)
        {
            var copy = length > 0 && (requestType & 0x80) == 0 ? buffer[..length] : Array.Empty<byte>();
            Calls.Add((requestType, request, value, index, length, timeoutMs, copy));
            return Handler(requestType, request, value, index, buffer, timeoutMs);
        }
    }

    private static byte[] MakeLastResult(VendorCommand cmd, bool isGet, LinkStatus status, ushort value) =>
    [
        (byte)(cmd.Id & 0xFF),
        (byte)(cmd.Id >> 8),
        (byte)(isGet ? 1 : 0),
        (byte)status,
        (byte)(value & 0xFF),
        (byte)(value >> 8),
        0,
        0,
    ];

    [Fact]
    public void UnprobedConnection_BlocksPagedAndBootloader_Passes1500MsTimeout()
    {
        var channel = new ScriptedUsbChannel
        {
            Handler = (_, req, _, _, buf, _) =>
            {
                if (req == LegacyOpcode.GetPlatform)
                {
                    byte[] reply = [0x01, 1, 0x16, 4, 1, 6, 0];
                    reply.CopyTo(buf, 0);
                    return (reply.Length, null);
                }
                return (0, Error.Pipe);
            }
        };
        using var transport = new UsbTransport(channel);

        Assert.Equal(ProtocolState.Unprobed, transport.ProtocolState);
        Assert.Equal(LinkStatus.NoDevice, transport.ControlOut(VC.STORE.FACTORY_RESET, 0, ReadOnlySpan<byte>.Empty));
        Assert.Equal(LinkStatus.NoDevice, transport.ControlIn(LegacyOpcode.EnterBootloader, 0, 2, 1, out _, expectedGeneration: null));
        Assert.Empty(channel.Calls);

        // 0x7F is admitted in Unprobed and uses 1500 ms timeout.
        Assert.Equal(LinkStatus.Ok, transport.ControlIn(LegacyOpcode.GetPlatform, 0, 2, 7, out var platform, expectedGeneration: null));
        Assert.Equal(7, platform.Length);
        Assert.Single(channel.Calls);
        Assert.Equal(1500u, channel.Calls[0].TimeoutMs);
    }

    [Fact]
    public void Probe_LegacyBoard_Admits0x7FAnd0xF0_BlocksPaged()
    {
        var channel = new ScriptedUsbChannel
        {
            Handler = (_, req, _, idx, buf, _) =>
            {
                if (req == VC.SYS.PROTOCOL_INFO.Number && idx == VC.SYS.PROTOCOL_INFO.UsbIndex)
                    return (0, Error.Pipe); // STALL
                if (req == LegacyOpcode.GetPlatform && idx == 2)
                {
                    byte[] reply = [0x01, 1, 0x16, 4, 1, 6, 0];
                    reply.CopyTo(buf, 0);
                    return (reply.Length, null);
                }
                if (req == LegacyOpcode.EnterBootloader && idx == 2)
                    return (0, null);
                return (0, Error.Pipe);
            }
        };
        using var transport = new UsbTransport(channel);

        var outcome = transport.ProbeProtocol();
        Assert.Equal(ProtocolProbeOutcomeKind.Legacy, outcome.Kind);
        Assert.True(transport.ProtocolState.IsLegacy);
        Assert.Equal(new FirmwareVersion(1, 1, 6), transport.ProtocolState.LegacyFirmware);

        channel.Calls.Clear();
        Assert.Equal(LinkStatus.Unsupported, transport.ControlOut(VC.STORE.FACTORY_RESET, 0, ReadOnlySpan<byte>.Empty));
        Assert.Equal(LinkStatus.Unsupported, transport.ControlIn(0xA0, 0, 2, 16, out _, expectedGeneration: null));
        Assert.Empty(channel.Calls);

        Assert.Equal(LinkStatus.Ok, transport.EnterLegacyBootloader());
        Assert.Single(channel.Calls);
        Assert.Equal(LegacyOpcode.EnterBootloader, channel.Calls[0].Request);
    }

    [Fact]
    public void Probe_PagedBoard_PopulatesCommandSet_BlocksPage0_AdmitsPaged()
    {
        var sysMap = new byte[64];
        sysMap[VC.SYS.DEVICE_NAME.Number >> 3] |= (byte)(1 << (VC.SYS.DEVICE_NAME.Number & 7));

        var channel = new ScriptedUsbChannel
        {
            Handler = (_, req, val, idx, buf, _) =>
            {
                if (req == VC.SYS.PROTOCOL_INFO.Number && idx == VC.SYS.PROTOCOL_INFO.UsbIndex)
                {
                    byte[] reply = [0x44, 0x53, 0x50, 0x69, 1, 3, 0, 0];
                    reply.CopyTo(buf, 0);
                    return (reply.Length, null);
                }
                if (req == VC.SYS.PAGE_COMMANDS.Number && idx == VC.SYS.PAGE_COMMANDS.UsbIndex)
                {
                    if (val == VC.SYS.Page)
                    {
                        sysMap.CopyTo(buf, 0);
                        return (sysMap.Length, null);
                    }
                    return (0, Error.Pipe);
                }
                if (req == VC.SYS.LAST_RESULT.Number && idx == VC.SYS.LAST_RESULT.UsbIndex)
                {
                    var last = MakeLastResult(VC.SYS.PAGE_COMMANDS, isGet: true, LinkStatus.VcAddress, value: VC.STORE.Page);
                    last.CopyTo(buf, 0);
                    return (last.Length, null);
                }
                if (req == VC.SYS.DEVICE_NAME.Number && idx == VC.SYS.DEVICE_NAME.UsbIndex)
                {
                    buf[0] = (byte)'D';
                    return (1, null);
                }
                return (0, Error.Pipe);
            }
        };
        using var transport = new UsbTransport(channel);

        var outcome = transport.ProbeProtocol();
        Assert.Equal(ProtocolProbeOutcomeKind.Paged, outcome.Kind);
        Assert.True(transport.ProtocolState.IsPaged);
        Assert.Equal(new ProtocolVersion(1, 3), transport.ProtocolVersion);
        Assert.True(transport.Implements(VC.SYS.DEVICE_NAME));
        Assert.False(transport.Implements(VC.STORE.PRESET_LOAD, set: true));

        channel.Calls.Clear();
        Assert.Equal(LinkStatus.VcUnknown, transport.ControlIn(LegacyOpcode.GetPlatform, 0, 2, 7, out _, expectedGeneration: null));
        Assert.Equal(LinkStatus.VcUnknown, transport.EnterLegacyBootloader());
        Assert.Empty(channel.Calls);

        Assert.Equal(LinkStatus.Ok, transport.ControlIn(VC.SYS.DEVICE_NAME, 0, 32, out var name));
        Assert.Equal((byte)'D', name[0]);
        Assert.Equal(VC.SYS.DEVICE_NAME.UsbIndex, channel.Calls[0].Index);
    }

    [Fact]
    public void GenerationSwitch_ResetsToUnprobed_AndRejectsStaleGeneration()
    {
        var channel1 = new ScriptedUsbChannel
        {
            Handler = (_, req, _, idx, buf, _) =>
            {
                if (req == VC.SYS.PROTOCOL_INFO.Number && idx == VC.SYS.PROTOCOL_INFO.UsbIndex)
                {
                    byte[] reply = [0x44, 0x53, 0x50, 0x69, 1, 0];
                    reply.CopyTo(buf, 0);
                    return (reply.Length, null);
                }
                return (0, Error.Pipe);
            }
        };
        using var transport = new UsbTransport(channel1);
        transport.ProbeProtocol();
        ulong gen1 = transport.Generation;
        Assert.True(transport.ProtocolState.IsPaged);

        var channel2 = new ScriptedUsbChannel();
        transport.AttachTestChannel(channel2);
        Assert.Equal(gen1 + 1, transport.Generation);
        Assert.Equal(ProtocolState.Unprobed, transport.ProtocolState);

        // Stale generation is rejected without touching channel2.
        Assert.Equal(LinkStatus.NoDevice, transport.ControlIn(VC.SYS.PROTOCOL_INFO.Number, 0, VC.SYS.PROTOCOL_INFO.UsbIndex, 16, out _, expectedGeneration: gen1));
        Assert.Empty(channel2.Calls);
    }

    [Fact]
    public void PagedSetStall_ReadsLastResult_SeparatesRefusedWriteFromTransportError()
    {
        var channel = new ScriptedUsbChannel
        {
            Handler = (_, req, val, idx, buf, _) =>
            {
                if (req == VC.SYS.PROTOCOL_INFO.Number && idx == VC.SYS.PROTOCOL_INFO.UsbIndex)
                {
                    byte[] reply = [0x44, 0x53, 0x50, 0x69, 1, 0];
                    reply.CopyTo(buf, 0);
                    return (reply.Length, null);
                }
                if (req == VC.INPUT.SPDIF_RX_PIN.Number && idx == VC.INPUT.SPDIF_RX_PIN.UsbIndex)
                {
                    return val == 1 ? (0, Error.Pipe) : (0, Error.Timeout);
                }
                if (req == VC.SYS.LAST_RESULT.Number && idx == VC.SYS.LAST_RESULT.UsbIndex)
                {
                    var last = MakeLastResult(VC.INPUT.SPDIF_RX_PIN, isGet: false, LinkStatus.VcPinInUse, value: 1);
                    last.CopyTo(buf, 0);
                    return (last.Length, null);
                }
                return (0, Error.Io);
            }
        };
        using var transport = new UsbTransport(channel);
        transport.ProbeProtocol();
        channel.Calls.Clear();

        // STALL on paged SET -> queries SYS.LAST_RESULT -> Refused write (VcPinInUse).
        var refused = transport.ControlOut(VC.INPUT.SPDIF_RX_PIN, value: 1, new byte[] { 2 });
        Assert.Equal(LinkStatus.VcPinInUse, refused);
        Assert.Equal(2, channel.Calls.Count);
        Assert.Equal(VC.SYS.LAST_RESULT.Number, channel.Calls[1].Request);

        // Timeout on paged SET -> Transport error (Timeout), no SYS.LAST_RESULT query.
        channel.Calls.Clear();
        var timedOut = transport.ControlOut(VC.INPUT.SPDIF_RX_PIN, value: 2, new byte[] { 2 });
        Assert.Equal(LinkStatus.Timeout, timedOut);
        Assert.Single(channel.Calls);
    }
}
