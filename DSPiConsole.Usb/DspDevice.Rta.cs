using DSPiConsole.Core.Protocol;
using DSPiConsole.Core.Rta;

namespace DSPiConsole.Usb;

/// <summary>The spectrum analyser's vendor requests (VC.MEAS.RTA_*): plain
/// control transfers, so the engine in Core drives them through
/// <see cref="IRtaTransport"/>.</summary>
public partial class DspDevice : IRtaTransport
{
    public byte[]? RtaIn(VendorCommand command, ushort value, int length) => ControlTransferIn(command, value, length);

    public bool RtaOut(VendorCommand command, ushort value, byte[] data) => ControlTransferOut(command, value, data);
}
