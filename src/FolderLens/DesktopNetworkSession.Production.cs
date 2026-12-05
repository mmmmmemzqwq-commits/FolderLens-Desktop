using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace FolderLens;

internal sealed partial class DesktopNetworkSession
{
    internal DesktopNetworkSession() : this(CreateProductionFeed,
        (row, token) => AppTrafficSource.VerifyNetworkProcessFolder(row.Pid, row.StartKey, row.Name, token),
        (folder, token) => Explorer.OpenCurrentFolder([folder], token),
        WriteClipboardText) { }

    private static DesktopNetworkFeed CreateProductionFeed()
    {
        long origin = Stopwatch.GetTimestamp();
        var local = new AppTrafficSource();
        DesktopEtwLease? observer = null;
        var meter = new NetworkMeter(() => Stopwatch.GetElapsedTime(origin).TotalSeconds,
            NetworkMeterMachineSource.Read, Read);
        return new(meter.Read, Close) { PreflightInstall = DesktopEtwHelper.PreflightInstall, EnableRates = Enable };

        AppTrafficReading Read(CancellationToken token)
        {
            var active = Volatile.Read(ref observer);
            if (active is null) return local.Read(token);
            var reading = active.Read(token);
            if (reading is { Available: true, Mode: AppNetworkMode.Traffic }) return reading;
            var fallback = AppTrafficSource.ReadDesktopTcpOwners(token);
            return fallback with
            {
                Coverage = reading.Coverage + " " + fallback.Coverage,
                RateIssue = reading.RateIssue ?? reading.Coverage,
                CanRequestElevation = false
            };
        }

        async Task<NetworkRateStart> Enable(CancellationToken token)
        {
            if (Volatile.Read(ref observer) is not null)
                return new(NetworkRateState.Unavailable, "此视图已尝试启用采集，请先结束本次观察。");
            var started = await DesktopEtwHelper.TryStartAsync(token).ConfigureAwait(false);
            if (started.Lease is { } lease)
            {
                if (token.IsCancellationRequested) { lease.Dispose(); token.ThrowIfCancellationRequested(); }
                Volatile.Write(ref observer, lease);
                return new(NetworkRateState.Started, "只读采集已连接，等待 Windows 提供样本。");
            }
            if (started.Status == DesktopEtwStatus.Cancelled)
                return new(NetworkRateState.Cancelled, "已取消管理员确认，继续显示 TCP 连接。");
            if (started.Status == DesktopEtwStatus.UntrustedLocation)
                return new(NetworkRateState.UntrustedLocation, DesktopEtwHelper.StatusMessage(started.Status));
            return new(NetworkRateState.Unavailable, DesktopEtwHelper.StatusMessage(started.Status));
        }

        void Close()
        {
            try { Interlocked.Exchange(ref observer, null)?.Dispose(); }
            finally
            {
                try { local.Dispose(); }
                finally { meter.Dispose(); }
            }
        }
    }

    private static void WriteClipboardText(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var data = new DataObject();
                data.SetText(text, TextDataFormat.UnicodeText);
                Clipboard.SetDataObject(data, copy: true, retryTimes: 3, retryDelay: 50);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

internal sealed partial class AppTrafficSource
{
    internal static AppTrafficReading ReadDesktopTcpOwners(CancellationToken token) => ReadTcpOwners(token);
}
