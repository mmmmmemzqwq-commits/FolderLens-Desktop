using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FolderLens;

internal sealed record CleanupRecycleStats(long? Count, string? Bytes);
internal sealed record CleanupDownloadFile(ContentsFolder Parent, BrowserFileItem Item, long Bytes, long LastWrite, long ChangeTime);
internal sealed record CleanupDownloadScan(CleanupDownloadFile[] Files, bool Partial);

internal sealed class DesktopCleanupActions(
    Func<bool> confirmPermanentRecycle, Func<nint> owner, Func<string?> resolveDownloads,
    Func<CleanupRecycleStats> query, Func<(string Device, ulong Free)?> capacity,
    Func<nint, int> empty, Action<string>? recycleFixture = null, TimeProvider? timeProvider = null)
{
    private const int MaxRows = 200, MaxSelection = 64;
    private static readonly TimeSpan GrantDuration = TimeSpan.FromSeconds(90), ObservationDuration = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> Extensions = new([".exe", ".msi", ".msix", ".iso", ".cab"], StringComparer.OrdinalIgnoreCase);
    private static readonly DiagnosticContextBuilder.FieldScrubber SafeNames = new("", "", false, null);
    private static readonly CleanupRecycleStats UnknownStats = new(null, null);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _epoch;
    private Operation? _active;
    private DownloadObservation? _downloads;
    private RecycleObservation? _recycle;
    private Grant? _grant;

    private sealed record Operation(long Epoch, CancellationTokenSource Source)
    {
        internal CancellationToken Token => Source.Token;
    }
    private sealed record DownloadObservation(long ObservedAt, Dictionary<string, CleanupDownloadFile> Files);
    private sealed record RecycleObservation(long ObservedAt, CleanupRecycleStats Stats);
    private sealed record Selection(string Id, CleanupDownloadFile File);
    private sealed record Grant(string Token, long IssuedAt, Selection[]? Selected, CleanupRecycleStats? Recycle);
    private sealed record ItemResult(string Id, string Status, string Detail);

    internal DesktopCleanupActions(Func<bool> confirmPermanentRecycle, Func<nint> owner)
        : this(confirmPermanentRecycle, owner, DesktopDiskSession.ReadCleanupDownloadsPath, QueryRecycleBins, MeasureSystemVolume,
            hwnd => SHEmptyRecycleBinW(hwnd, null, 1 | 2 | 4)) { }

    internal void InvalidateView()
    {
        lock (_gate)
        {
            _epoch++;
            _grant = null;
            _downloads = null;
            _recycle = null;
            _active?.Source.Cancel();
        }
    }

    internal CleanupAiTarget? GetCleanupAiTarget(string id)
    {
        lock (_gate)
        {
            if (_active is not null || _downloads is not { } snapshot || !Recent(snapshot.ObservedAt, ObservationDuration) ||
                !snapshot.Files.TryGetValue(id, out var file)) return null;
            return new(id, "旧安装包", Path.GetFileName(file.Item.FullPath), Exact(file.Bytes),
                (int)Math.Clamp((_clock.GetUtcNow() - DateTime.FromFileTimeUtc(file.LastWrite)).TotalDays, 0, 365_000),
                "固定本机个人下载目录；已核验首层", CleanupRiskCatalog.Installer);
        }
    }

    internal async Task<object> ExecuteAsync(string op, JsonElement args, CancellationToken stop)
    {
        var ids = CheckArgs(op, args, out string? token);
        Operation current;
        lock (_gate)
        {
            stop.ThrowIfCancellationRequested();
            if (_active is not null)
                throw new InvalidOperationException("已有一项清理操作正在进行。");
            _active = current = new(_epoch, CancellationTokenSource.CreateLinkedTokenSource(stop));
        }
        try
        {
            if (op == "cleanup.recycle.commit")
            {
                var grant = Consume(token!, false, current);
                // Let WebView2's callback unwind before showing the native owner's modal.
                await Task.Yield();
                EnsureCurrent(current);
                if (!confirmPermanentRecycle())
                    return EmptyResult(grant.Token, false, null, "已取消，未清空回收站。");
                EnsureCurrent(current);
                nint hwnd = owner();
                if (hwnd == 0) return EmptyResult(grant.Token, false, null, "窗口已关闭，未清空回收站。");
                return await RunSta(() => EmptyRecycle(grant, hwnd, current)).ConfigureAwait(false);
            }
            return op switch
            {
                "cleanup.downloads.list" => await RunSta(() => ListDownloads(current)).ConfigureAwait(false),
                "cleanup.downloads.prepare" => PrepareDownloads(ids!, current),
                "cleanup.downloads.commit" => await RunSta(() => CommitDownloads(Consume(token!, true, current), current)).ConfigureAwait(false),
                "cleanup.recycle.stats" => await RunSta(() => ReadRecycle(current)).ConfigureAwait(false),
                "cleanup.recycle.prepare" => PrepareRecycle(current),
                "cleanup.cancel" => Cancel(token!, current),
                _ => throw new ArgumentException("未知清理操作。"),
            };
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
                current.Source.Dispose();
            }
        }
    }

    internal static bool IsInstallerName(string name)
    {
        if (name.Length is < 5 or > 255 || !Extensions.Contains(Path.GetExtension(name)) || !SafeNames.IsToolNameSafe(name))
            return false;
        foreach (Rune r in name.EnumerateRunes())
            if (r.Value == 0xfffd || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format)
                return false;
        return true;
    }

    private object ListDownloads(Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            _grant = null;
            _downloads = null;
        }
        CleanupDownloadScan scan;
        try
        {
            string? path = resolveDownloads();
            if (path is null) return new { rows = Array.Empty<object>(), issue = "未定位到固定本机用户下载目录；没有扫描其他位置。" };
            scan = BrowserFileOperations.ListDownloads(path, Cutoff(), MaxRows, op.Token);
            if (!string.Equals(resolveDownloads(), path, StringComparison.OrdinalIgnoreCase))
                return new { rows = Array.Empty<object>(), issue = "下载目录的位置已变更，请重新查看。" };
        }
        catch (Exception error) when (IsFileFailure(error))
        {
            return new { rows = Array.Empty<object>(), issue = "无法核验此下载目录；没有跟随链接或打开在线文件。" };
        }
        var entries = new Dictionary<string, CleanupDownloadFile>(StringComparer.Ordinal);
        var rows = scan.Files.OrderBy(x => x.LastWrite).ThenBy(x => x.Item.FullPath, StringComparer.OrdinalIgnoreCase).Select(file =>
        {
            string id = NewId();
            entries.Add(id, file);
            return new
            {
                id, name = Path.GetFileName(file.Item.FullPath), bytes = Exact(file.Bytes), path = file.Item.FullPath,
                time = DateTime.FromFileTimeUtc(file.LastWrite).ToString("O", CultureInfo.InvariantCulture), riskMeta = CleanupRiskCatalog.Installer,
            };
        }).ToArray();
        lock (_gate)
        {
            EnsureCurrent(op);
            _downloads = new(_clock.GetTimestamp(), entries);
        }
        return new { rows, issue = scan.Partial ? "仅列出已核验的旧安装包；部分项目被跳过或达到查看上限。" : null };
    }

    private object PrepareDownloads(string[] ids, Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            var snapshot = _downloads;
            if (snapshot is null || !Recent(snapshot.ObservedAt, ObservationDuration))
                throw new InvalidOperationException("下载目录清单已过期，请重新查看。");
            var selected = ids.Select(id => snapshot.Files.TryGetValue(id, out var file) ? new Selection(id, file) :
                throw new ArgumentException("所选项目不在当前下载目录清单。")).ToArray();
            _grant = new(NewId(), _clock.GetTimestamp(), selected, null);
            return new { token = _grant.Token, ids };
        }
    }

    private object CommitDownloads(Grant grant, Operation op)
    {
        var items = new List<ItemResult>();
        foreach (var entry in grant.Selected!)
        {
            EnsureCurrent(op);
            bool handedOff = false;
            try
            {
                void CheckAuthority()
                {
                    EnsureCurrent(op);
                    if (!Recent(grant.IssuedAt, GrantDuration) ||
                        !string.Equals(resolveDownloads(), entry.File.Parent.Path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("下载目录或清理确认已变化，请重新查看。");
                    EnsureCurrent(op);
                }
                CheckAuthority();
                string outcome = BrowserFileOperations.RecycleDownload(entry.File, Cutoff(), op.Token, () =>
                {
                    CheckAuthority();
                    if (!TryBeginShellMutation(op, grant)) throw new IOException("清理确认已过期，请重新查看。");
                },
                    out handedOff, recycleFixture);
                items.Add(new(entry.Id, "success", outcome));
            }
            catch (Exception error) when (IsFileFailure(error))
            {
                items.Add(handedOff ? new(entry.Id, "unverified", "Windows 未能核验是否移入回收站。没有尝试永久删除。") :
                    new(entry.Id, "skipped", "文件或位置已经变化，或 Windows 拒绝访问。未请求移入回收站。"));
            }
        }
        lock (_gate)
        {
            EnsureCurrent(op);
            _downloads = null;
            _recycle = null;
        }
        return new { token = grant.Token, items };
    }

    private object ReadRecycle(Operation op)
    {
        EnsureCurrent(op);
        var current = CheckRecycleStats(query());
        lock (_gate)
        {
            EnsureCurrent(op);
            _grant = null;
            _recycle = new(_clock.GetTimestamp(), current);
        }
        return current;
    }

    private object PrepareRecycle(Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            if (_recycle is not { Stats.Count: > 0 } observed || !Recent(observed.ObservedAt, ObservationDuration))
                throw new InvalidOperationException("请先刷新并核对非空的回收站。");
            _grant = new(NewId(), _clock.GetTimestamp(), null, observed.Stats);
            return new { token = _grant.Token };
        }
    }

    private object EmptyRecycle(Grant grant, nint hwnd, Operation op)
    {
        EnsureCurrent(op);
        var inspected = CheckRecycleStats(query());
        SetRecycle(inspected, op);
        if (inspected != grant.Recycle || inspected.Count is not > 0)
            return EmptyResult(grant.Token, false, null, "回收站状态已变化，未清空。请刷新并重新确认。");
        var before = capacity();
        if (!TryBeginShellMutation(op, grant))
            return EmptyResult(grant.Token, false, null, "确认已过期，未清空。请重试。");
        int result = empty(hwnd);
        var after = capacity();
        var observed = CheckRecycleStats(query());
        SetRecycle(observed, op);
        string? delta = before is { } old && after is { } next && old.Device == next.Device ?
            Exact((decimal)next.Free - old.Free) : null;
        bool verified = result == 0 && observed.Count == 0;
        return EmptyResult(grant.Token, verified, delta, verified ? "回收站已清空。" :
            "Windows 未能核验回收站已清空。请刷新查看剩余项目。");
    }

    private void SetRecycle(CleanupRecycleStats stats, Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            _recycle = new(_clock.GetTimestamp(), stats);
        }
    }

    private static object EmptyResult(string token, bool completed, string? deltaBytes, string message) =>
        new { token, completed, deltaBytes, message };

    private Grant Consume(string token, bool download, Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            if (_grant is not { } grant || grant.Token != token || !Recent(grant.IssuedAt, GrantDuration) ||
                download != (grant.Selected is not null))
                throw new InvalidOperationException("清理确认已取消、失效或不匹配。请重新查看。");
            _grant = null;
            return grant;
        }
    }

    private object Cancel(string token, Operation op)
    {
        lock (_gate)
        {
            EnsureCurrent(op);
            bool cancelled = _grant?.Token == token && Recent(_grant.IssuedAt, GrantDuration);
            if (cancelled) _grant = null;
            return new { token, cancelled };
        }
    }

    private void EnsureCurrent(Operation op)
    {
        lock (_gate)
        {
            op.Token.ThrowIfCancellationRequested();
            if (_active != op || _epoch != op.Epoch) throw new OperationCanceledException(op.Token);
        }
    }

    private bool TryBeginShellMutation(Operation op, Grant grant)
    {
        // Serialize the authorization handoff with view retirement, but never hold the UI/session
        // lock during a Shell call. An already-submitted native call cannot be recalled.
        lock (_gate)
        {
            EnsureCurrent(op);
            return Recent(grant.IssuedAt, GrantDuration);
        }
    }

    private long Cutoff() => _clock.GetUtcNow().UtcDateTime.AddDays(-30).ToFileTimeUtc();
    private bool Recent(long at, TimeSpan duration) => _clock.GetElapsedTime(at) < duration;
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string Exact(decimal value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool IsId(string? value) => value is { Length: 32 } &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string[]? CheckArgs(string op, JsonElement args, out string? token)
    {
        token = null;
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("无效清理参数。");
        string? expected = op switch
        {
            "cleanup.downloads.list" or "cleanup.recycle.stats" or "cleanup.recycle.prepare" => null,
            "cleanup.downloads.prepare" => "ids",
            "cleanup.downloads.commit" or "cleanup.recycle.commit" or "cleanup.cancel" => "token",
            _ => throw new ArgumentException("未知清理操作。"),
        };
        JsonElement value = default;
        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (property.Name != expected || value.ValueKind != JsonValueKind.Undefined) throw new ArgumentException("未知或重复清理参数。");
            value = property.Value;
        }
        if (expected is null) return null;
        if (expected == "token" && value.ValueKind == JsonValueKind.String && IsId(value.GetString()))
        { token = value.GetString(); return null; }
        if (expected == "ids" && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= MaxSelection)
        {
            var ids = new List<string>();
            foreach (var id in value.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.String || !IsId(id.GetString()) || ids.Contains(id.GetString()!, StringComparer.Ordinal))
                    throw new ArgumentException("所选项目编号无效或重复。");
                ids.Add(id.GetString()!);
            }
            return [.. ids];
        }
        throw new ArgumentException("缺少有效清理确认或所选项目。");
    }

    private static async Task<object> RunSta(Func<object> act)
    {
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadErrorMode(1 /* SEM_FAILCRITICALERRORS */, out uint previous))
                    throw new IOException("无法安全访问本机设备。");
                try { Application.OleRequired(); completion.SetResult(act()); }
                finally { SetThreadErrorMode(previous, out _); }
            }
            catch (OperationCanceledException error) { completion.SetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "FolderLens cleanup" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return await completion.Task.ConfigureAwait(false);
    }

    private static bool IsFileFailure(Exception error) => error is IOException or ArgumentException or UnauthorizedAccessException or
        NotSupportedException or Win32Exception or COMException;

    private static CleanupRecycleStats CheckRecycleStats(CleanupRecycleStats value) =>
        value.Count is >= 0 and <= 9_007_199_254_740_991L && ulong.TryParse(value.Bytes, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bytes)
            ? new(value.Count, Exact(bytes)) : UnknownStats;

    private static CleanupRecycleStats QueryRecycleBins()
    {
        var info = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
        return SHQueryRecycleBinW("", ref info) == 0 && info.Count >= 0 && info.Bytes >= 0 ?
            new(info.Count, Exact(info.Bytes)) : UnknownStats;
    }

    private static (string Device, ulong Free)? MeasureSystemVolume()
    {
        string directory = Environment.SystemDirectory;
        if (directory.Length < 3 || directory[1] != ':' || directory[2] != '\\') return null;
        char drive = char.ToUpperInvariant(directory[0]);
        var fixedDevice = DiagnosticSystemReader.FindFixedRoot(drive);
        if (fixedDevice is null || DiagnosticSystemReader.ReadDrive(fixedDevice) is not { Total: > 0 } capacity ||
            capacity.Free > capacity.Total || DiagnosticSystemReader.FindFixedRoot(drive) != fixedDevice) return null;
        return (fixedDevice, capacity.Free);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo { internal uint Size; internal long Bytes, Count; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo value);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHEmptyRecycleBinW(nint window, string? root, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint previous);
}
