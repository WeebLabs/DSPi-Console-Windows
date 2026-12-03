using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Core.Tests.Transport;
using DSPiConsole.Usb;

namespace DSPiConsole.Core.Tests;

public class InputBlockWireTests
{
    private static byte[] MakeBulkImage(byte formatVersion)
    {
        var b = new byte[BulkParamsParser.PacketSizeV32];
        b[0] = formatVersion;
        b[1] = 1; // RP2350
        b[2] = 17;
        b[3] = 9;
        b[4] = 8;
        b[5] = 12;
        BitConverter.GetBytes((ushort)b.Length).CopyTo(b, 6);
        return b;
    }

    [Fact]
    public void BulkParamsV34DecodesSpdifCountAndInputEnableMask()
    {
        var b = MakeBulkImage(34);
        int cfg = BulkParamsParser.OffsetInputCfg;
        b[cfg + 11] = 3;                           // spdif_rx_count = 3
        b[cfg + 14] = 1 + (0x01 | 0x04);           // input_enable_p1: SPDIF + ADAT on, I2S off

        var p = BulkParamsParser.Parse(b)!;

        Assert.True(p.HasSpdifRxCount);
        Assert.Equal((byte)3, p.SpdifRxCount);
        Assert.True(p.HasInputEnableMask);
        Assert.True(p.SpdifRxEnabled);
        Assert.False(p.I2sInputEnabled);
        Assert.True(p.AdatInputEnabled);
    }

    [Fact]
    public void BulkParamsV34ZeroSentinelsLeaveCountsAndSwitchesAbsent()
    {
        var b = MakeBulkImage(34);
        int cfg = BulkParamsParser.OffsetInputCfg;
        b[cfg + 11] = 0; // absent
        b[cfg + 14] = 0; // absent

        var p = BulkParamsParser.Parse(b)!;

        Assert.False(p.HasSpdifRxCount);
        Assert.False(p.HasInputEnableMask);
    }

    [Fact]
    public void BulkParamsV32PreservesLegacySpdifExtMaskAndAdatEnable()
    {
        var b = MakeBulkImage(32);
        int cfg = BulkParamsParser.OffsetInputCfg;
        b[cfg + 11] = 1 + 0b101; // legacy spdif_rx_enabled_ext_p1
        b[cfg + 14] = 2;         // legacy adat_input_enabled_p1 (enabled)

        var p = BulkParamsParser.Parse(b)!;

        Assert.True(p.HasSpdifExtInputs);
        Assert.Equal((byte)0b101, p.SpdifRxEnabledExt);
        Assert.False(p.HasSpdifRxCount);
        Assert.False(p.HasInputEnableMask);
        Assert.True(p.AdatInputEnabled);
    }

    private static (DspDevice dev, DspDeviceTransportTests.FakeTransport tx) MakePagedDevice()
    {
        var tx = new DspDeviceTransportTests.FakeTransport
        {
            IsConnected = true,
            ProtocolState = ProtocolState.Paged(1, 0),
        };
        return (new DspDevice(tx), tx);
    }

    [Fact]
    public void DspDevice_GetSpdifInputConfig_DecodesLimitEnabledCountAndPins()
    {
        var (dev, tx) = MakePagedDevice();
        tx.OnIn = (req, _, _) => req == VC.INPUT.SPDIF_RX_CONFIG.Number
            ? (LinkStatus.Ok, new byte[] { 4, 1, 3, 5, 20, 21, 22 })
            : (LinkStatus.Error, Array.Empty<byte>());

        var cfg = dev.GetSpdifInputConfig();

        Assert.NotNull(cfg);
        Assert.Equal((byte)4, cfg.Value.limit);
        Assert.True(cfg.Value.enabled);
        Assert.Equal((byte)3, cfg.Value.count);
        Assert.Equal(new byte[] { 5, 20, 21, 22 }, cfg.Value.pins);
    }

    [Fact]
    public void DspDevice_GetSpdifInputConfig_ClampsShortThreeInputReply()
    {
        var (dev, tx) = MakePagedDevice();
        tx.OnIn = (req, _, _) => req == VC.INPUT.SPDIF_RX_CONFIG.Number
            ? (LinkStatus.Ok, new byte[] { 3, 0, 2, 5, 20, 21 })
            : (LinkStatus.Error, Array.Empty<byte>());

        var cfg = dev.GetSpdifInputConfig();

        Assert.NotNull(cfg);
        Assert.Equal((byte)3, cfg.Value.limit);
        Assert.False(cfg.Value.enabled);
        Assert.Equal((byte)2, cfg.Value.count);
        Assert.Equal(new byte[] { 5, 20, 21 }, cfg.Value.pins);
    }

    [Fact]
    public void DspDevice_SetSpdifRxEnable_SendsUnaddressedOneByte()
    {
        var (dev, tx) = MakePagedDevice();
        tx.OnOut = (_, _, _, _) => LinkStatus.Ok;

        Assert.Equal(PinConfigResult.Success, dev.SetSpdifRxEnable(true));
        Assert.Equal(PinConfigResult.Success, dev.SetSpdifRxEnable(false));

        Assert.Collection(tx.Outs,
            o =>
            {
                Assert.Equal(VC.INPUT.SPDIF_RX_ENABLE.Number, o.Request);
                Assert.Equal((ushort)0, o.Value);
                Assert.Equal(new byte[] { 1 }, o.Data);
            },
            o =>
            {
                Assert.Equal(VC.INPUT.SPDIF_RX_ENABLE.Number, o.Request);
                Assert.Equal((ushort)0, o.Value);
                Assert.Equal(new byte[] { 0 }, o.Data);
            });
    }

    [Fact]
    public void DspDevice_SetSpdifRxCount_SendsClampedCount()
    {
        var (dev, tx) = MakePagedDevice();
        tx.OnOut = (_, _, _, _) => LinkStatus.Ok;

        Assert.Equal(PinConfigResult.Success, dev.SetSpdifRxCount(3));
        Assert.Single(tx.Outs);
        Assert.Equal(VC.INPUT.SPDIF_RX_COUNT.Number, tx.Outs[0].Request);
        Assert.Equal((ushort)0, tx.Outs[0].Value);
        Assert.Equal(new byte[] { 3 }, tx.Outs[0].Data);
    }

    [Fact]
    public void DspDevice_SetAndGetI2sRxEnable_RoundTripsOneByte()
    {
        var (dev, tx) = MakePagedDevice();
        tx.OnOut = (_, _, _, _) => LinkStatus.Ok;
        tx.OnIn = (req, _, _) => req == VC.INPUT.I2S_RX_ENABLE.Number
            ? (LinkStatus.Ok, new byte[] { 1 })
            : (LinkStatus.Error, Array.Empty<byte>());

        Assert.Equal(PinConfigResult.Success, dev.SetI2sRxEnable(true));
        Assert.Single(tx.Outs);
        Assert.Equal(VC.INPUT.I2S_RX_ENABLE.Number, tx.Outs[0].Request);
        Assert.Equal(new byte[] { 1 }, tx.Outs[0].Data);
        Assert.True(dev.GetI2sRxEnable());
    }

    [Fact]
    public void AdatDetail_ShowsNoPinAssignedWhenUnsetSentinel()
    {
        Assert.Equal("Lightpipe, no pin assigned", InputSourceFormatting.AdatDetail(InputSourceFormatting.AdatInputPinUnset));
        Assert.Equal("Lightpipe on GPIO 14", InputSourceFormatting.AdatDetail(14));
    }

    [Fact]
    public void IsSelectable_RespectsInputBlockSwitchesAndCounts()
    {
        // USB is always selectable.
        Assert.True(InputSourceFormatting.IsSelectable(0, false, 1, true, false, true, false, 0xFF));

        // S/PDIF 1..4 gated by spdifEnabled && idx < spdifCount.
        Assert.False(InputSourceFormatting.IsSelectable(1, spdifEnabled: false, spdifCount: 4, true, true, true, true, 14));
        Assert.True(InputSourceFormatting.IsSelectable(1, spdifEnabled: true, spdifCount: 2, false, false, false, false, 0xFF));
        Assert.True(InputSourceFormatting.IsSelectable(4, spdifEnabled: true, spdifCount: 2, false, false, false, false, 0xFF));
        Assert.False(InputSourceFormatting.IsSelectable(5, spdifEnabled: true, spdifCount: 2, false, false, false, false, 0xFF));

        // I2S gated by i2sSupported && i2sEnabled.
        Assert.False(InputSourceFormatting.IsSelectable(2, true, 1, i2sSupported: true, i2sEnabled: false, false, false, 0xFF));
        Assert.True(InputSourceFormatting.IsSelectable(2, true, 1, i2sSupported: true, i2sEnabled: true, false, false, 0xFF));

        // ADAT gated by adatSupported && adatEnabled && pin != 0xFF.
        Assert.False(InputSourceFormatting.IsSelectable(3, true, 1, false, false, adatSupported: true, adatEnabled: true, adatPin: 0xFF));
        Assert.False(InputSourceFormatting.IsSelectable(3, true, 1, false, false, adatSupported: true, adatEnabled: false, adatPin: 14));
        Assert.True(InputSourceFormatting.IsSelectable(3, true, 1, false, false, adatSupported: true, adatEnabled: true, adatPin: 14));
    }
}
