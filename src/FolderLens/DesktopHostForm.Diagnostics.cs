using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private static readonly string[] DiagnosticModuleOrder = ["disk", "startup", "apps", "network", "system"];
    private readonly DiagnosticContextAuthority _diagnosticContext = new();

    private object DiagnosticAvailability()
    {
        var available = new List<string>(5);
        if (_disk.HasDiagnosticSnapshot) available.Add("disk");
        if (_startup.HasDiagnosticSnapshot) available.Add("startup");
        if (_apps.HasDiagnosticSnapshot) available.Add("apps");
        if (_network.HasDiagnosticSnapshot) available.Add("network");
        available.Add("system"); // Only availability; no system call until explicit preview.
        return new { available };
    }

    private static string[] DiagnosticSelection(JsonElement args)
    {
        if (!args.TryGetProperty("attachments", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() is < 1 or > 5)
            throw new ArgumentException("请选择可用的诊断摘要。");
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in items.EnumerateArray())
        {
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 and <= 16 } item ||
                !DiagnosticModuleOrder.Contains(item, StringComparer.Ordinal) || !selected.Add(item))
                throw new ArgumentException("摘要选择包含不支持或重复的项目。");
        }
        return [.. DiagnosticModuleOrder.Where(selected.Contains)];
    }

    private async Task<DiagnosticOffer> PreviewDiagnosticAsync(string revision, string[] modules, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (_optimizer?.HasConfiguredRevision(revision) != true)
            throw new InvalidOperationException("请核对当前 AI 服务，再预览诊断摘要。");
        long epoch = _viewEpoch;
        object pending = _diagnosticContext.Begin();
        bool Includes(string id) => modules.Contains(id, StringComparer.Ordinal);
        var captured = new DiagnosticSnapshots(
            Includes("disk") ? _disk.GetDiagnosticSnapshot() : null,
            Includes("startup") ? _startup.GetDiagnosticSnapshot() : null,
            Includes("apps") ? _apps.GetDiagnosticSnapshot() : null,
            Includes("network") ? _network.GetDiagnosticSnapshot() : null);

        var sanitized = await Task.Run(() =>
        {
            stop.ThrowIfCancellationRequested();
            var system = Includes("system") ? DiagnosticSystemReader.Read(stop) : null;
            stop.ThrowIfCancellationRequested();
            // Read the two current Windows identifiers solely as masking inputs;
            // no other environment variables or identifiers are enumerated.
            return DiagnosticContextBuilder.Build(captured, modules, system, Environment.UserName, Environment.MachineName);
        }, stop);
        stop.ThrowIfCancellationRequested();
        if (_viewEpoch != epoch || _optimizer?.HasConfiguredRevision(revision) != true)
            throw new OperationCanceledException("页面或 AI 服务已变化。");
        return _diagnosticContext.Publish(pending, revision, epoch, sanitized);
    }
}
