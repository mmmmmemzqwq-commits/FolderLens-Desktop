using System.Text.Json;
using System.Globalization;

namespace FolderLens;

internal sealed partial class DesktopDiskSession
{
    private SnapshotConfirmation? _snapshotDeletion;

    private sealed record SnapshotConfirmation(string Token, string PageId, long View,
        long Created, BaselineDeletion Observation);

    internal static bool IsP1Operation(string op) => op is "disk.refresh" or "disk.analysis" or "disk.locateTop" or
        "disk.snapshots.list" or "disk.snapshots.save" or "disk.snapshots.compare" or
        "disk.snapshots.prepareDelete" or "disk.snapshots.delete";

    private static void CheckP1Arguments(string op, JsonElement args)
    {
        string[] fields = op switch
        {
            "disk.analysis" when args.TryGetProperty("category", out _) => ["scanId", "category"],
            "disk.locateTop" => ["scanId", "id"],
            "disk.snapshots.compare" or "disk.snapshots.prepareDelete" => ["scanId", "snapshotId"],
            "disk.snapshots.delete" => ["scanId", "snapshotId", "token"],
            _ => ["scanId"]
        };
        var pending = new HashSet<string>(fields, StringComparer.Ordinal);
        foreach (var field in args.EnumerateObject())
        {
            if (!pending.Remove(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
                field.Value.GetString() is not { Length: > 0 and <= 160 } text || string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("请求包含不受支持的磁盘参数。");
            if (field.Name == "category" && text is not ("video" or "archive" or "installer" or "audio" or "image" or "document" or "other"))
                throw new ArgumentException("无法识别文件类别。");
        }
        if (pending.Count != 0) throw new ArgumentException("请求缺少必要的磁盘参数。");
    }

    private object HandleSnapshots(string op, ActivePage page, JsonElement args, CancellationToken token)
    {
        // Compare by the root scan (not a drilled row). Pin the route by identity
        // before reading or recording any history for that physical directory.
        using var root = OpenRoute(page.Route[..1], list: false, token);
        string? snapshotId = args.TryGetProperty("snapshotId", out var selection) ? selection.GetString() : null;
        switch (op)
        {
            case "disk.snapshots.list":
                var snapshots = Baseline.ListHistory(page.Root, token).Select(SnapshotHeader).ToArray();
                Commit(token);
                return new { snapshots };
            case "disk.snapshots.save":
                lock (_gate) _snapshotDeletion = null;
                var saved = Baseline.SaveHistory(page.Root, token, () => CommitSnapshotOperation(page, token));
                return new { snapshot = SnapshotHeader(saved) };
            case "disk.snapshots.compare":
                return Compare(page, token, snapshotId!);
            case "disk.snapshots.prepareDelete":
                lock (_gate) _snapshotDeletion = null;
                var observed = Baseline.ObserveHistoryDeletion(page.Root, snapshotId!, token);
                var ticket = Guid.NewGuid().ToString("N");
                lock (_gate)
                {
                    CommitSnapshotOperation(page, token);
                    _snapshotDeletion = new(ticket, page.Id, _fileView, _fileClock.GetTimestamp(), observed);
                }
                return new { snapshot = SnapshotHeader(observed.Version), token = ticket };
            case "disk.snapshots.delete":
                SnapshotConfirmation? proposal;
                lock (_gate)
                {
                    proposal = _snapshotDeletion;
                    _snapshotDeletion = null; // A confirmation is single-use, including mismatched attempts.
                    if (proposal is null || proposal.PageId != page.Id || proposal.View != _fileView ||
                        proposal.Observation.Version.Id != snapshotId || proposal.Token != RequiredText(args, "token") ||
                        _fileClock.GetElapsedTime(proposal.Created) >= TimeSpan.FromMinutes(2))
                        throw new InvalidOperationException("确认已过期。未删除，请重新选择快照。");
                }
                Baseline.DeleteHistory(page.Root, proposal.Observation, token, () => CommitSnapshotOperation(page, token));
                return new { deleted = true };
            default:
                throw new ArgumentException("未知的快照操作。");
        }
    }

    private static object SnapshotHeader(BaselineVersion version) => new
    {
        id = version.Id,
        path = version.Path,
        savedAt = version.SavedAt.ToString("O", CultureInfo.InvariantCulture),
        readOnly = version.ReadOnly
    };

    private void CommitSnapshotOperation(ActivePage page, CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed || _active?.ViewAtStart != _fileView || !ReferenceEquals(_page, page))
                throw new OperationCanceledException("磁盘视图已切换。");
            Commit(token);
        }
    }
}
