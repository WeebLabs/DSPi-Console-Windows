using System.Text.Json;
using DSPiConsole.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// Files must move between the Windows and macOS Consoles. The fixture is the
/// macOS test suite's own shared-schema document (PresetDocumentTests.swift,
/// testWindowsWrittenDocumentDecodes), so both apps are pinned to one shape.
/// </summary>
public class PresetDocumentInteropTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static PresetDocument Read(string json) =>
        JsonSerializer.Deserialize<PresetDocument>(json, PresetDocumentJson.ReadOptions)!;

    [Fact]
    public void MacWrittenDocumentDecodes()
    {
        var doc = Read(Fixture("mac-shared-schema.dspipreset"));

        Assert.Equal("RP2350", doc.Meta.Platform);
        Assert.Equal(new byte[] { 6, 7, 8, 9, 10 }, doc.Io.OutputPins);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, doc.Io.OutputSlotTypes);
        Assert.Equal(new byte[] { 5, 20, 21 }, doc.Io.SpdifRxPins);
        Assert.Equal(new byte[] { 4, 16, 17, 18 }, doc.Io.I2sRxPins);
        Assert.Null(doc.Io.SpdifRxPin4);
        Assert.Equal(3, doc.Io.SpdifRxPinCount);
        Assert.Equal(3, doc.Channels.Count);
        Assert.Equal(34, doc.Channels[2].Crossover[0].Type);
    }

    [Fact]
    public void ByteArraysAreWrittenAsNumberArrays()
    {
        var doc = new PresetDocument();
        doc.Io.OutputPins = new byte[] { 6, 7, 8, 9, 10 };
        string json = JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);

        using var parsed = JsonDocument.Parse(json);
        var pins = parsed.RootElement.GetProperty("io").GetProperty("outputPins");
        Assert.Equal(JsonValueKind.Array, pins.ValueKind);
        Assert.Equal(new[] { 6, 7, 8, 9, 10 }, pins.EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public void SpdifPinArrayStaysThreeLongWithFourthPinSeparate()
    {
        var doc = new PresetDocument();
        doc.Io.SpdifRxPins = new byte[] { 5, 20, 21 };
        doc.Io.SpdifRxPin4 = 22;
        string json = JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);

        using var parsed = JsonDocument.Parse(json);
        var io = parsed.RootElement.GetProperty("io");
        Assert.Equal(3, io.GetProperty("spdifRxPins").GetArrayLength());
        Assert.Equal(22, io.GetProperty("spdifRxPin4").GetInt32());

        var back = Read(json);
        Assert.Equal(4, back.Io.SpdifRxPinCount);
        Assert.Equal(22, back.Io.SpdifRxPinAt(3));
    }

    /// <summary>Earlier Windows builds wrote byte arrays as base64 and four
    /// S/PDIF pins in one array. Those files must keep importing.</summary>
    [Fact]
    public void LegacyWindowsBase64DocumentStillReads()
    {
        string legacy = """
        {
          "schemaVersion": 1,
          "channels": [ { "channelId": 0, "name": "In", "eq": [], "crossover": [] } ],
          "io": {
            "outputPins": "BgcICQo=",
            "spdifRxPins": "BRQVFg==",
            "i2sRxPins": "BBAREg=="
          }
        }
        """;
        var doc = Read(legacy);
        Assert.Equal(new byte[] { 6, 7, 8, 9, 10 }, doc.Io.OutputPins);
        Assert.Equal(4, doc.Io.SpdifRxPinCount);
        Assert.Equal(22, doc.Io.SpdifRxPinAt(3));
        Assert.Equal(new byte[] { 4, 16, 17, 18 }, doc.Io.I2sRxPins);
    }

    [Fact]
    public void RoundTripPreservesIoBlock()
    {
        var doc = Read(Fixture("mac-shared-schema.dspipreset"));
        var again = Read(JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions));
        Assert.Equal(doc.Io.OutputPins, again.Io.OutputPins);
        Assert.Equal(doc.Io.SpdifRxPins, again.Io.SpdifRxPins);
        Assert.Equal(doc.Io.I2sRxPins, again.Io.I2sRxPins);
        Assert.Equal(doc.Io.SpdifEnabledExt, again.Io.SpdifEnabledExt);
    }

    [Fact]
    public void InputBlockMigrationFromOldDocument()
    {
        var io = new PresetIoBlock();
        Assert.True(io.ResolvedSpdifEnabled);
        Assert.Equal(1, io.ResolvedSpdifCount);

        io.SpdifEnabledExt = 0b001;
        Assert.Equal(2, io.ResolvedSpdifCount);
        io.SpdifEnabledExt = 0b010; // sparse: only input 3
        Assert.Equal(3, io.ResolvedSpdifCount);
        io.SpdifEnabledExt = 0b111;
        Assert.Equal(4, io.ResolvedSpdifCount);

        Assert.True(io.ResolvedI2sEnabled(2));  // INPUT_SOURCE_I2S
        Assert.False(io.ResolvedI2sEnabled(1)); // INPUT_SOURCE_SPDIF

        // Additive fields win over legacy migration.
        io.SpdifInputEnabled = false;
        io.SpdifInputCount = 2;
        io.I2sInputEnabled = false;
        Assert.False(io.ResolvedSpdifEnabled);
        Assert.Equal(2, io.ResolvedSpdifCount);
        Assert.False(io.ResolvedI2sEnabled(2));
    }

    [Fact]
    public void RoundTripPreservesInputBlockFields()
    {
        var doc = new PresetDocument();
        doc.Io.SpdifInputEnabled = false;
        doc.Io.SpdifInputCount = 3;
        doc.Io.I2sInputEnabled = true;

        string json = JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);
        using var parsed = JsonDocument.Parse(json);
        var ioJson = parsed.RootElement.GetProperty("io");
        Assert.False(ioJson.GetProperty("spdifInputEnabled").GetBoolean());
        Assert.Equal(3, ioJson.GetProperty("spdifInputCount").GetInt32());
        Assert.True(ioJson.GetProperty("i2sInputEnabled").GetBoolean());

        var back = Read(json);
        Assert.Equal(false, back.Io.SpdifInputEnabled);
        Assert.Equal(3, back.Io.SpdifInputCount);
        Assert.Equal(true, back.Io.I2sInputEnabled);
    }
}
