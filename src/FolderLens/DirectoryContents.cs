using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record ContentRow(string Name, string FullPath, bool IsDirectory, decimal? Bytes,
    ScanIssue Issues, DirectoryIdentity? Identity)
{
    internal string SizeText => Bytes switch
    {
        null => "未知",
        { } bytes when Issues != ScanIssue.None => "至少 " + FolderRow.FormatBytes(bytes),
        { } bytes => FolderRow.FormatBytes(bytes)
    };

    internal string StatusText => Issues == ScanIssue.None
        ? "完整"
        : (IsDirectory ? "统计不完整 · " : "") + FolderScanner.Describe(Issues);
}

internal sealed record ContentsResult(IReadOnlyList<ContentRow> Rows, string? Failure = null);

internal static class DirectoryContents
{
    internal static ContentsResult Read(string path, DirectoryIdentity expected, CancellationToken token,
        Action<string>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            path = LocalDirectory.NormalizePath(path);
            using var directory = LocalDirectory.OpenPath(path, list: true, token, out var issue);
            token.ThrowIfCancellationRequested();
            if (directory is null)
                return Failed(issue);
            var identityIssue = CheckIdentity(directory, expected);
            if (identityIssue != ScanIssue.None)
                return Failed(identityIssue);

            var rows = new List<ContentRow>();
            var children = new List<LocalDirectory.Entry>();
            ScanIssue enumerationIssue = LocalDirectory.ReadContents(directory, children, null, token,
                captureIds: true, metadata: (name, length, attributes, _, _, _, fileIssue, fileId) =>
                {
                    string fileName = name.ToString();
                    DirectoryIdentity? fileIdentity = fileIssue == ScanIssue.None && fileId != default &&
                        IsOrdinaryFile(attributes) ? new(expected.VolumeSerial, fileId) : null;
                    rows.Add(new(fileName, Path.Join(path, fileName), false,
                        fileIssue == ScanIssue.None ? length : null, fileIssue, fileIdentity));
                });
            progress?.Invoke("已读取当前目录，正在统计直属子目录的大小…");
            var clock = Stopwatch.StartNew();

            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                string childPath = Path.Join(path, child.Name);
                if (child.Issue != ScanIssue.None)
                {
                    rows.Add(new(child.Name, childPath, true, null, child.Issue, null));
                    continue;
                }

                DirectoryIdentity? observed = child.Id == default ? null : new(expected.VolumeSerial, child.Id);
                var calculated = FolderScanner.ScanChild(directory, child, childPath, observed, token, Report, verifyTree: true);
                rows.Add(new(calculated.Name, calculated.FullPath, true,
                    calculated.Bytes, calculated.Issues, calculated.Identity));

                void Report()
                {
                    if (progress is not null && clock.ElapsedMilliseconds >= 250)
                    {
                        progress($"正在统计：{child.Name}");
                        clock.Restart();
                    }
                }
            }

            // Treat sizes/actions from a renamed, replaced or newly inaccessible
            // child as unknown; never reopen it by traversing an untrusted path.
            for (int i = 0; i < rows.Count; ++i)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                if (row.Identity is not { } observed)
                    continue;
                if (!row.IsDirectory)
                {
                    // Preserve the enumerated logical size; mark the row non-actionable if
                    // the ordinary file at this name can no longer be verified.
                    if (!VerifyFile(directory, row.Name, observed))
                        rows[i] = row with { Identity = null };
                    continue;
                }
                using var childAtName = LocalDirectory.OpenChild(directory, row.Name, list: true, out var childIssue);
                if (childAtName is not null)
                    childIssue = CheckIdentity(childAtName, observed);
                if (childIssue != ScanIssue.None)
                    rows[i] = row with { Bytes = null, Issues = row.Issues | childIssue, Identity = null };
            }

            var sorted = rows.OrderByDescending(row => row.Bytes)
                .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

            // The original handle was safe even if an ancestor moved, but those
            // names must not be published under a path that now identifies something else.
            using var atPath = LocalDirectory.OpenPath(path, list: true, token, out issue);
            token.ThrowIfCancellationRequested();
            if (atPath is null)
                return Failed(issue);
            var finalIssue = CheckIdentity(atPath, expected);
            if (finalIssue != ScanIssue.None)
                return Failed(finalIssue);
            token.ThrowIfCancellationRequested();
            return new(sorted, enumerationIssue == ScanIssue.None
                ? null : "当前目录的条目列表不完整：" + FolderScanner.Describe(enumerationIssue));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException
            or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return new([], "无法读取所选目录：" + exception.Message);
        }
    }

    private static ScanIssue CheckIdentity(SafeFileHandle handle, DirectoryIdentity expected) =>
        LocalDirectory.GetIdentity(handle) switch
        {
            null => ScanIssue.IdentityUnavailable,
            var actual when actual == expected => ScanIssue.None,
            _ => ScanIssue.Changed
        };

    internal static bool VerifyFile(SafeFileHandle directory, string name, DirectoryIdentity expected)
    {
        const uint shareAll = 1 | 2 | 4, openExisting = 1, nonDirectoryFile = 0x40;
        using var file = LocalDirectory.OpenRelative(directory, name, LocalDirectory.FileReadAttributes,
            shareAll, openExisting, nonDirectoryFile, out _, refuseReparse: true);
        if (file is null || LocalDirectory.GetIdentity(file) != expected)
            return false;
        try { return IsOrdinaryFile(File.GetAttributes(file)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool IsOrdinaryFile(FileAttributes attributes)
    {
        const FileAttributes cloudOrRecall = (FileAttributes)(0x40000 | 0x80000 | 0x100000 | 0x400000);
        return (attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.Offline |
            FileAttributes.ReparsePoint | cloudOrRecall)) == 0;
    }

    private static ContentsResult Failed(ScanIssue issue) =>
        new([], "无法读取所选目录：" + FolderScanner.Describe(issue));
}
