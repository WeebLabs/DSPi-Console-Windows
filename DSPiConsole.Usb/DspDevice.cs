using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Protocol;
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
    Spdif4 = 6    // Fourth optional S/PDIF input (wire V28+)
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
public enum ParamSource : byte
{
    Unknown  = 0,
    HostSet  = 1,  // host EP0 SET (vendor REQ_SET_*)
    BulkSet  = 2,  // REQ_SET_ALL_PARAMS
    Preset   = 3,  // preset load
    Factory  = 4,  // factory reset
    Gpio     = 5,  // hardware control (knobs, encoders)
    Internal = 6,  // firmware-initiated (clamp, recalc)
    Uac1     = 7,  // UAC1 Feature Unit SET_CUR (OS volume slider, mute key)
    Uart     = 8,  // vendor command over the UART control interface
    I2c      = 9   // vendor command over the I2C target control interface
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
    /// <summary>The receiver library's own state: 0 no signal, 1 waiting
    /// for a stable signal, 2 stable (debug byte 14).</summary>
    public byte LibState;
    /// <summary>High nibble: on-stable callbacks; low nibble: on-lost-stable
    /// callbacks (debug byte 15).</summary>
    public byte CallbackCounts;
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
public enum OutputSlotType : byte
{
    Spdif = 0,
    I2S = 1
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
    /// <summary>"DSPi (…last 8 of the serial)" for a board here; "<name> via
    /// <hub>" for one shared by a hub.</summary>
    public string DisplayName
    {
        get
        {
            var local = Serial.Length >= 8 ? $"DSPi ({Serial[^8..]})" : "DSPi";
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

    /// <summary>The device's name as the hub reports it (spec 7.4).</summary>
    public string? RemoteName { get; init; }
}

public sealed record SpdifFormatNotification(byte Format, byte DataType, bool Muted, byte Flags);

/// <summary>How a device in the list is reached.</summary>
public enum DeviceLinkKind
{
    /// <summary>Plugged into this PC.</summary>
    Usb,
    /// <summary>Shared by a hub on the network (DSPi Link).</summary>
    Remote,
}

/// <summary>
/// Manages USB communication with the DSPi device using LibUsbDotNet.
/// Uses USB Control Transfers on Interface 2 (vendor-specific, control-only).
/// </summary>
public partial class DspDevice : ObservableObject, IDisposable
{
    private readonly IDspTransport _transport;
    private readonly BandWriter _bandWriter;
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

    /// <summary>True while the device is one another hub shares (DSPi Link).</summary>
    public bool IsRemote => SelectedDeviceInfo?.Kind == DeviceLinkKind.Remote;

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
    /// refined from the bulk header). RP2040=7 (2 in + 5 out), RP2350=17
    /// (8 in + 9 out) on V16+ firmware.
    /// </summary>
    public int NumChannels { get; set; } = 5; // Legacy default (5 peaks)

    /// <summary>
    /// Number of firmware input channels (RP2040=2, RP2350=8 on V16+). Drives
    /// the app↔wire channel-index mapping (<see cref="ChannelMap"/>) used by
    /// per-channel commands, meter/notify decoding and bulk-array reads.
    /// Defaults to 2 (matches pre-V16 and RP2040) until platform/bulk sets it.
    /// </summary>
    public int NumInputChannels { get; set; } = 2;

    /// <summary>
    /// Number of firmware output channels (RP2040=5, RP2350=9).
    /// </summary>
    public int NumOutputChannels { get; set; } = 5;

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
    public event EventHandler<ProtocolState>? ProtocolStateChanged;

    public ProtocolState ProtocolState => _transport.ProtocolState;

    /// <summary>Fired when the device pushes a channel-name update via the
    /// bulk IN notification endpoint. Channel index is in [0, 10].</summary>
    public event EventHandler<ChannelNameNotification>? ChannelNameNotified;

    /// <summary>Fired when the device tells the host to re-read full state
    /// (preset load, factory reset, bulk SET).</summary>
    public event EventHandler<ParamSource>? BulkInvalidated;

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

    /// <summary>NOTIFY_EVT_SPDIF_FORMAT (0x0E): S/PDIF bitstream format, mute,
    /// or decode state changed.</summary>
    public event EventHandler<SpdifFormatNotification>? SpdifFormatNotified;

    /// <summary>NOTIFY_EVT_DEVICE_NAME (0x10), after a board rename lands.</summary>
    public event EventHandler<DeviceNameNotification>? DeviceNameNotified;

    /// <summary>NOTIFY_EVT_PIN_MAP_CHANGED (0x11), carrying the new pin generation.</summary>
    public event EventHandler<uint>? PinMapChangedNotified;

    /// <summary>Exposes the underlying transport for <see cref="PinMapStore"/>.</summary>
    public IPinMapTransport PinMapTransport => _transport;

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
    /// </summary>
    public int WireFormatVersion { get; set; }

    public DspDevice() : this(new UsbTransport()) { }

    /// <summary>Drives a device through <paramref name="transport"/>, which
    /// this facade then owns.</summary>
    public DspDevice(IDspTransport transport)
    {
        _transport = transport;
        _bandWriter = new BandWriter(transport);
        _transport.Connected += OnTransportConnected;
        _transport.Disconnected += OnTransportDisconnected;
        _transport.AvailableDevicesChanged += (_, _) => AvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        _transport.ErrorMessageChanged += (_, _) => ErrorMessage = _transport.ErrorMessage;
        _transport.SelectedDeviceChanged += (_, _) => SelectedDeviceInfo = _transport.SelectedDevice;
        _transport.ProtocolStateChanged += (_, state) => ProtocolStateChanged?.Invoke(this, state);
        _transport.NotificationReceived += OnTransportNotification;
    }

    public void StartMonitoring() => _transport.Start();

    public void StopMonitoring() => _transport.Stop();

    // The order the view model has always seen on a connect: the selection
    // (set quietly), IsConnected, the cleared error, then DeviceConnected.
    private void OnTransportConnected(object? sender, DSPiDeviceInfo device)
    {
        if (_transport.ProtocolState.IsSettledUnattachable) return;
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
            // clip_flags is 32 bits on the wire (one bit per wire channel, so
            // RP2350's PDM at wire channel 16 fits). Remap each set bit from wire
            // channel to app channel id.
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
            ClipFlags = clipFlags
        };
    }

    public void Disconnect() => _transport.Disconnect();

    public void Reconnect() => _transport.Reconnect();

    /// <summary>
    /// Send a paged vendor SET (host to device). Posts reportable refusals to
    /// <see cref="DeviceRefusalNotice"/> so the UI can surface the reason and
    /// resync controls to the device's confirmed state.
    /// </summary>
    public bool Send(VendorCommand command, ushort value, ReadOnlySpan<byte> data)
    {
        var status = _transport.ControlOut(command, value, data);
        if (status == LinkStatus.Ok) return true;
        DeviceRefusalNotice.Post(new VendorRefusal(command, value, status));
        return false;
    }

    private bool ControlTransferOut(VendorCommand command, ushort value = 0, byte[]? data = null) =>
        Send(command, value, data ?? Array.Empty<byte>());

    private byte[]? ControlTransferIn(VendorCommand command, ushort value = 0, int length = 4) =>
        _transport.ControlIn(command, value, length, out var data) == LinkStatus.Ok && data.Length > 0
            ? data
            : null;

    private enum LegacyActionFamily { Pin, Preset, Flash, Ack1 }

    /// <summary>
    /// Send a paged SET for a command that was a write-as-read in 1.1.6, and map
    /// its <see cref="LinkStatus"/> back to the legacy 1-byte status family.
    /// </summary>
    private byte LegacyAction(
        VendorCommand command,
        ushort value = 0,
        ReadOnlySpan<byte> payload = default,
        LegacyActionFamily family = LegacyActionFamily.Pin,
        IReadOnlyDictionary<LinkStatus, byte>? overrides = null)
    {
        var status = _transport.ControlOut(command, value, payload);
        if (status == LinkStatus.Ok)
            return family == LegacyActionFamily.Ack1 ? (byte)1 : (byte)0;

        DeviceRefusalNotice.Post(new VendorRefusal(command, value, status));
        if (overrides != null && overrides.TryGetValue(status, out var mapped))
            return mapped;

        return family switch
        {
            LegacyActionFamily.Pin => status switch
            {
                LinkStatus.VcPinInvalid => PinConfigResult.InvalidPin,
                LinkStatus.VcPinInUse => PinConfigResult.PinInUse,
                LinkStatus.VcAddress => PinConfigResult.InvalidOutput,
                LinkStatus.VcState => PinConfigResult.OutputActive,
                LinkStatus.VcValue => PinConfigResult.InvalidParam,
                _ => PinConfigResult.InvalidParam,
            },
            LegacyActionFamily.Preset => status switch
            {
                LinkStatus.VcAddress => PresetResult.InvalidSlot,
                LinkStatus.VcState => PresetResult.SlotEmpty,
                LinkStatus.CrcError => PresetResult.CrcFailure,
                _ => PresetResult.FlashWriteError,
            },
            LegacyActionFamily.Flash => status switch
            {
                LinkStatus.CrcError => FlashResult.ErrCrc,
                _ => FlashResult.ErrWrite,
            },
            LegacyActionFamily.Ack1 => 0,
            _ => 0,
        };
    }

    #region High-Level Commands

    /// <summary>
    /// Set EQ filter parameters for a specific channel and band via <c>FILTER.BAND</c>.
    /// Sends 16-byte record: type(1), bypass(1), qp(2), freq(4), Q(4), gain(4) with
    /// <c>wValue = (wireCh &lt;&lt; 8) | band</c>, coalesced through <see cref="BandWriter"/>.
    /// </summary>
    public bool SetFilter(int channel, int band, FilterParams p)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = (ushort)((wireCh << 8) | (band & 0xFF));
        var data = new byte[16];
        data[0] = (byte)p.Type;
        data[1] = p.Bypass ? (byte)1 : (byte)0;
        BitConverter.GetBytes(p.Type == FilterType.LinkwitzTransform ? p.QpEncoded : (ushort)0).CopyTo(data, 2);
        BitConverter.GetBytes(p.Frequency).CopyTo(data, 4);
        BitConverter.GetBytes(p.Q).CopyTo(data, 8);
        BitConverter.GetBytes(p.Gain).CopyTo(data, 12);

        ExpectEcho(channel, band, p);
        _bandWriter.Write(wValue, data);
        return true;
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

    /// <summary>
    /// Get EQ filter parameters for a specific channel and band via <c>FILTER.BAND</c>.
    /// </summary>
    public FilterParams? GetFilter(int channel, int band)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = (ushort)((wireCh << 8) | (band & 0xFF));
        var data = ControlTransferIn(VC.FILTER.BAND, wValue, 16);
        if (data == null || data.Length < 16) return null;

        var fp = new FilterParams
        {
            Type = (FilterType)data[0],
            Bypass = data[1] == 1,
            Frequency = BitConverter.ToSingle(data, 4),
            Q = BitConverter.ToSingle(data, 8),
            Gain = BitConverter.ToSingle(data, 12),
        };
        if (fp.Type == FilterType.LinkwitzTransform)
            fp.Qp = FilterParams.DecodeQp(BitConverter.ToUInt16(data, 2));

        return fp;
    }

    /// <summary>
    /// Toggle per-band bypass via <c>FILTER.BAND_BYPASS</c>, coalesced through <see cref="BandWriter"/>.
    /// </summary>
    public bool SetBandBypass(int channel, int band, bool bypass)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = (ushort)((wireCh << 8) | (band & 0xFF));
        _bandWriter.WriteBypass(wValue, bypass);
        return true;
    }

    /// <summary>
    /// Read per-band bypass via <c>FILTER.BAND_BYPASS</c>.
    /// </summary>
    public bool? GetBandBypass(int channel, int band)
    {
        int wireCh = ChannelMap.AppToWire(channel, NumInputChannels);
        ushort wValue = (ushort)((wireCh << 8) | (band & 0xFF));
        var data = ControlTransferIn(VC.FILTER.BAND_BYPASS, wValue, 1);
        if (data == null || data.Length < 1) return null;
        return data[0] == 1;
    }

    /// <summary>
    /// Legacy set preamp (opcode 0x44). Firmware applies the value to all
    /// input channels uniformly. Prefer SetInputPreamp for V6+ firmware.
    /// </summary>
    public bool SetPreamp(float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.PREAMP, 0, data);
    }

    public float? GetPreamp()
    {
        var response = ControlTransferIn(VC.ROUTE.PREAMP, 0, 4);

        if (response == null || response.Length < 4)
            return null;

        return BitConverter.ToSingle(response, 0);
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
    /// Returns PresetResult.Ok (0) on acceptance.
    /// </summary>
    public byte SaveMasterVolume() =>
        LegacyAction(VC.ROUTE.MASTER_VOLUME_SAVE, 0, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Preset);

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
    /// Set the vendor-channel user volume in dB.
    /// </summary>
    public bool SetUserVolume(float db)
    {
        var data = BitConverter.GetBytes(db);
        return ControlTransferOut(VC.ROUTE.USER_VOLUME, 0, data);
    }

    /// <summary>
    /// Read the current vendor-channel user volume in dB.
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
    /// Get system status (peak levels, CPU load, clip flags) via <c>MEAS.LEVELS</c>.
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
    /// Save current parameters to the active preset slot.
    /// Returns FlashResult code.
    /// </summary>
    public byte SaveParams()
    {
        int active = GetActivePreset();
        ushort slot = active >= 0 ? (ushort)active : (ushort)0;
        return LegacyAction(VC.STORE.PRESET_SAVE, slot, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Flash);
    }

    /// <summary>
    /// Persist the current live IO config into the device-global directory block.
    /// Returns PresetResult.
    /// </summary>
    public byte SaveOutputConfig() =>
        LegacyAction(VC.STORE.OUTPUT_CONFIG_SAVE, 0, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Preset);

    /// <summary>
    /// Reset all parameters to factory defaults.
    /// Returns FlashResult code.
    /// </summary>
    public byte FactoryReset() =>
        LegacyAction(VC.STORE.FACTORY_RESET, 0, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Flash);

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
    /// Get a 4-byte unsigned status value from the paged status blocks.
    /// </summary>
    public uint? GetStatusUInt32(ushort wValue)
    {
        (VendorCommand cmd, int len, int offset, int width) = wValue switch
        {
            3  => (VC.SYS.PDM_STATS, 16, 0, 4),
            4  => (VC.SYS.PDM_STATS, 16, 4, 4),
            5  => (VC.SYS.PDM_STATS, 16, 8, 4),
            6  => (VC.SYS.PDM_STATS, 16, 12, 4),
            8  => (VC.SYS.SPDIF_TX_STATS, 24, 0, 4),
            10 => (VC.SYS.USB_AUDIO_STATUS, 16, 0, 4),
            11 => (VC.SYS.USB_AUDIO_STATUS, 16, 12, 1),
            12 => (VC.SYS.USB_AUDIO_STATUS, 16, 13, 1),
            13 => (VC.SYS.SYSTEM_STATUS, 16, 0, 4),
            14 => (VC.SYS.SYSTEM_STATUS, 16, 8, 2),
            15 => (VC.SYS.SYSTEM_STATUS, 16, 4, 4),
            17 => (VC.SYS.SPDIF_TX_STATS, 24, 4, 4),
            18 => (VC.SYS.SPDIF_TX_STATS, 24, 8, 4),
            19 => (VC.SYS.SPDIF_TX_STATS, 24, 12, 4),
            20 => (VC.SYS.SPDIF_TX_STATS, 24, 16, 4),
            21 => (VC.SYS.SPDIF_TX_STATS, 24, 20, 4),
            22 => (VC.SYS.USB_AUDIO_STATUS, 16, 4, 4),
            23 => (VC.INPUT.STATUS, 12, 1, 1),
            26 => (VC.SYS.PIPELINE_STATS, 24, 0, 4),
            27 => (VC.SYS.PIPELINE_STATS, 24, 4, 4),
            28 => (VC.SYS.PIPELINE_STATS, 24, 8, 4),
            29 => (VC.SYS.PIPELINE_STATS, 24, 12, 4),
            30 => (VC.SYS.USB_AUDIO_STATUS, 16, 8, 4),
            31 => (VC.SYS.PIPELINE_STATS, 24, 16, 4),
            32 => (VC.INPUT.STATUS, 12, 4, 4),
            _  => (default(VendorCommand), 0, 0, 0),
        };
        if (width == 0) return null;
        var r = ControlTransferIn(cmd, 0, len);
        if (r == null || r.Length < offset + width) return null;
        return width switch
        {
            1 => r[offset],
            2 => BitConverter.ToUInt16(r, offset),
            _ => BitConverter.ToUInt32(r, offset),
        };
    }

    /// <summary>
    /// Get a signed status value from the paged status blocks.
    /// </summary>
    public int? GetStatusInt32(ushort wValue) => wValue switch
    {
        16 => ControlTransferIn(VC.SYS.SYSTEM_STATUS, 0, 16) is { Length: >= 12 } r
            ? BitConverter.ToInt16(r, 10)
            : null,
        33 => ControlTransferIn(VC.INPUT.STATUS, 0, 12) is { Length: >= 12 } r
            ? BitConverter.ToInt32(r, 8)
            : null,
        _ => null,
    };

    /// <summary>
    /// Set a matrix route: enabled, invert, and gain for a given input/output pair.
    /// 8-byte packet matching firmware MatrixRoutePacket: input(1), output(1),
    /// enabled(1), invert(1), gain(4).
    /// </summary>
    public bool SetMatrixRoute(int input, int output, bool enabled, bool invert, float gain)
    {
        ushort wValue = (ushort)((input << 8) | (output & 0xFF));
        var data = new byte[8];
        data[0] = (byte)input;
        data[1] = (byte)output;
        data[2] = (byte)(enabled ? 1 : 0);
        data[3] = (byte)(invert ? 1 : 0);
        BitConverter.GetBytes(gain).CopyTo(data, 4);
        return ControlTransferOut(VC.ROUTE.MATRIX_ROUTE, wValue, data);
    }

    /// <summary>
    /// Get a matrix route. wValue = (input &lt;&lt; 8) | output. Returns 8-byte response.
    /// </summary>
    public (bool enabled, bool invert, float gain)? GetMatrixRoute(int input, int output)
    {
        ushort wValue = (ushort)((input << 8) | (output & 0xFF));
        var response = ControlTransferIn(VC.ROUTE.MATRIX_ROUTE, wValue, 8);
        if (response == null || response.Length < 8) return null;
        bool enabled = response[2] != 0;
        bool invert = response[3] != 0;
        float gain = BitConverter.ToSingle(response, 4);
        return (enabled, invert, gain);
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
    /// Clear clip flags on the device.
    /// </summary>
    public void ClearClips() => Send(VC.MEAS.CLIP_CLEAR, 0, ReadOnlySpan<byte>.Empty);

    public (string Platform, string FirmwareVersion)? GetDeviceInfo()
    {
        if (GetPlatformInfo() is not { } info) return null;
        return (info.Platform, "v" + (info.Version.TagSuffix ?? info.Version.ToString()));
    }

    /// <summary>
    /// Read platform and firmware version via <c>SYS.PLATFORM</c>.
    /// </summary>
    public (string Platform, FirmwareVersion Version)? GetPlatformInfo()
    {
        var response = ControlTransferIn(VC.SYS.PLATFORM, 0, 7);
        if (response == null || FirmwareVersion.FromPlatformReply(response) is not { } reply) return null;
        var platform = reply.Platform switch { 1 => "RP2350", 2 => "STM32H723", _ => "RP2040" };
        return (platform, reply.Version);
    }

    // ── Output latency (REQ_OUTPUT_LATENCY 0x03, firmware 1.1.6) ──────────

    /// <summary>The latency status. Null when unsupported/stalled.</summary>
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

    /// <summary>Select a latency option.</summary>
    public bool SetOutputLatency(byte optionId) =>
        ControlTransferOut(VC.OUTPUT.LATENCY, 0, new[] { optionId });

    // ── Input source names and the board name ─────────────────────────────

    public string? GetInputSourceName(int sourceId)
    {
        if (sourceId is < 0 or > DeviceNameText.MaxSourceId) return null;
        var d = ControlTransferIn(VC.INPUT.SOURCE_NAME, (ushort)sourceId, DeviceNameText.FieldLength);
        return d is { Length: DeviceNameText.FieldLength } ? DeviceNameText.Decode(d) : null;
    }

    public bool SetInputSourceName(int sourceId, string name)
    {
        if (sourceId is < 0 or > DeviceNameText.MaxSourceId) return false;
        return ControlTransferOut(VC.INPUT.SOURCE_NAME, (ushort)sourceId, DeviceNameText.Encode(name));
    }

    public string? GetDeviceName()
    {
        var d = ControlTransferIn(VC.SYS.DEVICE_NAME, 0, DeviceNameText.FieldLength);
        return d is { Length: DeviceNameText.FieldLength } ? DeviceNameText.Decode(d) : null;
    }

    public bool SetDeviceName(string name) =>
        ControlTransferOut(VC.SYS.DEVICE_NAME, 0, DeviceNameText.Encode(name));

    /// <summary>
    /// Set output pin assignment. Returns status byte (PinConfigResult).
    /// </summary>
    public byte SetOutputPin(int output, byte pin) =>
        LegacyAction(VC.OUTPUT.PIN, (ushort)output, new[] { pin });

    /// <summary>
    /// Get current GPIO pin for an output. Returns pin number, or null on failure.
    /// </summary>
    public byte? GetOutputPin(int output)
    {
        var response = ControlTransferIn(VC.OUTPUT.PIN, (ushort)output, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    #region I2S Configuration

    private static readonly IReadOnlyDictionary<LinkStatus, byte> OutputTypeOverrides =
        new Dictionary<LinkStatus, byte> { [LinkStatus.VcValue] = 1 };

    /// <summary>
    /// Set output slot type (S/PDIF or I2S). Returns status byte (PinConfigResult codes).
    /// </summary>
    public byte SetOutputType(int slot, OutputSlotType type) =>
        LegacyAction(VC.OUTPUT.TYPE, (ushort)slot, new[] { (byte)type }, overrides: OutputTypeOverrides);

    /// <summary>
    /// Get current output type for a slot.
    /// </summary>
    public OutputSlotType? GetOutputType(int slot)
    {
        var response = ControlTransferIn(VC.OUTPUT.TYPE, (ushort)slot, 1);
        if (response == null || response.Length < 1) return null;
        return (OutputSlotType)response[0];
    }

    /// <summary>
    /// Set an I2S BCK (bit clock) pin. LRCLK is always BCK + 1. <paramref name="role"/>
    /// 0 = master/unified pair, 1 = slave pair (SPLIT mode only).
    /// </summary>
    public byte SetI2SBckPin(byte pin, byte role = 0) =>
        LegacyAction(VC.CLOCK.I2S_BCK_PIN, role, new[] { pin });

    /// <summary>
    /// Get a pair's I2S BCK pin (LRCLK = value + 1).
    /// </summary>
    public byte? GetI2SBckPin(byte role = 0)
    {
        var response = ControlTransferIn(VC.CLOCK.I2S_BCK_PIN, role, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    // ── I2S clock master/slave + clock-pin unified/split ─────────────────────

    public bool SetI2SClockMode(byte mode) =>
        ControlTransferOut(VC.CLOCK.I2S_CLOCK_MODE, 0, new[] { (byte)(mode == 1 ? 1 : 0) });

    public byte? GetI2SClockMode()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_CLOCK_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public I2sSlaveStatus? GetI2SSlaveStatus()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_SLAVE_STATUS, 0, I2sSlaveStatus.WireSize);
        return r == null ? null : I2sSlaveStatus.FromBytes(r);
    }

    public byte SetI2SClockPinMode(byte mode) =>
        LegacyAction(VC.CLOCK.I2S_CLOCK_PIN_MODE, 0, new[] { (byte)(mode == 1 ? 1 : 0) });

    public byte? GetI2SClockPinMode()
    {
        var r = ControlTransferIn(VC.CLOCK.I2S_CLOCK_PIN_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public byte SetMckEnable(bool enabled) =>
        LegacyAction(VC.CLOCK.MCK_ENABLE, 0, new[] { (byte)(enabled ? 1 : 0) });

    public bool? GetMckEnable()
    {
        var response = ControlTransferIn(VC.CLOCK.MCK_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    public byte SetMckPin(byte pin) =>
        LegacyAction(VC.CLOCK.MCK_PIN, 0, new[] { pin });

    public byte? GetMckPin()
    {
        var response = ControlTransferIn(VC.CLOCK.MCK_PIN, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    private static readonly IReadOnlyDictionary<LinkStatus, byte> MckMultiplierOverrides =
        new Dictionary<LinkStatus, byte> { [LinkStatus.VcValue] = 1 };

    public byte SetMckMultiplier(int multiplier)
    {
        byte encoded = multiplier == 256 ? (byte)1 : (byte)0;
        return LegacyAction(VC.CLOCK.MCK_MULTIPLIER, 0, new[] { encoded }, overrides: MckMultiplierOverrides);
    }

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

    public bool SetLevellerMasks(byte detectorMask, byte applyMask)
    {
        return ControlTransferOut(VC.DYN.LEVELLER_MASKS, 0,
            new[] { detectorMask, applyMask });
    }

    public (byte detector, byte apply)? GetLevellerMasks()
    {
        var response = ControlTransferIn(VC.DYN.LEVELLER_MASKS, 0, 2);
        if (response == null || response.Length < 2) return null;
        return (response[0], response[1]);
    }

    public bool SetLoudnessMask(ushort mask)
    {
        return ControlTransferOut(VC.DYN.LOUDNESS_MASK, 0, BitConverter.GetBytes(mask));
    }

    public ushort? GetLoudnessMask()
    {
        var response = ControlTransferIn(VC.DYN.LOUDNESS_MASK, 0, 2);
        if (response == null || response.Length < 2) return null;
        return BitConverter.ToUInt16(response, 0);
    }

    public bool SetCrossfeedOutputs(byte pairMask)
    {
        return ControlTransferOut(VC.FX.CROSSFEED_OUTPUTS, 0, new[] { pairMask });
    }

    public byte? GetCrossfeedOutputs()
    {
        var response = ControlTransferIn(VC.FX.CROSSFEED_OUTPUTS, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    #endregion

    /// <summary>
    /// Reboot the device into UF2 bootloader mode. Device disconnects immediately.
    /// Returns true if a bootloader request was sent to a local board.
    /// </summary>
    public bool EnterBootloaderMode()
    {
        // Never over DSPi Link: the installer needs the UF2 drive here (N6).
        if (IsRemote) return false;
        if (_transport.ProtocolState.IsLegacy)
        {
            var status = _transport.EnterLegacyBootloader();
            return status is LinkStatus.Ok or LinkStatus.Error or LinkStatus.Timeout;
        }
        if (!_transport.IsConnected) return false;
        // The lock ends with the device, which drops off the bus at once, so
        // it is never released here (spec 7.7); the disconnect clears it.
        if (!AcquireLock(LinkLockFlow.InstallingFirmware)) return false;
        _transport.ControlOut(VC.SYS.ENTER_BOOTLOADER, 0, ReadOnlySpan<byte>.Empty);
        return true;
    }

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

            case 0x03: // BULK_INVALIDATED
                if (len < 5) return;
                BulkInvalidated?.Invoke(this, (ParamSource)buf[4]);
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

            case BitstreamDecodeWire.NotifyEvtSpdifFormat: // SPDIF_FORMAT: [ver, evt, flags, seq, format, data_type, muted, bs_flags]
                if (len < 8) return;
                SpdifFormatNotified?.Invoke(this, new SpdifFormatNotification(buf[4], buf[5], buf[6] != 0, buf[7]));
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

            case 0x11: // PIN_MAP_CHANGED: [ver, evt, flags, seq, gen(u32 LE)]
                if (len < 8) return;
                PinMapChangedNotified?.Invoke(this, BitConverter.ToUInt32(buf, 4));
                break;

            case 0x07: // SIGGEN_STATE
            case 0x08: // ADAT (output) STATE
            case 0x09: // I2S_SLAVE_STATE
            case 0x0B: // ADAT_INPUT_STATE
                StatusEventNotified?.Invoke(this, eventId);
                break;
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

    // ── Test signal generator ──

    public SiggenCaps? GetSiggenCaps()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_CAPS, 0, SiggenCaps.WireSize);
        return r == null ? null : SiggenCaps.FromBytes(r);
    }

    public SiggenTypeDesc? GetSiggenTypeDesc(int index)
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_TYPE_DESC, (ushort)(index & 0xFF), SiggenTypeDesc.WireSize);
        return r == null ? null : SiggenTypeDesc.FromBytes(r);
    }

    public SiggenConfig? GetSiggenConfig()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_CONFIG, 0, SiggenConfig.WireSize);
        return r == null ? null : SiggenConfig.FromBytes(r);
    }

    public bool SetSiggenConfig(SiggenConfig config) =>
        ControlTransferOut(VC.MEAS.SIGGEN_CONFIG, 0, config.ToBytes());

    public bool SiggenControl(byte action)
    {
        var cmd = action switch
        {
            Core.Models.SiggenControl.Start => VC.MEAS.SIGGEN_START,
            Core.Models.SiggenControl.StopNow => VC.MEAS.SIGGEN_STOP_NOW,
            _ => VC.MEAS.SIGGEN_STOP,
        };
        return LegacyAction(cmd, 0, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Ack1) == 1;
    }

    public SiggenStatus? GetSiggenStatus()
    {
        var r = ControlTransferIn(VC.MEAS.SIGGEN_STATUS, 0, SiggenStatus.WireSize);
        return r == null ? null : SiggenStatus.FromBytes(r);
    }

    #region Input Source (V7+)

    public bool SetInputSource(InputSource source)
    {
        return ControlTransferOut(VC.INPUT.SOURCE, 0, new[] { (byte)source });
    }

    public InputSource? GetInputSource()
    {
        var response = ControlTransferIn(VC.INPUT.SOURCE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return (InputSource)response[0];
    }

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
            LibState = r[14],
            CallbackCounts = r[15],
        };
    }

    public byte[]? GetSpdifRxChannelStatus()
    {
        return ControlTransferIn(VC.INPUT.SPDIF_RX_CH_STATUS, 0, 24);
    }

    public byte? GetSpdifRxPin(int index = 0)
    {
        var response = ControlTransferIn(VC.INPUT.SPDIF_RX_PIN, (ushort)(index & 0xFF), 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    public const int MaxSpdifInputs = 4;

    public (byte limit, bool enabled, byte count, byte[] pins)? GetSpdifInputConfig()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_CONFIG, 0, 3 + MaxSpdifInputs);
        if (r == null || r.Length < 4) return null;
        byte limit = (byte)Math.Clamp(Math.Min(r[0], r.Length - 3), 1, MaxSpdifInputs);
        bool enabled = r[1] != 0;
        byte count = (byte)Math.Clamp((int)r[2], 1, (int)limit);
        var pins = new byte[limit];
        Array.Copy(r, 3, pins, 0, limit);
        return (limit, enabled, count, pins);
    }

    public bool? GetSpdifRxEnable()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] != 0 : (bool?)null;
    }

    public byte SetSpdifRxEnable(bool enable) =>
        LegacyAction(VC.INPUT.SPDIF_RX_ENABLE, 0, new[] { (byte)(enable ? 1 : 0) });

    public byte? GetSpdifRxCount()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_COUNT, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public byte SetSpdifRxCount(int count) =>
        LegacyAction(VC.INPUT.SPDIF_RX_COUNT, 0, new[] { (byte)Math.Clamp(count, 1, MaxSpdifInputs) });

    public bool? GetI2sRxEnable()
    {
        var r = ControlTransferIn(VC.INPUT.I2S_RX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] != 0 : (bool?)null;
    }

    public byte SetI2sRxEnable(bool enable) =>
        LegacyAction(VC.INPUT.I2S_RX_ENABLE, 0, new[] { (byte)(enable ? 1 : 0) });

    public byte SetSpdifRxPin(byte pin, int index = 0) =>
        LegacyAction(VC.INPUT.SPDIF_RX_PIN, (ushort)(index & 0xFF), new[] { pin });

    // ── AC-3 / DTS bitstream decoding (V37+) ──

    public DecodeConfig? GetDecodeConfig()
    {
        var r = ControlTransferIn(VC.INPUT.DECODE_CONFIG, 0, BitstreamDecodeWire.DecodeConfigSize);
        return r == null ? null : DecodeConfig.FromBytes(r);
    }

    public bool SetDecodeConfig(DecodeConfig config) =>
        ControlTransferOut(VC.INPUT.DECODE_CONFIG, 0, config.ToPayload());

    public SpdifBitstreamStatus? GetSpdifBitstreamStatus()
    {
        var r = ControlTransferIn(VC.INPUT.SPDIF_RX_BITSTREAM_STATUS, 0, BitstreamDecodeWire.SpdifBitstreamStatusSize);
        return r == null ? null : SpdifBitstreamStatus.FromBytes(r);
    }

    // ── ADAT bulk output (V17+, RP2350 only) ──

    public byte SetAdatEnable(bool enable) =>
        LegacyAction(VC.OUTPUT.ADAT_TX_ENABLE, 0, new[] { (byte)(enable ? 1 : 0) });

    public byte? GetAdatEnable()
    {
        var r = ControlTransferIn(VC.OUTPUT.ADAT_TX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public byte SetAdatPin(byte pin) =>
        LegacyAction(VC.OUTPUT.ADAT_TX_PIN, 0, new[] { pin });

    public byte? GetAdatPin()
    {
        var r = ControlTransferIn(VC.OUTPUT.ADAT_TX_PIN, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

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

    public CsNounDesc? GetCsNounDesc(int noun)
    {
        var r = ControlTransferIn(VC.CS.NOUN_DESC, (ushort)(noun & 0xFF), CsNounDesc.WireSize);
        return r == null ? null : CsNounDesc.FromBytes(r);
    }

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

    public bool SetCsAuxState(int slot, bool on) =>
        ControlTransferOut(VC.CS.AUX_STATE, (ushort)(slot & 0xFF), new[] { (byte)(on ? 1 : 0) });

    public bool SetCsAuxLevel(int slot, ushort levelQ8) =>
        ControlTransferOut(VC.CS.AUX_LEVEL, (ushort)(slot & 0xFF), BitConverter.GetBytes(levelQ8));

    public CsBinding? GetCsBinding(int slot)
    {
        var r = ControlTransferIn(VC.CS.BINDING, (ushort)(slot & 0xFF), CsBinding.WireSize);
        return r == null ? null : CsBinding.FromBytes(r);
    }

    public CsStatusPacket? GetCsStatus()
    {
        var r = ControlTransferIn(VC.CS.STATUS, 0, 41);
        return r == null ? null : CsStatusPacket.FromBytes(r);
    }

    public string GetCsName(int slot)
    {
        var r = ControlTransferIn(VC.CS.SLOT_NAME, (ushort)(slot & 0xFF), CsLimits.NameLen);
        if (r == null) return "";
        int len = System.Array.IndexOf(r, (byte)0);
        if (len < 0) len = r.Length;
        return System.Text.Encoding.UTF8.GetString(r, 0, len);
    }

    public IrCommand? GetCsIrCommand(int sub)
    {
        var r = ControlTransferIn(VC.CS.IR_CMD, (ushort)(sub & 0xFF), IrCommand.WireSize);
        return r == null ? null : IrCommand.FromBytes(r);
    }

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

    public byte SetCsBinding(int slot, CsBinding binding)
    {
        if (!ControlTransferOut(VC.CS.BINDING, (ushort)(slot & 0xFF), binding.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(slot & 0xFF));
    }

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
        }
        if (!ControlTransferOut(VC.CS.SLOT_NAME, (ushort)(slot & 0xFF), payload))
            return 0xFF;
        return PollCsDeferred((byte)(slot & 0xFF));
    }

    public byte SetCsIrCommand(int sub, IrCommand cmd)
    {
        if (!ControlTransferOut(VC.CS.IR_CMD, (ushort)(sub & 0xFF), cmd.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(CsLimits.LastSlotIrFlag | (sub & 0x7F)));
    }

    public byte CsSave()
    {
        if (!ControlTransferOut(VC.CS.SAVE, 0)) return 0xFF;
        return PollCsDeferred(CsLimits.LastSlotSave);
    }

    public byte CsRevert()
    {
        if (!ControlTransferOut(VC.CS.REVERT, 0)) return 0xFF;
        return PollCsDeferred(CsLimits.LastSlotSave);
    }

    // ── Control-surface groups and macros ───────────────

    public CsGroup? GetCsGroup(int idx)
    {
        var r = ControlTransferIn(VC.CS.GROUP, (ushort)(idx & 0xFF), CsGroup.WireSize);
        return r == null ? null : CsGroup.FromBytes(r);
    }

    public byte SetCsGroup(int idx, CsGroup group)
    {
        if (!ControlTransferOut(VC.CS.GROUP, (ushort)(idx & 0xFF), group.ToBytes()))
            return 0xFF;
        return PollCsDeferred((byte)(CsLimits.LastSlotGroupFlag | (idx & 0x3F)));
    }

    public CsMacro? GetCsMacro(int idx)
    {
        var r = ControlTransferIn(VC.CS.MACRO, (ushort)(idx & 0xFF), CsMacro.WireSize);
        return r == null ? null : CsMacro.FromBytes(r);
    }

    public byte SetCsMacroHeader(int idx, CsMacro macro)
    {
        byte key = (byte)(CsLimits.LastSlotMacroFlag | (idx & 0x1F));
        return SetCsDeferredWithRetry(VC.CS.MACRO, (ushort)(idx & 0xFF),
                                      macro.HeaderToBytes(), key);
    }

    public byte SetCsMacroStep(int idx, int step, CsMacroStep value)
    {
        ushort wValue = (ushort)(((step & 0xFF) << 8) | (idx & 0xFF));
        byte key = (byte)(CsLimits.LastSlotMacroFlag | (idx & 0x1F));
        return SetCsDeferredWithRetry(VC.CS.MACRO_STEP, wValue, value.ToBytes(), key);
    }

    private byte SetCsDeferredWithRetry(VendorCommand command, ushort wValue, byte[] payload, byte pollKey)
    {
        byte status = CsStatus.Busy;
        for (int attempt = 0; attempt < 4 && status == CsStatus.Busy; attempt++)
        {
            if (attempt > 0) System.Threading.Thread.Sleep(10);
            if (!ControlTransferOut(command, wValue, payload)) return 0xFF;
            status = PollCsDeferred(pollKey);
        }
        return status;
    }

    public bool CsMacroFire(int idx) =>
        ControlTransferOut(VC.CS.MACRO_FIRE, (ushort)(idx & 0xFF));

    public void CsMacroCancel() =>
        ControlTransferOut(VC.CS.MACRO_CANCEL, 0);

    public CsExtStatusPacket? GetCsExtStatus()
    {
        var r = ControlTransferIn(VC.CS.EXT_STATUS, 0, CsExtStatusPacket.WireSize);
        return r == null ? null : CsExtStatusPacket.FromBytes(r);
    }

    // -- Control-surface I2C display --------------------

    public CsDisplayCfgRead? GetCsDisplayCfg()
    {
        var caps = ControlTransferIn(VC.CS.DISPLAY_CAPS, 0, 4);
        var cfgBytes = ControlTransferIn(VC.CS.DISPLAY_CONFIG, 0, CsDisplayCfg.WireSize);
        if (caps == null || caps.Length < 2 || cfgBytes == null) return null;
        var cfg = CsDisplayCfg.FromBytes(cfgBytes);
        if (cfg == null) return null;
        return new CsDisplayCfgRead { MaxPages = caps[0], ModelCount = caps[1], Cfg = cfg };
    }

    public CsDisplayPage? GetCsDisplayPage(int index)
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_PAGE, (ushort)(index & 0xFF), CsDisplayPage.WireSize);
        return r == null ? null : CsDisplayPage.FromBytes(r);
    }

    public CsDisplayStatus? GetCsDisplayStatus()
    {
        var r = ControlTransferIn(VC.CS.DISPLAY_STATUS, 0, CsDisplayStatus.WireSize);
        return r == null ? null : CsDisplayStatus.FromBytes(r);
    }

    public byte SetCsDisplayCfg(CsDisplayCfg cfg)
    {
        if (!ControlTransferOut(VC.CS.DISPLAY_CONFIG, 0, cfg.ToBytes()))
            return CsStatus.Busy;
        return PollCsDeferred(CsLimits.LastSlotDisplayFlag);
    }

    public byte SetCsDisplayPage(int index, CsDisplayPage page)
    {
        if (!ControlTransferOut(VC.CS.DISPLAY_PAGE, (ushort)(index & 0xFF), page.ToBytes()))
            return CsStatus.Busy;
        return PollCsDeferred((byte)(CsLimits.LastSlotDisplayFlag | (index & 0x0F)));
    }

    public bool CsIrLearnArm() =>
        ControlTransferOut(VC.CS.IR_LEARN_ARM, 0);

    public void CsIrLearnCancel() =>
        ControlTransferOut(VC.CS.IR_LEARN_CANCEL, 0);

    public CsIrLearnResult? CsIrLearnRead()
    {
        var r = ControlTransferIn(VC.CS.IR_LEARN_STATUS, 0, CsIrLearnResult.WireSize);
        return r == null ? null : CsIrLearnResult.FromBytes(r);
    }

    // ── UART / I2C control interfaces ────────────────────────────

    public UartCtrlConfig? GetUartCtrlConfig()
    {
        var r = ControlTransferIn(VC.XPORT.UART_CONFIG, 0, UartCtrlConfig.WireSize);
        return r == null ? null : UartCtrlConfig.FromBytes(r);
    }

    public I2cCtrlConfig? GetI2cCtrlConfig()
    {
        var r = ControlTransferIn(VC.XPORT.I2C_CONFIG, 0, I2cCtrlConfig.WireSize);
        return r == null ? null : I2cCtrlConfig.FromBytes(r);
    }

    public CtrlIfaceStatus? GetCtrlIfaceStatus()
    {
        var r = ControlTransferIn(VC.XPORT.STATUS, 0, CtrlIfaceStatus.WireSize);
        return r == null ? null : CtrlIfaceStatus.FromBytes(r);
    }

    public byte SetUartCtrlConfig(UartCtrlConfig config)
    {
        if (!ControlTransferOut(VC.XPORT.UART_CONFIG, 0, config.ToBytes()))
            return 0xFF;
        System.Threading.Thread.Sleep(250);
        var st = GetCtrlIfaceStatus();
        return st?.UartLastStatus ?? (byte)0xFF;
    }

    public byte SetI2cCtrlConfig(I2cCtrlConfig config)
    {
        if (!ControlTransferOut(VC.XPORT.I2C_CONFIG, 0, config.ToBytes()))
            return 0xFF;
        System.Threading.Thread.Sleep(250);
        var st = GetCtrlIfaceStatus();
        return st?.I2cLastStatus ?? (byte)0xFF;
    }

    // ── Stereo upmixer (RP2350 only) ──────────────────────────────

    private static readonly VendorCommand[] UpmixParamCommands =
    {
        VC.FX.UPMIX_ENABLE, VC.FX.UPMIX_CENTER_MODE, VC.FX.UPMIX_SURROUND_MODE,
        VC.FX.UPMIX_STRENGTH, VC.FX.UPMIX_CENTER_WIDTH, VC.FX.UPMIX_THRESHOLD,
        VC.FX.UPMIX_ATTACK, VC.FX.UPMIX_RELEASE, VC.FX.UPMIX_DET_HPF,
        VC.FX.UPMIX_SUR_DELAY, VC.FX.UPMIX_SUR_HPF, VC.FX.UPMIX_SUR_LPF,
        VC.FX.UPMIX_DECORR, VC.FX.UPMIX_PRESENCE,
        VC.FX.UPMIX_SOURCE_A, VC.FX.UPMIX_SOURCE_B,
        VC.FX.UPMIX_ACTIVE_COUNTS, VC.FX.UPMIX_BACK_OFFSET,
    };

    public bool SetUpmixConfig(UpmixConfig cfg) =>
        ControlTransferOut(VC.FX.UPMIX_CONFIG, 0, cfg.ToBytes());

    public bool SetUpmixConfig(int profile, UpmixProfile p) =>
        profile >= 0 && profile < UpmixLimits.NumProfiles &&
        ControlTransferOut(VC.FX.UPMIX_CONFIG, (ushort)profile, p.BaseToBytes());

    public UpmixConfig? GetUpmixConfig()
    {
        var r = ControlTransferIn(VC.FX.UPMIX_CONFIG, 0, UpmixConfig.WireSize);
        return r == null ? null : UpmixConfig.FromBytes(r);
    }

    public bool GetUpmixProfile(int profile, out UpmixProfile result)
    {
        result = new UpmixProfile();
        if (profile < 0 || profile >= UpmixLimits.NumProfiles) return false;
        var baseBytes = ControlTransferIn(VC.FX.UPMIX_CONFIG, (ushort)profile, UpmixProfile.BaseWireSize);
        if (baseBytes == null || baseBytes.Length < UpmixProfile.BaseWireSize) return false;
        var extBytes = ControlTransferIn(VC.FX.UPMIX_CONFIG_EXT, (ushort)profile, UpmixProfile.ExtWireSize);
        if (extBytes == null || extBytes.Length < UpmixProfile.ExtWireSize) return false;
        result.DecodeBase(baseBytes);
        result.DecodeExt(extBytes);
        return true;
    }

    public bool SetUpmixConfigExt(int profile, UpmixProfile p) =>
        profile >= 0 && profile < UpmixLimits.NumProfiles &&
        ControlTransferOut(VC.FX.UPMIX_CONFIG_EXT, (ushort)profile, p.ExtToBytes());

    public bool SetUpmixRoute(int profile, int gen, UpmixRoute route) =>
        profile >= 0 && profile < UpmixLimits.NumProfiles &&
        gen >= 0 && gen < UpmixLimits.NumGen &&
        ControlTransferOut(VC.FX.UPMIX_ROUTE, (ushort)((profile << 8) | gen), route.ToBytes());

    public bool SetUpmixParam(ushort paramId, float value) => SetUpmixParam(0, paramId, value);

    public bool SetUpmixParam(int profile, ushort paramId, float value) =>
        profile >= 0 && profile < UpmixLimits.NumProfiles &&
        paramId < UpmixParamCommands.Length &&
        ControlTransferOut(UpmixParamCommands[paramId], (ushort)profile, BitConverter.GetBytes(value));

    public float? GetUpmixParam(ushort paramId) => GetUpmixParam(0, paramId);

    public float? GetUpmixParam(int profile, ushort paramId)
    {
        if (profile < 0 || profile >= UpmixLimits.NumProfiles || paramId >= UpmixParamCommands.Length) return null;
        var r = ControlTransferIn(UpmixParamCommands[paramId], (ushort)profile, 4);
        return r != null && r.Length >= 4 ? BitConverter.ToSingle(r, 0) : (float?)null;
    }

    public UpmixStatus? GetUpmixStatus()
    {
        var r = ControlTransferIn(VC.FX.UPMIX_STATUS, 0, UpmixStatus.WireSize);
        return r == null ? null : UpmixStatus.FromBytes(r);
    }

    // ── Stereo Spatializer (wire V36, FX 0x08B0-0x08BA) ─────────

    public bool SetSpatialConfig(SpatialConfig cfg) =>
        ControlTransferOut(VC.FX.SPATIAL_CONFIG, 0, cfg.ToBytes());

    public SpatialConfig? GetSpatialConfig()
    {
        var r = ControlTransferIn(VC.FX.SPATIAL_CONFIG, 0, SpatialConfig.WireSize);
        return r == null ? null : SpatialConfig.FromBytes(r);
    }

    public bool SetSpatialEnabled(bool on) =>
        ControlTransferOut(VC.FX.SPATIAL_ENABLE, 0, new[] { on ? (byte)1 : (byte)0 });

    public bool SetSpatialMode(byte mode) =>
        ControlTransferOut(VC.FX.SPATIAL_MODE, 0, new[] { mode });

    public bool SetSpatialPairs(byte pairMask) =>
        ControlTransferOut(VC.FX.SPATIAL_PAIRS, 0, new[] { pairMask });

    public bool SetSpatialWidth(float pct) => ControlTransferOut(VC.FX.SPATIAL_WIDTH, 0, BitConverter.GetBytes(pct));
    public bool SetSpatialBassWidth(float pct) => ControlTransferOut(VC.FX.SPATIAL_BASS_WIDTH, 0, BitConverter.GetBytes(pct));
    public bool SetSpatialShelf(float hz) => ControlTransferOut(VC.FX.SPATIAL_SHELF, 0, BitConverter.GetBytes(hz));
    public bool SetSpatialSpan(float deg) => ControlTransferOut(VC.FX.SPATIAL_SPAN, 0, BitConverter.GetBytes(deg));
    public bool SetSpatialAtten(float db) => ControlTransferOut(VC.FX.SPATIAL_ATTEN, 0, BitConverter.GetBytes(db));
    public bool SetSpatialMid(float pct) => ControlTransferOut(VC.FX.SPATIAL_MID, 0, BitConverter.GetBytes(pct));
    public bool SetSpatialTrim(float db) => ControlTransferOut(VC.FX.SPATIAL_TRIM, 0, BitConverter.GetBytes(db));

    // ── Psychoacoustic bass ──────────────────────────────────────

    private bool SetPsybassFloat(VendorCommand cmd, float value) =>
        ControlTransferOut(cmd, 0, BitConverter.GetBytes(value));

    private float? GetPsybassFloat(VendorCommand cmd)
    {
        var r = ControlTransferIn(cmd, 0, 4);
        return r != null && r.Length >= 4 ? BitConverter.ToSingle(r, 0) : (float?)null;
    }

    public bool SetPsybassEnabled(bool on) =>
        ControlTransferOut(VC.FX.PSYBASS_ENABLE, 0, new[] { on ? (byte)1 : (byte)0 });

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

    // ── Subharmonic synthesizer ──────────────

    private bool SetFloat(VendorCommand cmd, float value) => ControlTransferOut(cmd, 0, BitConverter.GetBytes(value));

    private float? GetFloat(VendorCommand cmd, ushort value = 0)
    {
        var r = ControlTransferIn(cmd, value, 4);
        return r != null && r.Length >= 4 ? BitConverter.ToSingle(r, 0) : (float?)null;
    }

    private bool SetByte(VendorCommand cmd, byte value) => ControlTransferOut(cmd, 0, new[] { value });

    private byte? GetByte(VendorCommand cmd, ushort value = 0)
    {
        var r = ControlTransferIn(cmd, value, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public bool SetSubharmEnabled(bool on) => SetByte(VC.FX.SUBHARM_ENABLE, on ? (byte)1 : (byte)0);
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
    public bool SetSubharmSolo(bool solo) => SetByte(VC.FX.SUBHARM_SOLO, solo ? (byte)1 : (byte)0);
    public bool? GetSubharmSolo() => GetByte(VC.FX.SUBHARM_SOLO) is { } b ? b != 0 : null;

    public bool SetSubharmMask(ushort mask) =>
        ControlTransferOut(VC.FX.SUBHARM_MASK, 0, new[] { (byte)(mask & 0xFF), (byte)(mask >> 8) });

    public ushort? GetSubharmMask()
    {
        var r = ControlTransferIn(VC.FX.SUBHARM_MASK, 0, 2);
        return r != null && r.Length >= 2 ? BitConverter.ToUInt16(r, 0) : (ushort?)null;
    }

    public float? GetSubharmHeadroom() => GetFloat(VC.FX.SUBHARM_HEADROOM);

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

    // ── Tube modeller ─────────────────────────────────────────────

    private static readonly VendorCommand[] TubeParamCommands =
    {
        VC.FX.TUBE_ENABLE, VC.FX.TUBE_OUTPUT_MASK, VC.FX.TUBE_TYPE, VC.FX.TUBE_DRIVE,
        VC.FX.TUBE_BIAS, VC.FX.TUBE_ASYM, VC.FX.TUBE_HARDNESS, VC.FX.TUBE_SAG,
        VC.FX.TUBE_RECTIFIER, VC.FX.TUBE_XFMR_ENABLE, VC.FX.TUBE_XFMR_DAMPING,
        VC.FX.TUBE_XFMR_RES, VC.FX.TUBE_MIX, VC.FX.TUBE_TRIM,
    };

    public bool SetTubeParam(ushort index, float value) =>
        index < TubeParamCommands.Length &&
        ControlTransferOut(TubeParamCommands[index], 0, BitConverter.GetBytes(value));

    public float? GetTubeParam(ushort index) =>
        index < TubeParamCommands.Length ? GetFloat(TubeParamCommands[index]) : null;

    // ── Output limiter ─────────────────────────────────────────────────

    private static readonly VendorCommand[] LimiterParamCommands =
    {
        VC.DYN.LIMITER_ENABLE, VC.DYN.LIMITER_THRESHOLD, VC.DYN.LIMITER_RELEASE, VC.DYN.LIMITER_LINK_GROUP,
    };

    public bool SetLimiterParam(int output, byte index, float value) =>
        index < LimiterParamCommands.Length &&
        ControlTransferOut(LimiterParamCommands[index], (ushort)(output & 0xFF), BitConverter.GetBytes(value));

    public float? GetLimiterParam(int output, byte index) =>
        output is >= 0 and < 0xFF && index < LimiterParamCommands.Length
            ? GetFloat(LimiterParamCommands[index], (ushort)output)
            : null;

    public float[]? GetLimiterMeter(int outputs)
    {
        if (outputs <= 0) return null;
        var r = ControlTransferIn(VC.DYN.LIMITER_METERS, 0, outputs * 2);
        if (r == null || r.Length < 2) return null;
        var gr = new float[Math.Min(outputs, r.Length / 2)];
        for (int i = 0; i < gr.Length; i++) gr[i] = BitConverter.ToUInt16(r, i * 2) / 100f;
        return gr;
    }

    public (bool Engaged, int LookaheadSamples, int BlockSamples, int Outputs)? GetLimiterStatus()
    {
        var r = ControlTransferIn(VC.DYN.LIMITER_STATUS, 0, 4);
        if (r == null || r.Length < 4) return null;
        return (r[0] != 0, r[1], r[2], r[3]);
    }

    // ── Core 1, build info, LG Sound Sync status ──────────────────────────────

    public int? GetCore1Mode() => GetByte(VC.SYS.CORE1_MODE);

    public bool? GetCore1Conflict(int output) =>
        GetByte(VC.ROUTE.OUTPUT_ENABLE_CONFLICT, (ushort)output) is { } b ? b != 0 : null;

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

    // ── ADAT input (RP2350) ───────────────────────────────────────

    public byte SetAdatInputEnable(bool enable) =>
        LegacyAction(VC.INPUT.ADAT_RX_ENABLE, 0, new[] { (byte)(enable ? 1 : 0) });

    public bool? GetAdatInputEnable()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_ENABLE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] != 0 : (bool?)null;
    }

    private static readonly IReadOnlyDictionary<LinkStatus, byte> AdatRxPinOverrides =
        new Dictionary<LinkStatus, byte> { [LinkStatus.VcState] = 2 };

    public byte SetAdatInputPin(byte pin) =>
        LegacyAction(VC.INPUT.ADAT_RX_PIN, 0, new[] { pin }, overrides: AdatRxPinOverrides);

    public byte? GetAdatInputPin()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_PIN, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public byte SetAdatInputClockMode(byte mode) =>
        LegacyAction(VC.INPUT.ADAT_RX_CLOCK_MODE, 0, new[] { (byte)(mode == 1 ? 1 : 0) });

    public byte? GetAdatInputClockMode()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_CLOCK_MODE, 0, 1);
        return r != null && r.Length >= 1 ? r[0] : (byte?)null;
    }

    public AdatInputStatus? GetAdatInputStatus()
    {
        var r = ControlTransferIn(VC.INPUT.ADAT_RX_STATUS, 0, AdatInputStatus.WireSize);
        return r == null ? null : AdatInputStatus.FromBytes(r);
    }

    public byte? GetI2sRxPin(int pair = 0)
    {
        var response = ControlTransferIn(VC.INPUT.I2S_RX_PIN, (ushort)(pair & 0xFF), 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    public byte SetI2sRxPin(byte pin, int pair = 0) =>
        LegacyAction(VC.INPUT.I2S_RX_PIN, (ushort)(pair & 0xFF), new[] { pin });

    public byte? GetI2sInputChannels()
    {
        var response = ControlTransferIn(VC.INPUT.I2S_RX_CHANNELS, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    private static readonly IReadOnlyDictionary<LinkStatus, byte> I2sRxChannelsOverrides =
        new Dictionary<LinkStatus, byte> { [LinkStatus.VcValue] = 1, [LinkStatus.VcUnsupported] = 3 };

    public byte SetI2sInputChannels(int count) =>
        LegacyAction(VC.INPUT.I2S_RX_CHANNELS, 0, new[] { (byte)(count & 0xFF) }, overrides: I2sRxChannelsOverrides);

    public bool SetInputRate(uint hz) =>
        ControlTransferOut(VC.INPUT.I2S_RX_RATE, 0, BitConverter.GetBytes(hz));

    public (uint currentHz, uint selectedI2sHz)? GetInputRate()
    {
        var sys = ControlTransferIn(VC.SYS.SYSTEM_STATUS, 0, 16);
        var i2s = ControlTransferIn(VC.INPUT.I2S_RX_RATE, 0, 4);
        if (sys == null || sys.Length < 8 || i2s == null || i2s.Length < 4) return null;
        return (BitConverter.ToUInt32(sys, 4), BitConverter.ToUInt32(i2s, 0));
    }

    #endregion

    #region External DAC Hardware Mute (V10+)

    public bool SetDacHwMute(DacHwMuteConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return ControlTransferOut(VC.OUTPUT.DAC_MUTE_CONFIG, 0, config.ToWireBytes());
    }

    public DacHwMuteConfig? GetDacHwMute()
    {
        var response = ControlTransferIn(VC.OUTPUT.DAC_MUTE_CONFIG, 0, DacHwMuteConfig.WireSize);
        return DacHwMuteConfig.TryParse(response);
    }

    private static readonly IReadOnlyDictionary<LinkStatus, byte> DacMuteTestOverrides =
        new Dictionary<LinkStatus, byte> { [LinkStatus.VcState] = 3 };

    public byte TestDacHwMute() =>
        LegacyAction(VC.OUTPUT.DAC_MUTE_TEST, 0, ReadOnlySpan<byte>.Empty, overrides: DacMuteTestOverrides);

    #endregion

    #region LG Sound Sync (V8+)

    public bool SetLgSoundSyncEnabled(bool enabled)
    {
        return ControlTransferOut(VC.INPUT.LG_SOUND_SYNC_ENABLE, 0,
                                  new[] { (byte)(enabled ? 1 : 0) });
    }

    public bool? GetLgSoundSyncEnabled()
    {
        var response = ControlTransferIn(VC.INPUT.LG_SOUND_SYNC_ENABLE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0] != 0;
    }

    #endregion

    #region Buffer Statistics

    public BufferStatsPacket? GetBufferStats()
    {
        var response = ControlTransferIn(VC.SYS.BUFFER_STATS, 0, BufferStatsPacket.PacketSize);
        return response != null ? BufferStatsPacket.Parse(response) : null;
    }

    public bool ResetBufferStats() =>
        ControlTransferOut(VC.SYS.STATS_RESET, 0, new byte[] { 1 });

    #endregion

    #region Preset Commands

    public byte SavePreset(int slot) =>
        LegacyAction(VC.STORE.PRESET_SAVE, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Preset);

    public byte LoadPreset(int slot) =>
        LegacyAction(VC.STORE.PRESET_LOAD, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Preset);

    public byte DeletePreset(int slot) =>
        LegacyAction(VC.STORE.PRESET_DELETE, (ushort)slot, ReadOnlySpan<byte>.Empty, LegacyActionFamily.Preset);

    public bool SetPresetName(int slot, string name)
    {
        var data = new byte[32];
        var bytes = System.Text.Encoding.UTF8.GetBytes(ChannelNameLimit.Fit(name));
        Array.Copy(bytes, data, Math.Min(bytes.Length, 31));
        return ControlTransferOut(VC.STORE.PRESET_NAME, (ushort)slot, data);
    }

    public string? GetPresetName(int slot)
    {
        var response = ControlTransferIn(VC.STORE.PRESET_NAME, (ushort)slot, 32);
        if (response == null || response.Length < 1) return null;
        return System.Text.Encoding.UTF8.GetString(response).TrimEnd('\0');
    }

    public int GetActivePreset()
    {
        var response = ControlTransferIn(VC.STORE.PRESET_ACTIVE, 0, 1);
        if (response == null || response.Length < 1) return -1;
        return response[0] == 0xFF ? -1 : response[0];
    }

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

    public bool SetPresetStartup(byte mode, byte defaultSlot)
    {
        return ControlTransferOut(VC.STORE.STARTUP, 0, new[] { mode, defaultSlot });
    }

    public bool SetOutputConfigMode(byte mode)
    {
        return ControlTransferOut(VC.STORE.OUTPUT_CONFIG_MODE, 0, new[] { mode });
    }

    public byte? GetOutputConfigMode()
    {
        var response = ControlTransferIn(VC.STORE.OUTPUT_CONFIG_MODE, 0, 1);
        if (response == null || response.Length < 1) return null;
        return response[0];
    }

    public byte ClearAllPresets()
    {
        for (int i = 0; i < 10; i++)
        {
            var result = DeletePreset(i);
            if (result != PresetResult.Ok && result != PresetResult.SlotEmpty)
                return result;
            if (i < 9) System.Threading.Thread.Sleep(50);
        }
        return PresetResult.Ok;
    }

    #endregion

    #region Channel Name Commands

    public bool SetChannelNameOnDevice(int channel, string name)
    {
        var data = new byte[32];
        var bytes = System.Text.Encoding.UTF8.GetBytes(ChannelNameLimit.Fit(name));
        Array.Copy(bytes, data, Math.Min(bytes.Length, 31));
        return ControlTransferOut(VC.ROUTE.CHANNEL_NAME,
            (ushort)ChannelMap.AppToWire(channel, NumInputChannels), data);
    }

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

        _bandWriter.Dispose();
        _transport.Dispose();

        GC.SuppressFinalize(this);
    }
}
