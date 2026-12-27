using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>Channel links (LINK page): channels that share chosen settings. The
/// device carries a write to one on to the others.</summary>
public partial class DspDevice
{
    public bool SetChannelLink(int index, ChannelLink link) =>
        ControlTransferOut(VC.LINK.ENTRY, (ushort)index, link.Encode());

    /// <summary>Copies one member's shared settings to the rest of its link.</summary>
    public bool MatchChannelLink(int index, int fromChannel) =>
        ControlTransferOut(VC.LINK.MATCH, (ushort)index, [(byte)fromChannel]);

    /// <summary>Moves one channel's trim or gain without its link, which sets a new
    /// difference. Refused where the link holds the value the same.</summary>
    public bool SetChannelGainAlone(int channel, float db) =>
        ControlTransferOut(VC.LINK.CHANNEL_GAIN, (ushort)channel, BitConverter.GetBytes(db));

    public bool SetOutputDelayAlone(int output, float ms) =>
        ControlTransferOut(VC.LINK.CHANNEL_DELAY, (ushort)output, BitConverter.GetBytes(ms));

    /// <summary>The device reported a parameter this app wrote itself (offset and
    /// size in the bulk image), so anything it reported about it before is older.</summary>
    public event Action<int, int>? OwnWriteEchoed;
}
