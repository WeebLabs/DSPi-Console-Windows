using System.Text.Json;
using DSPiConsole.Core.Models;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// The non-secret half of an adopted Wi-Fi device. The token lives in
/// <see cref="WifiTokenStore"/>. Port of the macOS Console's WiFiDeviceRecord,
/// plus the device's name for the picker.
/// </summary>
public sealed record WifiDeviceRecord
{
    /// <summary>USB serial, 16 upper-case hex characters.</summary>
    public string Serial { get; init; } = "";
    /// <summary>Radio MAC, lower-case and colon separated.</summary>
    public string Mac { get; init; } = "";
    /// <summary>The device's name when adopted or last seen over USB; may be empty.</summary>
    public string Name { get; init; } = "";
    /// <summary>The UDP control port in use (the firmware default is 43715).</summary>
    public ushort Port { get; init; } = WifiControlConfig.DefaultPort;
    /// <summary>Last IPv4 address or host name the device was seen at.</summary>
    public string? LastHost { get; init; }
    /// <summary>The token was set from this PC (and is in the token store).</summary>
    public bool TokenSetHere { get; init; }
    public DateTimeOffset AdoptedAt { get; init; }
}

/// <summary>
/// Remembered Wi-Fi devices, one per serial, in a plain JSON file (nothing
/// secret in it). Thread safe.
/// </summary>
public sealed class WifiDeviceRecords
{
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, WifiDeviceRecord>? _cache;

    /// <summary>The app's records; the settings page writes them and discovery reads them.</summary>
    public static WifiDeviceRecords Shared { get; } = new();

    /// <summary>Raised (off the UI thread possibly) after any change.</summary>
    public event EventHandler? Changed;

    /// <param name="path">The records file; tests pass their own. Defaults to
    /// %LOCALAPPDATA%\DSPiConsole\wifi-devices.json.</param>
    public WifiDeviceRecords(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSPiConsole", "wifi-devices.json");
    }

    /// <summary>Every record, oldest adoption first.</summary>
    public IReadOnlyList<WifiDeviceRecord> All
    {
        get { lock (_lock) return Map().Values.OrderBy(r => r.AdoptedAt).ToList(); }
    }

    public WifiDeviceRecord? RecordFor(string serial)
    {
        lock (_lock) return Map().GetValueOrDefault(Key(serial));
    }

    /// <summary>For a DISCOVER reply or an mDNS answer that carries the MAC.</summary>
    public WifiDeviceRecord? RecordForMac(string mac)
    {
        var wanted = RadioReplies.NormalizedMac(mac);
        lock (_lock) return Map().Values.FirstOrDefault(r => r.Mac == wanted);
    }

    /// <summary>Insert or replace the record for <c>record.Serial</c>.</summary>
    public void Save(WifiDeviceRecord record)
    {
        var r = record with { Serial = Key(record.Serial), Mac = RadioReplies.NormalizedMac(record.Mac) };
        lock (_lock)
        {
            var map = new Dictionary<string, WifiDeviceRecord>(Map()) { [r.Serial] = r };
            Write(map);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Change an existing record; nothing when there is none.</summary>
    public void Update(string serial, Func<WifiDeviceRecord, WifiDeviceRecord> change)
    {
        lock (_lock)
        {
            var map = new Dictionary<string, WifiDeviceRecord>(Map());
            if (!map.TryGetValue(Key(serial), out var r)) return;
            var n = change(r) with { Serial = r.Serial };
            n = n with { Mac = RadioReplies.NormalizedMac(n.Mac) };
            if (n == r) return;
            map[r.Serial] = n;
            Write(map);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string serial)
    {
        lock (_lock)
        {
            var map = new Dictionary<string, WifiDeviceRecord>(Map());
            if (!map.Remove(Key(serial))) return;
            Write(map);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string Key(string serial) => serial.Trim().ToUpperInvariant();

    /// <summary>The records. A briefly locked file is retried; one that still
    /// can't be read gives an empty, uncached map, and <see cref="Write"/> does
    /// not save over it, so other devices' records are never lost.</summary>
    private Dictionary<string, WifiDeviceRecord> Map()
    {
        if (_cache != null) return _cache;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return _cache = Load();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 2) return new();
                Thread.Sleep(50);
            }
        }
    }

    private Dictionary<string, WifiDeviceRecord> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new();
            var list = JsonSerializer.Deserialize<List<WifiDeviceRecord>>(File.ReadAllBytes(_path)) ?? new();
            var map = new Dictionary<string, WifiDeviceRecord>();
            foreach (var r in list.Where(r => !string.IsNullOrWhiteSpace(r.Serial))) map[Key(r.Serial)] = r;
            return map;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private void Write(Dictionary<string, WifiDeviceRecord> map)
    {
        if (_cache == null) return;   // the file could not be read: never write over it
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
            // Kept in memory for this run; the next adoption writes it again.
        }
    }
}
