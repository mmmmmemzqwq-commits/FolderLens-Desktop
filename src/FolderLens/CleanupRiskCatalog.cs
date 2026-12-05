namespace FolderLens;

internal sealed record CleanupRiskMeta(string MinRisk, string Reversible, string LocalWhatIsIt,
    string LocalWhyRisk, string LocalImpact, string LocalRecommendation);

internal static class CleanupRiskCatalog
{
    internal static readonly CleanupRiskMeta Installer = new("medium", "recycle", "下载目录里超过 30 天未修改的旧安装包。",
        "以后重新安装或修复软件可能会用到它。", "移入 Windows 回收站，不会卸载软件；清空前可还原。",
        "确认不再需要后再单独勾选。");
    internal static readonly CleanupRiskMeta Recycle = new("high", "permanent", "Windows 回收站内此前移除的项目。",
        "可能还有需要找回的文件。", "清空所有驱动器的回收站后不可直接还原。", "先核对回收站内容，确认都不再需要才清空。");
    internal static readonly CleanupRiskMeta LargeApp = new("high", "readonly", "微信或 QQ 的本机数据，可能包含聊天记录、图片或文档。",
        "直接删除可能永久丢失记录或附件。", "这里只统计逻辑大小，不读取内容、不移动文件。", "先用软件的备份功能，再从软件内管理或迁移。");
    internal static readonly CleanupRiskMeta Staged = new("medium", "stage", "移入 FolderLens 暂存区的副本。",
        "程序可能用到原位置的文件。", "暂存不释放空间，可还原；原位置同名时跳过。", "不确定就先保留，若有需要可还原。");

    internal static CleanupRiskMeta ForPreview(string? category, bool stageable) => category switch
    {
        "developerCaches" => Cache("medium", "开发工具下载的安装依赖与软件包缓存。",
            "离线安装或旧版本可能依赖缓存。", "安装依赖时可能重新下载。", "确认能重新下载再暂存。", stageable),
        "windowsReports" => Cache("low", "Windows 记录的部分错误报告。", "排查故障时可能需要原始报告。",
            "暂存会把报告移离原位置，不会修复该故障。", "仍在查故障时先保留。", stageable),
        "crashDumps" => Cache("medium", "Windows 或软件异常后保存的故障转储。",
            "排查故障或联系客服时可能需要它。", "暂存会把文件移离故障报告的原位置。", "仍在查故障时先保留。", stageable),
        "shaderCaches" => Cache("low", "DirectX 或显卡驱动生成的着色器缓存。", "下一次运行游戏或应用可能要重建。",
            "重建期间应用可能暂时变慢。", "关闭使用它的程序后再考虑暂存。", stageable),
        "thumbnails" => Cache("low", "Windows 生成的文件预览缩略图，不是原文件。",
            "正在使用的数据库会跳过。", "Windows 下次浏览文件时可能重建预览。", "只暂存未被系统锁定的缓存。", stageable),
        "chromeCache" or "edgeCache" or "firefoxCache" or "appCaches" => Cache("low", "软件为加快加载保留的缓存。",
            "应用在运行时可能仍在使用这些文件。", "清理后下次打开内容可能需要重新加载。", "完全退出应用后再考虑暂存。", stageable),
        _ => Cache("low", "用户临时目录里的旧临时、日志或转储文件。", "程序可能仍在使用，或日志还可用于排查故障。",
            "暂存后若程序有需要可从清单还原。", "只勾选确认不需要的文件。", stageable),
    };

    internal static CleanupRiskMeta ForSystem(string category) => category == "recycle"
        ? Recycle with { Reversible = "readonly", LocalImpact = "这里只统计，不清空。" }
        : new("medium", "readonly", "Windows 为更新或分发保留的系统缓存。", "手动修改可能影响更新。",
            "FolderLens 只统计，不修改系统目录。", "需要清理时使用 Windows 存储感知。");

    private static CleanupRiskMeta Cache(string risk, string what, string why, string impact, string recommendation, bool stageable) =>
        new(risk, stageable ? "stage" : "readonly", what, why, stageable ? impact : "本次只统计，不移动文件。", recommendation);
}
