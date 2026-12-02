using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;

namespace DSPiConsole.Core.Tests.Link;

/// <summary>The DSPi Link command authorization table (spec 6.3, 9.3 and 10
/// rule 7). Every command in <see cref="VendorCommandRegistry.All"/> must be
/// classified in <c>commands.json</c>. Ported from the macOS Console's LinkPolicyTests.</summary>
public class LinkPolicyTests
{
    private static LinkPolicy Policy => LinkPolicy.Embedded ?? throw new InvalidOperationException("commands.json is not embedded");

    [Fact]
    public void TheEmbeddedTableLoads()
    {
        var policy = Policy;
        Assert.NotEmpty(policy.SpecVersion);
        Assert.NotEmpty(policy.Generated);
        Assert.True(policy.Entries.Count > 200, "the table should cover the whole vendor surface");

        int previous = -1;
        foreach (var entry in policy.Entries)
        {
            Assert.True(entry.Id > previous, $"{entry.Name}: entries must be unique and sorted by id");
            previous = entry.Id;
            Assert.NotEmpty(entry.Classes);
            Assert.NotEmpty(entry.Name);
        }

        // Page 0 is legacy / platform requests and never listed in the 1.1.7 policy table.
        Assert.Null(policy.Entry(0x0001));
        Assert.Null(policy.Entry(0x0002));
        Assert.Null(policy.Entry(0x007F));
    }

    // ── Coverage ──

    [Fact]
    public void EveryVendorCommandIsInTheTable()
    {
        Assert.True(VendorCommandRegistry.All.Count > 200, "VendorCommandRegistry should list the whole vendor surface");
        var missing = VendorCommandRegistry.All
            .Where(info => Policy.Entry(info.Command.Id) == null)
            .Select(info => $"{info.QualifiedName} (0x{info.Command.Id:X4})")
            .ToList();
        Assert.True(missing.Count == 0, "VendorCommands absent from commands.json: " + string.Join(", ", missing));
    }

    // ── Classification ──

    [Fact]
    public void AnUnknownIdIsConfig()
    {
        Assert.Null(Policy.Entry(0x0000));
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(0x0000, LinkDirection.Set));
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(0x0000, LinkDirection.Get));
    }

    /// <summary>SYS.SYSTEM_STATUS is read on GET, but has no SET handler;
    /// an unexpected direction fails safe rather than inheriting the class.</summary>
    [Fact]
    public void ADirectionTheTableDoesNotListIsConfig()
    {
        Assert.Equal(LinkCommandClass.Read, Policy.Classify(VC.SYS.SYSTEM_STATUS.Id, LinkDirection.Get));
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(VC.SYS.SYSTEM_STATUS.Id, LinkDirection.Set));
    }

    [Theory]
    [InlineData(0x0130, LinkDirection.Set, LinkCommandClass.Config)]  // SYS.ENTER_BOOTLOADER
    [InlineData(0x0244, LinkDirection.Set, LinkCommandClass.Config)]  // STORE.FACTORY_RESET
    [InlineData(0x0550, LinkDirection.Set, LinkCommandClass.Control)] // ROUTE.MASTER_VOLUME
    [InlineData(0x0550, LinkDirection.Get, LinkCommandClass.Read)]    // ROUTE.MASTER_VOLUME
    [InlineData(0x0240, LinkDirection.Get, LinkCommandClass.Read)]    // STORE.ALL_PARAMS
    [InlineData(0x0240, LinkDirection.Set, LinkCommandClass.Control)] // STORE.ALL_PARAMS
    [InlineData(0x0610, LinkDirection.Set, LinkCommandClass.Control)] // FILTER.BAND
    [InlineData(0x0610, LinkDirection.Get, LinkCommandClass.Read)]    // FILTER.BAND
    [InlineData(0x0860, LinkDirection.Set, LinkCommandClass.Control)] // FX.TUBE_ENABLE
    [InlineData(0x0860, LinkDirection.Get, LinkCommandClass.Read)]    // FX.TUBE_ENABLE
    [InlineData(0x0124, LinkDirection.Set, LinkCommandClass.Control)] // SYS.DEVICE_NAME
    [InlineData(0x0124, LinkDirection.Get, LinkCommandClass.Read)]    // SYS.DEVICE_NAME
    public void SpotChecks(ushort id, LinkDirection direction, LinkCommandClass expected) =>
        Assert.Equal(expected, Policy.Classify(id, direction));

    /// <summary>Selecting a latency option writes flash and restarts the
    /// outputs, so it is config; reading it is open to viewers.</summary>
    [Fact]
    public void OutputLatencyIsClassedPerDirection()
    {
        Assert.Equal(LinkCommandClass.Config, Policy.Classify(VC.OUTPUT.LATENCY.Id, LinkDirection.Set));
        Assert.Equal(LinkCommandClass.Read, Policy.Classify(VC.OUTPUT.LATENCY.Id, LinkDirection.Get));
        Assert.False(Policy.IsAllowed(LinkRole.Control, VC.OUTPUT.LATENCY.Id, LinkDirection.Set));
        Assert.True(Policy.IsAllowed(LinkRole.Viewer, VC.OUTPUT.LATENCY.Id, LinkDirection.Get));
    }

    /// <summary>Every GET in 1.1.7 is read; every SET is control or config.</summary>
    [Fact]
    public void EveryGetIsReadAndEverySetIsNotRead()
    {
        foreach (var entry in Policy.Entries)
        {
            if (entry.Accepts(LinkDirection.Get))
                Assert.Equal(LinkCommandClass.Read, entry.ClassFor(LinkDirection.Get));
            if (entry.Accepts(LinkDirection.Set))
                Assert.NotEqual(LinkCommandClass.Read, entry.ClassFor(LinkDirection.Set));
        }
    }

    // ── Roles ──

    [Fact]
    public void RolePermissions()
    {
        Assert.False(Policy.IsAllowed(LinkRole.Viewer, VC.ROUTE.MASTER_VOLUME.Id, LinkDirection.Set));
        Assert.True(Policy.IsAllowed(LinkRole.Viewer, VC.ROUTE.MASTER_VOLUME.Id, LinkDirection.Get));
        Assert.True(Policy.IsAllowed(LinkRole.Control, VC.ROUTE.MASTER_VOLUME.Id, LinkDirection.Set));
        Assert.False(Policy.IsAllowed(LinkRole.Control, VC.SYS.ENTER_BOOTLOADER.Id, LinkDirection.Set));

        foreach (var entry in Policy.Entries)
            foreach (var dir in entry.Directions)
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

        var denied = viewerDenied.ToHashSet();
        foreach (var entry in Policy.Entries)
            foreach (var d in entry.Directions)
                if (entry.ClassFor(d) == LinkCommandClass.Read)
                    Assert.DoesNotContain((entry.Id, d), denied);

        Assert.Empty(Policy.Denied(LinkRole.Admin));

        var controlDenied = Policy.Denied(LinkRole.Control);
        foreach (var (id, direction) in controlDenied)
            Assert.Equal(LinkCommandClass.Config, Policy.Classify(id, direction));
        Assert.Contains(controlDenied, d => d.Id == VC.SYS.ENTER_BOOTLOADER.Id);
    }

    /// <summary>A hub with no table at all permits only admins.</summary>
    [Fact]
    public void TheEmptyTableFailsSafe()
    {
        Assert.False(LinkPolicy.Empty.IsAllowed(LinkRole.Control, VC.ROUTE.MASTER_VOLUME.Id, LinkDirection.Set));
        Assert.False(LinkPolicy.Empty.IsAllowed(LinkRole.Viewer, VC.SYS.SYSTEM_STATUS.Id, LinkDirection.Get));
        Assert.True(LinkPolicy.Empty.IsAllowed(LinkRole.Admin, VC.ROUTE.MASTER_VOLUME.Id, LinkDirection.Set));
    }
}
