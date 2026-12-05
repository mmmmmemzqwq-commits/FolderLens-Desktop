using System.Diagnostics;

namespace FolderLens;

internal sealed partial class DesktopUninstallSession
{
    // Native calls are synchronous. Waiting and cancellation are bounded independently
    // of the backend, but its token/source live until the worker and callbacks drain.
    private sealed class Work
    {
        private readonly object _gate = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly TimeSpan _limit;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenRegistration _link;
        private Task? _cancelling;
        private bool _released;

        internal Work(CancellationToken caller, TimeSpan limit)
        {
            Caller = caller;
            _limit = limit;
            Token = _stop.Token;
            _link = caller.UnsafeRegister(static state => ((Work)state!).Cancel(), this);
        }

        internal CancellationToken Caller { get; }
        internal CancellationToken Token { get; }
        private TimeSpan Remaining => _limit - Stopwatch.GetElapsedTime(_started);
        internal bool Expired => Remaining <= TimeSpan.Zero;

        internal Task<T> Start<T>(Func<T> call) => Task.Run(() =>
        {
            Caller.ThrowIfCancellationRequested();
            Token.ThrowIfCancellationRequested();
            if (Expired) throw new TimeoutException();
            var result = call();
            if (Expired) throw new TimeoutException();
            return result;
        }, Token);

        internal async Task<T> WaitAsync<T>(Task<T> worker)
        {
            try
            {
                var remaining = Remaining;
                return await worker.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Token)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Cancel();
                throw;
            }
        }

        internal void Cancel()
        {
            lock (_gate)
            {
                // Signal the token synchronously but never run native callbacks on the UI thread.
                if (!_released) _cancelling ??= _stop.CancelAsync();
            }
        }

        internal void DisposeAfter(Task worker) => _ = DrainAsync(worker);

        private async Task DrainAsync(Task worker)
        {
            await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _link.DisposeAsync().ConfigureAwait(false);
            Task? cancelling;
            lock (_gate)
            {
                _released = true;
                cancelling = _cancelling;
            }
            if (cancelling is not null) await cancelling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }
}
