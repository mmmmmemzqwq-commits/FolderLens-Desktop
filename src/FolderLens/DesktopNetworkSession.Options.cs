using System.Diagnostics;

namespace FolderLens;

internal sealed partial class DesktopNetworkSession
{
    private object SelectAdapter(string viewId, string? adapterId, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var view = RequireView(viewId);
            if (view.Latest is not { } snapshot ||
                (adapterId is not null && !view.Adapters.ContainsValue(adapterId)))
                throw new InvalidOperationException("网卡已变化，请刷新选择。");
            view.AdapterId = adapterId;
            return Publish(view, snapshot);
        }
    }

    private static bool CanRequestRates(View view) =>
        !view.Enabling && view.Latest is { AppsMode: AppNetworkMode.TcpConnections, CanRequestElevation: true } &&
        view.InstallPreflightResult == DesktopEtwStatus.Ready && view.Feed?.EnableRates is not null;

    private DesktopEtwStatus? CheckInstallOnce(Work work, DesktopNetworkFeed feed, NetworkView snapshot)
    {
        if (snapshot is not { AppsMode: AppNetworkMode.TcpConnections, CanRequestElevation: true } ||
            feed.EnableRates is null || feed.PreflightInstall is not { } check)
            return null;
        lock (_gate)
        {
            RequireLive(work);
            if (work.View.InstallPreflightStarted) return null;
            // Reserve the sole attempt even if this individual sample is later cancelled.
            work.View.InstallPreflightStarted = true;
        }
        try { return check(work.Token); }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        { return DesktopEtwStatus.Unavailable; }
    }

    private object PrepareRates(string viewId, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var view = RequireView(viewId);
            string? consent = CanRequestRates(view) ? OpaqueId() : null;
            view.RateConsent = consent is null ? null : (consent, Stopwatch.GetTimestamp());
            return new { viewId, token = consent };
        }
    }

    private async Task<object> EnableRatesAsync(string viewId, string consent, CancellationToken token)
    {
        Work work;
        Func<CancellationToken, Task<NetworkRateStart>> launch;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var view = RequireView(viewId);
            if (!CanRequestRates(view) || view.RateConsent is not { } current || current.Token != consent ||
                Stopwatch.GetElapsedTime(current.Created) > TimeSpan.FromMinutes(1))
                return new { viewId, state = "unavailable", message = "确认已失效，请重新核对。" };
            view.RateConsent = null;
            launch = view.Feed!.EnableRates!;
            view.Enabling = true;
            work = Begin(view, token);
        }
        try
        {
            NetworkRateStart result;
            try { result = await launch(work.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                result = new(NetworkRateState.Unavailable, "无法启动只读采集，继续显示 TCP 连接。");
            }
            lock (_gate)
            {
                RequireLive(work);
                work.View.ElevationNote = result.Message;
                if (result.State == NetworkRateState.UntrustedLocation)
                {
                    work.View.InstallPreflightResult = DesktopEtwStatus.UntrustedLocation;
                    return new { viewId, state = "unavailable", message = result.Message, reason = "untrustedLocation" };
                }
                string state = result.State switch
                {
                    NetworkRateState.Started => "started",
                    NetworkRateState.Cancelled => "cancelled",
                    _ => "unavailable"
                };
                return new { viewId, state, message = result.Message };
            }
        }
        finally
        {
            lock (_gate)
            {
                work.View.Enabling = false;
                End(work);
            }
        }
    }
}
