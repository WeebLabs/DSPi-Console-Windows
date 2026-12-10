using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Usb;

/// <summary>
/// A board this Console finds but never connects to (plan D1): firmware 1.1.6
/// or older, which only answers the old GET_PLATFORM and ENTER_BOOTLOADER, or a
/// paged board at a protocol major this build doesn't speak. It stays out of
/// <see cref="DspDevice.IsConnected"/>, so nothing else is ever sent to it, but
/// its version reaches the firmware banner and the updater can restart it.
/// </summary>
public partial class DspDevice
{
    /// <summary>A board on firmware 1.1.6 or older is plugged in and selected.</summary>
    [ObservableProperty]
    private bool _isLegacyBoard;

    /// <summary>A paged board this Console is too old for is plugged in and selected.</summary>
    [ObservableProperty]
    private bool _isUnsupportedBoard;

    /// <summary>The legacy board's version, from its GET_PLATFORM reply. Null
    /// when there is no legacy board or its reply didn't decode.</summary>
    [ObservableProperty]
    private FirmwareVersion? _legacyFirmwareVersion;

    /// <summary>The updater may restart the board into its bootloader: a
    /// connected board or a legacy one, on this computer's USB. Raised with the
    /// legacy state; on a connect or disconnect, read it again on IsConnected.</summary>
    public bool CanEnterBootloader => !IsRemote && !IsOverWifi && (IsConnected || IsLegacyBoard);

    /// <summary>On a connect: true when the board is one not to attach.</summary>
    private bool NoteUnattachedBoard(DSPiDeviceInfo device)
    {
        var protocol = _transport.Protocol;
        if (protocol is not (VendorProtocolState.Legacy or VendorProtocolState.Unsupported)) return false;
        _selectedDeviceInfo = device;
        LegacyFirmwareVersion = protocol == VendorProtocolState.Legacy && _transport.LegacyPlatformReply is { } reply
            ? FirmwareVersion.FromPlatformReply(reply)?.Version
            : null;
        IsUnsupportedBoard = protocol == VendorProtocolState.Unsupported;
        IsLegacyBoard = protocol == VendorProtocolState.Legacy;
        ErrorMessage = protocol == VendorProtocolState.Legacy
            ? "This DSPi needs a firmware update"
            : "This DSPi needs a newer DSPi Console";
        OnPropertyChanged(nameof(CanEnterBootloader));
        return true;
    }

    private void ClearUnattachedBoard()
    {
        if (!IsLegacyBoard && !IsUnsupportedBoard && LegacyFirmwareVersion == null) return;
        IsLegacyBoard = false;
        IsUnsupportedBoard = false;
        LegacyFirmwareVersion = null;
        OnPropertyChanged(nameof(CanEnterBootloader));
    }

    /// <summary>
    /// Restart the board into its UF2 bootloader: SYS.ENTER_BOOTLOADER for a
    /// connected board, the old request for a legacy one. The board drops off
    /// the bus answering, so true means the request went, not that it took.
    /// Never over DSPi Link or Wi-Fi: the installer needs the UF2 drive here (N6).
    /// </summary>
    public bool EnterBootloaderMode()
    {
        if (IsRemote || IsOverWifi) return false;
        if (IsLegacyBoard) return _transport.EnterLegacyBootloader() == LinkStatus.Ok;
        if (!IsConnected) return false;
        // The lock ends with the device, which drops off the bus at once, so
        // it is never released here (spec 7.7); the disconnect clears it.
        if (!AcquireLock(LinkLockFlow.InstallingFirmware)) return false;
        return Set(VC.SYS.ENTER_BOOTLOADER) is not (LinkStatus.Unsupported or LinkStatus.NoDevice
            or LinkStatus.VcUnknown or LinkStatus.VcDirection or LinkStatus.VcLength);
    }
}
