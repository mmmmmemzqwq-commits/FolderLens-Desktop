using System.Text.Json;
using FolderLens;

internal static class InstallPreflight
{
    internal static async Task VerifyAsync(CancellationToken timeout)
    {
        Check(DesktopEtwHelper.PreflightInstall(timeout) ==
            (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) ? DesktopEtwStatus.UntrustedLocation : DesktopEtwStatus.Unsupported),
            "the isolated test executable is not a trusted FolderLens installation");
        await Reject<OperationCanceledException>(() => Task.Run(() => DesktopEtwHelper.PreflightInstall(new(true)), timeout));

        AppNetworkMode mode = AppNetworkMode.Traffic;
        bool accessDenied = false;
        int checks = 0, launches = 0, closes = 0;
        DesktopEtwStatus result = DesktopEtwStatus.UntrustedLocation;
        using (var session = new DesktopNetworkSession(() => new DesktopNetworkFeed(_ => Snapshot(mode, accessDenied), () => ++closes)
        {
            PreflightInstall = _ => { ++checks; return result; },
            EnableRates = _ => { ++launches; return Task.FromResult(new NetworkRateStart(NetworkRateState.Cancelled, "fixture")); }
        }, (_, _) => default, (_, _) => { }, (_, _) => { }))
        {
            string viewId = Guid.NewGuid().ToString("N");
            var start = await Ask(session, "start", new { viewId }, timeout);
            Check(checks == 0 && !start.TryGetProperty("elevationReason", out _), "traffic does not trigger preflight or publish a location result");
            mode = AppNetworkMode.TcpConnections;
            var fallback = await Ask(session, "sample", new { viewId }, timeout);
            Check(checks == 0 && !fallback.GetProperty("canRequestElevation").GetBoolean() &&
                !fallback.TryGetProperty("elevationReason", out _), "ordinary TCP fallback is not evidence of an access denial");
            accessDenied = true;
            CheckBlocked(await Ask(session, "sample", new { viewId }, timeout));
            Check(checks == 1 && launches == 0, "first TCP access denial performs one read-only check without starting a helper");
            CheckBlocked(await Ask(session, "sample", new { viewId }, timeout));
            CheckBlocked(await Ask(session, "adapter", new { viewId, adapterId = (string?)null }, timeout));
            var prepare = await Ask(session, "prepareRates", new { viewId }, timeout);
            var rejected = await Ask(session, "enableRates", new { viewId, token = Guid.NewGuid().ToString("N") }, timeout);
            Check(checks == 1 && launches == 0 && prepare.GetProperty("token").ValueKind == JsonValueKind.Null &&
                rejected.GetProperty("state").GetString() == "unavailable", "ticks, projections and renderer calls cannot recheck or gain consent");
            await Reject<ArgumentException>(() => Ask(session, "sample", new { viewId, elevationReason = "untrustedLocation" }, timeout));
            mode = AppNetworkMode.Traffic;
            var recovered = await Ask(session, "sample", new { viewId }, timeout);
            Check(!recovered.TryGetProperty("elevationReason", out _), "non-TCP snapshots never carry a cached location reason");
            Check((await Ask(session, "stop", new { viewId }, timeout)).GetProperty("stopped").GetBoolean() && closes == 1,
                "pause retires and drains the view");

            mode = AppNetworkMode.TcpConnections;
            result = DesktopEtwStatus.Unsupported;
            viewId = Guid.NewGuid().ToString("N");
            var unsupported = await Ask(session, "start", new { viewId }, timeout);
            Check(checks == 2 && !unsupported.GetProperty("canRequestElevation").GetBoolean() &&
                !unsupported.TryGetProperty("elevationReason", out _) && launches == 0,
                "fresh view preflights after pause; unsupported OS is not a confirmed location denial");
            await Ask(session, "sample", new { viewId }, timeout);
            Check(checks == 2, "unsuitable preflight results also cache for this view");
            await Ask(session, "stop", new { viewId }, timeout);
        }

        await VerifyRetiredCheckAsync(DesktopEtwStatus.UntrustedLocation, DesktopEtwStatus.Ready, timeout);
        await VerifyRetiredCheckAsync(DesktopEtwStatus.Ready, DesktopEtwStatus.UntrustedLocation, timeout);
        await VerifyCallerCancellationAsync(timeout);

        Console.WriteLine("PASS: no-elevation installation preflight; eligible TCP only; one result per live view; blocked consent; pause, cancellation and stale result isolation.");
    }

    private static async Task VerifyRetiredCheckAsync(DesktopEtwStatus staleResult, DesktopEtwStatus activeResult, CancellationToken timeout)
    {
        int checks = 0, launches = 0, closes = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowStaleResult = new ManualResetEventSlim();
        using var racing = new DesktopNetworkSession(() => new DesktopNetworkFeed(_ => Snapshot(AppNetworkMode.TcpConnections, true), () => ++closes)
        {
            PreflightInstall = token =>
            {
                if (++checks != 1) return activeResult;
                using var registration = token.Register(() => cancellationObserved.TrySetResult());
                entered.TrySetResult();
                allowStaleResult.Wait(timeout);
                return staleResult;
            },
            EnableRates = _ => { ++launches; return Task.FromResult(new NetworkRateStart(NetworkRateState.Cancelled, "fixture")); }
        }, (_, _) => default, (_, _) => { }, (_, _) => { });
        string retired = Guid.NewGuid().ToString("N"), current = Guid.NewGuid().ToString("N");
        var stale = Ask(racing, "start", new { viewId = retired }, timeout);
        try
        {
            await entered.Task.WaitAsync(timeout);
            racing.InvalidateView();
            await cancellationObserved.Task.WaitAsync(timeout);
            var successor = Ask(racing, "start", new { viewId = current }, timeout);
            Check(!successor.IsCompleted && checks == 1 && closes == 0, "successor waits for retired preflight worker before opening a new feed");
            allowStaleResult.Set();
            await Reject<OperationCanceledException>(() => stale);
            var active = await successor;
            Check(checks == 2 && closes == 1 && launches == 0, "successor runs its own check and neither check could launch a helper");
            if (activeResult == DesktopEtwStatus.Ready)
                Check(active.GetProperty("canRequestElevation").GetBoolean() && !active.TryGetProperty("elevationReason", out _),
                    "retired location denial cannot bleed into the active successor");
            else
            {
                CheckBlocked(active);
                var prepare = await Ask(racing, "prepareRates", new { viewId = current }, timeout);
                Check(prepare.GetProperty("token").ValueKind == JsonValueKind.Null, "stale Ready cannot authorize a location-denied successor");
            }
            await Reject<InvalidOperationException>(() => Ask(racing, "prepareRates", new { viewId = retired }, timeout));
            await Ask(racing, "stop", new { viewId = current }, timeout);
        }
        finally { allowStaleResult.Set(); }
    }

    private static async Task VerifyCallerCancellationAsync(CancellationToken timeout)
    {
        int checks = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout);
        using var racing = new DesktopNetworkSession(() => new DesktopNetworkFeed(_ => Snapshot(AppNetworkMode.TcpConnections, true), () => { })
        {
            PreflightInstall = token =>
            {
                if (++checks != 1) return DesktopEtwStatus.Ready;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                cancelled.Task.Wait(timeout);
                return DesktopEtwStatus.Ready;
            },
            EnableRates = _ => throw new InvalidOperationException("cancelled preflight must not authorize a helper")
        }, (_, _) => default, (_, _) => { }, (_, _) => { });
        string viewId = Guid.NewGuid().ToString("N");
        var interrupted = Ask(racing, "start", new { viewId }, caller.Token);
        await entered.Task.WaitAsync(timeout);
        caller.Cancel();
        await Reject<OperationCanceledException>(() => interrupted);
        var subsequent = await Ask(racing, "sample", new { viewId }, timeout);
        Check(checks == 1 && !subsequent.GetProperty("canRequestElevation").GetBoolean() &&
            !subsequent.TryGetProperty("elevationReason", out _), "cancelled request neither publishes Ready nor rechecks in the same view");
        var prepare = await Ask(racing, "prepareRates", new { viewId }, timeout);
        Check(prepare.GetProperty("token").ValueKind == JsonValueKind.Null, "cancelled preflight cannot mint consent");
        await Ask(racing, "stop", new { viewId }, timeout);
    }

    private static NetworkView Snapshot(AppNetworkMode mode, bool accessDenied) => new(0, 0, [], [], "fixture", "fixture")
    { AppsMode = mode, CanRequestElevation = accessDenied };

    private static void CheckBlocked(JsonElement reply) => Check(reply.GetProperty("mode").GetString() == "tcp" &&
        !reply.GetProperty("canRequestElevation").GetBoolean() && reply.GetProperty("elevationReason").GetString() == "untrustedLocation",
        "a confirmed location denial stays TCP and publishes only the typed non-elevatable reason");

    private static async Task<JsonElement> Ask(DesktopNetworkSession session, string op, object args, CancellationToken token) =>
        JsonSerializer.SerializeToElement(await session.ExecuteAsync("network." + op, JsonSerializer.SerializeToElement(args), token),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
