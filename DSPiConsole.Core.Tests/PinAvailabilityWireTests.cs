using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using Xunit;

namespace DSPiConsole.Core.Tests;

public sealed class PinAvailabilityWireTests
{
    private static byte[] Le(ulong v, int n)
    {
        var b = new byte[n];
        for (int i = 0; i < n; i++) b[i] = (byte)((v >> (8 * i)) & 0xFF);
        return b;
    }

    private static ulong Bit(params byte[] pins)
    {
        ulong m = 0;
        foreach (var p in pins) m |= 1UL << p;
        return m;
    }

    private static byte[] Header(byte status = 0, byte flags = 0, byte g = 1, byte r = 1, uint gen = 7)
    {
        var h = new byte[8];
        h[0] = status;
        h[1] = flags;
        h[2] = g;
        h[3] = r;
        Le(gen, 4).CopyTo(h, 4);
        return h;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int len = parts.Sum(p => p.Length);
        var buf = new byte[len];
        int o = 0;
        foreach (var p in parts)
        {
            p.CopyTo(buf, o);
            o += p.Length;
        }
        return buf;
    }

    [Fact]
    public void CommandIdsMatchSpec()
    {
        Assert.Equal((ushort)0x0150, VC.SYS.PIN_STATE.Id);
        Assert.Equal((ushort)0x0151, VC.SYS.PIN_CLAIMS.Id);
        Assert.Equal((ushort)0x0325, VC.INPUT.SPDIF_RX_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0333, VC.INPUT.I2S_RX_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0344, VC.INPUT.ADAT_RX_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0412, VC.OUTPUT.PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0433, VC.OUTPUT.ADAT_TX_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0442, VC.OUTPUT.DAC_MUTE_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0A22, VC.CS.BINDING_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0B13, VC.XPORT.UART_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0B14, VC.XPORT.I2C_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0C14, VC.CLOCK.I2S_BCK_PIN_AVAIL.Id);
        Assert.Equal((ushort)0x0C23, VC.CLOCK.MCK_PIN_AVAIL.Id);
        Assert.Equal(VendorAddressKind.CsSlotType, VendorCommandRegistry.Info(VC.CS.BINDING_PIN_AVAIL)?.Address);
    }

    [Fact]
    public void SinglePinReplyDecodes()
    {
        var bytes = Concat(
            Header(status: 0x18, flags: 0x09, g: 1, r: 1, gen: 0x01020304),
            Le(Bit(5, 6, 7), 8),
            Le(Bit(6), 8));

        var a = PinAvailability.Decode(bytes);
        Assert.NotNull(a);
        Assert.Equal((byte)0x18, a.Status);
        Assert.Equal(PinAvailFlags.InUse | PinAvailFlags.StartOk, a.Flags);
        Assert.Equal(0x01020304u, a.Generation);
        Assert.Equal(1, a.GroupCount);
        Assert.Equal(1, a.RoleCount);
        Assert.Equal(new byte[] { 5, 6, 7 }, a.ValidPins());
        Assert.Equal(new byte[] { 6 }, a.FreePins());
        Assert.True(a.IsValid(5));
        Assert.False(a.IsFree(5));
        Assert.Null(PinAvailability.Decode(bytes.AsSpan(0, 23)));
    }

    [Fact]
    public void TwoGroupTwoRoleReplyDecodes()
    {
        ulong uart0Tx = Bit(0, 12), uart0Rx = Bit(1, 13), uart1Tx = Bit(4, 8), uart1Rx = Bit(5, 9);
        var bytes = Concat(
            Header(g: 2, r: 2),
            Le(uart0Tx, 8), Le(uart0Tx, 8),
            Le(uart0Rx, 8), Le(uart0Rx & ~Bit(13), 8),
            Le(uart1Tx, 8), Le(uart1Tx, 8),
            Le(uart1Rx, 8), Le(uart1Rx, 8));

        Assert.Equal(72, bytes.Length);
        var a = PinAvailability.Decode(bytes);
        Assert.NotNull(a);
        Assert.Equal(2, a.GroupCount);
        Assert.Equal(new byte[] { 0, 4, 8, 12 }, a.ValidPins(role: 0));
        Assert.Equal(new byte[] { 1 }, a.FreePins(role: 1, group: 0));
        Assert.Equal(1, a.GroupOf(9, role: 1));
        Assert.True(a.PairValid(0, 13));
        Assert.False(a.PairValid(0, 9));
        Assert.Null(PinAvailability.Decode(bytes.AsSpan(0, 71)));

        var single = Concat(
            Header(g: 1, r: 2),
            Le(uart0Tx, 8), Le(uart0Tx, 8),
            Le(uart0Rx, 8), Le(uart0Rx, 8));
        Assert.Equal(40, single.Length);
        var p = PinAvailability.Decode(single);
        Assert.NotNull(p);
        Assert.Equal(1, p.GroupCount);
        Assert.Equal(new byte[] { 1, 13 }, p.FreePins(role: 1));
    }

    [Fact]
    public void ControlSurfacesReplyDecodes()
    {
        var bytes = Concat(
            Header(status: 0, flags: 0x04, g: 1, r: 1),
            Le(Bit(2, 3, 4), 8), Le(Bit(2), 8),
            new byte[48],
            Le(Bit(3), 8));
        Assert.Equal(80, bytes.Length);

        var a = PinAvailability.DecodeCs(bytes);
        Assert.NotNull(a);
        Assert.Equal(PinAvailFlags.Unassigned, a.Flags);
        Assert.Equal(new byte[] { 2 }, a.FreePins());
        Assert.True(a.IsShareable(3));
        Assert.False(a.IsShareable(2));
        Assert.Null(PinAvailability.DecodeCs(bytes.AsSpan(0, 79)));

        var disp = Concat(
            Header(g: 2, r: 2),
            Le(Bit(4), 8), Le(Bit(4), 8),
            Le(Bit(5), 8), Le(Bit(5), 8),
            Le(Bit(6), 8), Le(0, 8),
            Le(Bit(7), 8), Le(0, 8),
            Le(0, 8));
        var d = PinAvailability.DecodeCs(disp);
        Assert.NotNull(d);
        Assert.Empty(d.FreePins(role: 0, group: 1));
        Assert.Equal(1, d.GroupOf(7, role: 1));
    }

    [Fact]
    public void PinStateDecodes()
    {
        var bytes = Concat(
            Le(42, 4),
            new byte[] { 30, 12 },
            Le((1UL << 1) | (1UL << 4), 2),
            Le(0x3C7F_FFFF, 8),
            Le(0, 8));

        var s = PinStateReply.Decode(bytes);
        Assert.NotNull(s);
        Assert.Equal(42u, s.Generation);
        Assert.Equal((byte)30, s.GpioCount);
        Assert.Equal((byte)12, s.ClaimCount);
        Assert.Equal(new[] { PinFunction.Output, PinFunction.Mck }, s.SubstitutedFunctions);
        Assert.Equal(27, s.Gpios.Count);
        Assert.Contains((byte)29, s.Gpios);
        Assert.DoesNotContain((byte)23, s.Gpios);
    }

    [Fact]
    public void PinClaimsDistinguishHeldPinFromStoredPin()
    {
        // GPIO 6 held by output 0; GPIO 13 stored for MCK; GPIO 20 held by CS slot 3 button (type 1), role 0.
        var bytes = Concat(
            Le(9, 4),
            new byte[] { 3, 0, 0, 0 },
            new byte[] { 6, 1, 0, 0x00 },
            new byte[] { 13, 4, 0, 0x01 },
            new byte[] { 20, 12, 3, 0x10 });

        var r = PinClaimsReply.Decode(bytes);
        Assert.NotNull(r);
        Assert.Equal(9u, r.Generation);
        Assert.Equal(3, r.Claims.Count);

        Assert.True(r.Claims[0].IsOwnedBy(PinFunction.Output, 0));
        Assert.True(r.Claims[0].IsHeld);
        Assert.False(r.Claims[0].IsStored);

        Assert.False(r.Claims[1].IsHeld);
        Assert.True(r.Claims[1].IsStored);
        Assert.Equal(PinFunction.Mck, r.Claims[1].Function);

        Assert.Equal((byte)1, r.Claims[2].CsType);
        Assert.Equal(PinFunction.ControlSurface, r.Claims[2].Function);
        Assert.Null(PinClaimsReply.Decode(bytes.AsSpan(0, bytes.Length - 1)));
    }
}
