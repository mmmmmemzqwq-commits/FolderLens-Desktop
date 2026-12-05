using System.Diagnostics;
using System.Text.Json;
using FolderLens;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static string Text(JsonElement value, string name) => value.GetProperty(name).GetString() ?? throw new Exception(name);
static Task<JsonElement> Call(DesktopCleanupActions service, string op, string json = "{}", CancellationToken token = default) =>
    CallValue(service, op, JsonDocument.Parse(json).RootElement.Clone(), token);
static async Task<JsonElement> CallValue(DesktopCleanupActions service, string op, JsonElement args, CancellationToken token = default) =>
    JsonSerializer.SerializeToElement(await service.ExecuteAsync("cleanup." + op, args, token), new JsonSerializerOptions(JsonSerializerDefaults.Web));
static async Task Reject(Func<Task> call, string name)
{
    try { await call(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or OperationCanceledException) { return; }
    throw new Exception(name);
}
static JsonElement Value(object args) => JsonSerializer.SerializeToElement(args);

var clock = new TestClock();
var parent = Directory.CreateTempSubdirectory("FolderLens-6A-cleanup-");
string root = parent.FullName, downloads = Path.Join(root, "Downloads"), outside = Path.Join(root, "Outside");
string junction = Path.Join(root, "LinkedDownloads");
Directory.CreateDirectory(downloads);
Directory.CreateDirectory(outside);
try
{
    string Put(string dir, string name, int days, int size)
    {
        string namePath = Path.Join(dir, name);
        File.WriteAllBytes(namePath, new byte[size]);
        File.SetLastWriteTimeUtc(namePath, clock.GetUtcNow().UtcDateTime.AddDays(-days));
        return namePath;
    }
    string old = Put(downloads, "old.MSI", 31, 501);
    string replaced = Put(downloads, "replace.iso", 45, 31);
    string changed = Put(downloads, "changed.cab", 60, 13);
    _ = Put(downloads, "young.exe", 4, 4);
    _ = Put(downloads, "cutoff.msix", 30, 2);
    _ = Put(downloads, "keep.zip", 100, 4);
    _ = Put(downloads, "token=do-not-list.exe", 60, 4);
    string child = Directory.CreateDirectory(Path.Join(downloads, "Child")).FullName;
    _ = Put(child, "nested.iso", 100, 4);
    _ = Put(outside, "external.exe", 100, 4);
    using (var command = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c mklink /J \"" + junction + "\" \"" + outside + "\"")
    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!)
    {
        command.WaitForExit();
        Check(command.ExitCode == 0, "isolated junction creation failed");
    }

    string? resolved = downloads;
    var recycled = new List<string>();
    bool approved = false, invalidateOnConfirm = false, failAfterHandoff = false;
    int confirmations = 0, empties = 0, queries = 0, samples = 0;
    int shellResult = 0;
    var recycle = new CleanupRecycleStats(2, "123");
    (string, ulong)? space = ("isolated", 110);
    DesktopCleanupActions? service = null;
    service = new DesktopCleanupActions(() =>
    {
        confirmations++;
        if (invalidateOnConfirm) service!.InvalidateView();
        return approved;
    }, () => (nint)42, () => resolved, () => { queries++; return recycle; }, () => { samples++; return space; },
    owner =>
    {
        Check(owner == (nint)42, "original owner was not bound");
        empties++; recycle = shellResult == 0 ? new(0, "0") : new(1, "40");
        space = ("isolated", 100); return shellResult;
    }, path =>
    {
        if (failAfterHandoff) throw new IOException("isolated Shell did not supply a receipt");
        recycled.Add(path);
    }, clock);

    await Reject(() => Call(service, "downloads.list", """{"path":"C:\\"}"""), "caller-supplied path admitted");
    await Reject(() => Call(service, "recycle.stats", """{"count":1,"count":2}"""), "duplicate argument admitted");
    var list = await Call(service, "downloads.list");
    var rows = list.GetProperty("rows").EnumerateArray().ToDictionary(x => Text(x, "name"));
    Check(rows.Keys.Order().SequenceEqual(new[] { "changed.cab", "old.MSI", "replace.iso" }),
        "only safe old direct installers may appear");
    var safe = rows["old.MSI"];
    Check(Text(safe, "bytes") == "501" && Text(safe, "path") == old &&
        Text(safe.GetProperty("riskMeta"), "minRisk") == "medium" && Text(safe.GetProperty("riskMeta"), "reversible") == "recycle",
        "listing metadata and minimum risk must match");
    string a = Text(safe, "id"), b = Text(rows["replace.iso"], "id"), c = Text(rows["changed.cab"], "id");
    Task<JsonElement> Prepare(params string[] ids) => CallValue(service, "downloads.prepare", Value(new { ids }));
    Task<JsonElement> Do(string op, string token) => CallValue(service, op, Value(new { token }));
    await Reject(() => Prepare(new string('a', 32)), "unknown id admitted");
    await Reject(() => Prepare(a, a), "duplicate id admitted");
    string plan = Text(await Prepare(a), "token");
    Check((await Do("cancel", plan)).GetProperty("cancelled").GetBoolean(), "plan did not cancel");
    await Reject(() => Do("downloads.commit", plan), "cancelled plan applied");
    Check(recycled.Count == 0, "cancel touched a file");
    plan = Text(await Prepare(a), "token");
    clock.Advance(TimeSpan.FromMinutes(2));
    await Reject(() => Do("downloads.commit", plan), "expired plan applied");
    plan = Text(await Prepare(a, b, c), "token");
    File.Move(replaced, Path.Join(downloads, "old-original.dat"));
    _ = Put(downloads, "replace.iso", 45, 31);
    File.SetLastWriteTimeUtc(changed, clock.GetUtcNow().UtcDateTime.AddDays(-3));
    var done = (await Do("downloads.commit", plan)).GetProperty("items").EnumerateArray().ToArray();
    Check(done.Select(x => Text(x, "status")).SequenceEqual(new[] { "success", "skipped", "skipped" }),
        "identity and last write must be checked at handoff");
    Check(recycled.SequenceEqual(new[] { old }) && File.Exists(old) && File.Exists(replaced), "fake recycle received a wrong file");
    await Reject(() => Do("downloads.commit", plan), "plan replayed");
    var fresh = await Call(service, "downloads.list");
    string freshId = Text(fresh.GetProperty("rows").EnumerateArray().Single(x => Text(x, "name") == "old.MSI"), "id");
    await Reject(() => Prepare(a), "previous list ids survived refresh");
    plan = Text(await Prepare(freshId), "token");
    resolved = junction;
    Check((await Do("downloads.commit", plan)).GetProperty("items").EnumerateArray().All(x => Text(x, "status") == "skipped"),
        "known folder relocation should be skipped");
    list = await Call(service, "downloads.list");
    Check(list.GetProperty("rows").GetArrayLength() == 0 && list.GetProperty("issue").ValueKind == JsonValueKind.String,
        "junction should not be followed");
    resolved = downloads;
    list = await Call(service, "downloads.list");
    freshId = Text(list.GetProperty("rows").EnumerateArray().First(), "id");
    plan = Text(await Prepare(freshId), "token");
    service.InvalidateView();
    await Reject(() => Do("downloads.commit", plan), "view invalidation did not consume plan");
    Check(recycled.Count == 1, "a negative case touched a file");
    list = await Call(service, "downloads.list");
    freshId = Text(list.GetProperty("rows").EnumerateArray().Single(x => Text(x, "name") == "old.MSI"), "id");
    plan = Text(await Prepare(freshId), "token");
    failAfterHandoff = true;
    var ambiguous = (await Do("downloads.commit", plan)).GetProperty("items").EnumerateArray().Single();
    Check(Text(ambiguous, "status") == "unverified" && recycled.Count == 1 && File.Exists(old),
        "uncertain Shell handoff must not report success or fall back to permanent deletion");
    Console.WriteLine("PASS bounded direct Downloads list, metadata-only, reparse and path rejection, identity/date recheck, prepare/cancel/expiry/epoch");

    await Reject(() => Call(service, "recycle.prepare"), "must first view nonempty stats");
    var stats = await Call(service, "recycle.stats");
    Check(stats.GetProperty("count").GetInt32() == 2 && Text(stats, "bytes") == "123", "aggregate stats");
    plan = Text(await Call(service, "recycle.prepare"), "token");
    Check((await Do("cancel", plan)).GetProperty("cancelled").GetBoolean(), "empty plan did not cancel");
    await Reject(() => Do("recycle.commit", plan), "cancelled plan invoked Windows");
    Check(confirmations == 0 && empties == 0 && samples == 0, "unconfirmed leak to execution");
    plan = Text(await Call(service, "recycle.prepare"), "token");
    Check(!(await Do("recycle.commit", plan)).GetProperty("completed").GetBoolean() && confirmations == 1 && empties == 0,
        "native Cancel cannot call Windows");
    plan = Text(await Call(service, "recycle.prepare"), "token");
    recycle = new(3, "125");
    Check(!(await Do("recycle.commit", plan)).GetProperty("completed").GetBoolean() && empties == 0,
        "changed recycle bin cannot be silently emptied");
    await Call(service, "recycle.stats");
    approved = true; invalidateOnConfirm = true;
    plan = Text(await Call(service, "recycle.prepare"), "token");
    await Reject(() => Do("recycle.commit", plan), "stale native consent applied after view switch");
    Check(empties == 0, "stale native consent leaked to execution");
    invalidateOnConfirm = false;
    await Call(service, "recycle.stats");
    plan = Text(await Call(service, "recycle.prepare"), "token");
    var result = await Do("recycle.commit", plan);
    Check(result.GetProperty("completed").GetBoolean() && Text(result, "deltaBytes") == "-10" && empties == 1 && samples == 2,
        "must use verified before/after system drive measurement, not estimated bin bytes");
    await Reject(() => Do("recycle.commit", plan), "empty replay applied");
    await Reject(() => Call(service, "recycle.prepare"), "empty bin must not prepare");
    shellResult = unchecked((int)0x80004005); recycle = new(1, "100"); space = null;
    await Call(service, "recycle.stats");
    plan = Text(await Call(service, "recycle.prepare"), "token");
    result = await Do("recycle.commit", plan);
    Check(!result.GetProperty("completed").GetBoolean() && result.GetProperty("deltaBytes").ValueKind == JsonValueKind.Null &&
        empties == 2 && queries >= 5, "native failure or unavailable capacity is not success");
    Console.WriteLine("PASS official shell seam: native Cancel, no zero/unknown grant, no stale consent or replay, refresh and real signed delta, failure unverified");
}
finally
{
    if (Directory.Exists(junction)) Directory.Delete(junction); // remove only the owned junction, never recurse through it
    string temp = Path.GetFullPath(Path.GetTempPath());
    if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase) ||
        !Path.GetFileName(root).StartsWith("FolderLens-6A-cleanup-") || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
        throw new Exception("refusing cleanup of unexpected test directory");
    Directory.Delete(root, recursive: true);
}

sealed class TestClock : TimeProvider
{
    private long elapsed;
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(elapsed);
    public override long GetTimestamp() => elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan amount) => elapsed += amount.Ticks;
}
