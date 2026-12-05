using System.Diagnostics;
using System.IO.Pipes;

namespace FolderLens;

internal sealed class DesktopEtwLease : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly Process child;
    private readonly object gate = new();
    private DesktopEtwFrame latest;
    private DesktopEtwFrame? ready;
    private bool interrupted;
    private int closed;

    internal DesktopEtwLease(NamedPipeServerStream pipe, Process child, DesktopEtwFrame first)
    {
        this.pipe = pipe;
        this.child = child;
        latest = first;
        if (first.Status == DesktopEtwStatus.Ready) ready = first;
        // Immediately drain the bounded publisher; synchronous UI polling can only
        // consume the newest receipt and may never block on IPC.
        _ = ReadFramesAsync();
    }

    internal AppTrafficReading Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DesktopEtwStatus status;
        DesktopEtwFrame? data = null;
        lock (gate)
        {
            if (Volatile.Read(ref closed) != 0)
                status = DesktopEtwStatus.Unavailable;
            else if (interrupted)
            {
                interrupted = false;
                status = DesktopEtwStatus.Interrupted;
            }
            else if (ready is not null)
            {
                data = ready;
                ready = null;
                status = DesktopEtwStatus.Ready;
            }
            else
                status = latest.Status is DesktopEtwStatus.Ready or DesktopEtwStatus.Interrupted
                    ? DesktopEtwStatus.Waiting : latest.Status;
        }

        if (data is not null)
            return AppTrafficSource.DescribeObserverCounters(data.Rows.Select(row =>
                (row.Pid, row.StartKey, row.Uploaded, row.Downloaded)), token);
        string message = DesktopEtwHelper.StatusMessage(status);
        return new([], message, false) { Mode = AppNetworkMode.Unavailable, RateIssue = message, Issue = message };
    }

    private async Task ReadFramesAsync()
    {
        try
        {
            while (Volatile.Read(ref closed) == 0)
            {
                using var heartbeat = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                DesktopEtwFrame? value = await DesktopEtwProtocol.ReadAsync(pipe, heartbeat.Token).ConfigureAwait(false);
                if (value is null) break;
                lock (gate)
                {
                    latest = value;
                    if (value.Status == DesktopEtwStatus.Interrupted)
                    {
                        interrupted = true;
                        ready = null; // pre-gap totals may no longer be interpreted
                    }
                    else if (value.Status == DesktopEtwStatus.Ready)
                        ready = value;
                    else if (value.Status != DesktopEtwStatus.Waiting)
                        ready = null;
                }
                if (value.Status is DesktopEtwStatus.PermissionDenied or DesktopEtwStatus.Unavailable or DesktopEtwStatus.Unsupported)
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            // An incomplete or malformed frame is never published to the caller.
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        pipe.Dispose(); // observed immediately by the helper's own local peer watcher
        child.Dispose(); // handle only; no request to kill any process
    }
}
