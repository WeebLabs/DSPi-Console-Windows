using System.Buffers.Binary;
using System.Text;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>Synthetic replies in the layouts of the firmware's RADIO page.</summary>
public class WirelessStatsTests
{
    private static void U16(byte[] b, int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v);
    private static void U32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void I32(byte[] b, int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);

    [Fact]
    public void BluetoothReadsItsFigures()
    {
        var b = new byte[BluetoothStats.AudioLength];
        b[0] = 0x08 | 0x20; b[167] = unchecked((byte)-52); b[168] = 2;
        U32(b, 40, 3); U32(b, 52, 41_500); U16(b, 172, 1200); U16(b, 178, 200); U16(b, 180, 1985);
        U32(b, 184, 4); U32(b, 188, 90); U32(b, 192, 5); U32(b, 212, 6); I32(b, 216, -1234); U16(b, 220, 87);
        var aac = new byte[BluetoothStats.AacLength];
        aac[1] = 1; U32(aac, 8, 256_400);

        var s = BluetoothStats.FromReplies(b, aac)!;
        Assert.Equal(("Playing", "AAC 256 kbit/s", -52), (s.PlayoutText, s.Codec, s.Rssi));
        Assert.Equal((198.5, 200, 1200), (s.FillMs, s.DepthMs, s.LowestFillFrames));
        Assert.Equal((4u, 90u, 5u, 3u, 6u), (s.Underruns, s.UnderrunMs, s.LateDropped, s.SequenceGaps, s.BadFrames));
        Assert.Equal((41.5, -12.34, 8.7), (s.LongestGapMs, s.TrimPpm, s.CpuPercent));

        b[0] = 0; b[167] = 0x80;
        s = BluetoothStats.FromReplies(b, default)!;
        Assert.Equal(("No device connected", "-"), (s.PlayoutText, s.Codec));
        Assert.Null(s.Rssi);
        Assert.Null(BluetoothStats.FromReplies(new byte[200], aac));
    }

    [Theory]
    [InlineData(0, 53, "SBC (quality 53)")]
    [InlineData(0, 0, "SBC")]
    [InlineData(1, 0, "AAC")]
    [InlineData(2, 53, "aptX HD")]
    [InlineData(3, 53, "aptX")]
    public void BluetoothNamesTheCodec(byte codec, byte bitpool, string text)
    {
        var b = new byte[BluetoothStats.AudioLength];
        b[0] = 0x28; b[23] = bitpool;
        var aac = new byte[BluetoothStats.AacLength];
        aac[1] = codec;
        Assert.Equal(text, BluetoothStats.FromReplies(b, aac)!.Codec);
    }

    [Fact]
    public void AirPlayReadsItsFigures()
    {
        var b = new byte[AirPlayStats.StatusLength];
        b[1] = 4; new byte[] { 192, 0, 2, 20 }.CopyTo(b, 4); b[93] = 2;
        U32(b, 24, 23_400); U32(b, 40, 8_100);
        var r = new byte[AirPlayStats.StreamLength];
        U16(r, 2, 40); U16(r, 6, 250); U16(r, 14, 30); I32(r, 28, 517);
        U32(r, 72 + 12, 10); U32(r, 72 + 16, 2); U32(r, 72 + 48, 9); U32(r, 72 + 52, 7);

        var s = AirPlayStats.FromReplies(b, r)!;
        Assert.Equal(("Receiving audio", "Playing", "192.0.2.20"), (s.SessionText, s.PlayoutText, s.Sender));
        Assert.Equal((250, 239.5), (s.LatencyMs, Math.Round(s.BufferMs, 1)));
        Assert.Equal((2u, 9u, 7u, 79.8), (s.Underruns, s.ResendsAsked, s.ResendsReceived, Math.Round(s.MissedMs, 1)));
        Assert.Equal((23.4, 8.1, 5.17), (s.LongestGapMs, s.WorstLatenessMs, s.SenderPpm));

        // Fewer counters than asked for read as none; no stream reply still shows the session.
        U16(r, 2, 4);
        Assert.Equal((79.8, 0u), (Math.Round(AirPlayStats.FromReplies(b, r)!.MissedMs, 1), AirPlayStats.FromReplies(b, r)!.Underruns));
        Assert.Equal("Receiving audio", AirPlayStats.FromReplies(b, default)!.SessionText);
        Assert.Equal("-", AirPlayStats.FromReplies(new byte[AirPlayStats.StatusLength], default)!.Sender);
    }

    private static byte[] Vban(byte flags)
    {
        var b = new byte[VbanStats.Length];
        b[0] = flags; b[1] = 2; b[2] = 2; new byte[] { 192, 0, 2, 30 }.CopyTo(b, 4);
        U16(b, 8, 6980); U16(b, 10, 256); Encoding.ASCII.GetBytes("Stream1").CopyTo(b, 12);
        U32(b, 28, 48_000); U16(b, 32, 60); U16(b, 34, 340); U32(b, 40, 2880);
        for (int i = 0; i < 10; i++) U32(b, 44 + 4 * i, (uint)(i + 1));
        U32(b, 84, 21_600); U32(b, 100, 3); U32(b, 104, 480); U32(b, 108, 2); I32(b, 116, 250);
        return b;
    }

    [Fact]
    public void VbanReadsItsFigures()
    {
        var s = VbanStats.FromReply(Vban(0x04 | 0x10))!;
        Assert.Equal(("Playing", "Playing", "Stream1"), (s.StateText, s.PlayoutText, s.StreamName));
        Assert.Equal(("192.0.2.30:6980", "48.0 kHz, 2 channels", 256), (s.Sender!.ToString(), s.FormatText, s.SamplesPerPacket));
        Assert.Equal((60, 340, 60.0), (s.LatencyMs, s.MostLatencyMs, s.BufferMs));
        Assert.Equal((3u, 4u, 5u, 6ul + 7 + 8 + 9), (s.Lost, s.Late, s.Reordered, s.Ignored));
        Assert.Equal((3u, 10.0, 2u, 21_600u, 2.5), (s.Underruns, s.SilentMs, s.Resyncs, s.LongestGapUs, s.TrimPpm));
        Assert.Null(VbanStats.FromReply(new byte[100]));
    }

    [Theory]
    [InlineData(0x11, "Not the selected input")]
    [InlineData(0x04, "No stream received")]
    [InlineData(0x34, "Just started")]
    public void VbanSaysWhatTheStreamDoes(byte flags, string text)
    {
        var s = VbanStats.FromReply(Vban(flags))!;
        Assert.Equal(text, s.StateText);
        Assert.Equal((flags & 0x10) != 0 && s.IsInput, s.Sender != null);
    }
}
