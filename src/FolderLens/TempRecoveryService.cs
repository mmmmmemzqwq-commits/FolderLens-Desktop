using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record TempActionResult(string Name, bool Success, string Detail, long Bytes);
internal sealed record TempRecoveryListing(IReadOnlyList<TempRecoveryItem> Items, string? Failure = null);
internal sealed record TempRecoveryItem(string Key, string Name, string OriginalPath, long Bytes, DateTimeOffset StagedUtc)
{
    internal TempSourceRule Rule { get; init; } = TempSourceRule.UserTemp;
    internal string? RelativePath { get; init; }
}

internal sealed partial class TempRecoveryService(TempPreviewService preview)
{
    private const string AppFolder = PreviewStorage.AppFolder;
    private const string StoreFolder = "Recovery-v1";

    internal TempActionResult Stage(TempPreviewRow row, Action<Action>? commit = null)
    {
        if (row.Witness is { } witness) return StageTier(row, witness, commit);
        try
        {
            if (!IsCandidateName(row.Name) || row.Identity is not { } observed || row.Bytes < 0 ||
                !string.Equals(row.FullPath, Path.Join(preview.SourcePath, row.Name), StringComparison.Ordinal))
                throw new IOException("未能核验预览条目的来源或文件身份，请重新预览。");

            using var pins = new DirectoryPins();
            using var source = preview.OpenSourceForRecovery(pins.Parents);
            pins.Verify(source);
            RecoveryNative.RequireNtfs(source);
            if (RequireIdentity(source) != observed.Source)
                throw new IOException("固定临时目录已换成不同目录，请重新预览。");

            try
            {
                using var file = RecoveryNative.OpenFile(source, row.Name, forRename: true);
                var snapshot = RecoveryNative.Snapshot(file);
                DateTimeOffset staged = preview.UtcNow;
                if (!HasExactName(file, row.Name) || !MatchesStagePreview(row, observed, snapshot, staged))
                    throw new IOException("文件已变化、被替换或不再符合七天及属性条件，请重新预览。");

                // Temp is the direct child of the pinned LocalAppData handle, not a path to be resolved again.
                using var store = OpenStore(pins.Parents[^1], pins, create: true, list: false)!;
                var storeId = RequireIdentity(store);
                RequireSameVolume(observed.Source, storeId);
                string key = RecordKey.Create(observed.Source, storeId.File, snapshot, staged, row.Name);
                using var entry = RecoveryNative.OpenDirectory(store, key, RecoveryNative.CreateNew, list: true)!;
                RequireSameVolume(storeId, RequireIdentity(entry));
                if (!HasExactName(entry, key) || ReadSingleName(entry) is not null)
                    throw new IOException("无法核验新暂存记录目录为空。");

                pins.Verify(source, store, entry);
                preview.VerifyRecoverySource(source);
                if (RecoveryNative.Snapshot(file) != snapshot)
                    throw new IOException("文件在暂存前发生变化，请重新预览。");
                CommitWrite(commit, () => RecoveryNative.Rename(file, entry, row.Name));
                return new(row.Name, true, "已移入可恢复暂存区，未永久删除。", snapshot.Length);
            }
            catch (RecoveryNative.FileLockException ex)
            {
                string detail = DescribeFileLock(ex, source, row.Name, "原临时文件", file =>
                {
                    pins.Verify(source);
                    preview.VerifyRecoverySource(source);
                    if (RequireIdentity(source) != observed.Source ||
                        !MatchesStagePreview(row, observed, RecoveryNative.Snapshot(file), preview.UtcNow))
                        throw new IOException("文件或固定临时目录不再与原预览一致。");
                }, "重试暂存：重新预览、勾选并确认。");
                return new(row.Name, false, detail, 0);
            }
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return new(row.Name, false, ex.Message, 0);
        }
    }

    private static bool MatchesStagePreview(TempPreviewRow row, TempPreviewFileIdentity observed,
        RecoveryNative.FileSnapshot snapshot, DateTimeOffset now) =>
        snapshot.Identity == new DirectoryIdentity(observed.Source.VolumeSerial, observed.File) &&
        snapshot.Length == row.Bytes && snapshot.Written == row.LastWriteUtc.ToFileTime() &&
        snapshot.Created == observed.CreationFileTime && snapshot.Changed == observed.ChangeFileTime &&
        snapshot.Attributes == observed.Attributes && TempPreviewService.IsOldEnough(snapshot.Written, now);

    internal TempRecoveryListing List()
    {
        lock (_purgeGate)
        {
            // Only items from the latest completed list may authorize a purge.
            _currentPurgeScope = null;
            return ListCore();
        }
    }

    private TempRecoveryListing ListCore()
    {
        var result = new List<TempRecoveryItem>();
        try
        {
            using var pins = new DirectoryPins();
            using var appData = preview.OpenAppDataForRecovery(pins.Parents);
            pins.Verify(appData);
            RecoveryNative.RequireNtfs(appData);
            using var store = OpenStore(appData, pins, create: false, list: true);
            if (store is null)
                return new([]);
            var storeId = RequireIdentity(store);
            RequireSameVolume(RequireIdentity(appData), storeId);
            var purgeScope = CapturePurgeScope(pins, appData, store);
            var entries = new List<LocalDirectory.Entry>();
            bool unexpected = false;
            var issue = LocalDirectory.ReadContents(store, entries, (_, _) => unexpected = true,
                default, captureIds: true);
            if (issue != ScanIssue.None)
                throw new IOException("无法完整读取可恢复暂存区。");
            foreach (LocalDirectory.Entry dir in entries)
            {
                bool tier = IsTierKey(dir.Name);
                var key = tier ? null : RecordKey.Parse(dir.Name);
                if (dir.Issue != ScanIssue.None || dir.Id == default || (!tier && key is null))
                {
                    unexpected = true;
                    continue;
                }
                try
                {
                    using var entry = OpenRecord(store, storeId, dir.Name);
                    var entryId = RequireIdentity(entry);
                    if (entryId.File != dir.Id)
                        throw new IOException("暂存记录目录已经变化。");
                    if (tier)
                    {
                        var record = ReadTier(entry, appData, storeId, dir.Name);
                        if (record is null) continue;
                        using var payload = RecoveryNative.OpenFile(entry, TierPayload, forRename: false);
                        var observed = VerifyTierPayload(record, payload);
                        var tierItem = MakeTierItem(appData, dir.Name, record);
                        _purgeWitnesses.Add(tierItem, new(purgeScope, entryId, observed));
                        result.Add(tierItem);
                        continue;
                    }
                    string? name = ReadSingleName(entry);
                    if (name is null) // Interrupted before commit, or already restored. Do not delete it.
                        continue;
                    using var file = RecoveryNative.OpenFile(entry, name, forRename: false);
                    var snapshot = VerifyRecord(key!, storeId, file, name);
                    var item = new TempRecoveryItem(dir.Name, name, Path.Join(preview.SourcePath, name),
                        key!.Bytes, key.StagedUtc);
                    _purgeWitnesses.Add(item, new(purgeScope, entryId, snapshot));
                    result.Add(item);
                }
                catch (Exception ex) when (IsOperationalFailure(ex))
                {
                    unexpected = true;
                }
            }
            pins.Verify(appData, store);
            _currentPurgeScope = purgeScope;
            return new(Array.AsReadOnly(result.OrderByDescending(item => item.StagedUtc)
                .ThenBy(item => item.Key, StringComparer.Ordinal).ToArray()),
                unexpected ? "部分暂存记录损坏、已变化或不可访问，未将其列为可还原项。" : null);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return new([], ex.Message);
        }
    }

    internal TempActionResult Restore(TempRecoveryItem item, Action<Action>? commit = null)
    {
        if (IsTierKey(item.Key)) return RestoreTier(item, commit);
        try
        {
            if (!IsCandidateName(item.Name) || RecordKey.Parse(item.Key) is not { } key ||
                item.Bytes != key.Bytes || item.StagedUtc != key.StagedUtc ||
                !string.Equals(item.OriginalPath, Path.Join(preview.SourcePath, item.Name), StringComparison.Ordinal))
                throw new IOException("待还原记录与固定来源不符，请刷新清单。");

            using var pins = new DirectoryPins();
            using var source = preview.OpenSourceForRecovery(pins.Parents);
            pins.Verify(source);
            RecoveryNative.RequireNtfs(source);
            if (RequireIdentity(source) != key.Source)
                throw new IOException("原临时目录已换成不同目录，不能还原到替代目录。");
            using var store = OpenStore(pins.Parents[^1], pins, create: false, list: false)
                ?? throw new IOException("可恢复暂存区不存在。");
            var storeId = RequireIdentity(store);
            RequireSameVolume(key.Source, storeId);
            using var entry = OpenRecord(store, storeId, item.Key);
            string? name = ReadSingleName(entry);
            if (!string.Equals(name, item.Name, StringComparison.Ordinal))
                throw new IOException("暂存文件已还原、改名或丢失，请刷新清单。");
            using var file = RecoveryNative.OpenFile(entry, name!, forRename: true);

            pins.Verify(source, store, entry);
            preview.VerifyRecoverySource(source);
            VerifyRecord(key, storeId, file, name!);
            CommitWrite(commit, () => RecoveryNative.Rename(file, source, name!));
            return new(item.Name, true, "已还原至原来的 Temp 文件名。", key.Bytes);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return new(item.Name, false, ex.Message, 0);
        }
    }

    private static void CommitWrite(Action<Action>? commit, Action write)
    {
        if (commit is null) write();
        else commit(write);
    }

    private static SafeFileHandle? OpenStore(SafeFileHandle appData, DirectoryPins pins, bool create, bool list)
    {
        uint disposition = create ? RecoveryNative.OpenOrCreate : RecoveryNative.Open;
        var folder = RecoveryNative.OpenDirectory(appData, AppFolder, disposition, list: false);
        if (folder is null)
            return null;
        pins.Parents.Add(folder);
        var appId = RequireIdentity(appData);
        RequireSameVolume(appId, RequireIdentity(folder));
        var store = RecoveryNative.OpenDirectory(folder, StoreFolder, disposition, list);
        if (store is null)
            return null;
        try
        {
            RequireSameVolume(appId, RequireIdentity(store));
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenRecord(SafeFileHandle store, DirectoryIdentity storeId, string key)
    {
        var entry = RecoveryNative.OpenDirectory(store, key, RecoveryNative.Open, list: true)
            ?? throw new IOException("暂存记录目录已不存在。");
        try
        {
            RequireSameVolume(storeId, RequireIdentity(entry));
            if (!HasExactName(entry, key))
                throw new IOException("暂存记录目录名称已经变化。");
            return entry;
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private static string? ReadSingleName(SafeFileHandle entry)
    {
        var directories = new List<LocalDirectory.Entry>(1);
        string? name = null;
        var issue = LocalDirectory.ReadContents(entry, directories, null, default, maxEntries: 1,
            metadata: (candidate, _, _, _, _, _, flags, _) =>
            {
                name = flags == ScanIssue.None ? candidate.ToString() : "";
            });
        if (issue != ScanIssue.None || directories.Count != 0 || (name is not null && !IsCandidateName(name)))
            throw new IOException("暂存记录含额外条目、链接或非法文件名。");
        return name;
    }

    private static RecoveryNative.FileSnapshot VerifyRecord(RecordKey key, DirectoryIdentity storeId,
        SafeFileHandle file, string name)
    {
        var snapshot = RecoveryNative.Snapshot(file);
        // NTFS marks the data file Archive when it is renamed, replacing the standalone Normal flag.
        FileAttributes expectedAttributes = (key.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive;
        if (!key.MatchesDigest(storeId.File, name) || !HasExactName(file, name) ||
            snapshot.Identity != new DirectoryIdentity(key.Source.VolumeSerial, key.File) ||
            snapshot.Length != key.Bytes || snapshot.Written != key.Written || snapshot.Created != key.Created ||
            snapshot.Attributes != expectedAttributes || !TempPreviewService.IsOldEnough(snapshot.Written, key.StagedUtc))
            throw new IOException("暂存文件或记录指纹不匹配，未处理该条目。");
        return snapshot;
    }

    private static DirectoryIdentity RequireIdentity(SafeFileHandle handle) => LocalDirectory.GetIdentity(handle)
        ?? throw new IOException("无法核验本地文件系统对象身份。");

    private static void RequireSameVolume(DirectoryIdentity a, DirectoryIdentity b)
    {
        if (a.VolumeSerial != b.VolumeSerial)
            throw new IOException("源与目标不在同一个本地 NTFS 卷。");
    }

    private static bool HasExactName(SafeFileHandle handle, string name) =>
        string.Equals(Path.GetFileName(LocalHandlePath.GetCanonicalPath(handle)), name, StringComparison.Ordinal);

    private static bool IsCandidateName(string? name) =>
        name is { Length: <= 255 } && TempPreviewService.IsCandidateName(name);

    private static bool IsOperationalFailure(Exception ex) =>
        ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or
            EntryPointNotFoundException or System.Security.SecurityException;

    private sealed class DirectoryPins : IDisposable
    {
        internal List<SafeFileHandle> Parents { get; } = [];

        internal void Verify(params SafeFileHandle[] leaves)
        {
            foreach (var directory in Parents.Concat(leaves))
                if (LocalDirectory.CheckDirectory(directory, recovery: true) != ScanIssue.None)
                    throw new IOException("目录已发生变化，或包含链接、重解析点或脱机项。");
        }

        public void Dispose()
        {
            for (int i = Parents.Count - 1; i >= 0; --i)
                Parents[i].Dispose();
        }
    }

    // Each record is one directory containing its original basename (or no entry at all).
    // A single NTFS rename is the commit in either direction; no separate manifest,
    // cleanup, or post-rename write is required for process-restart recovery.
    private sealed record RecordKey(DirectoryIdentity Source, FileId File, long Bytes, long Created, long Written,
        DateTimeOffset StagedUtc, FileAttributes Attributes, byte[] Encoded)
    {
        private const string Prefix = "r-";
        private const int DataBytes = 92;
        private const int KeyBytes = DataBytes + SHA256.HashSizeInBytes;

        internal static string Create(DirectoryIdentity source, FileId store, RecoveryNative.FileSnapshot snapshot,
            DateTimeOffset staged, string name)
        {
            Span<byte> bytes = stackalloc byte[KeyBytes];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, source.VolumeSerial);
            WriteId(bytes[8..], source.File);
            WriteId(bytes[24..], snapshot.Identity.File);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[40..], snapshot.Length);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[48..], snapshot.Created);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[56..], snapshot.Written);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[64..], staged.UtcTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[72..], (uint)snapshot.Attributes);
            Guid.NewGuid().TryWriteBytes(bytes.Slice(76, 16));
            Hash(bytes[..DataBytes], store, name, bytes[DataBytes..]);
            return Prefix + Convert.ToHexString(bytes);
        }

        internal static RecordKey? Parse(string? key)
        {
            if (key is null || key.Length != Prefix.Length + 2 * KeyBytes ||
                !key.StartsWith(Prefix, StringComparison.Ordinal))
                return null;
            foreach (char c in key.AsSpan(Prefix.Length))
                if (c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
                    return null;
            var data = Convert.FromHexString(key.AsSpan(Prefix.Length));
            var bytes = data.AsSpan();
            var source = new DirectoryIdentity(BinaryPrimitives.ReadUInt64LittleEndian(bytes), ReadId(bytes[8..]));
            var file = ReadId(bytes[24..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(bytes[40..]);
            long created = BinaryPrimitives.ReadInt64LittleEndian(bytes[48..]);
            long written = BinaryPrimitives.ReadInt64LittleEndian(bytes[56..]);
            long ticks = BinaryPrimitives.ReadInt64LittleEndian(bytes[64..]);
            var attrs = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(bytes[72..]);
            if (ticks < 0 || ticks > DateTimeOffset.MaxValue.Ticks || source.File == default || file == default ||
                length < 0 || !TempPreviewService.HasCandidateAttributes(attrs))
                return null;
            return new(source, file, length, created, written, new DateTimeOffset(ticks, TimeSpan.Zero), attrs, data);
        }

        internal bool MatchesDigest(FileId store, string name)
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            Hash(Encoded.AsSpan(0, DataBytes), store, name, digest);
            return digest.SequenceEqual(Encoded.AsSpan(DataBytes));
        }

        private static void Hash(ReadOnlySpan<byte> fields, FileId store, string name, Span<byte> digest)
        {
            // Include every field, the anchored store identity, and the exact native basename spelling.
            // This is a consistency check, not authentication against the user who owns these files.
            Span<byte> input = stackalloc byte[DataBytes + 16 + 255 * sizeof(char)];
            fields.CopyTo(input);
            WriteId(input[DataBytes..], store);
            MemoryMarshal.AsBytes(name.AsSpan()).CopyTo(input[(DataBytes + 16)..]);
            SHA256.HashData(input[..(DataBytes + 16 + name.Length * sizeof(char))], digest);
        }

        private static FileId ReadId(ReadOnlySpan<byte> data) => new(
            BinaryPrimitives.ReadUInt64LittleEndian(data), BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));

        private static void WriteId(Span<byte> data, FileId id)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data, id.Low);
            BinaryPrimitives.WriteUInt64LittleEndian(data[8..], id.High);
        }
    }
}
