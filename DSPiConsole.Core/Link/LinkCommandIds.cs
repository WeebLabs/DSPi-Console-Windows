using DSPiConsole.Core.Rta;

namespace DSPiConsole.Core.Link;

/// <summary>
/// The paged vendor commands the hub and the client treat specially, by command
/// ID ((page &lt;&lt; 8) | command). Core can't see the generated registry
/// (DSPiConsole.Usb's VC), so the names repeat the firmware's and
/// LinkCommandIdsTests checks each one against it: a later firmware may give a
/// retired number to another command.
/// </summary>
public static class LinkCommandIds
{
    public const ushort SysDeviceName = 0x0124;
    public const ushort StoreAllParams = 0x0240;
    public const ushort StoreAllParamsChunk = 0x0241;
    public const ushort OutputLatency = 0x0420;
    public const ushort FxSubharmSolo = 0x082B;
    public const byte RoutePage = 0x05, FilterPage = 0x06, DynPage = 0x07, FxPage = 0x08;
    public const ushort LinkChannelGain = 0x0E20, LinkChannelDelay = 0x0E21;
    /// <summary>The page of the control surfaces.</summary>
    public const byte CsPage = 0x0A;
    public const ushort CsAuxState = 0x0A60;
    public const ushort CsAuxLevel = 0x0A61;

    /// <summary>The commands the registry flags BULK, which take longer than
    /// any other.</summary>
    public static IReadOnlySet<ushort> Bulk { get; } =
        new HashSet<ushort> { StoreAllParams, StoreAllParamsChunk, RtaWire.BandsAll };

    /// <summary>
    /// Whether a SET only says "hold this value", so a newer one to the same
    /// address makes a waiting one pointless (spec 9.1.3): the pages of values
    /// and the LINK page's gain and delay, whose SETs none writes flash, moves a
    /// blob, restarts anything or is USB only (LinkCommandIdsTests checks the
    /// registry). One with no payload is an action. Everything else, such as
    /// a save or a pin, is always sent.
    /// </summary>
    public static bool CoalescesRepeats(LinkDirection direction, ushort id, int payloadLength) =>
        direction == LinkDirection.Set && payloadLength > 0
        && ((id >> 8) is RoutePage or FilterPage or DynPage or FxPage or CsPage || id is LinkChannelGain or LinkChannelDelay);

    /// <summary>Whether a SET of this command never sends a notification with a
    /// source, so its writer must not wait for one: the analyser's start, stop
    /// and reset, OUTPUT.LATENCY (commands.md 8.5), FX.SUBHARM_SOLO, which has
    /// no wire offset, and every control-surface SET but the aux state and
    /// level.</summary>
    public static bool IsSilentSet(ushort id) => id switch
    {
        RtaWire.Start or RtaWire.Stop or RtaWire.ResetAverages or OutputLatency or FxSubharmSolo => true,
        CsAuxState or CsAuxLevel => false,
        _ => id >> 8 == CsPage,
    };
}
