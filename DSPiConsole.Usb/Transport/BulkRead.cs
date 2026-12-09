using DSPiConsole.Core.Link;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.Usb.Transport;

/// <summary>How the WireBulkParams blob (STORE.ALL_PARAMS) moves on each kind of link.</summary>
public static class BulkRead
{
    /// <summary>Under WinUSB's 4096-byte control-transfer cap; three transfers at V38.</summary>
    public const int ChunkSize = 2048;

    /// <summary>The whole structure at wire format version 38, on both platforms.</summary>
    public const int BlobLength = 5920;

    /// <summary>
    /// The chunked read over USB: STORE.ALL_PARAMS_CHUNK at offset 0 makes the
    /// device snapshot the whole structure and returns its start, whose header
    /// gives the length; the rest follows in order. The firmware ends the
    /// session if any other vendor request interleaves, so the caller runs
    /// this as one exclusive section of the link. A STALL or empty read
    /// aborts with null; the caller retries the whole fetch.
    /// <paramref name="read"/> is a chunk GET (offset, length) returning null
    /// on failure.
    /// </summary>
    public static byte[]? Chunked(Func<ushort, int, byte[]?> read)
    {
        // First chunk (offset 0) opens the session and carries the header,
        // from which we read the authoritative payload length.
        var first = read(0, ChunkSize);
        if (first == null || first.Length < 16)
            return null;

        int total = BitConverter.ToUInt16(first, 6); // WireHeader.payload_length
        if (total < 16)
            return null;

        var buffer = new byte[total];
        int offset = Math.Min(first.Length, total);
        Buffer.BlockCopy(first, 0, buffer, 0, offset);

        while (offset < total)
        {
            int want = Math.Min(ChunkSize, total - offset);
            var chunk = read((ushort)offset, want);
            if (chunk == null || chunk.Length == 0)
                return null; // STALL/short → session lost; caller re-fetches
            int n = Math.Min(chunk.Length, total - offset);
            Buffer.BlockCopy(chunk, 0, buffer, offset, n);
            offset += n;
        }

        return buffer;
    }

    /// <summary>The chunked write over USB: sequential, non-overlapping
    /// STORE.ALL_PARAMS_CHUNK SETs from offset 0; the device checks the header
    /// and queues the apply when the last byte lands. A refusal anywhere ends
    /// the session, so the whole write fails and the caller sends it again.
    /// Run as one exclusive section, as the read.</summary>
    public static LinkStatus WriteChunked(byte[] blob, Func<ushort, ReadOnlyMemory<byte>, LinkStatus> write)
    {
        if (blob.Length == 0) return LinkStatus.Error;
        for (int offset = 0; offset < blob.Length; offset += ChunkSize)
        {
            int n = Math.Min(ChunkSize, blob.Length - offset);
            var status = write((ushort)offset, blob.AsMemory(offset, n));
            if (status != LinkStatus.Ok) return status;
        }
        return LinkStatus.Ok;
    }

    /// <summary>The chunk GET on the vendor interface <paramref name="iface"/>.</summary>
    public static byte[]? ReadChunk(IDspTransport usb, ushort iface, ushort offset, int length) =>
        usb.ControlIn(VC.STORE.ALL_PARAMS_CHUNK.Number, offset, VC.STORE.ALL_PARAMS_CHUNK.WIndex(iface), length, out var data) == LinkStatus.Ok
        && data.Length > 0 ? data : null;

    /// <summary>The largest blob a single STORE.ALL_PARAMS GET asks for over
    /// DSPi Link: a hub accepts at least 8192 (spec 7.2, limits.max_payload),
    /// and the device returns the actual length.</summary>
    public const int SingleShotLength = 8192;

    /// <summary>Whether <paramref name="blob"/> is a whole WireBulkParams: at
    /// least the header, and as long as the header says.</summary>
    public static bool IsComplete(byte[]? blob) =>
        blob is { Length: >= 16 } && blob.Length >= Math.Min(BitConverter.ToUInt16(blob, 6), (ushort)SingleShotLength);

    /// <summary>Whether a tunnelled request is the whole-blob STORE.ALL_PARAMS
    /// (command number and page; the interface byte is the client's).</summary>
    public static bool IsWholeBlob(byte bRequest, ushort wIndex) =>
        bRequest == VC.STORE.ALL_PARAMS.Number && (wIndex >> 8) == (VC.STORE.ALL_PARAMS.Page);
}
