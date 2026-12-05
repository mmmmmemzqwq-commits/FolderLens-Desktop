namespace FolderLens;

internal sealed partial class DesktopTempSession
{
    private Batch RunBatch(Confirmation confirmed, object view, CancellationToken caller)
    {
        void CommitCurrent(Action write)
        {
            lock (_gate)
            {
                if (_disposed || _view != view || caller.IsCancellationRequested)
                    throw new IOException("确认已失效，未处理。");
                write();
            }
        }

        var outcomes = new Outcome[confirmed.Items.Length];
        string? delta = null, measurement = null;
        if (confirmed.Mode == Mode.Purge)
        {
            if (!IsCurrent(view, caller))
            {
                for (int i = 0; i < outcomes.Length; i++)
                    outcomes[i] = Result(confirmed.Items[i], "skipped", "确认已失效，未处理。");
                measurement = "未执行删除，未测量可用空间。";
            }
            else
            {
                try
                {
                    var report = _recovery.PurgeBatch(confirmed.Items.Select(item => item.Copy!).ToArray(), CommitCurrent);
                    for (int i = 0; i < outcomes.Length; i++)
                    {
                        var item = report.Items[i];
                        outcomes[i] = Result(confirmed.Items[i], item.Status switch
                        {
                            TempPurgeStatus.Deleted => "success",
                            TempPurgeStatus.Skipped => "skipped",
                            _ => "unverified"
                        }, item.Detail);
                    }
                    if (report.FreeBeforeBytes is long before && report.FreeAfterBytes is long after)
                        delta = Exact((decimal)after - before);
                    else measurement = report.MeasurementNote ?? "未取得完整的操作前后读数。";
                }
                catch (Exception)
                {
                    for (int i = 0; i < outcomes.Length; i++)
                        outcomes[i] ??= Result(confirmed.Items[i], "unverified", "未能核实该暂存副本的删除结果。");
                    measurement = "未取得完整的操作前后读数。";
                }
            }
        }
        else
        {
            for (int i = 0; i < outcomes.Length; i++)
            {
                var item = confirmed.Items[i];
                if (!IsCurrent(view, caller))
                {
                    outcomes[i] = Result(item, "skipped", "确认已失效，未处理。");
                    continue;
                }
                try
                {
                    var report = confirmed.Mode == Mode.Stage ? _recovery.Stage(item.Preview!, CommitCurrent) :
                        _recovery.Restore(item.Copy!, CommitCurrent);
                    outcomes[i] = Result(item, report.Success ? "success" : "skipped", report.Detail);
                }
                catch (Exception)
                {
                    outcomes[i] = Result(item, "unverified", "未能核实该项的操作结果。");
                }
            }
        }

        return new(Opaque(), WireMode(confirmed.Mode), DateTimeOffset.Now, outcomes,
            Exact(confirmed.Items.Sum(item => (decimal)item.Bytes)), delta, measurement);
    }

    private static Outcome Result(Target target, string status, string detail) =>
        new(target.Row.Id, target.Row.Name, target.Row.Path, target.Row.Bytes, status, detail);
}
