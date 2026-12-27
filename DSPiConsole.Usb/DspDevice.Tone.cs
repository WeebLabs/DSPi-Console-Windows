using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb;

/// <summary>Tone controls (VC.DYN.TONE_*).</summary>
public partial class DspDevice
{
    public bool SetToneEnabled(bool on) => ControlTransferOut(VC.DYN.TONE_ENABLE, 0, new[] { (byte)(on ? 1 : 0) });
    public bool SetToneMode(byte mode) => ControlTransferOut(VC.DYN.TONE_MODE, 0, new[] { mode });
    public bool SetToneBass(float db) => ControlTransferOut(VC.DYN.TONE_BASS, 0, BitConverter.GetBytes(db));
    public bool SetToneTreble(float db) => ControlTransferOut(VC.DYN.TONE_TREBLE, 0, BitConverter.GetBytes(db));
    public bool SetToneTilt(float db) => ControlTransferOut(VC.DYN.TONE_TILT, 0, BitConverter.GetBytes(db));
    /// <summary>Bit n runs the filters on output n.</summary>
    public bool SetToneMask(ushort mask) => ControlTransferOut(VC.DYN.TONE_MASK, 0, BitConverter.GetBytes(mask));

    public bool? GetToneEnabled() => ControlTransferIn(VC.DYN.TONE_ENABLE, 0, 1) is { Length: >= 1 } r ? r[0] != 0 : null;
    public byte? GetToneMode() => ControlTransferIn(VC.DYN.TONE_MODE, 0, 1) is { Length: >= 1 } r ? r[0] : null;
    public float? GetToneBass() => GetToneFloat(VC.DYN.TONE_BASS);
    public float? GetToneTreble() => GetToneFloat(VC.DYN.TONE_TREBLE);
    public float? GetToneTilt() => GetToneFloat(VC.DYN.TONE_TILT);
    public ushort? GetToneMask() => ControlTransferIn(VC.DYN.TONE_MASK, 0, 2) is { Length: >= 2 } r ? BitConverter.ToUInt16(r, 0) : null;

    private float? GetToneFloat(VendorCommand command) =>
        ControlTransferIn(command, 0, 4) is { Length: >= 4 } r ? BitConverter.ToSingle(r, 0) : null;
}
