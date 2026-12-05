using System.Globalization;
using System.Text.Json;

namespace FolderLens;

internal enum MaintenanceTool { Dism, Compact, PowerCfg }
internal enum MaintenanceAction { Analyze, Cleanup, CompactEnable, CompactDisable, HibernateOff, HibernateReduced, HibernateOn }
internal sealed record MaintenanceCommand(MaintenanceTool Tool, string[] Args, bool Elevated);
internal sealed record MaintenanceProcessResult(string Status, int? ExitCode, string? Output = null);
internal sealed record MaintenanceSnapshot(MaintenanceComponentAnalysis Component, string CompactOs, MaintenanceHibernation Hibernate);
internal sealed record MaintenanceReceipt(string Token, string Operation, string Outcome, MaintenanceSnapshot Status, string? DeltaBytes, int? ExitCode);

// No WebView data reaches a process path, working directory or command line.
// Cancellation is only cancellation of observation/authorization, never a kill.
internal sealed class SystemMaintenanceService(
    Func<MaintenanceCommand, Func<bool>, Action<string>, Task<MaintenanceProcessResult>> run,
    Func<MaintenanceHibernation> readHibernation,
    Func<(string Volume, ulong Free)?> readCapacity,
    Func<MaintenanceAction, bool> confirmNative,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(90);
    private static readonly MaintenanceComponentAnalysis NoAnalysis = new(null, null);
    private static readonly MaintenanceHibernation UnknownHibernate = new("unknown", null, "unknown");
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private MaintenanceSnapshot _status = new(NoAnalysis, "unknown", UnknownHibernate);
    private object _view = new();
    private Grant? _grant;
    private Flight? _active;

    private sealed record Grant(MaintenanceAction Action, string Token, long Issued);
    private sealed class Flight(string requestId, object view, bool commit)
    {
        internal string RequestId { get; } = requestId;
        internal object View { get; } = view;
        internal bool Commit { get; } = commit;
        internal bool LaunchAuthorized { get; set; }
        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal MaintenanceSnapshot GetObservedStatus() { lock (_gate) return _status; }

    internal void InvalidateView()
    {
        lock (_gate)
        {
            _grant = null;
            _view = new();
            _active?.Stopped.TrySetResult();
        }
    }

    internal async Task<object> ExecuteAsync(string operation, JsonElement args, string requestId, Action<string> progress,
        CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        string property = operation switch
        {
            "maintenance.query" or "maintenance.prepare" => "operation",
            "maintenance.cancel" or "maintenance.commit" => "token",
            "maintenance.stopWaiting" => "requestId",
            _ => throw new ArgumentException("没有这个系统维护操作。")
        };
        string value = ReadArgument(args, property);
        switch (operation)
        {
            case "maintenance.query":
                if (value is not ("compactos.query" or "hibernate.status")) throw InvalidArguments();
                return await QueryAsync(value, requestId, stop);
            case "maintenance.prepare":
                if (ParseAction(value) is not { } action) throw InvalidArguments();
                lock (_gate)
                {
                    RequireIdle(stop);
                    _grant = new(action, Guid.NewGuid().ToString("N"), _clock.GetTimestamp());
                    return new { operation = value, token = _grant.Token };
                }
            case "maintenance.cancel":
                if (!IsToken(value)) throw InvalidArguments();
                lock (_gate)
                {
                    bool cancelled = _grant?.Token == value;
                    if (cancelled) _grant = null;
                    return new { token = value, cancelled };
                }
            case "maintenance.stopWaiting":
                if (!Guid.TryParseExact(value, "D", out Guid id) || value != id.ToString("D")) throw InvalidArguments();
                lock (_gate)
                {
                    bool stopped = _active is { Commit: true } flight && flight.RequestId == value && flight.View == _view;
                    if (stopped) _active!.Stopped.TrySetResult();
                    return new { stopped };
                }
            default:
                if (!IsToken(value)) throw InvalidArguments();
                return await CommitAsync(value, requestId, progress, stop);
        }
    }

    private async Task<object> QueryAsync(string operation, string requestId, CancellationToken stop)
    {
        Flight flight;
        lock (_gate)
        {
            RequireIdle(stop);
            _grant = null;
            _active = flight = new(requestId, _view, commit: false);
        }
        using var registration = stop.Register(() => Stop(flight));
        try
        {
            return await Task.Run(async () =>
            {
                if (operation == "compactos.query")
                {
                    var compact = await ReadCompactAsync(() => IsCurrent(flight)).ConfigureAwait(false);
                    lock (_gate) _status = _status with { CompactOs = compact };
                }
                else
                {
                    var hibernate = SafeReadHibernation();
                    lock (_gate) _status = _status with { Hibernate = hibernate };
                }
                lock (_gate)
                {
                    if (!IsCurrent(flight)) throw new OperationCanceledException(stop);
                    return new { operation, status = _status };
                }
            }).ConfigureAwait(false);
        }
        finally { Finish(flight); }
    }

    private async Task<MaintenanceReceipt> CommitAsync(string token, string requestId, Action<string> progress, CancellationToken stop)
    {
        Grant grant;
        Flight flight;
        lock (_gate)
        {
            RequireIdle(stop);
            if (_grant is not { } pending || pending.Token != token || !IsRecent(pending))
                throw new InvalidOperationException("系统维护确认已失效，请重新确认。");
            grant = pending;
            _grant = null;
            _active = flight = new(requestId, _view, commit: true);
        }
        using var registration = stop.Register(() => Stop(flight));
        Task<MaintenanceReceipt> work = RunCommitAsync(grant, flight, progress);
        await Task.WhenAny(work, flight.Stopped.Task).ConfigureAwait(false);
        if (work.IsCompleted) return await work.ConfigureAwait(false);
        // RunCommitAsync owns the flight until the OS process exits, even if there is no UI receiver.
        return Receipt(grant, "cancelled");
    }

    private async Task<MaintenanceReceipt> RunCommitAsync(Grant grant, Flight flight, Action<string> progress)
    {
        try
        {
            // Stay on the host UI thread for native confirmation, but outside WebView2's callback.
            await Task.Yield();
            if (!IsCurrent(flight) || !IsRecent(grant) || !confirmNative(grant.Action)) return Receipt(grant, "cancelled");
            return await Task.Run(async () =>
            {
                if (!IsCurrent(flight) || !IsRecent(grant)) return Receipt(grant, "cancelled");
                var before = SafeCapacity();
                var result = await run(Command(grant.Action), () => Authorize(flight, grant), progress).ConfigureAwait(false);
                if (result.Status != "exited" || result.ExitCode is null)
                    return Receipt(grant, result.Status switch
                    {
                        "notStarted" => "cancelled", "denied" => "denied", "unavailable" => "unavailable",
                        "untrustedLocation" when grant.Action == MaintenanceAction.Analyze => "untrustedLocation",
                        _ => "failed"
                    });

                progress("Windows 工具已退出，正在重新读取状态和系统盘可用空间…");
                int code = result.ExitCode.Value;
                bool confirmed = await RefreshAsync(grant.Action, code, result.Output).ConfigureAwait(false);
                var after = SafeCapacity();
                string? delta = before is { } old && after is { } next && old.Volume == next.Volume ?
                    ((decimal)next.Free - old.Free).ToString(CultureInfo.InvariantCulture) : null;
                return Receipt(grant, code switch
                {
                    3010 or 1641 => "rebootRequired", 0 => confirmed ? "completed" : "unverified", _ => "failed"
                }, delta, code);
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return Receipt(grant, "unavailable");
        }
        finally { Finish(flight); }
    }

    private bool Authorize(Flight flight, Grant grant)
    {
        lock (_gate)
        {
            if (!IsCurrent(flight) || !IsRecent(grant) || flight.LaunchAuthorized) return false;
            flight.LaunchAuthorized = true;
            // The launch handoff is the point of no return. The old status must not survive it.
            _status = grant.Action switch
            {
                MaintenanceAction.Analyze or MaintenanceAction.Cleanup => _status with { Component = NoAnalysis },
                MaintenanceAction.CompactEnable or MaintenanceAction.CompactDisable => _status with { CompactOs = "unknown" },
                _ => _status with { Hibernate = UnknownHibernate with { Battery = _status.Hibernate.Battery } }
            };
            return true;
        }
    }

    private async Task<bool> RefreshAsync(MaintenanceAction action, int exitCode, string? output)
    {
        switch (action)
        {
            case MaintenanceAction.Analyze:
                var analysis = exitCode == 0 ? SystemMaintenanceObservations.ParseDism(output) : NoAnalysis;
                lock (_gate) _status = _status with { Component = analysis };
                return analysis is { Recommended: not null, EstimatedBytes: not null };
            case MaintenanceAction.Cleanup:
                // A fresh DISM analysis requires its own confirmation; do not rerun it here.
                return exitCode == 0;
            case MaintenanceAction.CompactEnable or MaintenanceAction.CompactDisable:
                var compact = await ReadCompactAsync(() => true).ConfigureAwait(false);
                lock (_gate) _status = _status with { CompactOs = compact };
                return compact == (action == MaintenanceAction.CompactEnable ? "enabled" : "disabled");
            default:
                var hibernate = SafeReadHibernation();
                lock (_gate) _status = _status with { Hibernate = hibernate };
                if (SystemMaintenanceObservations.HasPowerCfgError(output)) return false;
                return action switch
                {
                    MaintenanceAction.HibernateOff => hibernate.State == "absent",
                    MaintenanceAction.HibernateOn => hibernate.State == "present",
                    MaintenanceAction.HibernateReduced => hibernate is { State: "present", Mode: "reduced" },
                    _ => false
                };
        }
    }

    private async Task<string> ReadCompactAsync(Func<bool> allow)
    {
        var result = await run(new(MaintenanceTool.Compact, ["/CompactOS:query"], false), allow, _ => {}).ConfigureAwait(false);
        return result is { Status: "exited", ExitCode: 0 } ? SystemMaintenanceObservations.ParseCompact(result.Output) : "unknown";
    }

    private (string Volume, ulong Free)? SafeCapacity()
    {
        try { return readCapacity(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    private MaintenanceHibernation SafeReadHibernation()
    {
        try { return readHibernation(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return UnknownHibernate; }
    }

    private MaintenanceReceipt Receipt(Grant grant, string outcome, string? delta = null, int? exitCode = null)
    {
        lock (_gate) return new(grant.Token, OperationName(grant.Action), outcome, _status, delta, exitCode);
    }

    private void Stop(Flight flight) { lock (_gate) flight.Stopped.TrySetResult(); }
    private void Finish(Flight flight) { lock (_gate) if (_active == flight) _active = null; }
    private bool IsCurrent(Flight flight)
    {
        lock (_gate) return _active == flight && _view == flight.View && !flight.Stopped.Task.IsCompleted;
    }
    private bool IsRecent(Grant grant) => _clock.GetElapsedTime(grant.Issued) < Lifetime;

    private void RequireIdle(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (_active is not null) throw new InvalidOperationException("上一项系统维护尚未结束，不会重复运行。");
    }

    private static string ReadArgument(JsonElement args, string key)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArguments();
        var fields = args.EnumerateObject();
        if (!fields.MoveNext() || !fields.Current.NameEquals(key) || fields.Current.Value.ValueKind != JsonValueKind.String ||
            fields.Current.Value.GetString() is not { Length: >= 1 and <= 36 } result || fields.MoveNext()) throw InvalidArguments();
        return result;
    }

    private static bool IsToken(string value) => value.Length == 32 && value.All(ch => char.IsAsciiDigit(ch) || ch is >= 'a' and <= 'f');
    private static ArgumentException InvalidArguments() => new("系统维护参数无效。");

    private static MaintenanceAction? ParseAction(string action) => action switch
    {
        "winsxs.analyze" => MaintenanceAction.Analyze, "winsxs.cleanup" => MaintenanceAction.Cleanup,
        "compactos.enable" => MaintenanceAction.CompactEnable, "compactos.disable" => MaintenanceAction.CompactDisable,
        "hibernate.off" => MaintenanceAction.HibernateOff, "hibernate.reduced" => MaintenanceAction.HibernateReduced,
        "hibernate.on" => MaintenanceAction.HibernateOn, _ => null
    };

    private static string OperationName(MaintenanceAction action) => action switch
    {
        MaintenanceAction.Analyze => "winsxs.analyze", MaintenanceAction.Cleanup => "winsxs.cleanup",
        MaintenanceAction.CompactEnable => "compactos.enable", MaintenanceAction.CompactDisable => "compactos.disable",
        MaintenanceAction.HibernateOff => "hibernate.off", MaintenanceAction.HibernateReduced => "hibernate.reduced",
        MaintenanceAction.HibernateOn => "hibernate.on", _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static MaintenanceCommand Command(MaintenanceAction action) => action switch
    {
        MaintenanceAction.Analyze => new(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"], true),
        MaintenanceAction.Cleanup => new(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/StartComponentCleanup"], true),
        MaintenanceAction.CompactEnable => new(MaintenanceTool.Compact, ["/CompactOS:always"], true),
        MaintenanceAction.CompactDisable => new(MaintenanceTool.Compact, ["/CompactOS:never"], true),
        MaintenanceAction.HibernateOff => new(MaintenanceTool.PowerCfg, ["/hibernate", "off"], true),
        MaintenanceAction.HibernateReduced => new(MaintenanceTool.PowerCfg, ["/h", "/type", "reduced"], true),
        MaintenanceAction.HibernateOn => new(MaintenanceTool.PowerCfg, ["/hibernate", "on"], true),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}
