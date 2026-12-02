using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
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
    /// <summary>Decoded from REQ_GET_PLATFORM on connect; null while
    /// disconnected or before the reply lands.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveFirmwareVersion), nameof(FirmwareMatch))]
    private FirmwareVersion? _deviceFirmwareVersion;

    /// <summary>Probed from a Legacy device (1.1.6 or older) over USB;
    /// populated while the board is unattached so the firmware banner and
    /// USB update flow can still run.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveFirmwareVersion), nameof(FirmwareMatch), nameof(CanEnterBootloader))]
    private FirmwareVersion? _legacyFirmwareVersion;

    /// <summary>The device's firmware version from either a Legacy probe or an
    /// active connected session.</summary>
    public FirmwareVersion? EffectiveFirmwareVersion =>
        LegacyFirmwareVersion ?? (IsDeviceConnected ? DeviceFirmwareVersion : null);

    /// <summary>True when the update flow can ask the selected local board to
    /// reboot into BOOTSEL (either connected or a local Legacy device).</summary>
    public bool CanEnterBootloader =>
        !_device.IsRemote && (IsDeviceConnected || LegacyFirmwareVersion != null);

    /// <summary>Null whenever too little is known to tell the user anything:
    /// disconnected, no reply yet, or the app's own version unreadable.</summary>
    public FirmwareMatch? FirmwareMatch
    {
        get
        {
            if (EffectiveFirmwareVersion is not { } device || AppInfo.ExpectedFirmware is not { } expected)
                return null;
            int order = device.CompareTo(expected);
            return order == 0 ? Core.Models.FirmwareMatch.Match
                 : order < 0 ? Core.Models.FirmwareMatch.DeviceOlder
                 : Core.Models.FirmwareMatch.DeviceNewer;
        }
    }

    internal void UpdateProtocolState(ProtocolState state)
    {
        LegacyFirmwareVersion = state.IsLegacy ? state.LegacyFirmware : null;
        OnPropertyChanged(nameof(CanEnterBootloader));
    }

    partial void OnIsDeviceConnectedChanged(bool value)
    {
        if (!value)
        {
            DeviceFirmwareVersion = null;
            ResetDeviceGlobals();
        }
        OnPropertyChanged(nameof(EffectiveFirmwareVersion));
        OnPropertyChanged(nameof(FirmwareMatch));
        OnPropertyChanged(nameof(CanEnterBootloader));
    }
}
