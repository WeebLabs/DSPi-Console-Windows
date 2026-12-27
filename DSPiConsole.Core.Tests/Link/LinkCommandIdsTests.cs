using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Core.Tests.Link;

/// <summary>Core can't see the generated registry, so the command IDs the hub
/// and the client treat specially are checked against it here.</summary>
public class LinkCommandIdsTests
{
    [Fact]
    public void TheNamesAreTheRegistrys()
    {
        Assert.Equal(
            new int[]
            {
                VC.SYS.DEVICE_NAME.Id,
                VC.STORE.ALL_PARAMS.Id,
                VC.STORE.ALL_PARAMS_CHUNK.Id,
                VC.OUTPUT.LATENCY.Id,
                VC.FX.SUBHARM_SOLO.Id,
                VC.CS.CAPS.Page,
                VC.CS.AUX_STATE.Id,
                VC.CS.AUX_LEVEL.Id,
            },
            new int[]
            {
                LinkCommandIds.SysDeviceName,
                LinkCommandIds.StoreAllParams,
                LinkCommandIds.StoreAllParamsChunk,
                LinkCommandIds.OutputLatency,
                LinkCommandIds.FxSubharmSolo,
                LinkCommandIds.CsPage,
                LinkCommandIds.CsAuxState,
                LinkCommandIds.CsAuxLevel,
            });
    }

    [Fact]
    public void BulkIsWhatTheRegistryFlagsBulk() =>
        Assert.Equal(VendorCommandRegistry.All.Where(i => i.Flags.HasFlag(VendorCommandFlags.Bulk)).Select(i => i.Command.Id).Order(),
                     LinkCommandIds.Bulk.Order());

    /// <summary>The Mac's rule, which reads the flags: none of the commands the
    /// pages cover may carry one that forbids merging.</summary>
    [Fact]
    public void OnlyPlainValueWritesCoalesce()
    {
        const VendorCommandFlags never = VendorCommandFlags.Bulk | VendorCommandFlags.Flash | VendorCommandFlags.Restart
            | VendorCommandFlags.Keepalive | VendorCommandFlags.UsbOnly | VendorCommandFlags.SetUsbOnly | VendorCommandFlags.WiredOnly;
        byte[] pages = { VC.ROUTE.PREAMP.Page, VC.FILTER.BAND.Page, VC.DYN.TONE_BASS.Page, VC.FX.TUBE_MIX.Page, VC.CS.CAPS.Page };
        foreach (var i in VendorCommandRegistry.All)
        {
            bool wanted = i.HasSet && (i.Flags & never) == 0
                && (pages.Contains(i.Command.Page) || i.Command == VC.LINK.CHANNEL_GAIN || i.Command == VC.LINK.CHANNEL_DELAY);
            if (i.HasSet) Assert.Equal(wanted, LinkCommandIds.CoalescesRepeats(LinkDirection.Set, i.Command.Id, 4));
            Assert.False(LinkCommandIds.CoalescesRepeats(LinkDirection.Set, i.Command.Id, 0));
            Assert.False(LinkCommandIds.CoalescesRepeats(LinkDirection.Get, i.Command.Id, 4));
        }
    }

    [Fact]
    public void SilentSetsAreTheOnesTheFirmwareNeverAnnounces()
    {
        var silent = VendorCommandRegistry.All.Where(i => i.HasSet && LinkCommandIds.IsSilentSet(i.Command.Id))
                                              .Select(i => i.Command).ToHashSet();
        Assert.Equal(new[] { VC.FX.SUBHARM_SOLO, VC.MEAS.RTA_RESET, VC.MEAS.RTA_START, VC.MEAS.RTA_STOP, VC.OUTPUT.LATENCY }.OrderBy(c => c.Id),
                     silent.Where(c => c.Page != VC.CS.CAPS.Page).OrderBy(c => c.Id));
        Assert.Contains(VC.CS.BINDING, silent);
        Assert.DoesNotContain(VC.CS.AUX_STATE, silent);
        Assert.DoesNotContain(VC.CS.AUX_LEVEL, silent);
    }
}
