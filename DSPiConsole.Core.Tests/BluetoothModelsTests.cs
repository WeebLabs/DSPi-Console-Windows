using System;
using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class BluetoothModelsTests
{
    [Fact]
    public void ConfigKeepsUnknownBitsAndPrefersTheQueuedByte()
    {
        var c = BluetoothConfig.FromRaw(0x35);
        Assert.True(c.Sink);
        Assert.True(c.Connectable);
        Assert.False(c.Discoverable);
        Assert.False(c.AutoSwitch);
        Assert.Equal(0x35, c.Raw);
        Assert.Equal(0x3D, (c with { AutoSwitch = true }).Raw);

        // Flags bit 0: a write is queued, so the queued byte is what will hold.
        Assert.True(BluetoothConfig.FromReply(new byte[] { 0x00, 0x01, 0x0F, 0 })!.AutoSwitch);
        Assert.False(BluetoothConfig.FromReply(new byte[] { 0x00, 0x00, 0x0F, 0 })!.Sink);
        Assert.Null(BluetoothConfig.FromReply(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void LiveStatusDecodesFlagsBondsAndPlayout()
    {
        Assert.Null(BluetoothLive.FromStatus(new byte[25]));

        var d = new byte[256];
        d[0] = 0x01 | 0x08;
        d[25] = 3;
        var idle = BluetoothLive.FromStatus(d)!;
        Assert.True(idle.On && idle.DeviceConnected && !idle.IsInputSource);
        Assert.Equal(3, idle.Bonds);
        Assert.Equal(("Active", BluetoothLive.Tint.Green, (string?)null), idle.Pill());

        d[0] = 0x41;   // on, but its memory is held elsewhere
        Assert.Equal("Inactive", BluetoothLive.FromStatus(d)!.Pill().Word);

        d[169] = 0x01;
        Assert.Equal(("Waiting", BluetoothLive.Tint.Yellow, "Input source, no audio yet"),
            BluetoothLive.FromStatus(d)!.Pill());
        d[169] = 0x03;
        BitConverter.TryWriteBytes(d.AsSpan(228), 44100u);
        var playing = BluetoothLive.FromStatus(d)!;
        Assert.Equal(44100, playing.RateHz);
        Assert.Equal(("Playing", BluetoothLive.Tint.Green, "Input source, 44.1 kHz"), playing.Pill());
    }

    [Fact]
    public void TextAndSkips()
    {
        Assert.Equal("No devices paired", Bluetooth.PairedText(0));
        Assert.Equal("1 device paired", Bluetooth.PairedText(1));
        Assert.Equal("2 devices paired", Bluetooth.PairedText(2));
        Assert.False(Bluetooth.CanForgetPairings(0, false));
        Assert.False(Bluetooth.CanForgetPairings(2, true));
        Assert.Null(Bluetooth.SourceSkip(3, false, true));
        Assert.Null(Bluetooth.SourceSkip(7, true, true));
        Assert.Contains("is off", Bluetooth.SourceSkip(7, false, true));
        Assert.Contains("no Bluetooth input", Bluetooth.SourceSkip(7, false, false));
    }
}
