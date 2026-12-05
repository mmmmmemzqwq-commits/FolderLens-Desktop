using System.Globalization;

namespace FolderLens;

internal sealed record ScanComparisonResult(string Message, IReadOnlyList<ScanChange> Rows)
{
    internal string State { get; init; } = "unavailable";
    internal string? Summary { get; init; } // Desktop renders the saved time next to the path.
    internal BaselineHeader? Baseline { get; init; }
}
internal sealed record ScanChange(string Name, string Kind, decimal? Before, decimal? After, decimal? Delta, string State)
{
    internal string? EntryName { get; init; }
    internal decimal? BeforeLower { get; init; }
    internal decimal? AfterLower { get; init; }
    internal string? BeforeQuality { get; init; }
    internal string? AfterQuality { get; init; }
}

internal sealed partial class ScanBaselineStore
{
    private static ScanComparisonResult CompareSnapshots(Snapshot before, Snapshot after,
        DateTimeOffset savedAtUtc, CancellationToken token)
    {
        var beforeIds = IndexIdentities(before, token);
        var afterIds = IndexIdentities(after, token);
        var (renamedFrom, renamedTo) = MatchRenames(before, after, beforeIds, afterIds, token);
        var rows = new List<ScanChange>();
        static string? Quality(Item? item, bool knownAbsent) => item is null ? (knownAbsent ? null : "unknown") :
            item.Bytes.HasValue ? "complete" : item.Lower.HasValue ? "partial" : "unknown";
        void Add(Item? from, Item? to, ScanChange row) => rows.Add(row with {
            EntryName=(to ?? from)!.Name, BeforeLower=from?.Lower, AfterLower=to?.Lower,
            BeforeQuality=Quality(from,row.State=="新增"), AfterQuality=Quality(to,row.State=="不在清单")
        });
        foreach (var earlier in before.Items.Values)
        {
            token.ThrowIfCancellationRequested();
            if (renamedFrom.TryGetValue(earlier.Name, out var renamed))
            {
                decimal? delta = renamed.Bytes - earlier.Bytes;
                string state = delta switch
                {
                    > 0 => "已更名 · 增长",
                    < 0 => "已更名 · 减少",
                    0 => "已更名",
                    _ => "已更名 · 变化未知"
                };
                Add(earlier,renamed,new($"{earlier.Name} → {renamed.Name}", Kind(renamed), earlier.Bytes, renamed.Bytes, delta, state));
                continue;
            }

            if (after.Items.TryGetValue(earlier.Name, out var later) && !renamedTo.Contains(later.Name))
            {
                if (earlier.IsDirectory != later.IsDirectory ||
                    (earlier.Identity.HasValue && later.Identity.HasValue && earlier.Identity != later.Identity))
                {
                    Add(earlier,later,new(later.Name, Kind(later), earlier.Bytes, later.Bytes, null, "已替换"));
                }
                else if (earlier.Bytes is not { } previous || later.Bytes is not { } current)
                {
                    Add(earlier,later,new(later.Name, Kind(later), earlier.Bytes, later.Bytes, null, "变化未知 · 统计或身份不完整"));
                }
                else if (previous != current)
                {
                    Add(earlier,later,new(later.Name, Kind(later), previous, current, current - previous,
                        current > previous ? "增长" : "减少"));
                }
            }
            else if (AppearsUnderAnotherName(afterIds, earlier))
            {
                Add(earlier,null,new(earlier.Name, Kind(earlier), earlier.Bytes, null, null, "变化未知 · 无法确认更名"));
            }
            else if (!after.CompleteList)
            {
                Add(earlier,null,new(earlier.Name, Kind(earlier), earlier.Bytes, null, null, "变化未知 · 本次清单不完整"));
            }
            else
            {
                Add(earlier,null,new(earlier.Name, Kind(earlier), earlier.Bytes, 0, -earlier.Bytes, "不在清单"));
            }
        }

        foreach (var later in after.Items.Values)
        {
            token.ThrowIfCancellationRequested();
            if (renamedTo.Contains(later.Name) ||
                (before.Items.ContainsKey(later.Name) && !renamedFrom.ContainsKey(later.Name))) continue;
            if (AppearsUnderAnotherName(beforeIds, later))
            {
                Add(null,later,new(later.Name, Kind(later), null, later.Bytes, null, "变化未知 · 无法确认更名"));
                continue;
            }
            if (!before.CompleteList)
            {
                Add(null,later,new(later.Name, Kind(later), null, later.Bytes, null, "变化未知 · 上次清单不完整"));
            }
            else
            {
                Add(null,later,new(later.Name, Kind(later), 0, later.Bytes, later.Bytes, "新增"));
            }
        }

        var sorted = rows.OrderBy(row => row.Delta switch { > 0 => 0, < 0 => 1, 0 => 2, _ => 3 })
            .ThenByDescending(row => row.Delta.HasValue ? Math.Abs(row.Delta.Value) : 0)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();

        bool complete = before.CompleteList && after.CompleteList;
        string message = sorted.Length == 0
            ? complete ? "没有发现占用变化。" : "已读取的条目没有发现占用变化，但清单不完整。"
            : complete ? $"列出 {sorted.Length} 项变化或未知。"
                : $"列出 {sorted.Length} 项变化或未知。清单不完整，缺失条目不一定已移除。";
        string savedAt = savedAtUtc.ToLocalTime().ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture);
        return new($"对比 {savedAt} 保存的记录。{message}", sorted) { Summary = message };
    }

    private static Dictionary<EntryKey, IdentityMatch> IndexIdentities(Snapshot snapshot, CancellationToken token)
    {
        var identities = new Dictionary<EntryKey, IdentityMatch>(snapshot.Items.Count);
        foreach (var item in snapshot.Items.Values)
        {
            token.ThrowIfCancellationRequested();
            if (item.Identity is not { } identity) continue;
            var key = new EntryKey(item.IsDirectory, identity);
            if (!identities.TryAdd(key, new(item, Unique: true)))
                identities[key] = new(item, Unique: false);
        }
        return identities;
    }

    private static (Dictionary<string, Item> From, HashSet<string> To) MatchRenames(Snapshot before, Snapshot after,
        Dictionary<EntryKey, IdentityMatch> beforeIds, Dictionary<EntryKey, IdentityMatch> afterIds, CancellationToken token)
    {
        var from = new Dictionary<string, Item>(StringComparer.Ordinal);
        var to = new HashSet<string>(StringComparer.Ordinal);
        // An omitted entry can be another name for the same file. A rename is
        // confirmed only if both complete lists have a unique name for this ID.
        if (!before.CompleteList || !after.CompleteList)
            return (from, to);

        foreach (var (key, earlier) in beforeIds)
        {
            token.ThrowIfCancellationRequested();
            if (earlier.Unique && afterIds.TryGetValue(key, out var later) && later.Unique &&
                earlier.Entry.Name != later.Entry.Name)
            {
                from.Add(earlier.Entry.Name, later.Entry);
                to.Add(later.Entry.Name);
            }
        }
        return (from, to);
    }

    private static bool AppearsUnderAnotherName(Dictionary<EntryKey, IdentityMatch> identities, Item item) =>
        item.Identity is { } identity && identities.TryGetValue(new(item.IsDirectory, identity), out var match) &&
        (!match.Unique || match.Entry.Name != item.Name);

    private readonly record struct EntryKey(bool IsDirectory, DirectoryIdentity Identity);
    private readonly record struct IdentityMatch(Item Entry, bool Unique);

    private static string Kind(Item item) => item.IsDirectory ? "文件夹" : "文件";
}
