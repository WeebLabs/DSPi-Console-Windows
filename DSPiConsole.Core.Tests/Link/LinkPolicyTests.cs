using System.Text;
using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests.Link;

/// <summary>The DSPi Link command authorization table (spec 6.3), keyed by
/// paged command ID and direction since spec 1.3. The coverage test checks it
/// against the firmware's command registry this app is generated from, so a
/// command added to the firmware without a class fails here.</summary>
public class LinkPolicyTests
{
    private static LinkPolicy Policy => LinkPolicy.Embedded ?? throw new InvalidOperationException("commands.json is not embedded");

    [Fact]
    public void TheEmbeddedTableLoads()
    {
        var policy = Policy;
        Assert.Equal("1.3", policy.SpecVersion);
        Assert.NotEmpty(policy.Generated);
        Assert.True(policy.Entries.Count > 250, "the table should cover the whole vendor surface");

        var seen = new HashSet<ushort>();
        foreach (var entry in policy.Entries)
        {
            Assert.True(seen.Add(entry.Id), $"{entry.Name}: duplicate id 0x{entry.Id:X4}");
            Assert.NotEmpty(entry.Name);
            Assert.NotEmpty(entry.Classes);
            Assert.True((entry.Id >> 8) != 0, $"{entry.Name}: page 0 has no commands");
        }
    }

    [Fact]
    public void ParseRejectsDuplicateIds()
    {
        var json = """
            {"spec_version": "1.3", "generated": "x", "commands": [
              {"id": 2320, "name": "A", "classes": {"get": "read"}},
              {"id": 2320, "name": "B", "classes": {"get": "read"}}
            ]}
            """;
        Assert.ThrowsAny<Exception>(() => LinkPolicy.Parse(Encoding.UTF8.GetBytes(json)));
    }

    // ── Coverage ──

    /// <summary>Every command and direction the firmware registry lists has a
    /// row and a class for that direction, and the table names nothing the
    /// registry lacks.</summary>
    [Fact]
    public void EveryRegistryCommandIsInTheTable()
    {
        var missing = new List<string>();
        foreach (var info in VendorCommandRegistry.All)
        {
            var entry = Policy.Entry(info.Command.Id);
            string name = $"{info.PageName}.{info.Name} (0x{info.Command.Id:X4})";
            if (entry == null) { missing.Add(name); continue; }
            if (info.HasGet && !entry.Has(LinkDirection.Get)) missing.Add(name + " get");
            if (info.HasSet && !entry.Has(LinkDirection.Set)) missing.Add(name + " set");
        }
        Assert.True(missing.Count == 0, "registry commands absent from commands.json: " + string.Join(", ", missing));

        var known = VendorCommandRegistry.All.Select(i => i.Command.Id).ToHashSet();
        var stray = Policy.Entries.Where(e => !known.Contains(e.Id)).Select(e => $"{e.Name} (0x{e.Id:X4})").ToList();
        Assert.True(stray.Count == 0, "commands.json rows the registry lacks: " + string.Join(", ", stray));
    }

    // ── Classification ──

    [Fact]
    public void AnUnknownIdIsConfig()
    {
        Assert.Null(Policy.Entry(0x0000));
        Assert.Null(Policy.Entry(0x0050));   // a 1.1.6 opcode names nothing now
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(0x0050, LinkDirection.Get));
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(0x0000, LinkDirection.Set));
    }

    /// <summary>MEAS.LEVELS has no SET; an unexpected direction fails safe
    /// rather than inheriting the GET's class.</summary>
    [Fact]
    public void ADirectionTheTableDoesNotListIsConfig()
    {
        Assert.Equal(LinkCommandClass.Read, Policy.Classify(0x0910, LinkDirection.Get));
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(0x0910, LinkDirection.Set));
        Assert.False(Policy.IsAllowed(LinkRole.Control, 0x0910, LinkDirection.Set));
    }

    [Theory]
    [InlineData(0x0130, LinkDirection.Set, LinkCommandClass.Config)]  // SYS.ENTER_BOOTLOADER
    [InlineData(0x0124, LinkDirection.Set, LinkCommandClass.Control)] // SYS.DEVICE_NAME, like device.rename
    [InlineData(0x0124, LinkDirection.Get, LinkCommandClass.Read)]
    [InlineData(0x0240, LinkDirection.Get, LinkCommandClass.Read)]    // STORE.ALL_PARAMS
    [InlineData(0x0240, LinkDirection.Set, LinkCommandClass.Control)]
    [InlineData(0x0420, LinkDirection.Set, LinkCommandClass.Config)]  // OUTPUT.LATENCY: flash and restart
    [InlineData(0x0420, LinkDirection.Get, LinkCommandClass.Read)]
    [InlineData(0x0560, LinkDirection.Set, LinkCommandClass.Control)] // ROUTE.USER_VOLUME
    [InlineData(0x0610, LinkDirection.Set, LinkCommandClass.Control)] // FILTER.BAND
    [InlineData(0x0610, LinkDirection.Get, LinkCommandClass.Read)]
    [InlineData(0x0710, LinkDirection.Set, LinkCommandClass.Control)] // DYN.LIMITER_ENABLE
    [InlineData(0x0910, LinkDirection.Get, LinkCommandClass.Read)]    // MEAS.LEVELS
    // Numbers given to other commands since beta 3, or new since.
    [InlineData(0x0230, LinkDirection.Set, LinkCommandClass.Control)] // STORE.RESET_SOUND
    [InlineData(0x0231, LinkDirection.Set, LinkCommandClass.Config)]  // STORE.ERASE
    [InlineData(0x0220, LinkDirection.Set, LinkCommandClass.Config)]  // STORE.SAVE_POLICY
    [InlineData(0x0D49, LinkDirection.Get, LinkCommandClass.Read)]    // RADIO.WL_SOURCES
    [InlineData(0x0D49, LinkDirection.Set, LinkCommandClass.Config)]
    [InlineData(0x0D4B, LinkDirection.Set, LinkCommandClass.Config)]  // RADIO.VBAN_NAME
    public void SpotChecks(ushort id, LinkDirection direction, LinkCommandClass expected) =>
        Assert.Equal(expected, Policy.Classify(id, direction));

    /// <summary>Spec 6.3: every GET is a read in 1.1.7 (no write-as-read
    /// commands remain), and a SET is never read.</summary>
    [Fact]
    public void EveryGetIsReadAndNoSetIs()
    {
        foreach (var entry in Policy.Entries)
        {
            if (entry.Has(LinkDirection.Get))
                Assert.Equal(LinkCommandClass.Read, entry.ClassFor(LinkDirection.Get));
            if (entry.Has(LinkDirection.Set))
                Assert.NotEqual(LinkCommandClass.Read, entry.ClassFor(LinkDirection.Set));
        }
    }

    [Fact]
    public void ARowsClassesArePerDirection()
    {
        var policy = LinkPolicy.Parse(Encoding.UTF8.GetBytes("""
            {"spec_version": "1.3", "generated": "x", "commands": [
              {"id": 1808, "name": "DYN.LIMITER_ENABLE", "classes": {"set": "control", "get": "read"}},
              {"id": 2320, "name": "MEAS.LEVELS", "classes": {"get": "read"}}
            ]}
            """));
        Assert.Equal(LinkCommandClass.Read, policy.Classify(1808, LinkDirection.Get));
        Assert.Equal(LinkCommandClass.Control, policy.Classify(1808, LinkDirection.Set));
        Assert.Equal(LinkCommandClass.Config, policy.Classify(2320, LinkDirection.Set));
    }

    /// <summary>Every name is the registry's too, so a reused number never
    /// keeps the class its last command had.</summary>
    [Fact]
    public void NamesAreTheRegistrys()
    {
        foreach (var info in VendorCommandRegistry.All)
            Assert.Equal($"{info.PageName}.{info.Name}", Policy.Entry(info.Command.Id)?.Name);
    }

    // ── A bulk write is judged by its flags too (spec 6.3) ──

    private static LinkCmdRequest Bulk(ushort id, ushort offset, int length, byte flags, LinkDirection direction = LinkDirection.Set)
    {
        var payload = new byte[length];
        int at = id == 0x0241 ? 12 - offset : 12;   // only a chunk starts at its wValue
        if (at >= 0 && at < length) payload[at] = flags;
        return new LinkCmdRequest(1, 0, direction, (byte)id, offset, (ushort)((id & 0xFF00) | 2), 0, payload);
    }

    [Theory]
    [InlineData(0x0240, 0, 5692, 0x00, LinkCommandClass.Control)]
    [InlineData(0x0240, 0, 5692, 0x01, LinkCommandClass.Config)]
    [InlineData(0x0240, 0, 5692, 0x02, LinkCommandClass.Control)]    // another flag
    [InlineData(0x0240, 0, 12, 0x00, LinkCommandClass.Control)]      // too short to have flags; the device refuses it
    [InlineData(0x0240, 512, 5692, 0x01, LinkCommandClass.Config)]   // ALL_PARAMS has no offset
    [InlineData(0x0241, 0, 512, 0x01, LinkCommandClass.Config)]
    [InlineData(0x0241, 0, 512, 0x00, LinkCommandClass.Control)]
    [InlineData(0x0241, 12, 4, 0x01, LinkCommandClass.Config)]       // the chunk starts on the flags
    [InlineData(0x0241, 8, 4, 0x01, LinkCommandClass.Control)]       // and ends just before them
    [InlineData(0x0241, 13, 512, 0x01, LinkCommandClass.Control)]
    [InlineData(0x0241, 512, 512, 0x01, LinkCommandClass.Control)]
    [InlineData(0x0610, 0, 16, 0x01, LinkCommandClass.Control)]      // FILTER.BAND: not a bulk write
    public void ABulkWriteOfTheDevicePartIsConfig(ushort id, ushort offset, int length, byte flags, LinkCommandClass expected)
    {
        var request = Bulk(id, offset, length, flags);
        Assert.Equal(expected, Policy.Classify(request));
        Assert.Equal(expected == LinkCommandClass.Control, Policy.IsAllowed(LinkRole.Control, request));
        Assert.True(Policy.IsAllowed(LinkRole.Admin, request));
        Assert.False(Policy.IsAllowed(LinkRole.Viewer, request));
    }

    [Theory]
    [InlineData(0x0240)]
    [InlineData(0x0241)]
    public void ABulkReadIsARead(ushort id) =>
        Assert.Equal(LinkCommandClass.Read, Policy.Classify(Bulk(id, 0, 0, 0, LinkDirection.Get)));

    // ── Roles ──

    [Fact]
    public void RolePermissions()
    {
        Assert.False(Policy.IsAllowed(LinkRole.Viewer, 0x0610, LinkDirection.Set));
        Assert.True(Policy.IsAllowed(LinkRole.Viewer, 0x0610, LinkDirection.Get));
        Assert.True(Policy.IsAllowed(LinkRole.Control, 0x0610, LinkDirection.Set));
        Assert.False(Policy.IsAllowed(LinkRole.Control, 0x0130, LinkDirection.Set));

        foreach (var entry in Policy.Entries)
            foreach (var dir in new[] { LinkDirection.Get, LinkDirection.Set }.Where(entry.Has))
                Assert.True(Policy.IsAllowed(LinkRole.Admin, entry.Id, dir), entry.Name);
        // Even an unlisted id is admin-allowed, since unlisted means config.
        Assert.True(Policy.IsAllowed(LinkRole.Admin, 0x0000, LinkDirection.Set));
    }

    [Fact]
    public void DeniedLists()
    {
        var viewerDenied = Policy.Denied(LinkRole.Viewer);
        Assert.NotEmpty(viewerDenied);
        foreach (var (id, direction) in viewerDenied)
            Assert.NotEqual(LinkCommandClass.Read, Policy.Classify(id, direction));
        // Every GET is readable by a viewer, so a viewer is denied SETs only.
        Assert.All(viewerDenied, d => Assert.Equal(LinkDirection.Set, d.Direction));
        Assert.Contains((0x0610, LinkDirection.Set), viewerDenied.Select(d => ((int)d.Id, d.Direction)));

        Assert.Empty(Policy.Denied(LinkRole.Admin));

        var controlDenied = Policy.Denied(LinkRole.Control);
        foreach (var (id, direction) in controlDenied)
            Assert.Equal(LinkCommandClass.Config, Policy.Classify(id, direction));
        Assert.Contains(controlDenied, d => d.Id == 0x0130);
    }

    /// <summary>A hub with no table at all permits only admins.</summary>
    [Fact]
    public void TheEmptyTableFailsSafe()
    {
        Assert.False(LinkPolicy.Empty.IsAllowed(LinkRole.Control, 0x0610, LinkDirection.Set));
        Assert.False(LinkPolicy.Empty.IsAllowed(LinkRole.Viewer, 0x0910, LinkDirection.Get));
        Assert.True(LinkPolicy.Empty.IsAllowed(LinkRole.Admin, 0x0610, LinkDirection.Set));
    }
}
