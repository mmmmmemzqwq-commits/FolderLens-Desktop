using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private SystemMaintenanceService? _maintenance;

    private static bool IsMaintenanceOperation(string op) => op is "maintenance.query" or "maintenance.prepare" or
        "maintenance.commit" or "maintenance.cancel" or "maintenance.stopWaiting";

    private void InvalidateMaintenance()
    {
        _maintenance?.InvalidateView();
        foreach (var item in _pending.Values.ToArray())
            if (IsMaintenanceOperation(item.Op)) item.Source.Cancel();
    }

    private Task<object> DispatchMaintenanceAsync(string op, JsonElement args, string id, int generation, long viewEpoch, Pending pending)
    {
        if (_isFixture) throw new InvalidOperationException("隔离验收实例不启动真实的 Windows 维护工具。");
        var service = _maintenance ??= new(SystemMaintenanceProcessRunner.RunAsync,
            SystemMaintenanceObservations.ReadHibernation, SystemMaintenanceObservations.ReadCapacity, ConfirmMaintenance);
        return service.ExecuteAsync(op, args, id, Report, pending.Source.Token);

        void Report(string message)
        {
            if (message.Length is < 1 or > 160 || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((Action)(() =>
            {
                if (viewEpoch == _viewEpoch && _currentPage == "temp" && _pending.TryGetValue(id, out var current) &&
                    ReferenceEquals(current, pending) && !current.Source.IsCancellationRequested)
                    Post(generation, new { v = 1, id, kind = "progress", message });
            })); }
            catch (InvalidOperationException) { /* Window closed; never stop a running Windows tool. */ }
        }
    }

    private bool ConfirmMaintenance(MaintenanceAction action)
    {
        string prompt = action switch
        {
            MaintenanceAction.Analyze => "运行 Microsoft DISM 分析组件存储。不会执行组件清理。",
            MaintenanceAction.Cleanup => "运行 Microsoft DISM 清理被取代的系统组件，不重置基线。清理不可由 FolderLens 撤销。",
            MaintenanceAction.CompactEnable => "运行 Microsoft CompactOS 无损压缩系统文件。以后可以关闭压缩，操作可能耗时。",
            MaintenanceAction.CompactDisable => "运行 Microsoft CompactOS 解压系统文件。这可能需要更多可用空间；以后可以重新开启压缩。",
            MaintenanceAction.HibernateOff => "运行 Microsoft PowerCfg 关闭休眠文件。休眠和快速启动可能停用；以后可以重新开启。使用电池时请谨慎。",
            MaintenanceAction.HibernateReduced => "运行 Microsoft PowerCfg 精简休眠文件。精简模式只供快速启动使用，不支持完整休眠。使用电池时请谨慎。",
            MaintenanceAction.HibernateOn => "运行 Microsoft PowerCfg 启用休眠文件。它将占用系统盘空间；以后可以关闭。",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return MessageBox.Show(this, prompt + "\r\n\r\n继续后 Windows 可能要求管理员授权。", "FolderLens · 确认系统维护",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
    }
}
