using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderLens;

internal enum NetworkRateState { Started, Cancelled, Unavailable, UntrustedLocation }
internal sealed record NetworkRateStart(NetworkRateState State, string Message);
internal sealed record DesktopNetworkFeed(Func<CancellationToken, NetworkView> Read, Action Close)
{
    internal Func<CancellationToken, DesktopEtwStatus>? PreflightInstall { get; init; }
    internal Func<CancellationToken, Task<NetworkRateStart>>? EnableRates { get; init; }
}

internal sealed partial class DesktopNetworkSession : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<DesktopNetworkFeed> _createFeed;
    private readonly Func<AppNetworkRow, CancellationToken, ContentsFolder> _verifyFolder;
    private readonly Action<ContentsFolder, CancellationToken> _openFolder;
    private readonly Action<string, CancellationToken> _copy;
    private readonly HashSet<string> _retiredViews = new(StringComparer.Ordinal);
    private readonly Queue<string> _retiredOrder = new();
    private Task<bool> _lastDrain = Task.FromResult(true);
    private View? _view;
    private bool _disposed;
    private DiagnosticNetworkSnapshot? _diagnostic;

    private sealed class View(string id, Task<bool> predecessor)
    {
        internal string Id { get; } = id;
        internal Task<bool> Predecessor { get; } = predecessor;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal TaskCompletionSource<bool> Drain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DesktopNetworkFeed? Feed { get; set; }
        internal Dictionary<string, RowTarget> Rows { get; set; } = new(StringComparer.Ordinal);
        internal Dictionary<(int, long), RowTarget> Identities { get; set; } = [];
        internal int Workers { get; set; }
        internal bool Reading { get; set; }
        internal bool Retired { get; set; }
        internal bool Closing { get; set; }
        internal NetworkView? Latest { get; set; }
        internal Dictionary<ulong, string> Adapters { get; set; } = [];
        internal string? AdapterId { get; set; }
        internal (string Token, long Created)? RateConsent { get; set; }
        internal string? ElevationNote { get; set; }
        internal bool InstallPreflightStarted { get; set; }
        internal DesktopEtwStatus? InstallPreflightResult { get; set; }
        internal bool Enabling { get; set; }
    }

    private sealed class RowTarget(AppNetworkRow row)
    {
        internal string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        internal AppNetworkRow Row { get; set; } = row;
        internal ContentsFolder? VerifiedFolder { get; set; }
        internal bool Opening { get; set; }
    }

    private sealed class Work(View view, CancellationTokenSource cancellation)
    {
        internal View View { get; } = view;
        internal CancellationToken Token => cancellation.Token;
        internal void Dispose() => cancellation.Dispose();
    }

    private sealed record WirePoint(double ageSeconds, double? upBps, double? downBps);
    private sealed record WireRow(string id, int pid, string name, double? upBps, double? downBps,
        int? tcpConnections, WirePoint[] trend, string? sessionUpBytes, string? sessionDownBytes, DateTimeOffset? observedSince);
    private sealed record WireSnapshot(string viewId, string mode, double? upBps, double? downBps,
        WirePoint[] machineTrend, string machineNote, string appsNote, List<WireRow> rows, List<object> adapters,
        string? adapterId, bool canRequestElevation, string elevationNote,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? elevationReason);
    private sealed record Request(string ViewId, string? Id, string? Field, string? AdapterId, string? Token);

    internal DesktopNetworkSession(Func<DesktopNetworkFeed> createFeed,
        Func<AppNetworkRow, CancellationToken, ContentsFolder> verifyFolder,
        Action<ContentsFolder, CancellationToken> openFolder, Action<string, CancellationToken> copy)
    {
        _createFeed = createFeed;
        _verifyFolder = verifyFolder;
        _openFolder = openFolder;
        _copy = copy;
    }

    internal Task<object> ExecuteAsync(string op, JsonElement args, CancellationToken token)
    {
        if (op is not ("network.start" or "network.sample" or "network.stop" or
            "network.inspect" or "network.openFolder" or "network.copy" or
            "network.adapter" or "network.prepareRates" or "network.enableRates"))
            throw new ArgumentException("没有这个网络操作。");

        Request request = ReadArgs(op, args);
        return op switch
        {
            "network.start" => SampleAsync(request.ViewId, start: true, token),
            "network.sample" => SampleAsync(request.ViewId, start: false, token),
            "network.stop" => StopAsync(request.ViewId, token),
            "network.adapter" => Task.FromResult(SelectAdapter(request.ViewId, request.AdapterId, token)),
            "network.prepareRates" => Task.FromResult(PrepareRates(request.ViewId, token)),
            "network.enableRates" => EnableRatesAsync(request.ViewId, request.Token!, token),
            _ => RowActionAsync(op, request, token)
        };
    }

    private static Request ReadArgs(string op, JsonElement args)
    {
        bool needsRow = op is "network.inspect" or "network.openFolder" or "network.copy";
        bool needsField = op == "network.copy";
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        string? viewId = null, id = null, field = null, adapterId = null, consent = null;
        bool adapterSeen = false;
        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (op == "network.adapter" && property.NameEquals("adapterId") && !adapterSeen)
            {
                adapterSeen = true;
                if (property.Value.ValueKind == JsonValueKind.Null) continue;
                if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } candidate ||
                    !IsId(candidate)) throw InvalidArgs();
                adapterId = candidate;
                continue;
            }
            if (property.Value.ValueKind != JsonValueKind.String) throw InvalidArgs();
            string value = property.Value.GetString()!;
            if (property.NameEquals("viewId") && viewId is null && IsId(value)) viewId = value;
            else if (property.NameEquals("id") && needsRow && id is null && IsId(value)) id = value;
            else if (property.NameEquals("field") && needsField && field is null && value is ("name" or "pid" or "summary"))
                field = value;
            else if (op == "network.enableRates" && property.NameEquals("token") && consent is null && IsId(value))
                consent = value;
            else throw InvalidArgs();
        }
        if (viewId is null || (needsRow && id is null) || (needsField && field is null) ||
            (op == "network.adapter" && !adapterSeen) || (op == "network.enableRates" && consent is null)) throw InvalidArgs();
        return new(viewId, id, field, adapterId, consent);
    }

    private static ArgumentException InvalidArgs() => new("网络操作参数无效。");
    private static bool IsId(string value) => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task<object> SampleAsync(string viewId, bool start, CancellationToken token)
    {
        Work work;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (start)
            {
                if (_view?.Id == viewId || _retiredViews.Contains(viewId))
                    throw new InvalidOperationException("这次网络视图已使用，请重新开始采样。");
                RetireCurrent();
                _view = new View(viewId, _lastDrain);
            }
            View view = RequireView(viewId);
            if (view.Reading) throw new InvalidOperationException("正在读取网络样本。");
            view.Reading = true;
            work = Begin(view, token);
        }

        try
        {
            if (!await work.View.Predecessor.WaitAsync(work.Token).ConfigureAwait(false))
                throw new InvalidOperationException("上次网络采样未能正常关闭，请重新打开 FolderLens。");
            var observed = await Task.Run(() =>
            {
                work.Token.ThrowIfCancellationRequested();
                var feed = work.View.Feed ??= _createFeed();
                NetworkView snapshot = feed.Read(work.Token);
                work.Token.ThrowIfCancellationRequested();
                var preflight = CheckInstallOnce(work, feed, snapshot);
                return (Snapshot: snapshot, Diagnostic: CreateDiagnosticSnapshot(snapshot), Preflight: preflight);
            }, work.Token).ConfigureAwait(false);

            lock (_gate)
            {
                RequireLive(work);
                var snapshot = observed.Snapshot;
                if (observed.Preflight is { } result) work.View.InstallPreflightResult = result;
                work.View.Latest = snapshot;
                if (snapshot.AppsMode == AppNetworkMode.Traffic)
                    work.View.ElevationNote = null;
                if (!CanRequestRates(work.View)) work.View.RateConsent = null;
                object response = Publish(work.View, snapshot);
                _diagnostic = observed.Diagnostic;
                return response;
            }
        }
        finally
        {
            lock (_gate)
            {
                work.View.Reading = false;
                End(work);
            }
        }
    }

    internal bool HasDiagnosticSnapshot { get { lock (_gate) return _diagnostic is not null; } }

    internal DiagnosticNetworkSnapshot? GetDiagnosticSnapshot()
    {
        lock (_gate)
            return _diagnostic is { } snapshot ? snapshot with { Rows = [.. snapshot.Rows] } : null;
    }

    private static DiagnosticNetworkSnapshot CreateDiagnosticSnapshot(NetworkView snapshot)
    {
        string mode = NetworkModeLabel(snapshot.AppsMode);
        bool rates = snapshot.AppsMode == AppNetworkMode.Traffic;
        DiagnosticNetworkEntry[] rows = mode == "unavailable" ? [] : snapshot.Apps.Where(row => row.Pid > 0)
            .Select(row => new DiagnosticNetworkEntry(string.IsNullOrWhiteSpace(row.Name) ? "名称未知" : row.Name,
                rates ? ValidRate(row.UpBps) : null, rates ? ValidRate(row.DownBps) : null,
                row.EstablishedTcpConnections is >= 0 ? row.EstablishedTcpConnections : null))
            .Where(row => row.UploadRate is > 0 || row.DownloadRate is > 0 || row.TcpConnections is > 0)
            .OrderByDescending(row => (row.UploadRate ?? 0) / 2 + (row.DownloadRate ?? 0) / 2)
            .ThenByDescending(row => row.TcpConnections)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Take(10).ToArray();
        double? up = ValidRate(snapshot.UpBps), down = ValidRate(snapshot.DownBps);
        bool partial = mode == "unavailable" || up is null || down is null || snapshot.MachineIssue is not null ||
            snapshot.AppsIssue is not null ||
            (rates && (snapshot.AppsRateIssue is not null || rows.Any(row => row.UploadRate is null || row.DownloadRate is null)));
        return new(rows, mode, partial, up, down);
    }

    private static string NetworkModeLabel(AppNetworkMode mode) => mode switch
    {
        AppNetworkMode.Traffic => "traffic",
        AppNetworkMode.TcpConnections => "tcp",
        _ => "unavailable"
    };

    private static object Publish(View view, NetworkView snapshot)
    {
        bool rates = snapshot.AppsMode == AppNetworkMode.Traffic;
        string mode = NetworkModeLabel(snapshot.AppsMode);
        var targets = new Dictionary<string, RowTarget>(StringComparer.Ordinal);
        var identities = new Dictionary<(int, long), RowTarget>();
        var rows = new List<WireRow>();
        if (mode != "unavailable")
        {
            foreach (AppNetworkRow source in snapshot.Apps)
            {
                if (source.Pid <= 0) continue;
                AppNetworkRow row = source with
                {
                    Name = string.IsNullOrWhiteSpace(source.Name) ? "名称未知" : source.Name,
                    UpBps = rates ? ValidRate(source.UpBps) : null,
                    DownBps = rates ? ValidRate(source.DownBps) : null,
                    EstablishedTcpConnections = source.EstablishedTcpConnections is >= 0 ? source.EstablishedTcpConnections : null
                };
                var key = (row.Pid, row.StartKey);
                RowTarget target;
                if (row.StartKey > 0 && view.Identities.TryGetValue(key, out RowTarget? existing) &&
                    string.Equals(existing.Row.Name, row.Name, StringComparison.OrdinalIgnoreCase))
                    target = existing;
                else
                    target = new RowTarget(row);
                if (!targets.TryAdd(target.Id, target)) continue;
                if (row.StartKey > 0) identities[key] = target;
                target.Row = row;
                DateTimeOffset? observed = rates && row.StartKey > 0 ? row.ObservedSince : null;
                rows.Add(new(target.Id, row.Pid, row.Name, row.UpBps, row.DownBps, row.EstablishedTcpConnections,
                    rates ? Points(row.Trend) : [], observed is null ? null : ExactBytes(row.SessionUpBytes),
                    observed is null ? null : ExactBytes(row.SessionDownBytes), observed));
            }
        }
        view.Rows = targets;
        view.Identities = identities;
        return ProjectMachine(view, snapshot, mode, rows);
    }

    private static object ProjectMachine(View view, NetworkView snapshot, string mode, List<WireRow> rows)
    {
        var keys = new Dictionary<ulong, string>();
        var adapters = new List<object>();
        NetworkAdapterView? selected = null;
        foreach (var adapter in snapshot.Adapters.Take(128))
        {
            if (adapter.InterfaceKey == 0 || keys.ContainsKey(adapter.InterfaceKey) || string.IsNullOrWhiteSpace(adapter.Name)) continue;
            if (!view.Adapters.TryGetValue(adapter.InterfaceKey, out string? id)) id = OpaqueId();
            keys.Add(adapter.InterfaceKey, id);
            adapters.Add(new { id, name = adapter.Name, isVirtual = adapter.IsVirtual });
            if (id == view.AdapterId) selected = adapter;
        }
        view.Adapters = keys;
        bool detached = view.AdapterId is not null && selected is null;
        if (detached) view.AdapterId = null;
        string machineNote = selected is not null
            ? "仅此网卡，含局域网；不代表公网速率。"
            : detached ? "所选网卡不再可用，已切回全部活跃网卡。 " + snapshot.MachineNote : snapshot.MachineNote;
        return new WireSnapshot(view.Id, mode,
            ValidRate(selected is null ? snapshot.UpBps : selected.UpBps),
            ValidRate(selected is null ? snapshot.DownBps : selected.DownBps),
            Points(selected is null ? snapshot.MachineTrend : selected.Trend), machineNote, snapshot.AppsNote,
            rows, adapters, view.AdapterId, CanRequestRates(view), view.ElevationNote ?? "",
            mode == "tcp" && view.InstallPreflightResult == DesktopEtwStatus.UntrustedLocation ? "untrustedLocation" : null);
    }

    private static string? ExactBytes(ulong? bytes) => bytes?.ToString(CultureInfo.InvariantCulture);
    private static string OpaqueId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static WirePoint[] Points(IReadOnlyList<NetPoint> trend) => trend
        .Where(point => double.IsFinite(point.AgeSeconds) && point.AgeSeconds is >= 0 and <= NetworkMeter.TrendSeconds)
        .Select(point => new WirePoint(point.AgeSeconds, ValidRate(point.UpBps), ValidRate(point.DownBps))).ToArray();
    private static double? ValidRate(double? rate) => rate is double value && double.IsFinite(value) && value >= 0 ? value : null;

    private async Task<object> StopAsync(string viewId, CancellationToken token)
    {
        Task<bool> drain;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_view?.Id != viewId) return new { viewId, stopped = false };
            RetireCurrent();
            drain = _lastDrain;
        }
        return new { viewId, stopped = await drain.WaitAsync(token).ConfigureAwait(false) };
    }

    internal void InvalidateView()
    {
        lock (_gate) RetireCurrent();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _diagnostic = null;
            RetireCurrent();
        }
    }

    private View RequireView(string id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _view?.Id == id ? _view : throw new InvalidOperationException("网络视图已结束，请重新开始采样。");
    }

    private void RequireLive(Work work, RowTarget? target = null)
    {
        work.Token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_view, work.View)) throw new OperationCanceledException(work.Token);
        if (target is not null && (!work.View.Rows.TryGetValue(target.Id, out RowTarget? latest) || latest != target))
            throw new InvalidOperationException("这条进程记录已失效，请重新选择。");
    }

    private static Work Begin(View view, CancellationToken token)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, view.Lifetime.Token);
        view.Workers++;
        return new(view, cancellation);
    }

    private void End(Work work)
    {
        work.Dispose();
        work.View.Workers--;
        ScheduleClose(work.View);
    }

    private void RetireCurrent()
    {
        if (_view is not { } previous) return;
        _view = null;
        previous.Retired = true;
        _retiredViews.Add(previous.Id);
        _retiredOrder.Enqueue(previous.Id);
        if (_retiredOrder.Count > 128) _retiredViews.Remove(_retiredOrder.Dequeue());
        previous.Rows.Clear();
        previous.Identities.Clear();
        previous.Adapters.Clear();
        previous.Latest = null;
        previous.RateConsent = null;
        _lastDrain = previous.Drain.Task;
        previous.Lifetime.Cancel();
        ScheduleClose(previous);
    }

    private static void ScheduleClose(View view)
    {
        if (!view.Retired || view.Workers != 0 || view.Closing) return;
        view.Closing = true;
        _ = Task.Run(async () =>
        {
            bool closed = false;
            try
            {
                bool previousClosed = await view.Predecessor.ConfigureAwait(false);
                view.Feed?.Close();
                closed = previousClosed;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
            finally
            {
                view.Feed = null;
                view.Lifetime.Dispose();
                view.Drain.TrySetResult(closed);
            }
        });
    }
}
