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
    public const string SourceOffMessage = "Bluetooth input is off. Turn it on in Settings > Connectivity > Bluetooth.";
    public const string EnableCaption =
        "Lets Bluetooth devices play audio to this DSPi. Turn it on, then choose Bluetooth as the input source.";
    public const string AutoSwitchDetail =
        "Reachable while another input is selected. A device that starts playing takes the input, and the previous input comes back when it disconnects.";
    public const string ReachableText = "Reachable while another input is selected";
    public const string SavingText = "Saving to the device...";
    public const string MemoryHeldText =
        "Inactive while the current input source or AirPlay needs its memory. Choosing Bluetooth as the source starts it.";
    public const string Footer =
        "Devices pair with this DSPi as a Bluetooth speaker. These settings change only over USB.";
    public const string UsbOnlyCaption = "Connect over USB to change these settings.";
    public const string PairingsForgotten =
        "Pairings forgotten. On each device, forget this DSPi before pairing it again.";
    public const string ForgetTitle = "Forget all Bluetooth pairings?";
    public const string ForgetMessage =
        "Every paired device is removed from this DSPi, and a device connected now is disconnected. Before a device can pair again, forget this DSPi in that device's Bluetooth settings.";
    public const string ForgetAction = "Forget Pairings";

    /// <summary>"No devices paired", "1 device paired", "3 devices paired".</summary>
    public static string PairedText(int bonds) => bonds switch
    {
        0 => "No devices paired",
        1 => "1 device paired",
        _ => $"{bonds} devices paired",
    };

    public static bool CanForgetPairings(int bonds, bool locked) => bonds > 0 && !locked;

    /// <summary>Why a document's Bluetooth source cannot be selected here, or
    /// null when it can (or the source is not Bluetooth).</summary>
    public static string? SourceSkip(int source, bool selectable, bool supported) =>
        source != InputSource || selectable ? null
        : supported ? "Input source Bluetooth (the Bluetooth input is off; turn it on in Settings > Connectivity > Bluetooth)"
        : "Input source Bluetooth (this device has no Bluetooth input)";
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
                ? "Switched here automatically" : "Input source";
            if (!Playing) return ("Waiting", Tint.Yellow, source + ", no audio yet");
            string rate = RateHz > 0 ? FormattableString.Invariant($", {RateHz / 1000.0:0.0} kHz") : "";
            return ("Playing", Tint.Green, source + rate);
        }
        string? detail = row is { AutoSwitch: true } r && r.Live.HasFlag(WirelessSourceLive.Reachable) ? Bluetooth.ReachableText : null;
        return On && !MemoryHeldElsewhere ? ("Active", Tint.Green, detail) : ("Inactive", Tint.Orange, detail);
    }
}
