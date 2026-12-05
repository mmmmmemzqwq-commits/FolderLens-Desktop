using System.Globalization;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopDiskSession : IDisposable
{
    private readonly object _gate = new();
    private readonly string? _baselinePath;
    private ActiveOperation? _active;
    private bool _disposed;
    private ActivePage? _page;
    private string? _replaceForPage, _replaceStamp;
    private long _replaceView;
    private ScanBaselineStore? _baseline;

    internal DesktopDiskSession(string? baselinePath = null, DiskFileServices? fileServices = null,
        TimeProvider? fileClock = null)
    {
        _baselinePath = baselinePath;
        _fileServices = fileServices ?? DiskFileServices.System;
        _fileClock = fileClock ?? TimeProvider.System;
    }

    internal async Task<object> ExecuteAsync(string op, JsonElement args, Action<string> progress, CancellationToken token)
    {
        if (op == "disk.info")
        {
            if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any())
                throw new ArgumentException("磁盘概况不接受参数。");
            lock (_gate) ObjectDisposedException.ThrowIf(_disposed, this);
            // A retained scan can be running when the disk view is re-entered.
            // This read-only lookup must neither replace nor block that scan lane.
            return await Task.Run(() => ReadDiskInfo(token), token).ConfigureAwait(false);
        }
        ActiveOperation operation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (_active is not null)
                throw new InvalidOperationException("磁盘操作正在进行，请等待或取消。");
            if (op is "disk.scan" or "disk.root" or "disk.up" or "disk.enter" or "disk.locate" or "disk.refresh" or "disk.locateTop")
            {
                _fileConfirmation = null;
                _snapshotDeletion = null;
            }
            _active = operation = new(token) { ViewAtStart=_fileView, IsViewScoped=IsP1Operation(op) };
        }

        try
        {
            var input = args.Clone();
            return await Task.Run(() => Execute(op, input, progress, operation.Source.Token), operation.Source.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                // If cancellation was acknowledged first, do not publish a
                // worker error from the superseded operation.
                if (!operation.ClosedToCancellation)
                {
                    operation.Source.Token.ThrowIfCancellationRequested();
                    operation.ClosedToCancellation = true;
                }
            }
            throw;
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

    // The host identifies the exact pending request by its unique caller token.
    // Reaching the commit point makes a cancellation acknowledgement too late.
    internal bool TryCancelActive(CancellationToken owner)
    {
        lock (_gate)
        {
            if (!owner.CanBeCanceled || _active is not { ClosedToCancellation: false } operation ||
                operation.Owner != owner || operation.Source.IsCancellationRequested)
                return false;
            operation.Source.Cancel();
            return true;
        }
    }

    private void Commit(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            _active!.ClosedToCancellation = true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _diagnostic = null;
            _diagnosticRoot = null;
            _fileConfirmation = null;
            _snapshotDeletion = null;
            _fileSource = null;
            if (_active is { ClosedToCancellation: false } operation)
                operation.Source.Cancel();
        }
    }

    private object Execute(string op, JsonElement args, Action<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("磁盘操作参数无效。");
        if (IsP1Operation(op)) CheckP1Arguments(op, args);
        switch (op)
        {
            case "disk.scan":
                return Scan(RequiredText(args, "path"), progress, token);
            case "disk.root":
                var overviewPage = RequirePage(args);
                return Navigate(overviewPage.Root, overviewPage.Route[..1], progress, token);
            case "disk.up":
                var upPage = RequirePage(args);
                var parent = upPage.Route.Length > 1 ? upPage.Route[..^1] : upPage.Route;
                return Navigate(upPage.Root, parent, progress, token);
            case "disk.enter":
                var enterPage = RequirePage(args);
                var folder = RequireRow(enterPage, args);
                if (!folder.IsDirectory || folder.Identity is not { } identity)
                    throw new InvalidOperationException("此条目无法核验为可浏览的文件夹。");
                return Navigate(enterPage.Root, [.. enterPage.Route, new(folder.FullPath, identity)], progress, token);
            case "disk.locate":
                var locatePage = RequirePage(args);
                return Locate(locatePage, RequireRow(locatePage, args), progress, token);
            case "disk.refresh":
                return Refresh(RequirePage(args), progress, token);
            case "disk.analysis":
                return Analysis(RequirePage(args), args.TryGetProperty("category", out var category) ? category.GetString() : null, token);
            case "disk.locateTop":
                return LocateTop(RequirePage(args), RequiredText(args, "id"), progress, token);
            case "disk.snapshots.list":
            case "disk.snapshots.save":
            case "disk.snapshots.compare":
            case "disk.snapshots.prepareDelete":
            case "disk.snapshots.delete":
                return HandleSnapshots(op, RequirePage(args), args, token);
            case "disk.remember":
                return Remember(RequirePage(args), RequiredBoolean(args, "replace"), token);
            case "disk.compare":
                return Compare(RequirePage(args), token);
            default:
                throw new ArgumentException("未知的磁盘操作。");
        }
    }

    private ActivePage RequirePage(JsonElement args)
    {
        string scanId = RequiredText(args, "scanId");
        return _page is { } page && page.Id == scanId
            ? page : throw new InvalidOperationException("扫描页面已过期。请在当前页面重新操作。");
    }

    private static FolderRow RequireRow(ActivePage page, JsonElement args) =>
        page.Rows.TryGetValue(RequiredText(args, "id"), out var row)
            ? row : throw new InvalidOperationException("条目已过期。请在当前页面重新选择。");

    private object Remember(ActivePage page, bool replace, CancellationToken token)
    {
        string? stamp=null;
        lock (_gate)
        {
            if (_active?.ViewAtStart!=_fileView) throw new OperationCanceledException();
            if (replace)
            {
                if (_replaceForPage!=page.Id || _replaceStamp is null || _replaceView!=_fileView)
                    throw new InvalidOperationException("请先在当前扫描页面确认替换占用记录。");
                stamp=_replaceStamp;
            }
            _replaceForPage=null; _replaceStamp=null;
        }
        using var verify = OpenRoute(page.Route[..1], list: false, token);
        Commit(token);
        BaselineHeader? saved;
        if (replace) saved=Baseline.ReplaceObserved(page.Root, stamp!, token);
        else if (!Baseline.TrySaveNew(page.Root, token, out saved))
        {
            var prior=Baseline.ObserveExisting(token);
            lock(_gate)
            {
                if (_active?.ViewAtStart!=_fileView) throw new OperationCanceledException();
                _replaceForPage=page.Id; _replaceStamp=prior.Stamp; _replaceView=_fileView;
            }
            string text=prior.Header is null ? "旧记录的目录或时间无法读取。确认后会用本次扫描替换它。" :
                "只保留一份记录，替换会覆盖旧记录。";
            return new { state="replaceRequired", message=text, baseline=Header(prior.Header) };
        }

        string message = page.Root.Failure is not null ? "已记住本次占用 · 清单不完整" :
            page.Root.Rows.Any(row => row.Issues != ScanIssue.None) ? "已记住本次占用 · 有项目统计不完整" : "已记住本次占用";
        return new { state = "saved", message, baseline=Header(saved) };
    }

    private object Compare(ActivePage page, CancellationToken token, string? snapshotId = null)
    {
        using var verify = OpenRoute(page.Route[..1], list: false, token);
        var result = snapshotId is null ? Baseline.Compare(page.Root, token) : Baseline.CompareHistory(page.Root, snapshotId, token);
        var rows = new CompareRow[result.Rows.Count];
        for (int i = 0; i < rows.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var row = result.Rows[i];
            rows[i] = new(row.Name, row.Kind, ExactBytes(row.Before ?? row.BeforeLower), ExactBytes(row.After ?? row.AfterLower),
                ExactBytes(row.Delta), row.State, row.EntryName is null ? null : Path.Join(page.Root.RootPath!,row.EntryName),
                row.BeforeQuality, row.AfterQuality, row.State.Contains("替换") ? "同名条目身份或类型不同，不相减。" :
                row.BeforeLower.HasValue || row.AfterLower.HasValue ? "至少一侧只有已读字节的下限，不能计算精确变化。" :
                row.State=="不在清单" ? "上次记录的路径，本次扫描未见该条目。" :
                row.State.Contains("未知") ? "清单、身份或大小信息不足，不能得出精确差值。" : "");
        }
        lock (_gate)
        {
            Commit(token);
            if (result.State == "ready")
                AttachDiagnosticGrowth(page.Root, result.Rows);
        }
        if (snapshotId is not null)
            return new { snapshotId, state=result.State, baseline=Header(result.Baseline), message = result.Summary ?? result.Message, rows };
        return new { state=result.State, baseline=Header(result.Baseline), message = result.Summary ?? result.Message, rows };
    }

    private static object? Header(BaselineHeader? value) => value is null ? null : new { path=value.Path, savedAt=value.SavedAt.ToString("O",CultureInfo.InvariantCulture) };
    private ScanBaselineStore Baseline => _baseline ??= new ScanBaselineStore(_baselinePath);

    private static string RequiredText(JsonElement args, string name)
    {
        if (args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
            return text;
        throw new ArgumentException($"磁盘操作需要有效的 {name} 参数。");
    }

    private static bool RequiredBoolean(JsonElement args, string name)
    {
        if (args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.False or JsonValueKind.True)
            return value.GetBoolean();
        throw new ArgumentException($"磁盘操作需要有效的 {name} 参数。");
    }

    private static string? ExactBytes(decimal? bytes) => bytes?.ToString("0", CultureInfo.InvariantCulture);

    private static (string? Free, string? Total) VolumeCapacity(string? path)
    {
        try
        {
            if (path is null || Path.GetPathRoot(path) is not { } volume)
                return (null, null);
            var drive = new DriveInfo(volume);
            return (ExactBytes(drive.AvailableFreeSpace), ExactBytes(drive.TotalSize));
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private sealed record CompareRow(string name, string kind, string? before, string? after, string? delta, string state, string? path, string? beforeQuality, string? afterQuality, string note);
    private sealed record FolderStep(string Path, DirectoryIdentity? Identity);
    private sealed record ActivePage(string Id, ScanResult Root, FolderStep[] Route, Dictionary<string, FolderRow> Rows);
    private sealed class ActiveOperation(CancellationToken owner, bool isFile = false)
    {
        internal long ViewAtStart { get; init; }
        internal CancellationToken Owner { get; } = owner;
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(owner);
        internal bool ClosedToCancellation { get; set; }
        internal bool IsFile { get; } = isFile;
        internal bool IsViewScoped { get; init; }
    }
}
