using System.Text.Json;
using System.Text.Json.Nodes;
using DSPiConsole.Core.Models;
using DSPiConsole.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// PresetDocument serialization tests for Upmixer v2 (V35) and Stereo Spatializer (V36),
/// including backwards compatibility with v1 upmix blocks.
/// </summary>
public class PresetDocumentV36Tests
{
    private static PresetDocument Read(string json) =>
        JsonSerializer.Deserialize<PresetDocument>(json, PresetDocumentJson.ReadOptions)!;

    private static string Write(PresetDocument doc) =>
        JsonSerializer.Serialize(doc, PresetDocumentJson.WriteOptions);

    [Fact]
    public void UpmixV2AndSpatialRoundTrip()
    {
        var p0 = new UpmixProfile
        {
            Enabled = true,
            SrcA = 0,
            SrcB = 1,
            ActiveCounts = 0x03,
            BackOffsetMs = 3.5f,
            PresenceDb = -2.5f,
        };
        p0.Routes[UpmixLimits.GenC] = new UpmixRoute(0x0004, -3, true);

        var p1 = new UpmixProfile
        {
            Enabled = false,
            SrcA = 4,
            SrcB = 5,
            ActiveCounts = 0x0C,
            BackOffsetMs = 1.5f,
        };
        p1.Routes[UpmixLimits.GenSA] = new UpmixRoute(0x0010, 2, false);

        var spatial = new SpatialConfig
        {
            Enabled = true,
            Mode = SpatialMode.Xtc,
            PairMask = 0x03,
            SpanDeg = 22f,
            AttenDb = 6f,
            MidPct = 80f,
            TrimDb = -2.5f,
        };

        var block0 = PresetUpmixBlock.FromProfile(p0);
        block0.AdditionalProfiles = new List<PresetUpmixBlock> { PresetUpmixBlock.FromProfile(p1) };

        var doc = new PresetDocument
        {
            Upmix = block0,
            Spatial = PresetSpatialBlock.FromConfig(spatial),
        };

        var json = Write(doc);
        var root = JsonNode.Parse(json)!.AsObject();
        Assert.True(root.ContainsKey("spatial"));
        Assert.Superset(
            new HashSet<string> { "sourceA", "sourceB", "activeCounts", "backOffsetMs", "routes", "additionalProfiles" },
            root["upmix"]!.AsObject().Select(k => k.Key).ToHashSet());
        Assert.Superset(
            new HashSet<string> { "outputMask", "trimDb", "invert" },
            root["upmix"]!["routes"]![0]!.AsObject().Select(k => k.Key).ToHashSet());

        var back = Read(json);
        Assert.NotNull(back.Upmix);
        Assert.False(back.Upmix!.IsV1);
        Assert.Equal(p0, back.Upmix.ToProfile());
        Assert.Single(back.Upmix.AdditionalProfiles!);
        Assert.Equal(p1, back.Upmix.AdditionalProfiles![0].ToProfile());
        Assert.NotNull(back.Spatial);
        Assert.Equal(spatial, back.Spatial!.ToConfig());
    }

    [Fact]
    public void V1UpmixBlockDecodesWithIsV1True()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "upmix": {
            "enabled": true,
            "centerMode": 1,
            "surroundMode": 2,
            "strengthPct": 90,
            "presenceDb": 1.5
          }
        }
        """;

        var doc = Read(json);
        Assert.NotNull(doc.Upmix);
        Assert.True(doc.Upmix!.IsV1);
        var p = doc.Upmix.ToProfile();
        Assert.True(p.Enabled);
        Assert.Equal(90f, p.StrengthPct);
        Assert.Equal(1.5f, p.PresenceDb);
        Assert.Equal(0, p.RoutedMask);
    }

    [Fact]
    public void SpatialBlockClampsAndDefaultsSparseJson()
    {
        const string wild = """
        {
          "enabled": true,
          "mode": 1,
          "widthPct": 400,
          "spanDeg": 2,
          "trimDb": 6
        }
        """;
        var block = JsonSerializer.Deserialize<PresetSpatialBlock>(wild, PresetDocumentJson.ReadOptions)!;
        var cfg = block.ToConfig();
        Assert.True(cfg.Enabled);
        Assert.Equal(SpatialMode.Xtc, cfg.Mode);
        Assert.Equal(SpatialLimits.WidthMaxPct, cfg.WidthPct);
        Assert.Equal(SpatialLimits.SpanMinDeg, cfg.SpanDeg);
        Assert.Equal(SpatialLimits.TrimMaxDb, cfg.TrimDb);
        Assert.Equal(SpatialLimits.DefaultAttenDb, cfg.AttenDb);

        const string unknownMode = """{ "enabled": true, "mode": 7 }""";
        var u = JsonSerializer.Deserialize<PresetSpatialBlock>(unknownMode, PresetDocumentJson.ReadOptions)!.ToConfig();
        Assert.False(u.Enabled);
        Assert.Equal(SpatialMode.Width, u.Mode);
    }
}
