using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The wired-only gating the UI disables controls from: driven by the
/// registry, with the firmware 0ae2558 exceptions left editable, and a many-pin
/// apply that never tries a refused write over Wi-Fi.</summary>
public class WiredOnlyGateTests
{
    [Fact]
    public void EverythingIsWritableOffWifi()
    {
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasSet))
            Assert.True(WiredOnlyGate.CanWrite(info.Command, overWifi: false), info.Command.ToString());
    }

    [Fact]
    public void OverWifiTheGateIsTheTransportsRefusal()
    {
        foreach (var info in VendorCommandRegistry.All.Where(i => i.HasSet))
            Assert.Equal(!WifiWire.IsRefusedOverWifi(info.Command, isSet: true),
                WiredOnlyGate.CanWrite(info.Command, overWifi: true));
    }

    public static TheoryData<VendorCommand> WiredOnlyWithUi => new()
    {
        VC.CLOCK.I2S_BCK_PIN, VC.CLOCK.I2S_CLOCK_MODE, VC.CLOCK.I2S_CLOCK_PIN_MODE,
        VC.CLOCK.MCK_ENABLE, VC.CLOCK.MCK_PIN, VC.CLOCK.MCK_MULTIPLIER,
        VC.INPUT.SPDIF_RX_PIN, VC.INPUT.I2S_RX_PIN, VC.INPUT.ADAT_RX_PIN,
        VC.XPORT.UART_CONFIG, VC.XPORT.I2C_CONFIG, VC.CS.BINDING,
        VC.STORE.FACTORY_RESET, VC.SYS.ENTER_BOOTLOADER,
        VC.RADIO.WIFI_COUNTRY, VC.RADIO.WIFI_ENABLE, VC.RADIO.WIFI_SSID, VC.RADIO.CTRL_CONFIG, VC.RADIO.BT_CONFIG,
    };

    [Theory]
    [MemberData(nameof(WiredOnlyWithUi))]
    public void WiredOnlyControlsAreDisabledOverWifi(VendorCommand command) =>
        Assert.False(WiredOnlyGate.CanWrite(command, overWifi: true));

    [Fact]
    public void FirmwareAllowsTheseOverWifi()
    {
        // 0ae2558: output pin, PWM right pin, ADAT out pin and DAC mute.
        Assert.True(WiredOnlyGate.CanWrite(VC.OUTPUT.PIN, overWifi: true));
        Assert.True(WiredOnlyGate.CanWrite(VC.OUTPUT.PIN_R, overWifi: true));
        Assert.True(WiredOnlyGate.CanWrite(VC.OUTPUT.ADAT_TX_PIN, overWifi: true));
        Assert.True(WiredOnlyGate.CanWrite(VC.OUTPUT.DAC_MUTE_CONFIG, overWifi: true));
        // The bulk preset load is chunked over Wi-Fi rather than refused.
        Assert.True(WiredOnlyGate.CanWrite(VC.STORE.ALL_PARAMS, overWifi: true));
    }

    [Theory]
    [InlineData(PinFunction.Output, true)]
    [InlineData(PinFunction.PwmOut, true)]
    [InlineData(PinFunction.AdatTx, true)]
    [InlineData(PinFunction.DacMute, true)]
    [InlineData(PinFunction.I2sClock, false)]
    [InlineData(PinFunction.Mck, false)]
    [InlineData(PinFunction.AdatRx, false)]
    [InlineData(PinFunction.SpdifRx, false)]
    [InlineData(PinFunction.I2sRx, false)]
    [InlineData(PinFunction.UartCtrl, false)]
    [InlineData(PinFunction.I2cCtrl, false)]
    [InlineData(PinFunction.ControlSurface, false)]
    public void PinPickersFollowTheirSetCommand(PinFunction function, bool movableOverWifi)
    {
        Assert.Equal(movableOverWifi, WiredOnlyGate.CanMovePin(function, overWifi: true));
        Assert.True(WiredOnlyGate.CanMovePin(function, overWifi: false));
    }

    [Fact]
    public void EveryPinFunctionHasASetCommand()
    {
        foreach (var f in Enum.GetValues<PinFunction>())
            Assert.NotNull(VendorCommandRegistry.Info(WiredOnlyGate.PinSetCommand(f)));
    }

    [Fact]
    public void ABlockedPinSetReadsAsWiredOnly() =>
        Assert.Equal(PinIO.PinConfigWiredOnly, LegacyStatus.From(LinkStatus.VcBlocked, LegacyStatusFamily.Pin, 0xFF));

    private static PinIOConfig Board() => new()
    {
        SlotTypes = new byte[] { 0, 0 },
        OutputPins = new byte[] { 6, 7 },
        OutputPinsR = new byte[] { 7, 6 },
        BckPins = new byte[] { 14, 16 },
        ClockPinMode = 0,
        ClockMode = 0,
        MckEnabled = false,
        MckPin = 13,
        MckMultiplier = 128,
        SpdifPins = new byte[] { 11 },
        I2sRxPins = new byte[] { 20 },
        AdatPin = 12,
        AdatInPin = 22,
    };

    [Fact]
    public void OverUsbTheTargetIsUntouched()
    {
        var target = Board();
        target.BckPins = new byte[] { 2, 16 };
        var skipped = new List<string>();
        Assert.Same(target, WiredOnlyGate.HoldRefused(Board(), target, overWifi: false, skipped));
        Assert.Empty(skipped);
    }

    [Fact]
    public void OverWifiWiredOnlyFieldsStayAndAreNamed()
    {
        var current = Board();
        var target = Board();
        target.OutputPins = new byte[] { 8, 9 };   // allowed over Wi-Fi
        target.AdatPin = 26;                       // allowed over Wi-Fi
        target.BckPins = new byte[] { 2, 16 };
        target.MckEnabled = true;
        target.MckPin = 21;
        target.SpdifPins = new byte[] { 5 };
        target.AdatInPin = 27;
        var skipped = new List<string>();

        var held = WiredOnlyGate.HoldRefused(current, target, overWifi: true, skipped);

        Assert.Equal(new byte[] { 8, 9 }, held.OutputPins);
        Assert.Equal((byte)26, held.AdatPin);
        Assert.Equal(current.BckPins, held.BckPins);
        Assert.Equal(current.MckEnabled, held.MckEnabled);
        Assert.Equal(current.MckPin, held.MckPin);
        Assert.Equal(current.SpdifPins, held.SpdifPins);
        Assert.Equal(current.AdatInPin, held.AdatInPin);
        Assert.Equal(new[]
        {
            "I2S BCK pins not changed: available over USB only",
            "MCK enable not changed: available over USB only",
            "MCK pin not changed: available over USB only",
            "S/PDIF RX pins not changed: available over USB only",
            "ADAT input pin not changed: available over USB only",
        }, skipped);
        // The caller's target is not modified.
        Assert.Equal(new byte[] { 2, 16 }, target.BckPins);
    }

    [Fact]
    public void OverWifiUnchangedWiredOnlyFieldsAreNotReported()
    {
        var skipped = new List<string>();
        var held = WiredOnlyGate.HoldRefused(Board(), Board(), overWifi: true, skipped);
        Assert.Empty(skipped);
        Assert.Equal(Board(), held);
    }

    [Fact]
    public void OverWifiFieldsTheTargetLeavesAloneStayAlone()
    {
        var target = new PinIOConfig { OutputPins = new byte[] { 8, 9 } };
        var skipped = new List<string>();
        var held = WiredOnlyGate.HoldRefused(Board(), target, overWifi: true, skipped);
        Assert.Null(held.BckPins);
        Assert.Null(held.MckPin);
        Assert.Empty(skipped);
    }

    [Fact]
    public void AnApplyOverWifiSendsNoWiredOnlyOp()
    {
        var current = Board();
        var target = Board();
        target.BckPins = new byte[] { 2, 16 };
        target.MckPin = 21;
        target.OutputPins = new byte[] { 8, 9 };
        var skipped = new List<string>();
        var device = new RecordingDevice();
        var run = new PinIOApply(device, current, WiredOnlyGate.HoldRefused(current, target, overWifi: true, skipped));
        run.Run();
        Assert.DoesNotContain(device.Ops, op => op is PinIOOp.BckPin or PinIOOp.MckPin);
        Assert.Contains(device.Ops, op => op is PinIOOp.OutputPin);
        Assert.Equal(2, skipped.Count);
    }

    private sealed class RecordingDevice : IPinIODevice
    {
        public List<PinIOOp> Ops { get; } = new();
        public byte Perform(PinIOOp op) { Ops.Add(op); return PinIO.PinConfigSuccess; }
        public bool WaitForApply(PinIOOp op) => true;
        public ulong? FreeMaskForOutput(int outputIndex) => ulong.MaxValue;
        public ulong? FreeMaskForSpdifInput(int spdifInput) => ulong.MaxValue;
        public ulong? FreeMaskForI2sPair(int i2sPair) => ulong.MaxValue;
        public IReadOnlySet<byte>? ClaimedPins() => new HashSet<byte>();
        public string? ConflictText(PinIOOp op, IReadOnlyList<byte> pins) => null;
    }
}
