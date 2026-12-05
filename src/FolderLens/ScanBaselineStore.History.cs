using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record BaselineVersion(string Id, string Path, DateTimeOffset SavedAt, bool ReadOnly);
internal sealed record BaselineDeletion(BaselineVersion Version, string Stamp);

internal sealed partial class ScanBaselineStore
{
    private const string ArchiveName = "space-snapshots-v1.bin";
    private const string LegacyName = "space-baseline.bin";
    private const uint ArchiveMagic = 0x484C5346; // FSLH
    private const uint ArchiveVersion = 1;
    private const int HistoryLimit = 12, PathHistoryLimit = 3;
    private const int ArchiveHeaderBytes = sizeof(uint) * 2 + sizeof(int);
    private const int EntryHeaderBytes = 16 + sizeof(int);

    private sealed record VersionEntry(Guid Id, BaselineHeader Header, DirectoryIdentity Identity, ReadOnlyMemory<byte> Encoded)
    {
        internal BaselineVersion View() => new(Id.ToString("N"), Header.Path, Header.SavedAt, false);
    }

    private sealed record HistoryArchive(VersionEntry[] Entries, DirectoryIdentity? FileId, string? Stamp);
    private readonly record struct FileWitness(DirectoryIdentity Id, string Stamp);
    private static readonly HistoryArchive EmptyHistory = new([], null, null);
    private readonly record struct LegacyVersion(BaselineVersion View, SavedBaseline Baseline);

    private string HistoryDirectoryPath => Path.GetDirectoryName(_filePath) ??
        throw new IOException("无法找到当前用户的快照目录。");

    internal BaselineVersion[] ListHistory(ScanResult scan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        VerifyHistoryScope(scan);
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        if (directory is null) return [];
        var history = ReadHistory(directory, token);
        var versions = history.Entries.Where(x => Matches(scan, x)).Select(x => x.View()).ToList();
        if (versions.Count < PathHistoryLimit && ReadLegacy(directory, scan, token) is { } legacy)
            versions.Add(legacy.View);
        token.ThrowIfCancellationRequested();
        return [.. versions.OrderByDescending(x => x.SavedAt)];
    }

    internal BaselineVersion SaveHistory(ScanResult scan, CancellationToken token, Action? beforePublish = null)
    {
        token.ThrowIfCancellationRequested();
        VerifyHistoryScope(scan);
        if (!TryCapture(scan, token, out var snapshot))
            throw new IOException(InvalidScan);
        var now = DateTimeOffset.UtcNow;
        var created = new VersionEntry(Guid.NewGuid(), new(snapshot.RootPath, now), snapshot.RootIdentity,
            EncodeSnapshot(snapshot, now, token));
        using var lease = new WriteLease(Path.Join(HistoryDirectoryPath, ArchiveName), token);
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: true, token)
            ?? throw new IOException("无法打开当前用户的快照目录。");
        var existing = ReadHistory(directory, token);
        var retained = new List<VersionEntry>(HistoryLimit) { created };
        int samePath = 1;
        foreach (var older in existing.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (retained.Count == HistoryLimit) break;
            if (string.Equals(older.Header.Path, created.Header.Path, StringComparison.OrdinalIgnoreCase) &&
                ++samePath > PathHistoryLimit) continue;
            retained.Add(older);
        }
        PublishHistory(directory, existing, retained, token, beforePublish);
        return created.View();
    }

    internal ScanComparisonResult CompareHistory(ScanResult scan, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasVerifiedRoot(scan)) return new(InvalidRoot, []);
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        if (directory is null) return new(NoRecord, []) { State = "missing" };
        try
        {
            var archive = ReadHistory(directory, token);
            var item = archive.Entries.FirstOrDefault(x => Matches(scan, x) && x.Id.ToString("N") == id);
            SavedBaseline? recorded = item is null ? null : DecodeSnapshot(item.Encoded,
                scan.RootPath, scan.RootIdentity, token, out _, out _);
            BaselineHeader? header = item?.Header;
            if (recorded is null && id.StartsWith("legacy-", StringComparison.Ordinal) &&
                ReadLegacy(directory, scan, token) is { } legacy && legacy.View.Id == id)
            {
                recorded = legacy.Baseline;
                header = new(legacy.View.Path, legacy.View.SavedAt);
            }
            token.ThrowIfCancellationRequested();
            if (recorded is null)
                return new("这个时间点已不可用。请重新选择对比快照。", []) { State = "missing" };
            if (!TryCapture(scan, token, out var current)) return new(InvalidScan, []);
            return CompareSnapshots(recorded.Data, current, recorded.SavedAtUtc, token) with { State = "ready", Baseline = header };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return new("无法读取对比快照。旧记录未被修改。", []);
        }
    }

    internal BaselineDeletion ObserveHistoryDeletion(ScanResult scan, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        VerifyHistoryScope(scan);
        if (id.StartsWith("legacy-", StringComparison.Ordinal))
            throw new InvalidOperationException("旧版占用记录只读，不能在这里删除。");
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        if (directory is null) throw ChangedHistory();
        var archive = ReadHistory(directory, token);
        var entry = archive.Entries.FirstOrDefault(x => Matches(scan, x) && x.Id.ToString("N") == id);
        token.ThrowIfCancellationRequested();
        return entry is not null && archive.Stamp is { } stamp ? new(entry.View(), stamp) : throw ChangedHistory();
    }

    internal void DeleteHistory(ScanResult scan, BaselineDeletion observed, CancellationToken token, Action? beforePublish = null)
    {
        token.ThrowIfCancellationRequested();
        VerifyHistoryScope(scan);
        if (observed.Version.ReadOnly) throw ChangedHistory();
        using var lease = new WriteLease(Path.Join(HistoryDirectoryPath, ArchiveName), token);
        using var directory = HistoryDirectory.Open(HistoryDirectoryPath, create: false, token);
        if (directory is null) throw ChangedHistory();
        var archive = ReadHistory(directory, token);
        var entry = archive.Entries.FirstOrDefault(x => Matches(scan, x) && x.View() == observed.Version);
        if (entry is null || archive.Stamp != observed.Stamp) throw ChangedHistory();
        PublishHistory(directory, archive, archive.Entries.Where(x => x.Id != entry.Id).ToArray(), token, beforePublish);
    }

    private static InvalidOperationException ChangedHistory() => new("快照记录已变化。未删除，请重新选择并确认。");

    private static void VerifyHistoryScope(ScanResult scan)
    {
        if (!HasVerifiedRoot(scan)) throw new IOException(InvalidRoot);
    }

    private static bool Matches(ScanResult scan, VersionEntry entry) =>
        string.Equals(scan.RootPath, entry.Header.Path, StringComparison.OrdinalIgnoreCase) && scan.RootIdentity == entry.Identity;

    private static LegacyVersion? ReadLegacy(HistoryDirectory directory, ScanResult scan, CancellationToken token)
    {
        try
        {
            using var file = directory.OpenRead(LegacyName);
            if (file is null) return null;
            using var stream = new FileStream(file, FileAccess.Read);
            byte[] encoded = ReadBounded(stream, MaxBytes, token);
            var read = DecodeSnapshot(encoded, scan.RootPath, scan.RootIdentity, token, out var header, out _);
            if (read is null || header is null) return null;
            string id = "legacy-" + Convert.ToHexStringLower(SHA256.HashData(encoded));
            return new(new(id, header.Path, header.SavedAt, true), read);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null; // Invalid, linked or inaccessible older files are never published or edited.
        }
    }

    private static HistoryArchive ReadHistory(HistoryDirectory directory, CancellationToken token)
    {
        using var file = directory.OpenRead(ArchiveName);
        if (file is null) return EmptyHistory;
        var id = LocalDirectory.GetIdentity(file) ?? throw new IOException("无法核验快照库身份。");
        using var stream = new FileStream(file, FileAccess.Read);
        try
        {
            byte[] encoded = ReadBounded(stream, MaxBytes, token);
            var payload = VerifiedPayload(encoded, token);
            using var reader = Reader(payload);
            if (reader.ReadUInt32() != ArchiveMagic || reader.ReadUInt32() != ArchiveVersion)
                throw new InvalidDataException();
            int count = reader.ReadInt32();
            if (count is < 0 or > HistoryLimit) throw new InvalidDataException();
            var rows = new VersionEntry[count];
            var ids = new HashSet<Guid>();
            var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                byte[] rawId = reader.ReadBytes(16);
                if (rawId.Length != 16) throw new InvalidDataException();
                Guid uuid = new(rawId);
                if (uuid == Guid.Empty || !ids.Add(uuid)) throw new InvalidDataException();
                int bytes = reader.ReadInt32();
                int offset = checked((int)reader.BaseStream.Position);
                if (bytes <= SHA256.HashSizeInBytes || bytes > payload.Length - offset) throw new InvalidDataException();
                var record = payload.Slice(offset, bytes);
                // Index only verified metadata; child rows of other roots are not decoded.
                _ = DecodeSnapshot(record, null, null, token, out var header, out var rootIdentity);
                if (header is null) throw new InvalidDataException();
                int seen = paths.GetValueOrDefault(header.Path);
                if (seen >= PathHistoryLimit) throw new InvalidDataException();
                paths[header.Path] = seen + 1;
                rows[i] = new(uuid, header, rootIdentity, record);
                reader.BaseStream.Position += bytes;
            }
            if (reader.BaseStream.Position != payload.Length) throw new InvalidDataException();
            return new(rows, id, Stamp(id, SHA256.HashData(encoded)));
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException)
        {
            throw new IOException("快照库已损坏或版本不兼容。未覆盖旧记录。", e);
        }
    }

    private static string Stamp(DirectoryIdentity id, ReadOnlySpan<byte> digest) =>
        FormattableString.Invariant($"{id.VolumeSerial:X16}{id.File.High:X16}{id.File.Low:X16}") + Convert.ToHexString(digest);

    private static void PublishHistory(HistoryDirectory directory, HistoryArchive expected, IReadOnlyList<VersionEntry> kept,
        CancellationToken token, Action? beforePublish)
    {
        long bytes = ArchiveHeaderBytes + SHA256.HashSizeInBytes;
        foreach (var record in kept) bytes += EntryHeaderBytes + record.Encoded.Length;
        if (bytes > MaxBytes) throw new IOException("保存后快照将超过 32 MiB 上限。未保存，请手动删除一条较大的旧快照。");

        string tempName = ".space-snapshots-" + Guid.NewGuid().ToString("N") + ".tmp";
        using var temp = directory.CreateTemp(tempName);
        bool installed = false;
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                long offset = 0;
                void Write(ReadOnlySpan<byte> payload)
                {
                    for (int done = 0; done < payload.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        int take = Math.Min(64 * 1024, payload.Length - done);
                        var chunk = payload.Slice(done, take);
                        RandomAccess.Write(temp, chunk, offset);
                        hash.AppendData(chunk);
                        done += take;
                        offset += take;
                    }
                }

                using var header = new MemoryStream();
                using var writer = new BinaryWriter(header);
                writer.Write(ArchiveMagic);
                writer.Write(ArchiveVersion);
                writer.Write(kept.Count);
                Write(header.GetBuffer().AsSpan(0, ArchiveHeaderBytes));
                foreach (var item in kept)
                {
                    header.Position = 0;
                    writer.Write(item.Id.ToByteArray());
                    writer.Write(item.Encoded.Length);
                    Write(header.GetBuffer().AsSpan(0, EntryHeaderBytes));
                    Write(item.Encoded.Span);
                }
                RandomAccess.Write(temp, hash.GetHashAndReset(), offset);
                RandomAccess.FlushToDisk(temp);
            }

            token.ThrowIfCancellationRequested();
            // Publish only under the verified directory handle; no followed path
            // can redirect either the new archive or the superseded entry.
            beforePublish?.Invoke();
            VerifyTarget(directory, ArchiveName, expected.FileId is { } id ? new FileWitness(id, expected.Stamp!) : null, token);
            token.ThrowIfCancellationRequested();
            directory.Publish(temp, ArchiveName, replace: expected.FileId is not null);
            installed = true;
        }
        finally
        {
            if (!installed) HistoryDirectory.DeleteTemp(temp);
        }
    }

    private static void VerifyTarget(HistoryDirectory directory, string name, FileWitness? expected, CancellationToken token)
    {
        if (ReadWitness(directory, name, token) != expected)
            throw new InvalidOperationException("占用记录已变化。未保存，请重新核对。");
    }

    private static FileWitness? ReadWitness(HistoryDirectory directory, string name, CancellationToken token)
    {
        using var file = directory.OpenRead(name);
        if (file is null) return null;
        var id = LocalDirectory.GetIdentity(file) ?? throw new IOException("无法核验占用记录。");
        using var stream = new FileStream(file, FileAccess.Read);
        if (stream.Length > MaxBytes)
            throw new IOException("记录超出 32 MiB，无法核对；未替换。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long length = 0;
        for (int n; (n = stream.Read(buffer)) > 0;)
        {
            token.ThrowIfCancellationRequested();
            length += n;
            if (length > MaxBytes) throw new IOException("记录超出 32 MiB，无法核对；未替换。");
            hash.AppendData(buffer.AsSpan(0, n));
        }
        token.ThrowIfCancellationRequested();
        return new(id, Stamp(id, hash.GetHashAndReset()));
    }

    // File I/O stays under the fixed profile path chosen by the host; the
    // browser supplies snapshot IDs, never any filename or filesystem path.
    private sealed class HistoryDirectory : IDisposable
    {
        private const uint ReadData = 1, WriteData = 2, Traverse = 0x20, Delete = 0x10000;
        private const uint DirectoryFile = 1, NonDirectory = 0x40;
        private const uint OpenExisting = 1, CreateNew = 2, OpenOrCreate = 3;
        private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
        private readonly List<SafeFileHandle> _pins = [];
        private DirectoryIdentity _identity;
        private SafeFileHandle Handle => _pins[^1];

        internal static HistoryDirectory? Open(string path, bool create, CancellationToken token)
        {
            string normalized = LocalDirectory.NormalizePath(path);
            if (!LocalDirectory.IsFixedDrive(normalized))
                throw new IOException("快照库必须保存在固定本机磁盘。");
            var result = new HistoryDirectory();
            bool opened = false;
            try
            {
                var root = LocalDirectory.OpenPath(normalized[..3], list: false, token, out _, result._pins)
                    ?? throw new IOException("无法核验快照库所在磁盘。");
                result._pins.Add(root);
                result._identity = LocalDirectory.GetIdentity(root) ?? throw UnsafeProfile();
                foreach (string child in normalized[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    token.ThrowIfCancellationRequested();
                    var next = LocalDirectory.OpenRelative(result.Handle, child, LocalDirectory.FileReadAttributes | Traverse,
                        ShareRead | ShareWrite, create ? OpenOrCreate : OpenExisting, DirectoryFile, out int error, refuseReparse: true);
                    if (next is null)
                    {
                        if (!create && error is 2 or 3) return null;
                        throw UnsafeProfile();
                    }
                    result._pins.Add(next);
                    if (LocalDirectory.CheckDirectory(next, recovery: true) != ScanIssue.None ||
                        LocalDirectory.GetIdentity(next) is not { } childIdentity || childIdentity.VolumeSerial != result._identity.VolumeSerial)
                        throw UnsafeProfile();
                    result._identity = childIdentity;
                }
                opened = true;
                return result;
            }
            finally { if (!opened) result.Dispose(); }
        }

        internal SafeFileHandle? OpenRead(string name)
        {
            var file = LocalDirectory.OpenRelative(Handle, name, LocalDirectory.FileReadAttributes | ReadData,
                ShareRead | ShareDelete, OpenExisting, NonDirectory, out int error, refuseReparse: true);
            if (file is null)
            {
                if (error is 2 or 3) return null;
                throw UnsafeProfile();
            }
            if (Regular(file)) return file;
            file.Dispose();
            throw UnsafeProfile();
        }

        internal SafeFileHandle CreateTemp(string name)
        {
            var file = LocalDirectory.OpenRelative(Handle, name, LocalDirectory.FileReadAttributes | WriteData | Delete,
                0, CreateNew, NonDirectory, out _, refuseReparse: true) ?? throw UnsafeProfile();
            if (Regular(file)) return file;
            try { DeleteTemp(file); }
            finally { file.Dispose(); }
            throw UnsafeProfile();
        }

        private bool Regular(SafeFileHandle file)
        {
            const FileAttributes disallowed = (FileAttributes)(0x10 | 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000);
            return GetFileType(file) == 1 &&
                GetStandard(file, 1, out var standard, 24) && standard.DeletePending == 0 &&
                standard.Directory == 0 && standard.Links == 1 && standard.Length >= 0 &&
                GetBasic(file, 0, out var basic, 40) && (basic.Attributes & disallowed) == 0 &&
                LocalDirectory.GetIdentity(file) is { } id && id.VolumeSerial == _identity.VolumeSerial;
        }

        internal unsafe void Publish(SafeFileHandle file, string name, bool replace)
        {
            if (IntPtr.Size != 8 || !IsEntryName(name) || name.IndexOfAny(['<', '>', '"', '|', '?', '*']) != -1 ||
                name.EndsWith('.') || name.EndsWith(' ') || !Regular(file) ||
                LocalDirectory.GetIdentity(Handle) != _identity)
                throw UnsafeProfile();
            const int rootOffset = 8, lengthOffset = 16, nameOffset = 20;
            int nameBytes = name.Length * sizeof(char);
            int size = 24 + nameBytes;
            byte* data = stackalloc byte[size];
            new Span<byte>(data, size).Clear();
            if (replace) data[0] = 1;
            *(nint*)(data + rootOffset) = Handle.DangerousGetHandle();
            *(uint*)(data + lengthOffset) = (uint)nameBytes;
            name.AsSpan().CopyTo(new Span<char>(data + nameOffset, name.Length));
            int status = NtSetInformationFile(file, out _, data, (uint)size, 10);
            GC.KeepAlive(this);
            if (status < 0)
            {
                var error = (int)RtlNtStatusToDosError(status);
                throw new IOException("无法原子保存占用记录，旧记录未覆盖。", unchecked((int)0x80070000) | error);
            }
        }

        internal static void DeleteTemp(SafeFileHandle file)
        {
            byte remove = 1;
            _ = SetDisposition(file, 4, in remove, 1);
        }

        public void Dispose()
        {
            for (int i = _pins.Count - 1; i >= 0; --i) _pins[i].Dispose();
        }

        private static IOException UnsafeProfile() => new("无法安全核验快照库。不会跟随链接或访问脱机文件。");

        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            internal long Allocation, Length;
            internal uint Links;
            internal byte DeletePending, Directory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            internal long Created, Accessed, Written, Changed;
            internal FileAttributes Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock
        {
            internal nint Status;
            internal nuint Information;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetFileType(SafeFileHandle file);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetStandard(SafeFileHandle file, uint kind, out StandardInfo data, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetBasic(SafeFileHandle file, uint kind, out BasicInfo data, uint size);

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDisposition(SafeFileHandle file, uint kind, in byte data, uint size);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint RtlNtStatusToDosError(int status);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern unsafe int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock result,
            byte* data, uint length, uint kind);
    }
}
