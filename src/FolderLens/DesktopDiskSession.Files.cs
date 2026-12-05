using System.Runtime.InteropServices;
using System.Text.Json;

namespace FolderLens;

internal sealed record DiskFileServices(
    IBrowserClipboard Clipboard,
    Action<string> CopyPath,
    Action<ContentsFolder[], BrowserFileItem?, CancellationToken> OpenExplorer,
    Func<ContentsFolder[], BrowserFileItem, nint, CancellationToken, BrowserFileResult> Recycle)
{
    internal static DiskFileServices System { get; } = new(
        new WindowsBrowserClipboard(),
        path => global::System.Windows.Forms.Clipboard.SetText(path, TextDataFormat.UnicodeText),
        (route, selected, token) =>
        {
            if (selected is null)
                Explorer.OpenCurrentFolder(route, token);
            else
                Explorer.SelectFile(route, selected, token);
        },
        BrowserFileOperations.Recycle);
}

internal sealed partial class DesktopDiskSession
{
    private static readonly TimeSpan FileConfirmationLifetime = TimeSpan.FromMinutes(2);
    private readonly DiskFileServices _fileServices;
    private readonly TimeProvider _fileClock;
    private FileSource? _fileSource;
    private FileConfirmation? _fileConfirmation;
    private long _fileView;

    private sealed record FileSource(ContentsFolder[] Route, BrowserClipboardSnapshot Snapshot);
    private sealed record FileConfirmation(string Token, long Issued, string Kind, string ScanId, long View,
        string? RowId, ContentsFolder[] Route, BrowserFileItem Item, FileSource? Source);

    internal void InvalidateFileView()
    {
        lock (_gate)
        {
            ++_fileView;
            _fileConfirmation = null;
            _snapshotDeletion = null;
            _replaceForPage = null;
            _replaceStamp = null;
            if (_active is { ClosedToCancellation: false } work && (work.IsFile || work.IsViewScoped))
                work.Source.Cancel();
        }
    }

    internal async Task<object> ExecuteFilesAsync(string op, JsonElement args, nint owner, CancellationToken token)
    {
        ActiveOperation operation;
        long view;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (_active is not null)
                throw new InvalidOperationException("磁盘操作正在进行，请等待或取消。");
            _active = operation = new(token, isFile: true);
            view = _fileView;
        }

        try
        {
            var input = args.Clone();
            return await RunFileStaAsync(() => DispatchFileAction(op, input, owner, view, operation.Source.Token))
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
                operation.Source.Dispose();
            }
        }
    }

    private static Task<object> RunFileStaAsync(Func<object> work)
    {
        var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                Application.OleRequired();
                result.SetResult(work());
            }
            catch (OperationCanceledException error) { result.SetCanceled(error.CancellationToken); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true, Name = "FolderLens disk file operation" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    private object DispatchFileAction(string op, JsonElement args, nint owner, long view, CancellationToken token)
    {
        CheckFileArguments(op, args);
        token.ThrowIfCancellationRequested();
        var page = RequirePage(args);
        if (op == "files.status")
            return new { scanId = page.Id, canPaste = CurrentFileSource() is not null };

        if (op is "files.commit" or "files.cancel")
        {
            var confirmation = ConsumeFileConfirmation(page, args, view, token);
            if (op == "files.cancel")
                return new { state = "cancelled", message = "已取消，未修改文件。", canPaste = CurrentFileSource() is not null };
            return CommitFileAction(page, confirmation, owner, token);
        }

        lock (_gate)
            _fileConfirmation = null;
        var route = FileRoute(page.Route);
        switch (op)
        {
            case "files.copy":
            case "files.cut":
                var selected = FileItem(RequireRow(page, args));
                bool cut = op == "files.cut";
                BrowserFileOperations.WithDesktopItem(route, selected, token, () =>
                {
                    SealFileAction(page, view, token, changesFiles: false);
                    _fileServices.Clipboard.Put(selected, cut);
                }, verifyTree: true);
                var newClip = _fileServices.Clipboard.Read();
                if (newClip.Sequence == 0 || newClip.IsMove != cut || newClip.Items.Count != 1 || newClip.Items[0] != selected)
                    throw new InvalidOperationException("文件剪贴板未能核验，请重新操作。");
                lock (_gate)
                {
                    if (_disposed || view != _fileView)
                        throw new OperationCanceledException("磁盘文件视图已切换。");
                    _fileSource = new(route, newClip with { Items = Array.AsReadOnly(new[] { selected }) });
                }
                return new { state = "done", message = cut ? "已剪切到剪贴板。" : "已复制到剪贴板。", canPaste = true };
            case "files.copyPath":
                var pathItem = FileItem(RequireRow(page, args));
                BrowserFileOperations.WithDesktopItem(route, pathItem, token, () =>
                {
                    SealFileAction(page, view, token, changesFiles: false);
                    try { _fileServices.CopyPath(pathItem.FullPath); }
                    catch (ExternalException error) { throw new IOException("剪贴板暂不可用，未能复制路径。", error); }
                });
                lock (_gate)
                    _fileSource = null;
                return new { state = "done", message = "已复制路径。", canPaste = false };
            case "files.open":
                return OpenFileExplorer(page, route, args, view, token);
            case "files.recycle":
                var item = FileItem(RequireRow(page, args));
                BrowserFileOperations.WithDesktopItem(route, item, token);
                return OfferFileConfirmation("recycle", page, RequiredText(args, "id"), route, item, null, view, token);
            case "files.paste":
                string? rowId = args.TryGetProperty("id", out _) ? RequiredText(args, "id") : null;
                if (rowId is not null)
                    _ = RequireRow(page, args); // The row is context, never the paste destination.
                var source = CurrentFileSource() ??
                    throw new InvalidOperationException("请在此窗口复制或剪切所选项目后再粘贴；剪贴板内容已变化或不可用。");
                var clipItem = source.Snapshot.Items[0];
                bool crossVolume = BrowserFileOperations.VerifyDesktopPaste(source.Route, route, clipItem, source.Snapshot.IsMove, token);
                return OfferFileConfirmation(crossVolume ? "crossVolumeMove" : "paste", page, rowId, route, clipItem, source, view, token);
            default:
                throw new ArgumentException("没有这个磁盘文件操作。");
        }
    }

    private object OpenFileExplorer(ActivePage page, ContentsFolder[] route, JsonElement args, long view,
        CancellationToken token)
    {
        BrowserFileItem? selected = null;
        switch (RequiredText(args, "target"))
        {
            case "root" when !args.TryGetProperty("id", out _): route = route[..1]; break;
            case "current" when !args.TryGetProperty("id", out _): break;
            case "row":
                var row = FileItem(RequireRow(page, args));
                BrowserFileOperations.WithDesktopItem(route, row, token);
                if (row.IsDirectory == true)
                    route = [..route, new(row.FullPath, row.Identity!.Value)];
                else
                    selected = row;
                break;
            default:
                throw new ArgumentException("资源管理器目标无效。");
        }
        BrowserFileOperations.VerifyDesktopFolder(route, token);
        SealFileAction(page, view, token, changesFiles: false);
        try { _fileServices.OpenExplorer(route, selected, token); }
        catch (ExternalException error)
        { throw new IOException("未能在资源管理器定位该位置。", error); }
        return new { state = "done", message = selected is null ? "已请求在资源管理器打开文件夹。" : "已请求在资源管理器打开所在文件夹并选中文件。",
            canPaste = CurrentFileSource() is not null };
    }

    private static BrowserFileItem FileItem(FolderRow row) =>
        row.Identity is { } identity
            ? new(row.FullPath, row.IsDirectory, identity)
            : throw new InvalidOperationException("此条目身份无法核验。请重新扫描后再操作。");

    private static ContentsFolder[] FileRoute(FolderStep[] route) => Array.ConvertAll(route, step =>
        new ContentsFolder(step.Path, step.Identity ?? throw new InvalidOperationException("当前目录身份无法核验。")));

    private static void CheckFileArguments(string op, JsonElement args)
    {
        string[] allowed = op switch
        {
            "files.status" => ["scanId"],
            "files.copy" or "files.cut" or "files.copyPath" or "files.recycle" or "files.paste" => ["scanId", "id"],
            "files.open" => ["scanId", "target", "id"],
            "files.cancel" or "files.commit" => ["scanId", "token"],
            _ => throw new ArgumentException("没有这个磁盘文件操作。")
        };
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("文件操作参数无效。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name) ||
                property.Value.ValueKind != JsonValueKind.String)
                throw new ArgumentException("文件操作参数无效。请在当前页面操作。");
    }

    private FileSource? CurrentFileSource()
    {
        FileSource? source;
        lock (_gate)
            source = _fileSource;
        if (source is null)
            return null;
        var current = _fileServices.Clipboard.Read();
        var expected = source.Snapshot;
        if (current.Sequence == expected.Sequence && current.IsMove == expected.IsMove &&
            current.Items.Count == 1 && current.Items[0] == expected.Items[0])
            return source;
        lock (_gate)
            if (ReferenceEquals(_fileSource, source))
                _fileSource = null;
        return null;
    }

    private object OfferFileConfirmation(string kind, ActivePage page, string? rowId, ContentsFolder[] route, BrowserFileItem item,
        FileSource? source, long view, CancellationToken token)
    {
        string? destinationPath = source is null ? null : route[^1].Path;
        string message = kind switch
        {
            "recycle" => "将此项目移入 Windows 回收站（可还原、非永久删除）。Windows 无法回收时不会永久删除。",
            "crossVolumeMove" => "将先复制到目标目录并核验，再将源项移入源盘的 Windows 回收站。源盘不会因此立即腾出同等可用空间。",
            _ when source!.Snapshot.IsMove => "将所选项目移动到当前目录。同名项目不会被覆盖。",
            _ => "将所选项目复制到当前目录。同名项目不会被覆盖。"
        };
        bool canPaste = CurrentFileSource() is not null;
        if (source is not null && !canPaste)
            throw new InvalidOperationException("剪贴板已变化，请重新复制或剪切。");
        string ticket = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            ValidateFileView(page, view, token);
            _fileConfirmation = new(ticket, _fileClock.GetTimestamp(), kind, page.Id, view, rowId, route, item, source);
        }
        return new { state = "confirm", token = ticket, kind, sourcePath = item.FullPath, destinationPath, message, canPaste };
    }

    private FileConfirmation ConsumeFileConfirmation(ActivePage page, JsonElement args, long view, CancellationToken token)
    {
        string ticket = RequiredText(args, "token");
        lock (_gate)
        {
            ValidateFileView(page, view, token);
            if (_fileConfirmation is not { } pending || pending.Token != ticket || pending.ScanId != page.Id ||
                pending.View != view)
                throw new InvalidOperationException("确认已过期或使用过，请在当前页面重新操作。");
            _fileConfirmation = null; // Consume before any validation which might fail.
            if (_fileClock.GetElapsedTime(pending.Issued) >= FileConfirmationLifetime ||
                (pending.RowId is { } id && !page.Rows.ContainsKey(id)))
                throw new InvalidOperationException("确认已过期，请在当前页面重新操作。");
            return pending;
        }
    }

    private void ValidateFileView(ActivePage page, long view, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || view != _fileView || !ReferenceEquals(page, _page))
            throw new OperationCanceledException("磁盘文件视图已切换。");
    }

    private void SealFileAction(ActivePage page, long view, CancellationToken token, bool changesFiles)
    {
        lock (_gate)
        {
            ValidateFileView(page, view, token);
            Commit(token);
            if (changesFiles)
            {
                // Even a failed Shell handoff may not be fully observable.
                // Block comparisons or baseline writes until a fresh scan is ready.
                _page = null;
                _replaceForPage = null;
                _replaceStamp = null;
            }
        }
    }

    private object CommitFileAction(ActivePage page, FileConfirmation confirmation, nint owner, CancellationToken token)
    {
        var item = confirmation.Item;
        var route = confirmation.Route;
        var source = confirmation.Source;
        bool crossVolume = confirmation.Kind == "crossVolumeMove";
        if (source is null)
            BrowserFileOperations.WithDesktopItem(route, item, token);
        else
        {
            if (!ReferenceEquals(CurrentFileSource(), source))
                throw new InvalidOperationException("剪贴板已变化，未粘贴。请重新复制或剪切。");
            bool currentCrossVolume = BrowserFileOperations.VerifyDesktopPaste(source.Route, route, item, source.Snapshot.IsMove, token);
            if (crossVolume != currentCrossVolume)
                throw new InvalidOperationException("源和目标磁盘的关系已变化，请重新确认。");
        }

        SealFileAction(page, confirmation.View, token, changesFiles: true);
        BrowserFileResult result;
        try
        {
            result = source is null
                ? _fileServices.Recycle(route, item, owner, token)
                : BrowserFileOperations.PasteVerified(route, source.Snapshot, source.Route, crossVolume,
                    () => ReferenceEquals(CurrentFileSource(), source), token);
        }
        catch (Exception error) when (ExpectedFileFailure(error))
        {
            result = new(0, 1, "无法确认文件操作已完成：" + error.Message);
        }

        string message = result.Message;
        bool completed = result.Succeeded == 1 && result.Skipped == 0;
        if (completed && crossVolume)
            message += "。源盘不会因此立即腾出同等可用空间。";
        if (completed && source?.Snapshot.IsMove == true)
        {
            lock (_gate)
                _fileSource = null;
            try { _fileServices.Clipboard.FinishMove(source.Snapshot); }
            catch (Exception error) when (ExpectedFileFailure(error))
            { message += " · 无法更新原剪贴板。"; }
        }

        DiskPage? next = null;
        try
        {
            lock (_gate)
                if (_disposed || _fileView != confirmation.View)
                    throw new OperationCanceledException("磁盘文件视图已切换。");
            using var pinned = OpenRoute(page.Route, list: false, token);
            var latest = FolderScanner.Scan(page.Route[0].Path, token, progress: null);
            if (latest.RootPath is null || latest.RootIdentity != page.Route[0].Identity)
                throw new IOException("扫描根目录已变化，原有数据未保留。");
            next = Navigate(latest, page.Route, _ => { }, token, confirmation.View);
        }
        catch (Exception error) when (ExpectedFileFailure(error))
        { message += " · 列表未能刷新，请重新扫描。"; }

        bool canPaste;
        try { canPaste = CurrentFileSource() is not null; }
        catch (Exception error) when (ExpectedFileFailure(error)) { canPaste = false; }
        return new { state = completed ? "done" : "notCompleted", message, canPaste, page = next, refreshRequired = next is null };
    }

    private static bool ExpectedFileFailure(Exception error) => error is
        IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException
        or ExternalException or OperationCanceledException;
}
