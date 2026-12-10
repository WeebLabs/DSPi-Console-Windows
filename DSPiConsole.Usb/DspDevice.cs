using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;

namespace DSPiConsole.Usb;

/// <summary>
/// Input source enum (V7+ firmware).
/// </summary>
public enum InputSource : byte
{
    Usb = 0,
    Spdif = 1,
    I2s = 2,
    Adat = 3,     // 8-channel ADAT optical input (RP2350, V24+)
    Spdif2 = 4,
    Spdif3 = 5,
    Spdif4 = 6,   // Fourth optional S/PDIF input (wire V28+)
    Bluetooth = 7 // The Bluetooth sink, radio builds only (firmware 1.1.7); stereo
}

/// <summary>
/// S/PDIF receiver state machine (V7+).
/// </summary>
public enum SpdifInputState : byte
{
    Inactive = 0,
    Acquiring = 1,
    Locked = 2,
    Relocking = 3
}

/// <summary>
/// Origin tag attached to every PARAM_CHANGED / BULK_INVALIDATED notification
/// the device pushes via the bulk IN endpoint. Lets the host suppress its own
/// echoes (e.g., ignore a host-set master volume notification because the UI
/// already moved the slider).
/// </summary>
/// <summary>Event 0x0E's four state bytes.</summary>
public readonly record struct SpdifFormatNotification(byte Format, byte DataType, bool Muted, byte Flags);

public enum ParamSource : byte
{
    Unknown  = 0,
    HostSet  = 1,  // host EP0 SET (vendor REQ_SET_*)
    BulkSet  = 2,  // STORE.ALL_PARAMS SET
    Preset   = 3,  // preset load
    Factory  = 4,  // factory reset
    Gpio     = 5,  // hardware control (knobs, encoders)
    Internal = 6,  // firmware-initiated (clamp, recalc)
    Uac1     = 7,  // UAC1 Feature Unit SET_CUR (OS volume slider, mute key)
    Uart     = 8,  // vendor command over the UART control interface
    I2c      = 9,  // vendor command over the I2C target control interface
    Udp      = 10, // Wi-Fi control transport (radio builds)
    Ble      = 11  // Bluetooth LE control transport (radio builds)
}

/// <summary>A source rename the device stored (NOTIFY_EVT_INPUT_SOURCE_NAME 0x0F):
/// the source ID, its stored name (empty when cleared) and who set it.</summary>
public readonly record struct InputSourceNameNotification(int SourceId, string Name, ParamSource Source, ushort Origin = 0);

/// <summary>A board rename the device stored (NOTIFY_EVT_DEVICE_NAME 0x10).</summary>
public readonly record struct DeviceNameNotification(string Name, ParamSource Source, ushort Origin = 0);

/// <summary>An analyser configuration the device applied (NOTIFY_EVT_RTA_CONFIG
/// 0x0D): the 12-byte RtaConfig as applied, and who pushed it. Sent once per
/// applied REQ_RTA_SET_CONFIG, changed or not.</summary>
public readonly record struct RtaConfigNotification(byte[] Config, ParamSource Source, ushort Origin = 0);

/// <summary>An aux output's live state (NOTIFY_EVT_CS_AUX): its slot, on/off,
/// and level as 8.8 percent (0 on an on/off output).</summary>
public readonly record struct CsAuxNotification(byte Slot, bool On, ushort LevelQ8);

/// <summary>
/// A device-pushed channel name change. Decoded from a v2 PARAM_CHANGED packet
/// targeting WireBulkParams.channel_names.names[ChannelIndex].
/// </summary>
public readonly struct ChannelNameNotification
{
    public int ChannelIndex { get; init; }
    public string Name { get; init; }
    public ParamSource Source { get; init; }
    /// <summary>The session the change is attributed to; 0 when unattributed.</summary>
    public ushort Origin { get; init; }
}

/// <summary>
/// A device-pushed EQ band parameter change. Decoded from a v2 PARAM_CHANGED
/// packet targeting WireBulkParams.eq[Channel][Band] (16-byte WireBandParams).
/// Fired for any origin — GPIO knob turns, preset loads, factory resets, other
/// hosts' EP0 writes. Subscribers should suppress <see cref="ParamSource.HostSet"/>
/// to skip echoes of their own writes.
/// </summary>
public readonly struct BandParamNotification
{
    public int Channel { get; init; }
    public int Band { get; init; }
    public FilterParams Params { get; init; }
    public ParamSource Source { get; init; }
    /// <summary>The session the change is attributed to; 0 when unattributed.</summary>
    public ushort Origin { get; init; }
}

/// <summary>
/// A device-pushed user-volume change. Decoded from a v2 PARAM_CHANGED packet
/// targeting WireBulkParams.user_volume.user_volume_db (4-byte float dB).
/// Fired for any origin: <see cref="ParamSource.HostSet"/> for echoes of our
/// own REQ_SET_USER_VOLUME writes, <see cref="ParamSource.Unknown"/> when the
/// UAC1 class driver mirrors a system-tray / hardware-key volume change into
/// audio_state.volume, and other sources for future GPIO knob support.
/// Subscribers should suppress HostSet to avoid round-tripping their own writes.
/// </summary>
public readonly struct UserVolumeNotification
{
    public float Db { get; init; }
    public ParamSource Source { get; init; }
    /// <summary>The session the change is attributed to; 0 when unattributed.</summary>
    public ushort Origin { get; init; }
}

/// <summary>
/// Raw notification-endpoint packet — emitted by <c>DspDevice.NotifyPacketReceived</c>
/// for every read on EP3 (IDLE keep-alives, recognized events, unknown event IDs).
/// The byte array is a defensive copy of the actual length the wire returned,
/// safe to retain past the next notify-loop iteration.
/// </summary>
public readonly struct NotifyPacket
{
    public byte[] Data { get; init; }
    public DateTime Timestamp { get; init; }
    /// <summary>The session the packet is attributed to; 0 when unattributed.</summary>
    public ushort Origin { get; init; }
}

/// <summary>
/// A generic device-pushed PARAM_CHANGED for a bulk-params field that isn't
/// handled by a dedicated typed notification (EQ / crossover / channel name /
/// input source / user volume). Carries the byte <see cref="Offset"/> into
/// WireBulkParams, the payload <see cref="Size"/>, the change <see cref="Source"/>,
/// and the raw <see cref="Payload"/>. The VM decodes it by offset range.
/// </summary>
public readonly struct ParamChangedNotification
{
    public ushort Offset { get; init; }
    public ushort Size { get; init; }
    public ParamSource Source { get; init; }
    /// <summary>The session the change is attributed to; 0 when unattributed.</summary>
    public ushort Origin { get; init; }
    public byte[] Payload { get; init; }
}

/// <summary>
/// Parsed REQ_GET_SPDIF_RX_STATUS (0xE2) response — 16 bytes.
/// </summary>
public struct SpdifRxStatus
{
    public SpdifInputState State;
    public InputSource ActiveSource;
    public byte LockCount;
    public byte LossCount;
    public uint SampleRate;
    public uint ParityErrors;
    public ushort FifoFillPct;
}

/// <summary>
/// Flash operation result codes from firmware.
/// </summary>
public static class FlashResult
{
    public const byte Ok = 0;
    public const byte ErrWrite = 1;
    public const byte ErrNoData = 2;
    public const byte ErrCrc = 3;
}

/// <summary>
/// Pin configuration result codes from firmware.
/// </summary>
public static class PinConfigResult
{
    public const byte Success = 0x00;
    public const byte InvalidPin = 0x01;
    public const byte PinInUse = 0x02;
    public const byte InvalidOutput = 0x03;
    public const byte OutputActive = 0x04;
    public const byte InvalidParam = 0x05;
}

/// <summary>
/// Preset operation result codes from firmware.
/// </summary>
public static class PresetResult
{
    public const byte Ok = 0x00;
    public const byte InvalidSlot = 0x01;
    public const byte SlotEmpty = 0x02;
    public const byte CrcFailure = 0x03;
    public const byte FlashWriteError = 0x04;
}

/// <summary>
/// Output slot type: S/PDIF or I2S.
/// </summary>
/// <summary>The S/PDIF input block: the build's input limit, the block switch,
/// the block count and one GPIO per input up to the limit.</summary>
public sealed record SpdifRxConfig(int Limit, bool Enabled, int Count, byte[] Pins);

public enum OutputSlotType : byte
{
    Spdif = 0,
    I2S = 1,
    /// <summary>Two pins, the A and B outputs of one hardware PWM slice (firmware 1.1.7).</summary>
    Pwm = 2,
}

/// <summary>
/// Directory info returned by PresetGetDir (0x95): 6 bytes (legacy) or 7 bytes (V12+).
/// </summary>
public struct PresetDirectoryInfo
{
    public ushort OccupiedMask;   // bit N = slot N occupied
    public byte StartupMode;     // 0=last used, 1=specific slot, 2=factory defaults
    public byte DefaultSlot;
    public byte LastActiveSlot;   // 0xFF if none
    // Output config persistence mode (byte 5 of GET_DIR). 0=independent
    // (IO block lives in the directory and is applied at boot only),
    // 1=with-preset (IO travels with each preset slot). Firmware clamps
    // >1 to independent. See output_config_independent_load_spec.md.
    public byte OutputConfigMode;
    public byte MasterVolumeMode; // 0=independent/global, 1=with preset (V12+)
}

/// <summary>
/// Identifies a discovered DSPi device without holding an open handle.
/// </summary>
public record DSPiDeviceInfo(string Serial, string DevicePath)
{
    /// <summary>"DSPi (…last 8 of the serial)" for a board here; its advertised
    /// name for one reached over Wi-Fi; "<name> via <hub>" for one shared by a hub.</summary>
    public string DisplayName
    {
        get
        {
            var local = Serial.Length >= 8 ? $"DSPi ({Serial[^8..]})" : "DSPi";
            if (Kind == DeviceLinkKind.Wifi) return string.IsNullOrWhiteSpace(RemoteName) ? local : RemoteName;
            if (Kind != DeviceLinkKind.Remote) return local;
            return $"{(string.IsNullOrWhiteSpace(RemoteName) ? local : RemoteName)} via {HubName ?? "a hub"}";
        }
    }

    /// <summary>How the device is reached.</summary>
    public DeviceLinkKind Kind { get; init; } = DeviceLinkKind.Usb;

    /// <summary>The hub sharing it (its DNS-SD hid), for a device reached
    /// through DSPi Link; null over USB.</summary>
    public string? HubId { get; init; }

    /// <summary>The sharing hub's name, for display.</summary>
    public string? HubName { get; init; }

    /// <summary>The device's name as the hub reports it (spec 7.4), or as
    /// Wi-Fi discovery advertised it.</summary>
    public string? RemoteName { get; init; }

    /// <summary>Over Wi-Fi only: another controller holds the device. Its name,
    /// or empty when it sent none; null while free or held by this PC.</summary>
    public string? InUseBy { get; init; }

    /// <summary>The route submenu's label: "via Wi-Fi", "via &lt;hub&gt;".</summary>
    public string RouteLabel => Kind switch
    {
        DeviceLinkKind.Wifi => "via Wi-Fi",
        DeviceLinkKind.Remote => $"via {HubName ?? "a hub"}",
        _ => "via USB (Direct)",
    };
}

/// <summary>How a device in the list is reached.</summary>
public enum DeviceLinkKind
{
    /// <summary>Plugged into this PC.</summary>
    Usb,
    /// <summary>Shared by a hub on the network (DSPi Link).</summary>
    Remote,
    /// <summary>Reached over this PC's own Wi-Fi link to the board (radio
    /// builds, UDP control). Not this PC's USB: wired-only commands, the
    /// bootloader and the Wireless and Bluetooth writes are USB only.</summary>
    Wifi,
}

/// <summary>
/// Manages USB communication with the DSPi device using LibUsbDotNet.
/// Uses USB Control Transfers on Interface 2 (vendor-specific, control-only).
/// </summary>
public partial class DspDevice : ObservableObject, IDisposable
{
    // Every application command addresses the vendor interface (wIndex 2,
    // spec 8.2).
    private const ushort VendorIndex = 2;

    private readonly IDspTransport _transport;
    private bool _disposed;

    /// <summary>The link this facade drives (USB today; a hub session or a
    /// remote hub with DSPi Link).</summary>
    public IDspTransport Transport => _transport;

    /// <summary>Our own session on the link, for echo suppression.</summary>
    public ushort Session => _transport.Session;

    /// <summary>Bumps every time the device connection is replaced.</summary>
    public ulong Generation => _transport.Generation;

    /// <summary>True when a notification's origin is our own session: the
    /// echo of a write already applied locally. Origin 0 is never ours.</summary>
    public bool IsOwnWrite(ushort origin) => _transport.IsOwnWrite(origin);

    /// <summary>True while the device is one another hub shares (DSPi Link).
    /// False over this PC's own Wi-Fi: see <see cref="IsOverWifi"/> and
    /// <see cref="IsLocalUsb"/>.</summary>
    public bool IsRemote => SelectedDeviceInfo?.Kind == DeviceLinkKind.Remote;

    /// <summary>True while the device is reached over this PC's own Wi-Fi link.</summary>
    public bool IsOverWifi => SelectedDeviceInfo?.Kind == DeviceLinkKind.Wifi;

    /// <summary>True while the device is on this PC's USB: the only link that
    /// carries wired-only commands, the bootloader and the radio settings.</summary>
    public bool IsLocalUsb => SelectedDeviceInfo is { Kind: DeviceLinkKind.Usb };

    // ── The device lock (spec 7.7) ──

    private readonly object _flowLock = new();
    private int _flowDepth;

    /// <summary>
    /// Takes the device lock for <paramref name="flow"/>, so other consoles'
    /// commands are refused until <see cref="ReleaseLock"/>. Re-entrant: a
    /// flow inside a flow (a preset copy's saves) asks the hub once. Blocks;
    /// call off the UI thread. False when another console holds it (the
    /// transport has then posted the notice); the flow must send nothing.
    /// A no-op over USB, where there is nobody to lock out.
    /// </summary>
    public bool AcquireLock(LinkLockFlow flow)
    {
        lock (_flowLock)
        {
            if (_flowDepth > 0)
            {
                _flowDepth++;
                return true;
            }
        }
        if (!_transport.AcquireDeviceLock(flow.Reason, flow.Timeout))
        {
            if (_transport.LastLockRefused) _lockRefusedTicks = Environment.TickCount64;
            return false;
        }
        lock (_flowLock) _flowDepth++;
        return true;
    }

    private long _lockRefusedTicks = long.MinValue / 2;

    /// <summary>A flow was just turned away because another console holds the
    /// device: its failure should say so, not that the save itself failed.</summary>
    public bool LockRefusedRecently => Environment.TickCount64 - _lockRefusedTicks < 5000;

    public void ReleaseLock()
    {
        bool last;
        lock (_flowLock)
        {
            if (_flowDepth == 0) return;
            last = --_flowDepth == 0;
        }
        if (last) _transport.ReleaseDeviceLock();
    }

    /// <summary>Runs <paramref name="body"/> holding the lock, released on
    /// every exit; <paramref name="refused"/> when the lock isn't granted.</summary>
    public T WithLock<T>(LinkLockFlow flow, Func<T> body, T refused)
    {
        if (!AcquireLock(flow)) return refused;
        try { return body(); }
        finally { ReleaseLock(); }
    }

    /// <summary>
    /// Total audio channels in the wire model (set after GetDeviceInfo /
    /// refined from the bulk header). RP2040=6 (2 in + 4 out), RP2350=16
    /// (8 in + 8 out) on firmware 1.1.7.
    /// </summary>
    public int NumChannels { get; set; } = 6;

    /// <summary>
    /// Number of firmware input channels (RP2040=2, RP2350=8 on V16+). Drives
    /// the app↔wire channel-index mapping (<see cref="ChannelMap"/>) used by
    /// per-channel commands, meter/notify decoding and bulk-array reads.
    /// Defaults to 2 (matches pre-V16 and RP2040) until platform/bulk sets it.
    /// </summary>
    public int NumInputChannels { get; set; } = 2;

    /// <summary>
    /// Number of firmware output channels (RP2040=4, RP2350=8).
    /// </summary>
    public int NumOutputChannels { get; set; } = 4;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>All currently connected DSPi devices.</summary>
    public IReadOnlyList<DSPiDeviceInfo> AvailableDevicesList => _transport.AvailableDevices;

    /// <summary>The currently selected/active device.</summary>
    public DSPiDeviceInfo? SelectedDeviceInfo
    {
        get => _selectedDeviceInfo;
        private set
        {
            if (_selectedDeviceInfo == value) return;
            _selectedDeviceInfo = value;
            OnPropertyChanged(nameof(SelectedDeviceInfo));
        }
    }

    private DSPiDeviceInfo? _selectedDeviceInfo;

    public event EventHandler? DeviceConnected;
    public event EventHandler? DeviceDisconnected;
    public event EventHandler? AvailableDevicesChanged;

    /// <summary>Fired when the device pushes a channel-name update via the
    /// bulk IN notification endpoint. Channel index is in [0, 10].</summary>
    public event EventHandler<ChannelNameNotification>? ChannelNameNotified;

    /// <summary>Fired when the device tells the host to re-read full state
    /// (preset load, factory reset, bulk SET).</summary>
    public event EventHandler<ParamSource>? BulkInvalidated;

    /// <summary>The S/PDIF input's format, mute or decode state changed
    /// (event 0x0E, firmware 1.1.7).</summary>
    public event EventHandler<SpdifFormatNotification>? SpdifFormatNotified;

    /// <summary>NOTIFY_EVT_BT_STATE (0x13, radio builds): the Bluetooth link or
    /// playout changed; re-read RADIO.BT_AUDIO_STATUS.</summary>
    public event EventHandler? BluetoothStateNotified;

    /// <summary>Fired when a preset slot was loaded on the device. Always
    /// followed shortly by <see cref="BulkInvalidated"/>.</summary>
    public event EventHandler<byte>? PresetLoadedNotified;

    /// <summary>Fired when the device pushes an active-input-source change via
    /// the notification endpoint. Catches the late-arriving notification after
    /// the firmware's main loop applies a deferred input source switch (preset
    /// load may emit BULK_INVALIDATED before the switch lands, so the bulk
    /// fetch can return stale data; this event closes that race).</summary>
    public event EventHandler<InputSource>? InputSourceNotified;

    /// <summary>Fired when the firmware emits a per-band PARAM_CHANGED notification
    /// (offset inside WireBulkParams.eq[][], size 16). Origin tag lets subscribers
    /// suppress their own EP0 echoes. Will become the live-update path for GPIO
    /// knobs once the firmware ships that feature.</summary>
    public event EventHandler<BandParamNotification>? BandParamNotified;

    /// <summary>Fired when the firmware emits a per-band PARAM_CHANGED notification
    /// whose offset falls inside WireBulkParams.crossovers (V11+, size 16).
    /// <see cref="BandParamNotification.Band"/> carries the <em>local</em>
    /// crossover band (0..3), not the wire band index (20..23). Origin tag lets
    /// subscribers suppress their own EP0 echoes.</summary>
    public event EventHandler<BandParamNotification>? XoverBandParamNotified;

    /// <summary>Fired when the firmware emits a PARAM_CHANGED notification for
    /// audio_state.volume (the vendor-channel user volume, in dB). Origin tag
    /// distinguishes a UAC1 host echo (system tray, hardware volume keys) from
    /// our own REQ_SET_USER_VOLUME write — subscribers should suppress
    /// <see cref="ParamSource.HostSet"/> to avoid round-tripping their own writes.</summary>
    public event EventHandler<UserVolumeNotification>? UserVolumeNotified;

    /// <summary>Fired for every raw packet read from the notification endpoint —
    /// IDLE keep-alives, decoded events, unknown event IDs, malformed packets.
    /// Diagnostic hook used by the Interrupt Monitor window. Fires on the
    /// notify background thread; subscribers must marshal to the UI thread.</summary>
    public event EventHandler<NotifyPacket>? NotifyPacketReceived;

    /// <summary>Fired for a PARAM_CHANGED whose offset isn't covered by a dedicated
    /// typed event above (master volume, outputs, loudness, crossfeed, leveller,
    /// psybass, I2S/ADAT config, etc.). The VM applies it by offset range.</summary>
    public event EventHandler<ParamChangedNotification>? ParamChangedNotified;

    /// <summary>NOTIFY_EVT_INPUT_FORMAT (0x05): the active USB input channel count
    /// changed. Argument is the channel count.</summary>
    public event EventHandler<byte>? InputFormatNotified;

    /// <summary>Discrete hardware-state events (0x07 siggen, 0x08 ADAT output,
    /// 0x09 I2S slave clock, 0x0B ADAT input). Argument is the event id; the VM
    /// re-reads the corresponding status packet.</summary>
    public event EventHandler<byte>? StatusEventNotified;

    /// <summary>NOTIFY_EVT_CS_AUX (0x0C, caps v18): an aux output's live state or
    /// level changed, from any source (a bound control included). Both values
    /// ride every event.</summary>
    public event EventHandler<CsAuxNotification>? CsAuxNotified;

    /// <summary>NOTIFY_EVT_INPUT_SOURCE_NAME (0x0F), one per renamed source
    /// after the device's flash write.</summary>
    public event EventHandler<InputSourceNameNotification>? InputSourceNameNotified;

    /// <summary>NOTIFY_EVT_DEVICE_NAME (0x10), after a board rename lands.</summary>
    public event EventHandler<DeviceNameNotification>? DeviceNameNotified;

    /// <summary>NOTIFY_EVT_RTA_CONFIG (0x0D), each time the device applies an
    /// analyser configuration from any host.</summary>
    public event EventHandler<RtaConfigNotification>? RtaConfigNotified;

    private const int ChannelNamesWireOffset = BulkParamsParser.OffsetChannelNames; // offsetof(WireBulkParams, channel_names)
    private const int WireChannelNameLen = 32;

    // V7 input config block sits at offsetof(WireBulkParams, input_config) = 2896.
    // input_source occupies the first byte of the 16-byte WireInputConfig struct.
    private const int InputSourceWireOffset = BulkParamsParser.OffsetInputCfg;

    // V9+ user volume block sits at offsetof(WireBulkParams, user_volume) = 2928
    // (after input_config @ 2896 and lg_sound_sync @ 2912). user_volume_db
    // occupies the first 4 bytes (float dB) of the 16-byte WireUserVolume
    // struct; user_mute lives at +4.
    private const int UserVolumeWireOffset = BulkParamsParser.OffsetUserVolume;

    // V20 crossover block sits at offsetof(WireBulkParams, crossovers) = 4780.
    // WireCrossoverConfig is WireBandParams[17][4]; each band is 16 bytes.
    private const int CrossoverWireOffset = BulkParamsParser.OffsetCrossover;
    private const int CrossoverBandCount = BulkParamsParser.WireMaxXoverBands;

    /// <summary>
    /// Wire-format version reported by the most recent bulk params fetch
    /// (WireBulkParams.header.format_version). 0 until the first bulk read.
    /// Picks the layout of offsets that moved between versions.
    /// </summary>
    public int WireFormatVersion { get; set; }

    /// <summary>The board's pin map, read on connect and on every change
    /// (pin_availability_query_spec.md). Pin pickers watch it.</summary>
    public PinMap PinMap { get; }

    public DspDevice() : this(new UsbTransport()) { }

    /// <summary>Drives a device through <paramref name="transport"/>, which
    /// this facade then owns.</summary>
    public DspDevice(IDspTransport transport)
    {
        _transport = transport;
        PinMap = new PinMap((VendorCommand c, ushort v, int n, out byte[] d) => Get(c, v, n, out d), () => _transport.Generation);
        _transport.Connected += OnTransportConnected;
        _transport.Disconnected += OnTransportDisconnected;
        _transport.AvailableDevicesChanged += (_, _) => AvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        _transport.ErrorMessageChanged += (_, _) => ErrorMessage = _transport.ErrorMessage;
        _transport.SelectedDeviceChanged += (_, _) => SelectedDeviceInfo = _transport.SelectedDevice;
        _transport.NotificationReceived += OnTransportNotification;
    }

    public void StartMonitoring() => _transport.Start();

    public void StopMonitoring() => _transport.Stop();

    // The order the view model has always seen on a connect: the selection
    // (set quietly), IsConnected, the cleared error, then DeviceConnected.
    private void OnTransportConnected(object? sender, DSPiDeviceInfo device)
    {
        ClearUnattachedBoard();
        if (NoteUnattachedBoard(device)) return;
        // What a paged board implements, before anyone asks it anything.
        LoadCommands();
        // A new connection starts with no pin answers; the generation restarts
        // at every boot, so a remembered one means nothing (spec 9.3). The
        // view model asks for the first read once it knows the board's shape.
        PinMap.Reset();
        _selectedDeviceInfo = device;
        IsConnected = true;
        ErrorMessage = _transport.ErrorMessage;
        DeviceConnected?.Invoke(this, EventArgs.Empty);
    }

    // And on a disconnect: IsConnected, the "Disconnected" error, then
    // DeviceDisconnected.
    private void OnTransportDisconnected(object? sender, EventArgs e)
    {
        // A lock ends with the connection (the hub releases a session's lock
        // when it closes, and a flashed board reboots away from it). A switch
        // to another device leaves the old session open, though: give the lock
        // back there, or that hub keeps it until it times out.
        bool held;
        lock (_flowLock)
        {
            held = _flowDepth > 0;
            _flowDepth = 0;
        }
        if (held) _transport.ReleaseDeviceLock();
        ClearUnattachedBoard();
        PinMap.Reset();
        IsConnected = false;
        ErrorMessage = _transport.ErrorMessage;
        DeviceDisconnected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Switch to a different connected device. Called from ViewModel after unsaved changes check.
    /// </summary>
    public void SelectDevice(DSPiDeviceInfo device) => _transport.SelectDevice(device);

    private SystemStatus ParseStatusResponse(byte[] buffer)
    {
        // Platform-aware status packet:
        // numChannels * uint16 peaks + cpu0(1) + cpu1(1) + clipFlags uint16(2)
        int numCh = NumChannels;
        int peakBytes = numCh * 2;

        // Firmware indexes peaks and clip bits by WIRE channel (unified model:
        // inputs then outputs). Remap to the app's stable ChannelId space so
        // meters and clip indicators land on the correct rows.
        var peaks = new float[ChannelMap.AppChannelCount]; // app id space (0..16)
        for (int i = 0; i < numCh && (i * 2 + 1) < buffer.Length; i++)
        {
            int appId = ChannelMap.WireToApp(i, NumInputChannels);
            if (appId < 0) continue; // wire slot with no app-channel representation
            peaks[appId] = BitConverter.ToUInt16(buffer, i * 2) / 32767.0f;
        }

        int cpuOffset = peakBytes;
        int cpu0 = cpuOffset < buffer.Length ? buffer[cpuOffset] : 0;
        int cpu1 = cpuOffset + 1 < buffer.Length ? buffer[cpuOffset + 1] : 0;

        uint clipFlags = 0;
        int clipOffset = cpuOffset + 2;
        if (clipOffset + 1 < buffer.Length)
        {
            // clip_flags is 32 bits on the wire, one bit per wire channel.
            // Remap each set bit from wire channel to app channel id.
            uint wireClip = clipOffset + 3 < buffer.Length
                ? BitConverter.ToUInt32(buffer, clipOffset)
                : BitConverter.ToUInt16(buffer, clipOffset);
            for (int i = 0; i < numCh && i < 32; i++)
            {
                if ((wireClip & (1u << i)) == 0) continue;
                int appId = ChannelMap.WireToApp(i, NumInputChannels);
                if (appId >= 0 && appId < 32) clipFlags |= 1u << appId;
            }
        }

        return new SystemStatus
        {
            Peaks = peaks,
            Cpu0Load = cpu0,
            Cpu1Load = cpu1,
            ClipFlags = clipFlags,
            ActiveInputChannels = clipOffset + 4 < buffer.Length ? buffer[clipOffset + 4] : 0,
        };
    }

    public void Disconnect() => _transport.Disconnect();

    public void Reconnect() => _transport.Reconnect();

    /// <summary>
    /// Send a vendor control OUT transfer (host to device). False on any failure.
    /// These writes have already been shown in the UI, and their callers do not
    /// word a refusal themselves, so one is reported to <see cref="DeviceRefusal"/>,
    /// which tells the user and has the view model re-read the device. Call
    /// <see cref="Set"/> to handle the status yourself.
    /// </summary>
    private bool ControlTransferOut(VendorCommand command, ushort value = 0, byte[]? data = null, bool wait = false)
    {
        var status = wait
            ? SetAndWait(command, value, data ?? Array.Empty<byte>())
            : Set(command, value, data ?? Array.Empty<byte>());
        if (status == LinkStatus.Ok) return true;
        DeviceRefusal.Post(new VendorRefusal(command, value, status));
        return false;
    }

    /// <summary>
    /// Send a vendor control IN transfer (device to host). Null on any failure
    /// or an empty reply; otherwise the bytes returned (possibly fewer than asked).
    /// </summary>
    private byte[]? ControlTransferIn(VendorCommand command, ushort value = 0, int length = 4) =>
        Get(command, value, length, out var data) == LinkStatus.Ok && data.Length > 0
            ? data
            : null;

    #region High-Level Commands

    /// <summary>
    /// Set one EQ or crossover band: FILTER.BAND, the whole 16-byte record
    /// (commands.md 11.1). The board applies it in its main loop; a second
    /// write before that is VC_ERR_BUSY, which <see cref="Set"/> retries.
    /// </summary>
    public bool SetFilter(int channel, int band, FilterParams p)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ExpectEcho(channel, band, p);
        return ControlTransferOut(VC.FILTER.BAND, VendorRecords.BandAddress(wireCh, band), VendorRecords.EncodeBand(p));
    }

    // ── Echoes of our own filter writes ──
    // The firmware applies an EQ write later, in its main loop, outside the
    // USB request that carried it, so the PARAM_CHANGED it reports for the
    // write is tagged UNKNOWN rather than HOST_SET. Without this, every write
    // the app makes (a graph drag sends about 30 a second) would come back
    // looking like another host's change. Each write is remembered until its
    // echo arrives; the firmware applies only the latest of writes that queue
    // up, so an echo also retires every older write to the same band.

    private const int MaxPendingEchoes = 32;
    private readonly Dictionary<(int Channel, int WireBand), List<FilterParams>> _pendingEchoes = new();

    private void ExpectEcho(int channel, int wireBand, FilterParams p)
    {
        lock (_pendingEchoes)
        {
            if (!_pendingEchoes.TryGetValue((channel, wireBand), out var list))
                _pendingEchoes[(channel, wireBand)] = list = new List<FilterParams>();
            list.Add(p.Clone());
            if (list.Count > MaxPendingEchoes) list.RemoveAt(0);
        }
    }

    /// <summary>True when <paramref name="p"/> is the firmware reporting a value
    /// this app wrote to (channel, wire band); consumes that write.</summary>
    private bool IsOwnEcho(int channel, int wireBand, FilterParams p)
    {
        lock (_pendingEchoes)
        {
            if (!_pendingEchoes.TryGetValue((channel, wireBand), out var list)) return false;
            int i = list.FindLastIndex(w => SameOnWire(w, p));
            if (i < 0) return false;
            list.RemoveRange(0, i + 1);
            return true;
        }
    }

    private static bool SameOnWire(FilterParams a, FilterParams b) =>
        a.Type == b.Type && a.Frequency == b.Frequency && a.Q == b.Q && a.Gain == b.Gain
        && a.Bypass == b.Bypass && a.QpEncoded == b.QpEncoded;

    /// <summary>One EQ or crossover band, read whole (FILTER.BAND).</summary>
    public FilterParams? GetFilter(int channel, int band)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        var data = ControlTransferIn(VC.FILTER.BAND, VendorRecords.BandAddress(wireCh, band), VendorRecords.BandLength);
        return data == null ? null : VendorRecords.DecodeBand(data);
    }

    /// <summary>
    /// Toggle per-band bypass via the dedicated single-byte opcode 0xD8 (firmware
    /// 1.1.4+). Cheaper than re-sending the whole 16-byte EqParamPacket and the
    /// firmware preserves the band's current freq/Q/gain. Older firmware STALLs
    /// the request and this returns false — gate the call on a capability probe.
    /// </summary>
    public bool SetBandBypass(int channel, int band, bool bypass)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = VendorRecords.BandAddress(wireCh, band);
        return ControlTransferOut(VC.FILTER.BAND_BYPASS, wValue,
            new byte[] { bypass ? (byte)1 : (byte)0 });
    }

    /// <summary>
    /// Read per-band bypass via opcode 0xD9 (firmware 1.1.4+). Returns null if
    /// the device STALLs (older firmware) — call once after connect to detect
    /// support, then use the cached capability flag for subsequent toggles.
    /// </summary>
    public bool? GetBandBypass(int channel, int band)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = VendorRecords.BandAddress(wireCh, band);
        var data = ControlTransferIn(VC.FILTER.BAND_BYPASS, wValue, 1);
        if (data == null || data.Length < 1) return null;
        return data[0] == 1;
    }

    /// <summary>
    /// Set per-input-channel preamp in dB. Channel 0 = left, 1 = right.
    /// </summary>
    public bool SetInputPreamp(int channel, float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.PREAMP, (ushort)channel, data);
    }

    /// <summary>
    /// Get per-input-channel preamp in dB. Channel 0 = left, 1 = right.
    /// </summary>
    public float? GetInputPreamp(int channel)
    {
        var response = ControlTransferIn(VC.ROUTE.PREAMP, (ushort)channel, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set global master volume in dB. Valid adjustment range is
    /// [-127, 0]; -128 is a mute sentinel.
    /// </summary>
    public bool SetMasterVolume(float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.MASTER_VOLUME, 0, data);
    }

    /// <summary>
    /// Get global master volume in dB.
    /// </summary>
    public float? GetMasterVolume()
    {
        var response = ControlTransferIn(VC.ROUTE.MASTER_VOLUME, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set master volume persistence mode:
    ///   0 = independent/global (volume is separate from presets, saved via SaveMasterVolume)
    ///   1 = with preset (volume travels with each preset)
    /// </summary>
    public bool SetMasterVolumeMode(byte mode)
    {
        return ControlTransferOut(VC.ROUTE.MASTER_VOLUME_MODE, 0, new[] { mode });
    }

    /// <summary>
    /// Get master volume persistence mode (0 = independent, 1 = with preset).
    /// </summary>
    public byte? GetMasterVolumeMode()
    {
        var response = ControlTransferIn(VC.ROUTE.MASTER_VOLUME_MODE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Persist the current live master volume to the directory sector.
    /// Action-style IN transfer (matches REQ_FACTORY_RESET): 1-byte status
    /// response, PRESET_OK (0) on acceptance. Accepted in both modes; dormant
    /// in mode 1. Returns 0xFF on USB transfer failure.
    /// </summary>
    public byte SaveMasterVolume()
    {
        return Action(VC.ROUTE.MASTER_VOLUME_SAVE, 0, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, 0xFF);
    }

    /// <summary>
    /// Read the directory's saved master volume (independent mode's baseline).
    /// </summary>
    public float? GetSavedMasterVolume()
    {
        var response = ControlTransferIn(VC.ROUTE.MASTER_VOLUME_SAVED, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set the vendor-channel user volume in dB. Firmware clamps to its
    /// supported range (today: [USER_VOLUME_MIN_DB, 0], -60..0 dB). Applied
    /// regardless of input source; mirrors the UAC1 host slider value
    /// (audio_state.volume). Older firmware (pre-V9) STALLs this opcode.
    /// </summary>
    public bool SetUserVolume(float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.USER_VOLUME, 0, data);
    }

    /// <summary>
    /// Read the current vendor-channel user volume in dB. Returns null if
    /// the device STALLs (pre-V9 firmware) or the transfer fails.
    /// </summary>
    public float? GetUserVolume()
    {
        var response = ControlTransferIn(VC.ROUTE.USER_VOLUME, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Enable or disable master EQ bypass.
    /// </summary>
    public bool SetBypass(bool enabled)
    {
        return ControlTransferOut(VC.FILTER.EQ_BYPASS, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Get current bypass state.
    /// </summary>
    public bool? GetBypass()
    {
        var response = ControlTransferIn(VC.FILTER.EQ_BYPASS, 0, 1);

        if (response == null || response.Length < 1)
            return null;

        return response[0] != 0;
    }

    /// <summary>
    /// Set delay for a specific channel in milliseconds.
    /// Channel is encoded in wValue.
    /// </summary>
    public bool SetDelay(int channel, float ms)
    {
        var data = BitConverter.GetBytes(ms);
        return ControlTransferOut(VC.ROUTE.CHANNEL_DELAY,
            (ushort)ChannelMap.AppToWire(channel, NumInputChannels), data);
    }

    /// <summary>
    /// Get delay for a specific channel in milliseconds.
    /// </summary>
    public float? GetDelay(int channel)
    {
        var response = ControlTransferIn(VC.ROUTE.CHANNEL_DELAY,
            (ushort)ChannelMap.AppToWire(channel, NumInputChannels), 4);

        if (response == null || response.Length < 4)
            return null;

        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// The meters (MEAS.LEVELS): peaks[numChannels]×2, cpu0, cpu1,
    /// clip_flags (u32), active_input_channels (u8).
    /// </summary>
    public SystemStatus? GetStatus()
    {
        int packetSize = NumChannels * 2 + 7; // peaks + cpu0 + cpu1 + clipFlags(4) + active inputs
        var response = ControlTransferIn(VC.MEAS.LEVELS, 0, packetSize);

        if (response == null || response.Length < NumChannels * 2 + 2)
            return null;

        return ParseStatusResponse(response);
    }

    /// <summary>
    /// Save the live state into the active preset (1.1.6's SAVE_PARAMS is
    /// STORE.PRESET_ACTIVE then STORE.PRESET_SAVE). Returns FlashResult code.
    /// </summary>
    public byte SaveParams()
    {
        if (GetBytes(VC.STORE.PRESET_ACTIVE) is not [var slot, ..]) return FlashResult.ErrWrite;
        return Action(VC.STORE.PRESET_SAVE, slot, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Flash, FlashResult.ErrWrite);
    }

    /// <summary>
    /// Persist the current live IO config (output pins/types, I2S MCK/BCK, SPDIF
    /// RX pin) into the device-global directory block. Used in independent mode
    /// to survive reboot — runtime changes via the per-field setters take effect
    /// immediately, but only this save makes them stick. Returns PresetResult.
    /// </summary>
    public byte SaveOutputConfig()
    {
        return Action(VC.STORE.OUTPUT_CONFIG_SAVE, 0, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, PresetResult.FlashWriteError);
    }

    /// <summary>
    /// Reset all parameters to factory defaults.
    /// Returns FlashResult code.
    /// </summary>
    public byte FactoryReset()
    {
        return Action(VC.STORE.FACTORY_RESET, 0, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Flash, FlashResult.ErrWrite);
    }

    /// <summary>
    /// Set loudness compensation enabled state.
    /// </summary>
    public bool SetLoudnessEnabled(bool enabled)
    {
        return ControlTransferOut(VC.DYN.LOUDNESS_ENABLE, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Get loudness compensation enabled state.
    /// </summary>
    public bool? GetLoudnessEnabled()
    {
        var response = ControlTransferIn(VC.DYN.LOUDNESS_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set loudness reference SPL (40-100 dB, default 83).
    /// </summary>
    public bool SetLoudnessRefSPL(float spl)
    {
        var data = BitConverter.GetBytes(spl);
        return ControlTransferOut(VC.DYN.LOUDNESS_REF, 0, data);
    }

    /// <summary>
    /// Get loudness reference SPL.
    /// </summary>
    public float? GetLoudnessRefSPL()
    {
        var response = ControlTransferIn(VC.DYN.LOUDNESS_REF, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set loudness intensity (0-200%, default 100).
    /// </summary>
    public bool SetLoudnessIntensity(float intensity)
    {
        var data = BitConverter.GetBytes(intensity);
        return ControlTransferOut(VC.DYN.LOUDNESS_INTENSITY, 0, data);
    }

    /// <summary>
    /// Get loudness intensity.
    /// </summary>
    public float? GetLoudnessIntensity()
    {
        var response = ControlTransferIn(VC.DYN.LOUDNESS_INTENSITY, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set crossfeed enabled state.
    /// </summary>
    public bool SetCrossfeedEnabled(bool enabled)
    {
        return ControlTransferOut(VC.FX.CROSSFEED_ENABLE, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Get crossfeed enabled state.
    /// </summary>
    public bool? GetCrossfeedEnabled()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set crossfeed preset (0=Default, 1=Chu Moy, 2=Jan Meier, 3=Custom).
    /// </summary>
    public bool SetCrossfeedPreset(int preset)
    {
        return ControlTransferOut(VC.FX.CROSSFEED_PRESET, 0, new[] { (byte)preset });
    }

    /// <summary>
    /// Get crossfeed preset.
    /// </summary>
    public int? GetCrossfeedPreset()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_PRESET, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Set crossfeed cutoff frequency in Hz (500-2000).
    /// </summary>
    public bool SetCrossfeedFreq(float freq)
    {
        var data = BitConverter.GetBytes(freq);
        return ControlTransferOut(VC.FX.CROSSFEED_FREQ, 0, data);
    }

    /// <summary>
    /// Get crossfeed cutoff frequency.
    /// </summary>
    public float? GetCrossfeedFreq()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_FREQ, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set crossfeed feed level in dB (0-15).
    /// </summary>
    public bool SetCrossfeedFeed(float feed)
    {
        var data = BitConverter.GetBytes(feed);
        return ControlTransferOut(VC.FX.CROSSFEED_FEED, 0, data);
    }

    /// <summary>
    /// Get crossfeed feed level.
    /// </summary>
    public float? GetCrossfeedFeed()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_FEED, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set interaural time delay (ITD) enabled state.
    /// </summary>
    public bool SetCrossfeedItd(bool enabled)
    {
        return ControlTransferOut(VC.FX.CROSSFEED_ITD, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Get interaural time delay enabled state.
    /// </summary>
    public bool? GetCrossfeedItd()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_ITD, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set one matrix crosspoint (ROUTE.MATRIX_ROUTE, wValue = (input &lt;&lt; 8) | output):
    /// enabled, phase invert, gain dB.
    /// </summary>
    public bool SetMatrixRoute(int input, int output, bool enabled, bool invert, float gain) =>
        ControlTransferOut(VC.ROUTE.MATRIX_ROUTE, VendorRecords.CrosspointAddress(input, output),
            VendorRecords.EncodeCrosspoint(enabled, invert, gain));

    /// <summary>Read one matrix crosspoint (ROUTE.MATRIX_ROUTE).</summary>
    public (bool enabled, bool invert, float gain)? GetMatrixRoute(int input, int output)
    {
        var response = ControlTransferIn(VC.ROUTE.MATRIX_ROUTE, VendorRecords.CrosspointAddress(input, output), VendorRecords.CrosspointLength);
        return response == null ? null : VendorRecords.DecodeCrosspoint(response);
    }

    /// <summary>
    /// Set output enable state. wValue = output index.
    /// </summary>
    public bool SetOutputEnable(int output, bool enabled)
    {
        return ControlTransferOut(VC.ROUTE.OUTPUT_ENABLE, (ushort)output,
            new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Get output enable state. wValue = output index.
    /// </summary>
    public bool? GetOutputEnable(int output)
    {
        var response = ControlTransferIn(VC.ROUTE.OUTPUT_ENABLE, (ushort)output, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set output gain in dB (matrix mixer output gain). wValue = output index.
    /// </summary>
    public bool SetOutputGain(int output, float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.OUTPUT_GAIN, (ushort)output, data);
    }

    /// <summary>
    /// Get output gain in dB (matrix mixer output gain). wValue = output index.
    /// </summary>
    public float? GetOutputGain(int output)
    {
        var response = ControlTransferIn(VC.ROUTE.OUTPUT_GAIN, (ushort)output, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    /// <summary>
    /// Set output mute state (matrix mixer). wValue = output index.
    /// </summary>
    public bool SetOutputMute(int output, bool muted)
    {
        return ControlTransferOut(VC.ROUTE.OUTPUT_MUTE, (ushort)output,
            new[] { (byte)(muted ? 1 : 0) });
    }

    /// <summary>
    /// Get output mute state (matrix mixer). wValue = output index.
    /// </summary>
    public bool? GetOutputMute(int output)
    {
        var response = ControlTransferIn(VC.ROUTE.OUTPUT_MUTE, (ushort)output, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set output delay in ms (matrix mixer). wValue = output index.
    /// </summary>
    public bool SetOutputDelay(int output, float ms)
    {
        var data = BitConverter.GetBytes(ms);
        return ControlTransferOut(VC.ROUTE.OUTPUT_DELAY, (ushort)output, data);
    }

    /// <summary>
    /// Get output delay in ms (matrix mixer). wValue = output index.
    /// </summary>
    public float? GetOutputDelay(int output)
    {
        var response = ControlTransferIn(VC.ROUTE.OUTPUT_DELAY, (ushort)output, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    public string? GetDeviceSerial()
    {
        var response = ControlTransferIn(VC.SYS.SERIAL, 0, 16);
        if (response == null || response.Length < 1) return null;
        return System.Text.Encoding.ASCII.GetString(response).TrimEnd('\0');
    }

    /// <summary>
    /// Clear the latched clip flags (MEAS.CLIP_CLEAR).
    /// </summary>
    public void ClearClips() => Set(VC.MEAS.CLIP_CLEAR);

    public (string Platform, string FirmwareVersion)? GetDeviceInfo()
    {
        if (GetPlatformInfo() is not { } info) return null;
        return (info.Platform, "v" + (info.Version.TagSuffix ?? info.Version.ToString()));
    }

    /// <summary>
    /// REQ_GET_PLATFORM, asked for the full 7 bytes: platform, version, and the
    /// beta ordinal. Older firmware answers with 6 or 4 bytes; see
    /// <see cref="FirmwareVersion.FromPlatformReply"/>.
    /// </summary>
    public (string Platform, FirmwareVersion Version)? GetPlatformInfo()
    {
        var response = ControlTransferIn(VC.SYS.PLATFORM, 0, 7);
        if (response == null || FirmwareVersion.FromPlatformReply(response) is not { } reply) return null;
        var platform = reply.Platform switch { 1 => "RP2350", 2 => "STM32H723", _ => "RP2040" };
        return (platform, reply.Version);
    }

    // ── Output latency (REQ_OUTPUT_LATENCY 0x03, firmware 1.1.6) ──────────

    /// <summary>The latency status. Null when the firmware STALLs the read,
    /// which means it predates the setting.</summary>
    public OutputLatencyStatus? GetOutputLatencyStatus() =>
        ControlTransferIn(VC.OUTPUT.LATENCY_STATUS, 0, OutputLatency.StatusSize) is { } d
            ? OutputLatencyStatus.FromBytes(d)
            : null;

    /// <summary>The option table, <paramref name="count"/> entries as the
    /// status reported. Null on a failed read.</summary>
    public IReadOnlyList<OutputLatencyOption>? GetOutputLatencyOptions(int count)
    {
        if (count <= 0) return Array.Empty<OutputLatencyOption>();
        return ControlTransferIn(VC.OUTPUT.LATENCY_OPTIONS, 0, count * OutputLatency.OptionSize) is { } d
            ? OutputLatencyOption.TableFromBytes(d)
            : null;
    }

    /// <summary>Select a latency option. The firmware stores it and restarts the
    /// outputs on its main loop inside a flash write, so the status reports
    /// <c>Pending</c> until then.</summary>
    public bool SetOutputLatency(byte optionId) =>
        ControlTransferOut(VC.OUTPUT.LATENCY, 0, new[] { optionId });

    // ── Input source names and the board name (firmware 1.1.6) ─────────────

    /// <summary>One source's stored name, empty when unnamed. Null when the
    /// reply is not the 32-byte name: older firmware answers source 0 with its
    /// 4-byte legacy gain, so a null for source 0 means names are unsupported.</summary>
    public string? GetInputSourceName(int sourceId)
    {
        if (sourceId is < 0 or > DeviceNameText.MaxSourceId) return null;
        var d = ControlTransferIn(VC.INPUT.SOURCE_NAME, (ushort)sourceId, DeviceNameText.FieldLength);
        return d is { Length: DeviceNameText.FieldLength } ? DeviceNameText.Decode(d) : null;
    }

    /// <summary>Store a source name; empty restores the built-in label. Only
    /// call once <see cref="GetInputSourceName"/> has shown support: older
    /// firmware would take the bytes as a gain.</summary>
    public bool SetInputSourceName(int sourceId, string name)
    {
        if (sourceId is < 0 or > DeviceNameText.MaxSourceId) return false;
        return ControlTransferOut(VC.INPUT.SOURCE_NAME, (ushort)sourceId, DeviceNameText.Encode(name));
    }

    /// <summary>The board's own name, empty when unnamed. Null when the firmware
    /// STALLs the read or answers short (the 1-byte legacy mute): no board name.</summary>
    public string? GetDeviceName()
    {
        var d = ControlTransferIn(VC.SYS.DEVICE_NAME, 0, DeviceNameText.FieldLength);
        return d is { Length: DeviceNameText.FieldLength } ? DeviceNameText.Decode(d) : null;
    }

    /// <summary>Store the board's name; empty clears it. Only call once
    /// <see cref="GetDeviceName"/> has shown support.</summary>
    public bool SetDeviceName(string name) =>
        ControlTransferOut(VC.SYS.DEVICE_NAME, 0, DeviceNameText.Encode(name));

    /// <summary>
    /// Set a pin output's GPIO (OUTPUT.PIN, wValue = pin output).
    /// Returns status byte (PinConfigResult), or 0xFF on transfer failure.
    /// </summary>
    public byte SetOutputPin(int output, byte pin) =>
        Action(VC.OUTPUT.PIN, (ushort)output, pin, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>FX.SPATIAL_CONFIG, the whole 32-byte Stereo Spatializer section (wire V36).</summary>
    public SpatialConfig? GetSpatialConfig() =>
        ControlTransferIn(VC.FX.SPATIAL_CONFIG, 0, SpatialLimits.ConfigSize) is { } r ? SpatialConfig.FromBytes(r) : null;

    public bool SetSpatialConfig(SpatialConfig config) =>
        ControlTransferOut(VC.FX.SPATIAL_CONFIG, 0, config.ToBytes());

    /// <summary>One spatializer field: SPATIAL_ENABLE / MODE / PAIRS take a
    /// byte, the rest a float32.</summary>
    public bool SetSpatialByte(VendorCommand command, byte value) =>
        ControlTransferOut(command, 0, new[] { value });

    public bool SetSpatialFloat(VendorCommand command, float value) =>
        ControlTransferOut(command, 0, BitConverter.GetBytes(value));

    /// <summary>INPUT.DECODE_CONFIG (AC-3 / DTS decoding, wire V37).</summary>
    public DecodeConfig? GetDecodeConfig() =>
        ControlTransferIn(VC.INPUT.DECODE_CONFIG, 0, BitstreamDecode.ConfigSize) is { } r ? DecodeConfig.FromBytes(r) : null;

    public bool SetDecodeConfig(DecodeConfig config) =>
        ControlTransferOut(VC.INPUT.DECODE_CONFIG, 0, config.ToBytes());

    // ── Bluetooth input (RADIO page, radio builds) ──

    /// <summary>RADIO.PRESENCE byte 0: true when a radio is fitted. Every 1.1.7
    /// board carries the RADIO page, a plain Pico included, so the page existing
    /// says nothing. Null when the board does not answer.</summary>
    public bool? GetRadioPresent() =>
        ControlTransferIn(VC.RADIO.PRESENCE, 0, 8) is { Length: > 0 } r ? r[0] != 1 : null;

    /// <summary>RADIO.BT_CONFIG: stored, flags, queued, 0. Null when not answered.</summary>
    public BluetoothConfig? GetBluetoothConfig() =>
        ControlTransferIn(VC.RADIO.BT_CONFIG, 0, 4) is { } r ? BluetoothConfig.FromReply(r) : null;

    public BluetoothLive? GetBluetoothLive() =>
        ControlTransferIn(VC.RADIO.BT_AUDIO_STATUS, 0, 256) is { } r ? BluetoothLive.FromStatus(r) : null;

    /// <summary>Store the Bluetooth switches. The caller words a refusal (the
    /// firmware refuses turning the sink off while it is the source: VC_ERR_STATE).</summary>
    public LinkStatus SetBluetoothConfig(byte raw) => SetAndWait(VC.RADIO.BT_CONFIG, 0, new[] { raw });

    /// <summary>RADIO.WIFI_FORGET with a scope (2 = every Bluetooth pairing).</summary>
    public LinkStatus ForgetWireless(byte scope) => SetAndWait(VC.RADIO.WIFI_FORGET, 0, new[] { scope });

    /// <summary>RADIO.WIFI_STATUS byte 3 bit 2: a radio settings flash write is
    /// still queued. Null when not answered.</summary>
    public bool? GetRadioWritePending() =>
        ControlTransferIn(VC.RADIO.WIFI_STATUS, 0, 40) is { Length: >= 4 } r ? (r[3] & 0x04) != 0 : null;

    /// <summary>INPUT.SOURCE with the device's verdict, for a source whose
    /// refusal the caller words (Bluetooth switched off meanwhile).</summary>
    public LinkStatus SetInputSourceStatus(InputSource source) => SetAndWait(VC.INPUT.SOURCE, 0, new[] { (byte)source });

    /// <summary>INPUT.SPDIF_RX_BITSTREAM_STATUS: what the S/PDIF receiver sees.</summary>
    public SpdifBitstreamStatus? GetBitstreamStatus() =>
        ControlTransferIn(VC.INPUT.SPDIF_RX_BITSTREAM_STATUS, 0, BitstreamDecode.StatusSize) is { } r
            ? SpdifBitstreamStatus.FromBytes(r) : null;

    /// <summary>A slot's PWM right pin (OUTPUT.PIN_R); stored for every slot
    /// type and must pair with the left pin. 0xFF resets it to the partner.
    /// Legacy status: 1 invalid pair, 2 pin in use.</summary>
    public byte SetOutputPinR(int slot, byte pin) =>
        Action(VC.OUTPUT.PIN_R, (ushort)slot, pin, LegacyStatusFamily.Pin, 0xFF);

    public byte? GetOutputPinR(int slot)
    {
        var response = ControlTransferIn(VC.OUTPUT.PIN_R, (ushort)slot, 1);
        return response is { Length: >= 1 } ? response[0] : null;
    }

    /// <summary>A slot's PWM quality (OUTPUT.PWM_LEVEL): 0 Low, 1 Medium, 2 High.
    /// Stored for every slot type.</summary>
    public bool SetPwmLevel(int slot, byte level) =>
        ControlTransferOut(VC.OUTPUT.PWM_LEVEL, (ushort)slot, new[] { level });

    public byte? GetPwmLevel(int slot)
    {
        var response = ControlTransferIn(VC.OUTPUT.PWM_LEVEL, (ushort)slot, 1);
        return response is { Length: >= 1 } ? Math.Min(response[0], (byte)2) : null;
    }

    /// <summary>
    /// Get current GPIO pin for an output. wValue = outputIndex.
    /// Returns pin number, or null on failure.
    /// </summary>
    public byte? GetOutputPin(int output)
    {
        var response = ControlTransferIn(VC.OUTPUT.PIN, (ushort)output, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    #region I2S Configuration

    /// <summary>
    /// Set output slot type (OUTPUT.TYPE, wValue = slot).
    /// Returns status byte (PinConfigResult codes), or 0xFF on transfer failure.
    /// An unknown type is InvalidPin, as 1.1.6 answered it.
    /// </summary>
    public byte SetOutputType(int slot, OutputSlotType type) =>
        Action(VC.OUTPUT.TYPE, (ushort)slot, (byte)type, LegacyStatusFamily.Pin, 0xFF, ValueIsInvalidPin);

    private static readonly Dictionary<LinkStatus, byte> ValueIsInvalidPin = new() { [LinkStatus.VcValue] = PinConfigResult.InvalidPin };

    /// <summary>
    /// Get current output type for a slot. wValue = slot index.
    /// </summary>
    public OutputSlotType? GetOutputType(int slot)
    {
        var response = ControlTransferIn(VC.OUTPUT.TYPE, (ushort)slot, 1);
        if (response == null || response.Length < 1) return null;
        return (OutputSlotType)response[0];
    }

    /// <summary>
    /// Set an I2S BCK (bit clock) pin. LRCLK is always BCK + 1. <paramref name="role"/>
    /// 0 = master/unified pair, 1 = slave pair (SPLIT mode only); it is the
    /// CLOCK.I2S_BCK_PIN address. Returns status byte, or 0xFF on transfer failure.
    /// </summary>
    public byte SetI2SBckPin(byte pin, byte role = 0) =>
        Action(VC.CLOCK.I2S_BCK_PIN, role, pin, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>
    /// Get a pair's I2S BCK pin (LRCLK = value + 1). <paramref name="role"/> 0 =
    /// master/unified, 1 = slave pair. Null on failure.
    /// </summary>
    public byte? GetI2SBckPin(byte role = 0)
    {
        var response = ControlTransferIn(VC.CLOCK.I2S_BCK_PIN, role, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    // ── I2S clock master/slave + clock-pin unified/split ─────────────────────

    /// <summary>Set the I2S clock mode (0x88; 0=master, 1=slave). Deferred fire-and-
    /// forget OUT; confirm via GetI2SClockMode / the slave status. False on failure.</summary>
    public bool SetI2SClockMode(byte mode) =>
        ControlTransferOut(VC.CLOCK.I2S_CLOCK_MODE, 0, new[] { (byte)(mode == 1 ? 1 : 0) }, wait: true);

    /// <summary>Live I2S clock mode (0x89). Null on transfer failure / unsupported.</summary>
    public byte? GetI2SClockMode()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_CLOCK_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>Read the 16-byte I2S slave-clock status (0x8A). Null on failure.</summary>
    public I2sSlaveStatus? GetI2SSlaveStatus()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_SLAVE_STATUS, 0, I2sSlaveStatus.WireSize);
        return r == null ? null : I2sSlaveStatus.FromBytes(r);
    }

    /// <summary>Set the I2S clock-pin mode (0xFE; 0=unified, 1=split). Synchronous IN
    /// returning a PIN_CONFIG_* status byte (0xFF on transfer failure).</summary>
    public byte SetI2SClockPinMode(byte mode) =>
        Action(VC.CLOCK.I2S_CLOCK_PIN_MODE, 0, (byte)(mode == 1 ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Live I2S clock-pin mode (0xFF). Null on failure / unsupported.</summary>
    public byte? GetI2SClockPinMode()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_CLOCK_PIN_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>
    /// Enable or disable master clock (MCK) output.
    /// Returns status byte, or 0xFF on transfer failure.
    /// </summary>
    public byte SetMckEnable(bool enabled) =>
        Action(VC.CLOCK.MCK_ENABLE, 0, (byte)(enabled ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>
    /// Get whether master clock (MCK) is enabled, or null on failure.
    /// </summary>
    public bool? GetMckEnable()
    {
        var response = ControlTransferIn(VC.CLOCK.MCK_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    /// <summary>
    /// Set MCK GPIO pin. MCK must be disabled first.
    /// Returns status byte, or 0xFF on transfer failure.
    /// </summary>
    public byte SetMckPin(byte pin) =>
        Action(VC.CLOCK.MCK_PIN, 0, pin, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>
    /// Get current MCK GPIO pin, or null on failure.
    /// </summary>
    public byte? GetMckPin()
    {
        var response = ControlTransferIn(VC.CLOCK.MCK_PIN, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Set MCK multiplier. Accepts 128 or 256 and encodes to the firmware's
    /// wire value (0 = 128x, 1 = 256x). Returns status byte, or 0xFF on
    /// transfer failure.
    /// </summary>
    public byte SetMckMultiplier(int multiplier) =>
        Action(VC.CLOCK.MCK_MULTIPLIER, 0, (byte)(multiplier == 256 ? 1 : 0), LegacyStatusFamily.Pin, 0xFF, ValueIsInvalidPin);

    /// <summary>
    /// Get current MCK multiplier (128 or 256), or null on failure.
    /// </summary>
    public int? GetMckMultiplier()
    {
        var response = ControlTransferIn(VC.CLOCK.MCK_MULTIPLIER, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] == 1 ? 256 : 128;
    }

    #endregion

    #region Volume Leveller

    public bool SetLevellerEnabled(bool enabled)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_ENABLE, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    public bool? GetLevellerEnabled()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    public bool SetLevellerAmount(float amount)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_AMOUNT, 0, BitConverter.GetBytes(amount));
    }

    public float? GetLevellerAmount()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_AMOUNT, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    public bool SetLevellerSpeed(int speed)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_SPEED, 0, new[] { (byte)speed });
    }

    public int? GetLevellerSpeed()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_SPEED, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    public bool SetLevellerMaxGain(float db)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_MAX_GAIN, 0, BitConverter.GetBytes(db));
    }

    public float? GetLevellerMaxGain()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_MAX_GAIN, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    public bool SetLevellerLookahead(bool enabled)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_LOOKAHEAD, 0, new[] { (byte)(enabled ? 1 : 0) });
    }

    public bool? GetLevellerLookahead()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_LOOKAHEAD, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    public bool SetLevellerGate(float db)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_GATE, 0, BitConverter.GetBytes(db));
    }

    public float? GetLevellerGate()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_GATE, 0, 4);
        if (response == null || response.Length < 4) return null;
        return BitConverter.ToSingle(response, 0);
    }

    // ── Multichannel DSP masks (V18/V19/V20) ──
    // Each SET carries the whole mask in the data payload and is re-sent in full
    // on every change (there is no incremental per-bit wire protocol). GETs read
    // the mask back via a data-IN stage. Bit spaces: leveller = input channels
    // (0..7), loudness = output channels (0..8), crossfeed = output pairs.

    /// <summary>Set the volume-leveller detector and apply channel masks (0xDE, V18).</summary>
    public bool SetLevellerMasks(byte detectorMask, byte applyMask)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_MASKS, 0,
            new[] { detectorMask, applyMask });
    }

    /// <summary>Get the leveller detector/apply masks (0xDF). Null on STALL/short read.</summary>
    public (byte detector, byte apply)? GetLevellerMasks()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_MASKS, 0, 2);
        if (response == null || response.Length < 2) return null;
        return (response[0], response[1]);
    }

    /// <summary>Set the per-output loudness compensation mask (0xFA, V19). uint16 LE.</summary>
    public bool SetLoudnessMask(ushort mask)
    {
        return ControlTransferOut(VC.DYN.LOUDNESS_MASK, 0, BitConverter.GetBytes(mask));
    }

    /// <summary>Get the per-output loudness mask (0xFB). Null on STALL/short read.</summary>
    public ushort? GetLoudnessMask()
    {
        var response = ControlTransferIn(VC.DYN.LOUDNESS_MASK, 0, 2);
        if (response == null || response.Length < 2) return null;
        return BitConverter.ToUInt16(response, 0);
    }

    /// <summary>Set the per-output-pair crossfeed mask (0xFC, V20). uint8; bit p = outputs 2p/2p+1.</summary>
    public bool SetCrossfeedOutputs(byte pairMask)
    {
        return ControlTransferOut(VC.FX.CROSSFEED_OUTPUTS, 0, new[] { pairMask });
    }

    /// <summary>Get the crossfeed output-pair mask (0xFD). Null on STALL/short read.</summary>
    public byte? GetCrossfeedOutputs()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_OUTPUTS, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    #endregion


    #region Notification Endpoint (Bulk IN, V7+ firmware)

    /// <summary>
    /// A packet from the transport's reader thread: the raw-packet event first
    /// (the Interrupt Monitor sees IDLE keep-alives, unknown event IDs and
    /// malformed packets too), then the decode.
    /// </summary>
    private void OnTransportNotification(object? sender, LinkNotification n)
    {
        var rawListeners = NotifyPacketReceived;
        if (rawListeners != null)
        {
            try { rawListeners(this, new NotifyPacket { Data = n.Packet, Timestamp = n.ReceivedAt, Origin = n.Origin }); }
            catch { /* a misbehaving subscriber must not break the reader */ }
        }

        try { ProcessNotifyPacket(n.Packet, n.Packet.Length, n.Origin); }
        catch { /* a malformed packet is not fatal */ }
    }

    private void ProcessNotifyPacket(byte[] buf, int len, ushort origin)
    {
        // 1-byte IDLE keep-alive: discard. Older v1 hosts also see this.
        if (len < 4) return;

        byte version = buf[0];
        byte eventId = buf[1];
        // buf[2] = flags (must be 0 in v2)
        // buf[3] = monotonic seq (gap = loss; could surface metric later)

        // v1 master-volume packet [0x01, 0, 0, 0, float_db_LE]: ignored — the
        // firmware also emits the v2 equivalent.
        if (version == 0x01 || eventId == 0x00) return;
        if (version != 0x02) return;

        switch (eventId)
        {
            case 0x02: // PARAM_CHANGED
                if (len < 12) return;
                ushort offset = BitConverter.ToUInt16(buf, 4);
                ushort size   = BitConverter.ToUInt16(buf, 6);
                var source    = (ParamSource)buf[8];
                if (12 + size > len) return;

                // EQ band change: offset inside WireBulkParams.eq[][], size 16.
                // Single source of truth for layout/decoding is BulkParamsParser.
                // GPIO knob changes will arrive here once firmware ships that feature.
                if (size == BulkParamsParser.WireBandSize
                    && offset >= BulkParamsParser.OffsetEq
                    && offset <  BulkParamsParser.OffsetEq
                                 + BulkParamsParser.WireMaxChannels
                                 * BulkParamsParser.WireMaxBands
                                 * BulkParamsParser.WireBandSize
                    && (offset - BulkParamsParser.OffsetEq)
                       % BulkParamsParser.WireBandSize == 0)
                {
                    int flat = (offset - BulkParamsParser.OffsetEq) / BulkParamsParser.WireBandSize;
                    int ch = flat / BulkParamsParser.WireMaxBands;
                    int b  = flat % BulkParamsParser.WireMaxBands;
                    // Map wire channel → app channel id; ignore changes on wire
                    // channels the app doesn't model (extra inputs 2..7 / padding).
                    int appCh = ChannelMap.WireToApp(ch, NumInputChannels);
                    if (appCh < 0) return;
                    // Parser expects the band entry at the given offset within the
                    // buffer. The notify packet places the payload at offset 12,
                    // so shift accordingly by passing the payload region.
                    var bandBuf = new byte[BulkParamsParser.WireBandSize];
                    Buffer.BlockCopy(buf, 12, bandBuf, 0, BulkParamsParser.WireBandSize);
                    var fp = BulkParamsParser.ParseBand(bandBuf, 0);
                    if (IsOwnEcho(appCh, b, fp)) return;
                    BandParamNotified?.Invoke(this, new BandParamNotification
                    {
                        Channel = appCh,
                        Band = b,
                        Params = fp,
                        Source = source,
                        Origin = origin
                    });
                }
                // Crossover band change (V11+): offset inside
                // WireBulkParams.crossovers (WireBandParams[11][4]), size 16.
                // Reports the LOCAL crossover band (0..3); the subscriber maps
                // it back to wire band 20..23 if needed.
                else if (size == BulkParamsParser.WireBandSize
                    && offset >= CrossoverWireOffset
                    && offset <  CrossoverWireOffset
                                 + BulkParamsParser.WireMaxChannels
                                 * CrossoverBandCount
                                 * BulkParamsParser.WireBandSize
                    && (offset - CrossoverWireOffset)
                       % BulkParamsParser.WireBandSize == 0)
                {
                    int flat = (offset - CrossoverWireOffset) / BulkParamsParser.WireBandSize;
                    int ch = flat / CrossoverBandCount;
                    int local = flat % CrossoverBandCount;
                    int appCh = ChannelMap.WireToApp(ch, NumInputChannels);
                    if (appCh < 0) return; // crossover only lives on output channels
                    var bandBuf = new byte[BulkParamsParser.WireBandSize];
                    Buffer.BlockCopy(buf, 12, bandBuf, 0, BulkParamsParser.WireBandSize);
                    var fp = BulkParamsParser.ParseBand(bandBuf, 0);
                    if (IsOwnEcho(appCh, CrossoverFilter.XoverBandBase + local, fp)) return;
                    XoverBandParamNotified?.Invoke(this, new BandParamNotification
                    {
                        Channel = appCh,
                        Band = local,
                        Params = fp,
                        Source = source,
                        Origin = origin
                    });
                }
                // Channel name change: offset is in WireBulkParams.channel_names range,
                // size is exactly WIRE_NAME_LEN (32).
                else if (size == WireChannelNameLen
                    && offset >= ChannelNamesWireOffset
                    && offset <  ChannelNamesWireOffset + BulkParamsParser.WireMaxChannels * WireChannelNameLen
                    && (offset - ChannelNamesWireOffset) % WireChannelNameLen == 0)
                {
                    int ch = (offset - ChannelNamesWireOffset) / WireChannelNameLen;
                    int appCh = ChannelMap.WireToApp(ch, NumInputChannels);
                    if (appCh < 0) return;
                    var name = System.Text.Encoding.UTF8.GetString(buf, 12, size).TrimEnd('\0');
                    ChannelNameNotified?.Invoke(this, new ChannelNameNotification
                    {
                        ChannelIndex = appCh,
                        Name = name,
                        Source = source,
                        Origin = origin
                    });
                }
                // Active input source switch: offset == input_config.input_source, size 1.
                else if (size == 1 && offset == InputSourceWireOffset)
                {
                    InputSourceNotified?.Invoke(this, (InputSource)buf[12]);
                }
                // User volume change: offset == user_volume.user_volume_db, size 4 (float dB).
                // Fires for both UAC1 host echoes (Source=Unknown) and our own
                // REQ_SET_USER_VOLUME writes (Source=HostSet).
                else if (size == 4 && offset == UserVolumeWireOffset)
                {
                    float db = BitConverter.ToSingle(buf, 12);
                    UserVolumeNotified?.Invoke(this, new UserVolumeNotification
                    {
                        Db = db,
                        Source = source,
                        Origin = origin
                    });
                }
                // Everything else (master volume, outputs, loudness, crossfeed,
                // leveller, psybass, I2S/ADAT/DAC/LG config, delays, preamp, …):
                // surface generically so the VM can keep those UIs live.
                else
                {
                    var payload = new byte[size];
                    Buffer.BlockCopy(buf, 12, payload, 0, size);
                    ParamChangedNotified?.Invoke(this, new ParamChangedNotification
                    {
                        Offset = offset,
                        Size = size,
                        Source = source,
                        Origin = origin,
                        Payload = payload
                    });
                }
                break;

            case 0x03: // BULK_INVALIDATED (also raised for a DSPi Link RESYNC)
                if (len < 5) return;
                // A restore or a board that rebooted behind a hub: the pin
                // generation proves nothing, so re-read regardless.
                PinMap.RequestRefresh(force: true);
                BulkInvalidated?.Invoke(this, (ParamSource)buf[4]);
                break;

            case 0x11: // PIN_MAP_CHANGED: [ver, evt, flags, seq, generation u32]
                PinMap.RequestRefresh();
                break;

            case 0x04: // PRESET_LOADED (followed by BULK_INVALIDATED)
                if (len < 5) return;
                PresetLoadedNotified?.Invoke(this, buf[4]);
                break;

            case 0x05: // INPUT_FORMAT — active USB input channel count changed
                if (len < 5) return;
                InputFormatNotified?.Invoke(this, buf[4]);
                break;

            case 0x0C: // CS_AUX: [ver, evt, flags, seq, slot, state, level_q8 LE, src]
                if (len < 9) return;
                CsAuxNotified?.Invoke(this, new CsAuxNotification(buf[4], buf[5] != 0, (ushort)(buf[6] | buf[7] << 8)));
                break;

            case 0x0D: // RTA_CONFIG: [ver, evt, flags, seq, RtaConfig(12) as applied, src]
                if (len < 17) return;
                RtaConfigNotified?.Invoke(this, new RtaConfigNotification(buf.AsSpan(4, 12).ToArray(), (ParamSource)buf[16], origin));
                break;

            case 0x0F: // INPUT_SOURCE_NAME: [ver, evt, flags, seq, source, src, 0, 0, name[32]]
                if (len < 8 + DeviceNameText.FieldLength) return;
                InputSourceNameNotified?.Invoke(this, new InputSourceNameNotification(
                    buf[4], DeviceNameText.Decode(buf.AsSpan(8, DeviceNameText.FieldLength)), (ParamSource)buf[5], origin));
                break;

            case 0x10: // DEVICE_NAME: [ver, evt, flags, seq, 0, src, 0, 0, name[32]]
                if (len < 8 + DeviceNameText.FieldLength) return;
                DeviceNameNotified?.Invoke(this, new DeviceNameNotification(
                    DeviceNameText.Decode(buf.AsSpan(8, DeviceNameText.FieldLength)), (ParamSource)buf[5], origin));
                break;

            case 0x07: // SIGGEN_STATE
            case 0x08: // ADAT (output) STATE
            case 0x09: // I2S_SLAVE_STATE
            case 0x0B: // ADAT_INPUT_STATE
                StatusEventNotified?.Invoke(this, eventId);
                break;

            case 0x0E: // SPDIF_FORMAT: format, data_type, muted, bs_flags
                if (len >= 8)
                    SpdifFormatNotified?.Invoke(this, new SpdifFormatNotification(buf[4], buf[5], buf[6] != 0, buf[7]));
                break;

            case 0x13: // BT_STATE (radio builds): link flags, play state, moved, return input
                BluetoothStateNotified?.Invoke(this, EventArgs.Empty);
                break;

            case 0x12: // RADIO (radio builds): a Wi-Fi state or reason changed
                RaiseRadioStateNotified();
                break;

            // Firmware 1.1.7 events with no view yet, passed over: on radio
            // builds 0x14 BT_NOW_PLAYING. Any other unknown event is ignored too.
        }
    }

    #endregion

    /// <summary>
    /// Fetch all DSP parameters (the WireBulkParams blob, 6136 bytes at V32).
    /// How depends on the link: over USB it is read in chunks (WinUSB caps a
    /// control transfer at 4096 bytes); over DSPi Link as one 0xA0, or from
    /// the hub's snapshot. Null on any failure; the caller retries the fetch.
    /// </summary>
    public byte[]? GetAllParams() => _transport.IsConnected ? _transport.ReadBulkParams() : null;

    // ── Test signal generator (0xA4–0xA8) ──

    /// <summary>Read the generator's caps (MEAS.SIGGEN_CAPS). Null if the board
    /// refuses it (no generator).</summary>
    public SiggenCaps? GetSiggenCaps()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_CAPS, 0, SiggenCaps.WireSize);
        return r == null ? null : SiggenCaps.FromBytes(r);
    }

    /// <summary>Read one signal type's descriptor (MEAS.SIGGEN_TYPE_DESC, wValue = type index).</summary>
    public SiggenTypeDesc? GetSiggenTypeDesc(int index)
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_TYPE_DESC, (ushort)(index & 0xFF), SiggenTypeDesc.WireSize);
        return r == null ? null : SiggenTypeDesc.FromBytes(r);
    }

    /// <summary>Read the applied siggen config (0xA5).</summary>
    public SiggenConfig? GetSiggenConfig()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_CONFIG, 0, SiggenConfig.WireSize);
        return r == null ? null : SiggenConfig.FromBytes(r);
    }

    /// <summary>Stage a siggen config (0xA4). Does NOT start playback — follow with
    /// SiggenControl(Start). Returns false if the firmware rejects (STALL).</summary>
    public bool SetSiggenConfig(SiggenConfig config) =>
        ControlTransferOut(VC.MEAS.SIGGEN_CONFIG, 0, config.ToBytes(), wait: true);

    /// <summary>Start/stop the generator: action = SiggenControl.Start/Stop/StopNow,
    /// MEAS.SIGGEN_START, SIGGEN_STOP (fade) or SIGGEN_STOP_NOW.</summary>
    public bool SiggenControl(byte action)
    {
        var command = action switch
        {
            Core.Models.SiggenControl.Start => VC.MEAS.SIGGEN_START,
            Core.Models.SiggenControl.Stop => VC.MEAS.SIGGEN_STOP,
            Core.Models.SiggenControl.StopNow => VC.MEAS.SIGGEN_STOP_NOW,
            _ => (VendorCommand?)null,
        };
        // Waited for, so a refusal over DSPi Link is reported (the Mac's setAndWait).
        return command is { } c && SetAndWait(c) == LinkStatus.Ok;
    }

    /// <summary>Read live generator status (0xA7). Null on STALL/failure.</summary>
    public SiggenStatus? GetSiggenStatus()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_STATUS, 0, SiggenStatus.WireSize);
        return r == null ? null : SiggenStatus.FromBytes(r);
    }

    #region Input Source (V7+)

    /// <summary>
    /// Set the active input source (USB or S/PDIF). Non-blocking: the
    /// firmware defers the hardware switch to its main loop and mutes
    /// output during the transition.
    /// </summary>
    public bool SetInputSource(InputSource source)
    {
        return ControlTransferOut(VC.INPUT.SOURCE, 0, new[] { (byte)source });
    }

    /// <summary>
    /// Get the currently active input source. Returns null if the firmware
    /// pre-dates V7 (USB STALL on unsupported request) or the transfer failed.
    /// </summary>
    public InputSource? GetInputSource()
    {
        var response = ControlTransferIn(VC.INPUT.SOURCE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return (InputSource)response[0];
    }

    /// <summary>
    /// Get the 16-byte S/PDIF receiver status packet.
    /// </summary>
    public SpdifRxStatus? GetSpdifRxStatus()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_STATUS, 0, 16);
        if (r == null || r.Length < 16) return null;
        return new SpdifRxStatus
        {
            State = (SpdifInputState)r[0],
            ActiveSource = (InputSource)r[1],
            LockCount = r[2],
            LossCount = r[3],
            SampleRate = BitConverter.ToUInt32(r, 4),
            ParityErrors = BitConverter.ToUInt32(r, 8),
            FifoFillPct = BitConverter.ToUInt16(r, 12),
            // Bytes 14-15 are reserved since 1.1.7 (spdif_input.h).
        };
    }

    /// <summary>
    /// Get the 24-byte IEC 60958 channel status block from the locked S/PDIF stream.
    /// Only meaningful when the receiver is in the LOCKED state.
    /// </summary>
    public byte[]? GetSpdifRxChannelStatus()
    {
        return ControlTransferIn(VC.INPUT.SPDIF_RX_CH_STATUS, 0, 24);
    }

    /// <summary>
    /// Get the GPIO pin configured for a S/PDIF receive input (index 0..2;
    /// there are always 3 selectable inputs sharing one receiver).
    /// </summary>
    public byte? GetSpdifRxPin(int index = 0)
    {
        var response = ControlTransferIn(VC.INPUT.SPDIF_RX_PIN, (ushort)(index & 0xFF), 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>Largest S/PDIF input count this client can represent. Firmware
    /// carried three before wire V28 and four from V28; the device reports its
    /// own count, so this only bounds the read and the returned array.</summary>
    public const int MaxSpdifInputs = 4;

    /// <summary>
    /// The S/PDIF input block (INPUT.SPDIF_RX_CONFIG, 3 + limit bytes): the
    /// build's input limit, the block switch, the block count, then one GPIO
    /// per input. While the block is on, inputs 0..count-1 hold their pins and
    /// are selectable; off, it holds none. Null if the board refuses it.
    /// </summary>
    public SpdifRxConfig? GetSpdifInputConfig()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_CONFIG, 0, 3 + MaxSpdifInputs);
        if (r == null || r.Length < 4) return null;
        int limit = Math.Max(1, Math.Min(Math.Min((int)r[0], MaxSpdifInputs), r.Length - 3));
        var pins = new byte[limit];
        Array.Copy(r, 3, pins, 0, limit);
        return new SpdifRxConfig(limit, r[1] != 0, Math.Clamp((int)r[2], 1, limit), pins);
    }

    /// <summary>Switch the S/PDIF input block on or off (INPUT.SPDIF_RX_ENABLE).
    /// On claims the pins of inputs 1..count as one unit (PinInUse/InvalidPin on
    /// a clash, nothing changes); off is refused (OutputActive) while a S/PDIF
    /// input is the active or pending source.</summary>
    public byte SetSpdifRxEnable(bool enable) =>
        Action(VC.INPUT.SPDIF_RX_ENABLE, 0, (byte)(enable ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Set the S/PDIF block count, 1..limit (INPUT.SPDIF_RX_COUNT).
    /// Settable while the block is off; a raise while on claims every new pin
    /// as one unit; a cut below the active or pending source is refused
    /// (OutputActive).</summary>
    public byte SetSpdifRxCount(int count) =>
        Action(VC.INPUT.SPDIF_RX_COUNT, 0, (byte)Math.Clamp(count, 1, MaxSpdifInputs), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Switch the I2S input block on or off (INPUT.I2S_RX_ENABLE). On
    /// reserves the clock pair and the counted data pins as one unit (PinInUse
    /// on a clash); the clocks start only when I2S is selected. Off is refused
    /// (OutputActive) while I2S is the active or pending source.</summary>
    public byte SetI2sInputEnable(bool enable) =>
        Action(VC.INPUT.I2S_RX_ENABLE, 0, (byte)(enable ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>The I2S input block switch, or null if the board refuses it.</summary>
    public bool? GetI2sInputEnable()
    {
        var r = ControlTransferIn(VC.INPUT.I2S_RX_ENABLE, 0, 1);
        return r is { Length: >= 1 } ? r[0] != 0 : null;
    }

    /// <summary>
    /// Change the S/PDIF RX GPIO pin. The pin number is encoded in wValue and the
    /// firmware returns a 1-byte status code (0 = success, 1 = invalid pin,
    /// 2 = pin in use, 3 = output active — must switch to USB first).
    /// Returns 0xFF on transfer failure.
    /// </summary>
    public byte SetSpdifRxPin(byte pin, int index = 0) =>
        Action(VC.INPUT.SPDIF_RX_PIN, (ushort)(index & 0xFF), pin, LegacyStatusFamily.Pin, 0xFF);

    // ── ADAT bulk output (V17+, RP2350 only) ──

    /// <summary>Enable/disable the ADAT optical output. Returns a
    /// <see cref="PinConfigResult"/> status byte (0xFF on transfer failure).
    /// Enabling validates the configured pin; RP2040 returns InvalidOutput.</summary>
    public byte SetAdatEnable(bool enable) =>
        Action(VC.OUTPUT.ADAT_TX_ENABLE, 0, (byte)(enable ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Configured ADAT enable flag (0/1). Null on transfer failure.</summary>
    public byte? GetAdatEnable()
    {
        var r = ControlTransferIn(VC.OUTPUT.ADAT_TX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>Set the ADAT data GPIO. 0xFF resets to the platform default
    /// (GPIO 12); every other value, GPIO 0 included, is that pin.
    /// Returns a <see cref="PinConfigResult"/> status byte (0xFF on failure).</summary>
    public byte SetAdatPin(byte pin) =>
        Action(VC.OUTPUT.ADAT_TX_PIN, 0, pin, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Configured ADAT data GPIO. Null on transfer failure.</summary>
    public byte? GetAdatPin()
    {
        var r = ControlTransferIn(VC.OUTPUT.ADAT_TX_PIN, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>Read the 8-byte live ADAT status (0xCE). Null on transfer failure.</summary>
    public AdatStatus? GetAdatStatus()
    {
        var r = ControlTransferIn(VC.OUTPUT.ADAT_TX_STATUS, 0, AdatStatus.WireSize);
        return r == null ? null : AdatStatus.FromBytes(r);
    }

    // ── Control surfaces + IR remote (0x84–0x8F, 0x9D/0x9E) ──────────────────
    //
    // Binding/name/IR-command SETs are deferred: the OUT (or write-as-read GET)
    // latches into a single-deep pending buffer and firmware immediately records
    // CS_STATUS_PENDING; the 1 kHz loop runs the apply and overwrites with the
    // real verdict. The host polls GetCsStatus until LastSlot names the op and
    // LastStatus leaves Pending. Every deferred op (binding, name, IR cmd, group,
    // macro header, macro step, save, revert) shares one LastStatus/LastSlot
    // channel — serialize them. LastSlot tags: the plain slot for a binding or
    // name, 0x40|idx for a group, 0x60|idx for a macro, 0x80|sub for an IR
    // command, 0xFF for save/revert.

    /// <summary>Read the caps header + type table (0x86 wValue 0xFFFF). Null if the
    /// firmware STALLs (older firmware without the feature). Request generously so a
    /// larger future type table still fits (parse is length-tolerant).</summary>
    public CsCapsHeader? GetCsCaps()
    {
        var r = ControlTransferIn(VC.CS.CAPS, 0, 64);
        return r == null ? null : CsCapsHeader.FromBytes(r);
    }

    /// <summary>Read one noun's 12-byte descriptor (0x86 wValue = noun index).</summary>
    public CsNounDesc? GetCsNounDesc(int noun)
    {
        var r = ControlTransferIn(VC.CS.NOUN_DESC, (ushort)(noun & 0xFF), CsNounDesc.WireSize);
        return r == null ? null : CsNounDesc.FromBytes(r);
    }

    /// <summary>Every slot's aux on/off flag and 8.8 level (0x05, wValue 0xFFFF;
    /// zeros on slots that hold no aux output). Null on transfer failure.</summary>
    public (bool[] On, ushort[] LevelQ8)? GetCsAuxStates()
    {
        var r = ControlTransferIn(VC.CS.AUX_ALL, 0, 3 * CsLimits.MaxBindings);
        if (r == null || r.Length < 3 * CsLimits.MaxBindings) return null;
        var on = new bool[CsLimits.MaxBindings];
        var level = new ushort[CsLimits.MaxBindings];
        for (int i = 0; i < CsLimits.MaxBindings; i++)
        {
            on[i] = r[i] != 0;
            level[i] = BitConverter.ToUInt16(r, CsLimits.MaxBindings + 2 * i);
        }
        return (on, level);
    }

    /// <summary>Switch an aux output on or off now (0x04). Not persisted; false if
    /// the slot holds no live aux output.</summary>
    public bool SetCsAuxState(int slot, bool on) =>
        ControlTransferOut(VC.CS.AUX_STATE, (ushort)(slot & 0xFF), new[] { (byte)(on ? 1 : 0) });

    /// <summary>Set a dimmable aux output's level now (0x06), 8.8 percent,
    /// clamped to 100 % by the device. AUX_PWM only.</summary>
    public bool SetCsAuxLevel(int slot, ushort levelQ8) =>
        ControlTransferOut(VC.CS.AUX_LEVEL, (ushort)(slot & 0xFF), BitConverter.GetBytes(levelQ8));

    /// <summary>Read the live 24-byte binding for a slot (0x85).</summary>
    public CsBinding? GetCsBinding(int slot)
    {
        var r = ControlTransferIn(VC.CS.BINDING, (ushort)(slot & 0xFF), CsBinding.WireSize);
        return r == null ? null : CsBinding.FromBytes(r);
    }

    /// <summary>Read the live 41-byte status packet (0x87). Null on transfer failure.
    /// A pre-caps-v6 firmware answers 32 bytes; the parse handles both.</summary>
    public CsStatusPacket? GetCsStatus()
    {
        var r = ControlTransferIn(VC.CS.STATUS, 0, 41);
        return r == null ? null : CsStatusPacket.FromBytes(r);
    }

    /// <summary>Read a slot's live name (0x8C), NUL-terminated. "" if unset.</summary>
    public string GetCsName(int slot) => TryGetCsName(slot) ?? "";

    /// <summary>As <see cref="GetCsName"/>, but null when the read failed
    /// rather than "" (which is also an unnamed slot).</summary>
    public string? TryGetCsName(int slot)
    {
        var r = ControlTransferIn(VC.CS.SLOT_NAME, (ushort)(slot & 0xFF), CsLimits.NameLen);
        if (r == null) return null;
        int len = System.Array.IndexOf(r, (byte)0);
        if (len < 0) len = r.Length;
        return System.Text.Encoding.UTF8.GetString(r, 0, len);
    }

    /// <summary>Read a live 16-byte IR command sub-slot (0x8E).</summary>
    public IrCommand? GetCsIrCommand(int sub)
    {
        var r = ControlTransferIn(VC.CS.IR_CMD, (ushort)(sub & 0xFF), IrCommand.WireSize);
        return r == null ? null : IrCommand.FromBytes(r);
    }

    /// <summary>Poll GetCsStatus until the deferred op for <paramref name="expectedSlot"/>
    /// resolves (LastSlot matches and LastStatus != Pending), or a ~600 ms budget
    /// elapses. Returns the resolved CS status byte (or Pending if it never settled,
    /// 0xFF on a status-read failure). Blocks — call off the UI thread.</summary>
    public byte PollCsDeferred(byte expectedSlot)
    {
        for (int i = 0; i < 30; i++)
        {
            var st = GetCsStatus();
            if (st == null) return 0xFF;
            if (st.LastSlot == expectedSlot && st.LastStatus != CsStatus.Pending)
                return st.LastStatus;
            System.Threading.Thread.Sleep(20);
        }
        return CsStatus.Pending;
    }

    /// <summary>Stage a binding (0x84 OUT) and wait for the deferred apply. Returns
    /// the CS status byte.</summary>
    public byte SetCsBinding(int slot, CsBinding binding)
    {
        if (!ControlTransferOut(VC.CS.BINDING, (ushort)(slot & 0xFF), binding.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(slot & 0xFF));
    }

    /// <summary>Stage a slot name (0x8B OUT). Empty clears the name (single NUL —
    /// an empty payload is rejected). Truncated to 31 UTF-8 bytes + NUL.</summary>
    public byte SetCsName(int slot, string name)
    {
        byte[] payload;
        if (string.IsNullOrEmpty(name))
        {
            payload = new byte[] { 0 };
        }
        else
        {
            var raw = System.Text.Encoding.UTF8.GetBytes(name);
            int len = System.Math.Min(raw.Length, CsLimits.NameLen - 1);
            payload = new byte[len + 1];
            System.Array.Copy(raw, payload, len);
            // payload[len] stays 0 (NUL terminator)
        }
        if (!ControlTransferOut(VC.CS.SLOT_NAME, (ushort)(slot & 0xFF), payload))
            return 0xFF;
        return PollCsDeferred((byte)(slot & 0xFF));
    }

    /// <summary>Stage an IR command sub-slot (0x8D OUT) and wait for the apply.
    /// The poll key is 0x80|sub.</summary>
    public byte SetCsIrCommand(int sub, IrCommand cmd)
    {
        if (!ControlTransferOut(VC.CS.IR_CMD, (ushort)(sub & 0xFF), cmd.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(CsLimits.LastSlotIrFlag | (sub & 0x7F)));
    }

    /// <summary>Persist the whole live config to flash (0x9D) and wait for the
    /// deferred write (poll key 0xFF).</summary>
    public byte CsSave()
    {
        if (SetAndWait(VC.CS.SAVE) != LinkStatus.Ok) return 0xFF;
        return PollCsDeferred(CsLimits.LastSlotSave);
    }

    /// <summary>Discard the live preview and re-apply the stored config (0x9E).</summary>
    public byte CsRevert()
    {
        if (SetAndWait(VC.CS.REVERT) != LinkStatus.Ok) return 0xFF;
        return PollCsDeferred(CsLimits.LastSlotSave);
    }

    // ── Control-surface groups and macros (0x20–0x26, caps v9) ───────────────

    /// <summary>Read one live 40-byte target group (0x21). Null on transfer failure
    /// or a pre-caps-v9 firmware (which STALLs).</summary>
    public CsGroup? GetCsGroup(int idx)
    {
        var r = ControlTransferIn(VC.CS.GROUP, (ushort)(idx & 0xFF), CsGroup.WireSize);
        return r == null ? null : CsGroup.FromBytes(r);
    }

    /// <summary>Stage a target group (0x20 OUT) and wait for the deferred apply.
    /// The poll key is 0x40|idx. An all-zero record clears the slot.</summary>
    public byte SetCsGroup(int idx, CsGroup group)
    {
        if (!ControlTransferOut(VC.CS.GROUP, (ushort)(idx & 0xFF), group.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(CsLimits.LastSlotGroupFlag | (idx & 0x3F)));
    }

    /// <summary>Read one live 132-byte macro, steps included (0x23).</summary>
    public CsMacro? GetCsMacro(int idx)
    {
        var r = ControlTransferIn(VC.CS.MACRO, (ushort)(idx & 0xFF), CsMacro.WireSize);
        return r == null ? null : CsMacro.FromBytes(r);
    }

    /// <summary>Stage a macro header — name and step count (0x22 OUT). Poll key
    /// 0x60|idx. Write the steps first so a concurrent fire never sees a count
    /// past the written steps.</summary>
    public byte SetCsMacroHeader(int idx, CsMacro macro)
    {
        byte key = (byte)(CsLimits.LastSlotMacroFlag | (idx & 0x1F));
        return SetCsDeferredWithRetry(VC.CS.MACRO_HEADER, (ushort)(idx & 0xFF),
                                      macro.HeaderToBytes(), key);
    }

    /// <summary>Stage one macro step (0x24 OUT, wValue = (step &lt;&lt; 8) | macro).
    /// An all-zero record clears it. Poll key 0x60|macro, shared with the header.</summary>
    public byte SetCsMacroStep(int idx, int step, CsMacroStep value)
    {
        ushort wValue = (ushort)(((step & 0xFF) << 8) | (idx & 0xFF));
        byte key = (byte)(CsLimits.LastSlotMacroFlag | (idx & 0x1F));
        return SetCsDeferredWithRetry(VC.CS.MACRO_STEP, wValue, value.ToBytes(), key);
    }

    /// <summary>Stage a deferred CS SET, retrying on BUSY. Writing a whole macro
    /// is a burst of same-key SETs, and the poll can only key off the shared
    /// LastStatus/LastSlot pair: if the firmware hasn't picked up the previous
    /// handoff yet, the poll can read that one's verdict and let the next SET land
    /// on a still-occupied pending slot. BUSY explicitly means "retry shortly".</summary>
    private byte SetCsDeferredWithRetry(VendorCommand request, ushort wValue, byte[] payload, byte pollKey)
    {
        byte status = CsStatus.Busy;
        for (int attempt = 0; attempt < 4 && status == CsStatus.Busy; attempt++)
        {
            if (attempt > 0) System.Threading.Thread.Sleep(10);
            if (!ControlTransferOut(request, wValue, payload)) return 0xFF;
            status = PollCsDeferred(pollKey);
        }
        return status;
    }

    /// <summary>Fire a macro (0x25). Immediate, not deferred: false means the
    /// firmware STALLed (bad index or step count), with the reason left in the
    /// status packet.</summary>
    public bool CsMacroFire(int idx) =>
        SetAndWait(VC.CS.MACRO_FIRE, (ushort)(idx & 0xFF)) == LinkStatus.Ok;

    /// <summary>Cancel the running macro (0x25 wValue 0xFFFF). Remaining steps are
    /// dropped; anything already dispatched stands.</summary>
    public void CsMacroCancel() =>
        Set(VC.CS.MACRO_CANCEL);

    /// <summary>Read the 24-byte group/macro status packet (0x26). Null on a
    /// pre-caps-v9 firmware.</summary>
    public CsExtStatusPacket? GetCsExtStatus()
    {
        var r = ControlTransferIn(VC.CS.EXT_STATUS, 0, CsExtStatusPacket.WireSize);
        return r == null ? null : CsExtStatusPacket.FromBytes(r);
    }

    // -- Control-surface I2C display (0x27-0x2B, caps v10) --------------------

    /// <summary>Read the display config and the device's own page / model limits
    /// (0x28). Null on transfer failure or a pre-v10 firmware, which STALLs.</summary>
    public CsDisplayCfgRead? GetCsDisplayCfg()
    {
        // The 1.1.6 reply was the 4-byte caps then the 12-byte config; 1.1.7
        // splits them into CS.DISPLAY_CAPS and CS.DISPLAY_CONFIG.
        if (ControlTransferIn(VC.CS.DISPLAY_CAPS, 0, 4) is not { Length: >= 4 } caps) return null;
        if (ControlTransferIn(VC.CS.DISPLAY_CONFIG, 0, CsDisplayCfg.GetWireSize - 4) is not { } cfg) return null;
        return CsDisplayCfgRead.FromBytes([.. caps.AsSpan(0, 4), .. cfg]);
    }

    /// <summary>Read one live 4-byte page record (0x2A).</summary>
    public CsDisplayPage? GetCsDisplayPage(int index)
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_PAGE, (ushort)(index & 0xFF), CsDisplayPage.WireSize);
        return r == null ? null : CsDisplayPage.FromBytes(r);
    }

    /// <summary>Read the live 8-byte panel state (0x2B): whether it came up, what
    /// it is showing, and the running I2C abort count.</summary>
    public CsDisplayStatus? GetCsDisplayStatus()
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_STATUS, 0, CsDisplayStatus.WireSize);
        return r == null ? null : CsDisplayStatus.FromBytes(r);
    }

    /// <summary>Stage the display config (0x27 OUT) and wait for the deferred
    /// apply, which reports under the bare 0x50 tag.</summary>
    public byte SetCsDisplayCfg(CsDisplayCfg cfg)
    {
        if (!ControlTransferOut(VC.CS.DISPLAY_CONFIG, 0, cfg.ToBytes()))
            return CsStatus.Busy;
        return PollCsDeferred(CsLimits.LastSlotDisplayFlag);
    }

    /// <summary>Stage one display page (0x29 OUT; an all-zero record clears it) and
    /// wait for the apply, reported under 0x50 | page.</summary>
    public byte SetCsDisplayPage(int index, CsDisplayPage page)
    {
        if (!ControlTransferOut(VC.CS.DISPLAY_PAGE, (ushort)(index & 0xFF), page.ToBytes()))
            return CsStatus.Busy;
        return PollCsDeferred((byte)(CsLimits.LastSlotDisplayFlag | (index & 0x0F)));
    }

    /// <summary>Arm IR learn (0x8F wValue=1). False if the firmware STALLs (no live
    /// IR receiver → CS_STATUS_NO_IR).</summary>
    public bool CsIrLearnArm() =>
        SetAndWait(VC.CS.IR_LEARN_ARM) == LinkStatus.Ok;

    /// <summary>Cancel IR learn (0x8F wValue=0).</summary>
    public void CsIrLearnCancel() =>
        Set(VC.CS.IR_LEARN_CANCEL);

    /// <summary>Read the IR-learn result (0x8F wValue=2). Null on transfer failure.</summary>
    public CsIrLearnResult? CsIrLearnRead()
    {
        var r = ControlTransferIn(VC.CS.IR_LEARN_STATUS, 0, CsIrLearnResult.WireSize);
        return r == null ? null : CsIrLearnResult.FromBytes(r);
    }

    // ── UART / I2C control interfaces (0xF5–0xF9) ────────────────────────────

    /// <summary>Read the persisted UART control-interface config (0xF6). Null if
    /// the firmware STALLs (older firmware without the feature).</summary>
    public UartCtrlConfig? GetUartCtrlConfig()
    {
        var r = ControlTransferIn(VC.XPORT.UART_CONFIG, 0, UartCtrlConfig.WireSize);
        return r == null ? null : UartCtrlConfig.FromBytes(r);
    }

    /// <summary>Read the persisted I2C control-interface config (0xF8).</summary>
    public I2cCtrlConfig? GetI2cCtrlConfig()
    {
        var r = ControlTransferIn(VC.XPORT.I2C_CONFIG, 0, I2cCtrlConfig.WireSize);
        return r == null ? null : I2cCtrlConfig.FromBytes(r);
    }

    /// <summary>Read the live control-interface status (0xF9). Null on failure.</summary>
    public CtrlIfaceStatus? GetCtrlIfaceStatus()
    {
        var r = ControlTransferIn(VC.XPORT.STATUS, 0, CtrlIfaceStatus.WireSize);
        return r == null ? null : CtrlIfaceStatus.FromBytes(r);
    }

    /// <summary>Apply a UART control-interface config (0xF5 OUT, USB only). The
    /// apply is deferred + flash-persisted on the firmware's main loop, so this
    /// waits then reads the authoritative PIN_CONFIG_* outcome via 0xF9. Returns
    /// 0xFF on a transfer failure. Blocking — call off the UI thread.</summary>
    public byte SetUartCtrlConfig(UartCtrlConfig config)
    {
        // 1.1.7 refuses a bad baud or pin at once and leaves XPORT.STATUS alone,
        // so the status read below would report the previous apply.
        if (CtrlIfaceRefusal(SetAndWait(VC.XPORT.UART_CONFIG, 0, config.ToBytes())) is { } refused)
            return refused;
        System.Threading.Thread.Sleep(250); // deferred apply + ~45 ms flash blackout
        var st = GetCtrlIfaceStatus();
        return st?.UartLastStatus ?? (byte)0xFF;
    }

    /// <summary>Apply an I2C control-interface config (0xF7 OUT, USB only). Deferred
    /// apply; outcome read back via 0xF9 (I2cLastStatus).</summary>
    public byte SetI2cCtrlConfig(I2cCtrlConfig config)
    {
        if (CtrlIfaceRefusal(SetAndWait(VC.XPORT.I2C_CONFIG, 0, config.ToBytes())) is { } refused)
            return refused;
        System.Threading.Thread.Sleep(250);
        var st = GetCtrlIfaceStatus();
        return st?.I2cLastStatus ?? (byte)0xFF;
    }

    /// <summary>The PIN_CONFIG_* byte the Settings page words for a refused
    /// control-interface SET (VC_ERR_VALUE becomes INVALID_PARAM, the pin errors
    /// their pin codes), 0xFF for no verdict, or null when the board accepted it.</summary>
    internal static byte? CtrlIfaceRefusal(LinkStatus status) =>
        status == LinkStatus.Ok ? null : LegacyStatus.FromRefusal(LegacyStatusFamily.Pin, status) ?? 0xFF;

    // ── Stereo upmixer (0x4A–0x4E, RP2350 only) ──────────────────────────────

    /// <summary>Apply a whole upmix config atomically (0x4A, 44 bytes).</summary>
    public bool SetUpmixConfig(UpmixConfig cfg) =>
        ControlTransferOut(VC.FX.UPMIX_CONFIG, 0, cfg.ToBytes());

    /// <summary>Read the applied upmix config (0x4B). Null on STALL/failure;
    /// on RP2040 the read succeeds but every field is zero.</summary>
    public UpmixConfig? GetUpmixConfig()
    {
        var r = ControlTransferIn(VC.FX.UPMIX_CONFIG, 0, UpmixConfig.WireSize);
        return r == null ? null : UpmixConfig.FromBytes(r);
    }

    /// <summary>Set one upmix param of <paramref name="profile"/> (wValue).
    /// Everything travels as a float, including enable and the mode params.</summary>
    public bool SetUpmixParam(int profile, ushort paramId, float value) =>
        UpmixParamCommand(paramId) is { } c && ControlTransferOut(c, (ushort)profile, BitConverter.GetBytes(value));

    /// <summary>Both halves of one upmixer v2 profile (CONFIG 44 B + CONFIG_EXT
    /// 36 B). Null on a failed read.</summary>
    public UpmixProfile? GetUpmixProfile(int profile)
    {
        var b = ControlTransferIn(VC.FX.UPMIX_CONFIG, (ushort)profile, Upmix.BaseSize);
        var e = ControlTransferIn(VC.FX.UPMIX_CONFIG_EXT, (ushort)profile, Upmix.ExtSize);
        if (b == null || e == null) return null;
        return UpmixProfile.Defaults.WithBase(b)?.WithExt(e);
    }

    /// <summary>Write a whole profile. The extension goes first so a profile
    /// being switched on already has its sources and routes when the base
    /// packet's enable lands.</summary>
    public bool SetUpmixProfile(int profile, UpmixProfile p) =>
        ControlTransferOut(VC.FX.UPMIX_CONFIG_EXT, (ushort)profile, p.ExtBytes())
        & ControlTransferOut(VC.FX.UPMIX_CONFIG, (ushort)profile, p.BaseBytes());

    /// <summary>FX.UPMIX_ROUTE, wValue = profile &lt;&lt; 8 | generated channel.</summary>
    public bool SetUpmixRoute(int profile, int gen, UpmixRoute route) =>
        ControlTransferOut(VC.FX.UPMIX_ROUTE, (ushort)(profile << 8 | gen), route.ToBytes());

    /// <summary>Live upmixer telemetry (32 bytes). Poll while the window is open.</summary>
    public UpmixStatus? GetUpmixStatus()
    {
        var r = ControlTransferIn(VC.FX.UPMIX_STATUS, 0, UpmixStatus.WireSize);
        return r == null ? null : UpmixStatus.FromBytes(r);
    }

    // ── Psychoacoustic bass (0x30–0x3D) ──────────────────────────────────────

    private bool SetPsybassFloat(VendorCommand req, float value) =>
        ControlTransferOut(req, 0, BitConverter.GetBytes(value));

    private float? GetPsybassFloat(VendorCommand req)
    {
        var r = ControlTransferIn(req, 0, 4);
        return r != null && r.Length >= 4 ? BitConverter.ToSingle(r, 0) : (float?)null;
    }

    public bool SetPsybassEnabled(bool on) =>
        ControlTransferOut(VC.FX.PSYBASS_ENABLE, 0, new[] { on ? (byte)1 : (byte)0 });

    /// <summary>Read psybass enable (0x31). Null if the firmware STALLs (feature
    /// unsupported / pre-V23).</summary>
    public bool? GetPsybassEnabled()
    {
        var r = ControlTransferIn(VC.FX.PSYBASS_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] != 0 : (bool?)null;
    }

    public bool SetPsybassCutoff(float hz) => SetPsybassFloat(VC.FX.PSYBASS_CUTOFF, hz);
    public float? GetPsybassCutoff() => GetPsybassFloat(VC.FX.PSYBASS_CUTOFF);
    public bool SetPsybassHarmonics(float db) => SetPsybassFloat(VC.FX.PSYBASS_HARMONICS, db);
    public float? GetPsybassHarmonics() => GetPsybassFloat(VC.FX.PSYBASS_HARMONICS);
    public bool SetPsybassDrive(float db) => SetPsybassFloat(VC.FX.PSYBASS_DRIVE, db);
    public float? GetPsybassDrive() => GetPsybassFloat(VC.FX.PSYBASS_DRIVE);
    public bool SetPsybassCharacter(float pct) => SetPsybassFloat(VC.FX.PSYBASS_CHARACTER, pct);
    public float? GetPsybassCharacter() => GetPsybassFloat(VC.FX.PSYBASS_CHARACTER);
    public bool SetPsybassOriginal(float db) => SetPsybassFloat(VC.FX.PSYBASS_ORIGINAL, db);
    public float? GetPsybassOriginal() => GetPsybassFloat(VC.FX.PSYBASS_ORIGINAL);

    public bool SetPsybassMask(ushort mask) =>
        ControlTransferOut(VC.FX.PSYBASS_MASK, 0,
            new[] { (byte)(mask & 0xFF), (byte)(mask >> 8) });

    public ushort? GetPsybassMask()
    {
        var r = ControlTransferIn(VC.FX.PSYBASS_MASK, 0, 2);
        return r != null && r.Length >= 2 ? BitConverter.ToUInt16(r, 0) : (ushort?)null;
    }

    // ── Subharmonic synthesizer (0x10–0x1F, 0x2C–0x2F, 0xA9–0xAE) ──────────────

    private bool SetFloat(VendorCommand req, float value) => ControlTransferOut(req, 0, BitConverter.GetBytes(value));

    private float? GetFloat(VendorCommand req, ushort value = 0)
    {
        var r = ControlTransferIn(req, value, 4);
        return r != null && r.Length >= 4 ? BitConverter.ToSingle(r, 0) : (float?)null;
    }

    private bool SetByte(VendorCommand req, byte value) => ControlTransferOut(req, 0, new[] { value });

    private byte? GetByte(VendorCommand req, ushort value = 0)
    {
        var r = ControlTransferIn(req, value, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public bool SetSubharmEnabled(bool on) => SetByte(VC.FX.SUBHARM_ENABLE, on ? (byte)1 : (byte)0);
    /// <summary>Null if the firmware STALLs (pre-V29).</summary>
    public bool? GetSubharmEnabled() => GetByte(VC.FX.SUBHARM_ENABLE) is { } b ? b != 0 : null;
    public bool SetSubharmLow(float db) => SetFloat(VC.FX.SUBHARM_LOW, db);
    public float? GetSubharmLow() => GetFloat(VC.FX.SUBHARM_LOW);
    public bool SetSubharmHigh(float db) => SetFloat(VC.FX.SUBHARM_HIGH, db);
    public float? GetSubharmHigh() => GetFloat(VC.FX.SUBHARM_HIGH);
    public bool SetSubharmTop(float db) => SetFloat(VC.FX.SUBHARM_TOP, db);
    public float? GetSubharmTop() => GetFloat(VC.FX.SUBHARM_TOP);
    public bool SetSubharmBoost(float db) => SetFloat(VC.FX.SUBHARM_BOOST, db);
    public float? GetSubharmBoost() => GetFloat(VC.FX.SUBHARM_BOOST);
    public bool SetSubharmSelectDepth(float pct) => SetFloat(VC.FX.SUBHARM_DEPTH, pct);
    public float? GetSubharmSelectDepth() => GetFloat(VC.FX.SUBHARM_DEPTH);
    public bool SetSubharmSelectHold(float ms) => SetFloat(VC.FX.SUBHARM_HOLD, ms);
    public float? GetSubharmSelectHold() => GetFloat(VC.FX.SUBHARM_HOLD);
    public bool SetSubharmCeiling(float dbfs) => SetFloat(VC.FX.SUBHARM_CEILING, dbfs);
    public float? GetSubharmCeiling() => GetFloat(VC.FX.SUBHARM_CEILING);
    public bool SetSubharmSelectMode(int mode) =>
        SetByte(VC.FX.SUBHARM_SELECT, (byte)Math.Clamp(mode, 0, SubharmSelectMode.Max));
    public int? GetSubharmSelectMode() =>
        GetByte(VC.FX.SUBHARM_SELECT) is { } b ? Math.Min((int)b, SubharmSelectMode.Max) : null;
    public bool SetSubharmLinkPairs(bool linked) => SetByte(VC.FX.SUBHARM_LINK, linked ? (byte)1 : (byte)0);
    public bool? GetSubharmLinkPairs() => GetByte(VC.FX.SUBHARM_LINK) is { } b ? b != 0 : null;
    /// <summary>Runtime-only monitoring aid: masked outputs carry the sub with
    /// the program removed. Never saved, so clear it when the window closes.</summary>
    public bool SetSubharmSolo(bool solo) => SetByte(VC.FX.SUBHARM_SOLO, solo ? (byte)1 : (byte)0);
    public bool? GetSubharmSolo() => GetByte(VC.FX.SUBHARM_SOLO) is { } b ? b != 0 : null;

    public bool SetSubharmMask(ushort mask) =>
        ControlTransferOut(VC.FX.SUBHARM_MASK, 0, new[] { (byte)(mask & 0xFF), (byte)(mask >> 8) });

    public ushort? GetSubharmMask()
    {
        var r = ControlTransferIn(VC.FX.SUBHARM_MASK, 0, 2);
        return r != null && r.Length >= 2 ? BitConverter.ToUInt16(r, 0) : (ushort?)null;
    }

    /// <summary>The worst-case gain of the live configuration (dB, 0 while
    /// disabled), computed by the firmware on each GET, so it may follow a SET
    /// at once. Cutting the preamp by this much is an exact fix.</summary>
    public float? GetSubharmHeadroom() => GetFloat(VC.FX.SUBHARM_HEADROOM);

    /// <summary>A decaying peak of the synthesized sub per output, normalized to
    /// 0..1 like the status peaks. A short read keeps the entries that arrived.</summary>
    public float[]? GetSubharmMeter(int outputs)
    {
        if (outputs <= 0) return null;
        var r = ControlTransferIn(VC.FX.SUBHARM_METER, 0, outputs * 2);
        if (r == null || r.Length < 2) return null;
        var levels = new float[Math.Min(outputs, r.Length / 2)];
        for (int i = 0; i < levels.Length; i++)
            levels[i] = BitConverter.ToUInt16(r, i * 2) / SubharmLimits.MeterFullScale;
        return levels;
    }

    // ── Tube modeller (0x3E/0x3F) ─────────────────────────────────────────────

    /// <summary>Sets one tube parameter (<see cref="TubeParam"/>); every value
    /// is a float32, the bools, mask and enums included.</summary>
    public bool SetTubeParam(ushort index, float value) =>
        TubeParamCommand(index) is { } c && ControlTransferOut(c, 0, BitConverter.GetBytes(value));

    /// <summary>Null when the GET STALLs (bad index, or firmware before V31).</summary>
    public float? GetTubeParam(ushort index) => TubeParamCommand(index) is { } c ? GetFloat(c) : null;

    // ── Output limiter (0x81) ─────────────────────────────────────────────────

    /// <summary>Sets one limiter parameter (<see cref="LimiterParam"/>) on an
    /// output, or on every output with <see cref="LimiterParam.AllOutputs"/>.
    /// A linked output's SET reaches its whole group in the firmware.</summary>
    public bool SetLimiterParam(int output, byte index, float value) =>
        LimiterParamCommand(index) is { } c && ControlTransferOut(c, (ushort)(output & 0xFF), BitConverter.GetBytes(value));

    /// <summary>Null when the GET STALLs (bad output or index, or pre-V32).</summary>
    public float? GetLimiterParam(int output, byte index) =>
        output is >= 0 and < 0xFF && LimiterParamCommand(index) is { } c ? GetFloat(c, (ushort)output) : null;

    /// <summary>Gain reduction per output in dB (0 = none), from the 0.01 dB
    /// meter block.</summary>
    public float[]? GetLimiterMeter(int outputs)
    {
        if (outputs <= 0) return null;
        var r = ControlTransferIn(VC.DYN.LIMITER_METERS, 0, outputs * 2);
        if (r == null || r.Length < 2) return null;
        var gr = new float[Math.Min(outputs, r.Length / 2)];
        for (int i = 0; i < gr.Length; i++) gr[i] = BitConverter.ToUInt16(r, i * 2) / 100f;
        return gr;
    }

    /// <summary>The limiter status block: whether any limiter is engaged, the
    /// lookahead and block sizes in samples, and the output count. Reading it
    /// feature-detects the limiter.</summary>
    public (bool Engaged, int LookaheadSamples, int BlockSamples, int Outputs)? GetLimiterStatus()
    {
        var r = ControlTransferIn(VC.DYN.LIMITER_STATUS, 0, 4);
        if (r == null || r.Length < 4) return null;
        return (r[0] != 0, r[1], r[2], r[3]);
    }

    // ── Core 1, build info, LG Sound Sync status ──────────────────────────────

    /// <summary>Core 1 mode: 0 idle, 2 EQ worker (1, PDM, is retired).</summary>
    public int? GetCore1Mode() => GetByte(VC.SYS.CORE1_MODE);

    /// <summary>The firmware's git describe and build date, for people only.</summary>
    public (string Describe, string Date)? GetBuildInfo()
    {
        var r = ControlTransferIn(VC.SYS.BUILD_INFO, 0, 64);
        if (r == null || r.Length < 48) return null;
        static string Text(byte[] b, int start, int length)
        {
            int end = start;
            while (end < Math.Min(start + length, b.Length) && b[end] != 0) end++;
            return System.Text.Encoding.ASCII.GetString(b, start, end - start);
        }
        return (Text(r, 0, 48), r.Length >= 60 ? Text(r, 48, 12) : "");
    }

    /// <summary>LG Sound Sync runtime status: enabled, a TV present, its volume
    /// (0..100, or 0xFF before the first decode) and mute.</summary>
    public (bool Enabled, bool Present, byte Volume, bool Muted)? GetLgSoundSyncStatus()
    {
        var r = ControlTransferIn(VC.INPUT.LG_SOUND_SYNC_STATUS, 0, 16);
        if (r == null || r.Length < 4) return null;
        return (r[0] != 0, r[1] != 0, r[2], r[3] != 0);
    }

    // ── ADAT input (0x68–0x6E, RP2350) ───────────────────────────────────────

    /// <summary>Enable/disable the ADAT input (0x68). Returns a PIN_CONFIG_* status
    /// byte (0xFF on transfer failure). Enabling without a pin → InvalidPin; RP2040
    /// → InvalidOutput.</summary>
    public byte SetAdatInputEnable(bool enable) =>
        Action(VC.INPUT.ADAT_RX_ENABLE, 0, (byte)(enable ? 1 : 0), LegacyStatusFamily.Pin, 0xFF, StateIsPinInUse);

    /// <summary>1.1.6 answered PIN_IN_USE where 1.1.7 says VC_ERR_STATE (legacy_map.json).</summary>
    private static readonly Dictionary<LinkStatus, byte> StateIsPinInUse = new() { [LinkStatus.VcState] = PinConfigResult.PinInUse };

    /// <summary>Configured ADAT-input enable (0x69). Null on transfer failure (used
    /// as the feature probe — pre-V24/RP2040 firmware STALLs).</summary>
    public bool? GetAdatInputEnable()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] != 0 : (bool?)null;
    }

    /// <summary>Set the ADAT-input RX GPIO (0x6A; 0xFF clears). PIN_CONFIG_* status.</summary>
    public byte SetAdatInputPin(byte pin) =>
        Action(VC.INPUT.ADAT_RX_PIN, 0, pin, LegacyStatusFamily.Pin, 0xFF, StateIsPinInUse);

    /// <summary>Configured ADAT-input RX GPIO (0x6B; 0xFF = unset). Null on failure.</summary>
    public byte? GetAdatInputPin()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_PIN, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>Set the ADAT-input clock mode (0x6C; 0=master, 1=slave; deferred).</summary>
    public byte SetAdatInputClockMode(byte mode) =>
        Action(VC.INPUT.ADAT_RX_CLOCK_MODE, 0, (byte)(mode == 1 ? 1 : 0), LegacyStatusFamily.Pin, 0xFF);

    /// <summary>Live ADAT-input clock mode (0x6D). Null on failure.</summary>
    public byte? GetAdatInputClockMode()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_CLOCK_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    /// <summary>Read the 20-byte live ADAT-input status (0x6E). Null on failure.</summary>
    public AdatInputStatus? GetAdatInputStatus()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_STATUS, 0, AdatInputStatus.WireSize);
        return r == null ? null : AdatInputStatus.FromBytes(r);
    }

    /// <summary>
    /// Get the GPIO pin for an I2S input data line / stereo pair (V12+; pair
    /// 0..3 on RP2350, 0 on RP2040).
    /// </summary>
    public byte? GetI2sRxPin(int pair = 0)
    {
        var response = ControlTransferIn(VC.INPUT.I2S_RX_PIN, (ushort)(pair & 0xFF), 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Change the I2S input data GPIO pin for a stereo pair (V12+). Encodes
    /// (pair&lt;&lt;8)|gpio in wValue; firmware returns a 1-byte
    /// <see cref="PinConfigResult"/> status. Returns 0xFF on transfer failure.
    /// </summary>
    public byte SetI2sRxPin(byte pin, int pair = 0) =>
        Action(VC.INPUT.I2S_RX_PIN, (ushort)(pair & 0xFF), pin, LegacyStatusFamily.Pin, 0xFF);

    /// <summary>
    /// Get the active I2S input channel count (2/4/6/8). Null on STALL/failure.
    /// </summary>
    public byte? GetI2sInputChannels()
    {
        var response = ControlTransferIn(VC.INPUT.I2S_RX_CHANNELS, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Set the active I2S input channel count (2/4/6/8; count/2 stereo pairs).
    /// Count in wValue; firmware returns a <see cref="PinConfigResult"/> status
    /// (INVALID_PIN for an odd/out-of-range count, INVALID_OUTPUT if the platform
    /// has too few pairs). Returns 0xFF on transfer failure.
    /// </summary>
    public byte SetI2sInputChannels(int count) =>
        Action(VC.INPUT.I2S_RX_CHANNELS, 0, (byte)(count & 0xFF), LegacyStatusFamily.Pin, 0xFF, I2sChannelsOverrides);

    private static readonly Dictionary<LinkStatus, byte> I2sChannelsOverrides = new()
    {
        [LinkStatus.VcValue] = PinConfigResult.InvalidPin,
        [LinkStatus.VcUnsupported] = PinConfigResult.InvalidOutput,
    };

    /// <summary>
    /// Set the I2S-input master sample rate (V12+). The device is the I2S clock
    /// master, so it drives this rate. Only 44100/48000/96000 are accepted;
    /// other values are silently ignored by the firmware. Stored as a preference
    /// and applied when I2S is (or becomes) the active input source.
    /// </summary>
    public bool SetInputRate(uint hz) =>
        ControlTransferOut(VC.INPUT.I2S_RX_RATE, 0, BitConverter.GetBytes(hz), wait: true);

    /// <summary>
    /// Get the input rate state (V12+): returns (currentPipelineHz, selectedI2sHz).
    /// The first is the live pipeline rate for any source; the second is the
    /// stored I2S-input rate preference. Null on transfer failure / older firmware.
    /// </summary>
    public (uint currentHz, uint selectedI2sHz)? GetInputRate()
    {
        // 1.1.6's 8-byte reply is SYS.SYSTEM_STATUS bytes 4-7 and INPUT.I2S_RX_RATE.
        if (GetSystemStatus() is not { } status) return null;
        var selected = ControlTransferIn(VC.INPUT.I2S_RX_RATE, 0, 4);
        if (selected == null || selected.Length < 4) return null;
        return (status.SampleRateHz, BitConverter.ToUInt32(selected, 0));
    }

    #endregion

    #region External DAC Hardware Mute (V10+)

    /// <summary>
    /// Push a new <see cref="DacHwMuteConfig"/> to the device. The control
    /// transfer is fire-and-forget — the firmware copies the 16-byte payload
    /// to a pending slot and defers validation, pin claim, and flash write to
    /// its main loop (tens of milliseconds for flash erase + program). The
    /// USB response cannot reflect success/failure of that deferred apply.
    /// <para>
    /// Hosts that need definitive confirmation should follow up with
    /// <see cref="GetDacHwMute"/> after a short delay and compare against the
    /// value they sent. The DSPi Console takes the simpler "optimistic local
    /// update" path: a rejected SET surfaces as a discrepancy on the next
    /// bulk re-fetch (preset load, factory reset).
    /// </para>
    /// <returns><c>true</c> if the control transfer itself succeeded;
    /// <c>false</c> on USB error or older firmware that STALLs the opcode.</returns>
    /// </summary>
    public bool SetDacHwMute(DacHwMuteConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return ControlTransferOut(VC.OUTPUT.DAC_MUTE_CONFIG, 0, config.ToWireBytes());
    }

    /// <summary>
    /// Read the live DAC hardware-mute configuration from the device.
    /// Returns <c>null</c> on transfer failure or older firmware (pre-V10
    /// STALLs the opcode). The host treats null as "feature unsupported"
    /// and hides the Settings UI accordingly — see
    /// <c>MainViewModel.DacHwMuteSupported</c>.
    /// </summary>
    public DacHwMuteConfig? GetDacHwMute()
    {
        var response = ControlTransferIn(VC.OUTPUT.DAC_MUTE_CONFIG, 0, DacHwMuteConfig.WireSize);
        return DacHwMuteConfig.TryParse(response);
    }

    /// <summary>
    /// Fire a one-shot ~1-second mute pulse for installer verification: the
    /// firmware asserts the configured mute GPIO, waits ~1 s, then releases.
    /// Returns the firmware status byte (0 = queued, non-zero = rejected
    /// because feature is disabled or no pin is configured). Returns
    /// <c>0xFF</c> on USB transfer failure.
    /// </summary>
    public byte TestDacHwMute()
    {
        return Action(VC.OUTPUT.DAC_MUTE_TEST, 0, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Pin, 0xFF,
            new Dictionary<LinkStatus, byte> { [LinkStatus.VcState] = PinConfigResult.InvalidOutput });
    }

    #endregion

    #region LG Sound Sync (V8+)

    /// <summary>
    /// Enable or disable LG Sound Sync — the TOSLINK side-channel that decodes
    /// LG TV remote volume / mute commands and applies them through the user
    /// volume path. Single-byte payload (0 = off, 1 = on). Returns
    /// <c>false</c> on USB transfer failure or older firmware that STALLs the
    /// opcode.
    /// </summary>
    public bool SetLgSoundSyncEnabled(bool enabled)
    {
        return ControlTransferOut(VC.INPUT.LG_SOUND_SYNC_ENABLE, 0,
                                  new[] { (byte)(enabled ? 1 : 0) });
    }

    /// <summary>
    /// Read the current LG Sound Sync enable flag. Returns <c>null</c> on USB
    /// transfer failure or pre-V8 firmware that STALLs the opcode — the host
    /// treats null as "feature unsupported" and hides the toggle accordingly
    /// (see <c>MainViewModel.LgSoundSyncSupported</c>).
    /// </summary>
    public bool? GetLgSoundSyncEnabled()
    {
        var response = ControlTransferIn(VC.INPUT.LG_SOUND_SYNC_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    #endregion

    #region Buffer Statistics

    /// <summary>
    /// Fetch the 44-byte buffer statistics snapshot (REQ_GET_BUFFER_STATS 0xB0).
    /// </summary>
    public BufferStatsPacket? GetBufferStats()
    {
        var response = ControlTransferIn(VC.SYS.BUFFER_STATS, 0, BufferStatsPacket.PacketSize);
        return response != null ? BufferStatsPacket.Parse(response) : null;
    }

    /// <summary>
    /// Reset buffer statistics watermarks (REQ_RESET_BUFFER_STATS 0xB1).
    /// wValue bit 0 = reset watermarks.
    /// </summary>
    public bool ResetBufferStats()
    {
        return SetAndWait(VC.SYS.STATS_RESET, 0, [1]) == LinkStatus.Ok;
    }

    #endregion

    #region Preset Commands

    /// <summary>
    /// Save current parameters to a preset slot (0-9).
    /// Returns PresetResult code.
    /// </summary>
    public byte SavePreset(int slot)
    {
        return Action(VC.STORE.PRESET_SAVE, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, PresetResult.FlashWriteError);
    }

    /// <summary>
    /// Load a preset slot (0-9) into active parameters.
    /// Returns PresetResult code.
    /// </summary>
    public byte LoadPreset(int slot)
    {
        return Action(VC.STORE.PRESET_LOAD, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, PresetResult.FlashWriteError);
    }

    /// <summary>
    /// Delete a preset slot (0-9).
    /// Returns PresetResult code.
    /// </summary>
    public byte DeletePreset(int slot)
    {
        return Action(VC.STORE.PRESET_DELETE, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyStatusFamily.Preset, PresetResult.FlashWriteError);
    }

    /// <summary>
    /// Set the name for a preset slot: at most 31 UTF-8 bytes (32-byte buffer,
    /// null-terminated), cut at a character boundary.
    /// </summary>
    public bool SetPresetName(int slot, string name)
    {
        var data = new byte[32];
        var bytes = System.Text.Encoding.UTF8.GetBytes(ChannelNameLimit.Fit(name));
        Array.Copy(bytes, data, Math.Min(bytes.Length, 31));
        return ControlTransferOut(VC.STORE.PRESET_NAME, (ushort)slot, data);
    }

    /// <summary>
    /// Get the name for a preset slot. Returns null on failure.
    /// </summary>
    public string? GetPresetName(int slot)
    {
        var response = ControlTransferIn(VC.STORE.PRESET_NAME, (ushort)slot, 32);
        if (response == null || response.Length < 1) return null;
        return System.Text.Encoding.UTF8.GetString(response).TrimEnd('\0');
    }

    /// <summary>
    /// Get the currently active preset slot. Returns -1 if no preset is active.
    /// </summary>
    public int GetActivePreset()
    {
        var response = ControlTransferIn(VC.STORE.PRESET_ACTIVE, 0, 1);
        if (response == null || response.Length < 1) return -1;
        return response[0] == 0xFF ? -1 : response[0];
    }

    /// <summary>
    /// Get the full preset directory: occupied mask, startup config, last active, include-pins.
    /// GET_DIR (0x95) returns 7 bytes on V12+ firmware (adds include_master_volume at byte 6)
    /// and 6 bytes on earlier firmware. Request 7 so newer firmware doesn't overflow the
    /// host's buffer (WinUSB treats a device-overrun as a babble error and fails the transfer).
    /// </summary>
    public PresetDirectoryInfo? GetPresetDirectory()
    {
        var response = ControlTransferIn(VC.STORE.DIRECTORY, 0, 7);
        if (response == null || response.Length < 6) return null;
        return new PresetDirectoryInfo
        {
            OccupiedMask = BitConverter.ToUInt16(response, 0),
            StartupMode = response[2],
            DefaultSlot = response[3],
            LastActiveSlot = response[4],
            OutputConfigMode = response[5],
            MasterVolumeMode = response.Length >= 7 ? response[6] : (byte)0
        };
    }

    /// <summary>
    /// Set preset startup mode and default slot.
    /// Mode: 0=last used, 1=specific slot, 2=factory defaults.
    /// </summary>
    public bool SetPresetStartup(byte mode, byte defaultSlot)
    {
        return ControlTransferOut(VC.STORE.STARTUP, 0, new[] { mode, defaultSlot });
    }

    /// <summary>
    /// Set output-config persistence mode. 0 = independent (IO config is
    /// device-global, applied at boot only, persisted via SaveOutputConfig);
    /// 1 = with preset (IO travels with each preset slot). Firmware clamps
    /// other values to independent. See output_config_independent_load_spec.md.
    /// </summary>
    public bool SetOutputConfigMode(byte mode)
    {
        return ControlTransferOut(VC.STORE.OUTPUT_CONFIG_MODE, 0, new[] { mode });
    }

    /// <summary>
    /// Get the current output-config persistence mode. Returns null on failure.
    /// </summary>
    public byte? GetOutputConfigMode()
    {
        var response = ControlTransferIn(VC.STORE.OUTPUT_CONFIG_MODE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    /// <summary>
    /// Clear all presets by deleting each slot individually.
    /// Returns PresetResult code (first failure, or Ok if all succeed).
    /// </summary>
    public byte ClearAllPresets()
    {
        for (int i = 0; i < 10; i++)
        {
            var result = DeletePreset(i);
            if (result != PresetResult.Ok && result != PresetResult.SlotEmpty)
                return result;
            // Firmware defers each delete to its main loop (~45ms flash erase
            // with interrupts disabled). Pacing avoids ramming the next control
            // transfer into a USB blackout window, which otherwise shows up as
            // a transport failure even though every slot still gets cleared.
            if (i < 9) System.Threading.Thread.Sleep(50);
        }
        return PresetResult.Ok;
    }

    #endregion

    #region Channel Name Commands

    /// <summary>
    /// Set a channel name on the device. wValue = channel index, 32-byte UTF-8 buffer.
    /// </summary>
    public bool SetChannelNameOnDevice(int channel, string name)
    {
        var data = new byte[32];
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        Array.Copy(bytes, data, Math.Min(bytes.Length, 31));
        return ControlTransferOut(VC.ROUTE.CHANNEL_NAME,
            (ushort)ChannelMap.AppToWire(channel, NumInputChannels), data);
    }

    /// <summary>
    /// Get a channel name from the device. wValue = channel index. Returns null on failure.
    /// </summary>
    public string? GetChannelNameFromDevice(int channel)
    {
        var response = ControlTransferIn(VC.ROUTE.CHANNEL_NAME,
            (ushort)ChannelMap.AppToWire(channel, NumInputChannels), 32);
        if (response == null || response.Length < 1) return null;
        return System.Text.Encoding.UTF8.GetString(response).TrimEnd('\0');
    }

    #endregion

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _transport.Dispose();

        GC.SuppressFinalize(this);
    }
}
