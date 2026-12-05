using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private sealed record Pending(CancellationTokenSource Source, string Op);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _recent = new();
    private string? _lastFolder;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> DiskOps = new(StringComparer.Ordinal) {
        "disk.info", "disk.scan", "disk.root", "disk.up", "disk.enter", "disk.locate", "disk.remember", "disk.compare",
        "disk.refresh", "disk.analysis", "disk.locateTop", "disk.snapshots.list", "disk.snapshots.save",
        "disk.snapshots.compare", "disk.snapshots.prepareDelete", "disk.snapshots.delete"
    };
    private static readonly HashSet<string> AppOps = new(StringComparer.Ordinal) {
        "apps.list", "apps.clear", "apps.inspect", "apps.submit", "apps.check", "apps.location"
    };
    private static string Field(JsonElement x, string key) =>
        x.ValueKind == JsonValueKind.Object && x.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || _failed || !IsPage(e.Source) || !IsPage(_core?.Source)) return;
        int generation = _generation;
        long viewEpoch = _viewEpoch; bool scoped = false;
        string id = ""; Pending? pending = null;
        try
        {
            var json = e.WebMessageAsJson;
            if (json.Length > 131072) return;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 6 });
            var envelope = doc.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("v", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1 ||
                !Guid.TryParseExact(id = Field(envelope, "id"), "D", out _) ||
                !envelope.TryGetProperty("args", out var arg) || arg.ValueKind != JsonValueKind.Object) return;
            if (_seen.Contains(id) || _pending.ContainsKey(id)) return;
            _seen.Add(id); _recent.Enqueue(id); if (_recent.Count > 2048) _seen.Remove(_recent.Dequeue());
            var op = Field(envelope, "op");
            if (op == "host.cancel")
            {
                var target = Field(arg, "requestId");
                bool cancelled = _pending.TryGetValue(target, out var item) && (IsActiveAiRequest(item.Op)
                    ? CancelAiRequest(item)
                    : item.Op is ("disk.scan" or "disk.enter" or "disk.up" or "disk.root" or "disk.locate" or "disk.refresh" or "disk.locateTop") && _disk.TryCancelActive(item.Source.Token));
                Post(generation, new { v = 1, id, kind = "ok", data = new { cancelled } }); return;
            }
            if (op == "desktop.view")
            {
                if (arg.EnumerateObject().Count() != 1) throw new ArgumentException("视图参数有误。");
                SwitchView(Field(arg, "page"));
                Post(generation, new { v = 1, id, kind = "ok", data = new { page = _currentPage } }); return;
            }
            bool desktopPrefs = op is "desktop.prefs.get" or "desktop.prefs.set";
            bool aiDiagnostics = op == AiDiagnosticConsent.Operation;
            // disk may finish a scan in the background. Other modules never act on an inactive view.
            string? scope = aiDiagnostics ? (AiDiagnosticConsent.AllowsPage(_currentPage) ? _currentPage : "settings") :
                op.StartsWith("home.", StringComparison.Ordinal) ? "home" :
                op.StartsWith("files.", StringComparison.Ordinal) || DesktopDiskSession.IsP1Operation(op) ||
                op is ("disk.info" or "disk.remember" or "dialog.chooseFolder") ? "disk" :
                op.StartsWith("temp.", StringComparison.Ordinal) || IsCleanupOperation(op) || IsMaintenanceOperation(op) ? "temp" :
                op.StartsWith("startup.", StringComparison.Ordinal) ? "startup" :
                op.StartsWith("network.", StringComparison.Ordinal) ? "network" :
                op.StartsWith("apps.", StringComparison.Ordinal) ? "uninstall" :
                IsUpdateOperation(op) || DesktopSettingsAbout.IsOperation(op) ||
                op.StartsWith("ai.config.", StringComparison.Ordinal) ? "settings" :
                op.StartsWith("optimizer.", StringComparison.Ordinal) ? "optimizer" : null;
            scoped = scope is not null || desktopPrefs;
            if (scope is not null && scope != _currentPage)
            {
                // React can send cleanup just after the host has already invalidated the old view.
                if (op is ("apps.clear" or "temp.clear" or "startup.clear") && !arg.EnumerateObject().Any())
                {
                    Post(generation, new { v = 1, id, kind = "ok", data = new { cleared = true } }); return;
                }
                throw new InvalidOperationException("这个页面已关闭，请回到对应工具。");
            }
            if (_pending.Count >= 32 && op is not ("apps.clear" or "temp.clear" or "startup.clear" or "network.stop" or "files.cancel" or "maintenance.stopWaiting"))
                throw new InvalidOperationException("操作太多，请稍后再试。");
            pending = new(new(), op); _pending.Add(id, pending);
            object result;
            if (op == HomeOverviewReader.Operation)
            {
                if (envelope.EnumerateObject().Count() != 4) throw new ArgumentException("首页概览消息格式有误。");
                HomeOverviewReader.ValidateArguments(arg);
                var stop = pending.Source.Token;
                result = await Task.Run(() => HomeOverviewReader.Read(stop), stop);
                stop.ThrowIfCancellationRequested();
            }
            else if (desktopPrefs)
            {
                // Desktop-global, but shares the same capacity and generation/epoch checks.
                if (envelope.EnumerateObject().Count() != 4) throw new ArgumentException("外观参数有误。");
                result = _uiPreferences.Dispatch(op, arg);
            }
            else if (DiskOps.Contains(op))
            {
                if (op == "disk.info" && envelope.EnumerateObject().Count() != 4)
                    throw new ArgumentException("磁盘概况消息格式有误。");
                result = await _disk.ExecuteAsync(op, arg, message =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                try { BeginInvoke((Action)(() =>
                {
                    if ((!scoped || viewEpoch == _viewEpoch) && _pending.TryGetValue(id, out var current) &&
                        !current.Source.IsCancellationRequested)
                        Post(generation, new { v = 1, id, kind = "progress", message });
                })); }
                catch (InvalidOperationException) { /* Window has closed. */ }
                }, pending.Source.Token);
                if (op == "disk.scan" && generation == _generation)
                {
                    // Next native picker starts from the last explicitly scanned local folder.
                    var scanned = Field(arg, "path").Trim();
                    if (Path.IsPathFullyQualified(scanned) && Path.GetPathRoot(scanned)?.Length == 3)
                        _lastFolder = Path.GetFullPath(scanned);
                }
            }
            else if (op == "dialog.chooseFolder")
            {
                // Let the WebView2 callback unwind before entering a Win32 modal message loop.
                await Task.Yield();
                if (_closed || generation != _generation) throw new OperationCanceledException();
                using var picker = new FolderBrowserDialog { Description = "选择要扫描的文件夹", UseDescriptionForTitle = true, ShowNewFolderButton = false, AutoUpgradeEnabled = true, AddToRecent = false, ClientGuid = _pickerId };
                if (_lastFolder is not null) { picker.InitialDirectory = _lastFolder; picker.SelectedPath = _lastFolder; }
                string? path = picker.ShowDialog(this) == DialogResult.OK ? picker.SelectedPath : null;
                result = new { path };
            }
            else if (AppOps.Contains(op))
                result = await _apps.ExecuteAsync(op, arg, Handle, pending.Source.Token);
            else if (op == "apps.settings" && !arg.EnumerateObject().Any())
            {
                _openAppSettings();
                result = new { opened = true };
            }
            else if (scope == "disk" && op.StartsWith("files.", StringComparison.Ordinal))
                result = await _disk.ExecuteFilesAsync(op,arg,Handle,pending.Source.Token);
            else if (IsMaintenanceOperation(op))
            {
                if (envelope.EnumerateObject().Count() != 4 || json.Length > 1024 || !string.Equals(id, id.ToLowerInvariant(), StringComparison.Ordinal))
                    throw new ArgumentException("系统维护消息格式有误。");
                result = await DispatchMaintenanceAsync(op, arg, id, generation, viewEpoch, pending);
            }
            else if (IsCleanupAiOperation(op))
            {
                if (envelope.EnumerateObject().Count() != 4 || json.Length > 4096)
                    throw new ArgumentException("风险判别消息格式有误。");
                var stop = pending.Source.Token;
                result = await DispatchCleanupAiAsync(op, arg, () =>
                {
                    stop.ThrowIfCancellationRequested();
                    if (_closed || _failed || generation != _generation || viewEpoch != _viewEpoch || _currentPage != "temp" ||
                        !IsPage(_core?.Source) || !_pending.TryGetValue(id, out var active) || !ReferenceEquals(active, pending))
                        throw new OperationCanceledException(stop);
                }, stop);
            }
            else if (IsCleanupOperation(op))
            {
                if (envelope.EnumerateObject().Count() != 4) throw new ArgumentException("深度清理消息格式有误。");
                result = await DispatchCleanupAsync(op, arg, pending.Source.Token);
            }
            else if (scope == "temp")
            {
                if (_isFixture && _temp is null)
                {
                    if (op != "temp.clear" || arg.EnumerateObject().Any())
                        throw new InvalidOperationException("隔离验收实例没有注入暂存服务，不读取真实用户数据。");
                    result = new { cleared = true };
                }
                else result = await (_temp ??= new DesktopTempSession()).ExecuteAsync(op, arg, pending.Source.Token);
            }
            else if (scope == "startup") result = await _startup.ExecuteAsync(op, arg, pending.Source.Token);
            else if (scope == "network") result = await _network.ExecuteAsync(op, arg, pending.Source.Token);
            else if (DesktopSettingsAbout.IsOperation(op))
            {
                if (envelope.EnumerateObject().Count() != 4) throw new ArgumentException("设置消息格式有误。");
                DesktopSettingsAbout.ValidateArguments(arg);
                if (op == DesktopSettingsAbout.Get) result = DesktopSettingsAbout.Read(_profileSegments);
                else
                {
                    var stop = pending.Source.Token;
                    await Task.Run(() => DesktopSettingsAbout.OpenDirectory(_appData, _profileSegments, stop), stop);
                    stop.ThrowIfCancellationRequested();
                    result = new { opened = true };
                }
            }
            else if (IsUpdateOperation(op))
            {
                if (envelope.EnumerateObject().Count() != 4) throw new ArgumentException("更新参数有误。");
                result = await DispatchUpdateAsync(op, arg, viewEpoch, pending.Source.Token);
            }
            else if (aiDiagnostics)
            {
                AiDiagnosticConsent.ValidateEnvelope(envelope);
                var stop = pending.Source.Token;
                result = await DispatchAiDiagnosticsAsync(arg, () =>
                {
                    stop.ThrowIfCancellationRequested();
                    if (_closed || _failed || generation != _generation || viewEpoch != _viewEpoch ||
                        !AiDiagnosticConsent.AllowsPage(_currentPage) || !IsPage(_core?.Source) ||
                        !_pending.TryGetValue(id, out var active) || !ReferenceEquals(active, pending))
                        throw new OperationCanceledException(stop);
                }, stop);
            }
            else if (scope is "settings" or "optimizer")
            {
                using var preview = op == "optimizer.ask" ? new AiPreviewPump(frame =>
                {
                    if (viewEpoch != _viewEpoch || !_pending.TryGetValue(id, out var active) ||
                        !ReferenceEquals(active, pending) || active.Source.IsCancellationRequested) return;
                    if (frame.Tool is { } tool)
                        Post(generation, new { v = 1, id, kind = "progress", tool });
                    else if (frame.Text is { } text)
                        Post(generation, new { v = 1, id, kind = "progress", text });
                }) : null;
                result = await DispatchAiAsync(op, arg, pending.Source.Token, preview);
                preview?.Flush();
            }
            else throw new ArgumentException("没有这个桌面操作。");
            if (scoped && viewEpoch != _viewEpoch) throw new OperationCanceledException();
            Post(generation, new { v = 1, id, kind = "ok", data = result });
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { /* Malformed wire message; not an action. */ }
        catch (Exception ex)
        {
            var message = scoped && viewEpoch != _viewEpoch ? "页面已切换。" : ex switch {
                AiProviderException providerError => providerError.Message,
                OperationCanceledException when pending is not null && IsNetworkAiRequest(pending.Op) => "已停止等待。如请求已经发出，无法从服务商撤回。",
                OperationCanceledException => "已取消本次操作。",
                UnauthorizedAccessException => "无法读取该位置：当前账户没有权限。",
                FileNotFoundException or DirectoryNotFoundException => "找不到这个位置，请确认路径后重试。",
                InvalidOperationException or ArgumentException or IOException => ex.Message,
                _ => "这次操作未完成，请重试。",
            };
            if (id.Length != 0) Post(generation, new { v = 1, id, kind = "error", message });
        }
        finally
        {
            if (pending is not null) { _pending.Remove(id); pending.Source.Dispose(); }
        }
    }
    private void Post(int generation, object envelope)
    {
        if (_closed || _failed || _core is null || generation != _generation || !IsPage(_core.Source)) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(envelope, Wire)); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }
    private void CancelHomeOverview()
    {
        foreach (var item in _pending.Values)
            if (item.Op == HomeOverviewReader.Operation) item.Source.Cancel();
    }
    private void CancelDiskInfo()
    {
        foreach (var item in _pending.Values)
            if (item.Op == "disk.info") item.Source.Cancel();
    }
    private void CancelPending() { foreach (var item in _pending.Values) item.Source.Cancel(); }
    private void CancelAboutRequests()
    {
        foreach (var item in _pending.Values)
            if (item.Op == DesktopSettingsAbout.Open) item.Source.Cancel();
    }
}
