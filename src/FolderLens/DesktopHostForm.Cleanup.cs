using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private DesktopCleanupActions? _cleanup;
    private readonly Dictionary<string, CleanupAiTarget> _advisorRiskTargets = new(StringComparer.Ordinal);

    private static bool IsCleanupOperation(string op) => op.StartsWith("cleanup.", StringComparison.Ordinal);

    private void InvalidateCleanup()
    {
        _cleanup?.InvalidateView();
        _advisorRiskTargets.Clear();
        foreach (var item in _pending.Values.ToArray())
            if (IsCleanupOperation(item.Op)) item.Source.Cancel();
    }

    private async Task<object> DispatchCleanupAsync(string op, JsonElement args, CancellationToken stop)
    {
        if (_isFixture) throw new InvalidOperationException("隔离验收实例不读取当前用户的清理数据。");
        if (op == "cleanup.advisor.list")
        {
            if (args.EnumerateObject().Any()) throw new ArgumentException("大户专治参数有误。");
            var rows = await CleanupLargeAppAdvisor.ReadAsync(stop);
            stop.ThrowIfCancellationRequested();
            _advisorRiskTargets.Clear();
            return new { rows = rows.Rows.Select(row =>
            {
                string assessId = Guid.NewGuid().ToString("N");
                _advisorRiskTargets.Add(assessId, new(assessId, row.Id == "qq" ? "QQ 本机数据" : "微信本机数据", null,
                    row.Quality == "complete" ? row.Bytes : null, null, "固定常见目录的只读统计", CleanupRiskCatalog.LargeApp));
                return new { row.Id, row.Path, row.Bytes, row.Quality, row.Reason, assessId, riskMeta = CleanupRiskCatalog.LargeApp };
            }).ToArray() };
        }
        if (op is not ("cleanup.downloads.list" or "cleanup.downloads.prepare" or "cleanup.downloads.commit" or
            "cleanup.recycle.stats" or "cleanup.recycle.prepare" or "cleanup.recycle.commit" or "cleanup.cancel"))
            throw new ArgumentException("没有这个深度清理操作。");
        stop.ThrowIfCancellationRequested();
        var actions = _cleanup ??= new DesktopCleanupActions(() =>
            MessageBox.Show(this, "将永久清空所有驱动器的回收站，项目不可还原。继续吗？", "FolderLens · 永久清空回收站",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK,
            () => Handle);
        return await actions.ExecuteAsync(op, args, stop);
    }
}
