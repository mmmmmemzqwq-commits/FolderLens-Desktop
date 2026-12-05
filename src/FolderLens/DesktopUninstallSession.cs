using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderLens;

internal sealed partial class DesktopUninstallSession : IDisposable
{
    private readonly IPilotUninstallBackend _backend;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private readonly HashSet<Work> _work = [];
    private readonly Dictionary<UninstallTarget, Attempt> _attempts = new(new TargetComparer());
    private Dictionary<string, InstalledApp> _rows = new(StringComparer.Ordinal);
    private Work? _listing;
    private Work? _inspection;
    private Confirmation? _confirmation;
    private Submission? _submission;
    private object _view = new();
    private (string Id, LocationWitness Witness)? _leftover;
    private bool _disposed;
    private DiagnosticAppsSnapshot? _diagnostic;

    private sealed record Row(string id, string name, string publisher, string source, string? sizeBytes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? installDate,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? displayVersion,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? installLocation,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? iconDataUrl,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? packageManaged);
    private sealed record Inventory(Dictionary<string, InstalledApp> Entries, Row[] Rows, string[] Notes,
        DiagnosticAppsSnapshot Diagnostic);
    private sealed record UninstallTarget(InstalledAppUninstallRegistration? Classic, ModernAppRegistration? Modern)
    {
        internal static UninstallTarget? From(InstalledApp app) => (app.UninstallRegistration, app.ModernRegistration) switch
        {
            ({ } classic, null) => new(classic, null),
            (null, { } modern) => new(null, modern),
            _ => null
        };
    }
    private sealed record Confirmation(string Id, string Token, UninstallTarget Target, PilotUninstallDecision Decision);
    private sealed record Attempt(UninstallTarget Target, PilotUninstallDecision Decision, PilotUninstallReceipt Receipt);
    private sealed record InspectionReply(string id, string state, string message, string? path, string[] arguments,
        bool mayPrompt, string? token, object? attempt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? signature,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? nonStandardDirectory);

    private sealed class Submission(Confirmation confirmation, object view, Work work)
    {
        public Confirmation Confirmation { get; } = confirmation;
        public object View { get; } = view;
        public Work Work { get; } = work;
        public bool EnteredBackend { get; set; }
        public bool Settled { get; set; }
        public Task<PilotUninstallReceipt>? Worker { get; set; }
        public bool Running => !Settled || Worker is { IsCompleted: false };
    }

    private sealed class TargetComparer : IEqualityComparer<UninstallTarget>
    {
        private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;

        public bool Equals(UninstallTarget? x, UninstallTarget? y) => ReferenceEquals(x, y) ||
            (x?.Classic is { } classic && y?.Classic is { } other &&
                classic.Id.Source == other.Id.Source && Identity.Equals(classic.Id.SubKey, other.Id.SubKey) &&
                classic == (other.Id == classic.Id ? other : other with { Id = classic.Id })) ||
            (x?.Modern is { } package && y?.Modern is { } candidate &&
                Identity.Equals(package.PackageFamilyName, candidate.PackageFamilyName) &&
                Identity.Equals(package.PackageFullName, candidate.PackageFullName));

        public int GetHashCode(UninstallTarget value) => value.Classic is { } classic
            ? HashCode.Combine(classic.Id.Source, Identity.GetHashCode(classic.Id.SubKey))
            : HashCode.Combine(Identity.GetHashCode(value.Modern!.PackageFamilyName), Identity.GetHashCode(value.Modern.PackageFullName));
    }

    internal DesktopUninstallSession(IPilotUninstallBackend backend) : this(backend, TimeSpan.FromSeconds(10)) { }

    internal DesktopUninstallSession(IPilotUninstallBackend backend, TimeSpan timeout)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        _timeout = timeout;
    }

    internal async Task<object> ExecuteAsync(string op, JsonElement args, nint owner, CancellationToken token)
    {
        bool needsId = op is "apps.inspect" or "apps.submit" or "apps.check" or "apps.location";
        if (!needsId && op is not ("apps.list" or "apps.clear")) throw new ArgumentException("没有这个应用操作。");
        var (id, confirmation) = ReadArgs(args, needsId, op == "apps.submit");
        return op switch
        {
            "apps.list" => await ListAsync(token).ConfigureAwait(false),
            "apps.clear" => Clear(token),
            "apps.inspect" => await InspectAsync(id!, token).ConfigureAwait(false),
            "apps.submit" => await SubmitAsync(id!, confirmation!, owner, token).ConfigureAwait(false),
            "apps.check" => await CheckAsync(id!, token).ConfigureAwait(false),
            "apps.location" => await LocationAsync(id!, token).ConfigureAwait(false),
            _ => throw new ArgumentException("没有这个应用操作。")
        };
    }

    private static (string? Id, string? Token) ReadArgs(JsonElement args, bool needsId, bool needsToken)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        string? id = null, token = null;
        foreach (var property in args.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: 32 } value ||
                !value.All(Uri.IsHexDigit))
                throw InvalidArgs();
            if (property.NameEquals("id") && needsId && id is null) id = value;
            else if (property.NameEquals("token") && needsToken && token is null) token = value;
            else throw InvalidArgs();
        }
        if ((needsId && id is null) || (needsToken && token is null)) throw InvalidArgs();
        return (id, token);
    }

    private static ArgumentException InvalidArgs() => new("应用操作参数无效。");
    private static string OpaqueId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private async Task<object> ListAsync(CancellationToken owner)
    {
        Work work;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RevokeConfirmation();
            _rows = new(StringComparer.Ordinal);
            _listing?.Cancel();
            _listing = null;
            owner.ThrowIfCancellationRequested();
            _listing = work = BeginWork(owner);
        }
        var worker = work.Start(() => ReadInventory(work.Token));
        try
        {
            Inventory inventory = await work.WaitAsync(worker).ConfigureAwait(false);
            lock (_gate)
            {
                RequireCurrentList(work);
                _rows = inventory.Entries;
                _diagnostic = inventory.Diagnostic;
                return new { rows = inventory.Rows, notes = inventory.Notes };
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                RequireCurrentList(work);
                throw new InvalidOperationException(error is TimeoutException
                    ? "读取已安装应用超时，请刷新重试。" : "未能读取已安装应用，请刷新重试。");
            }
        }
        finally { EndWork(work, worker); }
    }

    private void RequireCurrentList(Work work)
    {
        work.Caller.ThrowIfCancellationRequested();
        if (_disposed || _listing != work)
            throw new OperationCanceledException("这次应用清单读取已取消。", work.Token);
    }

    private Inventory ReadInventory(CancellationToken token)
    {
        InstalledInventory inventory = _backend.List(token);
        var entries = new Dictionary<string, InstalledApp>(inventory.Items.Count, StringComparer.Ordinal);
        var rows = new Row[inventory.Items.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var app = inventory.Items[i];
            string id;
            do { id = OpaqueId(); } while (!entries.TryAdd(id, app));
            rows[i] = new(id, app.Name, app.Publisher, app.Source, app.SizeBytes?.ToString(CultureInfo.InvariantCulture),
                app.InstallDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), app.DisplayVersion,
                app.ModernRegistration is { } modern ? modern.InstallLocation : RegisteredLocationLabel(app.UninstallRegistration?.InstallLocation),
                app.IconDataUrl, app.ModernRegistration is null ? null : true);
        }
        var largest = inventory.Items.Where(app => app.SizeBytes is >= 0)
            .OrderByDescending(app => app.SizeBytes)
            .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
            .Take(15).Select(app => new DiagnosticAppEntry(app.Name, app.Publisher, app.SizeBytes, app.Source))
            .ToArray();
        token.ThrowIfCancellationRequested();
        return new(entries, rows, [.. inventory.Notes],
            new(largest, inventory.Notes.Count != 0, inventory.Items.Count));
    }

    internal bool HasDiagnosticSnapshot { get { lock (_gate) return _diagnostic is not null; } }

    internal DiagnosticAppsSnapshot? GetDiagnosticSnapshot()
    {
        lock (_gate)
            return _diagnostic is { } snapshot ? snapshot with { Rows = [.. snapshot.Rows] } : null;
    }

    private object Clear(CancellationToken owner)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RevokeConfirmation();
            owner.ThrowIfCancellationRequested();
            return new { cleared = true };
        }
    }

    internal void InvalidateView()
    {
        lock (_gate)
        {
            if (!_disposed) RevokeConfirmation();
        }
    }

    // Runs synchronously under the state gate, before any new request awaits native work.
    private void RevokeConfirmation()
    {
        _view = new();
        _leftover = null;
        _confirmation = null;
        _inspection?.Cancel();
        if (_submission is { EnteredBackend: false, Settled: false } queued)
            queued.Work.Cancel();
    }

    private async Task<object> InspectAsync(string id, CancellationToken owner)
    {
        Work work;
        UninstallTarget target;
        Attempt? attempt;
        object view;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RevokeConfirmation();
            owner.ThrowIfCancellationRequested();
            view = _view;
            if (!_rows.TryGetValue(id, out var entry)) return StaleInspection(id);
            if (UninstallTarget.From(entry) is not { } observed)
                return Inspection(id, Decision("unsupported", "此应用没有可用的卸载登记。"));
            target = observed;
            _attempts.TryGetValue(target, out attempt);
            if (attempt is not null && LocksRetry(attempt.Receipt.State))
                return Inspection(id, attempt.Decision, attempt: attempt);
            if (_submission is { Running: true })
                return Inspection(id, Decision("changed", "另一项卸载请求正在处理。"), attempt: attempt);
            _inspection = work = BeginWork(owner);
        }

        var worker = work.Start(() => target.Modern is { } package
            ? _backend.InspectModern(package, work.Token) : _backend.Inspect(target.Classic!, work.Token));
        try
        {
            PilotUninstallDecision decision;
            try
            {
                var result = await work.WaitAsync(worker).ConfigureAwait(false);
                decision = NormalizeDecision(result, target.Modern is not null);
            }
            catch (Exception error)
            {
                decision = Decision("unverified", error is TimeoutException ? "核实卸载方式超时。" : "未能核实卸载方式。");
            }

            lock (_gate)
            {
                owner.ThrowIfCancellationRequested();
                if (_disposed) throw new OperationCanceledException("这次核实已取消。", work.Token);
                if (_view != view) return StaleInspection(id);
                string? token = null;
                if (Ready(decision) && !work.Token.IsCancellationRequested && _submission is not { Running: true })
                {
                    token = OpaqueId();
                    _confirmation = new(id, token, target, decision);
                }
                return Inspection(id, decision, token, attempt);
            }
        }
        finally { EndWork(work, worker); }
    }

    private static bool Ready(PilotUninstallDecision decision) => decision.State is "vendor" or "windows" or "store";
    private static PilotUninstallDecision Decision(string state, string message) => new(state, message, null, [], false, "");
    private static object StaleInspection(string id) => Inspection(id, Decision("changed", "应用选择已变化，请重新核实。"));

    private static PilotUninstallDecision NormalizeDecision(PilotUninstallDecision decision, bool modern)
    {
        if (Ready(decision) && modern == (decision.State == "store") && !string.IsNullOrWhiteSpace(decision.Stamp))
            return decision with
            {
                Arguments = [.. decision.Arguments],
                NonStandardDirectory = !modern && decision.Path is [var drive, ':', '\\', _, ..] &&
                    char.IsAsciiLetter(drive) ? decision.NonStandardDirectory : null
            };
        if (decision.State is "missing" or "unverified" or "unsupported" or "changed")
            return decision with { Arguments = [], MayPrompt = false, Signature = null, NonStandardDirectory = null };
        return Decision("unverified", "未能核实卸载目标。");
    }

    private static object Inspection(string id, PilotUninstallDecision decision, string? token = null, Attempt? attempt = null) =>
        new InspectionReply(id, decision.State, decision.Message, decision.Path, [.. decision.Arguments], decision.MayPrompt, token,
            attempt is null ? null : new
            {
                state = attempt.Receipt.State,
                message = attempt.Receipt.Message,
                canCheck = attempt.Receipt.CanCheck
            }, decision.Signature, decision.NonStandardDirectory);

    private async Task<object> SubmitAsync(string id, string token, nint window, CancellationToken owner)
    {
        Submission pending;
        Task<PilotUninstallReceipt> worker;
        lock (_gate)
        {
            RequireOpen(owner);
            if (_submission is { Running: true }) return Receipt(id, new("notSent", "另一项卸载请求正在处理。", false));
            if (_confirmation is not { } confirmed || confirmed.Id != id || confirmed.Token != token)
                return Receipt(id, StaleReceipt());
            _confirmation = null; // Reserving is atomic with consuming the one-use token.
            var work = BeginWork(owner);
            _submission = pending = new(confirmed, _view, work);
            pending.Worker = worker = work.Start(() => EnterBackend(pending, window));
        }

        try
        {
            PilotUninstallReceipt? result;
            try { result = await pending.Work.WaitAsync(worker).ConfigureAwait(false); }
            catch (Exception) { result = null; }
            lock (_gate)
            {
                var confirmed = pending.Confirmation;
                var receipt = result is not null ? NormalizeReceipt(result) :
                    pending.EnteredBackend ? UncertainReceipt() :
                    _disposed || owner.IsCancellationRequested ? CancelledReceipt() :
                    pending.View != _view ? StaleReceipt() : new("notSent", "卸载请求未发出，请重新核实。", false);
                pending.Settled = true;
                if (_submission == pending && !pending.Running) _submission = null;
                if (!_disposed && pending.EnteredBackend)
                    _attempts[confirmed.Target] = new(confirmed.Target, confirmed.Decision, receipt);
                return Receipt(id, receipt);
            }
        }
        finally { EndWork(pending.Work, worker); }
    }

    private PilotUninstallReceipt EnterBackend(Submission pending, nint owner)
    {
        var confirmation = pending.Confirmation;
        var expected = confirmation.Decision with { Arguments = [.. confirmation.Decision.Arguments] };
        lock (_gate)
        {
            if (_disposed || pending.Work.Caller.IsCancellationRequested) return CancelledReceipt();
            if (pending.View != _view) return StaleReceipt();
            if (pending.Settled || pending.Work.Expired || pending.Work.Token.IsCancellationRequested)
                return new("notSent", "卸载请求未发出，请重新核实。", false);
            // From this boundary the native backend owns final revalidation and may submit.
            // Without a definite receipt a cancellation/error cannot prove that it did not submit.
            pending.EnteredBackend = true;
        }
        return confirmation.Target.Modern is { } package
            ? _backend.SubmitModern(package, expected, pending.Work.Token)
            : _backend.Submit(confirmation.Target.Classic!, expected, pending.Work.Token, owner);
    }

    private static bool LocksRetry(string state) => state is "started" or "requested" or "failed" or "uncertain";

    private static PilotUninstallReceipt NormalizeReceipt(PilotUninstallReceipt receipt) => receipt.State switch
    {
        "started" or "requested" => receipt,
        "failed" or "uncertain" => receipt with { CanCheck = true },
        "cancelled" or "notSent" or "changed" => receipt with { CanCheck = false },
        _ => UncertainReceipt()
    };

    private static PilotUninstallReceipt UncertainReceipt() => new("uncertain", "无法确认卸载请求是否已发出；可核对原安装登记。", true);
    private static PilotUninstallReceipt StaleReceipt() => new("changed", "卸载确认已失效，请重新核实。", false);
    private static PilotUninstallReceipt CancelledReceipt() => new("cancelled", "卸载请求已取消。", false);
    private static object Receipt(string id, PilotUninstallReceipt receipt) =>
        new { id, state = receipt.State, message = receipt.Message, canCheck = receipt.CanCheck };

    private async Task<object> CheckAsync(string id, CancellationToken owner)
    {
        Work work;
        Attempt attempt;
        Dictionary<string, InstalledApp> scope;
        object view;
        lock (_gate)
        {
            RequireOpen(owner);
            _leftover = null;
            view = _view;
            scope = _rows;
            if (!scope.TryGetValue(id, out var item) || UninstallTarget.From(item) is not { } target ||
                !_attempts.TryGetValue(target, out var stored) || !stored.Receipt.CanCheck)
                return CheckResult(id, "unknown", "没有可核对的卸载请求。");
            attempt = stored;
            work = BeginWork(owner);
        }
        var worker = work.Start(() =>
        {
            if (attempt.Target.Modern is { } package)
                return (_backend.CheckModern(package, work.Token), null);
            var registration = attempt.Target.Classic!;
            var status = _backend.Check(registration, work.Token);
            var leftover = status == RegistrationRemovalStatus.RegistrationRemoved ? ReadLocation(registration.InstallLocation, work.Token) : null;
            return (status, leftover);
        });
        try
        {
            RegistrationRemovalStatus status;
            LocationWitness? leftover = null;
            try { (status, leftover) = await work.WaitAsync(worker).ConfigureAwait(false); }
            catch (Exception) { status = RegistrationRemovalStatus.Unknown; }
            lock (_gate)
            {
                owner.ThrowIfCancellationRequested();
                if (_disposed) throw new OperationCanceledException("这次核对已取消。", work.Token);
                if (_rows != scope || _view != view) return CheckResult(id, "unknown", "应用选择已变化，请重新选择。");
                if (leftover is not null) _leftover = (id, leftover);
                if (attempt.Target.Modern is not null)
                    return status switch
                    {
                        RegistrationRemovalStatus.StillRegistered => CheckResult(id, "present", "原应用包仍安装在当前用户下。"),
                        RegistrationRemovalStatus.RegistrationRemoved => CheckResult(id, "removed", "已核实当前用户的原应用包已移除。"),
                        RegistrationRemovalStatus.Changed => CheckResult(id, "changed", "应用包身份或版本已变化。"),
                        _ => CheckResult(id, "unknown", "未能核实原应用包的状态。")
                    };
                return status switch
                {
                    RegistrationRemovalStatus.StillRegistered => CheckResult(id, "present", "原安装登记仍在。"),
                    RegistrationRemovalStatus.RegistrationRemoved => leftover is null
                        ? CheckResult(id, "removed", "原安装登记已移除。")
                        : new { id, state = "removed", message = "原安装登记已移除。", canInspectLocation = true },
                    RegistrationRemovalStatus.Changed => CheckResult(id, "changed", "原安装登记已变化。"),
                    _ => CheckResult(id, "unknown", "未能核对原安装登记。")
                };
            }
        }
        finally { EndWork(work, worker); }
    }

    private static object CheckResult(string id, string state, string message) => new { id, state, message };

    private void RequireOpen(CancellationToken owner)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        owner.ThrowIfCancellationRequested();
    }

    private Work BeginWork(CancellationToken owner)
    {
        var work = new Work(owner, _timeout);
        _work.Add(work);
        return work;
    }

    private void EndWork(Work work, Task worker)
    {
        lock (_gate)
        {
            if (_listing == work) _listing = null;
            if (_inspection == work) _inspection = null;
            _work.Remove(work);
        }
        work.DisposeAfter(worker);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _diagnostic = null;
            _rows.Clear();
            _attempts.Clear();
            RevokeConfirmation();
            foreach (var work in _work) work.Cancel();
            _listing = _inspection = null;
            _submission = null;
            _work.Clear();
        }
    }
}
