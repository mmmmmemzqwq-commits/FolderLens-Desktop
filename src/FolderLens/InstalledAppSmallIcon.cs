using System.Buffers.Binary;
using System.IO.Compression;

namespace FolderLens;

internal static class InstalledAppSmallIcon
{
    private const int MaxFile = 64 * 1024, MaxPng = 4096, MaxCache = 128;
    private static readonly object Gate = new();
    private static readonly Dictionary<(DirectoryIdentity Id, long Length, DateTime Written), string?> Cache = [];

    internal static string? Read(string? displayIcon, CancellationToken token) =>
        PathFromRegistration(displayIcon) is { } path ? ReadCandidate(path, token) : null;

    internal static string? ReadCandidate(string path, CancellationToken token)
    {
        using var file = InstalledAppPinnedFile.Open(path, token);
        if (file is null || LocalDirectory.GetIdentity(file) is not { } id) return null;
        try
        {
            long size = RandomAccess.GetLength(file);
            if (size is < 24 or > MaxFile) return null;
            var key = (id, size, File.GetLastWriteTimeUtc(file));
            lock (Gate) if (Cache.TryGetValue(key, out var existing)) return existing;
            byte[]? image = InstalledAppPinnedFile.Read(file, MaxFile, token);
            string? url = image is null ? null : DataUrl(image, path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));
            lock (Gate)
            {
                if (Cache.Count >= MaxCache) Cache.Clear();
                Cache[key] = url;
            }
            return url;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? PathFromRegistration(string? value)
    {
        if (value is null) return null;
        string path = value.Trim();
        if (path.EndsWith(",0", StringComparison.Ordinal)) path = path[..^2].TrimEnd();
        if (path is { Length: > 2 } && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        // Never pass vendor EXEs, DLLs, remote resources, Environment-expanded strings, or
        // shell association paths to icon extractors. Unsupported registrations use the UI glyph.
        if (path.Contains('%') || (!path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))) return null;
        return InstalledAppPinnedFile.LocalPath(path);
    }

    internal static string? DataUrl(ReadOnlySpan<byte> source, bool ico)
    {
        if (!ico) return ValidPng(source) ? "data:image/png;base64," + Convert.ToBase64String(source) : null;
        if (source.Length < 22 || BinaryPrimitives.ReadUInt16LittleEndian(source) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(source[2..]) != 1) return null;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(source[4..]);
        int tableEnd = 6 + count * 16;
        if (count is < 1 or > 16 || tableEnd > source.Length) return null;
        for (int index = 0; index < count; index++)
        {
            var item = source.Slice(6 + index * 16, 16);
            if (item[0] is < 16 or > 64 || item[1] != item[0]) continue;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(item[8..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(item[12..]);
            if (length > MaxPng || offset < tableEnd || (ulong)offset + length > (ulong)source.Length) continue;
            var png = source.Slice((int)offset, (int)length);
            if (ValidPng(png, item[0])) return "data:image/png;base64," + Convert.ToBase64String(png);
        }
        return null;
    }

    // Deliberately small static RGB/RGBA subset. No SVG, animated payloads, palette/profile
    // parsers, shell image providers, or unbounded decoder allocations are needed.
    private static bool ValidPng(ReadOnlySpan<byte> data, int expectedWidth = 0)
    {
        if (data.Length is < 45 or > MaxPng || !data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        int position = 8, width = 0, channels = 0;
        using var compressed = new MemoryStream();
        while (data.Length - position >= 12)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            if (size > (uint)(data.Length - position - 12)) return false;
            int length = (int)size;
            var type = data.Slice(position + 4, 4);
            var block = data.Slice(position + 8, length);
            if (CRC(data.Slice(position + 4, length + 4)) != BinaryPrimitives.ReadUInt32BigEndian(data[(position + 8 + length)..]))
                return false;
            position += length + 12;
            if (type.SequenceEqual("IHDR"u8))
            {
                if (width != 0 || position != 33 || length != 13) return false;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(block);
                if (width is < 16 or > 64 || (expectedWidth != 0 && width != expectedWidth) ||
                    BinaryPrimitives.ReadUInt32BigEndian(block[4..]) != width || block[8] != 8 ||
                    block[9] is not (2 or 6) || block[10] != 0 || block[11] != 0 || block[12] != 0) return false;
                channels = block[9] == 2 ? 3 : 4;
            }
            else if (type.SequenceEqual("IDAT"u8) && width > 0) compressed.Write(block);
            else if (type.SequenceEqual("IEND"u8) && length == 0 && position == data.Length && compressed.Length > 0)
            {
                compressed.Position = 0;
                int stride = width * channels + 1;
                byte[] decoded = new byte[stride * width];
                try
                {
                    using var inflate = new ZLibStream(compressed, CompressionMode.Decompress);
                    inflate.ReadExactly(decoded);
                    if (inflate.ReadByte() != -1) return false;
                    for (int y = 0; y < width; y++) if (decoded[y * stride] > 4) return false;
                    return true;
                }
                catch (IOException) { return false; }
            }
            else return false;
        }
        return false;
    }

    private static uint CRC(ReadOnlySpan<byte> data)
    {
        uint result = uint.MaxValue;
        foreach (byte item in data)
        {
            result ^= item;
            for (int bit = 0; bit < 8; ++bit) result = (result >> 1) ^ ((result & 1) != 0 ? 0xedb88320u : 0);
        }
        return ~result;
    }
}
