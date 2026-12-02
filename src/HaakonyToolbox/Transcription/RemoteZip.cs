using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;

namespace HaakonyToolbox.Transcription;

/// <summary>
/// Reads single files out of a zip on a web server using HTTP range requests, so adding one file
/// from the 254 MB runtime archive costs a few megabytes instead of the whole download.
/// </summary>
internal static class RemoteZip
{
    internal sealed record Entry(string Name, ushort Method, uint Crc32, long CompressedSize, long Size, long LocalHeaderOffset);

    public static async Task<Dictionary<string, Entry>> ReadDirectoryAsync(HttpClient http, Uri url, long zipSize, CancellationToken ct)
    {
        // End of central directory: in the last 22 bytes + up to 64 KB of comment.
        int tailLength = (int)Math.Min(zipSize, 66_000);
        byte[] tail = await GetRangeAsync(http, url, zipSize - tailLength, tailLength, ct);
        int eocd = LastIndexOf(tail, 0x06054b50);
        if (eocd < 0) throw new InvalidDataException("The runtime archive's directory wasn't found.");
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        if (cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF)
        {
            // Zip64: the locator just before the EOCD points at the zip64 EOCD record.
            int locator = eocd - 20;
            if (locator < 0 || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(locator)) != 0x07064b50)
                throw new InvalidDataException("The runtime archive's zip64 directory wasn't found.");
            long z64Offset = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(locator + 8));
            byte[] z64 = await GetRangeAsync(http, url, z64Offset, 56, ct);
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(z64.AsSpan(40));
            cdOffset = BinaryPrimitives.ReadInt64LittleEndian(z64.AsSpan(48));
        }
        byte[] cd = await GetRangeAsync(http, url, cdOffset, (int)cdSize, ct);
        return ParseCentralDirectory(cd);
    }

    internal static Dictionary<string, Entry> ParseCentralDirectory(ReadOnlySpan<byte> cd)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int p = 0;
        while (p + 46 <= cd.Length && BinaryPrimitives.ReadUInt32LittleEndian(cd[p..]) == 0x02014b50)
        {
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 10)..]);
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd[(p + 16)..]);
            long compressed = BinaryPrimitives.ReadUInt32LittleEndian(cd[(p + 20)..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(cd[(p + 24)..]);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 28)..]);
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 30)..]);
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 32)..]);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(cd[(p + 42)..]);
            string name = System.Text.Encoding.UTF8.GetString(cd.Slice(p + 46, nameLength));

            // Zip64 extra field (id 1) carries the real values for fields set to 0xFFFFFFFF, in this order.
            var extra = cd.Slice(p + 46 + nameLength, extraLength);
            for (int e = 0; e + 4 <= extra.Length;)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra[e..]);
                ushort len = BinaryPrimitives.ReadUInt16LittleEndian(extra[(e + 2)..]);
                if (id == 1)
                {
                    int q = e + 4;
                    if (size == 0xFFFFFFFF) { size = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]); q += 8; }
                    if (compressed == 0xFFFFFFFF) { compressed = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]); q += 8; }
                    if (offset == 0xFFFFFFFF) offset = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]);
                }
                e += 4 + len;
            }
            entries[name] = new Entry(name, method, crc, compressed, size, offset);
            p += 46 + nameLength + extraLength + commentLength;
        }
        return entries;
    }

    public static async Task<byte[]> ReadEntryAsync(HttpClient http, Uri url, Entry entry, CancellationToken ct)
    {
        // The local header repeats the name and may have a different extra field: read it first.
        byte[] header = await GetRangeAsync(http, url, entry.LocalHeaderOffset, 30, ct);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50) throw new InvalidDataException($"Bad zip entry for {entry.Name}.");
        int skip = 30 + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
        byte[] data = await GetRangeAsync(http, url, entry.LocalHeaderOffset + skip, (int)entry.CompressedSize, ct);

        byte[] content = entry.Method switch
        {
            0 => data,
            8 => Inflate(data, entry.Size),
            _ => throw new InvalidDataException($"{entry.Name} uses an unsupported zip compression ({entry.Method})."),
        };
        if (content.Length != entry.Size || Crc32(content) != entry.Crc32)
            throw new InvalidDataException($"{entry.Name} was damaged in transfer. Try again.");
        return content;
    }

    private static byte[] Inflate(byte[] data, long size)
    {
        using var input = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        var output = new MemoryStream((int)size);
        input.CopyTo(output);
        return output.ToArray();
    }

    private static async Task<byte[]> GetRangeAsync(HttpClient http, Uri url, long offset, int length, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new NotSupportedException("The download server doesn't support partial downloads.");
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length != length) throw new InvalidDataException("The download server sent an incomplete part.");
        return bytes;
    }

    private static int LastIndexOf(byte[] data, uint signature)
    {
        for (int i = data.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i)) == signature) return i;
        return -1;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
