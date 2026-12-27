using System.Text.Json;
using DSPiConsole.Tools.VendorProtocol;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests;

/// <summary>
/// The generated vendor command table must match the firmware registry it was made
/// from, and the registry types must describe the paged protocol of firmware 1.1.7.
/// </summary>
public class VendorCommandsTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "VendorProtocol", name));

    [Fact]
    public void GeneratedFileMatchesTheRegistry()
    {
        string expected = VendorCommandGenerator.Generate(Fixture("dspi_commands.json"));
        string committed = Fixture("VendorCommands.g.cs.txt").Replace("\r\n", "\n");
        Assert.True(expected == committed,
            "VendorCommands.g.cs is out of date with dspi_commands.json: run dotnet run --project Tools/VendorProtocol");
    }

    [Fact]
    public void EveryRegistryCommandIsInTheTable()
    {
        using var doc = JsonDocument.Parse(Fixture("dspi_commands.json"));
        var ids = doc.RootElement.GetProperty("pages").EnumerateArray()
            .SelectMany(p => p.GetProperty("commands").EnumerateArray())
            .Select(c => (ushort)c.GetProperty("id").GetInt32())
            .ToList();

        Assert.Equal(ids.Count, VendorCommandRegistry.All.Count);
        foreach (var id in ids) Assert.NotNull(VendorCommandRegistry.Info(id));
    }

    [Fact]
    public void IdsCarryPageAndNumber()
    {
        foreach (var info in VendorCommandRegistry.All)
        {
            var page = VendorCommandRegistry.Pages.Single(p => p.Name == info.PageName);
            Assert.Equal(page.Number, info.Command.Page);
            Assert.InRange(info.Command.Number, (byte)0x10, (byte)0xFF);
            Assert.NotEqual(0, info.Command.Page);
        }
    }

    [Fact]
    public void ProbeCommandMatchesTheMigrationGuide()
    {
        // SETUP C1 10 00 00 02 01 10 00: bRequest 0x10, wIndex 0x0102, wLength 16.
        var probe = VC.SYS.PROTOCOL_INFO;
        Assert.Equal(0x0110, probe.Id);
        Assert.Equal(0x10, probe.Number);
        Assert.Equal(0x0102, probe.WIndex(2));

        var info = VendorCommandRegistry.Info(probe)!;
        Assert.True(info.HasGet);
        Assert.False(info.HasSet);
        Assert.Equal(16, info.GetLength.Bytes);
        Assert.Equal(1, VendorProtocolVersion.Major);
    }

    [Fact]
    public void NamesAndLookupsRoundTrip()
    {
        Assert.Equal("SYS.LAST_RESULT", VC.SYS.LAST_RESULT.ToString());
        Assert.Equal("STORE.ALL_PARAMS_CHUNK", VC.STORE.ALL_PARAMS_CHUNK.ToString());
        Assert.Equal("0x0100", new VendorCommand(0x0100).ToString());
        Assert.Null(VendorCommandRegistry.Info(new VendorCommand(0x0100)));
    }

    [Fact]
    public void RegistryCarriesTheFlagsTheTransportReliesOn()
    {
        var bulk = VendorCommandRegistry.Info(VC.STORE.ALL_PARAMS_CHUNK)!;
        Assert.True(bulk.Flags.HasFlag(VendorCommandFlags.UsbOnly));
        Assert.True(bulk.Flags.HasFlag(VendorCommandFlags.Bulk));
        Assert.Equal(VendorAddressKind.Offset, bulk.Address);

        // Firmware 908d029 leaves WIRED_ONLY on the bootloader entry alone.
        var boot = VendorCommandRegistry.Info(VC.SYS.ENTER_BOOTLOADER)!;
        Assert.True(boot.Flags.HasFlag(VendorCommandFlags.WiredOnly));
        // Built into the firmware, so a host only reads it.
        var country = VendorCommandRegistry.Info(VC.RADIO.WIFI_COUNTRY)!;
        Assert.True(country is { HasGet: true, HasSet: false });
        Assert.Equal("DSPI_RADIO", country.Build);
        Assert.True(VendorCommandRegistry.Info(VC.RADIO.WL_SOURCES)!.Flags.HasFlag(VendorCommandFlags.SetUsbOnly));

        var band = VendorCommandRegistry.Info(VC.FILTER.BAND)!;
        Assert.Equal(VendorAddressKind.ChannelBand, band.Address);
        Assert.Equal(16, band.GetLength.Bytes);
        Assert.Equal(16, band.SetMin);
        Assert.Equal(16, band.SetMax);
    }

    [Fact]
    public void RetiredCommandsAreGone()
    {
        // PDM_STATS (SYS 0x44) and the per-input S/PDIF enable (INPUT 0x23) were retired.
        Assert.Null(VendorCommandRegistry.Info(0x0144));
        Assert.Null(VendorCommandRegistry.Info(0x0323));
    }

    [Fact]
    public void GeneratorRefusesWhatItDoesNotKnow()
    {
        const string unknownAddress = """
            {"protocol":{"major":1,"minor":0},"pages":[{"page":1,"mnemonic":"SYS","revision":1,"commands":[
              {"cmd":16,"name":"X","id":272,"get":true,"set":false,"addr":"NEW_KIND","get_len":4,"set_min":0,"set_max":0,"flags":[],"build":null}]}]}
            """;
        Assert.Throws<InvalidDataException>(() => VendorCommandGenerator.Generate(unknownAddress));

        string badId = unknownAddress.Replace("NEW_KIND", "NONE").Replace("\"id\":272", "\"id\":273");
        Assert.Throws<InvalidDataException>(() => VendorCommandGenerator.Generate(badId));

        string unknownFlag = unknownAddress.Replace("NEW_KIND", "NONE").Replace("\"flags\":[]", "\"flags\":[\"SHINY\"]");
        Assert.Throws<InvalidDataException>(() => VendorCommandGenerator.Generate(unknownFlag));
    }
}
