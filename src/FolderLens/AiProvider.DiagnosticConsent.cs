using System.Text.Json;

namespace FolderLens;

internal sealed record AiDiagnosticSettingsChange(string Revision, bool AutoDiagnose, bool RedactLocalNames)
{
    internal bool IsDifferent(AiSettingsInfo current) =>
        AutoDiagnose != current.AutoDiagnose || RedactLocalNames != current.RedactLocalNames;

    internal bool RequiresConfirmation(AiSettingsInfo current) =>
        AutoDiagnose && (!current.AutoDiagnose || (current.RedactLocalNames && !RedactLocalNames));

    internal void ValidateFor(AiSettingsInfo current)
    {
        if (!AutoDiagnose && !RedactLocalNames)
            throw new AiProviderException("invalid_diagnostics", "隐私模式须保持本机名称遮盖。");
        if (RequiresConfirmation(current) && !current.Configured)
            throw new AiProviderException("not_configured", "请先保存可用的 AI 接口地址和模型。");
    }
}

internal sealed class AiDiagnosticConsent
{
    internal const string Operation = "ai.config.diagnostics";
    private int _active;

    internal static bool AllowsPage(string page) => page is "settings" or "optimizer";

    internal static void ValidateEnvelope(JsonElement envelope)
    {
        RequireFields(envelope, "v", "id", "op", "args");
        if (envelope.GetProperty("v") is not { ValueKind: JsonValueKind.Number } version ||
            !version.TryGetInt32(out int v) || v != 1 ||
            envelope.GetProperty("id") is not { ValueKind: JsonValueKind.String } id ||
            !Guid.TryParseExact(id.GetString(), "D", out _) ||
            envelope.GetProperty("op") is not { ValueKind: JsonValueKind.String } op || op.GetString() != Operation ||
            envelope.GetProperty("args").ValueKind != JsonValueKind.Object)
            throw new ArgumentException("诊断模式消息格式有误。");
    }

    internal static AiDiagnosticSettingsChange ReadArguments(JsonElement args)
    {
        RequireFields(args, "revision", "autoDiagnose", "redactLocalNames");
        if (args.GetProperty("revision") is not { ValueKind: JsonValueKind.String } revision ||
            revision.GetString() is not { Length: > 0 and <= 160 } r || r.Any(char.IsControl) ||
            args.GetProperty("autoDiagnose") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } auto ||
            args.GetProperty("redactLocalNames") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } redact ||
            (!auto.GetBoolean() && !redact.GetBoolean()))
            throw new ArgumentException("诊断模式参数有误；隐私模式须保持本机名称遮盖。");
        return new(r, auto.GetBoolean(), redact.GetBoolean());
    }

    internal async Task<AiSettingsInfo> ApplyAsync(AiProvider provider, AiDiagnosticSettingsChange change,
        Func<string, bool> confirm, Action ensureViewCurrent, Action committed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("已有一项诊断模式更改正在等待确认。");
        try
        {
            var current = provider.ReadDiagnosticSettings(change.Revision);
            change.ValidateFor(current);
            if (change.RequiresConfirmation(current))
            {
                // Let WebView2's event callback unwind before entering the host modal loop.
                await Task.Yield();
                EnsureCurrent();
                current = provider.ReadDiagnosticSettings(change.Revision);
                bool approved = confirm(Notice(current.BaseUrl, change.RedactLocalNames));
                EnsureCurrent();
                if (!approved) return current;
            }
            else EnsureCurrent();

            if (!change.IsDifferent(current)) return current;
            // The provider compares the revision again under its cross-window store lock.
            var result = provider.ConfigureDiagnostics(change.Revision, change.AutoDiagnose, change.RedactLocalNames, token);
            committed();
            return result;
        }
        finally { Volatile.Write(ref _active, 0); }

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            ensureViewCurrent();
        }
    }

    private static string Notice(string endpoint, bool redactLocalNames) =>
        "自主诊断会按需只读查看磁盘和目录体积、临时文件统计、启动项、软件和进程与网络概况。" +
        "本机目录名、软件名、启动项和进程概况可能发给你配置的 AI 服务商。" +
        "\n\n当前接口：\n" + endpoint + "\n\n不读取文件内容，不执行删除、卸载或修改系统。更换接口地址会自动关闭自主诊断。" +
        (redactLocalNames ? "\n将隐藏 Windows 用户名和电脑名。" : "\n服务商可能看到真实目录路径、Windows 用户名和电脑名；仍会拦截凭据。");

    private static void RequireFields(JsonElement json, params string[] fields)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new ArgumentException("诊断模式请求格式有误。");
        var expected = fields.ToHashSet(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
            if (!expected.Remove(property.Name)) throw new ArgumentException("诊断模式请求包含未知或重复字段。");
        if (expected.Count != 0) throw new ArgumentException("诊断模式请求缺少必要字段。");
    }
}
