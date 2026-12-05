using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    internal enum CrossVolumeStage { StageCopied, BeforePublish, BeforeRecycle, BeforeRestorePermissions, BeforeHandoff }

    internal static void VerifyClipboardSource(ContentsFolder[] parent, BrowserFileItem item, CancellationToken token)
    {
        if (item.Identity is null || item.IsDirectory is null)
            throw new IOException("无法验证此行的文件系统标识；请刷新目录后重试。");
        string path = CheckedPath(item.FullPath, source: true);
        using var folder = FolderPin.Open(ParentOf(path), parent, token);
        using var opened = OpenSource(folder, path, item, SourceAccess.Check, token);
        CheckTree(opened, path, Inspect(opened, path), token);
    }

    internal static BrowserFileResult Paste(ContentsFolder[] destination, BrowserClipboardSnapshot clip,
        nint owner, CancellationToken token) => Paste(destination, clip, owner, token, null);

    internal static BrowserFileResult Paste(ContentsFolder[] destination, BrowserClipboardSnapshot clip,
        nint owner, CancellationToken token, Action<CrossVolumeStage, string, string>? crossVolumeProbe) =>
        PasteCore(destination, clip, token, crossVolumeProbe, null);

    internal static BrowserFileResult PasteVerified(ContentsFolder[] destination, BrowserClipboardSnapshot clip,
        ContentsFolder[] source, bool confirmedCrossVolume, Func<bool> clipboardStillCurrent, CancellationToken token) =>
        PasteCore(destination, clip, token, null, new(source, confirmedCrossVolume, clipboardStillCurrent));

    private sealed record PasteAuthority(ContentsFolder[] Source, bool CrossVolume, Func<bool> ClipboardStillCurrent);

    private static BrowserFileResult PasteCore(ContentsFolder[] destination, BrowserClipboardSnapshot clip,
        CancellationToken token, Action<CrossVolumeStage, string, string>? crossVolumeProbe, PasteAuthority? authority)
    {
        string action = clip.IsMove ? "移动" : "复制";
        if (clip.Items.Count == 0)
            return new(0, 0, "剪贴板里没有可以粘贴的本机文件或文件夹。");
        if (authority is not null && (clip.Items.Count != 1 || clip.Items[0] is { Identity: null } or { IsDirectory: null }))
            throw new ArgumentException("只能粘贴当前窗口已核验的剪贴板项目。");

        var messages = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int succeeded = 0;
        try
        {
            using var target = FolderPin.Open(CheckedPath(RoutePath(destination), source: false, allowRoot: true), destination, token);
            var sources = new List<(BrowserFileItem Item, string Path, string Label)>();
            // The Windows drop list contains only pathnames. Capture all external
            // identities before making any changes, not after processing earlier
            // selections that might have moved a containing directory.
            foreach (var item in clip.Items)
            {
                token.ThrowIfCancellationRequested();
                string label = Path.GetFileName(item.FullPath.Replace('/', '\\'));
                try
                {
                    string path = CheckedPath(item.FullPath, source: true);
                    if (!seenPaths.Add(path))
                        throw new IOException("剪贴板中重复出现，未再次处理。");
                    if (ContainsPath(path, target.Path))
                        throw new IOException("不能把文件夹粘贴到自身或其下级目录。");
                    _ = CheckedPath(Path.Join(target.Path, label), source: false);
                    if (item.Identity is null || item.IsDirectory is null)
                    {
                        using var parent = FolderPin.Open(ParentOf(path), null, token);
                        using var initial = OpenSource(parent, path, item, SourceAccess.Check, token);
                        var found = Inspect(initial, path);
                        sources.Add((item with { Identity = found.Identity, IsDirectory = found.IsDirectory }, path, label));
                    }
                    else
                    {
                        sources.Add((item, path, label));
                    }
                }
                catch (Exception error) when (IsFileFailure(error))
                {
                    messages.Add(label + "：" + error.Message);
                }
            }

            var done = new List<string>();
            foreach (var (item, path, label) in sources)
            {
                if (token.IsCancellationRequested)
                {
                    messages.Add("操作已取消；未开始的项目没有改动。");
                    break;
                }
                try
                {
                    using var source = FolderPin.Open(ParentOf(path), authority?.Source, token);
                    bool crossVolume = clip.IsMove && DifferentVolumes(source, target);
                    if (authority is not null && authority.CrossVolume != crossVolume)
                        throw new IOException("源和目标磁盘的关系已变化，请重新确认。");
                    using var opened = OpenSource(source, path, item,
                        clip.IsMove && !crossVolume ? SourceAccess.Move : SourceAccess.Copy, token);
                    var info = Inspect(opened, path);
                    Action? checkAuthority = authority is null ? null : () =>
                    {
                        if (!authority.ClipboardStillCurrent())
                            throw new IOException("剪贴板已变化，未粘贴。请重新复制或剪切。");
                    };
                    checkAuthority?.Invoke();

                    if (clip.IsMove)
                    {
                        if (source.Identity == target.Identity)
                            throw new IOException("源和目标是同一个目录，原件没有移动。");
                        if (crossVolume)
                        {
                            MoveCrossVolume(source, target, opened, path, info, label, token, crossVolumeProbe, checkAuthority);
                            done.Add(label + "：已移动，原件在 Windows 回收站");
                        }
                        else
                        {
                            CheckTree(opened, path, info, token);
                            token.ThrowIfCancellationRequested();
                            checkAuthority?.Invoke();
                            Rename(opened, target.Handle, label);
                            done.Add(label + "：已移动");
                        }
                    }
                    else
                    {
                        string destinationName = Copy(opened, path, info, target, label,
                            source.Identity == target.Identity, token, checkAuthority);
                        done.Add(label + (string.Equals(destinationName, label, StringComparison.Ordinal)
                            ? "：已复制" : "：已另存为 " + destinationName));
                    }
                    succeeded++;
                }
                catch (OperationCanceledException)
                {
                    messages.Add(label + "：操作已取消；未开始的项目没有改动。");
                    break;
                }
                catch (Exception error) when (IsFileFailure(error))
                {
                    messages.Add(label + "：" + error.Message);
                }
            }
            messages.AddRange(done);
        }
        catch (OperationCanceledException)
        {
            messages.Add("操作已取消；未开始的项目没有改动。");
        }
        catch (Exception error) when (IsFileFailure(error))
        {
            messages.Add("未能打开粘贴目标：" + error.Message);
        }

        int skipped = clip.Items.Count - succeeded;
        return new(succeeded, skipped, Summary(action, succeeded, skipped, messages));
    }

    private static bool DifferentVolumes(FolderPin one, FolderPin other) =>
        one.Identity.VolumeSerial != other.Identity.VolumeSerial ||
        !string.Equals(Path.GetPathRoot(one.Path), Path.GetPathRoot(other.Path), StringComparison.OrdinalIgnoreCase);

    internal static BrowserFileResult Recycle(ContentsFolder[] parent, BrowserFileItem item, nint owner,
        CancellationToken token)
    {
        try
        {
            if (item.Identity is null || item.IsDirectory is null)
                throw new IOException("无法验证此行的文件系统标识；请刷新目录后重试。");
            string path = CheckedPath(item.FullPath, source: true);
            using var folder = FolderPin.Open(ParentOf(path), parent, token);
            using var opened = OpenSource(folder, path, item, SourceAccess.Check, token);
            var info = Inspect(opened, path);
            CheckTree(opened, path, info, token);
            RecycleInShell(folder, path, opened, info, token);
            return new(1, 0, "已移到 Windows 回收站，可在回收站中选择还原。");
        }
        catch (OperationCanceledException)
        {
            return new(0, 1, "已取消，未请求移到回收站。");
        }
        catch (Exception error) when (IsFileFailure(error))
        {
            return new(0, 1, "未能确认移到回收站：" + error.Message + " 没有尝试永久删除。");
        }
    }

    private static bool IsFileFailure(Exception error) =>
        error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException
            or Win32Exception or COMException;

    private static string Summary(string action, int succeeded, int skipped, List<string> messages)
    {
        // Keep the status bounded even for an Explorer multi-selection of thousands of paths.
        const int visible = 12;
        string result = $"{action}完成 {succeeded} 项，未完成 {skipped} 项。";
        if (messages.Count > 0)
            result += Environment.NewLine + string.Join(Environment.NewLine, messages.Take(visible));
        if (messages.Count > visible)
            result += Environment.NewLine + $"另有 {messages.Count - visible} 项细节未显示。";
        return result;
    }
}
