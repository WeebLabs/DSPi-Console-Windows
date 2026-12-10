using System;

namespace DSPiConsole.Core.Models;

/// <summary>
/// The Bluetooth input on radio builds (firmware 1.1.7; Mac 73767e5, ff1180d,
/// 891880c, 5b3fab0). The stored switches are RADIO.BT_CONFIG, the live state
/// RADIO.BT_AUDIO_STATUS. Bluetooth is input source 7, stereo.
/// </summary>
public static class Bluetooth
{
    /// <summary>INPUT.SOURCE value of the Bluetooth sink; past the wired sources
    /// so the S/PDIF ones stay contiguous.</summary>
    public const int InputSource = 7;

    /// <summary>RADIO.WIFI_FORGET scopes.</summary>
    public const byte ForgetEverything = 1, ForgetPairings = 2;

    public const string InputSourceHoldsMessage =
        "Bluetooth is the input source. Choose another source before turning this input off.";
    public const string SourceOffMessage = "Bluetooth input is off. Turn it on in Settings > Connectivity > Bluetooth.";
    public const string EnableCaption =
        "Lets Bluetooth devices play audio to this DSPi. Turn it on, then choose Bluetooth as the input source.";
    public const string AutoSwitchDetail =
        "Keeps Bluetooth reachable while another input is selected, switches to Bluetooth when a device starts playing, and returns to the previous input when it disconnects. Off, Bluetooth is reachable only while it is the selected input.";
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

/// <summary>The stored Bluetooth switches (RADIO.BT_CONFIG). Bits this app does
/// not know are written back as read: the device stored them, so it accepts
/// them, and dropping them would undo another host's setting.</summary>
public sealed record BluetoothConfig
{
    public const byte AutoSwitchBit = 0x08;
    private const byte KnownBits = 0x0F;

    public bool Sink { get; init; }
    public bool Discoverable { get; init; }
    public bool Connectable { get; init; }
    public bool AutoSwitch { get; init; }
    public byte OtherBits { get; init; }

    public static BluetoothConfig FromRaw(byte raw) => new()
    {
        Sink = (raw & 0x01) != 0,
        Discoverable = (raw & 0x02) != 0,
        Connectable = (raw & 0x04) != 0,
        AutoSwitch = (raw & AutoSwitchBit) != 0,
        OtherBits = (byte)(raw & ~KnownBits),
    };

    /// <summary>The GET reply: stored config, flags, queued config. While a write
    /// is queued (flags bit 0) the queued byte is what the device will hold.</summary>
    public static BluetoothConfig? FromReply(ReadOnlySpan<byte> d)
    {
        if (d.Length < 1) return null;
        return FromRaw(d.Length >= 3 && (d[1] & 0x01) != 0 ? d[2] : d[0]);
    }

    public byte Raw => (byte)((Sink ? 1 : 0) | (Discoverable ? 2 : 0) | (Connectable ? 4 : 0)
                              | (AutoSwitch ? AutoSwitchBit : 0) | OtherBits);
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
    /// Bluetooth is the source, its playout.</summary>
    public (string Word, Tint Tint, string? Detail) Pill()
    {
        if (IsInputSource)
        {
            if (!Playing) return ("Waiting", Tint.Yellow, "Input source, no audio yet");
            string rate = RateHz > 0 ? FormattableString.Invariant($", {RateHz / 1000.0:0.0} kHz") : "";
            return ("Playing", Tint.Green, "Input source" + rate);
        }
        return On && !MemoryHeldElsewhere ? ("Active", Tint.Green, null) : ("Inactive", Tint.Orange, null);
    }
}
