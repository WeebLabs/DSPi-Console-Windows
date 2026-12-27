using System;
using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public class BluetoothModelsTests
{
    [Fact]
    public void ConfigKeepsUnknownBits()
    {
        var c = BluetoothConfig.FromRaw(0x35);
        Assert.True(c.Sink);
        Assert.True(c.Connectable);
        Assert.False(c.Discoverable);
        Assert.False(c.AutoSwitch);
        Assert.Equal(0x35, c.Raw);
        Assert.Equal(0x3D, (c with { AutoSwitch = true }).Raw);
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
        Assert.Equal(("Ready for devices", BluetoothLive.Tint.Green, (string?)null), idle.Pill());

        d[0] = 0x41;   // on, but its memory is held elsewhere
        Assert.Equal("Not ready", BluetoothLive.FromStatus(d)!.Pill().Word);

        d[169] = 0x01;
        Assert.Equal(("Waiting for audio", BluetoothLive.Tint.Yellow, "Bluetooth is the selected input. No audio has arrived yet."),
            BluetoothLive.FromStatus(d)!.Pill());
        d[169] = 0x03;
        BitConverter.TryWriteBytes(d.AsSpan(228), 44100u);
        var playing = BluetoothLive.FromStatus(d)!;
        Assert.Equal(44100, playing.RateHz);
        Assert.Equal(("Playing audio", BluetoothLive.Tint.Green, "Bluetooth is the selected input. Sample rate: 44.1 kHz."), playing.Pill());
    }

    [Fact]
    public void ThePillSaysWhyBluetoothIsTheSourceAndWhetherItIsReachable()
    {
        static WirelessSourceRow Row(WirelessSourceLive live, byte settings = 0x09) =>
            new(0, settings, settings, WirelessSourceCaps.Built | WirelessSourceCaps.AutoSwitch, live);

        var playing = new BluetoothLive { On = true, IsInputSource = true, Playing = true, RateHz = 48000 };
        Assert.Equal("The DSPi switched to Bluetooth automatically. Sample rate: 48.0 kHz.", playing.Pill(Row(WirelessSourceLive.IsInput | WirelessSourceLive.ReturnArmed)).Detail);
        Assert.Equal("Bluetooth is the selected input. Sample rate: 48.0 kHz.", playing.Pill(Row(WirelessSourceLive.IsInput)).Detail);
        Assert.Equal("The DSPi switched to Bluetooth automatically. No audio has arrived yet.",
            (playing with { Playing = false }).Pill(Row(WirelessSourceLive.ReturnArmed)).Detail);

        var idle = new BluetoothLive { On = true };
        Assert.Equal(("Ready for devices", BluetoothLive.Tint.Green, Bluetooth.ReachableText), idle.Pill(Row(WirelessSourceLive.Reachable)));
        Assert.Null(idle.Pill(Row(WirelessSourceLive.Reachable, settings: 0x01)).Detail);   // auto switch is off
        Assert.Null(idle.Pill(Row(WirelessSourceLive.None)).Detail);
    }

    [Fact]
    public void TextAndSkips()
    {
        Assert.Equal("No devices paired", Bluetooth.PairedText(0));
        Assert.Equal("1 device paired", Bluetooth.PairedText(1));
        Assert.Equal("2 devices paired", Bluetooth.PairedText(2));
        Assert.False(Bluetooth.CanForgetPairings(0, false));
        Assert.False(Bluetooth.CanForgetPairings(2, true));
    }
}
