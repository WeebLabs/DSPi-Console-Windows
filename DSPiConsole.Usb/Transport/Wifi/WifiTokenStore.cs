using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DSPiConsole.Usb.Transport.Wifi;

/// <summary>
/// The 8-byte Wi-Fi control token of each adopted device, keyed by the
/// device's USB serial (DSPi Link spec 9.1.2, "The token"). Kept in one file
/// encrypted with DPAPI for the current Windows user, as
/// <see cref="DSPiConsole.Core.Link.LinkTokenStore"/> keeps hub tokens, so a
/// token can't be read by another account or copied to another machine. Port
/// of the macOS Console's WiFiTokenStore (which uses the keychain). A token
/// never appears in a log, a ToString or a plain-text file.
/// </summary>
public sealed class WifiTokenStore
{
    public const int TokenLength = 8;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DSPiConsole.WifiTokens.v1");
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, byte[]>? _cache;

    /// <summary>The app's store; the settings page writes it and the Wi-Fi link reads it.</summary>
    public static WifiTokenStore Shared { get; } = new();

    /// <param name="path">The token file; tests pass their own. Defaults to
    /// %LOCALAPPDATA%\DSPiConsole\wifi-tokens.dat.</param>
    public WifiTokenStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSPiConsole", "wifi-tokens.dat");
    }

    /// <summary>A device's token was set, replaced or removed; the argument is
    /// its serial. Raised on the changing thread.</summary>
    public event EventHandler<string>? Changed;

    /// <summary>A new token from the system's cryptographic random source. All
    /// zero means "remove the token" to the firmware, so it is never returned.</summary>
    public static byte[] MakeToken()
    {
        var bytes = new byte[TokenLength];
        do RandomNumberGenerator.Fill(bytes);
        while (bytes.All(b => b == 0));
        return bytes;
    }

    /// <summary>The token for <paramref name="serial"/>, or null. Only the Wi-Fi
    /// link and adoption may call this; a copy, so the caller may wipe it.</summary>
    public byte[]? TokenFor(string serial)
    {
        lock (_lock) return Entries().TryGetValue(Key(serial), out var t) ? (byte[])t.Clone() : null;
    }

    public bool HasToken(string serial)
    {
        lock (_lock) return Entries().ContainsKey(Key(serial));
    }

    /// <summary>Store or replace the token for <paramref name="serial"/>. False
    /// when it is not 8 bytes or the file could not be written.</summary>
    public bool Store(string serial, byte[] token)
    {
        if (token.Length != TokenLength || string.IsNullOrWhiteSpace(serial)) return false;
        lock (_lock)
        {
            // A file that could not be read just now is never written over: that
            // would drop every other device's token.
            if (Entries() is not { } current || _cache == null) return false;
            var all = new Dictionary<string, byte[]>(current) { [Key(serial)] = (byte[])token.Clone() };
            if (!Save(all)) return false;
        }
        Changed?.Invoke(this, serial);
        return true;
    }

    public void Remove(string serial)
    {
        lock (_lock)
        {
            var current = Entries();
            if (_cache == null) return;
            var all = new Dictionary<string, byte[]>(current);
            if (!all.Remove(Key(serial)) || !Save(all)) return;
        }
        Changed?.Invoke(this, serial);
    }

    /// <summary>What the store holds for <paramref name="serial"/> now, opaque,
    /// so adoption can put it back after a failed device write.</summary>
    public SavedState SaveState(string serial) => new(serial, TokenFor(serial));

    public void Restore(SavedState saved)
    {
        if (saved.Token is { } t) Store(saved.Serial, t);
        else Remove(saved.Serial);
    }

    /// <summary>A token held for <see cref="Restore"/>. Prints as redacted.</summary>
    public sealed class SavedState
    {
        internal SavedState(string serial, byte[]? token) { Serial = serial; Token = token; }
        internal string Serial { get; }
        internal byte[]? Token { get; }
        public override string ToString() => "WifiTokenStore.SavedState(redacted)";
    }

    private static string Key(string serial) => serial.Trim().ToUpperInvariant();

    /// <summary>The stored tokens. A file that is briefly locked (a virus or
    /// backup scan) is retried; if it still can't be read the result is empty
    /// and not cached (<see cref="_cache"/> stays null), so a later call reads
    /// it again and nothing is saved over it meanwhile.</summary>
    private Dictionary<string, byte[]> Entries()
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

    /// <summary>The stored tokens; empty when there are none or the file is
    /// damaged or another user's: adopting again over USB is the remedy. Throws
    /// on a read that may succeed later (IO, access).</summary>
    private Dictionary<string, byte[]> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new();
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                var map = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
                var result = new Dictionary<string, byte[]>();
                foreach (var (serial, b64) in map)
                {
                    var t = Convert.FromBase64String(b64);
                    if (t.Length == TokenLength) result[Key(serial)] = t;
                }
                return result;
            }
            finally { Array.Clear(plain); }
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return new();
        }
    }

    private bool Save(Dictionary<string, byte[]> all)
    {
        byte[]? plain = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            plain = JsonSerializer.SerializeToUtf8Bytes(all.ToDictionary(e => e.Key, e => Convert.ToBase64String(e.Value)));
            var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            // Written aside and moved over, so a crash mid-write can't lose every token.
            var temp = _path + ".tmp";
            File.WriteAllBytes(temp, cipher);
            File.Move(temp, _path, overwrite: true);
            _cache = all;
            return true;
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (plain != null) Array.Clear(plain);
        }
    }
}
