using System.ComponentModel;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderLens;

internal sealed partial class DesktopStartupSession : IDisposable
{
    private const string SettingsUri = WindowsTools.StartupSettings;
    private const string StaleChoice = "启动项选择已变化，请刷新后重新确认。";
    private const string Busy = "正在读回自启状态，请稍后刷新。";
    private readonly Func<CancellationToken, StartupInventory> _read;
    private readonly Func<StartupItem, StartupState, CancellationToken, StartupChangeResult> _apply;
    private readonly Action<string> _launchSettings;
    private readonly object _gate = new();
    private Dictionary<string, Entry> _rows = new(StringComparer.Ordinal);
    private object _view = new();
    private object _choice = new();
    private string? _selectedId;
    private Authorized? _authorization;
    private Submission? _submission;
    private bool _openingSettings;
    private bool _disposed;
    private DiagnosticStartupSnapshot? _diagnostic;

    private sealed record Row(string Id, string Name, string Software, string Source, string Status,
        string Attribution, string Evidence, string Impact, bool CanChange, string? Reason,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ModernRow? Modern,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DefaultEnabled);
    private sealed record ModernRow(string Kind, string Location, string? ProgramPath, string[] Triggers, string? Publisher);
    private sealed record Entry(StartupItem Item, Row Row);
    private sealed record InventoryReply(Row[] Rows, string[] Notes);
    private sealed record Projection(Dictionary<string, Entry> Entries, InventoryReply Payload, Row? Observed);
    private sealed record Authorized(string Id, string Token, StartupItem Expected, StartupState Desired);

    internal DesktopStartupSession(string anchor, string[] segments) :
        this(new ManagedServiceRestoreStore(anchor, segments)) { }

    private DesktopStartupSession(ManagedServiceRestoreStore restores) :
        this(token => StartupCatalog.Read(token, restores),
            (item, desired, token) => StartupSwitches.Apply(item, desired, token, restores), WindowsTools.OpenStartupTool) { }

    internal DesktopStartupSession(Func<CancellationToken, StartupInventory> read,
        Func<StartupItem, StartupState, CancellationToken, StartupChangeResult> apply, Action<string> launchSettings)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _launchSettings = launchSettings ?? throw new ArgumentNullException(nameof(launchSettings));
    }

    internal async Task<object> ExecuteAsync(string op, JsonElement args, CancellationToken token)
    {
        bool needsId = op is "startup.select" or "startup.prepare" or "startup.submit" or "startup.settings";
        if (!needsId && op is not ("startup.list" or "startup.clear"))
            throw new ArgumentException("没有这个启动项操作。");
        var (id, confirmation) = ReadArgs(args, needsId, op == "startup.submit");
        return op switch
        {
            "startup.list" => await ListAsync(token).ConfigureAwait(false),
            "startup.select" => Select(id!, token),
            "startup.prepare" => Prepare(id!, token),
            "startup.submit" => await SubmitAsync(id!, confirmation!, token).ConfigureAwait(false),
            "startup.clear" => Clear(token),
            "startup.settings" => await OpenSettingsAsync(id!, token).ConfigureAwait(false),
            _ => throw new ArgumentException("没有这个启动项操作。")
        };
    }

    private static (string? Id, string? Token) ReadArgs(JsonElement args, bool needsId, bool needsToken)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        string? id = null, token = null;
        foreach (var property in args.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: 32 } value ||
                !value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
                throw InvalidArgs();
            if (property.NameEquals("id") && needsId && id is null) id = value;
            else if (property.NameEquals("token") && needsToken && token is null) token = value;
            else throw InvalidArgs();
        }
        if ((needsId && id is null) || (needsToken && token is null)) throw InvalidArgs();
        return (id, token);
    }

    private static ArgumentException InvalidArgs() => new("启动项操作参数无效。");
    private static string OpaqueId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private async Task<object> ListAsync(CancellationToken token)
    {
        object view;
        lock (_gate)
        {
            RequireOpen(token);
            if (_submission is not null || _openingSettings) throw new InvalidOperationException(Busy);
            ResetView();
            view = _view;
        }

        (Projection Inventory, DiagnosticStartupSnapshot Diagnostic) observed;
        try
        {
            observed = await Task.Run(() =>
            {
                StartupInventory inventory = _read(token);
                return (Project(inventory, null, token), CreateDiagnosticSnapshot(inventory, token));
            }, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_gate) RequireView(view, token);
            throw new InvalidOperationException(IsPermissionError(error)
                ? "无法读取启动项：当前账户没有读取权限。" : "无法读取启动项，请刷新列表。");
        }
        lock (_gate)
        {
            RequireView(view, token);
            _rows = observed.Inventory.Entries;
            _diagnostic = observed.Diagnostic;
            return observed.Inventory.Payload;
        }
    }

    internal bool HasDiagnosticSnapshot { get { lock (_gate) return _diagnostic is not null; } }

    internal DiagnosticStartupSnapshot? GetDiagnosticSnapshot()
    {
        lock (_gate)
            return _diagnostic is { } snapshot ? snapshot with { Rows = [.. snapshot.Rows] } : null;
    }

    private static DiagnosticStartupSnapshot CreateDiagnosticSnapshot(StartupInventory inventory, CancellationToken token)
    {
        var rows = new List<DiagnosticStartupEntry>(20);
        int enabled = 0, disabled = 0;
        foreach (StartupItem item in inventory.Items)
        {
            token.ThrowIfCancellationRequested();
            switch (item.Switch.State)
            {
                case StartupState.Enabled:
                    enabled++;
                    if (rows.Count < 20)
                        rows.Add(new(item.Name, item.Source, item.Attribution.Label, item.Attribution.Publisher));
                    break;
                case StartupState.Disabled:
                    disabled++;
                    break;
            }
        }
        int count = inventory.Items.Count;
        return new([.. rows], inventory.Notes.Count != 0, count, enabled, disabled, count - enabled - disabled);
    }

    private object Select(string id, CancellationToken token)
    {
        lock (_gate)
        {
            RequireOpen(token);
            if (!_rows.ContainsKey(id)) return new { id, selected = false };
            // A repeated selection also withdraws a cancelled confirmation.
            RevokeChoice();
            _selectedId = id;
            return new { id, selected = true };
        }
    }

    private object Prepare(string id, CancellationToken token)
    {
        lock (_gate)
        {
            RequireOpen(token);
            if (_selectedId != id || !_rows.TryGetValue(id, out Entry? entry))
                return new { id, state = "stale", message = StaleChoice, confirmation = (object?)null };
            _authorization = null;
            if (_submission is not null || _openingSettings)
                return new { id, state = "blocked", message = Busy, confirmation = (object?)null };
            if (!entry.Row.CanChange)
                return new { id, state = "blocked", message = entry.Row.Reason!, confirmation = (object?)null };
            if (entry.Item.Target is { } target && StartupSwitches.ManagedChangeBlock(target) is { } blocked)
                return new { id, state = "blocked", message = blocked, confirmation = (object?)null };

            var expected = entry.Item;
            var desired = expected.Switch.State == StartupState.Enabled ? StartupState.Disabled : StartupState.Enabled;
            var authorization = _authorization = new(id, OpaqueId(), expected, desired);
            return new
            {
                id, state = "ready", message = "",
                confirmation = new
                {
                    token = authorization.Token, name = expected.Name, source = expected.Source, impact = expected.Impact,
                    before = Status(expected.Switch.State), after = Status(desired)
                }
            };
        }
    }

    private object Clear(CancellationToken token)
    {
        lock (_gate)
        {
            RequireOpen(token);
            ResetView();
            return new { cleared = true };
        }
    }

    private async Task<object> OpenSettingsAsync(string id, CancellationToken token)
    {
        object choice;
        string destination;
        lock (_gate)
        {
            RequireOpen(token);
            if (_selectedId != id || !_rows.TryGetValue(id, out Entry? entry) ||
                entry.Row.CanChange && entry.Item.Modern is null ||
                _submission is not null || _openingSettings)
                return new { id, opened = false };
            choice = _choice;
            destination = entry.Item.Modern?.SettingsTarget switch
            {
                StartupSettingsTarget.TaskScheduler => "taskschd.msc",
                StartupSettingsTarget.Services => "services.msc",
                _ => SettingsUri
            };
            _openingSettings = true;
        }

        try
        {
            bool opened = await Task.Run(() =>
            {
                lock (_gate)
                    if (_disposed || _choice != choice || token.IsCancellationRequested) return false;
                // Only the fixed console is opened; no target state changes. MMC
                // may wait for Windows consent, so never hold the view lock here.
                try { _launchSettings(destination); return true; }
                catch (Exception) { return false; }
            }).ConfigureAwait(false);
            lock (_gate) return new { id, opened = opened && !_disposed && _choice == choice && !token.IsCancellationRequested };
        }
        finally
        {
            lock (_gate) _openingSettings = false;
        }
    }

    // Called synchronously by the host when the page changes or closes.
    internal void InvalidateView()
    {
        lock (_gate)
            if (!_disposed) ResetView();
    }

    private void ResetView()
    {
        _view = new();
        _rows = new(StringComparer.Ordinal);
        RevokeChoice();
    }

    private void RevokeChoice()
    {
        _choice = new();
        _selectedId = null;
        _authorization = null;
        if (_submission is { Cancelling: null } pending)
            pending.Cancelling = pending.Stop.CancelAsync();
    }

    private void RequireOpen(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
    }

    private void RequireView(object view, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || view != _view) throw new OperationCanceledException("启动项视图已关闭或刷新。");
    }

    private static Projection Project(StartupInventory inventory, StartupTarget? target, CancellationToken token = default)
    {
        var duplicates = inventory.Items.Where(item => item.Target is not null)
            .GroupBy(item => item.Target!)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        var entries = new Dictionary<string, Entry>(inventory.Items.Count, StringComparer.Ordinal);
        var rows = new Row[inventory.Items.Count];
        Row? observed = null;
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            StartupItem item = inventory.Items[i];
            bool duplicate = item.Target is not null && duplicates.Contains(item.Target);
            string? reason = BlockReason(item, duplicate);
            Row row;
            do
            {
                row = new(OpaqueId(), item.Name, item.Attribution.Product ?? "未核实", item.Source,
                    Status(item.Switch.State), item.Attribution.Level,
                    item.Evidence, item.Impact, reason is null, reason, item.Modern is { } modern ?
                        new(modern.Kind switch { StartupModernKind.ScheduledTask => "task", StartupModernKind.Service => "service", _ => "msix" },
                            modern.Location, modern.ProgramPath, [.. modern.Triggers], item.Attribution.Publisher) : null,
                    StartupSwitches.IsDefaultRun(item.Switch) ? true : null);
            } while (!entries.TryAdd(row.Id, new(item, row)));
            rows[i] = row;
            if (target is not null && !duplicate && item.Target == target) observed = row;
        }
        return new(entries, new(rows, [.. inventory.Notes]), observed);
    }

    private static string? BlockReason(StartupItem item, bool duplicate = false)
    {
        if (duplicate) return "同一启动入口有多个无法区分的条目。";
        string? reason = string.IsNullOrWhiteSpace(item.Switch.Reason) ? null : item.Switch.Reason;
        if (item.Modern is { } modern &&
            (item.Target is not { } managed || (modern.Kind switch
            {
                StartupModernKind.Service => managed.Source != StartupSourceKind.ManagedService,
                StartupModernKind.ScheduledTask => managed.Source != StartupSourceKind.ManagedTask,
                _ => true
            })))
            return reason ?? "在 FolderLens 中只读。";
        if (item.Switch.State is not (StartupState.Enabled or StartupState.Disabled))
            return reason ?? "自启状态未知，暂不能更改。";
        if (item.Target is null) return "没有可核对的启动入口身份。";
        if (StartupSwitches.ManagedChangeBlock(item.Target) is { } blocked) return blocked;
        if (string.IsNullOrWhiteSpace(item.Switch.Snapshot)) return "缺少可核对的启动批准记录。";
        return item.Switch.CanChange ? null : reason ?? "此来源暂不支持在应用内更改。";
    }

    private static string Status(StartupState state) => state switch
    {
        StartupState.Enabled => "enabled",
        StartupState.Disabled => "disabled",
        _ => "unknown"
    };

    private static bool IsPermissionError(Exception error) =>
        error is UnauthorizedAccessException or SecurityException or Win32Exception { NativeErrorCode: 5 };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _diagnostic = null;
            ResetView();
        }
    }
}
