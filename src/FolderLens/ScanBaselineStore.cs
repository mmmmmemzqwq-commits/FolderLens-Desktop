using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FolderLens;

internal sealed record BaselineHeader(string Path, DateTimeOffset SavedAt);
internal sealed record BaselineObservation(string Stamp, BaselineHeader? Header);

internal sealed partial class ScanBaselineStore
{
    private const int MaxBytes = 32 * 1024 * 1024;
    private const int MaxPathLength = 32767;
    private const int MaxNameLength = 255;
    private const uint Version = 3; // v3 additionally persists honest lower bounds. v2 remains readable.
    private const uint Magic = 0x42534C46; // FLSB
    private static readonly string NoRecord = "未保存对比记录。先记住本次占用，重新扫描后再比较。";
    private static readonly string InvalidRoot = "无法核验本次目录身份。请重新扫描后再比较。";
    private static readonly string InvalidScan = "本次扫描的条目无法可靠比较。请重新扫描。";
    private readonly string? _filePath;

    internal ScanBaselineStore(string? filePath = null)
    {
        if (filePath is not null)
        {
            _filePath = Path.GetFullPath(filePath);
            return;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length != 0)
            _filePath = Path.Join(local, PreviewStorage.AppFolder, "space-baseline.bin");
    }

    internal void Save(ScanResult result) => Save(result, CancellationToken.None);

    internal void Save(ScanResult result, CancellationToken token) => _ = SaveCore(result, token, overwrite: true);

    internal bool TrySaveNew(ScanResult result, CancellationToken token) => SaveCore(result, token, overwrite: false);

    private bool SaveCore(ScanResult result, CancellationToken token, bool overwrite) =>
        SaveCore(result, token, overwrite, null, out _);
    internal bool TrySaveNew(ScanResult result, CancellationToken token, out BaselineHeader? saved) =>
        SaveCore(result, token, false, null, out saved);
    internal BaselineHeader ReplaceObserved(ScanResult result, string stamp, CancellationToken token)
    {
        SaveCore(result, token, true, stamp, out var saved);
        return saved!;
    }

    // Serialize cooperating FolderLens instances only for this user's record. A replacement
    // must still match the exact bytes whose path/time (or damaged state) the person saw.
    private sealed class WriteLease : IDisposable
    {
        private readonly Mutex _mutex;
        internal WriteLease(string path, CancellationToken token)
        {
            _mutex = new Mutex(false, "Local\\FolderLens-Baseline-" + Convert.ToHexString(
                SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(path.ToUpperInvariant()))));
            try {
                int wait = WaitHandle.WaitAny([_mutex, token.WaitHandle], 5000);
                if (wait == 1) throw new OperationCanceledException(token);
                if (wait != 0) throw new IOException("其他窗口正在保存记录，请稍后重试。");
            } catch (AbandonedMutexException) { /* This thread owns the abandoned mutex. */ }
            catch { _mutex.Dispose(); throw; }
        }
        public void Dispose() { _mutex.ReleaseMutex(); _mutex.Dispose(); }
    }

    internal BaselineObservation ObserveExisting(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_filePath is null) throw new IOException("找不到占用记录。");
        using var held = new WriteLease(_filePath, token);
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        using var file = directory?.OpenRead(Path.GetFileName(_filePath)) ?? throw new FileNotFoundException("找不到占用记录。");
        var id = LocalDirectory.GetIdentity(file) ?? throw new IOException("无法核验占用记录。");
        using var stream = new FileStream(file, FileAccess.Read);
        if (stream.Length > MaxBytes) throw new IOException("旧记录超出 32 MiB，无法核对；未替换。");
        byte[] encoded = ReadBounded(stream, MaxBytes, token, allowShort: true);
        var stamp = Stamp(id, SHA256.HashData(encoded));
        BaselineHeader? header = null;
        try { _ = DecodeSnapshot(encoded, null, null, token, out header, out _); }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { header = null; }
        return new(stamp, header);
    }

    private bool SaveCore(ScanResult result, CancellationToken token, bool overwrite, string? confirmedStamp, out BaselineHeader? saved)
    {
        saved = null;
        token.ThrowIfCancellationRequested();
        if (_filePath is null)
            throw new IOException("无法找到当前用户的本地配置目录。");
        using var writerLease = new WriteLease(_filePath, token);
        string name = Path.GetFileName(_filePath);
        var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        try
        {
            if (!overwrite)
            {
                using var existing = directory?.OpenRead(name);
                if (existing is not null) return false;
            }
            FileWitness? observed = directory is null ? null : ReadWitness(directory, name, token);
            if (confirmedStamp is not null && observed?.Stamp != confirmedStamp)
                throw new InvalidOperationException("旧记录已被更改。未覆盖，请重新核对记录的位置和时间。");
            if (!HasVerifiedRoot(result))
                throw new IOException("无法核验本次目录身份，不能记住本次占用。请重新扫描。");
            if (!TryCapture(result, token, out var snapshot))
                throw new IOException("本次扫描的条目无法可靠保存。请重新扫描。");

            var savedAt = DateTimeOffset.UtcNow;
            byte[] encoded = EncodeSnapshot(snapshot, savedAt, token);
            directory ??= HistoryDirectory.Open(HistoryDirectoryPath, create: true, token) ??
                throw new IOException("无法打开当前用户的占用记录目录。");
            using var temporary = directory.CreateTemp(".space-baseline-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool published = false;
            try
            {
                const int chunk = 64 * 1024;
                for (int i = 0; i < encoded.Length; i += chunk)
                {
                    token.ThrowIfCancellationRequested();
                    RandomAccess.Write(temporary, encoded.AsSpan(i, Math.Min(chunk, encoded.Length - i)), i);
                }
                RandomAccess.FlushToDisk(temporary);
                if (overwrite || observed is not null) VerifyTarget(directory, name, observed, token);
                token.ThrowIfCancellationRequested();
                try { directory.Publish(temporary, name, replace: overwrite && observed is not null); }
                catch (IOException error) when (!overwrite && IsNameCollision(error))
                {
                    using var concurrent = directory.OpenRead(name);
                    if (concurrent is null) throw;
                    return false;
                }
                published = true;
                saved = new(snapshot.RootPath, savedAt);
                return true;
            }
            finally
            {
                if (!published) HistoryDirectory.DeleteTemp(temporary);
            }
        }
        finally { directory?.Dispose(); }
    }

    private static byte[] EncodeSnapshot(Snapshot snapshot, DateTimeOffset savedAt, CancellationToken token)
    {
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            WriteText(writer, snapshot.RootPath);
            WriteIdentity(writer, snapshot.RootIdentity);
            writer.Write(savedAt.UtcTicks);
            writer.Write(snapshot.CompleteList);
            writer.Write(snapshot.Items.Count);
            foreach (var entry in snapshot.Items.Values)
            {
                token.ThrowIfCancellationRequested();
                WriteText(writer, entry.Name);
                writer.Write(entry.IsDirectory);
                writer.Write(entry.Bytes.HasValue);
                if (entry.Bytes is { } size) writer.Write(size);
                writer.Write(entry.Identity.HasValue);
                if (entry.Identity is { } identity) WriteIdentity(writer, identity);
                writer.Write(entry.Lower.HasValue);
                if (entry.Lower is { } lower) writer.Write(lower);
                if (payload.Length > MaxBytes - SHA256.HashSizeInBytes)
                    throw new IOException("本次扫描的记录超出 32 MiB 保存上限。请选择较小的目录。");
            }
        }

        byte[] checksum = SHA256.HashData(payload.GetBuffer().AsSpan(0, checked((int)payload.Length)));
        token.ThrowIfCancellationRequested();
        payload.Write(checksum);
        return payload.ToArray();
    }

    private static bool IsNameCollision(IOException error) =>
        error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7); // FILE_EXISTS / ALREADY_EXISTS

    internal ScanComparisonResult Compare(ScanResult result) => Compare(result, CancellationToken.None);

    internal ScanComparisonResult Compare(ScanResult result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasVerifiedRoot(result))
            return new(InvalidRoot, []);
        if (_filePath is null)
            return new("无法找到当前用户的本地配置目录。", []);

        SavedBaseline? stored; BaselineHeader? header;
        try
        {
            using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
            using var file = directory?.OpenRead(Path.GetFileName(_filePath)) ?? throw new FileNotFoundException();
            using var stream = new FileStream(file, FileAccess.Read);
            stored = DecodeSnapshot(ReadBounded(stream, MaxBytes, token), result.RootPath, result.RootIdentity, token, out header, out _);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return new(NoRecord, []) { State = "missing" };
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            token.ThrowIfCancellationRequested();
            return new("对比记录已损坏或版本不兼容。请重新记住本次占用。", []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return new("无法读取对比记录。请检查本地配置目录是否可访问。", []);
        }

        token.ThrowIfCancellationRequested();
        if (stored is null)
            return new("目录或磁盘身份不匹配。请扫描上次的位置，或记住本次占用以替换旧记录。", []) { State = "mismatch", Baseline = header };
        if (!TryCapture(result, token, out var current))
            return new(InvalidScan, []);
        return CompareSnapshots(stored.Data, current, stored.SavedAtUtc, token) with { State = "ready", Baseline = header };
    }

    private static byte[] ReadBounded(Stream stream, int max, CancellationToken token, bool allowShort = false)
    {
        long length = stream.Length;
        if ((!allowShort && length <= SHA256.HashSizeInBytes) || length > max)
            throw new InvalidDataException();
        byte[] bytes = new byte[checked((int)length)];
        for (int i = 0; i < bytes.Length; i += 64 * 1024)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(i, Math.Min(64 * 1024, bytes.Length - i)));
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    private static ReadOnlyMemory<byte> VerifiedPayload(ReadOnlyMemory<byte> encoded, CancellationToken token)
    {
        if (encoded.Length <= SHA256.HashSizeInBytes || encoded.Length > MaxBytes)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        var payload = encoded[..^SHA256.HashSizeInBytes];
        if (!encoded.Span[^SHA256.HashSizeInBytes..].SequenceEqual(SHA256.HashData(payload.Span)))
            throw new InvalidDataException();
        return payload;
    }

    private static BinaryReader Reader(ReadOnlyMemory<byte> payload)
    {
        if (!MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> buffer))
            throw new InvalidDataException();
        return new(new MemoryStream(buffer.Array!, buffer.Offset, buffer.Count, writable: false));
    }

    private static SavedBaseline? DecodeSnapshot(ReadOnlyMemory<byte> encoded, string? expectedRoot, DirectoryIdentity? expectedIdentity,
        CancellationToken token, out BaselineHeader? header, out DirectoryIdentity storedRootId)
    {
        header = null;
        storedRootId = default;
        var payload = VerifiedPayload(encoded, token);
        int payloadLength = payload.Length;
        using var reader = Reader(payload);
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException();
        uint version=reader.ReadUInt32();
        if (version is not (2 or Version))
            throw new InvalidDataException();
        string root = ReadText(reader, MaxPathLength);
        var rootIdentity = ReadIdentity(reader);
        storedRootId = rootIdentity;
        if (!IsLocalRoot(root) || rootIdentity.File == default)
            throw new InvalidDataException();

        long savedAtTicks = reader.ReadInt64();
        if (savedAtTicks <= 0 || savedAtTicks > DateTimeOffset.MaxValue.UtcTicks)
            throw new InvalidDataException();
        var savedAtUtc = new DateTimeOffset(savedAtTicks, TimeSpan.Zero);
        header=new(root,savedAtUtc);
        // A different directory may only see the previous root and save time, never its children.
        if (!string.Equals(root, expectedRoot, StringComparison.OrdinalIgnoreCase) || rootIdentity != expectedIdentity)
            return null;
        bool complete = reader.ReadBoolean();
        int count = reader.ReadInt32();
        if (count < 0 || count > FolderScanner.RootEntryLimit || count > (payloadLength - reader.BaseStream.Position) / 7)
            throw new InvalidDataException();

        var items = new Dictionary<string, Item>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            string name = ReadText(reader, MaxNameLength);
            bool isDirectory = reader.ReadBoolean();
            decimal? size = reader.ReadBoolean() ? ReadSize(reader) : null;
            DirectoryIdentity? identity = reader.ReadBoolean() ? ReadIdentity(reader) : null;
            decimal? lower=version >= 3 && reader.ReadBoolean() ? ReadSize(reader) : null;
            if (!IsEntryName(name) || (lower is { } floor && (size.HasValue || !IsExactSize(floor))) ||
                (identity is { } id && (id.File == default || id.VolumeSerial != rootIdentity.VolumeSerial)) ||
                (size is { } value && (identity is null || !IsExactSize(value))) ||
                !items.TryAdd(name, new(name, isDirectory, size, identity, lower)))
                throw new InvalidDataException();
        }
        if (reader.BaseStream.Position != payloadLength)
            throw new InvalidDataException();
        return new(new(root, rootIdentity, complete, items), savedAtUtc);
    }

    private static bool HasVerifiedRoot(ScanResult result) =>
        result.RootPath is { } root && IsLocalRoot(root) &&
        result.RootIdentity is { } identity && identity.File != default;

    private static bool TryCapture(ScanResult scan, CancellationToken token, out Snapshot snapshot)
    {
        snapshot = null!;
        if (scan.Rows.Count > FolderScanner.RootEntryLimit)
            return false;
        string root = scan.RootPath!;
        DirectoryIdentity rootIdentity = scan.RootIdentity!.Value;
        var items = new Dictionary<string, Item>(scan.Rows.Count, StringComparer.Ordinal);
        foreach (var row in scan.Rows)
        {
            token.ThrowIfCancellationRequested();
            DirectoryIdentity? identity = row.Identity is { } read && read.File != default &&
                read.VolumeSerial == rootIdentity.VolumeSerial ? read : null;
            decimal? size = identity.HasValue && row.Issues == ScanIssue.None &&
                row.Bytes is { } value && IsExactSize(value) ? value : null;
            decimal? lower=row.Issues!=ScanIssue.None && row.Bytes is { } known && IsExactSize(known) ? known : null;
            if (!IsEntryName(row.Name) || !items.TryAdd(row.Name, new(row.Name, row.IsDirectory, size, identity, lower)))
                return false;
        }

        snapshot = new(root, rootIdentity, scan.Failure is null, items);
        return true;
    }

    private static bool IsExactSize(decimal bytes) => bytes >= 0 && decimal.Truncate(bytes) == bytes;

    private static decimal ReadSize(BinaryReader reader)
    {
        int[] bits = [reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()];
        try { return new decimal(bits); }
        catch (ArgumentException e) { throw new InvalidDataException("记录中的字节数无效。", e); }
    }

    private static bool IsLocalRoot(string path)
    {
        if (path.Length is < 3 or > MaxPathLength) return false;
        // Only offer a previous path as an actionable destination if it is exactly the canonical
        // local path a successful scanner could have written, never a relative/device path.
        try { return string.Equals(path, LocalDirectory.NormalizePath(path), StringComparison.Ordinal); }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    private static bool IsEntryName(string name) => name.Length is >= 1 and <= MaxNameLength &&
        name is not ("." or "..") && !name.AsSpan().ContainsAny("\\/:\0");

    // Preserve Windows' UTF-16 code units exactly (even an unpaired surrogate).
    private static void WriteText(BinaryWriter writer, string text)
    {
        writer.Write(text.Length);
        writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
    }

    private static string ReadText(BinaryReader reader, int bound)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > bound)
            throw new InvalidDataException();
        return string.Create(length, reader, static (destination, input) =>
            input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(destination)));
    }

    private static void WriteIdentity(BinaryWriter writer, DirectoryIdentity identity)
    {
        writer.Write(identity.VolumeSerial);
        writer.Write(identity.File.Low);
        writer.Write(identity.File.High);
    }

    private static DirectoryIdentity ReadIdentity(BinaryReader reader) =>
        new(reader.ReadUInt64(), new(reader.ReadUInt64(), reader.ReadUInt64()));

    private sealed record SavedBaseline(Snapshot Data, DateTimeOffset SavedAtUtc);

    private sealed record Snapshot(string RootPath, DirectoryIdentity RootIdentity, bool CompleteList,
        Dictionary<string, Item> Items);

    private sealed record Item(string Name, bool IsDirectory, decimal? Bytes, DirectoryIdentity? Identity, decimal? Lower);
}
