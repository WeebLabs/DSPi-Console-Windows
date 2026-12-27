using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests;

/// <summary>Byte-exact decoding of the pin availability replies
/// (pin_availability_query_spec.md section 8), and the owner names and picker
/// rows built from them. Ported from the Mac's PinAvailabilityWireTests and
/// PinOwnershipTests; no device needed.</summary>
public class PinAvailabilityTests
{
    private static byte[] Le(ulong v, int n) => Enumerable.Range(0, n).Select(i => (byte)(v >> (8 * i))).ToArray();
    private static ulong Bits(params int[] pins) => pins.Aggregate(0UL, (m, p) => m | 1UL << p);

    private static byte[] Header(byte status = 0, byte flags = 0, byte g = 1, byte r = 1, uint gen = 7) =>
        [status, flags, g, r, .. Le(gen, 4)];

    private static PinClaim Claim(byte gpio, PinFunction fn, byte idx = 0, bool active = true, byte role = 0) =>
        new(gpio, (byte)fn, idx, active, role, 0);

    private static readonly PinNaming Naming = new(SpdifInputs: 1, I2sMaxPairs: 4);

    [Fact]
    public void CommandIds()
    {
        Assert.Equal(0x0150, VC.SYS.PIN_STATE.Id);
        Assert.Equal(0x0151, VC.SYS.PIN_CLAIMS.Id);
        Assert.Equal(0x0325, VC.INPUT.SPDIF_RX_PIN_AVAIL.Id);
        Assert.Equal(0x0333, VC.INPUT.I2S_RX_PIN_AVAIL.Id);
        Assert.Equal(0x0344, VC.INPUT.ADAT_RX_PIN_AVAIL.Id);
        Assert.Equal(0x0412, VC.OUTPUT.PIN_AVAIL.Id);
        Assert.Equal(0x0414, VC.OUTPUT.PWM_PIN_AVAIL.Id);
        Assert.Equal(0x0433, VC.OUTPUT.ADAT_TX_PIN_AVAIL.Id);
        Assert.Equal(0x0442, VC.OUTPUT.DAC_MUTE_PIN_AVAIL.Id);
        Assert.Equal(0x0A22, VC.CS.BINDING_PIN_AVAIL.Id);
        Assert.Equal(0x0B13, VC.XPORT.UART_PIN_AVAIL.Id);
        Assert.Equal(0x0B14, VC.XPORT.I2C_PIN_AVAIL.Id);
        Assert.Equal(0x0C14, VC.CLOCK.I2S_BCK_PIN_AVAIL.Id);
        Assert.Equal(0x0C23, VC.CLOCK.MCK_PIN_AVAIL.Id);
        Assert.Equal(VendorAddressKind.CsSlotType, VendorCommandRegistry.Info(VC.CS.BINDING_PIN_AVAIL)!.Address);
    }

    [Fact]
    public void ASinglePinReply()
    {
        byte[] bytes = [.. Header(status: 0x18, flags: 0x09, gen: 0x01020304), .. Le(Bits(5, 6, 7), 8), .. Le(Bits(6), 8)];
        var a = PinAvailability.Decode(bytes)!;
        Assert.Equal(0x18, a.Status);
        Assert.Equal(PinAvailFlags.InUse | PinAvailFlags.StartOk, a.Flags);
        Assert.Equal(0x01020304u, a.Generation);
        Assert.Equal(1, a.GroupCount);
        Assert.Equal(1, a.RoleCount);
        Assert.Equal([5, 6, 7], a.ValidPins());
        Assert.Equal([6], a.FreePins());
        Assert.True(a.IsValid(5));
        Assert.False(a.IsFree(5));
        Assert.Null(PinAvailability.Decode(bytes.AsSpan(0, 23)));
    }

    /// <summary>The XPORT replies: G = 2, R = 2 (72 bytes), or G = 1 on a
    /// platform build (40 bytes).</summary>
    [Fact]
    public void ATwoGroupTwoRoleReply()
    {
        ulong tx0 = Bits(0, 12), rx0 = Bits(1, 13), tx1 = Bits(4, 8), rx1 = Bits(5, 9);
        var bytes = Header(g: 2, r: 2).ToList();
        foreach (var m in new[] { tx0, tx0, rx0, rx0 & ~Bits(13), tx1, tx1, rx1, rx1 }) bytes.AddRange(Le(m, 8));
        Assert.Equal(72, bytes.Count);
        var a = PinAvailability.Decode(bytes.ToArray())!;
        Assert.Equal(2, a.GroupCount);
        Assert.Equal([0, 4, 8, 12], a.ValidPins(0));
        Assert.Equal([1], a.FreePins(1, group: 0));
        Assert.Equal(1, a.GroupOf(9, 1));
        Assert.True(a.PairValid(0, 13));
        Assert.False(a.PairValid(0, 9)); // TX and RX from different instances
        Assert.Null(PinAvailability.Decode(bytes.Take(71).ToArray()));

        var single = Header(g: 1, r: 2).ToList();
        foreach (var m in new[] { tx0, tx0, rx0, rx0 }) single.AddRange(Le(m, 8));
        Assert.Equal(40, single.Count);
        var p = PinAvailability.Decode(single.ToArray())!;
        Assert.Equal(1, p.GroupCount);
        Assert.Equal([1, 13], p.FreePins(1));
    }

    /// <summary>The CS reply is always 80 bytes with stride 2, and carries the
    /// shareable mask.</summary>
    [Fact]
    public void AControlSurfacesReply()
    {
        byte[] button = [.. Header(flags: 0x04), .. Le(Bits(2, 3, 4), 8), .. Le(Bits(2), 8), .. new byte[48], .. Le(Bits(3), 8)];
        Assert.Equal(80, button.Length);
        var a = PinAvailability.DecodeCs(button)!;
        Assert.Equal(PinAvailFlags.Unassigned, a.Flags);
        Assert.Equal([2], a.FreePins());
        Assert.True(a.IsShareable(3));
        Assert.False(a.IsShareable(2));
        Assert.Null(PinAvailability.DecodeCs(button.AsSpan(0, 79)));

        var display = Header(g: 2, r: 2).ToList();
        foreach (var m in new[] { Bits(4), Bits(4), Bits(5), Bits(5), Bits(6), 0UL, Bits(7), 0UL }) display.AddRange(Le(m, 8));
        display.AddRange(Le(0, 8));
        var d = PinAvailability.DecodeCs(display.ToArray())!;
        Assert.Empty(d.FreePins(0, group: 1));
        Assert.Equal(1, d.GroupOf(7, 1));
    }

    [Fact]
    public void PinState()
    {
        byte[] bytes = [.. Le(42, 4), 30, 12, .. Le(1 << 1 | 1 << 4, 2), .. Le(0x3C7F_FFFF, 8), .. Le(0, 8)];
        var s = PinStateReply.Decode(bytes)!;
        Assert.Equal(42u, s.Generation);
        Assert.Equal(30, s.GpioCount);
        Assert.Equal(12, s.ClaimCount);
        Assert.Equal([PinFunction.Output, PinFunction.Mck], s.SubstitutedFunctions);
        Assert.Equal(27, s.Gpios.Count);
        Assert.Contains((byte)29, s.Gpios);
        Assert.DoesNotContain((byte)23, s.Gpios);
        Assert.Null(PinStateReply.Decode(bytes.AsSpan(0, 23)));
    }

    [Fact]
    public void PinClaims()
    {
        // GPIO 6 active output 0; GPIO 13 stored MCK; GPIO 20 CS slot 3 button (type 1).
        byte[] bytes = [.. Le(9, 4), 3, 0, 0, 0, 6, 1, 0, 0x00, 13, 4, 0, 0x01, 20, 12, 3, 0x10];
        var r = PinClaimsReply.Decode(bytes)!;
        Assert.Equal(9u, r.Generation);
        Assert.Equal(3, r.Claims.Count);
        Assert.True(r.Claims[0].IsOwnedBy(PinFunction.Output, 0));
        Assert.True(r.Claims[0].Active);
        Assert.False(r.Claims[1].Active);
        Assert.Equal(PinFunction.Mck, r.Claims[1].Function);
        Assert.Equal(1, r.Claims[2].CsType);
        Assert.Equal(PinFunction.ControlSurface, r.Claims[2].Function);
        Assert.Null(PinClaimsReply.Decode(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [Fact]
    public void OwnerNames()
    {
        Assert.Equal("Output 2", PinOwners.Name(Claim(6, PinFunction.Output, 1), Naming));
        Assert.Equal("Output 3 PWM L", PinOwners.Name(Claim(10, PinFunction.PwmOut, 2), Naming));
        Assert.Equal("Output 3 PWM R", PinOwners.Name(Claim(11, PinFunction.PwmOut, 2, role: 1), Naming));
        Assert.Equal("I2S BCK", PinOwners.Name(Claim(14, PinFunction.I2sClock), Naming));
        Assert.Equal("I2S LRCLK", PinOwners.Name(Claim(15, PinFunction.I2sClock, role: 1), Naming));
        Assert.Equal("I2S Slave LRCLK", PinOwners.Name(Claim(27, PinFunction.I2sClock, 1, role: 1), Naming));
        Assert.Equal("I2S RX 2", PinOwners.Name(Claim(2, PinFunction.I2sRx, 1), Naming));
        Assert.Equal("I2S RX", PinOwners.Name(Claim(2, PinFunction.I2sRx), new PinNaming(1, 1)));
        Assert.Equal("S/PDIF RX", PinOwners.Name(Claim(3, PinFunction.SpdifRx), Naming));
        Assert.Equal("S/PDIF 2 RX", PinOwners.Name(Claim(3, PinFunction.SpdifRx, 1), new PinNaming(4, 4)));
        Assert.Equal("Control Surface 4", PinOwners.Name(Claim(20, PinFunction.ControlSurface, 3), Naming));
        Assert.Equal("Wireless Radio", PinOwners.Name(Claim(29, PinFunction.Radio, role: 3), Naming));
        var named = Naming with { ControlNames = new[] { "Volume knob", " " } };
        Assert.Equal("Volume knob", PinOwners.Name(Claim(20, PinFunction.ControlSurface, 0), named));
        Assert.Equal("Control Surface 2", PinOwners.Name(Claim(20, PinFunction.ControlSurface, 1), named));
        Assert.Equal("Control Surface 3", PinOwners.Name(Claim(20, PinFunction.ControlSurface, 2), named));
        Assert.Equal("Function 99", PinOwners.Name(new PinClaim(1, 99, 0, true, 0, 0), Naming));
    }

    /// <summary>Only active claims of other functions count; a stored pin
    /// blocks nothing, and a slot's data pin and PWM pair are one owner.</summary>
    [Fact]
    public void AnOwnerIgnoresItselfAndStoredPins()
    {
        PinClaim[] claims = [Claim(6, PinFunction.Output), Claim(13, PinFunction.Mck, active: false),
            Claim(12, PinFunction.AdatTx), Claim(12, PinFunction.AdatRx), Claim(7, PinFunction.PwmOut, 0, role: 1)];
        Assert.Equal("Output 1", PinOwners.Owner(claims, 6, Naming));
        Assert.Null(PinOwners.Owner(claims, 6, Naming, PinFunction.Output, 0));
        Assert.Equal("Output 1", PinOwners.Owner(claims, 6, Naming, PinFunction.Output, 1));
        Assert.Null(PinOwners.Owner(claims, 7, Naming, PinFunction.Output, 0));
        Assert.Null(PinOwners.Owner(claims, 13, Naming));
        Assert.Equal("ADAT Output, ADAT Input", PinOwners.Owner(claims, 12, Naming));
    }

    [Fact]
    public void ABlockReasonIsNeverEmpty()
    {
        PinClaim[] claims = [Claim(15, PinFunction.Output)];
        var clock = new PinAvailability(0, PinAvailFlags.PairPlusOne, 1, [[new PinMaskPair(Bits(14, 16), Bits(16))]]);
        Assert.Equal("GPIO 15: Output 1", PinOwners.BlockReason(claims, 14, clock, PinFunction.I2sClock, 0, Naming));
        var i2c = new PinAvailability(0, 0, 1, [[new PinMaskPair(Bits(4), 0), new PinMaskPair(Bits(5), 0)]]);
        Assert.Equal("I2C bus in use", PinOwners.BlockReason(claims, 4, i2c, PinFunction.I2cCtrl, 0, Naming));
        Assert.Equal("unavailable", PinOwners.BlockReason(claims, 4, i2c, PinFunction.Mck, 0, Naming));
    }

    [Fact]
    public void ChoicesInClaimAndStoreMode()
    {
        PinClaim[] claims = [Claim(6, PinFunction.Output)];
        var avail = new PinAvailability(0, 0, 1, [[new PinMaskPair(Bits(5, 6, 7), Bits(5, 7))]]);
        var claim = PinOwners.Choices(avail, claims, PinPickerMode.Claim, PinFunction.Mck, 0, 5, Naming);
        Assert.Equal([5, 6, 7], claim.Select(c => (int)c.Pin));
        Assert.Equal(new PinChoice(6, false, "Output 1"), claim.Single(c => c.Pin == 6));

        var store = PinOwners.Choices(avail, claims, PinPickerMode.Store, PinFunction.Mck, 0, 5, Naming);
        Assert.Equal(new PinChoice(6, true, "held by Output 1"), store.Single(c => c.Pin == 6));

        var odd = PinOwners.Choices(avail, claims, PinPickerMode.Claim, PinFunction.Mck, 0, 9, Naming);
        Assert.Equal(new PinChoice(9, true, "not valid here"), odd.Single(c => c.Pin == 9));
        Assert.Equal([5, 6, 7, 9], odd.Select(c => (int)c.Pin));

        // The current pin stays pickable in claim mode even when held.
        Assert.True(PinOwners.Choices(avail, claims, PinPickerMode.Claim, PinFunction.Mck, 0, 6, Naming).Single(c => c.Pin == 6).Enabled);
        // Extra free pins (a button's shareable mask) are offered as free.
        var shared = PinOwners.Choices(avail, claims, PinPickerMode.Claim, PinFunction.ControlSurface, 0, 5, Naming, extraFree: Bits(6));
        Assert.True(shared.Single(c => c.Pin == 6).Enabled);
        // No reply: only the current pin; no current pin either: nothing.
        Assert.Equal([new PinChoice(5, true, null)], PinOwners.Choices(null, claims, PinPickerMode.Claim, PinFunction.Mck, 0, 5, Naming));
        Assert.Empty(PinOwners.Choices(null, claims, PinPickerMode.Claim, PinFunction.Mck, 0, 0xFF, Naming));
    }

    [Fact]
    public void ChoicesForOneGroupAndRole()
    {
        var uart = new PinAvailability(0, 0, 1, [
            [new PinMaskPair(Bits(0, 12), Bits(0, 12)), new PinMaskPair(Bits(1, 13), Bits(1))],
            [new PinMaskPair(Bits(4, 8), Bits(4)), new PinMaskPair(Bits(5, 9), Bits(5, 9))],
        ]);
        Assert.Equal([1, 5, 9, 13], PinOwners.Choices(uart, [], PinPickerMode.Claim, PinFunction.UartCtrl, 0, 1, Naming, role: 1).Select(c => (int)c.Pin));
        Assert.Equal([4, 8], PinOwners.Choices(uart, [], PinPickerMode.Claim, PinFunction.UartCtrl, 0, null, Naming, role: 0, group: 1).Select(c => (int)c.Pin));
    }

    [Fact]
    public void AConflictNamesTheHolder()
    {
        PinClaim[] claims = [Claim(14, PinFunction.UartCtrl), Claim(15, PinFunction.UartCtrl, role: 1), Claim(20, PinFunction.Mck, active: false)];
        Assert.Equal("GPIO 14 is held by UART TX; GPIO 15 is held by UART RX",
            PinOwners.DescribeConflict(claims, [14, 15, 20], Naming, PinFunction.I2sClock));
        Assert.Null(PinOwners.DescribeConflict(claims, [20], Naming));
    }
}
