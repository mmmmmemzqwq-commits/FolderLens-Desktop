using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    internal static CleanupDownloadScan ListDownloads(string path, long olderThan, int maxRows, CancellationToken token)
    {
        path = DesktopPath(path, source: false);
        using var folder = FolderPin.Open(path, null, token);
        var route = new ContentsFolder(path, folder.Identity);
        var selected = new List<CleanupDownloadFile>();
        bool partial = false;
        var issue = LocalDirectory.ReadContents(folder.Handle, null, null, token,
            captureIds: true, maxEntries: 10_000, metadata: (name, size, attributes, _, modified, changed, fileIssue, id) =>
            {
                if (modified <= 0 || modified >= olderThan || !DesktopCleanupActions.IsInstallerName(name.ToString())) return;
                if (fileIssue != ScanIssue.None || (attributes & UnsafeAttributes) != 0 || id == default)
                { partial = true; return; }
                if (selected.Count == maxRows) { partial = true; return; }
                string full = Path.Join(path, name.ToString());
                try
                {
                    string safe = DesktopPath(full, source: true);
                    var expected = new CleanupDownloadFile(route, new(safe, false, new DirectoryIdentity(folder.Identity.VolumeSerial, id)),
                        size, modified, changed);
                    using var opened = OpenSource(folder, safe, expected.Item, SourceAccess.Check, token);
                    MatchDownload(opened, safe, expected, olderThan);
                    selected.Add(expected);
                }
                catch (Exception error) when (IsFileFailure(error)) { partial = true; }
            });
        token.ThrowIfCancellationRequested();
        RequirePath(folder.Handle, path);
        return new([.. selected], partial || issue != ScanIssue.None);
    }

    internal static string RecycleDownload(CleanupDownloadFile expected, long olderThan, CancellationToken token,
        Action checkAuthority, out bool started, Action<string>? fixture = null)
    {
        started = false;
        bool handingOff = false;
        string path = DesktopPath(expected.Item.FullPath, source: true);
        if (!DesktopCleanupActions.IsInstallerName(Path.GetFileName(path)))
            throw new IOException("项目已不在安装包规则范围内。");
        using var folder = FolderPin.Open(ParentOf(path), [expected.Parent], token);
        using var opened = OpenSource(folder, path, expected.Item, SourceAccess.Check, token);
        ItemInfo info = MatchDownload(opened, path, expected, olderThan);
        try
        {
            void BeforeHandoff()
            {
                checkAuthority();
                handingOff = true;
            }
            if (fixture is null) RecycleInShell(folder, path, opened, info, token, BeforeHandoff);
            else { BeforeHandoff(); fixture(path); }
            return "已移入 Windows 回收站，可以还原。";
        }
        finally { started = handingOff; }
    }

    private static ItemInfo MatchDownload(SafeFileHandle handle, string path,
        CleanupDownloadFile expected, long olderThan)
    {
        ItemInfo info = Inspect(handle, path);
        if (info.IsDirectory || info.Identity != expected.Item.Identity || info.Basic.LastWriteTime != expected.LastWrite ||
            info.Basic.ChangeTime != expected.ChangeTime || info.Basic.LastWriteTime >= olderThan ||
            !GetStandard(handle, 1, out var standard, 24) || standard.EndOfFile != expected.Bytes)
            throw new IOException("文件在最近修改、移动或被替换；请重新扫描。");
        return info;
    }
}
