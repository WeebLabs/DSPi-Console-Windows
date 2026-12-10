using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// Which writes the UI may offer on the link the selected device is reached
/// on. Over this PC's Wi-Fi the device refuses wired-only and USB-only SETs
/// (the registry's flags, <see cref="WifiWire.IsRefusedOverWifi"/>), so the
/// controls for them are disabled up front rather than refused after the fact.
/// The registry decides, never a hand list: firmware 0ae2558 allows output
/// pin, PWM right pin, ADAT out pin and DAC mute over Wi-Fi, and those stay
/// editable. Port of the macOS Console's DeviceLinkStatus.isAvailable.
/// </summary>
public static class WiredOnlyGate
{
    /// <summary>A SET of <paramref name="command"/> can be sent on this link.</summary>
    public static bool CanWrite(VendorCommand command, bool overWifi) =>
        !overWifi || !WifiWire.IsRefusedOverWifi(command, isSet: true);

    /// <summary>The SET that moves a function's pin (Mac PinFunction.pinSetCommand).</summary>
    public static VendorCommand PinSetCommand(PinFunction function) => function switch
    {
        PinFunction.Output => VC.OUTPUT.PIN,
        PinFunction.PwmOut => VC.OUTPUT.PIN_R,
        PinFunction.I2sClock => VC.CLOCK.I2S_BCK_PIN,
        PinFunction.Mck => VC.CLOCK.MCK_PIN,
        PinFunction.AdatTx => VC.OUTPUT.ADAT_TX_PIN,
        PinFunction.AdatRx => VC.INPUT.ADAT_RX_PIN,
        PinFunction.SpdifRx => VC.INPUT.SPDIF_RX_PIN,
        PinFunction.I2sRx => VC.INPUT.I2S_RX_PIN,
        PinFunction.DacMute => VC.OUTPUT.DAC_MUTE_CONFIG,
        PinFunction.UartCtrl => VC.XPORT.UART_CONFIG,
        PinFunction.I2cCtrl => VC.XPORT.I2C_CONFIG,
        PinFunction.ControlSurface => VC.CS.BINDING,
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, null),
    };

    /// <summary>A pin picker for <paramref name="function"/> can change the pin on this link.</summary>
    public static bool CanMovePin(PinFunction function, bool overWifi) =>
        CanWrite(PinSetCommand(function), overWifi);

    /// <summary>
    /// <paramref name="target"/> with every field whose SET this link refuses
    /// held at the board's value (<paramref name="current"/>), so a many-pin
    /// apply (preset import, Revert, Reset Pins) never tries a write the device
    /// would refuse part-way through. Each held field that the target wanted
    /// changed is named in <paramref name="skipped"/>, in the wording
    /// <see cref="PinIOApply"/> uses for a refusal. Over USB or a hub the
    /// target comes back unchanged.
    /// </summary>
    public static PinIOConfig HoldRefused(PinIOConfig current, PinIOConfig target, bool overWifi, List<string> skipped)
    {
        if (!overWifi) return target;
        var t = target.Clone();

        void Hold<T>(VendorCommand command, string name, Func<PinIOConfig, T> get, Action<PinIOConfig, T> set)
        {
            if (CanWrite(command, overWifi: true)) return;
            var want = get(t);
            if (want is null) return;
            var have = get(current);
            if (!Same(want, have)) skipped.Add($"{name} not changed: available over USB only");
            set(t, have);
        }

        Hold(VC.OUTPUT.PIN, "Output GPIOs", c => c.OutputPins, (c, v) => c.OutputPins = (byte[]?)v?.Clone());
        Hold(VC.OUTPUT.PIN_R, "Output PWM right GPIOs", c => c.OutputPinsR, (c, v) => c.OutputPinsR = (byte[]?)v?.Clone());
        Hold(VC.CLOCK.I2S_BCK_PIN, "I2S BCK pins", c => c.BckPins, (c, v) => c.BckPins = (byte[]?)v?.Clone());
        Hold(VC.CLOCK.I2S_CLOCK_PIN_MODE, "I2S clock pin mode", c => c.ClockPinMode, (c, v) => c.ClockPinMode = v);
        Hold(VC.CLOCK.I2S_CLOCK_MODE, "I2S clock mode", c => c.ClockMode, (c, v) => c.ClockMode = v);
        Hold(VC.CLOCK.MCK_ENABLE, "MCK enable", c => c.MckEnabled, (c, v) => c.MckEnabled = v);
        Hold(VC.CLOCK.MCK_PIN, "MCK pin", c => c.MckPin, (c, v) => c.MckPin = v);
        Hold(VC.CLOCK.MCK_MULTIPLIER, "MCK multiplier", c => c.MckMultiplier, (c, v) => c.MckMultiplier = v);
        Hold(VC.INPUT.SPDIF_RX_PIN, "S/PDIF RX pins", c => c.SpdifPins, (c, v) => c.SpdifPins = (byte[]?)v?.Clone());
        Hold(VC.INPUT.I2S_RX_PIN, "I2S serial data pins", c => c.I2sRxPins, (c, v) => c.I2sRxPins = (byte[]?)v?.Clone());
        Hold(VC.OUTPUT.ADAT_TX_PIN, "ADAT output pin", c => c.AdatPin, (c, v) => c.AdatPin = v);
        Hold(VC.INPUT.ADAT_RX_PIN, "ADAT input pin", c => c.AdatInPin, (c, v) => c.AdatInPin = v);
        return t;
    }

    private static bool Same<T>(T a, T b) => a is byte[] x
        ? b is byte[] y && x.AsSpan().SequenceEqual(y)
        : EqualityComparer<T>.Default.Equals(a, b);
}
