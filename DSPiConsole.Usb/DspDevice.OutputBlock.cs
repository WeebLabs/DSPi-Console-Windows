using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Usb;

/// <summary>The main output switch and count (OUTPUT.ENABLE, RP2350 builds, and
/// OUTPUT.SLOT_COUNT). A SET is accepted at once and made a moment later; a GET
/// returns what runs now.</summary>
public partial class DspDevice
{
    public byte SetOutputsEnabled(bool on) =>
        Action(VC.OUTPUT.ENABLE, 0, (byte)(on ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    public byte SetOutputSlotCount(int count) =>
        Action(VC.OUTPUT.SLOT_COUNT, 0, (byte)count, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>What runs now; null when the device did not answer.</summary>
    public OutputBlock? GetOutputBlock(bool hasSwitch)
    {
        if (ControlTransferIn(VC.OUTPUT.SLOT_COUNT, 0, 1) is not { Length: >= 1 } count) return null;
        if (!hasSwitch) return new OutputBlock(true, count[0]);
        return ControlTransferIn(VC.OUTPUT.ENABLE, 0, 1) is { Length: >= 1 } on ? new OutputBlock(on[0] != 0, count[0]) : null;
    }
}
