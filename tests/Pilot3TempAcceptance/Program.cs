using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FolderLens;

var testsHome = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", ".."));
var sandbox = Path.Join(testsHome, ".fixture-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
try
{
    var source = Path.Join(sandbox, "Temp");
    Directory.CreateDirectory(source);
    string store = Path.Join(sandbox, PreviewStorage.AppFolder, "Recovery-v1");
    DateTimeOffset instant = DateTimeOffset.UtcNow;
    string alpha = Fixture("旧.tmp", "stage alpha", 7);
    string beta = Fixture("另一个.TMP", "changed!", 8);
    _ = Fixture("新.tmp", "not old", 6);
    _ = Fixture("非候选.log", "other extension", 8);
    Directory.CreateDirectory(Path.Join(source, "sub"));
    _ = Fixture(Path.Join("sub", "深层.tmp"), "not direct", 8);

    var preview = new TempPreviewService(sandbox, source, new FixedClock(instant));
    using var session = new DesktopTempSession(preview);
    Check(session.GetCleanupAiTarget(Guid.NewGuid().ToString("N")) is null, "invented assessment IDs cannot resolve");

    var items = Rows(await Ask("temp.list"));
    Check(items.Length == 0 && !Directory.Exists(store), "opening recovery must not create a store");
    Check(Rows(await Ask("temp.history"), "batches").Length == 0, "history starts empty");
    await Reject<InvalidOperationException>(() => Prepare("stage", Guid.NewGuid().ToString("N")));
    Check(File.Exists(alpha), "an invented ID must not move a file");

    var scan = Rows(await Ask("temp.scan"));
    Check(scan.Select(x => String(x, "name")).ToHashSet().SetEquals(["旧.tmp", "另一个.TMP"]), "only direct >= 7 day tmp");
    string alphaId = Find(scan, "旧.tmp");
    string betaId = Find(scan, "另一个.TMP");
    var issuedRisk = session.GetCleanupAiTarget(alphaId);
    Check(issuedRisk is { Name: "旧.tmp", Bytes: "11", AgeDays: >= 7, Risk.Reversible: "stage" } &&
          !JsonSerializer.Serialize(issuedRisk).Contains(sandbox.Replace("\\", "\\\\"), StringComparison.Ordinal),
        "AI source must resolve exact issued metadata without path or file contents");
    await Reject<ArgumentException>(() => Run("temp.scan", new { path = source }));
    await Reject<ArgumentException>(() => Run("temp.prepare", new { action = "stage", ids = new[] { alphaId, alphaId } }));
    await Reject<ArgumentException>(() => Raw("temp.prepare", """{"action":"stage","action":"stage","ids":[]}"""));
    await Reject<ArgumentException>(() => Run("temp.prepare", new { action = "stage", ids = new[] { alpha } }));
    await Reject<ArgumentException>(() => Run("apps.list", new { }));
    await Reject<ArgumentException>(() => Run("temp.commit", new { token = alphaId, path = alpha }));

    var cancelled = String(await Prepare("stage", alphaId), "token");
    Check((await Run("temp.cancel", new { token = cancelled })).GetProperty("cancelled").GetBoolean(), "confirmation was not cancelled");
    await Reject<InvalidOperationException>(() => Run("temp.commit", new { token = cancelled }));
    Check(File.Exists(alpha) && !Directory.Exists(store), "cancel must have no disk side effect");

    var stale = String(await Prepare("stage", alphaId), "token");
    session.InvalidateView();
    Check(session.GetCleanupAiTarget(alphaId) is null, "leaving temp revokes AI assessment ID");
    await Reject<InvalidOperationException>(() => Run("temp.commit", new { token = stale }));
    await Reject<InvalidOperationException>(() => Prepare("stage", alphaId));

    scan = Rows(await Ask("temp.scan"));
    alphaId = Find(scan, "旧.tmp");
    betaId = Find(scan, "另一个.TMP");
    var preflight = await Prepare("stage", alphaId, betaId);
    var stageToken = String(preflight, "token");
    Check(Rows(preflight, "ids").Select(x => x.GetString()).SequenceEqual([alphaId, betaId]), "confirmation is tied to exact batch");
    File.AppendAllText(beta, " replaced after scan");
    var stageWork = Run("temp.commit", new { token = stageToken });
    await Reject<InvalidOperationException>(() => Run("temp.commit", new { token = stageToken }));
    var stage = (await stageWork).GetProperty("batch");
    Check(!File.Exists(alpha) && File.ReadAllText(beta) == "changed! replaced after scan", "stage must revalidate each file");
    Check(Count(stage, "success") == 1 && Count(stage, "skipped") == 1 && TextOrNull(stage, "deltaBytes") is null, "stage results are not disk savings");
    Check(Rows(stage, "items").All(item => String(item, "detail").Length > 0), "each item needs a reason");
    await Reject<InvalidOperationException>(() => Prepare("stage", betaId));

    using (var reopened = new DesktopTempSession(preview))
    {
        var persisted = Rows(await Invoke(reopened, "temp.list", new { }));
        Check(persisted.Length == 1 && String(persisted[0], "name") == "旧.tmp", "recovery must open without scan after a new session");
        Check(Rows(await Invoke(reopened, "temp.history", new { }), "batches").Length == 0, "history is not persisted");
    }
    string copy = Find(Rows(await Ask("temp.list")), "旧.tmp");
    Check(session.GetCleanupAiTarget(copy) is { AgeDays: null, Risk.MinRisk: "medium" },
        "staged time must never masquerade as file modification age");
    File.WriteAllText(alpha, "protect this original");
    var conflict = await Commit("restore", copy);
    Check(Count(conflict, "skipped") == 1 && File.ReadAllText(alpha) == "protect this original", "restore conflict must not overwrite");
    await Reject<InvalidOperationException>(() => Prepare("restore", copy));
    File.Delete(alpha);
    copy = Find(Rows(await Ask("temp.list")), "旧.tmp");
    var restored = await Commit("restore", copy);
    Check(Count(restored, "success") == 1 && File.ReadAllText(alpha) == "stage alpha", "restore must move exact bytes back");
    Check(Rows(await Ask("temp.list")).Length == 0, "restored record no longer contains a live copy");

    _ = Fixture("删除.tmp", "purge bytes", 9);
    string deleteId = Find(Rows(await Ask("temp.scan")), "删除.tmp");
    Check(Count(await Commit("stage", deleteId), "success") == 1, "fixture for purge not staged");
    copy = Find(Rows(await Ask("temp.list")), "删除.tmp");
    string cancelledPurge = String(await Prepare("purge", copy), "token");
    await Run("temp.cancel", new { token = cancelledPurge });
    await Reject<InvalidOperationException>(() => Run("temp.commit", new { token = cancelledPurge }));
    string fileCopy = Directory.GetFiles(store, "删除.tmp", SearchOption.AllDirectories).Single();
    Check(File.Exists(fileCopy), "cancelled purge must not delete the fixture");
    var purge = await Commit("purge", copy);
    Check(Count(purge, "success") == 1 && !File.Exists(fileCopy), "purge must confirm removal of selected copy");
    Check(String(purge, "selectedBytes") == "11", "purge selected logical bytes must be exact");
    Check(TextOrNull(purge, "deltaBytes") is string measured &&
          long.TryParse(measured, CultureInfo.InvariantCulture, out _), "stable local NTFS fixture should have a signed net sample");

    _ = Fixture("范围变化.tmp", "unmeasured", 8);
    deleteId = Find(Rows(await Ask("temp.scan")), "范围变化.tmp");
    Check(Count(await Commit("stage", deleteId), "success") == 1, "fixture for unmeasured scope not staged");
    copy = Find(Rows(await Ask("temp.list")), "范围变化.tmp");
    string unknownToken = String(await Prepare("purge", copy), "token");
    string moved = Path.Join(sandbox, "moved-recovery");
    Directory.Move(store, moved);
    var unknown = (await Run("temp.commit", new { token = unknownToken })).GetProperty("batch");
    Check(Count(unknown, "skipped") == 1 && TextOrNull(unknown, "deltaBytes") is null &&
          TextOrNull(unknown, "measurementNote") is { Length: > 0 }, "invalid scope must not be reported as zero net space");
    Check(Directory.GetFiles(moved, "范围变化.tmp", SearchOption.AllDirectories).Length == 1, "scope mismatch must not delete the copy");

    await Ask("temp.clear");
    session.InvalidateView();
    var history = Rows(await Ask("temp.history"), "batches");
    Check(history.Select(x => String(x, "action")).SequenceEqual(["purge", "stage", "purge", "stage", "restore", "restore", "stage"]),
        "history must survive tab/page changes and must not invent cancelled actions");
    Check(Count(history[0], "skipped") == 1 && TextOrNull(history[0], "deltaBytes") is null, "history must keep measured/unmeasured states");

    Console.WriteLine("PASS: fixed scope; strict opaque args; cancel/stale/replay; stage success/skip; recovery without scan; restore conflict/success; purge success/measurement/unmeasured; session history.");
    Console.WriteLine($"Observed fixture purge: selected {String(purge, "selectedBytes")} logical bytes, exact net {TextOrNull(purge, "deltaBytes")} bytes.");
    Console.WriteLine($"Changed recovery scope: {TextOrNull(unknown, "measurementNote")}");

    string batchScope = Directory.CreateDirectory(Path.Join(sandbox, "batch-fixture")).FullName;
    string batchTemp = Directory.CreateDirectory(Path.Join(batchScope, "Temp")).FullName;
    using (var batchSession = new DesktopTempSession(new TempPreviewService(batchScope, batchTemp, new FixedClock(instant))))
    {
        string[] names = ["成功还原.tmp", "同名冲突.tmp", "未选择.tmp"];
        string[] paths = names.Select(name => Path.Join(batchTemp, name)).ToArray();
        for (int i = 0; i < paths.Length; i++)
        {
            File.WriteAllText(paths[i], "original payload " + i);
            File.SetLastWriteTimeUtc(paths[i], instant.UtcDateTime.AddDays(-9));
        }
        Task<JsonElement> CallBatch(string op, object args) => Invoke(batchSession, op, args);
        var stageRows = Rows(await CallBatch("temp.scan", new { }));
        var stageBatch = await CallBatch("temp.prepare", new { action = "stage", ids = names.Select(name => Find(stageRows, name)).ToArray() });
        var staged = (await CallBatch("temp.commit", new { token = String(stageBatch, "token") })).GetProperty("batch");
        Check(Count(staged, "success") == 3 && paths.All(path => !File.Exists(path)), "batch restore fixture staged");

        var listed = Rows(await CallBatch("temp.list", new { }));
        string[] ids = [Find(listed, names[1]), Find(listed, names[0])];
        await Reject<ArgumentException>(() => CallBatch("temp.prepare", new { action = "restore", ids = Array.Empty<string>() }));
        await Reject<ArgumentException>(() => CallBatch("temp.prepare", new { action = "restore", ids = new[] { ids[0], ids[0] } }));
        await Reject<ArgumentException>(() => CallBatch("temp.prepare", new
        {
            action = "restore",
            ids = Enumerable.Range(0, 3501).Select(i => i.ToString("x32", CultureInfo.InvariantCulture)).ToArray()
        }));

        File.WriteAllText(paths[1], "new same-name file, preserve me");
        var cancelledBatch = await CallBatch("temp.prepare", new { action = "restore", ids });
        string oldToken = String(cancelledBatch, "token");
        Check((await CallBatch("temp.cancel", new { token = oldToken })).GetProperty("cancelled").GetBoolean(), "batch cancel did not revoke");
        await Reject<InvalidOperationException>(() => CallBatch("temp.commit", new { token = oldToken }));
        Check(!File.Exists(paths[0]) && File.ReadAllText(paths[1]) == "new same-name file, preserve me",
            "cancelled batch restore touched files");

        string superseded = String(await CallBatch("temp.prepare", new { action = "restore", ids }), "token");
        var confirmBatch = await CallBatch("temp.prepare", new { action = "restore", ids });
        Check(Rows(confirmBatch, "ids").Select(id => id.GetString()).SequenceEqual(ids),
            "batch restore exact ordered consent");
        await Reject<InvalidOperationException>(() => CallBatch("temp.commit", new { token = superseded }));
        string batchToken = String(confirmBatch, "token");
        var reply = (await CallBatch("temp.commit", new { token = batchToken })).GetProperty("batch");
        var outcomes = Rows(reply, "items");
        Check(String(reply, "action") == "restore" && TextOrNull(reply, "deltaBytes") is null &&
            outcomes.Select(row => String(row, "id")).SequenceEqual(ids) &&
            outcomes.Select(row => String(row, "status")).SequenceEqual(["skipped", "success"]),
            "batch restore receipt must preserve identity, order, one skip and one success");
        Check(String(outcomes[0], "detail").Contains("不覆盖", StringComparison.Ordinal) &&
            File.ReadAllText(paths[0]) == "original payload 0" && File.ReadAllText(paths[1]) == "new same-name file, preserve me" &&
            !File.Exists(paths[2]), "batch restore must revalidate each item and preserve same-name and unselected files");
        await Reject<InvalidOperationException>(() => CallBatch("temp.commit", new { token = batchToken }));
        await Reject<InvalidOperationException>(() => CallBatch("temp.prepare", new { action = "restore", ids }));
        Check(Rows(await CallBatch("temp.list", new { })).Select(row => String(row, "name")).ToHashSet()
            .SetEquals([names[1], names[2]]), "conflicted and unselected copies remain in the pool");
        Check(Rows(await CallBatch("temp.history", new { }), "batches").Count(batch => String(batch, "action") == "restore") == 1,
            "history keeps one exact committed batch, not cancelled / superseded attempts");
        Console.WriteLine("PASS: native multi-restore confirms ordered IDs, partial conflict, 3501/duplicates/empty reject, stale/cancel/replay blocked.");
    }

    var windows = Path.Join(sandbox, "Windows");
    var updates = Directory.CreateDirectory(Path.Join(windows, "SoftwareDistribution", "Download"));
    File.WriteAllBytes(Path.Join(updates.FullName, "data.bin"), [1, 2, 3]);
    var unread = Path.Join(updates.FullName, "external");
    using (var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"""/d /c mklink /J "{unread}" "{source}" """)
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!)
    {
        junction.WaitForExit();
        Check(junction.ExitCode == 0, "fixture junction creation failed");
    }
    int recycleReads = 0, settingsOpens = 0;
    using var started = new ManualResetEventSlim();
    using var finish = new ManualResetEventSlim();
    var storage = new TempSystemStorage(windows, token =>
    {
        if (Interlocked.Increment(ref recycleReads) > 1)
        {
            started.Set();
            finish.Wait(token);
        }
        return new("recycle", null, "1234567890123", "complete", null);
    }, () => ++settingsOpens);
    using var tiered = new DesktopTempSession(preview, tiered: true, system: storage);
    Task<JsonElement> Tier(string op, object args) => Invoke(tiered, op, args);
    await Reject<ArgumentException>(() => Tier("temp.scan", new { ageDays = 2 }));
    using (var bad = JsonDocument.Parse("""{"ageDays":1,"ageDays":7}"""))
        await Reject<ArgumentException>(() => tiered.ExecuteAsync("temp.scan", bad.RootElement, default));
    await Reject<ArgumentException>(() => Tier("temp.system.stats", new { path = windows }));
    await Reject<ArgumentException>(() => Tier("temp.system.settings", new { uri = "ms-settings:windowsupdate" }));
    await Reject<ArgumentException>(() => Tier("temp.system.purge", new { }));
    Check(recycleReads == 0 && settingsOpens == 0, "invalid arguments and session creation must not invoke OS stats or settings");
    var explorer = Directory.CreateDirectory(Path.Join(sandbox, "Microsoft", "Windows", "Explorer"));
    string thumbnail = Path.Join(explorer.FullName, "thumbcache_32.db");
    File.WriteAllText(thumbnail, "sample");
    File.SetLastWriteTimeUtc(thumbnail, instant.AddHours(-1).UtcDateTime);
    var tierPreview = await Tier("temp.scan", new { ageDays = 1 });
    Check(Rows(tierPreview, "groups").Length == 6 &&
        String(Rows(tierPreview).Single(row => String(row, "name") == "深层.tmp"), "category") == "userTemp",
        "desktop wire must report tiered groups and nested rule category");
    var thumbRow = Rows(tierPreview).Single(row => String(row, "name") == "thumbcache_32.db");
    Check(File.Exists(thumbnail) && String(thumbRow, "category") == "thumbnails" &&
        tiered.GetCleanupAiTarget(String(thumbRow, "id")) is { Risk.MinRisk: "low", Risk.Reversible: "stage" },
        "thumbnail risk metadata preserves its fixed floor and describes existing stage/restore only");
    Fixture("default-age.tmp", "recent", 2);
    Fixture("fresh-protected.tmp", "too new", 0);
    foreach (object selector in new object[] { new { }, new { ageDays = 0 } })
    {
        var agePreview = await Tier("temp.scan", selector);
        Check(Rows(agePreview).Any(row => String(row, "name") == "default-age.tmp") &&
            Rows(agePreview).All(row => String(row, "name") != "fresh-protected.tmp") &&
            Rows(agePreview, "groups").All(group => group.TryGetProperty("blockedByRunning", out var blocked) &&
                blocked.ValueKind is JsonValueKind.True or JsonValueKind.False),
            "default/zero wire selector uses Temp's one-day protection and serializes the running blocker flag");
    }
    Check(recycleReads == 0, "L1 must not invoke L2");
    var systemRows = Rows(await Tier("temp.system.stats", new { }), "groups");
    var update = systemRows.Single(row => String(row, "category") == "windowsUpdate");
    var delivery = systemRows.Single(row => String(row, "category") == "deliveryOptimization");
    Check(String(update, "bytes") == "3" && String(update, "quality") == "partial" &&
        String(delivery, "quality") == "unknown" && TextOrNull(delivery, "bytes") is null &&
        systemRows.All(row => !row.TryGetProperty("id", out _)), "L2: skip links, preserve exact partial and unknown totals, no actionable IDs");
    Check(String(systemRows.Single(row => String(row, "category") == "recycle"), "bytes") == "1234567890123",
        "Shell bytes must remain exact through JSON");
    Check(settingsOpens == 0 && (await Tier("temp.system.settings", new { })).GetProperty("opened").GetBoolean() &&
        settingsOpens == 1, "settings only on the fixed operation");
    var pending = Tier("temp.system.stats", new { });
    try
    {
        Check(started.Wait(TimeSpan.FromSeconds(5)), "fixture L2 request did not start");
        await Reject<InvalidOperationException>(() => Tier("temp.system.settings", new { }));
        tiered.InvalidateView();
        await Reject<OperationCanceledException>(() => pending);
    }
    finally { finish.Set(); }
    Check(settingsOpens == 1 && File.ReadAllBytes(Path.Join(updates.FullName, "data.bin")).SequenceEqual(new byte[] { 1, 2, 3 }),
        "L2 permission boundary or read-only fixture changed");
    Console.WriteLine("PASS: P1-02 native tiered wire; exact L2 partial/unknown, no mutation authority, fixed Settings and view cancellation.");

    string Fixture(string name, string content, int daysAgo)
    {
        string file = Path.Join(source, name);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, instant.UtcDateTime.AddDays(-daysAgo));
        return file;
    }

    Task<JsonElement> Ask(string op) => Run(op, new { });
    Task<JsonElement> Run(string op, object args) => Invoke(session, op, args);
    async Task<JsonElement> Raw(string op, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return JsonSerializer.SerializeToElement(await session.ExecuteAsync(op, doc.RootElement, default), Wire.Options);
    }
    Task<JsonElement> Prepare(string action, params string[] ids) => Run("temp.prepare", new { action, ids });
    async Task<JsonElement> Commit(string action, params string[] ids)
    {
        string token = String(await Prepare(action, ids), "token");
        return (await Run("temp.commit", new { token })).GetProperty("batch");
    }
}
finally
{
    // Remove only data created by this test, rooted below its own project directory.
    if (Path.GetDirectoryName(sandbox) == testsHome && Path.GetFileName(sandbox).StartsWith(".fixture-", StringComparison.Ordinal))
    {
        string junction = Path.Join(sandbox, "Windows", "SoftwareDistribution", "Download", "external");
        if (Directory.Exists(junction)) Directory.Delete(junction);
        Directory.Delete(sandbox, recursive: true);
    }
}

static async Task<JsonElement> Invoke(DesktopTempSession session, string op, object args) =>
    JsonSerializer.SerializeToElement(await session.ExecuteAsync(op, JsonSerializer.SerializeToElement(args, Wire.Options), default), Wire.Options);
static JsonElement[] Rows(JsonElement x, string property = "rows") => x.GetProperty(property).EnumerateArray().ToArray();
static string String(JsonElement x, string property) => x.GetProperty(property).GetString() ?? throw new Exception("Unexpected null " + property);
static string? TextOrNull(JsonElement x, string property) => x.GetProperty(property).GetString();
static string Find(JsonElement[] rows, string name) => String(rows.Single(x => String(x, "name") == name), "id");
static int Count(JsonElement batch, string status) => Rows(batch, "items").Count(x => String(x, "status") == status);
static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
static async Task Reject<T>(Func<Task> attempt) where T : Exception
{
    try { await attempt(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}

sealed class FixedClock(DateTimeOffset instant) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => instant;
}
static class Wire { public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web); }
