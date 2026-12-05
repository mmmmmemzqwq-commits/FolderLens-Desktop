using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private CleanupAiAssessor? _cleanupAi;

    private static bool IsCleanupAiOperation(string op) => op is "cleanup.ai.config" or "cleanup.ai.assess";

    private async Task<object> DispatchCleanupAiAsync(string op, JsonElement args, Action ensureCurrent, CancellationToken stop)
    {
        ensureCurrent();
        if (op == "cleanup.ai.config")
        {
            if (args.EnumerateObject().Any()) throw new ArgumentException("风险判别设置参数有误。");
            var settings = Provider.Get();
            return new { settings.Revision, settings.Configured, baseUrl = settings.BaseUrl.Length == 0 ? null : settings.BaseUrl };
        }

        var (revision, ids) = CleanupAiAssessor.ReadArguments(args);
        var targets = ids.Select(id => ResolveCleanupAiTarget(id) ??
            throw new ArgumentException("所选项目已失效，请刷新清理清单后重新选择。")).ToArray();
        var assessor = _cleanupAi ??= new(Provider.CreateCleanupRedactor, Provider.CompleteAsync);

        void EnsureSameSelection()
        {
            ensureCurrent();
            if (!targets.All(target => ResolveCleanupAiTarget(target.Id) == target))
                throw new InvalidOperationException("所选项目已变化，请刷新清理清单后重新选择。");
        }

        Task<bool> ValidateSend(CancellationToken sendStop)
        {
            // The Web confirmation is the only consent UI. Keep authority and
            // the destination bound to the current revision and observed selection.
            sendStop.ThrowIfCancellationRequested();
            EnsureSameSelection();
            var settings = Provider.Get();
            if (!settings.Configured || settings.Revision != revision)
                throw new InvalidOperationException("AI 配置已变化，请重新核对发送目标。");
            return Task.FromResult(true);
        }

        var result = await assessor.AssessAsync(revision, targets, ValidateSend, stop);
        EnsureSameSelection();
        return result;
    }

    private CleanupAiTarget? ResolveCleanupAiTarget(string id)
    {
        if (id.Length == 32)
            return _temp?.GetCleanupAiTarget(id) ?? _cleanup?.GetCleanupAiTarget(id) ?? _advisorRiskTargets.GetValueOrDefault(id);

        // Only use state this window has already observed. No filesystem traversal,
        // file reads, PowerCfg/DISM launch, or privilege change can originate here.
        var observed = _maintenance?.GetObservedStatus();
        const string system = "固定系统维护白名单";
        return id switch
        {
            "winsxs.cleanup" => new(id, "WinSxS 组件清理", null, null, null, system,
                new("low", "permanent", "Windows 组件存储。", "不能手动删除系统文件。",
                    "官方工具只清理被取代的组件；不重置基线。", "先用官方工具分析；不承诺释放空间。")),
            "compactos.enable" => new(id, "CompactOS 无损压缩", null, null, null, system,
                new("low", "toggle", "Windows 自带的系统文件无损压缩。", "解压需要更多可用空间。",
                    "只改变系统文件的压缩状态。", "先查看当前状态；需要时可用官方工具反向切换。")),
            "hibernate.off" => new(id, "休眠文件管理", null, observed?.Hibernate.Bytes, null, system,
                new("medium", "toggle", "Windows 休眠或快速启动使用的文件。", "关闭或精简会影响电源功能。",
                    "关闭休眠可能同时影响快速启动。", "检测到电池时建议保留完整休眠。"), observed?.Hibernate.Battery),
            "update.delivery" or "recycle" or "deliveryOptimization" or "windowsUpdate" => new(id,
                id switch { "recycle" => "回收站只读统计", "deliveryOptimization" => "传递优化缓存", "windowsUpdate" => "Windows 更新下载缓存", _ => "更新与传递优化" },
                null, _temp?.GetObservedSystemBytes(id), null, "系统空间查看；仅可交接 Windows 存储感知",
                CleanupRiskCatalog.ForSystem(id)),
            _ => null
        };
    }
}
