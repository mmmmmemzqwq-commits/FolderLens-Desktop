using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record FolderRow(string Name, string FullPath, decimal? Bytes, ScanIssue Issues, DirectoryIdentity? Identity,
    bool IsDirectory = true)
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB", "ZB", "YB", "RB"];

    internal bool CanOpen => IsDirectory && Identity.HasValue;

    internal string SizeText => Bytes switch
    {
        null => "未知",
        { } bytes when Issues != ScanIssue.None => "至少 " + FormatBytes(bytes),
        { } bytes => FormatBytes(bytes)
    };

    internal string StatusText => Issues == ScanIssue.None
        ? (!IsDirectory || CanOpen ? "完整" : "完整 · 无法核验目录身份，不能打开")
        : "统计不完整 · " + FolderScanner.Describe(Issues);

    internal static string FormatBytes(decimal bytes)
    {
        int i = 0;
        while (bytes >= 1000 && i < SizeUnits.Length - 1)
        {
            bytes /= 1000;
            ++i;
        }
        // Round down the displayed estimate so an "at least" value is always a true lower bound.
        string number = (decimal.Floor(bytes * 100) / 100).ToString("0.##", CultureInfo.CurrentCulture);
        return $"{number} {SizeUnits[i]}";
    }
}

internal sealed record ScanResult(IReadOnlyList<FolderRow> Rows, string? Failure = null,
    string? RootPath = null, DirectoryIdentity? RootIdentity = null, DiskScanDetails? Details = null);

internal static class FolderScanner
{
    internal const int RootEntryLimit = 100_000;
    private const int TraversalDepthLimit = 128;
    internal static int WorkerLimit => Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    internal static ScanResult Scan(string input, CancellationToken token, Action<string>? progress,
        int? maxWorkers = null)
    {
        token.ThrowIfCancellationRequested();
        string path;
        SafeFileHandle? root;
        ScanIssue issue;
        try
        {
            path = LocalDirectory.NormalizePath(input);
            root = LocalDirectory.OpenPath(path, list: true, token, out issue);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return new([], "无法扫描所选目录：" + exception.Message);
        }

        using (root)
        {
            if (root is null)
                return new([], "无法扫描所选目录：" + Describe(issue));

            var topLevel = new List<LocalDirectory.Entry>();
            var rootIdentity = LocalDirectory.GetIdentity(root);
            string? canonicalRoot = LocalHandlePath.GetCanonicalPath(root);
            string scanPath = canonicalRoot ?? path;
            var rootRoute = rootIdentity is { } id ? new ScanDirectoryRoute(scanPath, id, null) : null;
            var builder = new DiskScanBuilder();
            var rootRows = new List<(FolderRow Row, bool Ordinary)>();
            // Sizes, flags and IDs come from one directory enumeration; no file data is opened.
            ScanIssue rootIssue = LocalDirectory.ReadContents(root, topLevel, null, token,
                captureIds: rootIdentity.HasValue, maxEntries: RootEntryLimit,
                metadata: (name, length, attributes, _, _, _, fileIssue, fileId) =>
                {
                    string fileName = name.ToString();
                    bool ordinary = DirectoryContents.IsOrdinaryFile(attributes);
                    DirectoryIdentity? fileIdentity = rootIdentity is { } volume && fileIssue == ScanIssue.None &&
                        fileId != default && ordinary ? new(volume.VolumeSerial, fileId) : null;
                    rootRows.Add((new(fileName, Path.Join(scanPath, fileName),
                        fileIssue == ScanIssue.None ? length : null, fileIssue, fileIdentity, IsDirectory: false), ordinary));
                });

            var branches = new FolderRow[topLevel.Count];
            var clock = Stopwatch.StartNew();
            var reportGate = new object();
            int completed = 0;
            bool firstReport = true;

            void ScanBranch(int index)
            {
                token.ThrowIfCancellationRequested();
                var entry = topLevel[index];
                string fullPath = Path.Join(scanPath, entry.Name);
                void Report()
                {
                    if (progress is null) return;
                    lock (reportGate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!firstReport && clock.ElapsedMilliseconds < 250) return;
                        firstReport = false;
                        clock.Restart();
                        progress($"已完成 {Volatile.Read(ref completed)} / {topLevel.Count}：正在扫描 {entry.Name}");
                    }
                }

                if (entry.Issue != ScanIssue.None)
                {
                    branches[index] = new(entry.Name, fullPath, null, entry.Issue, null);
                }
                else
                {
                    DirectoryIdentity? expected = rootIdentity is { } volume && entry.Id != default
                        ? new(volume.VolumeSerial, entry.Id) : null;
                    var branch = new DiskScanMetrics();
                    var row = ScanChild(root, entry, fullPath, expected, token, Report, verifyTree: true,
                        builder, branch, rootRoute);
                    // A branch is merged only after its name is confirmed on the original root
                    // handle; renamed/replaced branches never contribute to the analytics.
                    row = RevalidateDirectory(root, row);
                    branches[index] = row;
                    if (row.Identity.HasValue) builder.Merge(branch);
                }
                Interlocked.Increment(ref completed);
            }

            int workers = Math.Clamp(maxWorkers ?? WorkerLimit, 1, 6);
            if (workers == 1 || topLevel.Count <= 1)
            {
                for (int i = 0; i < topLevel.Count; ++i) ScanBranch(i);
            }
            else
            {
                // Sharing the root handle is only for relative child opens; workers never
                // enumerate it, and Parallel.For joins them before it can be closed.
                Parallel.For(0, topLevel.Count,
                    new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers }, ScanBranch);
            }

            var rows = new List<FolderRow>(rootRows.Count + topLevel.Count);
            foreach (var (row, ordinary) in rootRows)
            {
                token.ThrowIfCancellationRequested();
                var verifiedFile = RevalidateRootFile(root, row);
                rows.Add(verifiedFile);
                if (ordinary) builder.RootFile(verifiedFile, rootRoute);
            }
            rows.AddRange(branches);

            if (rootIdentity is { } verifiedRoot && !RootStillMatches(path, verifiedRoot, canonicalRoot, token))
            {
                var changed = rootIssue | ScanIssue.Changed;
                return new([], "所选目录的一级条目列表不完整：" + Describe(changed));
            }

            token.ThrowIfCancellationRequested();
            var sorted = Sort(rows);
            token.ThrowIfCancellationRequested();
            string? failure = rootIssue == ScanIssue.None ? null :
                sorted.Length == RootEntryLimit && rootIssue == ScanIssue.IoError
                    ? "所选目录的一级条目列表不完整：已列出 100000 项，未能继续读取。"
                    : "所选目录的一级条目列表不完整：" + Describe(rootIssue);
            return new(sorted, failure, scanPath, rootIdentity, builder.Finish());
        }
    }

    private static FolderRow RevalidateDirectory(SafeFileHandle root, FolderRow row)
    {
        if (row.Identity is not { } identity) return row;
        using var atName = LocalDirectory.OpenChild(root, row.Name, list: false, out var issue);
        if (atName is not null)
            issue = LocalDirectory.GetIdentity(atName) switch
            {
                null => ScanIssue.IdentityUnavailable,
                var atIdentity when atIdentity == identity => ScanIssue.None,
                _ => ScanIssue.Changed
            };
        return issue == ScanIssue.None ? row : row with { Bytes = null, Issues = row.Issues | issue, Identity = null };
    }

    internal static FolderRow[] Sort(IEnumerable<FolderRow> rows) =>
        rows.OrderByDescending(row => row.Bytes)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

    internal static FolderRow RevalidateRootFile(SafeFileHandle root, FolderRow row) =>
        row.Identity is { } expected && !DirectoryContents.VerifyFile(root, row.Name, expected)
            ? row with { Bytes = null, Issues = row.Issues | ScanIssue.IdentityUnavailable, Identity = null }
            : row;

    private static bool RootStillMatches(string path, DirectoryIdentity identity, string? canonicalPath, CancellationToken token)
    {
        try
        {
            using var atPath = LocalDirectory.OpenPath(path, list: false, token, out _);
            return atPath is not null && LocalDirectory.GetIdentity(atPath) == identity &&
                (canonicalPath is null || LocalHandlePath.GetCanonicalPath(atPath) == canonicalPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    internal static FolderRow ScanChild(SafeFileHandle root, LocalDirectory.Entry entry, string path,
        DirectoryIdentity? expected, CancellationToken token, Action report, bool verifyTree = false,
        DiskScanBuilder? builder = null, DiskScanMetrics? metrics = null, ScanDirectoryRoute? parentRoute = null)
    {
        if (verifyTree && expected is null)
            return new(entry.Name, path, null, ScanIssue.IdentityUnavailable, null);

        using var first = LocalDirectory.OpenChild(root, entry.Name, list: true, out var issue);
        if (first is null)
            return new(entry.Name, path, null, issue, null);

        DirectoryIdentity? verified = null;
        if (expected is { } observed && LocalDirectory.GetIdentity(first) is { } opened)
        {
            if (opened != observed)
                return new(entry.Name, path, null, ScanIssue.Changed, null);
            verified = opened;
        }
        else if (verifyTree)
            return new(entry.Name, path, null, ScanIssue.IdentityUnavailable, null);

        var stack = new Stack<Frame>();
        try
        {
            stack.Push(CreateFrame(first, entry.Name, path, verified, 1, parentRoute));
            while (stack.TryPeek(out var frame))
            {
                token.ThrowIfCancellationRequested();
                report();
                if (frame.Children is null)
                {
                    frame.Children = [];
                    frame.EnumerationIssue = LocalDirectory.ReadContents(frame.Handle, frame.Children, AddSize, token,
                        captureIds: verifyTree, metadata: metrics is null && frame.Draft is null ? null : ObserveFile,
                        maxEntries: RootEntryLimit);
                    frame.Issues |= frame.EnumerationIssue;
                }

                if (frame.NextChild == frame.Children.Count)
                {
                    frame.Draft?.Seal(frame.EnumerationIssue);
                    stack.Pop().Handle.Dispose();
                    var row = frame.ToRow();
                    if (!stack.TryPeek(out var parent)) return row;
                    parent.Add(row);
                    continue;
                }

                var child = frame.Children[frame.NextChild++];
                string childPath = Path.Join(frame.Path, child.Name);
                if (child.Issue != ScanIssue.None || frame.Depth >= TraversalDepthLimit)
                {
                    frame.Add(new(child.Name, childPath, null,
                        child.Issue == ScanIssue.None ? ScanIssue.IoError : child.Issue, null));
                    continue;
                }

                if (verifyTree && (child.Id == default || frame.Identity is null))
                {
                    frame.Add(new(child.Name, childPath, null, ScanIssue.IdentityUnavailable, null));
                    continue;
                }

                var handle = LocalDirectory.OpenChild(frame.Handle, child.Name, list: true, out var childIssue);
                if (handle is null)
                {
                    frame.Add(new(child.Name, childPath, null, childIssue, null));
                    continue;
                }

                DirectoryIdentity? childIdentity = null;
                if (verifyTree)
                {
                    var expectedChild = new DirectoryIdentity(frame.Identity!.Value.VolumeSerial, child.Id);
                    childIdentity = LocalDirectory.GetIdentity(handle);
                    if (childIdentity != expectedChild)
                    {
                        handle.Dispose();
                        frame.Add(new(child.Name, childPath, null,
                            childIdentity is null ? ScanIssue.IdentityUnavailable : ScanIssue.Changed, null));
                        continue;
                    }
                }
                stack.Push(CreateFrame(handle, child.Name, childPath, childIdentity, frame.Depth + 1, frame.Route));

                void AddSize(long length, ScanIssue fileIssue)
                {
                    if (fileIssue == ScanIssue.None) frame.Bytes += length;
                    else frame.Issues |= fileIssue;
                }

                void ObserveFile(ReadOnlySpan<char> name, long length, FileAttributes attributes, long creation,
                    long write, long change, ScanIssue fileIssue, FileId fileId)
                {
                    bool ordinary = fileIssue == ScanIssue.None && DirectoryContents.IsOrdinaryFile(attributes);
                    DirectoryIdentity? identity = ordinary && fileId != default && frame.Identity is { } id
                        ? new(id.VolumeSerial, fileId) : null;
                    frame.Draft?.Add(new(name.ToString(), false, fileIssue == ScanIssue.None ? length : null, fileIssue, identity));
                    if (ordinary) metrics?.Add(name, frame.Path, length, frame.Route, identity);
                }
            }
            throw new InvalidOperationException("目录遍历未返回结果。");
        }
        finally
        {
            while (stack.TryPop(out var remaining))
                remaining.Handle.Dispose();
        }

        Frame CreateFrame(SafeFileHandle handle, string name, string fullPath, DirectoryIdentity? identity, int depth,
            ScanDirectoryRoute? parent)
        {
            var route = metrics is not null && identity is { } id && parent is not null
                ? new ScanDirectoryRoute(fullPath, id, parent) : null;
            return new(handle, name, fullPath, identity, depth, route, builder?.Draft(identity, depth));
        }
    }

    private sealed class Frame(SafeFileHandle handle, string name, string path, DirectoryIdentity? identity, int depth,
        ScanDirectoryRoute? route, DiskScanBuilder.CacheDraft? draft)
    {
        internal SafeFileHandle Handle { get; } = handle;
        internal string Path { get; } = path;
        internal DirectoryIdentity? Identity { get; } = identity;
        internal int Depth { get; } = depth;
        internal ScanDirectoryRoute? Route { get; } = route;
        internal DiskScanBuilder.CacheDraft? Draft { get; } = draft;
        internal List<LocalDirectory.Entry>? Children { get; set; }
        internal int NextChild { get; set; }
        internal ScanIssue EnumerationIssue { get; set; }
        internal ScanIssue Issues { get; set; }
        internal decimal Bytes { get; set; }

        internal void Add(FolderRow row)
        {
            Bytes += row.Bytes ?? 0;
            Issues |= row.Issues;
            Draft?.Add(new(row.Name, true, row.Bytes, row.Issues, row.Identity));
        }

        internal FolderRow ToRow() =>
            new(name, Path, Issues == ScanIssue.None || Bytes > 0 ? Bytes : null, Issues, Identity);
    }

    internal static string Describe(ScanIssue issues)
    {
        var descriptions = new List<string>();
        if ((issues & ScanIssue.AccessDenied) != 0) descriptions.Add("无权访问或目录被占用");
        if ((issues & ScanIssue.Disappeared) != 0) descriptions.Add("目录不存在或已移除");
        if ((issues & ScanIssue.SkippedLink) != 0) descriptions.Add("已跳过重解析点（含链接）");
        if ((issues & ScanIssue.Offline) != 0) descriptions.Add("已跳过离线或按需下载项目");
        if ((issues & ScanIssue.IoError) != 0) descriptions.Add("读取目录失败");
        if ((issues & ScanIssue.Changed) != 0) descriptions.Add("目录在扫描期间已更名或被替换");
        if ((issues & ScanIssue.IdentityUnavailable) != 0) descriptions.Add("无法核验目录身份");
        return string.Join("；", descriptions);
    }

}
