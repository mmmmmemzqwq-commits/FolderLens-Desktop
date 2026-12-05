using System.Diagnostics;

namespace FolderLens;

internal enum AppNetworkMode { Unspecified, Traffic, TcpConnections, Unavailable }
internal enum AppTrafficObserverState { Waiting, Ready, Interrupted, PermissionDenied, Unavailable, Unsupported }

internal sealed record AppTrafficCounter(int Pid, long StartKey, string Name, ulong? Uploaded, ulong? Downloaded)
{
    internal int? EstablishedTcpConnections { get; init; }
}

internal sealed record AppTrafficReading(IReadOnlyList<AppTrafficCounter> Rows, string Coverage, bool Available)
{
    internal AppNetworkMode Mode { get; init; }
    internal string? RateIssue { get; init; }
    internal string? Issue { get; init; }
    internal bool CanRequestElevation { get; init; }
    internal AppTrafficObserverState ObserverState { get; init; }
}

internal sealed partial class AppTrafficSource : IDisposable
{
    private const int MaxProcesses = 2048;
    private const string EtwCoverage = "Windows 网络 ETW：IPv4/IPv6 TCP、UDP 的发送/接收事件字节（非网卡线速）；不计单列的重传/复制事件及归属无法核实的流量，实时缓冲可能有延迟。";
    private readonly object gate = new();
    private readonly Dictionary<int, RunningTotal> totals = [];
    private EtwSession? session;
    private AppTrafficReading? fallback;
    private long fallbackAt;
    private long lastSampleTimestamp;
    private long lastSampleFileTime;
    private string unavailable = "网络 ETW 尚未启动。";
    private string? etwIssue;
    private bool attempted;
    private AppTrafficObserverState observerState;
    private bool disposed;

    internal AppTrafficSource() { }

    // Available=false is a discontinuity, even if read-only TCP PID rows are supplied.
    internal AppTrafficReading Read(CancellationToken token) => ReadCore(token, countersOnly: false);

    // The observer never opens files, reads process names/connection endpoints or queries TCP owners.
    internal AppTrafficReading ReadObserver(CancellationToken token) => ReadCore(token, countersOnly: true);

    private AppTrafficReading ReadCore(CancellationToken token, bool countersOnly)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (disposed) return new([], "进程流量监视已关闭。", false) { ObserverState = AppTrafficObserverState.Unavailable };

            if (!attempted)
            {
                attempted = true;
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
                {
                    session = EtwSession.TryStart(out unavailable, out bool denied);
                    observerState = session is not null ? AppTrafficObserverState.Waiting :
                        denied ? AppTrafficObserverState.PermissionDenied : AppTrafficObserverState.Unavailable;
                }
                else
                {
                    observerState = AppTrafficObserverState.Unsupported;
                    unavailable = "此 Windows 版本不支持所需的网络 ETW 实时接口。";
                }
                if (session is null)
                    etwIssue = unavailable;
            }

            if (session is { } active)
            {
                var elapsed = Stopwatch.GetTimestamp();
                long now = DateTime.UtcNow.ToFileTimeUtc();
                TimeSpan sinceLast = lastSampleTimestamp == 0 ? TimeSpan.Zero :
                    Stopwatch.GetElapsedTime(lastSampleTimestamp, elapsed);
                long wallElapsed = now - lastSampleFileTime;
                bool clockJump = lastSampleTimestamp != 0 && (wallElapsed <= 0 ||
                    Math.Abs(wallElapsed - sinceLast.Ticks) > TimeSpan.TicksPerSecond);
                bool timeGap = sinceLast > TimeSpan.FromSeconds(12);
                lastSampleTimestamp = elapsed;
                lastSampleFileTime = now;

                // Take a callback boundary first and query health only after that boundary.
                var batch = active.TakeBatch();
                bool healthy = active.CheckHealth(out bool lost, out string issue);
                if (clockJump || !healthy)
                {
                    active.Dispose();
                    session = null;
                    observerState = AppTrafficObserverState.Unavailable;
                    totals.Clear();
                    unavailable = clockJump ? "系统时钟已调整；无法继续用本次 ETW 会话核实进程归属。" : issue;
                    etwIssue = unavailable;
                }
                else if (lost || batch.Invalid || timeGap)
                {
                    active.Reset(DateTime.UtcNow.ToFileTimeUtc());
                    observerState = AppTrafficObserverState.Interrupted;
                    totals.Clear();
                    unavailable = timeGap ? "网络 ETW 采样中断；本段速率未知。" :
                        "网络 ETW 有事件丢失、格式不支持或超出采样容量；本段速率未知。";
                    etwIssue = unavailable;
                }
                else if (!batch.ReceivedData)
                {
                    observerState = AppTrafficObserverState.Waiting;
                    unavailable = "等待可识别的网络 ETW 数据；速率暂未知。";
                    etwIssue = null;
                }
                else
                {
                    try
                    {
                        string? tcpIssue = null;
                        TcpCountSnapshot? tcp = countersOnly ? null : ReadTcpCounts(token, out tcpIssue);
                        var rows = Accumulate(batch.BytesByPid, DateTime.UtcNow.ToFileTimeUtc(), token, tcp, countersOnly);
                        fallback = null;
                        etwIssue = null;
                        return new(rows, EtwCoverage, true) { Mode = AppNetworkMode.Traffic, Issue = tcpIssue,
                            ObserverState = AppTrafficObserverState.Ready };
                    }
                    catch (OperationCanceledException)
                    {
                        active.Reset(DateTime.UtcNow.ToFileTimeUtc());
                        totals.Clear();
                        throw;
                    }
                }
            }

            if (countersOnly)
                return new([], unavailable, false) { ObserverState = observerState };
            long readTime = Stopwatch.GetTimestamp();
            if (fallback is null || Stopwatch.GetElapsedTime(fallbackAt, readTime) >= TimeSpan.FromSeconds(1))
            {
                fallback = ReadTcpOwners(token);
                fallbackAt = readTime;
            }
            return fallback with { Coverage = unavailable + " " + fallback.Coverage, RateIssue = unavailable,
                Issue = fallback.Issue ?? etwIssue, ObserverState = observerState,
                CanRequestElevation = observerState == AppTrafficObserverState.PermissionDenied };
        }
    }

    private AppTrafficCounter[] Accumulate(Dictionary<int, TrafficDelta> pending, long now, CancellationToken token,
        TcpCountSnapshot? tcp, bool countersOnly)
    {
        if (totals.Count != 0)
        {
            foreach (int pid in totals.Keys.ToArray())
            {
                token.ThrowIfCancellationRequested();
                // Recheck life before displaying an idle row. Expiration bounds the set even on
                // long-running systems, without making a new PID inherit the previous one.
                if (!pending.ContainsKey(pid) &&
                    (now - totals[pid].LastEvent > 60 * TimeSpan.TicksPerSecond ||
                     !TryReadIdentity(pid, out long start, out _, readName: false) || start != totals[pid].Start))
                    totals.Remove(pid);
            }
        }

        foreach (var (pid, delta) in pending)
        {
            token.ThrowIfCancellationRequested();
            // PID may have been reused while the ETW event was buffered. If the batch
            // straddles identities, drop it rather than attributing any event to a new owner.
            if (!TryReadIdentity(pid, out long start, out string name, readName: !countersOnly) || start >= delta.FirstEvent || delta.LastEvent > now)
            {
                totals.Remove(pid);
                continue;
            }

            if (totals.TryGetValue(pid, out var old) && old.Start == start)
            {
                totals[pid] = new(start, name,
                    old.Up + delta.Up, old.Down + delta.Down, Math.Max(old.LastEvent, delta.LastEvent));
            }
            else
            {
                if (totals.Count >= MaxProcesses)
                {
                    int oldest = totals.MinBy(static item => item.Value.LastEvent).Key;
                    totals.Remove(oldest);
                }
                totals[pid] = new(start, name, delta.Up, delta.Down, delta.LastEvent);
            }
        }

        return totals.Select(pair => new AppTrafficCounter(pair.Key,
            pair.Value.Start, pair.Value.Name, pair.Value.Up, pair.Value.Down)
            { EstablishedTcpConnections = tcp?.Match(pair.Key, pair.Value.Start) }).ToArray();
    }

    // Trust an elevated counter only if this ordinary client independently verifies the
    // same process creation time; names and TCP counts are resolved on the ordinary side.
    internal static AppTrafficReading DescribeObserverCounters(
        IEnumerable<(int Pid, long StartKey, ulong Uploaded, ulong Downloaded)> counters, CancellationToken token)
    {
        var tcp = ReadTcpCounts(token, out string? issue);
        List<AppTrafficCounter> rows = [];
        foreach (var item in counters)
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadIdentity(item.Pid, out long start, out string name) || start != item.StartKey) continue;
            rows.Add(new(item.Pid, start, name, item.Uploaded, item.Downloaded)
                { EstablishedTcpConnections = tcp?.Match(item.Pid, start) });
        }
        return new(rows, EtwCoverage, true) { Mode = AppNetworkMode.Traffic, Issue = issue,
            ObserverState = AppTrafficObserverState.Ready };
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            session?.Dispose();
            session = null;
            fallback = null;
            totals.Clear();
        }
    }

    private readonly record struct RunningTotal(long Start, string Name, ulong Up, ulong Down, long LastEvent);
    internal readonly record struct TrafficDelta(ulong Up, ulong Down, long FirstEvent, long LastEvent);
    internal readonly record struct EtwBatch(Dictionary<int, TrafficDelta> BytesByPid, bool Invalid, bool ReceivedData);
}
