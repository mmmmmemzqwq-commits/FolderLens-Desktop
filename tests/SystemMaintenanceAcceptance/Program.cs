using System.Text.Json;
using FolderLens;

static void Check(bool facts, string because) { if (!facts) throw new Exception(because); }
static async Task Reject(Func<Task> action)
{
    try { await action(); }
    catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException) { return; }
    throw new Exception("unexpected maintenance acceptance");
}
static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
static string Word(JsonElement obj, string key) => obj.GetProperty(key).GetString() ?? throw new Exception(key);
static Task<JsonElement> Call(SystemMaintenanceService service, string route, object? args = null, string? requestId = null,
    Action<string>? progress = null, CancellationToken cancel = default) =>
    CallRaw(service, route, JsonSerializer.SerializeToElement(args ?? new {}), requestId, progress, cancel);
static async Task<JsonElement> CallRaw(SystemMaintenanceService service, string route, JsonElement args, string? requestId = null,
    Action<string>? progress = null, CancellationToken cancel = default) => JsonSerializer.SerializeToElement(
    await service.ExecuteAsync("maintenance." + route, args, requestId ?? Guid.NewGuid().ToString("D"), progress ?? (_ => {}), cancel),
    new JsonSerializerOptions(JsonSerializerDefaults.Web));

await RunnerPolicyTests.RunAsync();
var clock = new FakeTime();
var launches = new List<(MaintenanceTool Tool, string Args, bool Elevated)>();
bool nativeApproval = true, retireAtBoundary = false, denyUac = false, rejectHelperInstall = false;
int nativePrompts = 0, sampledAfterTool = 0;
int exitCode = 0;
string? report = null;
string compactOutput = "The system is in the Compact state. It will remain in this state unless an administrator changes it.";
string hibernateState = "present";
string hibernateMode = "unknown";
string volumeAfter = "fixed-volume";
TaskCompletionSource? release = null, launched = null;
SystemMaintenanceService? service = null;
service = new(SystemMaintenanceServiceTestRunner, () => new(hibernateState, hibernateState == "present" ? "4000" : null, "present", hibernateMode),
    () => Interlocked.Exchange(ref sampledAfterTool, 0) == 0 ? ("fixed-volume", 200UL) : (volumeAfter, 193UL),
    _ => { nativePrompts++; return nativeApproval; }, clock);

async Task<MaintenanceProcessResult> SystemMaintenanceServiceTestRunner(MaintenanceCommand command, Func<bool> authorize, Action<string> progress)
{
    if (retireAtBoundary) service!.InvalidateView();
    if (rejectHelperInstall) return new("untrustedLocation", null);
    if (!authorize()) return new("notStarted", null);
    if (command.Elevated && denyUac) return new("denied", null);
    launches.Add((command.Tool, string.Join(' ', command.Args), command.Elevated));
    if (!command.Elevated) return new("exited", 0, compactOutput);
    progress("fixture-tool-running");
    launched?.TrySetResult();
    if (release is not null) await release.Task;
    Interlocked.Exchange(ref sampledAfterTool, 1);
    return new("exited", exitCode, report);
}

Task<JsonElement> Prepare(string operation) => Call(service, "prepare", new { operation });
async Task<string> PrepareAfterFlight(string operation)
{
    for (int attempt = 0; ; attempt++)
    {
        try { return Word(await Prepare(operation), "token"); }
        catch (InvalidOperationException error) when (attempt < 99 && error.Message.StartsWith("上一项系统维护", StringComparison.Ordinal))
        { await Task.Delay(15); }
    }
}
async Task<JsonElement> Commit(string operation, Action<string>? progress = null) =>
    await Call(service, "commit", new { token = Word(await Prepare(operation), "token") }, progress: progress);

await Reject(() => Prepare("powershell"));
await Reject(() => Prepare("winsxs.cleanup /ResetBase"));
await Reject(() => Prepare("update.delivery"));
await Reject(() => Prepare("compactos.query"));
await Reject(() => CallRaw(service, "prepare", Json("""{"operation":"winsxs.cleanup","operation":"winsxs.analyze"}""")));
await Reject(() => Call(service, "prepare", new { operation = "winsxs.cleanup", arguments = new[] { "/ResetBase" } }));
await Reject(() => Call(service, "query", new { operation = "hibernate.status", path = @"C:\Windows\Installer" }));
await Reject(() => Call(service, "query", new { operation = "winsxs.analyze" }));
await Reject(() => Call(service, "commit", new { token = new string('a', 32), path = @"C:\Temp\dism.exe" }));
Check(launches.Count == 0 && nativePrompts == 0, "rejected input invoked executor or native confirmation");

var token = Word(await Prepare("winsxs.cleanup"), "token");
Check((await Call(service, "cancel", new { token })).GetProperty("cancelled").GetBoolean(), "cancel must revoke actual token");
await Reject(() => Call(service, "commit", new { token }));
token = Word(await Prepare("winsxs.cleanup"), "token");
service.InvalidateView();
await Reject(() => Call(service, "commit", new { token }));
token = Word(await Prepare("winsxs.cleanup"), "token");
clock.Advance(TimeSpan.FromMinutes(2));
await Reject(() => Call(service, "commit", new { token }));
token = Word(await Prepare("winsxs.cleanup"), "token");
_ = await Prepare("winsxs.analyze");
await Reject(() => Call(service, "commit", new { token }));
Check(launches.Count == 0 && nativePrompts == 0, "cancel/expiry/leave should not request UAC");
nativeApproval = false;
Check(Word(await Commit("winsxs.cleanup"), "outcome") == "cancelled" && launches.Count == 0, "native Cancel cannot launch Windows");
nativeApproval = true; retireAtBoundary = true;
Check(Word(await Commit("winsxs.cleanup"), "outcome") == "cancelled" && launches.Count == 0, "retired view crossed native authority boundary");
retireAtBoundary = false;
denyUac = true;
token = await PrepareAfterFlight("winsxs.cleanup");
Check(Word(await Call(service, "commit", new { token }), "outcome") == "denied" && launches.Count == 0,
    "UAC refusal cannot report an executed command");
denyUac = false;
Console.WriteLine("PASS strict enum and schema; no paths or flags; one-shot cancel, expiry, wrong epoch, native authorization before launch");

rejectHelperInstall = true;
token = Word(await Prepare("winsxs.analyze"), "token");
var blockedAnalysis = await Call(service, "commit", new { token });
Check(Word(blockedAnalysis, "outcome") == "untrustedLocation" && launches.Count == 0 &&
    blockedAnalysis.GetProperty("exitCode").ValueKind == JsonValueKind.Null &&
    blockedAnalysis.GetProperty("deltaBytes").ValueKind == JsonValueKind.Null,
    "WinSxS helper preflight denial is a distinct non-launch, not a measured failure");
await Reject(() => Call(service, "commit", new { token }));
Check(Word(await Commit("winsxs.cleanup"), "outcome") == "failed" && launches.Count == 0,
    "helper installation outcome is not accepted for a mutation");
rejectHelperInstall = false;
Console.WriteLine("PASS WinSxS install-location preflight rejection is explicit and never implies a running tool or measured delta");

var status = (await Call(service, "query", new { operation = "hibernate.status" })).GetProperty("status").GetProperty("hibernate");
Check(Word(status, "battery") == "present" && Word(status, "bytes") == "4000" && launches.Count == 0, "hibernate metadata must not launch any process");
var compact = (await Call(service, "query", new { operation = "compactos.query" })).GetProperty("status");
Check(Word(compact, "compactOs") == "enabled" && launches.Single() == (MaintenanceTool.Compact, "/CompactOS:query", false), "CompactOS query not confined to ordinary read");
Check(Word(await Commit("winsxs.analyze"), "outcome") == "unverified", "DISM exit alone must not fabricate report");
report = "Component Store (WinSxS) information:\nBackups and Disabled Features : 2.00 GB\nCache and Temporary Data : 3 MB\nComponent Store Cleanup Recommended : Yes\nThe operation completed successfully.";
var analysis = await Commit("winsxs.analyze");
Check(Word(analysis, "outcome") == "completed" && Word(analysis, "deltaBytes") == "-7" &&
    analysis.GetProperty("status").GetProperty("component").GetProperty("recommended").GetBoolean() &&
    analysis.GetProperty("status").GetProperty("component").GetProperty("estimatedBytes").ValueKind == JsonValueKind.String,
    "receipt must parse actual report and preserve exact signed free-space sample");
report = null;
var cleaned = await Commit("winsxs.cleanup");
Check(Word(cleaned, "outcome") == "completed" && cleaned.GetProperty("status").GetProperty("component").GetProperty("recommended").ValueKind == JsonValueKind.Null,
    "cleanup invalidates analysis and must not automatically run another privileged operation");
Check(Word(await Commit("compactos.enable"), "outcome") == "completed", "enabled did not use observed status");
compactOutput = "unrecognized";
Check(Word(await Commit("compactos.disable"), "outcome") == "unverified", "ambiguous CompactOS query assumed success");
hibernateState = "absent"; hibernateMode = "none";
Check(Word(await Commit("hibernate.off"), "outcome") == "completed", "off requires absent hiberfile");
hibernateState = "present"; hibernateMode = "unknown";
Check(Word(await Commit("hibernate.reduced"), "outcome") == "unverified", "metadata alone does not verify reduced type");
hibernateMode = "reduced";
Check(Word(await Commit("hibernate.reduced"), "outcome") == "completed", "verified reduced mode should read back as completed");
volumeAfter = "changed-volume";
Check((await Commit("hibernate.on")).GetProperty("deltaBytes").ValueKind == JsonValueKind.Null, "different system-volume samples must not produce a delta");
volumeAfter = "fixed-volume";
exitCode = 3010;
Check(Word(await Commit("winsxs.cleanup"), "outcome") == "rebootRequired", "known restart result lost");
exitCode = 5;
Check(Word(await Commit("winsxs.cleanup"), "outcome") == "failed", "nonzero failure misreported");
exitCode = 0;
Check(launches.Where(x => x.Elevated).Distinct().SequenceEqual(new[] {
    (MaintenanceTool.Dism, "/Online /Cleanup-Image /AnalyzeComponentStore", true),
    (MaintenanceTool.Dism, "/Online /Cleanup-Image /StartComponentCleanup", true),
    (MaintenanceTool.Compact, "/CompactOS:always", true), (MaintenanceTool.Compact, "/CompactOS:never", true),
    (MaintenanceTool.PowerCfg, "/hibernate off", true), (MaintenanceTool.PowerCfg, "/h /type reduced", true),
    (MaintenanceTool.PowerCfg, "/hibernate on", true)
}), "privileged runner tuples diverged from the exact allowlist");
Console.WriteLine("PASS exact execution allowlist, parsed observations, no fake reduction claims, same-volume signed delta, restart/error outcomes");

var request = Guid.NewGuid().ToString("D");
token = Word(await Prepare("winsxs.cleanup"), "token");
release = new(TaskCreationOptions.RunContinuationsAsynchronously);
launched = new(TaskCreationOptions.RunContinuationsAsynchronously);
var messages = new List<string>();
var waiting = Call(service, "commit", new { token }, request, messages.Add);
await launched.Task.WaitAsync(TimeSpan.FromSeconds(5));
Check(!(await Call(service, "stopWaiting", new { requestId = Guid.NewGuid().ToString("D") })).GetProperty("stopped").GetBoolean(),
    "wrong request stopped maintenance");
Check((await Call(service, "stopWaiting", new { requestId = request })).GetProperty("stopped").GetBoolean(), "active request not detached");
Check(Word(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), "outcome") == "cancelled", "stop must return promptly");
Check(messages.Contains("fixture-tool-running"), "progress callback lost");
service.InvalidateView();
await Reject(() => Prepare("winsxs.cleanup"));
int count = launches.Count;
release.SetResult();
_ = await PrepareAfterFlight("winsxs.cleanup");
Check(launches.Count == count, "cancelled wait must not kill, retry or start a second operation");
Console.WriteLine("PASS progress, stop-wait request binding and single flight until the actual Windows process exits (injected)");

sealed class FakeTime : TimeProvider
{
    private long _elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _elapsed;
    internal void Advance(TimeSpan elapsed) => _elapsed += elapsed.Ticks;
}
