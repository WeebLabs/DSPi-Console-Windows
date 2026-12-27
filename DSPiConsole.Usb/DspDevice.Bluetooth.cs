using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Usb;

/// <summary>The wireless inputs (RADIO page, radio builds) and switching to one.</summary>
public partial class DspDevice
{
    /// <summary>RADIO.PRESENCE byte 0: true when a radio is fitted. Every 1.1.7
    /// board carries the RADIO page, a plain Pico included, so the page existing
    /// says nothing. Null when the board does not answer.</summary>
    public bool? GetRadioPresent() =>
        ControlTransferIn(VC.RADIO.PRESENCE, 0, 8) is { Length: > 0 } r ? r[0] != 1 : null;

    /// <summary>RADIO.WL_SOURCES: every wireless source's switches and live
    /// state. Null when not answered.</summary>
    public WirelessSources? GetWirelessSources() =>
        ControlTransferIn(VC.RADIO.WL_SOURCES, 0, WirelessSources.ReplyLength) is { } r ? WirelessSources.FromReply(r) : null;

    /// <summary>Store one wireless source's settings bits, all of them. The
    /// caller words a refusal (<see cref="WirelessSources.RefusalText"/>).</summary>
    public LinkStatus SetWirelessSource(int index, byte settings) =>
        SetAndWait(VC.RADIO.WL_SOURCES, 0, WirelessSources.SetPayload(index, settings));

    /// <summary>RADIO.VBAN_NAME: the stream VBAN's auto switch takes.</summary>
    public VbanStreamName? GetVbanStreamName() =>
        ControlTransferIn(VC.RADIO.VBAN_NAME, 0, VbanStreamName.ReplyLength) is { } r ? VbanStreamName.FromReply(r) : null;

    public LinkStatus SetVbanStreamName(string name) => SetAndWait(VC.RADIO.VBAN_NAME, 0, VbanStreamName.SetPayload(name));

    public BluetoothLive? GetBluetoothLive() =>
        ControlTransferIn(VC.RADIO.BT_AUDIO_STATUS, 0, 256) is { } r ? BluetoothLive.FromStatus(r) : null;

    /// <summary>RADIO.WIFI_FORGET with a scope (2 = every Bluetooth pairing).</summary>
    public LinkStatus ForgetWireless(byte scope) => SetAndWait(VC.RADIO.WIFI_FORGET, 0, new[] { scope });

    /// <summary>RADIO.WIFI_STATUS byte 3 bit 2: a radio settings flash write is
    /// still queued. Null when not answered.</summary>
    public bool? GetRadioWritePending() =>
        ControlTransferIn(VC.RADIO.WIFI_STATUS, 0, 40) is { Length: >= 4 } r ? (r[3] & 0x04) != 0 : null;

    /// <summary>INPUT.SOURCE with the device's verdict, for a source whose
    /// refusal the caller words (Bluetooth switched off meanwhile).</summary>
    public LinkStatus SetInputSourceStatus(InputSource source) => SetAndWait(VC.INPUT.SOURCE, 0, new[] { (byte)source });
}
