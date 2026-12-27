using System;
using DSPiConsole.Core.Link;

namespace DSPiConsole.Core.Models;

/// <summary>
/// The Bluetooth input on radio builds (firmware 1.1.7). Its switches are the
/// Bluetooth row of RADIO.WL_SOURCES (<see cref="WirelessSources"/>), its live
/// state RADIO.BT_AUDIO_STATUS. Bluetooth is input source 7, stereo.
/// </summary>
public static class Bluetooth
{
    /// <summary>INPUT.SOURCE value of the Bluetooth sink; past the wired sources
    /// so the S/PDIF ones stay contiguous.</summary>
    public const int InputSource = 7;

    /// <summary>RADIO.WIFI_FORGET scopes.</summary>
    public const byte ForgetEverything = 1, ForgetPairings = 2;

    public static readonly string InputSourceHoldsMessage =
        WirelessSources.RefusalText(LinkStatus.VcState, WirelessSources.Bluetooth, turningOff: true)!;
    public const string EnableCaption =
        "Lets phones, tablets and computers play audio through this DSPi over Bluetooth. Turn it on, then choose Bluetooth as the input source.";
    public const string AutoSwitchDetail =
        "When on, devices can connect while another input is selected. The DSPi switches to Bluetooth when one starts playing, and back to the previous input when it disconnects.";
    public const string ReachableText = "Devices can connect while another input is selected.";
    public const string SavingText = Wireless.SavingToDevice;
    public const string MemoryHeldText =
        "Bluetooth is paused because the selected input or AirPlay is using the memory it needs. Choose Bluetooth as the input source to start it.";
    public const string Footer =
        "Phones and other devices see this DSPi as a Bluetooth speaker. These settings can only be changed over USB.";
    public const string UsbOnlyCaption = Wireless.WiredOnlySectionCaption;
    public const string PairingsForgotten =
        "All paired devices were forgotten. Before pairing a device again, forget this DSPi in that device's Bluetooth settings.";
    public const string ForgetTitle = "Forget all paired Bluetooth devices?";
    public const string ForgetMessage =
        "Every paired device is removed from this DSPi, and a device connected now is disconnected. Before a device can pair again, forget this DSPi in that device's Bluetooth settings.";
    public const string ForgetAction = "Forget paired devices";

    /// <summary>"No devices paired", "1 device paired", "3 devices paired".</summary>
    public static string PairedText(int bonds) => bonds switch
    {
        0 => "No devices paired",
        1 => "1 device paired",
        _ => $"{bonds} devices paired",
    };

    public static bool CanForgetPairings(int bonds, bool locked) => bonds > 0 && !locked;
}

/// <summary>The Bluetooth switches (its RADIO.WL_SOURCES row). Bits this app does
/// not know are written back as read: the device stored them, so it accepts
/// them, and dropping them would undo another host's setting.</summary>
public sealed record BluetoothConfig
{
    private const byte KnownBits = WirelessSources.EnabledBit | WirelessSources.DiscoverableBit
                                   | WirelessSources.ConnectableBit | WirelessSources.AutoSwitchBit;

    public bool Sink { get; init; }
    public bool Discoverable { get; init; }
    public bool Connectable { get; init; }
    public bool AutoSwitch { get; init; }
    public byte OtherBits { get; init; }

    public static BluetoothConfig FromRaw(byte raw) => new()
    {
        Sink = (raw & WirelessSources.EnabledBit) != 0,
        Discoverable = (raw & WirelessSources.DiscoverableBit) != 0,
        Connectable = (raw & WirelessSources.ConnectableBit) != 0,
        AutoSwitch = (raw & WirelessSources.AutoSwitchBit) != 0,
        OtherBits = (byte)(raw & ~KnownBits),
    };

    public byte Raw => (byte)((Sink ? WirelessSources.EnabledBit : 0) | (Discoverable ? WirelessSources.DiscoverableBit : 0)
                              | (Connectable ? WirelessSources.ConnectableBit : 0)
                              | (AutoSwitch ? WirelessSources.AutoSwitchBit : 0) | OtherBits);
}

/// <summary>From RADIO.BT_AUDIO_STATUS: byte 0, the bond count at 25, and from
/// 168 the playout, which is zero unless Bluetooth is the input source.</summary>
public sealed record BluetoothLive
{
    public bool On { get; init; }
    public bool DeviceConnected { get; init; }
    public bool MemoryHeldElsewhere { get; init; }
    public int Bonds { get; init; }
    public bool IsInputSource { get; init; }
    public bool Playing { get; init; }
    public int RateHz { get; init; }

    public static readonly BluetoothLive None = new();

    public static BluetoothLive? FromStatus(ReadOnlySpan<byte> b)
    {
        if (b.Length <= 25) return null;
        var live = new BluetoothLive
        {
            On = (b[0] & 0x01) != 0,
            DeviceConnected = (b[0] & 0x08) != 0,
            MemoryHeldElsewhere = (b[0] & 0x40) != 0,
            Bonds = b[25],
        };
        if (b.Length >= 232)
            live = live with
            {
                IsInputSource = (b[169] & 0x01) != 0,
                Playing = (b[169] & 0x02) != 0,
                RateHz = (int)BitConverter.ToUInt32(b.Slice(228, 4)),
            };
        return live;
    }

    public enum Tint { Green, Yellow, Orange, Grey }

    /// <summary>The status pill as the ADAT and I2S lock rows show it; while
    /// Bluetooth is the source, its playout. <paramref name="row"/> adds why it is
    /// the source, and whether it can be reached from another input.</summary>
    public (string Word, Tint Tint, string? Detail) Pill(WirelessSourceRow? row = null)
    {
        if (IsInputSource)
        {
            string source = row?.Live.HasFlag(WirelessSourceLive.ReturnArmed) == true
                ? "The DSPi switched to Bluetooth automatically." : "Bluetooth is the selected input.";
            if (!Playing) return ("Waiting for audio", Tint.Yellow, source + " No audio has arrived yet.");
            string rate = RateHz > 0 ? FormattableString.Invariant($" Sample rate: {RateHz / 1000.0:0.0} kHz.") : "";
            return ("Playing audio", Tint.Green, source + rate);
        }
        string? detail = row is { AutoSwitch: true } r && r.Live.HasFlag(WirelessSourceLive.Reachable) ? Bluetooth.ReachableText : null;
        return On && !MemoryHeldElsewhere ? ("Ready for devices", Tint.Green, detail) : ("Not ready", Tint.Orange, detail);
    }
}
