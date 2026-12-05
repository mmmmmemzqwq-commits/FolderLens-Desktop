using System.Globalization;

namespace FolderLens;

internal sealed partial class DesktopNetworkSession
{
    private const string FolderUnavailable = "无法核实程序所在文件夹：进程可能已退出，路径不受支持或当前权限不足。";

    private async Task<object> RowActionAsync(string op, Request request, CancellationToken token)
    {
        string viewId = request.ViewId, id = request.Id!;
        Work work;
        RowTarget target;
        AppNetworkRow row;
        ContentsFolder? approval;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            View view = RequireView(viewId);
            if (!view.Rows.TryGetValue(id, out target!)) throw new InvalidOperationException("这条进程记录已失效，请重新选择。");
            row = target.Row;
            approval = target.VerifiedFolder;
            if (op == "network.openFolder")
            {
                if (approval is null) throw new InvalidOperationException("请先核实程序所在文件夹。");
                if (target.Opening) throw new InvalidOperationException("正在打开程序所在文件夹。");
                target.Opening = true;
            }
            work = Begin(view, token);
        }

        try
        {
            switch (op)
            {
                case "network.inspect":
                    ContentsFolder? folder = await Task.Run(() => TryVerifyFolder(row, work.Token), work.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        RequireLive(work, target);
                        target.VerifiedFolder = folder;
                        return new { viewId, id, canOpen = folder.HasValue, message = folder.HasValue ? "" : FolderUnavailable };
                    }
                case "network.openFolder":
                    var openResult = await Task.Run(() =>
                    {
                        ContentsFolder? refreshed = TryVerifyFolder(row, work.Token);
                        lock (_gate)
                        {
                            RequireLive(work, target);
                            if (refreshed is null || approval is null || target.VerifiedFolder != approval ||
                                !string.Equals(refreshed.Value.Path, approval.Value.Path, StringComparison.OrdinalIgnoreCase) ||
                                refreshed.Value.Identity != approval.Value.Identity)
                            {
                                target.VerifiedFolder = null;
                                return new { viewId, id, opened = false, message = FolderUnavailable };
                            }
                        }
                        try
                        {
                            _openFolder(refreshed.Value, work.Token);
                            return new { viewId, id, opened = true, message = "已打开程序所在文件夹。" };
                        }
                        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                        {
                            lock (_gate) target.VerifiedFolder = null;
                            return new { viewId, id, opened = false, message = "未能打开程序所在文件夹，请重新选择该进程。" };
                        }
                    }, work.Token).ConfigureAwait(false);
                    lock (_gate) RequireLive(work, target);
                    return openResult;
                default:
                    string field = request.Field!;
                    string label = field switch { "name" => "名称", "pid" => " PID", _ => "本行摘要" };
                    string text = field switch
                    {
                        "pid" => row.Pid.ToString(CultureInfo.InvariantCulture),
                        "name" => row.Name,
                        _ => $"{row.Name}（PID {row.Pid.ToString(CultureInfo.InvariantCulture)}） · 上传 {FormatRate(row.UpBps)} · "
                            + $"下载 {FormatRate(row.DownBps)} · 已建立 TCP 连接 {FormatCount(row.EstablishedTcpConnections)}"
                    };
                    var copyResult = await Task.Run(() =>
                    {
                        lock (_gate) RequireLive(work, target);
                        try
                        {
                            _copy(text, work.Token);
                            return new { viewId, id, field, copied = true, message = $"已复制{label}。" };
                        }
                        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                        {
                            return new { viewId, id, field, copied = false, message = "暂时无法使用剪贴板，请重试。" };
                        }
                    }, work.Token).ConfigureAwait(false);
                    lock (_gate) RequireLive(work, target);
                    return copyResult;
            }
        }
        finally
        {
            lock (_gate)
            {
                if (op == "network.openFolder") target.Opening = false;
                End(work);
            }
        }
    }

    private ContentsFolder? TryVerifyFolder(AppNetworkRow row, CancellationToken token)
    {
        if (row.Pid <= 4 || row.StartKey <= 0 || string.IsNullOrWhiteSpace(row.Name) || row.Name == "名称未知")
            return null;

        try { return _verifyFolder(row, token); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) { return null; }
    }

    private static string FormatCount(int? count) => count is int n ? $"{n.ToString(CultureInfo.InvariantCulture)} 个" : "未知";

    private static string FormatRate(double? rate)
    {
        if (rate is not double value) return "未知";
        if (value is > 0 and < 0.1) return "<0.1 B/s";
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s", "PB/s", "EB/s"];
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        string format = value >= 10_000 ? "0.##E+0" : "0.#";
        return $"{value.ToString(format, CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
