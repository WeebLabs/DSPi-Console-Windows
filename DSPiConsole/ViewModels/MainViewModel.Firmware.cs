using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Services;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The connected device's firmware version and how it compares with what this
/// Console expects (<see cref="AppInfo.ExpectedFirmware"/>). A mismatch is a
/// broken state rather than a nag: features are gated on the device's own
/// version, so the wrong firmware means controls that do nothing or are
/// missing. Wrong in either direction is reported, never guessed at.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Decoded from SYS.PLATFORM on connect, or from a legacy board's
    /// old GET_PLATFORM (such a board is never connected); null while there is
    /// no board or before the reply lands.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirmwareMatch))]
    private FirmwareVersion? _deviceFirmwareVersion;

    /// <summary>Null whenever too little is known to tell the user anything:
    /// disconnected, no reply yet, or the app's own version unreadable.</summary>
    public FirmwareMatch? FirmwareMatch
    {
        get
        {
            if (!IsBoardPresent || DeviceFirmwareVersion is not { } device || AppInfo.ExpectedFirmware is not { } expected)
                return null;
            int order = device.CompareTo(expected);
            return order == 0 ? Core.Models.FirmwareMatch.Match
                 : order < 0 ? Core.Models.FirmwareMatch.DeviceOlder
                 : Core.Models.FirmwareMatch.DeviceNewer;
        }
    }

    /// <summary>A board on firmware 1.1.6 or older is plugged in. It is never
    /// connected: only its version is known, and the updater can restart it.</summary>
    public bool HasLegacyBoard => _device.IsLegacyBoard;

    /// <summary>A board on a paged protocol newer than this Console speaks is
    /// plugged in. Nothing is sent to it; a newer Console is the fix.</summary>
    public bool HasUnsupportedBoard => _device.IsUnsupportedBoard;

    /// <summary>A board the updater can work with: connected, or legacy.</summary>
    public bool IsBoardPresent => IsDeviceConnected || HasLegacyBoard;

    /// <summary>The updater may restart the board into its bootloader: a
    /// connected or legacy board on this computer's USB.</summary>
    public bool CanEnterBootloader => _device.CanEnterBootloader;

    partial void OnIsDeviceConnectedChanged(bool value)
    {
        if (!value)
        {
            DeviceFirmwareVersion = _device.LegacyFirmwareVersion;
            ResetDeviceGlobals();
        }
        OnPropertyChanged(nameof(IsBoardPresent));
        OnPropertyChanged(nameof(CanEnterBootloader));
        OnPropertyChanged(nameof(FirmwareMatch));
        // A connect sets the selection quietly, so its link is read here.
        OnDeviceLinkChanged();
    }

    /// <summary>The device found, or lost, a board it does not connect to.</summary>
    private void RefreshUnattachedBoard()
    {
        if (!IsDeviceConnected) DeviceFirmwareVersion = _device.LegacyFirmwareVersion;
        OnPropertyChanged(nameof(HasLegacyBoard));
        OnPropertyChanged(nameof(HasUnsupportedBoard));
        OnPropertyChanged(nameof(IsBoardPresent));
        OnPropertyChanged(nameof(CanEnterBootloader));
        OnPropertyChanged(nameof(FirmwareMatch));
    }
}
