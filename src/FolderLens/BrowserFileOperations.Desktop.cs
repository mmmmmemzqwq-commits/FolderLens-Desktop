namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private static readonly Lazy<string[]> DesktopProgramPaths = new(FindDesktopProgramPaths);

    private static string[] FindDesktopProgramPaths()
    {
        var appDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        string path = Path.TrimEndingDirectorySeparator(appDirectory.FullName);
        var paths = new List<string> { path };
        // Development and packaged builds share the same rule: protect the app
        // directory, and (if present) the containing FolderLens source checkout.
        for (var ancestor = appDirectory; ancestor is not null; ancestor = ancestor.Parent)
            if (File.Exists(Path.Join(ancestor.FullName, "src", "FolderLens", "FolderLens.csproj")) &&
                File.Exists(Path.Join(ancestor.FullName, "web", "CODEX_HANDOFF.md")))
            {
                paths.Add(Path.TrimEndingDirectorySeparator(ancestor.FullName));
                break;
            }
        return paths.ToArray();
    }

    private static string DesktopPath(string path, bool source, bool allowRoot = false)
    {
        path = CheckedPath(path, source, allowRoot);
        if (DesktopProgramPaths.Value.Any(protectedPath =>
                ContainsPath(protectedPath, path) || (source && ContainsPath(path, protectedPath))))
            throw new IOException("不支持操作 FolderLens 程序、项目或包含这些文件的位置。");
        return path;
    }

    internal static void VerifyDesktopFolder(ContentsFolder[] route, CancellationToken token)
    {
        using var folder = FolderPin.Open(DesktopPath(RoutePath(route), source: false, allowRoot: true), route, token);
    }

    internal static void WithDesktopItem(ContentsFolder[] route, BrowserFileItem item, CancellationToken token,
        Action? onVerified = null, bool verifyTree = false)
    {
        if (item is { Identity: null } or { IsDirectory: null })
            throw new IOException("此条目的文件系统身份无法核验。");
        string path = DesktopPath(item.FullPath, source: true);
        using var parent = FolderPin.Open(ParentOf(path), route, token);
        using var opened = OpenSource(parent, path, item, SourceAccess.Check, token);
        if (verifyTree)
            CheckTree(opened, path, Inspect(opened, path), token);
        token.ThrowIfCancellationRequested();
        onVerified?.Invoke();
    }

    internal static bool VerifyDesktopPaste(ContentsFolder[] source, ContentsFolder[] destination,
        BrowserFileItem item, bool move, CancellationToken token)
    {
        if (item is { Identity: null } or { IsDirectory: null })
            throw new IOException("剪贴板项目的文件系统身份无法核验。");
        string sourcePath = DesktopPath(item.FullPath, source: true);
        string folderPath = DesktopPath(RoutePath(destination), source: false, allowRoot: true);
        if (ContainsPath(sourcePath, folderPath))
            throw new IOException("不能把文件夹粘贴到自身或其下级目录。");
        _ = DesktopPath(Path.Join(folderPath, Path.GetFileName(sourcePath)), source: false);
        using var parent = FolderPin.Open(ParentOf(sourcePath), source, token);
        using var target = FolderPin.Open(folderPath, destination, token);
        if (move && parent.Identity == target.Identity)
            throw new IOException("源和目标是同一个目录，原件没有移动。");
        using var opened = OpenSource(parent, sourcePath, item, SourceAccess.Check, token);
        return move && DifferentVolumes(parent, target);
    }
}
