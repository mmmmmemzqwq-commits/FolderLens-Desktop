using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderLens;

// Web-facing authority: opaque IDs resolve only to exact rows issued by this
// session. All filesystem scope, identity and mutation checks stay in the
// native TempPreviewService / TempRecoveryService.
internal sealed partial class DesktopTempSession : IDisposable
{
    private const int MaxBatchSize = TempPreviewService.TierTotalRows; // Fits the desktop host's bounded message envelope.
    private const int MaxRecoveryRows = 10_000; // display only; temp.prepare still uses MaxBatchSize
    private readonly TempPreviewService _preview;
    private readonly TempRecoveryService _recovery;
    private readonly bool _tiered;
    private readonly bool _includeSoftwareCaches;
    private readonly TempSystemStorage _system;
    private readonly object _gate = new();
    private readonly List<Batch> _history = [];
    private readonly Dictionary<string, Target> _previewRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Target> _recoveryRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CleanupAiTarget> _riskGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _observedSystemBytes = new(StringComparer.Ordinal);
    private object _view = new();
    private Confirmation? _confirmation;
    private CancellationTokenSource? _reading;
    private bool _busy;
    private bool _disposed;

    private enum Mode { Stage, Restore, Purge }
    private sealed record Row(string Id, string Name, string Path, string Bytes, DateTimeOffset Time,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category,
        CleanupRiskMeta RiskMeta);
    private sealed record Target(Row Row, long Bytes, TempPreviewRow? Preview, TempRecoveryItem? Copy);
    private sealed record Confirmation(Mode Mode, string Token, Target[] Items);
    private sealed record Outcome(string Id, string Name, string Path, string Bytes, string Status, string Detail);
    private sealed record Batch(string Id, string Action, DateTimeOffset Time, Outcome[] Items, string SelectedBytes,
        string? DeltaBytes, string? MeasurementNote);

    internal DesktopTempSession() : this(new TempPreviewService(), tiered: true, includeSoftwareCaches: true) { }

    // The fixture host supplies only its generated test scope, never user input.
    internal DesktopTempSession(TempPreviewService preview, bool tiered = false, TempSystemStorage? system = null,
        bool includeSoftwareCaches = false)
    {
        _preview = preview;
        _recovery = new(preview);
        _tiered = tiered;
        _includeSoftwareCaches = includeSoftwareCaches;
        _system = system ?? new();
    }

    internal async Task<object> ExecuteAsync(string op, JsonElement args, CancellationToken token)
    {
        switch (op)
        {
            case "temp.scan":
                return await ReadAsync(false, ReadAge(args), token).ConfigureAwait(false);
            case "temp.list":
                RequireEmpty(args);
                return await ReadAsync(true, 7, token).ConfigureAwait(false);
            case "temp.system.stats":
                RequireEmpty(args);
                return await ReadSystemAsync(token).ConfigureAwait(false);
            case "temp.system.settings":
                RequireEmpty(args);
                lock (_gate)
                {
                    RequireIdle(token);
                    _system.OpenSettings();
                    return new { opened = true };
                }
            case "temp.history":
                RequireEmpty(args);
                lock (_gate)
                {
                    RequireOpen(token);
                    return new { batches = _history.AsEnumerable().Reverse().ToArray() };
                }
            case "temp.clear":
                RequireEmpty(args);
                lock (_gate)
                {
                    RequireOpen(token);
                    InvalidateUnderLock();
                    return new { cleared = true };
                }
            case "temp.prepare":
                var (mode, ids) = ReadSelection(args);
                return Prepare(mode, ids, token);
            case "temp.cancel":
                return Cancel(ReadToken(args), token);
            case "temp.commit":
                return await CommitAsync(ReadToken(args), token).ConfigureAwait(false);
            default:
                throw new ArgumentException("没有这个临时文件操作。");
        }
    }

    private async Task<object> ReadAsync(bool recovery, int ageDays, CancellationToken caller)
    {
        object view;
        CancellationTokenSource read;
        lock (_gate)
        {
            RequireIdle(caller);
            _confirmation = null;
            SelectRows(recovery).Clear();
            if (!recovery) _riskGroups.Clear();
            view = _view;
            _reading = read = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _busy = true;
        }
        try
        {
            var (rows, issue, groups) = await Task.Run(() => ReadRows(recovery, ageDays, read.Token), read.Token).ConfigureAwait(false);
            lock (_gate)
            {
                read.Token.ThrowIfCancellationRequested();
                if (_view != view) throw new OperationCanceledException();
                foreach (var target in rows) SelectRows(recovery).Add(target.Row.Id, target);
                var wireRows = rows.Select(target => target.Row).ToArray();
                if (groups is null) return new { rows = wireRows, issue };
                return new { rows = wireRows, issue, groups = groups.Select(group =>
                {
                    string category = CategoryName(group.Rule), assessId = Opaque();
                    string? bytes = group.Bytes is { } n ? Exact(n) : null;
                    var risk = CleanupRiskCatalog.ForPreview(category, group.CanStage);
                    _riskGroups.Add(assessId, new(assessId, category, null, group.Quality == "complete" ? bytes : null,
                        null, "固定本机缓存规则；分组统计", risk));
                    return new { category, assessId, group.SourcePath, group.EligibleCount, eligibleBytes = Exact(group.EligibleBytes),
                        bytes, group.Quality, group.LockedCount, group.SkippedCount, group.CanStage,
                        group.BlockedByRunning, group.Reason, riskMeta = risk };
                }).ToArray() };
            }
        }
        finally
        {
            lock (_gate)
            {
                _reading = null;
                _busy = false;
                read.Dispose();
            }
        }
    }

    private async Task<object> ReadSystemAsync(CancellationToken caller)
    {
        object view;
        CancellationTokenSource read;
        lock (_gate)
        {
            RequireIdle(caller);
            _confirmation = null;
            _observedSystemBytes.Clear();
            view = _view;
            _reading = read = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _busy = true;
        }
        try
        {
            var groups = await Task.Run(() => _system.Read(read.Token), read.Token).ConfigureAwait(false);
            lock (_gate)
            {
                read.Token.ThrowIfCancellationRequested();
                if (_view != view) throw new OperationCanceledException();
                foreach (var group in groups)
                    _observedSystemBytes[group.Category] = group.Quality == "complete" ? group.Bytes : null;
                return new { groups = groups.Select(group => new
                {
                    group.Category, group.SourcePath, group.Bytes, group.Quality, group.Reason,
                    riskMeta = CleanupRiskCatalog.ForSystem(group.Category)
                }).ToArray() };
            }
        }
        finally
        {
            lock (_gate)
            {
                _reading = null;
                _busy = false;
                read.Dispose();
            }
        }
    }

    private (Target[] Rows, string? Issue, IReadOnlyList<TempPreviewGroup>? Groups) ReadRows(bool recovery,
        int ageDays, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (recovery)
        {
            var list = _recovery.List();
            string? issue = list.Failure;
            if (list.Items.Count > MaxRecoveryRows)
                issue = (issue is null ? "" : issue + " ") + "暂存清单只显示前 10000 项；处理后可刷新查看其余项目。";
            return (list.Items.Take(MaxRecoveryRows).Select(item =>
            {
                token.ThrowIfCancellationRequested();
                return new Target(new(Opaque(), item.Name, item.OriginalPath, Exact(item.Bytes), item.StagedUtc,
                    _tiered ? CategoryName(item.Rule) : null, CleanupRiskCatalog.Staged),
                    item.Bytes, null, item);
            }).ToArray(), issue, null);
        }
        var scan = _tiered ? _preview.ScanTiered(ageDays, token, includeSoftwareCaches: _includeSoftwareCaches) : _preview.Scan(token);
        return (scan.Items.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            string? category = item.Witness is { } witness ? CategoryName(witness.Rule) : null;
            return new Target(new(Opaque(), item.Name, item.FullPath, Exact(item.Bytes), item.LastWriteUtc,
                category, CleanupRiskCatalog.ForPreview(category, true)),
                item.Bytes, item, null);
        }).ToArray(), scan.Failure, _tiered ? scan.Groups : null);
    }

    private object Prepare(Mode mode, string[] ids, CancellationToken caller)
    {
        lock (_gate)
        {
            RequireIdle(caller);
            _confirmation = null;
            var rows = SelectRows(mode != Mode.Stage);
            var items = ids.Select(id => rows.TryGetValue(id, out var target) ? target :
                throw new InvalidOperationException("所选项已失效，请刷新后重新选择。")).ToArray();
            var token = Opaque();
            _confirmation = new(mode, token, items);
            return new { action = WireMode(mode), ids, token };
        }
    }

    private object Cancel(string token, CancellationToken caller)
    {
        lock (_gate)
        {
            RequireOpen(caller);
            bool cancelled = _confirmation?.Token == token;
            if (cancelled) _confirmation = null;
            return new { token, cancelled };
        }
    }

    private async Task<object> CommitAsync(string token, CancellationToken caller)
    {
        Confirmation confirmed;
        object view;
        lock (_gate)
        {
            RequireIdle(caller);
            if (_confirmation is not { } current || current.Token != token)
                throw new InvalidOperationException("确认已失效，请重新选择。");
            confirmed = current;
            _confirmation = null; // One use, reserved before starting native work.
            view = _view;
            _busy = true;
        }
        try
        {
            Batch batch = await Task.Run(() =>
            {
                lock (_gate)
                {
                    caller.ThrowIfCancellationRequested();
                    if (_disposed || _view != view) throw new OperationCanceledException();
                    if (confirmed.Mode == Mode.Stage)
                    {
                        _riskGroups.Clear();
                        // Even a skipped row now needs another scan before reuse.
                        if (_tiered) _previewRows.Clear();
                        else foreach (var item in confirmed.Items) _previewRows.Remove(item.Row.Id);
                    }
                    else if (confirmed.Mode == Mode.Restore) { _previewRows.Clear(); _riskGroups.Clear(); }

                    // Require a fresh recovery list/witness after every mutation.
                    _recoveryRows.Clear();
                }

                // After entering the backend, keep a truthful receipt even if
                // the web view closes. Do not start remaining stage items on
                // behalf of a departed view.
                return RunBatch(confirmed, view, caller);
            }).ConfigureAwait(false);

            lock (_gate)
            {
                if (!_disposed) _history.Add(batch);
                return new { token, batch };
            }
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    private bool IsCurrent(object view, CancellationToken caller)
    {
        lock (_gate) return !_disposed && _view == view && !caller.IsCancellationRequested;
    }

    private Dictionary<string, Target> SelectRows(bool recovery) => recovery ? _recoveryRows : _previewRows;

    internal CleanupAiTarget? GetCleanupAiTarget(string id)
    {
        lock (_gate)
        {
            if (_disposed || _busy) return null;
            if (_riskGroups.TryGetValue(id, out var group)) return group;
            if (_previewRows.TryGetValue(id, out var preview))
                return new(id, preview.Row.Category ?? "userTemp", preview.Row.Name, preview.Row.Bytes,
                    (int)Math.Clamp((DateTimeOffset.UtcNow - preview.Row.Time).TotalDays, 0, 365_000),
                    "用户手动扫描；固定本机缓存规则", preview.Row.RiskMeta);
            if (_recoveryRows.TryGetValue(id, out var copy))
                return new(id, copy.Row.Category ?? "staged", copy.Row.Name, copy.Row.Bytes, null,
                    "FolderLens 暂存清单", copy.Row.RiskMeta);
            return null;
        }
    }

    internal string? GetObservedSystemBytes(string category)
    {
        lock (_gate) return _observedSystemBytes.GetValueOrDefault(category);
    }

    private void RequireOpen(CancellationToken caller)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        caller.ThrowIfCancellationRequested();
    }

    private void RequireIdle(CancellationToken caller)
    {
        RequireOpen(caller);
        if (_busy) throw new InvalidOperationException("临时文件操作正在处理，请稍后再试。");
    }

    internal void InvalidateView()
    {
        lock (_gate)
        {
            if (!_disposed) InvalidateUnderLock();
        }
    }

    private void InvalidateUnderLock()
    {
        _view = new();
        _confirmation = null;
        _previewRows.Clear();
        _recoveryRows.Clear();
        _riskGroups.Clear();
        _observedSystemBytes.Clear();
        _reading?.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            InvalidateUnderLock();
            _history.Clear();
        }
    }

    private static string Opaque() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private static string Exact(decimal value) => value.ToString(CultureInfo.InvariantCulture);
    private static string WireMode(Mode mode) => mode switch { Mode.Stage => "stage", Mode.Restore => "restore", _ => "purge" };
}
