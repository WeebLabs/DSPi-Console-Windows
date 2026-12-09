using DSPiConsole.Core.Rta;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>The spectrum analyser's commands (MEAS page): plain GETs and
/// SETs, so the engine in Core drives them through
/// <see cref="IRtaTransport"/> by command ID.</summary>
public partial class DspDevice : IRtaTransport
{
    public byte[]? RtaGet(ushort command, ushort value, int length) => ControlTransferIn(new VendorCommand(command), value, length);

    public bool RtaSet(ushort command, ushort value, byte[] data) => ControlTransferOut(new VendorCommand(command), value, data);
}
