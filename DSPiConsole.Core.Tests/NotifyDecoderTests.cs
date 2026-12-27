using System.Text;

namespace DSPiConsole.Core.Tests;

/// <summary>The Interrupt Monitor's packet decoder.</summary>
public class NotifyDecoderTests
{
    private static byte[] ParamChanged(int offset, byte source, params byte[] value)
    {
        var b = new byte[12 + value.Length];
        b[0] = 0x02; b[1] = 0x02; b[3] = 7;
        b[4] = (byte)offset; b[5] = (byte)(offset >> 8);
        b[6] = (byte)value.Length; b[7] = (byte)(value.Length >> 8);
        b[8] = source;
        value.CopyTo(b, 12);
        return b;
    }

    private static byte[] Float(float f) => BitConverter.GetBytes(f);

    [Fact]
    public void IdleAndV1MasterVolume()
    {
        Assert.Equal("IDLE", NotifyDecoder.Decode(new byte[] { 0 }));
        var v1 = new byte[8];
        v1[0] = 0x01;
        Float(-12.5f).CopyTo(v1, 4);
        Assert.Equal("v1.MasterVolume   -12.50 dB", NotifyDecoder.Decode(v1));
        Float(-130f).CopyTo(v1, 4);
        Assert.EndsWith("MUTE", NotifyDecoder.Decode(v1));
    }

    [Fact]
    public void ParamChangedNamesTheFieldAndSource()
    {
        string line = NotifyDecoder.Decode(ParamChanged(5524, 2, Float(-6f)));
        Assert.StartsWith("[  7] [BULK    ] master_volume.master_volume_db", line);
        Assert.EndsWith("-6.00 dB", line);
        Assert.StartsWith("[  7] [AUTO    ]", NotifyDecoder.Decode(ParamChanged(5524, 12, Float(-6f))));
    }

    [Theory]
    [InlineData(16, 1, "bypass.bypass")]
    [InlineData(20 + 8, 4, "loudness.intensity_pct")]
    [InlineData(656 + 15 * 4, 4, "delays.delay_ms[15]")]
    [InlineData(720 + 7 * 4, 4, "preamp.preamp_db[7]")]
    [InlineData(560 + 7 * 12 + 4, 4, "outputs[7].gain_db")]
    [InlineData(35, 1, "crossfeed.output_pair_mask")]
    [InlineData(4976 + 4, 4, "spatial.width_pct")]
    [InlineData(5008 + 80 + 40, 4, "upmix[1].decorr_pct")]
    [InlineData(5008 + 44, 1, "upmix[0].src_a")]
    [InlineData(4892 + 33, 1, "subharm.link_pairs")]
    [InlineData(4928 + 40, 4, "tube.trim_db")]
    [InlineData(5456 + 12, 4, "tone.tilt_db")]
    [InlineData(5476 + 7, 1, "wiring.output_pins[7]")]
    [InlineData(5476 + 29, 1, "wiring.i2s_clock_pin_mode")]
    [InlineData(5476 + 33, 1, "wiring.adat_input_clock_mode")]
    [InlineData(5476 + 42, 1, "wiring.output_pwm_levels[3]")]
    [InlineData(5476 + 35, 1, "wiring.output_pins_r[0]")]
    [InlineData(5556 + 2, 1, "lg_sound_sync.volume")]
    [InlineData(5572, 16, "dac_hw_mute")]
    [InlineData(5588 + 7 * 12 + 8, 4, "limiter[7].release_ms")]
    [InlineData(5684, 1, "decode.enabled")]
    [InlineData(5686, 1, "decode.dialnorm_mode")]
    public void FieldNamesAtV42Offsets(int offset, int size, string name)
    {
        var (n, _) = NotifyDecoder.Param(offset, size, new byte[size]);
        Assert.Equal(name, n);
    }

    [Fact]
    public void CrosspointAndBandRecords()
    {
        var cp = new byte[8];
        cp[0] = 1; cp[1] = 1;
        Float(-3f).CopyTo(cp, 4);
        // Input 7, output 7: the last of the 8 x 8 crosspoints.
        var (name, value) = NotifyDecoder.Param(48 + (7 * 8 + 7) * 8, 8, cp);
        Assert.Equal("crosspoints[7][7]", name);
        Assert.Equal("en=1 inv=1  -3.00 dB", value);

        var band = new byte[16];
        band[0] = 2;
        Float(1000f).CopyTo(band, 4);
        Float(0.71f).CopyTo(band, 8);
        Float(4f).CopyTo(band, 12);
        Assert.Equal("eq[15][11]", NotifyDecoder.Param(752 + (15 * 12 + 11) * 16, 16, band).Name);
        // Crossovers are indexed by output now: 8 outputs x 4 bands.
        var xo = NotifyDecoder.Param(3824 + (7 * 4 + 3) * 16, 16, band);
        Assert.Equal("crossover[7][3]", xo.Name);
        Assert.Equal("type=2  byp=0  f=1000.0 Hz  Q=0.71  g=+4.00 dB", xo.Value);
        Assert.Equal("crossover[0][1]", NotifyDecoder.Param(3824 + 16, 16, band).Name);
        // The old crossover block (channel 8 onwards) is now the channel names.
        Assert.StartsWith("offset=", NotifyDecoder.Param(3824 + 8 * 4 * 16 + 16, 16, band).Name);
    }

    [Fact]
    public void EnumValuesAreNamed()
    {
        Assert.Equal("2 (Off)", NotifyDecoder.Param(5009, 1, new byte[] { 2 }).Value);
        Assert.Equal("2 (Adaptive)", NotifyDecoder.Param(5010, 1, new byte[] { 2 }).Value);
        Assert.Equal("Group 3", NotifyDecoder.Param(5588 + 1, 1, new byte[] { 3 }).Value);
        Assert.Equal("Unlinked", NotifyDecoder.Param(5588 + 1, 1, new byte[] { 0 }).Value);
        Assert.Equal("+1.5 dB", NotifyDecoder.Param(5011, 1, new byte[] { 3 }).Value);
        Assert.Equal("2 (PWM)", NotifyDecoder.Param(5476 + 9, 1, new byte[] { 2 }).Value);
        Assert.Equal("unset", NotifyDecoder.Param(5476 + 24, 1, new byte[] { 0 }).Value);
        Assert.Equal("GPIO 0", NotifyDecoder.Param(5476 + 31, 1, new byte[] { 0 }).Value);
        Assert.Equal("unset", NotifyDecoder.Param(5476 + 31, 1, new byte[] { 0xFF }).Value);
        Assert.Equal("7 (Bluetooth)", NotifyDecoder.Param(5520, 1, new byte[] { 7 }).Value);
    }

    [Fact]
    public void ToneAndPresetRecall()
    {
        Assert.Equal("tone.mode", NotifyDecoder.Param(5457, 1, new byte[] { 2 }).Name);
        Assert.Equal("2 (Quad 34)", NotifyDecoder.Param(5457, 1, new byte[] { 2 }).Value);
        var (name, value) = NotifyDecoder.Param(5460, 4, Float(-6f));
        Assert.Equal("tone.bass_db", name);
        Assert.Equal("-6.000 dB", value);

        var recall = NotifyDecoder.Param(5472, 1, new byte[] { 0x0D });
        Assert.Equal("preset.recall", recall.Name);
        Assert.Equal("0x0D (input|master volume|own wiring)", recall.Value);
        Assert.Equal("0x00 (none)", NotifyDecoder.Param(5472, 1, new byte[] { 0 }).Value);
    }

    [Fact]
    public void LinkEntries()
    {
        var entry = new byte[24];
        entry[0] = 0x03; entry[2] = 0x05; entry[3] = 0x04; entry[4] = 0xFF; entry[5] = 0x0F;
        Encoding.ASCII.GetBytes("Front").CopyTo(entry, 8);
        var whole = NotifyDecoder.Param(5168 + 2 * 24, 24, entry);
        Assert.Equal("links[2]", whole.Name);
        Assert.Equal("ch=0x0003 set=EQ|GAIN keep=GAIN eq=0x0FFF \"Front\"", whole.Value);

        Assert.Equal(("links[11].settings", "EQ|XOVER"), NotifyDecoder.Param(5168 + 11 * 24 + 2, 1, new byte[] { 0x03 }));
        Assert.Equal("links[0].channels", NotifyDecoder.Param(5168, 2, new byte[] { 0x0C, 0 }).Name);
        Assert.Equal(("links[1].name", "\"Rear\""), NotifyDecoder.Param(5168 + 24 + 8, 16, Pad16("Rear")));
    }

    private static byte[] Pad16(string s)
    {
        var b = new byte[16];
        Encoding.ASCII.GetBytes(s).CopyTo(b, 0);
        return b;
    }

    [Fact]
    public void WiringFieldsAreNamedAndDecoded()
    {
        // input_blocks: bits 0-1 S/PDIF count less one, bit 2 S/PDIF on, bit 3 I2S on.
        var blocks = NotifyDecoder.Param(5476 + 25, 1, new byte[] { 0x0D });
        Assert.Equal("wiring.input_blocks", blocks.Name);
        Assert.Equal("0x0D (S/PDIF on x2, I2S on)", blocks.Value);
        Assert.Equal("0x00 (S/PDIF off x1, I2S off)", NotifyDecoder.Param(5476 + 25, 1, new byte[] { 0 }).Value);

        // output_block: bits 0-2 slot count, bit 7 main outputs switched off.
        var block = NotifyDecoder.Param(5476 + 43, 1, new byte[] { 0x83 });
        Assert.Equal("wiring.output_block", block.Name);
        Assert.Equal("0x83 (slots 3, main outputs off)", block.Value);
        Assert.Equal("0x04 (slots 4, main outputs on)", NotifyDecoder.Param(5476 + 43, 1, new byte[] { 4 }).Value);

        Assert.Equal("2 (48000 Hz)", NotifyDecoder.Param(5476 + 18, 1, new byte[] { 2 }).Value);
        Assert.Equal("1 (256x)", NotifyDecoder.Param(5476 + 15, 1, new byte[] { 1 }).Value);
        Assert.Equal("1 (split)", NotifyDecoder.Param(5476 + 29, 1, new byte[] { 1 }).Value);
        Assert.Equal("1 (slave)", NotifyDecoder.Param(5476 + 33, 1, new byte[] { 1 }).Value);
        // A wrong-sized write inside the record stays a hex dump.
        Assert.Equal(("wiring+0x0", "00 00"), NotifyDecoder.Param(5476, 2, new byte[2]));
        Assert.Equal("wiring", NotifyDecoder.Param(5476, 44, new byte[44]).Name);
    }

    [Fact]
    public void UpmixRoutesAndExtension()
    {
        var route = NotifyDecoder.Param(5008 + 80 + 52 + 4 * 3, 4, new byte[] { 0x03, 0x00, 0xFC, 0x01 });
        Assert.Equal("upmix[1].routes[SA]", route.Name);
        Assert.Equal("mask=0x0003 trim=-2.0 dB invert=1", route.Value);
        Assert.Equal("upmix[0].back_offset_ms", NotifyDecoder.Param(5008 + 48, 4, Float(1f)).Name);
    }

    [Fact]
    public void DecodeValuesArePlain()
    {
        Assert.Equal(("decode.enabled", "1 (true)"), NotifyDecoder.Param(5684, 1, new byte[] { 1 }));
        Assert.Equal(("decode.drc_mode", "2"), NotifyDecoder.Param(5685, 1, new byte[] { 2 }));
        Assert.Equal(("decode.dialnorm_mode", "0"), NotifyDecoder.Param(5686, 1, new byte[] { 0 }));
    }

    [Fact]
    public void DiscreteEvents()
    {
        Assert.Equal("[  4] v2.SiggenState                 RUN reason=HOST type=3 ch=-",
            NotifyDecoder.Decode(new byte[] { 2, 0x07, 0, 4, 2, 1, 3, 0xFF }));
        Assert.Equal("[  1] v2.I2sSlaveState              LOCKED rate=48000",
            NotifyDecoder.Decode(new byte[] { 2, 0x09, 0, 1, 3, 0x80, 0xBB, 0, 0 }));
        Assert.Equal("[  1] v2.AdatInputState             SYNCING rate=44100 mode=slave",
            NotifyDecoder.Decode(new byte[] { 2, 0x0B, 0, 1, 2, 0x44, 0xAC, 0, 0, 1 }));
        Assert.Equal("[  9] v2.CsAux                      slot=1 state=2 level=50.0% src=GPIO",
            NotifyDecoder.Decode(new byte[] { 2, 0x0C, 0, 9, 1, 2, 0x00, 0x32, 5 }));
        Assert.Equal("[  3] v2.IrLearn                    DONE NEC code=0x00FF10EF",
            NotifyDecoder.Decode(new byte[] { 2, 0x0A, 0, 3, 2, 1, 0, 0, 0xEF, 0x10, 0xFF, 0x00 }));
        Assert.Equal("[  3] v2.InputFormat                 channels=8",
            NotifyDecoder.Decode(new byte[] { 2, 0x05, 0, 3, 8, 0, 0, 0 }));
        Assert.Equal("UART", NotifyDecoder.SourceName(8));
        Assert.Equal("AUTO", NotifyDecoder.SourceName(12));
        Assert.Equal("[  2] v2.PresetLoaded                slot=5",
            NotifyDecoder.Decode(new byte[] { 2, 0x04, 0, 2, 5, 0, 0, 0 }));
    }

    [Fact]
    public void FirmwareOneOneSevenEvents()
    {
        Assert.Equal("[  5] v2.SpdifFormat                format=1 data_type=2 muted=1 flags=0x04",
            NotifyDecoder.Decode(new byte[] { 2, 0x0E, 0, 5, 1, 2, 1, 4 }));
        Assert.Equal("[  6] v2.PinMapChanged              generation=258",
            NotifyDecoder.Decode(new byte[] { 2, 0x11, 0, 6, 0x02, 0x01, 0, 0 }));
        string bt = NotifyDecoder.Decode(new byte[] { 2, 0x13, 0, 7, 1, 0, 0, 0xFF });
        Assert.StartsWith("[  7] v2.BtState", bt);
        Assert.EndsWith("link=0x01 play=0 moved=0x00 return=-", bt);
        Assert.StartsWith("[  8] v2?evt=0x30", NotifyDecoder.Decode(new byte[] { 2, 0x30, 0, 8, 0, 0, 0, 0 }));
        Assert.Equal("UDP", NotifyDecoder.SourceName(10));
        Assert.Equal("BLE", NotifyDecoder.SourceName(11));
    }

    [Fact]
    public void FirmwareOneOneSevenWirelessAndStateEvents()
    {
        Assert.Contains("flags=0x0409 (SOUND|SILENCE|OWN_WIRING) wait=silence last=0 (ok)",
            NotifyDecoder.Decode(new byte[] { 2, 0x18, 0, 5, 0x09, 0x04, 0xFF, 0 }));
        Assert.Contains("flags=0x0020 (WRITE_FAILED) wait=3s last=4 (write failed)",
            NotifyDecoder.Decode(new byte[] { 2, 0x18, 0, 5, 0x20, 0x00, 3, 4 }));
        Assert.Contains("flags=0x0000 (none)", NotifyDecoder.Decode(new byte[] { 2, 0x18, 0, 5, 0, 0, 0, 0 }));
        Assert.Contains("valid=0x0183 (USB|SPDIF|Bluetooth|AirPlay) selectable=0x0003 (USB|SPDIF)",
            NotifyDecoder.Decode(new byte[] { 2, 0x16, 0, 6, 0x83, 0x01, 0x03, 0x00 }));
        Assert.Contains("automation=3 STARTED event=4", NotifyDecoder.Decode(new byte[] { 2, 0x17, 0, 2, 3, 1, 4, 0 }));
        Assert.Contains("automation=1 MANUAL_REFUSED event=-", NotifyDecoder.Decode(new byte[] { 2, 0x17, 0, 2, 1, 5, 0xFF, 0 }));
        Assert.Contains("aac=on configured=AAC", NotifyDecoder.Decode(new byte[] { 2, 0x15, 0, 1, 1, 1, 0, 0 }));
        Assert.Contains("aac=off configured=none", NotifyDecoder.Decode(new byte[] { 2, 0x15, 0, 1, 0, 0xFF, 0, 0 }));
        Assert.Contains("subsystem=Wi-Fi state=2 reason=0", NotifyDecoder.Decode(new byte[] { 2, 0x12, 0, 1, 0, 2, 0, 0 }));
        Assert.Contains("text_changes=9", NotifyDecoder.Decode(new byte[] { 2, 0x14, 0, 1, 9, 0, 0, 0 }));
        Assert.Contains("return=Bluetooth", NotifyDecoder.Decode(new byte[] { 2, 0x13, 0, 1, 0, 0, 0, 7 }));
    }

    [Theory]
    [InlineData(0x12)]
    [InlineData(0x13)]
    [InlineData(0x14)]
    [InlineData(0x15)]
    [InlineData(0x16)]
    [InlineData(0x17)]
    [InlineData(0x18)]
    public void ShortPacketsOfNewEventsAreReportedNotThrown(int evt)
    {
        string line = NotifyDecoder.Decode(new byte[] { 2, (byte)evt, 0, 1, 0, 0 });
        Assert.Contains("(short: 6 bytes)", line);
    }

    [Fact]
    public void UnknownOffsetFallsBackToHex()
    {
        var (name, value) = NotifyDecoder.Param(6200, 2, new byte[] { 0xAB, 0x01 });
        Assert.Equal("offset=0x1838 size=2", name);
        Assert.Equal("AB 01", value);
    }
}
