using System.Runtime.InteropServices.WindowsRuntime;
using DSPiConsole.Core.Link;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace DSPiConsole.Usb.Transport.Ble;

// Unproven over the air: written against the documented behaviour of
// Windows.Devices.Bluetooth, on a PC with no Bluetooth radio. Everything above
// IBleCentral is tested against a simulated board.

/// <summary>This PC's Bluetooth radio through Windows.Devices.Bluetooth. It
/// asks nothing on a timer: a device watcher says when an adapter comes or
/// goes, and the radio when it is switched.</summary>
public sealed class WinRtBleCentral : IBleCentral
{
    private const int AccessDenied = unchecked((int)0x80070005);

    private readonly object _lock = new();
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private DeviceWatcher? _adapters;
    private Radio? _radio;
    private BluetoothLEAdvertisementWatcher? _watcher;
    private BleAvailability _availability = BleAvailability.Unknown;
    private bool _disposed;

    public BleAvailability Availability { get { lock (_lock) return _availability; } }
    public event EventHandler? AvailabilityChanged;
    public event EventHandler<ulong>? Sighted;

    public void Refresh() => _ = Task.Run(RefreshAsync);

    private async Task RefreshAsync()
    {
        await _refreshing.WaitAsync().ConfigureAwait(false);
        try
        {
            WatchAdapters();
            BleAvailability found;
            try { found = await LookAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                LinkLog.Write($"bluetooth: reading the adapter failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
                found = ex.HResult == AccessDenied ? BleAvailability.Denied : BleAvailability.None;
            }
            Set(found);
        }
        finally { _refreshing.Release(); }
    }

    private async Task<BleAvailability> LookAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        var radio = adapter is { IsLowEnergySupported: true, IsCentralRoleSupported: true } ? await adapter.GetRadioAsync() : null;
        lock (_lock)
        {
            if (_radio != null) _radio.StateChanged -= OnRadio;
            _radio = _disposed ? null : radio;
            if (_radio != null) _radio.StateChanged += OnRadio;
        }
        // Without a radio object its state is unknown; scanning will tell.
        return adapter is not { IsLowEnergySupported: true, IsCentralRoleSupported: true } ? BleAvailability.None
            : radio == null ? BleAvailability.On : StateOf(radio);
    }

    private static BleAvailability StateOf(Radio radio) =>
        radio.State == RadioState.On ? BleAvailability.On : BleAvailability.Off;

    private void OnRadio(Radio sender, object args)
    {
        try { Set(StateOf(sender)); }
        catch (Exception ex) { LinkLog.Write($"bluetooth: reading the radio failed: {ex.GetType().Name}"); }
    }

    /// <summary>An adapter plugged in or removed later (a USB one, say).</summary>
    private void WatchAdapters()
    {
        lock (_lock)
        {
            if (_adapters != null || _disposed) return;
            try
            {
                var w = DeviceInformation.CreateWatcher(BluetoothAdapter.GetDeviceSelector());
                // The first round lists what Refresh reads anyway.
                bool listed = false;
                w.EnumerationCompleted += (_, _) => listed = true;
                w.Added += (_, _) => { if (listed) Refresh(); };
                w.Removed += (_, _) => Refresh();
                w.Updated += (_, _) => { };
                w.Start();
                _adapters = w;
            }
            catch (Exception ex) { LinkLog.Write($"bluetooth: watching for adapters failed: {ex.GetType().Name}"); }
        }
    }

    private void Set(BleAvailability value)
    {
        lock (_lock)
        {
            if (_disposed || _availability == value) return;
            _availability = value;
        }
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Listening ──

    public void StartScan()
    {
        lock (_lock)
        {
            if (_disposed || _watcher != null) return;
            try
            {
                // Windows matches the filter, so nothing wakes the app for other
                // devices. The name is in the scan response, which carries no
                // service and would not pass: it is read by USB or DISCOVER instead.
                var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                w.AdvertisementFilter.Advertisement.ServiceUuids.Add(BleWire.Service);
                w.Received += OnReceived;
                w.Stopped += OnStopped;
                w.Start();
                _watcher = w;
            }
            catch (Exception ex)
            {
                LinkLog.Write($"bluetooth: listening failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
                // Off, so it is not tried again until something changes.
                _ = Task.Run(() => Set(ex.HResult == AccessDenied ? BleAvailability.Denied : BleAvailability.Off));
            }
        }
    }

    public void StopScan()
    {
        BluetoothLEAdvertisementWatcher? w;
        lock (_lock)
        {
            w = _watcher;
            _watcher = null;
        }
        if (w == null) return;
        w.Received -= OnReceived;
        w.Stopped -= OnStopped;
        try { w.Stop(); } catch (Exception) { }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        try
        {
            lock (_lock) if (!ReferenceEquals(sender, _watcher)) return;
            Sighted?.Invoke(this, e.BluetoothAddress);
        }
        catch (Exception ex) { LinkLog.Write($"bluetooth: an advertisement threw {ex.GetType().Name}"); }
    }

    /// <summary>Stopped by Windows, not by us: the radio went off, or policy.</summary>
    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(sender, _watcher)) return;
            _watcher = null;
        }
        LinkLog.Write($"bluetooth: listening stopped: {e.Error}");
        switch (e.Error)
        {
            case BluetoothError.DisabledByPolicy or BluetoothError.DisabledByUser or BluetoothError.ConsentRequired:
                Set(BleAvailability.Denied);
                break;
            case BluetoothError.RadioNotAvailable:
                Set(BleAvailability.Off);
                break;
            case BluetoothError.NotSupported:
                Set(BleAvailability.None);
                break;
        }
    }

    public IBleConnection Connection(ulong address) => new WinRtBleConnection(address);

    public void Dispose()
    {
        DeviceWatcher? adapters;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            adapters = _adapters;
            _adapters = null;
            if (_radio != null) _radio.StateChanged -= OnRadio;
            _radio = null;
        }
        StopScan();
        try { adapters?.Stop(); } catch (Exception) { }
    }
}

/// <summary>One GATT connection. Windows connects when the services are read
/// and drops the link some time after every object made from the device is
/// released, so all of them are kept here and released together.</summary>
internal sealed class WinRtBleConnection : IBleConnection
{
    private readonly ulong _address;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly object _lock = new();
    private BleConnectionHandler? _handler;
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _command, _reply;
    private bool _ended;

    public WinRtBleConnection(ulong address) => _address = address;

    public void Open(TimeSpan timeout, BleConnectionHandler handler)
    {
        _handler = handler;
        _ = Task.Run(() => OpenAsync(timeout));
    }

    public int FragmentData
    {
        get
        {
            // Read per message: Windows agrees the MTU by itself, some time after connecting.
            try { lock (_lock) return BleWire.FragmentData(_session?.MaxPduSize ?? BleWire.MinMtu); }
            catch (Exception) { return BleWire.FragmentData(BleWire.MinMtu); }
        }
    }

    private async Task OpenAsync(TimeSpan timeout)
    {
        var stage = "connecting";
        CancellationTokenSource? limit = null;
        try
        {
            limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(timeout);
            var ct = limit.Token;

            // The device's address is random static; asking for a public one would not find it.
            var device = await BluetoothLEDevice.FromBluetoothAddressAsync(_address, BluetoothAddressType.Random).AsTask(ct).ConfigureAwait(false);
            if (device == null) { End("the device was not found"); return; }
            if (!Keep(device, () => _device = device)) return;
            device.ConnectionStatusChanged += OnConnectionStatus;

            var session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(ct).ConfigureAwait(false);
            if (session != null)
            {
                if (!Keep(session, () => _session = session)) return;
                if (session.CanMaintainConnection) session.MaintainConnection = true;
            }

            // Uncached throughout: the device never says when its services change.
            stage = "finding the control service";
            var services = await device.GetGattServicesForUuidAsync(BleWire.Service, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
            var service = services.Status == GattCommunicationStatus.Success ? services.Services.FirstOrDefault() : null;
            if (service == null) { End($"{stage}: {services.Status}"); return; }
            if (!Keep(service, () => _service = service)) return;

            stage = "finding its characteristics";
            var command = await Characteristic(service, BleWire.Command, ct).ConfigureAwait(false);
            var reply = await Characteristic(service, BleWire.Reply, ct).ConfigureAwait(false);
            if (command == null || reply == null) { End($"{stage}: missing"); return; }

            stage = "turning on replies";
            lock (_lock)
            {
                if (_ended) return;
                _command = command;
                _reply = reply;
                reply.ValueChanged += OnValue;
            }
            var subscribed = await reply.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct).ConfigureAwait(false);
            if (subscribed != GattCommunicationStatus.Success) { End($"{stage}: {subscribed}"); return; }
            lock (_lock) if (_ended) return;
        }
        catch (OperationCanceledException) { End($"{stage} took too long"); return; }
        catch (Exception ex) { End($"{stage}: {ex.GetType().Name} 0x{ex.HResult:X8}"); return; }
        finally { limit?.Dispose(); }
        LinkLog.Write($"bluetooth: connected, {FragmentData} bytes per fragment");
        _handler!.Ready();
    }

    private static async Task<GattCharacteristic?> Characteristic(GattDeviceService service, Guid uuid, CancellationToken ct)
    {
        var r = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        return r.Status == GattCommunicationStatus.Success ? r.Characteristics.FirstOrDefault() : null;
    }

    /// <summary>Stores what an await produced, or releases it if the
    /// connection was closed meanwhile.</summary>
    private bool Keep(IDisposable made, Action store)
    {
        lock (_lock)
        {
            if (!_ended) { store(); return true; }
        }
        made.Dispose();
        return false;
    }

    private void OnConnectionStatus(BluetoothLEDevice sender, object args)
    {
        try
        {
            if (sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected) return;
        }
        catch (Exception) { }
        // Off the callback: releasing the device inside its own event can hang.
        _ = Task.Run(() => End("disconnected"));
    }

    private void OnValue(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            lock (_lock) if (_ended) return;
            _handler!.Notified(args.CharacteristicValue.ToArray());
        }
        catch (Exception ex) { LinkLog.Write($"bluetooth: a notification threw {ex.GetType().Name}"); }
    }

    public async Task<bool> Write(IReadOnlyList<byte[]> fragments, bool confirmLast)
    {
        try
        {
            await _writing.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                for (int i = 0; i < fragments.Count; i++)
                {
                    GattCharacteristic? command;
                    lock (_lock) command = _ended ? null : _command;
                    if (command == null) return false;
                    var option = confirmLast && i == fragments.Count - 1
                        ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
                    // Awaited one by one, which keeps them in order.
                    var r = await command.WriteValueWithResultAsync(fragments[i].AsBuffer(), option).AsTask(_stop.Token).ConfigureAwait(false);
                    if (r.Status == GattCommunicationStatus.Success) continue;
                    // A dropped fragment is a lost request, which is sent again;
                    // a dropped link says so itself, or shows here first.
                    if (r.Status == GattCommunicationStatus.Unreachable) _ = Task.Run(() => End("the device could not be reached"));
                    return false;
                }
                return true;
            }
            finally { _writing.Release(); }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            LinkLog.Write($"bluetooth: a write failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
    }

    private void End(string reason)
    {
        if (Release()) _handler?.Closed(reason);
    }

    public void Close() => _ = Task.Run(Release);

    /// <summary>True for the first call.</summary>
    private bool Release()
    {
        BluetoothLEDevice? device;
        GattSession? session;
        GattDeviceService? service;
        GattCharacteristic? reply;
        lock (_lock)
        {
            if (_ended) return false;
            _ended = true;
            (device, session, service, reply) = (_device, _session, _service, _reply);
            _device = null;
            _session = null;
            _service = null;
            _command = _reply = null;
        }
        _stop.Cancel();
        Try(() => { if (reply != null) reply.ValueChanged -= OnValue; });
        Try(() => { if (device != null) device.ConnectionStatusChanged -= OnConnectionStatus; });
        Try(() => { if (session is { MaintainConnection: true }) session.MaintainConnection = false; });
        Try(() => service?.Dispose());
        Try(() => session?.Dispose());
        Try(() => device?.Dispose());
        return true;
    }

    private static void Try(Action release)
    {
        try { release(); } catch (Exception) { }
    }
}
