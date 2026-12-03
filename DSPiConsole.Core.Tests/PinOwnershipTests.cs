using DSPiConsole.Core.Models;
using Xunit;

namespace DSPiConsole.Core.Tests;

public sealed class PinOwnershipTests
{
    private static PinClaim Claim(byte gpio, PinFunction fn, byte idx = 0, bool held = true, byte role = 0) =>
        new(gpio, (byte)fn, idx, held, role, 0);

    private static ulong Bits(params byte[] pins)
    {
        ulong m = 0;
        foreach (var p in pins) m |= 1UL << p;
        return m;
    }

    private static PinMapSnapshot Snapshot(params PinClaim[] claims) => new()
    {
        Support = PinMapSupport.Supported,
        Claims = claims,
    };

    [Fact]
    public void OwnerNamesMatchCanonicalLabels()
    {
        var opts = new PinNamingOptions(MultiSpdif: true, SpdifInputCount: 4, I2sMaxPairs: 4);
        Assert.Equal("Output 2", PinOwnership.OwnerName(Claim(6, PinFunction.Output, 1), opts));
        Assert.Equal("Subwoofer", PinOwnership.OwnerName(Claim(10, PinFunction.Pdm), opts));
        Assert.Equal("I2S BCK", PinOwnership.OwnerName(Claim(14, PinFunction.I2sClock, 0), opts));
        Assert.Equal("I2S LRCLK", PinOwnership.OwnerName(Claim(15, PinFunction.I2sClock, 0, role: 1), opts));
        Assert.Equal("I2S Slave LRCLK", PinOwnership.OwnerName(Claim(27, PinFunction.I2sClock, 1, role: 1), opts));
        Assert.Equal("I2S RX 2", PinOwnership.OwnerName(Claim(2, PinFunction.I2sRx, 1), opts));
        Assert.Equal("Control Surface 4", PinOwnership.OwnerName(Claim(20, PinFunction.ControlSurface, 3), opts));
        Assert.Equal("Function 99", PinOwnership.OwnerName(new PinClaim(1, 99, 0, true, 0, 0), opts));
    }

    [Fact]
    public void HeldPinOwnerIgnoresSelfAndStoredPin()
    {
        var snap = Snapshot(
            Claim(6, PinFunction.Output, 0, held: true),
            Claim(13, PinFunction.Mck, held: false), // Stored pin blocks nothing
            Claim(12, PinFunction.AdatTx, held: true),
            Claim(12, PinFunction.AdatRx, held: true));
        var opts = PinNamingOptions.Default;

        Assert.Equal("Output 1", PinOwnership.HeldOwnerLabel(snap, 6, opts));
        Assert.Null(PinOwnership.HeldOwnerLabel(snap, 6, opts, excludeFunction: PinFunction.Output, excludeIndex: 0));
        Assert.Equal("Output 1", PinOwnership.HeldOwnerLabel(snap, 6, opts, excludeFunction: PinFunction.Output, excludeIndex: 1));
        Assert.Null(PinOwnership.HeldOwnerLabel(snap, 13, opts));
        Assert.Equal("ADAT Output, ADAT Input", PinOwnership.HeldOwnerLabel(snap, 12, opts));
    }

    [Fact]
    public void BlockReasonIsNeverEmpty()
    {
        var snap = Snapshot(Claim(15, PinFunction.Output, 0, held: true));
        var clock = new PinAvailability(0, PinAvailFlags.PairPlusOne, 1,
            new[] { new[] { new PinMaskPair(Bits(14, 16), Bits(16)) } });
        Assert.Equal("GPIO 15: Output 1",
            PinOwnership.BlockReason(snap, 14, clock, PinFunction.I2sClock, PinNamingOptions.Default));

        var i2c = new PinAvailability(0, PinAvailFlags.None, 1,
            new[] { new[] { new PinMaskPair(Bits(4), 0), new PinMaskPair(Bits(5), 0) } });
        Assert.Equal("I2C bus in use",
            PinOwnership.BlockReason(Snapshot(), 4, i2c, PinFunction.I2cCtrl, PinNamingOptions.Default));
    }

    [Fact]
    public void ChoicesInClaimAndStoreMode()
    {
        var snap = Snapshot(Claim(6, PinFunction.Output, 0, held: true));
        var avail = new PinAvailability(0, PinAvailFlags.None, 1,
            new[] { new[] { new PinMaskPair(Bits(5, 6, 7), Bits(5, 7)) } });
        var opts = PinNamingOptions.Default;

        // Claim mode: Held pin is disabled with the holding function's name.
        var claim = PinOwnership.BuildChoices(avail, snap, PinPickerMode.Claim, PinFunction.Mck, opts, current: 5);
        Assert.Equal(new byte[] { 5, 6, 7 }, claim.Select(c => c.Pin));
        Assert.Equal(new PinChoice(6, Enabled: false, Note: "Output 1"), claim.First(c => c.Pin == 6));

        // Store mode: Held pin can be stored, marked "held by ...".
        var store = PinOwnership.BuildChoices(avail, snap, PinPickerMode.Store, PinFunction.Mck, opts, current: 5);
        Assert.Equal(new PinChoice(6, Enabled: true, Note: "held by Output 1"), store.First(c => c.Pin == 6));

        // Current pin is always included, even outside valid mask, and stays enabled in Claim mode.
        var odd = PinOwnership.BuildChoices(avail, snap, PinPickerMode.Claim, PinFunction.Mck, opts, current: 9);
        Assert.Contains(odd, c => c.Pin == 9);
        Assert.True(PinOwnership.BuildChoices(avail, snap, PinPickerMode.Claim, PinFunction.Mck, opts, current: 6)
            .First(c => c.Pin == 6).Enabled);

        // Extra free pins (e.g. shareable button pins) are enabled.
        var shared = PinOwnership.BuildChoices(avail, snap, PinPickerMode.Claim, PinFunction.ControlSurface, opts,
            current: 5, extraFree: Bits(6));
        Assert.True(shared.First(c => c.Pin == 6).Enabled);
    }

    [Fact]
    public void ChoicesForOneGroupAndRole()
    {
        var uart = new PinAvailability(0, PinAvailFlags.None, 1, new[]
        {
            new[] { new PinMaskPair(Bits(0, 12), Bits(0, 12)), new PinMaskPair(Bits(1, 13), Bits(1)) },
            new[] { new PinMaskPair(Bits(4, 8), Bits(4)), new PinMaskPair(Bits(5, 9), Bits(5, 9)) },
        });
        var opts = PinNamingOptions.Default;

        Assert.Equal(new byte[] { 1, 5, 9, 13 },
            PinOwnership.BuildChoices(uart, Snapshot(), PinPickerMode.Claim, PinFunction.UartCtrl, opts,
                role: 1, current: 1).Select(c => c.Pin));

        Assert.Equal(new byte[] { 4, 8 },
            PinOwnership.BuildChoices(uart, Snapshot(), PinPickerMode.Claim, PinFunction.UartCtrl, opts,
                role: 0, group: 1, current: null).Select(c => c.Pin));
    }

    [Fact]
    public void ClaimsForDisplayShowsBothHeldAndStoredPinsWithHeldFirst()
    {
        var snap = Snapshot(
            Claim(13, PinFunction.Mck, held: false),
            Claim(13, PinFunction.Output, 0, held: true));
        var rows = PinOwnership.ClaimsForDisplay(snap, 13, PinNamingOptions.Default);

        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].IsHeld);
        Assert.Equal("Output 1", rows[0].Name);
        Assert.False(rows[1].IsHeld);
        Assert.Equal("I2S MCK", rows[1].Name);
    }

    [Fact]
    public void UnavailableReasonMatchesSupportState()
    {
        Assert.Null(PinOwnership.UnavailableReason(PinMapSupport.Supported));
        Assert.Equal("Update the firmware to change pins", PinOwnership.UnavailableReason(PinMapSupport.Absent));
        Assert.Equal("Pin changes need an admin session on this DSPi Link hub",
            PinOwnership.UnavailableReason(PinMapSupport.Denied));
        Assert.Equal("The device did not report its pins; reconnect to try again",
            PinOwnership.UnavailableReason(PinMapSupport.Failed));
    }
}
