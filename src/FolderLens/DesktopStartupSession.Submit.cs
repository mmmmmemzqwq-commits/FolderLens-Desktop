namespace FolderLens;

internal sealed partial class DesktopStartupSession
{
    private sealed class Submission(Authorized authorization, object view, object choice, CancellationToken owner)
    {
        internal Authorized Authorization { get; } = authorization;
        internal object View { get; } = view;
        internal object Choice { get; } = choice;
        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(owner);
        internal Task? Cancelling { get; set; }
        internal bool EnteredWriter { get; set; }
    }

    private async Task<object> SubmitAsync(string id, string token, CancellationToken owner)
    {
        Submission pending;
        lock (_gate)
        {
            RequireOpen(owner);
            if (_submission is not null || _openingSettings) return SubmissionReply(id, "blocked", Busy);
            if (_authorization is not { } authorization || authorization.Id != id || authorization.Token != token ||
                _selectedId != id)
                return SubmissionReply(id, "stale", StaleChoice);
            _authorization = null; // Reserve the work and consume this consent in the same critical section.
            _submission = pending = new(authorization, _view, _choice, owner);
        }

        try { return await Task.Run(() => RevalidateApplyAndRead(pending)).ConfigureAwait(false); }
        finally
        {
            Task? cancelling;
            lock (_gate)
            {
                _submission = null;
                cancelling = pending.Cancelling;
            }
            try { if (cancelling is not null) await cancelling.ConfigureAwait(false); }
            catch (AggregateException) { /* Cancellation is still requested. */ }
            finally { pending.Stop.Dispose(); }
        }
    }

    private object RevalidateApplyAndRead(Submission pending)
    {
        Authorized authorization = pending.Authorization;
        StartupItem expected = authorization.Expected;
        StartupTarget target = expected.Target!; // An unavailable/missing target cannot obtain authorization.
        var token = pending.Stop.Token;
        StartupInventory before;
        try
        {
            token.ThrowIfCancellationRequested();
            before = _read(token);
        }
        catch (Exception error)
        {
            return Finish(pending, "blocked", IsPermissionError(error)
                ? "没有重新读取启动项的权限，未更改。"
                : "未能重新读取启动项，未更改。请刷新列表。");
        }

        StartupItem? current = FindTarget(before, target);
        if (current is null || !SameDetails(current, expected))
            return Finish(pending, "stale", "启动入口已变化或无法核对，未更改。", before);
        if (BlockReason(current) is { } reason)
            return Finish(pending, "blocked", reason, before);
        if (current.Switch.State != expected.Switch.State || current.Switch.Snapshot != expected.Switch.Snapshot)
            return Finish(pending, "stale", "启动批准记录已变化，未更改。请重新确认。", before);

        lock (_gate)
        {
            if (!IsCurrent(pending)) return SubmissionReply(authorization.Id, "stale", StaleChoice);
            // From this boundary the existing writer owns the last exact pin/check and any write.
            // Navigation can cancel pending work, but cannot presume an in-flight write was undone.
            pending.EnteredWriter = true;
        }

        StartupChangeResult? applied;
        try
        {
            token.ThrowIfCancellationRequested();
            applied = _apply(expected, authorization.Desired, token);
        }
        catch (Exception error)
        {
            applied = IsPermissionError(error) ? new(false, "当前账户没有写入权限。") : null;
        }

        StartupInventory after;
        try
        {
            // A returned success flag (or exception) is not proof. Re-read even after the user leaves.
            after = _read(CancellationToken.None);
        }
        catch (Exception)
        {
            return Finish(pending, "notVerified", "未能读回自启状态。请刷新列表核对。");
        }

        StartupItem? actual = FindTarget(after, target);
        if (applied is { Success: true } && actual?.Switch.State == authorization.Desired &&
            !string.IsNullOrWhiteSpace(actual.Switch.Snapshot) && actual.Switch.Snapshot != expected.Switch.Snapshot)
        {
            string status = actual.Switch.State == StartupState.Enabled ? "已开启" : "已关闭";
            return Finish(pending, "verified", $"已读回并确认：{status}。", after);
        }
        string message = applied is { Success: false } && !string.IsNullOrWhiteSpace(applied.Message)
            ? applied.Message
            : "未能确认所请求的状态。";
        return Finish(pending, "notVerified", message, after);
    }

    private static bool SameDetails(StartupItem current, StartupItem expected) =>
        current.Name == expected.Name && current.Attribution == expected.Attribution && current.Source == expected.Source &&
        current.Impact == expected.Impact && current.Evidence == expected.Evidence &&
        current.Modern?.Kind == expected.Modern?.Kind && current.Modern?.Location == expected.Modern?.Location &&
        current.Modern?.ProgramPath == expected.Modern?.ProgramPath;

    private static StartupItem? FindTarget(StartupInventory inventory, StartupTarget target)
    {
        StartupItem? result = null;
        foreach (var item in inventory.Items)
        {
            if (item.Target != target) continue;
            if (result is not null) return null;
            result = item;
        }
        return result;
    }

    // Only one writer may run; the result and new IDs belong to the same selected view.
    private object Finish(Submission pending, string state, string message, StartupInventory? observed = null)
    {
        Projection? inventory = observed is null ? null : Project(observed, pending.Authorization.Expected.Target);
        lock (_gate)
        {
            if (!IsCurrent(pending))
            {
                if (pending.EnteredWriter && pending.View == _view) ResetView();
                return SubmissionReply(pending.Authorization.Id, "stale", StaleChoice);
            }
            _view = _choice = new();
            _rows = inventory?.Entries ?? new(StringComparer.Ordinal);
            _selectedId = inventory?.Observed?.Id;
            return SubmissionReply(pending.Authorization.Id, state, message, inventory);
        }
    }

    private bool IsCurrent(Submission pending) =>
        !_disposed && _submission == pending && _view == pending.View && _choice == pending.Choice &&
        !pending.Stop.IsCancellationRequested;

    private static object SubmissionReply(string id, string state, string message, Projection? projection = null) =>
        new
        {
            id, state, message,
            observed = projection?.Observed?.Status ?? "unknown",
            selectedId = projection?.Observed?.Id,
            inventory = projection?.Payload
        };
}
