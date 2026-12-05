using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopHostForm
{
    private ReleaseUpdateService? _releaseUpdates;
    private long? _releaseOfferEpoch;
    private bool _updateCheckRunning;

    private static bool IsUpdateOperation(string op) =>
        op is "settings.update.check" or "settings.update.openReleasePage";

    private void CancelUpdateRequests()
    {
        _releaseOfferEpoch = null;
        foreach (var item in _pending.Values.ToArray())
            if (item.Op == "settings.update.check") item.Source.Cancel();
    }

    private async Task<object> DispatchUpdateAsync(string op, JsonElement args, long epoch, CancellationToken stop)
    {
        if (args.EnumerateObject().Any()) throw new ArgumentException("更新参数有误。");
        stop.ThrowIfCancellationRequested();
        if (op == "settings.update.openReleasePage")
        {
            if (_updateCheckRunning || _releaseOfferEpoch != epoch || _releaseUpdates is null)
                throw new InvalidOperationException("请先检查是否有新版本。");
            _releaseUpdates.OpenReleasePage();
            return new { opened = true };
        }

        if (_updateCheckRunning) throw new InvalidOperationException("正在检查更新。");
        _releaseOfferEpoch = null;
        _updateCheckRunning = true;
        try
        {
            var result = await (_releaseUpdates ??= ReleaseUpdateService.FromBuild()).CheckAsync(stop);
            stop.ThrowIfCancellationRequested();
            if (_closed || _viewEpoch != epoch) throw new OperationCanceledException();
            if (result.CanOpenReleasePage) _releaseOfferEpoch = epoch;
            return result;
        }
        finally { _updateCheckRunning = false; }
    }
}
