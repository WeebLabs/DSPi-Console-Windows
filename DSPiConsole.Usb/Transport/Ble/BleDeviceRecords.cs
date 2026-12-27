using System.Text.Json;

namespace DSPiConsole.Usb.Transport.Ble;

/// <summary>What this PC knows of a device it can control over Bluetooth. The
/// token is the Wi-Fi one, in <see cref="Wifi.WifiTokenStore"/>: the device has
/// a single token for both links. There is no Bluetooth pairing.</summary>
public sealed record BleDeviceRecord
{
    /// <summary>USB serial, 16 upper-case hex characters.</summary>
    public string Serial { get; init; } = "";
    /// <summary>The device's own Bluetooth address, 12 hex digits, most
    /// significant first. The device keeps it until its wireless settings are
    /// reset. Null when it has none yet.</summary>
    public string? Address { get; init; }
    public string Name { get; init; } = "";
    /// <summary>Bluetooth control was on when last read or heard.</summary>
    public bool ControlOn { get; init; }
    /// <summary>The device takes any Console, with no token.</summary>
    public bool OpenMode { get; init; }

    internal ulong? AddressValue =>
        ulong.TryParse(Address, System.Globalization.NumberStyles.HexNumber, null, out var v) && v != 0 ? v : null;

    internal static string Format(ulong address) => address.ToString("X12");
}

/// <summary>The devices reachable over Bluetooth, one per serial, in a plain
/// JSON file (nothing secret in it). Thread safe.</summary>
public sealed class BleDeviceRecords
{
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, BleDeviceRecord>? _cache;

    /// <summary>The app's records.</summary>
    public static BleDeviceRecords Shared { get; } = new();

    /// <summary>After any change. Any thread.</summary>
    public event EventHandler? Changed;

    /// <param name="path">Tests pass their own. Defaults to
    /// %LOCALAPPDATA%\DSPiConsole\ble-devices.json.</param>
    public BleDeviceRecords(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSPiConsole", "ble-devices.json");
    }

    public IReadOnlyList<BleDeviceRecord> All
    {
        get { lock (_lock) return Map().Values.OrderBy(r => r.Serial, StringComparer.Ordinal).ToList(); }
    }

    public BleDeviceRecord? RecordFor(string serial)
    {
        lock (_lock) return Map().GetValueOrDefault(Key(serial));
    }

    public BleDeviceRecord? RecordAt(ulong address)
    {
        var wanted = BleDeviceRecord.Format(address);
        lock (_lock) return Map().Values.FirstOrDefault(r => r.Address == wanted);
    }

    /// <summary>What a USB read of the device says: remembered once Bluetooth
    /// control has been on, and kept up to date from then.</summary>
    public void NoteRead(BleDeviceRecord read)
    {
        if (read.ControlOn || RecordFor(read.Serial) != null) Save(read);
    }

    /// <summary>Insert or replace. An address belongs to one device: another
    /// record with it loses it. An empty name or a null address keeps the one stored.</summary>
    public void Save(BleDeviceRecord record)
    {
        lock (_lock)
        {
            var map = new Dictionary<string, BleDeviceRecord>(Map());
            var old = map.GetValueOrDefault(Key(record.Serial));
            var r = record with
            {
                Serial = Key(record.Serial),
                Name = string.IsNullOrWhiteSpace(record.Name) ? old?.Name ?? "" : record.Name.Trim(),
                Address = record.Address ?? old?.Address,
            };
            if (r == old) return;
            if (r.Address != null)
                foreach (var other in map.Values.Where(o => o.Address == r.Address && o.Serial != r.Serial).ToList())
                    map[other.Serial] = other with { Address = null };
            map[r.Serial] = r;
            Write(map);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string serial)
    {
        lock (_lock)
        {
            var map = new Dictionary<string, BleDeviceRecord>(Map());
            if (!map.Remove(Key(serial))) return;
            Write(map);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string Key(string serial) => serial.Trim().ToUpperInvariant();

    /// <summary>A file that can't be read gives an empty map that is not
    /// cached, and <see cref="Write"/> does not save over it (as
    /// <see cref="Wifi.WifiDeviceRecords"/>).</summary>
    private Dictionary<string, BleDeviceRecord> Map()
    {
        if (_cache != null) return _cache;
        try
        {
            if (!File.Exists(_path)) return _cache = new();
            var list = JsonSerializer.Deserialize<List<BleDeviceRecord>>(File.ReadAllBytes(_path)) ?? new();
            return _cache = list.Where(r => !string.IsNullOrWhiteSpace(r.Serial))
                .GroupBy(r => Key(r.Serial)).ToDictionary(g => g.Key, g => g.Last());
        }
        catch (JsonException) { return _cache = new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    private void Write(Dictionary<string, BleDeviceRecord> map)
    {
        if (_cache == null) return;
        _cache = map;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(map.Values.OrderBy(r => r.Serial).ToList(),
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory for this run; the next change writes it again.
        }
    }
}
