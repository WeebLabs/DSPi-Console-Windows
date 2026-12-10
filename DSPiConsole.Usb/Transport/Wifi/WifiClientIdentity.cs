using System.Security.Cryptography;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// Who this Console install is to a device's one-network-controller rule: a
/// random 8-byte ID made once and this PC's name. Not a secret. Rules:
/// firmware current_architecture.md "One network controller". Port of the
/// macOS Console's WiFiClientIdentity.
/// </summary>
public sealed record WifiClientIdentity(byte[] ClientId, string Name)
{
    /// <summary>The stored ID (made on first use) and this PC's current name.</summary>
    public static WifiClientIdentity Current(WifiClientIdStore? store = null) =>
        new((store ?? WifiClientIdStore.Default).Load(), PcName());

    /// <summary>The computer name, cut to 24 UTF-8 bytes on a character boundary.</summary>
    public static string PcName(string? raw = null)
    {
        raw ??= Environment.MachineName;
        if (string.IsNullOrWhiteSpace(raw)) raw = "PC";
        return WifiWire.TruncatedName(raw.Trim(), WifiWire.HolderNameLength);
    }

    public byte[] HelloPayload(bool take) => WifiWire.HelloPayload(ClientId, Name, take);

    public bool Equals(WifiClientIdentity? other) =>
        other is not null && ClientId.AsSpan().SequenceEqual(other.ClientId) && Name == other.Name;

    public override int GetHashCode() => HashCode.Combine(Convert.ToHexString(ClientId), Name);
}

/// <summary>
/// Keeps the client ID as 16 hex digits in one small file beside the app's
/// other per-user state (%LOCALAPPDATA%\DSPiConsole\wifi-client-id.txt). It is
/// not a secret, so it is stored plainly; a missing, damaged or all-zero value
/// is replaced by a new random one (zero is the firmware's anonymous client).
/// </summary>
public sealed class WifiClientIdStore
{
    public static readonly WifiClientIdStore Default = new();
    private readonly string _path;
    private readonly object _lock = new();
    private byte[]? _cached;

    /// <param name="path">The file; tests pass their own.</param>
    public WifiClientIdStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSPiConsole", "wifi-client-id.txt");
    }

    public byte[] Load()
    {
        lock (_lock)
        {
            if (_cached != null) return (byte[])_cached.Clone();
            byte[]? id = null;
            try
            {
                if (File.Exists(_path))
                {
                    var text = File.ReadAllText(_path).Trim();
                    if (text.Length == WifiWire.ClientIdLength * 2)
                        id = Convert.FromHexString(text);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { id = null; }
            if (id == null || id.All(b => b == 0))
            {
                id = RandomNumberGenerator.GetBytes(WifiWire.ClientIdLength);
                if (id.All(b => b == 0)) id[0] = 1;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    File.WriteAllText(_path, Convert.ToHexString(id).ToLowerInvariant());
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            _cached = id;
            return (byte[])id.Clone();
        }
    }
}
