using System.ComponentModel;
using System.Diagnostics;

namespace FolderLens;

internal sealed record NetPoint(double AgeSeconds, double? UpBps, double? DownBps);
internal sealed record AppNetworkRow(
    int Pid, long StartKey, string Name, double? UpBps, double? DownBps, IReadOnlyList<NetPoint> Trend)
{
    internal int? EstablishedTcpConnections { get; init; }
    internal ulong? SessionUpBytes { get; init; }
    internal ulong? SessionDownBytes { get; init; }
    internal DateTimeOffset? ObservedSince { get; init; }
}

internal sealed record NetworkAdapterView(ulong InterfaceKey, string Name, bool IsVirtual,
    double? UpBps, double? DownBps, IReadOnlyList<NetPoint> Trend);

internal sealed record NetworkView(
    double? UpBps, double? DownBps, IReadOnlyList<NetPoint> MachineTrend,
    IReadOnlyList<AppNetworkRow> Apps, string MachineNote, string AppsNote)
{
    internal AppNetworkMode AppsMode { get; init; }
    internal string? AppsRateIssue { get; init; }
    internal string? MachineIssue { get; init; }
    internal string? AppsIssue { get; init; }
    internal IReadOnlyList<NetworkAdapterView> Adapters { get; init; } = [];
    internal bool CanRequestElevation { get; init; }
}

internal sealed record MachineTrafficCounter(ulong InterfaceKey, ulong? Uploaded, ulong? Downloaded)
{
    internal string? Name { get; init; }
    internal bool IsVirtual { get; init; }
}
internal sealed record MachineTrafficReading(IReadOnlyList<MachineTrafficCounter> Rows, string Coverage, bool Available)
{
    internal string? Issue { get; init; }
}

internal sealed class NetworkMeter : IDisposable
{
    internal const double TrendSeconds = 60;
    internal const double MaxIntervalSeconds = 3;
    private const int MaxTrendPoints = 120;
    internal const int MaxMachineInterfaces = 1024;
    private const int MaxTrackedApps = 2048;

    private readonly object gate = new();
    private readonly Func<double> clockSeconds;
    private readonly Func<DateTimeOffset> utcClock;
    private readonly Func<CancellationToken, MachineTrafficReading> readMachine;
    private readonly Func<CancellationToken, AppTrafficReading> readApps;
    private readonly Trend machineTrend = new();
    private Dictionary<ulong, MachineTrafficCounter> previousMachine = new();
    private Dictionary<ulong, AdapterHistory> adapterHistory = new();
    private Dictionary<(int Pid, long StartKey), AppState> previousApps = new();
    private double previousMachineAt = double.NaN;
    private double previousAppsAt = double.NaN;
    private AppTrafficSource? ownedAppSource;
    private bool disposed;

    internal NetworkMeter()
    {
        long origin = Stopwatch.GetTimestamp();
        clockSeconds = () => Stopwatch.GetElapsedTime(origin).TotalSeconds;
        utcClock = static () => DateTimeOffset.UtcNow;
        readMachine = NetworkMeterMachineSource.Read;
        // Constructing the viewer does not open the process source; its first worker Read does.
        readApps = token => (ownedAppSource ??= new AppTrafficSource()).Read(token);
    }

    internal NetworkMeter(Func<double> clockSeconds, Func<CancellationToken, MachineTrafficReading> readMachine,
        Func<CancellationToken, AppTrafficReading> readApps, Func<DateTimeOffset>? utcClock = null)
    {
        this.clockSeconds = clockSeconds;
        this.utcClock = utcClock ?? (static () => DateTimeOffset.UtcNow);
        this.readMachine = readMachine;
        this.readApps = readApps;
    }

    internal NetworkView Read(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            MachineTrafficReading machine = ReadMachine(token);
            double machineAt = clockSeconds();
            token.ThrowIfCancellationRequested();
            AppTrafficReading apps = ReadApps(token);
            double appsAt = clockSeconds();
            DateTimeOffset observedUtc = utcClock().ToUniversalTime();
            token.ThrowIfCancellationRequested();

            var (up, down, machineNote, adapters) = MeasureMachine(machine, machineAt);
            // Older injected feeds do not specify Mode; retain their original availability contract.
            AppNetworkMode mode = apps.Mode != AppNetworkMode.Unspecified ? apps.Mode
                : apps.Available ? AppNetworkMode.Traffic
                : apps.Rows.Count > 0 ? AppNetworkMode.TcpConnections : AppNetworkMode.Unavailable;
            (IReadOnlyList<AppNetworkRow> rows, string appsNote) = MeasureApps(apps, appsAt, observedUtc, mode);
            double now = double.IsFinite(appsAt) ? appsAt : machineAt;
            bool staleMachine = now - machineAt > MaxIntervalSeconds;
            if (staleMachine)
            {
                up = down = null;
            }
            return new NetworkView(up, down, machineTrend.Snapshot(now), rows, machineNote, appsNote)
            {
                AppsMode = mode,
                AppsRateIssue = apps.RateIssue,
                MachineIssue = machine.Issue,
                AppsIssue = apps.Issue,
                CanRequestElevation = mode == AppNetworkMode.TcpConnections && apps.CanRequestElevation,
                Adapters = Array.AsReadOnly(adapters.Select(adapter => new NetworkAdapterView(adapter.Key, adapter.Name,
                    adapter.IsVirtual, staleMachine ? null : adapter.Up, staleMachine ? null : adapter.Down,
                    adapter.Trend.Snapshot(now))).ToArray())
            };
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            machineTrend.Clear();
            previousMachine.Clear();
            adapterHistory.Clear();
            previousApps.Clear();
            AppTrafficSource? owned = ownedAppSource;
            ownedAppSource = null;
            owned?.Dispose();
        }
    }

    private MachineTrafficReading ReadMachine(CancellationToken token)
    {
        try
        {
            return readMachine(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            string issue = $"网卡采样{ErrorText(ex)}。";
            return new MachineTrafficReading([], issue, false) { Issue = issue };
        }
    }

    private AppTrafficReading ReadApps(CancellationToken token)
    {
        try
        {
            return readApps(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            string issue = $"应用流量采样{ErrorText(ex)}。";
            return new AppTrafficReading([], issue, false) { Issue = issue };
        }
    }

    private static string ErrorText(Exception ex) => ex switch
    {
        UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } => "权限不足",
        _ => "失败"
    };

    private (double? Up, double? Down, string Note, IReadOnlyList<AdapterSample> Adapters) MeasureMachine(
        MachineTrafficReading reading, double at)
    {
        var current = new Dictionary<ulong, MachineTrafficCounter>();
        string note = reading.Coverage;
        bool validTable = reading.Available && double.IsFinite(at);
        if (validTable)
        {
            if (reading.Rows.Count > MaxMachineInterfaces)
            {
                note += " 接口数量已超出采样上限，本次总量未知。";
                validTable = false;
            }
            else
            {
                foreach (MachineTrafficCounter row in reading.Rows)
                {
                    if (row.InterfaceKey == 0 || !current.TryAdd(row.InterfaceKey, row))
                    {
                        current.Clear();
                        note += " 接口标识无效或重复，本次总量未知。";
                        validTable = false;
                        break;
                    }
                }
            }
        }

        double elapsed = at - previousMachineAt;
        bool validInterval = IsValidInterval(elapsed);
        bool sameSet = validInterval && current.Count > 0 && current.Count == previousMachine.Count;
        UInt128? allUp = 0, allDown = 0;
        var samples = new List<AdapterSample>(current.Count);
        var recent = new Dictionary<ulong, AdapterHistory>();
        if (validTable)
        {
            foreach ((ulong key, MachineTrafficCounter row) in current)
            {
                previousMachine.TryGetValue(key, out var before);
                if (before is null) sameSet = false;
                // Subtract before converting to a rate, including counters beyond JS's safe integer range.
                ulong? up = validInterval ? Difference(before?.Uploaded, row.Uploaded) : null;
                ulong? down = validInterval ? Difference(before?.Downloaded, row.Downloaded) : null;
                allUp = allUp is UInt128 summedUp && up is ulong u ? summedUp + u : null;
                allDown = allDown is UInt128 summedDown && down is ulong d ? summedDown + d : null;
                double? rateUp = Divide(up, elapsed), rateDown = Divide(down, elapsed);
                var history = adapterHistory.TryGetValue(key, out var old) ? old.Trend : new Trend();
                history.Add(at, rateUp, rateDown);
                recent.Add(key, new(history, at));
                samples.Add(new(key, string.IsNullOrWhiteSpace(row.Name)
                    ? NetworkMeterMachineSource.InterfaceName([], 0, key) : row.Name,
                    row.IsVirtual, rateUp, rateDown, history));
            }
        }
        else
        {
            // An unavailable table says nothing about what disappeared. Keep
            // bounded recent trends with a gap, but publish no stale adapter rows.
            foreach (var (key, old) in adapterHistory)
            {
                if (!double.IsFinite(at) || at < old.At || at - old.At > TrendSeconds) continue;
                old.Trend.Add(at, null, null);
                recent.Add(key, old);
            }
        }

        previousMachine = current;
        previousMachineAt = at;
        adapterHistory = recent;
        double? upTotal = sameSet ? Divide(allUp, elapsed) : null;
        double? downTotal = sameSet ? Divide(allDown, elapsed) : null;
        machineTrend.Add(at, upTotal, downTotal);
        samples.Sort((left, right) =>
        {
            int order = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return order != 0 ? order : left.Key.CompareTo(right.Key);
        });
        return (upTotal, downTotal, note, samples);
    }

    private (IReadOnlyList<AppNetworkRow> Rows, string Note) MeasureApps(AppTrafficReading reading, double at,
        DateTimeOffset observedUtc, AppNetworkMode mode)
    {
        if (!double.IsFinite(at) || at < previousAppsAt)
        {
            previousApps.Clear();
        }
        bool byteCountersAvailable = reading.Available && mode == AppNetworkMode.Traffic &&
            reading.ObserverState != AppTrafficObserverState.Interrupted && reading.Rows.Count <= MaxTrackedApps;
        if (!byteCountersAvailable && reading.Rows.Count == 0)
        {
            // The failure tells us nothing about liveness. Keep only recent history and
            // invalidate every baseline, but do not show expired/possibly exited processes.
            var recent = new Dictionary<(int, long), AppState>();
            foreach (var (key, state) in previousApps)
            {
                if (!double.IsFinite(at) || at < state.LastSeen || at - state.LastSeen > TrendSeconds) continue;
                state.History.Add(at, null, null);
                recent.Add(key, state with { Observation = null });
            }
            previousApps = recent;
            previousAppsAt = double.NaN;
            return ([], reading.Coverage);
        }

        double elapsed = at - previousAppsAt;
        // A connection-owner fallback may identify processes, but cannot supply byte rates.
        bool comparable = byteCountersAvailable && IsValidInterval(elapsed);
        int count = Math.Min(reading.Rows.Count, MaxTrackedApps);
        var states = new Dictionary<(int, long), AppState>(count);
        var rows = new List<AppNetworkRow>(count);
        // More than one current owner of a PID is ambiguous (e.g. reuse mid-enumeration).
        var seen = new HashSet<int>();
        var duplicates = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int pid = reading.Rows[i].Pid;
            if (!seen.Add(pid))
            {
                duplicates.Add(pid);
            }
        }

        for (int i = 0; i < count; i++)
        {
            AppTrafficCounter row = reading.Rows[i];
            if (row.Pid <= 0 || duplicates.Contains(row.Pid))
            {
                continue;
            }

            if (row.StartKey <= 0)
            {
                rows.Add(new AppNetworkRow(row.Pid, row.StartKey, row.Name, null, null, [new NetPoint(0, null, null)]));
                continue;
            }

            var key = (row.Pid, row.StartKey);
            previousApps.TryGetValue(key, out AppState? before);
            ulong? upDelta = comparable ? Difference(before?.Counter.Uploaded, row.Uploaded) : null;
            ulong? downDelta = comparable ? Difference(before?.Counter.Downloaded, row.Downloaded) : null;
            double? up = Divide(upDelta, elapsed);
            double? down = Divide(downDelta, elapsed);
            Trend history = before?.History ?? new Trend();
            history.Add(at, up, down);

            AppObservation? epoch = null;
            ulong? sessionUp = null, sessionDown = null;
            if (byteCountersAvailable && double.IsFinite(at) && (row.Uploaded.HasValue || row.Downloaded.HasValue))
            {
                bool continuous = comparable && before?.Observation is not null &&
                    !CounterDiscontinuity(before.Counter.Uploaded, row.Uploaded) &&
                    !CounterDiscontinuity(before.Counter.Downloaded, row.Downloaded);
                if (continuous)
                {
                    epoch = before!.Observation!;
                    // End counters and their baselines are both ulong. No floating-point
                    // accumulation, unchecked wrap, or traffic from before the first sample.
                    sessionUp = Difference(epoch.BaselineUp, row.Uploaded);
                    sessionDown = Difference(epoch.BaselineDown, row.Downloaded);
                }
                else epoch = new(observedUtc, row.Uploaded, row.Downloaded);
            }

            states.Add(key, new AppState(row, history, at, epoch));
            rows.Add(new AppNetworkRow(row.Pid, row.StartKey, row.Name, up, down, history.Snapshot(at))
            {
                EstablishedTcpConnections = row.EstablishedTcpConnections is >= 0 ? row.EstablishedTcpConnections : null,
                SessionUpBytes = sessionUp,
                SessionDownBytes = sessionDown,
                ObservedSince = epoch?.StartUtc
            });
        }

        previousApps = states; // No stale histories for apps no longer present in a successful observation.
        previousAppsAt = byteCountersAvailable ? at : double.NaN;
        rows.Sort(CompareAppActivity);
        string note = reading.Coverage;
        if (count < reading.Rows.Count)
        {
            note += $" 应用采样记录超过 {MaxTrackedApps} 条，仅显示前 {MaxTrackedApps} 条中的可识别进程，本段字节统计未知。";
        }
        if (duplicates.Count > 0)
        {
            note += " 本次忽略归属不明确的进程。";
        }
        return (rows, note);
    }

    private static int CompareAppActivity(AppNetworkRow left, AppNetworkRow right)
    {
        static double Activity(AppNetworkRow row) => row.UpBps is null && row.DownBps is null
            ? -1 : (row.UpBps ?? 0) + (row.DownBps ?? 0);

        int order = Activity(right).CompareTo(Activity(left));
        if (order == 0)
        {
            order = StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
        }
        return order == 0 ? left.Pid.CompareTo(right.Pid) : order;
    }

    private static bool IsValidInterval(double seconds) => seconds > 0 && seconds <= MaxIntervalSeconds;

    private static ulong? Difference(ulong? before, ulong? now) =>
        before is ulong first && now is ulong second && second >= first ? second - first : null;

    private static bool CounterDiscontinuity(ulong? before, ulong? now) =>
        before.HasValue != now.HasValue || (before is ulong oldValue && now is ulong nextValue && nextValue < oldValue);

    private static double? Divide(ulong? bytes, double seconds) => bytes.HasValue
        ? Divide((UInt128)bytes.Value, seconds) : null;

    private static double? Divide(UInt128? bytes, double seconds) =>
        bytes is UInt128 value && IsValidInterval(seconds) && (double)value / seconds is double rate && double.IsFinite(rate)
            ? rate : null;

    private sealed record AppObservation(DateTimeOffset StartUtc, ulong? BaselineUp, ulong? BaselineDown);
    private sealed record AppState(AppTrafficCounter Counter, Trend History, double LastSeen, AppObservation? Observation);
    private sealed record AdapterHistory(Trend Trend, double At);
    private sealed record AdapterSample(ulong Key, string Name, bool IsVirtual, double? Up, double? Down, Trend Trend);

    private sealed class Trend
    {
        private readonly Queue<Moment> points = new();
        private double last = double.NaN;

        internal void Add(double at, double? up, double? down)
        {
            if (!double.IsFinite(at) || at < last)
            {
                Clear();
            }
            if (!double.IsFinite(at))
            {
                return;
            }

            while (points.Count >= MaxTrendPoints
                || (points.TryPeek(out Moment first) && at - first.At > TrendSeconds))
            {
                points.Dequeue();
            }
            last = at;
            points.Enqueue(new Moment(at, up, down));
        }

        internal IReadOnlyList<NetPoint> Snapshot(double now)
        {
            if (!double.IsFinite(now))
            {
                return [];
            }

            var result = new List<NetPoint>(points.Count);
            foreach (Moment p in points)
            {
                double age = Math.Max(0, now - p.At);
                if (age <= TrendSeconds)
                {
                    result.Add(new NetPoint(age, p.Up, p.Down));
                }
            }
            return result.AsReadOnly();
        }

        internal void Clear()
        {
            points.Clear();
            last = double.NaN;
        }

        private readonly record struct Moment(double At, double? Up, double? Down);
    }
}
