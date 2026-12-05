using System.Collections.Concurrent;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private readonly string _aiConfigPath;
    private readonly AiDiagnosticConsent _aiDiagnosticConsent = new();
    private AiProvider? _aiProvider;
    private OptimizerAgent? _optimizer;
    private AiProvider Provider => _aiProvider ??= new AiProvider(_aiConfigPath);
    private OptimizerAgent Optimizer => _optimizer ??= CreateOptimizer();

    private OptimizerAgent CreateOptimizer()
    {
        var localTools = new OptimizerLocalTools(_startup.GetDiagnosticSnapshot, _network.GetDiagnosticSnapshot, _disk.GetDiagnosticSnapshot);
        return new OptimizerAgent(Provider.Get, Provider.CompleteAsync,
            new(OptimizerLocalTools.Specs, Provider.CompleteWithToolsAsync, localTools.ExecuteAsync, Provider.SanitizeDiagnosticText,
                Provider.CreateDiagnosticRedactor));
    }

    private static bool IsSettingsNetworkRequest(string op) => op is "ai.config.test" or "ai.config.models";
    private static bool IsNetworkAiRequest(string op) => IsSettingsNetworkRequest(op) || op is "optimizer.ask" or "cleanup.ai.assess";
    private static bool IsActiveAiRequest(string op) => IsNetworkAiRequest(op) ||
        op is "optimizer.context.preview" or AiDiagnosticConsent.Operation;
    private static bool CancelAiRequest(Pending p)
    {
        if (p.Source.IsCancellationRequested) return false;
        p.Source.Cancel();
        return true; // Local wait only. Never a claim that the remote server withdrew a request.
    }

    private void CancelAiRequests(CancellationToken except = default)
    {
        foreach (var p in _pending.Values.ToArray())
            if (IsActiveAiRequest(p.Op) && p.Source.Token != except) CancelAiRequest(p);
    }

    private async Task<object> DispatchAiDiagnosticsAsync(JsonElement args, Action ensureCurrent, CancellationToken stop)
    {
        var change = AiDiagnosticConsent.ReadArguments(args);
        ensureCurrent();
        return await _aiDiagnosticConsent.ApplyAsync(Provider, change,
            text => MessageBox.Show(this, text, "确认 AI 自主只读诊断", MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK,
            ensureCurrent, () =>
            {
                _diagnosticContext.Discard();
                CancelAiRequests(except: stop);
                _optimizer?.OnProviderChanged(preserveShared: false, previousRevision: change.Revision);
            }, stop);
    }

    private async Task<object> DispatchAiAsync(string op, JsonElement args, CancellationToken stop, AiPreviewPump? preview)
    {
        static string Value(JsonElement x, string name, int max, bool allowEmpty = false)
        {
            if (!x.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String ||
                v.GetString() is not { } s || (!allowEmpty && s.Length == 0) || s.Length > max)
                throw new ArgumentException("输入内容为空或过长，请检查字段后再试。");
            return s;
        }
        static void Schema(JsonElement x, params string[] fields)
        {
            var names = fields.ToHashSet(StringComparer.Ordinal);
            if (x.ValueKind != JsonValueKind.Object) throw new ArgumentException("请求格式不正确。");
            foreach (var property in x.EnumerateObject())
                if (!names.Remove(property.Name)) throw new ArgumentException("请求包含不支持的字段。");
            if (names.Count != 0) throw new ArgumentException("请求缺少必要字段。");
        }

        stop.ThrowIfCancellationRequested();
        switch (op)
        {
            case "ai.config.get":
                Schema(args); return Provider.Get();
            case "optimizer.status":
                Schema(args); return Optimizer.Status();
            case "optimizer.context.status":
                Schema(args); return DiagnosticAvailability();
            case "optimizer.context.discard":
                Schema(args); _diagnosticContext.Discard(); return new { discarded = true };
            case "optimizer.context.preview":
                Schema(args, "revision", "attachments");
                return await PreviewDiagnosticAsync(Value(args, "revision", 160), DiagnosticSelection(args), stop);
            case "ai.config.save":
                var action = Value(args, "keyAction", 16);
                if (action is not ("set" or "keep" or "remove"))
                    throw new ArgumentException("请选择保留、更换或移除密钥。");
                string[] saveFields = ["revision", "baseUrl", "model", "keyAction"];
                if (action == "set") saveFields = [.. saveFields, "key"];
                bool hasProtocol = args.TryGetProperty("protocol", out _);
                if (hasProtocol) saveFields = [.. saveFields, "protocol"];
                Schema(args, saveFields);
                string? key = action == "set" ? Value(args, "key", 2048) : null;
                string? protocol = hasProtocol ? Value(args, "protocol", 16) : null;
                var previousRevision = Value(args,"revision",160);
                string model = Value(args,"model",200,allowEmpty: true);
                if (model.Any(char.IsControl)) throw new ArgumentException("模型名称不可包含控制字符。");
                var saved = Provider.Save(previousRevision,Value(args,"baseUrl",2048),model,action,key,protocol);
                _diagnosticContext.Discard();
                CancelAiRequests(); _optimizer?.OnProviderChanged(preserveShared: action == "keep", previousRevision: previousRevision);
                return saved;
            case "ai.config.clear":
                Schema(args,"revision");
                var cleared = Provider.Clear(Value(args,"revision",160));
                _diagnosticContext.Discard();
                CancelAiRequests(); _optimizer?.OnProviderChanged();
                return cleared;
            case "ai.config.test":
                Schema(args,"revision");
                EnsureSingleSettingsNetworkRequest();
                await Provider.TestAsync(Value(args,"revision",160),stop);
                stop.ThrowIfCancellationRequested();
                return new { tested = true, message = "连接成功，所选模型已返回测试回复。" };
            case "ai.config.models":
                Schema(args,"revision");
                EnsureSingleSettingsNetworkRequest();
                var models = await Provider.ListModelsAsync(Value(args,"revision",160),stop);
                stop.ThrowIfCancellationRequested();
                return new { models };
            case "optimizer.ask":
                if (!args.TryGetProperty("attachments", out _))
                {
                    Schema(args,"revision","question");
                    _diagnosticContext.Discard();
                    return await Optimizer.AskAsync(Value(args,"revision",160),Value(args,"question",4000),
                        preview is null ? null : preview.OfferText, stop, null, preview is null ? null : preview.OfferTool);
                }
                Schema(args, "revision", "question", "attachments", "contextHash");
                string[] modules = DiagnosticSelection(args);
                string revision = Value(args, "revision", 160);
                string question = Value(args, "question", 4000);
                string hash = Value(args, "contextHash", 64);
                if (hash.Length != 64 || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                    throw new ArgumentException("摘要确认无效，请重新预览。");
                long epoch = _viewEpoch;
                try
                {
                    return await Optimizer.AskAsync(revision, question, preview is null ? null : preview.OfferText, stop,
                        () => _diagnosticContext.Consume(revision, epoch, modules, hash));
                }
                finally { _diagnosticContext.Revoke(hash); }
            case "optimizer.reset":
                Schema(args); _diagnosticContext.Discard(); CancelAiRequests(); return Optimizer.Reset();
            default:
                throw new ArgumentException("此页面不支持该操作。");
        }
    }

    private void EnsureSingleSettingsNetworkRequest()
    {
        if (_pending.Values.Count(p => IsSettingsNetworkRequest(p.Op) && !p.Source.IsCancellationRequested) > 1)
            throw new InvalidOperationException("已有一个 API 设置请求正在进行。");
    }

    // Coalesce cumulative model text. Keep the bounded native phase transitions
    // in order even if several short tool calls finish within one UI tick.
    private sealed record AiProgressFrame(string? Text = null, OptimizerToolProgress? Tool = null);

    private sealed class AiPreviewPump : IDisposable
    {
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 65 };
        private readonly ConcurrentQueue<OptimizerToolProgress> _tools = new();
        private readonly Action<AiProgressFrame> _post;
        private AiProgressFrame? _latest;
        private int _toolOffers;

        internal AiPreviewPump(Action<AiProgressFrame> post)
        {
            _post = post;
            _timer.Tick += (_, _) => Flush();
            _timer.Start();
        }

        internal void OfferText(string text)
        {
            if (text.Length is > 0 and <= 3200) Interlocked.Exchange(ref _latest, new(Text: text));
        }

        internal void OfferTool(OptimizerToolProgress tool)
        {
            if (Interlocked.Increment(ref _toolOffers) <= 12) _tools.Enqueue(tool);
        }

        internal void Flush()
        {
            while (_tools.TryDequeue(out var tool)) _post(new(Tool: tool));
            if (Interlocked.Exchange(ref _latest, null) is { } frame) _post(frame);
        }

        public void Dispose() => _timer.Dispose();
    }
}
