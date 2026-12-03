using System.Text.Json;
using DSPiConsole.Core.Protocol;

namespace DSPiConsole.Core.Tests.Protocol;

/// <summary>
/// The generated VendorCommands.g.cs must describe exactly what the vendored
/// registry (Protocol/dspi_commands.json) says. A hand edit, or a registry
/// refreshed without regenerating, fails here.
/// </summary>
public sealed class VendorCommandsTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Protocol", "dspi_commands.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root containing Protocol/dspi_commands.json.");
    }

    [Fact]
    public void CommandAddressing()
    {
        // Page travels in the wIndex high byte, command number in bRequest.
        Assert.Equal(0x01, VC.SYS.PROTOCOL_INFO.Page);
        Assert.Equal(0x10, VC.SYS.PROTOCOL_INFO.Number);
        Assert.Equal((ushort)0x0102, VC.SYS.PROTOCOL_INFO.UsbIndex);
        Assert.Equal((ushort)0x0521, VC.ROUTE.OUTPUT_GAIN.Id);
        Assert.Equal((ushort)0x0610, VC.FILTER.BAND.Id);
        Assert.Equal((ushort)0x0130, VC.SYS.ENTER_BOOTLOADER.Id);
        Assert.Equal("SYS.PROTOCOL_INFO", VC.SYS.PROTOCOL_INFO.ToString());
        Assert.Equal("0x0001", new VendorCommand(0x0001).ToString());
    }

    [Fact]
    public void RegistryLookup()
    {
        var probe = VendorCommandRegistry.Info(VC.SYS.PROTOCOL_INFO);
        Assert.NotNull(probe);
        Assert.Equal(VendorReplyLength.Fixed(16), probe.GetLength);
        Assert.False(probe.HasSet);

        var bulk = VendorCommandRegistry.Info(VC.STORE.ALL_PARAMS);
        Assert.NotNull(bulk);
        Assert.True(bulk.Flags.HasFlag(VendorCommandFlags.Bulk));
        Assert.Equal(VendorReplyLength.Fixed(6292), bulk.GetLength);

        var upmix = VendorCommandRegistry.Info(VC.FX.UPMIX_CONFIG);
        Assert.NotNull(upmix);
        Assert.Equal("PICO_RP2350", upmix.Build);

        Assert.Null(VendorCommandRegistry.Info(new VendorCommand(0x0001)));
    }

    [Fact]
    public void GeneratedTableMatchesRegistry()
    {
        var jsonPath = Path.Combine(FindRepoRoot(), "Protocol", "dspi_commands.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;

        var proto = root.GetProperty("protocol");
        Assert.Equal(VendorProtocolVersion.Major, proto.GetProperty("major").GetByte());
        Assert.Equal(VendorProtocolVersion.Minor, proto.GetProperty("minor").GetByte());

        var pages = root.GetProperty("pages");
        Assert.Equal(pages.GetArrayLength(), VendorCommandRegistry.Pages.Count);

        var expectedCommands = new List<(string PageName, JsonElement Command)>();
        for (int i = 0; i < pages.GetArrayLength(); i++)
        {
            var jsonPage = pages[i];
            var pageInfo = VendorCommandRegistry.Pages[i];
            Assert.Equal(jsonPage.GetProperty("page").GetByte(), pageInfo.Number);
            Assert.Equal(jsonPage.GetProperty("mnemonic").GetString(), pageInfo.Name);
            Assert.Equal(jsonPage.GetProperty("revision").GetInt32(), pageInfo.Revision);

            foreach (var cmd in jsonPage.GetProperty("commands").EnumerateArray())
                expectedCommands.Add((pageInfo.Name, cmd));
        }

        Assert.Equal(expectedCommands.Count, VendorCommandRegistry.All.Count);

        for (int i = 0; i < expectedCommands.Count; i++)
        {
            var (pageName, json) = expectedCommands[i];
            var info = VendorCommandRegistry.All[i];

            Assert.Equal(pageName, info.PageName);
            Assert.Equal(json.GetProperty("name").GetString(), info.Name);
            Assert.Equal(json.GetProperty("id").GetUInt16(), info.Command.Id);
            Assert.Equal(json.GetProperty("get").GetBoolean(), info.HasGet);
            Assert.Equal(json.GetProperty("set").GetBoolean(), info.HasSet);
            Assert.Equal(json.GetProperty("addr").GetString(), info.Address.ToWireName());
            Assert.Equal(json.GetProperty("set_min").GetInt32(), info.SetMin);
            Assert.Equal(json.GetProperty("set_max").GetInt32(), info.SetMax);

            var expectedBuild = json.GetProperty("build").ValueKind == JsonValueKind.Null
                ? null
                : json.GetProperty("build").GetString();
            Assert.Equal(expectedBuild, info.Build);

            var getLenEl = json.GetProperty("get_len");
            var expectedLength = getLenEl.ValueKind switch
            {
                JsonValueKind.Number => VendorReplyLength.Fixed(getLenEl.GetInt32()),
                JsonValueKind.String when getLenEl.GetString() == "var" => VendorReplyLength.Variable,
                _ => VendorReplyLength.None,
            };
            Assert.Equal(expectedLength, info.GetLength);

            var expectedFlags = VendorCommandFlags.None;
            foreach (var flagEl in json.GetProperty("flags").EnumerateArray())
            {
                var flagName = flagEl.GetString()!;
                Assert.True(
                    VendorCommandFlagsExtensions.TryParseWireName(flagName, out var flag),
                    $"{info.QualifiedName}: unknown flag {flagName}");
                expectedFlags |= flag;
            }
            Assert.Equal(expectedFlags, info.Flags);
        }
    }

    [Fact]
    public void GeneratedFileMatchesGeneratorOutput()
    {
        var repoRoot = FindRepoRoot();
        var jsonPath = Path.Combine(repoRoot, "Protocol", "dspi_commands.json");
        var generatedPath = Path.Combine(repoRoot, "DSPiConsole.Core", "Protocol", "VendorCommands.g.cs");

        var expected = Tools.VendorProtocol.VendorCommandGenerator.Generate(File.ReadAllText(jsonPath));
        var actual = File.ReadAllText(generatedPath).Replace("\r\n", "\n");

        Assert.Equal(expected, actual);
    }
}
