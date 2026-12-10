using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DSPiConsole.Usb.Transport.Wifi;
using Xunit;

namespace DSPiConsole.Core.Tests;

/// <summary>The Wi-Fi token store (DPAPI file) and the device records, each in
/// a test-only file deleted afterwards. Port of the Mac's WiFiTokenStoreTests.</summary>
public sealed class WifiTokenStoreTests : IDisposable
{
    private const string SerialA = "0123456789ABCDEF", SerialB = "FEDCBA9876543210";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dspi-wifi-tests-" + Guid.NewGuid().ToString("N"));
    private readonly WifiTokenStore _store;

    public WifiTokenStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new WifiTokenStore(Path.Combine(_dir, "tokens.dat"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void RoundTrip()
    {
        var token = WifiTokenStore.MakeToken();
        Assert.True(_store.Store(SerialA, token));
        Assert.True(_store.HasToken(SerialA));
        Assert.Equal(token, _store.TokenFor(SerialA));
        // A fresh instance reads the file.
        Assert.Equal(token, new WifiTokenStore(Path.Combine(_dir, "tokens.dat")).TokenFor(SerialA));
    }

    [Fact]
    public void ReplaceKeepsOne()
    {
        var first = WifiTokenStore.MakeToken();
        var second = WifiTokenStore.MakeToken();
        _store.Store(SerialA, first);
        _store.Store(SerialA, second);
        Assert.Equal(second, _store.TokenFor(SerialA));
    }

    [Fact]
    public void TokensAreEightBytesDistinctAndNeverAllZero()
    {
        var seen = new HashSet<string>();
        for (int i = 0; i < 200; i++)
        {
            var t = WifiTokenStore.MakeToken();
            Assert.Equal(8, t.Length);
            Assert.False(t.All(b => b == 0));
            seen.Add(Convert.ToHexString(t));
        }
        Assert.Equal(200, seen.Count);
    }

    [Fact]
    public void Remove()
    {
        _store.Store(SerialA, WifiTokenStore.MakeToken());
        _store.Remove(SerialA);
        Assert.False(_store.HasToken(SerialA));
        Assert.Null(_store.TokenFor(SerialA));
    }

    [Fact]
    public void KeyedBySerial()
    {
        var a = WifiTokenStore.MakeToken();
        var b = WifiTokenStore.MakeToken();
        _store.Store(SerialA, a);
        _store.Store(SerialB, b);
        Assert.Equal(a, _store.TokenFor(SerialA));
        Assert.Equal(b, _store.TokenFor(SerialB));
        Assert.Equal(a, _store.TokenFor(SerialA.ToLowerInvariant()));
        _store.Remove(SerialA);
        Assert.Equal(b, _store.TokenFor(SerialB));
    }

    [Fact]
    public void RejectsWrongLength()
    {
        Assert.False(_store.Store(SerialA, new byte[] { 1, 2, 3 }));
        Assert.False(_store.HasToken(SerialA));
    }

    [Fact]
    public void ReturnedTokenIsACopy()
    {
        var a = WifiTokenStore.MakeToken();
        _store.Store(SerialA, a);
        var got = _store.TokenFor(SerialA)!;
        Array.Clear(got);
        Assert.Equal(a, _store.TokenFor(SerialA));
    }

    [Fact]
    public void SavedStateRestoresAndHidesTheToken()
    {
        var a = WifiTokenStore.MakeToken();
        _store.Store(SerialA, a);
        var saved = _store.SaveState(SerialA);
        _store.Store(SerialA, WifiTokenStore.MakeToken());
        _store.Restore(saved);
        Assert.Equal(a, _store.TokenFor(SerialA));
        Assert.DoesNotContain(Convert.ToHexString(a), saved.ToString(), StringComparison.OrdinalIgnoreCase);

        var empty = _store.SaveState(SerialB);
        _store.Store(SerialB, WifiTokenStore.MakeToken());
        _store.Restore(empty);
        Assert.False(_store.HasToken(SerialB));
    }

    [Fact]
    public void FileHoldsNoPlainToken()
    {
        var a = WifiTokenStore.MakeToken();
        _store.Store(SerialA, a);
        var bytes = File.ReadAllBytes(Path.Combine(_dir, "tokens.dat"));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain(Convert.ToBase64String(a), text);
        Assert.DoesNotContain(SerialA, text);
        Assert.False(bytes.AsSpan().IndexOf(a) >= 0);
    }

    [Fact]
    public void OtherFileDoesNotSeeTheToken()
    {
        _store.Store(SerialA, WifiTokenStore.MakeToken());
        Assert.False(new WifiTokenStore(Path.Combine(_dir, "other.dat")).HasToken(SerialA));
    }

    [Fact]
    public void LockedFileIsNeitherCachedNorWrittenOver()
    {
        var path = Path.Combine(_dir, "tokens.dat");
        _store.Store(SerialA, WifiTokenStore.MakeToken());
        var fresh = new WifiTokenStore(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(fresh.HasToken(SerialA));
            Assert.False(fresh.Store("FEDCBA9876543210", WifiTokenStore.MakeToken()));
            fresh.Remove(SerialA);
        }
        Assert.True(fresh.HasToken(SerialA));
        Assert.True(new WifiTokenStore(path).HasToken(SerialA));
    }

    [Fact]
    public void LockedRecordsFileIsNotWrittenOver()
    {
        var path = Path.Combine(_dir, "devices-locked.json");
        new WifiDeviceRecords(path).Save(new WifiDeviceRecord { Serial = SerialA, Mac = "02:00:00:00:00:01" });
        var fresh = new WifiDeviceRecords(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(fresh.RecordFor(SerialA));
            fresh.Save(new WifiDeviceRecord { Serial = "FEDCBA9876543210", Mac = "02:00:00:00:00:02" });
        }
        Assert.NotNull(new WifiDeviceRecords(path).RecordFor(SerialA));
    }

    [Fact]
    public void DamagedFileReadsAsEmpty()
    {
        File.WriteAllBytes(Path.Combine(_dir, "bad.dat"), new byte[] { 1, 2, 3, 4 });
        var bad = new WifiTokenStore(Path.Combine(_dir, "bad.dat"));
        Assert.False(bad.HasToken(SerialA));
        Assert.True(bad.Store(SerialA, WifiTokenStore.MakeToken()));
        Assert.True(new WifiTokenStore(Path.Combine(_dir, "bad.dat")).HasToken(SerialA));
    }

    // ── Device records ──

    [Fact]
    public void RecordsLookupUpdateAndRemove()
    {
        var path = Path.Combine(_dir, "devices.json");
        var records = new WifiDeviceRecords(path);
        int changes = 0;
        records.Changed += (_, _) => changes++;
        records.Save(new WifiDeviceRecord
        {
            Serial = SerialA, Mac = "02-00-00-00-00-0A", Name = "Living Room", Port = 50000,
            LastHost = "192.0.2.20", TokenSetHere = true, AdoptedAt = DateTimeOffset.Now,
        });
        Assert.Equal(SerialA, records.RecordForMac("02:00:00:00:00:0a")?.Serial);
        Assert.Equal("02:00:00:00:00:0a", records.RecordFor(SerialA)?.Mac);

        var reloaded = new WifiDeviceRecords(path).RecordFor(SerialA)!;
        Assert.Equal(50000, reloaded.Port);
        Assert.Equal("Living Room", reloaded.Name);
        Assert.Equal("192.0.2.20", reloaded.LastHost);
        Assert.True(reloaded.TokenSetHere);

        records.Update(SerialA, r => r with { Mac = "02:00:00:00:00:01", Serial = "IGNORED" });
        Assert.Equal("02:00:00:00:00:01", records.RecordFor(SerialA)?.Mac);
        Assert.Null(records.RecordForMac("02:00:00:00:00:0a"));
        records.Update(SerialB, r => r with { Port = 1 });   // none: nothing
        Assert.Null(records.RecordFor(SerialB));

        records.Remove(SerialA);
        Assert.Null(records.RecordFor(SerialA));
        Assert.Empty(records.All);
        Assert.Equal(3, changes);
    }
}
