using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class DesktopDiskSession
{
    private DiskPage Scan(string requestedPath, Action<string> progress, CancellationToken token)
    {
        void Report(string message) => ReportProgress(progress, message, token);
        Report("正在扫描所选目录…");
        var root = FolderScanner.Scan(requestedPath, token, Report);
        if (root.RootPath is not { } path)
            throw new IOException(root.Failure ?? "无法扫描所选目录。");
        return Publish(root, [new(path, root.RootIdentity)], root.Rows, root.Failure, located: false, token,
            captureDiagnostic: true);
    }

    private DiskPage Refresh(ActivePage page, Action<string> progress, CancellationToken token)
    {
        if (page.Route.Length != 1)
            return Navigate(page.Root, page.Route, progress, token, forceRefresh: true);

        using var original = OpenRoute(page.Route, list: false, token);
        ReportProgress(progress, "正在重新扫描当前目录…", token);
        var latest = FolderScanner.Scan(page.Route[0].Path, token, message => ReportProgress(progress, message, token));
        if (latest.RootPath is not { } path || latest.RootIdentity != page.Route[0].Identity || path != page.Route[0].Path)
            throw new IOException("扫描根目录已变化，无法刷新。请重新选择扫描范围。");
        return Publish(latest, page.Route, latest.Rows, latest.Failure, located: false, token,
            captureDiagnostic: true);
    }

    private DiskPage Navigate(ScanResult root, FolderStep[] route, Action<string> progress, CancellationToken token,
        long? expectedFileView = null, bool forceRefresh = false)
    {
        var target = route[^1];
        if (!forceRefresh && expectedFileView is null && route.Length > 1 && target.Identity is { } identity &&
            root.Details is { } details && !route.Any(step => step.Identity is { } id && details.IsInvalidated(id)) &&
            details.TryGet(identity, out var cached) && cached is not null)
        {
            // Check each ancestor/FileId and the target's current list permission, without enumerating it.
            using var pins = new RoutePins();
            using var verified = OpenRoute(route, list: true, token, pins);
            var cachedRows = new FolderRow[cached.Rows.Length];
            for (int i = 0; i < cachedRows.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                cachedRows[i] = cached.Rows[i].AsRow(target.Path);
            }
            return Publish(root, route, cachedRows, cached.Failure, located: false, token, fromCache: true);
        }

        // Verify every ancestor by its observed ID, with handle-relative opens.
        using var initial = OpenRoute(route, list: true, token);
        if (route.Length == 1)
            return Publish(root, route, root.Rows, root.Failure, located: false, token, expectedFileView);

        ReportProgress(progress, "正在读取当前目录…", token);
        var contents = DirectoryContents.Read(target.Path, target.Identity!.Value, token,
            message => ReportProgress(progress, message, token));
        using var final = OpenRoute(route, list: true, token);
        var rows = new FolderRow[contents.Rows.Count];
        for (int i = 0; i < rows.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var entry = contents.Rows[i];
            rows[i] = new(entry.Name, entry.FullPath, entry.Bytes, entry.Issues, entry.Identity, entry.IsDirectory);
        }
        return Publish(root, route, rows, contents.Failure, located: false, token, expectedFileView,
            resetCache: forceRefresh ? target.Identity : null);
    }

    private DiskPage Locate(ActivePage page, FolderRow target, Action<string> progress, CancellationToken token)
    {
        if (target.IsDirectory || target.Issues != ScanIssue.None || target.Identity is not { } expected)
            throw new InvalidOperationException("此条目无法核验为可定位的文件。");
        return LocateObserved(page.Root, page.Route, target.Name, expected, progress, token);
    }

    private DiskPage LocateObserved(ScanResult root, FolderStep[] route, string name, DirectoryIdentity expected,
        Action<string> progress, CancellationToken token)
    {
        using var parent = OpenRoute(route, list: true, token);
        var step = route[^1];
        var contents = DirectoryContents.Read(step.Path, step.Identity!.Value, token,
            message => ReportProgress(progress, message, token));
        var rows = new FolderRow[contents.Rows.Count];
        bool found = false;
        for (int i = 0; i < rows.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var entry = contents.Rows[i];
            rows[i] = new(entry.Name, entry.FullPath, entry.Bytes, entry.Issues, entry.Identity, entry.IsDirectory);
            if (!entry.IsDirectory && entry.Name == name && entry.Identity == expected && entry.Issues == ScanIssue.None)
                found = true;
        }
        using var final = OpenRoute(route, list: true, token);
        if (!found || !DirectoryContents.VerifyFile(final, name, expected))
            throw new IOException("文件已移动、被替换或无法核验。请重新扫描后再定位。");
        return Publish(root, route, rows, contents.Failure, located: true, token, locatedName: name);
    }

    private object Analysis(ActivePage page, string? category, CancellationToken token)
    {
        int bucket = category is null ? 0 : Array.IndexOf(DiskFileCategories.Names, category) + 1;
        if (category is not null && bucket == 0)
            throw new ArgumentException("未知的文件类型。");
        using var pins = new RoutePins();
        using var verified = OpenRoute(page.Route[..1], list: true, token, pins);
        var details = page.Root.Details;
        var files = details?.Top(bucket);
        var topFiles = new LargeFileRow[files?.Count ?? 0];
        for (int i = 0; i < topFiles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var file = files![i];
            topFiles[i] = new(TopId(page.Id, bucket, i), file.Name, BoundedAnalyticsPath(file.FullPath),
                ExactBytes(file.Bytes)!, DiskFileCategories.Names[(int)file.Category], file.Identity.HasValue && file.Parent is not null);
        }

        var categories = new CategoryRow[DiskFileCategories.Names.Length];
        bool anyFiles = false;
        for (int i = 0; i < categories.Length; i++)
        {
            var item = details?.Categories[i] ?? default;
            anyFiles |= item.FileCount > 0;
            categories[i] = new(DiskFileCategories.Names[i], ExactBytes(item.Bytes)!, ExactBytes(item.FileCount)!);
        }

        bool incomplete = details is null || page.Root.Failure is not null ||
            page.Root.Rows.Any(row => row.Bytes is null || row.Issues != ScanIssue.None);
        string quality = incomplete ? anyFiles ? "partial" : "unknown" : "complete";
        Commit(token);
        return new { scanId = page.Id, category, quality, topFiles, categories };
    }

    private DiskPage LocateTop(ActivePage page, string id, Action<string> progress, CancellationToken token)
    {
        if (page.Root.Details is not { } details)
            throw new InvalidOperationException("本次扫描没有可用的大文件统计。");
        for (int bucket = 0; bucket <= DiskFileCategories.Names.Length; bucket++)
        {
            var top = details.Top(bucket);
            for (int i = 0; i < top.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (id != TopId(page.Id, bucket, i)) continue;
                var file = top[i];
                if (file.Identity is not { } expected || file.Parent is null)
                    throw new InvalidOperationException("无法核验此文件，请重新扫描后再定位。");
                var route = new List<FolderStep>();
                for (var folder = file.Parent; folder is not null; folder = folder.Parent)
                    route.Add(new(folder.Path, folder.Identity));
                route.Reverse();
                if (route[0].Path != page.Root.RootPath || route[0].Identity != page.Root.RootIdentity)
                    throw new InvalidOperationException("条目不在当前扫描范围。");
                return LocateObserved(page.Root, route.ToArray(), file.Name, expected, progress, token);
            }
        }
        throw new InvalidOperationException("大文件条目已过期。请在当前页面重新选择。");
    }

    private static string TopId(string pageId, int bucket, int index) =>
        FormattableString.Invariant($"{pageId}.top.{bucket}.{index}");

    private static string BoundedAnalyticsPath(string path) =>
        path.Length <= 2048 ? path : path[..1023] + "…" + path[^1024..];

    private sealed record LargeFileRow(string id, string name, string fullPath, string bytes, string category, bool canLocate);
    private sealed record CategoryRow(string category, string bytes, string fileCount);

    private static SafeFileHandle OpenRoute(FolderStep[] route, bool list, CancellationToken token, RoutePins? pins = null)
    {
        const string changed = "目录已更名、被替换或无法核验，请重新扫描。";
        if (route[0].Identity is null)
            throw new IOException(changed);
        var current = LocalDirectory.OpenPath(route[0].Path, list && route.Length == 1, token, out var issue, pins?.Handles);
        try
        {
            for (int i = 0; ; ++i)
            {
                token.ThrowIfCancellationRequested();
                if (current is null)
                    throw new IOException("无法读取已记录的目录：" + FolderScanner.Describe(issue) + "。请重新扫描。");
                if (route[i].Identity is not { } expected || LocalDirectory.GetIdentity(current) != expected)
                    throw new IOException(changed);
                if (i == route.Length - 1)
                {
                    var result = current;
                    current = null;
                    return result;
                }

                var next = LocalDirectory.OpenChild(current, Path.GetFileName(route[i + 1].Path),
                    list && i + 2 == route.Length, out issue, holdName: pins is not null);
                if (pins is null) current.Dispose();
                else pins.Handles.Add(current);
                current = next;
            }
        }
        finally
        {
            current?.Dispose();
        }
    }

    private sealed class RoutePins : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        public void Dispose()
        {
            for (int i = Handles.Count - 1; i >= 0; i--) Handles[i].Dispose();
        }
    }
    private DiskPage Publish(ScanResult root, FolderStep[] route, IReadOnlyList<FolderRow> source, string? notice,
        bool located, CancellationToken token, long? expectedFileView = null, string? locatedName = null, bool fromCache = false,
        DirectoryIdentity? resetCache = null, bool captureDiagnostic = false)
    {
        string scanId = Guid.NewGuid().ToString("N");
        string path = route[^1].Path;
        var byId = new Dictionary<string, FolderRow>(source.Count, StringComparer.Ordinal);
        var rows = new DiskRow[source.Count];
        bool canVerify = route[^1].Identity.HasValue;
        bool incomplete = false;
        bool listingIncomplete = !string.IsNullOrEmpty(notice);
        for (int index = 0; index < rows.Length; ++index)
        {
            token.ThrowIfCancellationRequested();
            var row = source[index];
            string id = scanId + "." + index.ToString(CultureInfo.InvariantCulture);
            string quality = row.Bytes is null ? "unknown" : row.Issues == ScanIssue.None ? "complete" : "partial";
            bool canBrowse = canVerify && row.CanOpen;
            bool canLocate = canVerify && !row.IsDirectory && row.Issues == ScanIssue.None && row.Identity.HasValue;
            string status = !row.IsDirectory && row.Issues == ScanIssue.None && !canLocate
                ? "完整 · 无法核验文件身份，不能定位" : row.StatusText;
            incomplete |= quality != "complete";
            byId.Add(id, row);
            rows[index] = new(id, row.Name, row.IsDirectory ? "folder" : "file", row.FullPath,
                ExactBytes(row.Bytes), quality, status, canBrowse, canLocate);
        }

        if (string.IsNullOrEmpty(notice))
            notice = !canVerify ? "无法核验当前目录身份，已停用浏览、定位及记录操作。"
                : incomplete ? "有项目统计不完整。" : "";

        var (free, total) = VolumeCapacity(path);
        var (rootBytes, rootQuality) = Summarize(root.Rows, root.Failure is not null);
        var (currentBytes, currentQuality) = Summarize(source, listingIncomplete);
        var response = new DiskPage(scanId,root.RootPath!,path,rows,notice,free,total,
            located ? rows.Single(r=>r.name==locatedName).id : null, ExactBytes(rootBytes),rootQuality,
            fromCache, ExactBytes(currentBytes), currentQuality);
        var diagnostic = captureDiagnostic ? CreateDiagnosticSnapshot(root, free, total, rootBytes, rootQuality) : null;
        lock (_gate)
        {
            if (expectedFileView is { } epoch && (epoch != _fileView || _disposed))
                throw new OperationCanceledException("磁盘文件视图已切换。");
            Commit(token);
            if (resetCache is { } changed) root.Details?.Invalidate(changed);
            _page = new(scanId, root, route, byId);
            _replaceForPage = null;
            _fileConfirmation = null;
            if (diagnostic is not null)
            {
                _diagnostic = diagnostic;
                _diagnosticRoot = new(root);
            }
        }
        return response;
    }

    private static (decimal? Bytes, string Quality) Summarize(IReadOnlyList<FolderRow> rows, bool listingIncomplete)
    {
        bool hasKnown = false;
        decimal bytes = 0;
        foreach (var row in rows)
        {
            if (row.Bytes is { } value) { hasKnown = true; bytes += value; }
            if (row.Bytes is null || row.Issues != ScanIssue.None) listingIncomplete = true;
        }
        return !listingIncomplete ? (bytes, "complete") : hasKnown ? (bytes, "partial") : (null, "unknown");
    }
    private static void ReportProgress(Action<string> progress, string message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        progress(message);
        token.ThrowIfCancellationRequested();
    }

    private sealed record DiskRow(string id, string name, string kind, string fullPath, string? bytes,
        string quality, string status, bool canBrowse, bool canLocate);

    private sealed record DiskPage(string scanId, string rootPath, string path, DiskRow[] rows, string notice,
        string? volumeFreeBytes, string? volumeTotalBytes, string? locatedId, string? rootBytes, string rootQuality,
        bool fromCache, string? currentBytes, string currentQuality);
}
