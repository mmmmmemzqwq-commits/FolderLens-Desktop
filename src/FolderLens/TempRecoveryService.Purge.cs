using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal enum TempPurgeStatus { Deleted, Skipped, Unverified }

internal sealed record TempPurgeOutcome(TempRecoveryItem Item, TempPurgeStatus Status, string Detail);

internal sealed record TempPurgeBatchResult(IReadOnlyList<TempPurgeOutcome> Items, decimal SelectedBytes,
    long? FreeBeforeBytes, long? FreeAfterBytes, string? MeasurementNote);

internal sealed partial class TempRecoveryService
{
    private readonly object _purgeGate = new();
    private readonly ConditionalWeakTable<TempRecoveryItem, PurgeWitness> _purgeWitnesses = new();
    private DirectoryIdentity[]? _currentPurgeScope;

    // Key objects have reference identity. An equal record (including a 'with'
    // copy) or a row from another service carries no authority. A previous list
    // can still supply its original logical selection size, never a deletion.
    private sealed class PurgeWitness(DirectoryIdentity[] scope, DirectoryIdentity record,
        RecoveryNative.FileSnapshot snapshot)
    {
        internal DirectoryIdentity[] Scope { get; } = scope;
        internal DirectoryIdentity Record { get; } = record;
        internal RecoveryNative.FileSnapshot Snapshot { get; } = snapshot;
        internal bool Submitted { get; set; }
    }

    internal TempPurgeBatchResult PurgeBatch(IReadOnlyList<TempRecoveryItem> checkedItems, Action<Action>? commit = null)
    {
        if (checkedItems.Count == 0)
            return new([], 0, null, null, null);

        lock (_purgeGate)
        {
            var items = checkedItems.ToArray();
            var keyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in items)
                if (item.Key is { } key)
                    keyCounts[key] = keyCounts.GetValueOrDefault(key) + 1;
            var outcomes = new TempPurgeOutcome[items.Length];
            var candidates = new List<(int Index, PurgeWitness Witness)>();
            var counted = new HashSet<string>(StringComparer.Ordinal);
            decimal selectedBytes = 0;
            for (int i = 0; i < items.Length; ++i)
            {
                var item = items[i];
                if (_purgeWitnesses.TryGetValue(item, out var witness) && counted.Add(item.Key))
                    selectedBytes += witness.Snapshot.Length;

                if (witness is null || !ReferenceEquals(witness.Scope, _currentPurgeScope) || witness.Submitted)
                    outcomes[i] = new(item, TempPurgeStatus.Skipped, "清理条目没有有效的当前清单见证，请刷新清单。");
                else if (keyCounts[item.Key] != 1)
                    outcomes[i] = new(item, TempPurgeStatus.Skipped, "同一暂存记录被重复选入，本次未删除。");
                else
                    candidates.Add((i, witness));
            }

            if (candidates.Count == 0)
                return new(Array.AsReadOnly(outcomes), selectedBytes, null, null, "没有核验通过的待清理条目，未测量可用空间。");

            long? before = null, after = null;
            string? scopeFailure = null, sampleFailure = null;
            try
            {
                using var pins = new DirectoryPins();
                using var appData = preview.OpenAppDataForRecovery(pins.Parents);
                using var store = OpenStore(appData, pins, create: false, list: false)
                    ?? throw new IOException("可恢复暂存区不存在。");
                var expected = _currentPurgeScope!;
                CheckPurgeScope(expected, pins, appData, store);
                before = ReadPurgeSpace(store, "清理前", ref sampleFailure);
                foreach (var (index, witness) in candidates)
                    outcomes[index] = scopeFailure is null ? PurgeOne(items[index], witness, pins, appData, store, ref scopeFailure, commit) :
                        new(items[index], TempPurgeStatus.Skipped, scopeFailure);

                // Measure the same open volume again only if the fixed scope is
                // still independently reachable and has the same directory IDs.
                if (scopeFailure is null)
                {
                    VerifyPurgeScopeAtPath(expected, ref scopeFailure);
                    after = ReadPurgeSpace(store, "清理后", ref sampleFailure);
                }
            }
            catch (Exception ex) when (IsOperationalFailure(ex))
            {
                scopeFailure ??= ex.Message;
                foreach (var (index, _) in candidates)
                    outcomes[index] ??= new(items[index], TempPurgeStatus.Skipped, scopeFailure);
            }

            if (scopeFailure is not null || before is null || after is null)
                return new(Array.AsReadOnly(outcomes), selectedBytes, null, null,
                    scopeFailure is not null ? "未能核验前后测量范围一致：" + scopeFailure :
                    sampleFailure ?? "未取得完整的前后可用空间读数。");
            return new(Array.AsReadOnly(outcomes), selectedBytes, before, after, null);
        }
    }

    private TempPurgeOutcome PurgeOne(TempRecoveryItem item, PurgeWitness witness, DirectoryPins pins,
        SafeFileHandle appData, SafeFileHandle store, ref string? scopeFailure, Action<Action>? commit)
    {
        try
        {
            bool tier = IsTierKey(item.Key);
            var legacy = tier ? null : RecordKey.Parse(item.Key);
            TierRecord? record = null;
            if (!tier && (!IsCandidateName(item.Name) || legacy is null ||
                item.Bytes != legacy.Bytes || item.StagedUtc != legacy.StagedUtc ||
                !string.Equals(item.OriginalPath, Path.Join(preview.SourcePath, item.Name), StringComparison.Ordinal)))
                throw new IOException("待清理条目与固定暂存记录不符。");

            var storeId = witness.Scope[^1];
            using var entry = OpenRecord(store, storeId, item.Key);
            if (RequireIdentity(entry) != witness.Record)
                throw new IOException("暂存记录已被替换，请刷新清单。");
            if (tier)
            {
                record = ReadTier(entry, appData, storeId, item.Key);
                if (record is null || MakeTierItem(appData, item.Key, record) != item)
                    throw new IOException("分类暂存记录已变化、还原或丢失，请刷新清单。");
            }
            else if (!string.Equals(ReadSingleName(entry), item.Name, StringComparison.Ordinal))
                throw new IOException("暂存记录已改名、被替换、已还原或丢失，请刷新清单。");

            string dataName = tier ? TierPayload : item.Name;
            RecoveryNative.FileSnapshot VerifyPayload(SafeFileHandle file) => record is null
                ? VerifyRecord(legacy!, storeId, file, dataName) : VerifyTierPayload(record, file);

            // The same exclusive read-data/delete open used for a Stage or Restore
            // rename; no file contents are read and no Temp pathname is opened.
            try
            {
                using var file = RecoveryNative.OpenFile(entry, dataName, forRename: true);
                VerifyPurgeScopeAtPath(witness.Scope, ref scopeFailure);
                if (LocalDirectory.CheckDirectory(entry, recovery: true) != ScanIssue.None ||
                    VerifyPayload(file) != witness.Snapshot)
                    throw new IOException("暂存文件或目录在清单生成后发生变化，请刷新清单。");

                CommitWrite(commit, () =>
                {
                    RecoveryNative.MarkForDeletion(file);
                    witness.Submitted = true;
                });
            }
            catch (RecoveryNative.FileLockException ex) when (!witness.Submitted)
            {
                // Use the checked record's own file, not a possibly unrelated file at OriginalPath.
                string detail = DescribeFileLock(ex, entry, dataName, "暂存副本", file =>
                {
                    CheckPurgeScope(witness.Scope, pins, appData, store);
                    if (LocalDirectory.CheckDirectory(entry, recovery: true) != ScanIssue.None ||
                        RequireIdentity(entry) != witness.Record ||
                        LocalHandlePath.GetCanonicalPath(store) is not string storePath ||
                        !string.Equals(LocalHandlePath.GetCanonicalPath(entry), Path.Join(storePath, item.Key), StringComparison.Ordinal) ||
                        VerifyPayload(file) != witness.Snapshot)
                        throw new IOException("暂存副本或记录目录不再与原清单一致。");
                }, "重试清理：刷新或重开暂存清单，重新勾选并再次确认。",
                    scopeNote: "查询的是暂存副本，不是原路径的同名文件。");
                return new(item, TempPurgeStatus.Skipped, detail);
            }

            // This must be a new enumeration handle: the old directory cursor
            // is already at the end and reading it again could report false emptiness.
            VerifyPurgeScopeAtPath(witness.Scope, ref scopeFailure);
            using var fresh = OpenRecord(store, storeId, item.Key);
            if (RequireIdentity(fresh) != witness.Record || (tier ? ReadTierEntries(fresh).Payload : ReadSingleName(fresh) is not null))
                throw new IOException("关闭文件句柄后，不能确认同一暂存记录目录已无该文件。");
            return new(item, TempPurgeStatus.Deleted, "已永久删除暂存副本。");
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return witness.Submitted
                ? new(item, TempPurgeStatus.Unverified, "删除请求已提交，但结果未能核实：" + ex.Message)
                : new(item, TempPurgeStatus.Skipped, ex.Message);
        }
    }

    private static DirectoryIdentity[] CapturePurgeScope(DirectoryPins pins, SafeFileHandle appData, SafeFileHandle store)
    {
        pins.Verify(appData, store);
        var ids = pins.Parents.Select(RequireIdentity).Append(RequireIdentity(appData)).Append(RequireIdentity(store)).ToArray();
        foreach (var id in ids)
            RequireSameVolume(ids[^1], id);
        return ids;
    }

    private static void CheckPurgeScope(DirectoryIdentity[] expected, DirectoryPins pins,
        SafeFileHandle appData, SafeFileHandle store)
    {
        RecoveryNative.RequireNtfs(store);
        if (!CapturePurgeScope(pins, appData, store).AsSpan().SequenceEqual(expected))
            throw new IOException("固定暂存区的卷或目录身份已发生变化，请刷新清单。");
    }

    private void VerifyPurgeScopeAtPath(DirectoryIdentity[] expected, ref string? failure)
    {
        try
        {
            using var pins = new DirectoryPins();
            using var appData = preview.OpenAppDataForRecovery(pins.Parents);
            using var store = OpenStore(appData, pins, create: false, list: false)
                ?? throw new IOException("可恢复暂存区不存在。");
            CheckPurgeScope(expected, pins, appData, store);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            failure ??= ex.Message;
            throw;
        }
    }

    private static long? ReadPurgeSpace(SafeFileHandle store, string phase, ref string? failure)
    {
        try
        {
            return RecoveryNative.GetCallerAvailableBytes(store);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            failure ??= phase + "无法读取暂存卷的当前用户可用空间：" + ex.Message;
            return null;
        }
    }
}
