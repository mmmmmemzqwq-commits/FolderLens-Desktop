using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FolderLens;

const string key = "fl-known-fixture";
int observed = 0;
var reader = new OptimizerLocalTools(() =>
{
    ++observed;
    return new([new("Normal program", "fixture", "inferred", "Example"),
        new("ssh id_ed25519", "fixture", "none", "Example"),
        new("key was " + key, "fixture", "none", "Example")], false, 3, 3, 0, 0);
});
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = deadline.Token;
string HideKey(string value) => value.Replace(key, "[已脱敏]", StringComparison.Ordinal);
Task<OptimizerToolResult> Call(string name, string json, bool mask = false) =>
    reader.ExecuteAsync(new("fixture", name, json), mask, HideKey, token);

Require(OptimizerLocalTools.Specs.Select(s => s.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]
    { "get_system_overview","inspect_folder_sizes","get_temp_summary","list_startup_items","list_installed_apps","get_processes_and_network" }) &&
    OptimizerLocalTools.Specs.Count == 6, "exact six tools");
foreach (var spec in OptimizerLocalTools.Specs)
{
    using var schema = JsonDocument.Parse(spec.ParametersSchemaJson);
    var rootSchema = schema.RootElement;
    Require(rootSchema.GetProperty("type").GetString() == "object" &&
            rootSchema.GetProperty("properties").ValueKind == JsonValueKind.Object &&
            rootSchema.EnumerateObject().All(field => field.Name is "type" or "properties" or "required"), "portable schema vocabulary");
    foreach (var property in rootSchema.GetProperty("properties").EnumerateObject())
    {
        Require(property.Value.EnumerateObject().All(field => field.Name is "type" or "enum") &&
            (!property.Value.TryGetProperty("enum", out var choices) || choices.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String)),
            "remote schema must not require numeric or length constraints");
    }
    if (spec.Name == "get_system_overview")
        Require(rootSchema.EnumerateObject().Count() == 2 && !rootSchema.GetProperty("properties").EnumerateObject().Any(), "minimal zero-argument tool schema");
    if (spec.Name == "inspect_folder_sizes")
        Require(rootSchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["path"]), "path remains required");
    Require((await Call(spec.Name, """{"unexpected":true}""")).Status == "rejected", "unknown arguments rejected");
}
foreach (var input in new[] { """{"ageDays":2}""", """{"ageDays":0}""", """{"ageDays":8}""", """{"ageDays":"7"}""" })
    Require((await Call("get_temp_summary", input)).Status == "rejected", "only the original age choices are allowed by the native guard");
Require((await Call("inspect_folder_sizes", """{"path":"C:\\","topN":26}""")).Status == "rejected", "host keeps the topN limit");
foreach (var input in new[] { "null", "[]", """{"limit":0}""", """{"limit":51}""", """{"limit":2,"limit":3}""", """{"enabledOnly":"true"}""" })
    Require((await Call("list_startup_items", input)).Status == "rejected", "startup strict malformed args");
Require(observed == 0, "no observation before argument validation");
foreach (var path in new[] { @"\\127.0.0.1\fixture-not-opened", @"\\?\C:\", @"C:relative", @"C:\Users\..\New",
    @"C:\Users\Example\OneDrive - Work\Desktop", @"C:\Users\Example\.ssh", @"C:\data\notes:alternate",
    @"C:\data\" + key, @"C:\data\NUL", "C:\\data\\S\u202Eub", @"C:\Users\Example\.env" })
{
    var denied = await Call("inspect_folder_sizes", JsonSerializer.Serialize(new { path, topN = 1 }));
    Require(denied.Status == "rejected" && !denied.Content.Contains(path, StringComparison.Ordinal) &&
        !denied.DisplayArguments.Contains(path, StringComparison.Ordinal), "unsafe argument is neither accessed nor echoed");
}
var metadata = await Call("list_startup_items", """{"enabledOnly":true,"limit":50}""");
Require(observed == 1 && metadata.Content.Contains("Normal program") && !metadata.Content.Contains("id_ed25519") &&
    !metadata.Content.Contains(key) && !metadata.DisplayArguments.Contains(key) && !metadata.Summary.Contains(key),
    "credential and saved-key names are always blocked even with masking off");
Require(Encoding.UTF8.GetByteCount(metadata.Content) <= 4096, "response must remain <= 4096 UTF-8 bytes");
var scrub = new DiagnosticContextBuilder.FieldScrubber("User Test", "Host Test", true, HideKey);
var unmasked = new DiagnosticContextBuilder.FieldScrubber("User Test", "Host Test", false, HideKey);
const string local = @"C:\Users\User Test\Host Test reports";
Require(!scrub.Field(local).Contains("User Test") && !scrub.Field(local).Contains("Host Test") &&
    unmasked.Field(local).Contains("User Test") && unmasked.Field(local).Contains("Host Test"), "identity masking is selectable");
foreach (string value in new[] { "private key", "id_rsa", "id_ｅｄ２５５１９", key, "a=" + key.Replace("f", "%66") })
    Require(!scrub.IsToolNameSafe(value) && !unmasked.IsToolNameSafe(value), "private names and keys cannot bypass masking-off mode");
var rows = Enumerable.Range(0, 50).Select(i => new DiagnosticStartupEntry(new string('文', 50) + i, "synthetic",
    "fixture", new string('字', 50))).ToArray();
var verbose = new OptimizerLocalTools(() => new(rows, false, rows.Length, rows.Length, 0, 0));
var clipped = await verbose.ExecuteAsync(new("fixture", "list_startup_items", """{"limit":50,"enabledOnly":true}"""), false, HideKey, token);
Require(clipped.Status == "partial" && clipped.Content.Contains("达到输出上限") &&
    clipped.Content.EndsWith("【本机只读观测数据结束】") && Encoding.UTF8.GetByteCount(clipped.Content) <= 3800,
    "bounded UTF-8 result keeps data boundary and labels omitted rows");
var system = await Call("get_system_overview", "{}");
Require(system.Status is "ok" or "partial" && system.Content.Contains("Windows"), "read verified system facts only");

string parent = Path.GetFullPath(Path.GetTempPath());
string tag = "FolderLens Tool Acceptance " + Guid.NewGuid().ToString("N")[..16];
string root = Directory.CreateDirectory(Path.Join(parent, tag)).FullName;
string link = Path.Join(root, "junction");
try
{
    string sub = Directory.CreateDirectory(Path.Join(root, "nested")).FullName;
    string ordinary = Path.Join(sub, "普通文件.txt");
    File.WriteAllBytes(ordinary, new byte[32]);
    File.WriteAllBytes(Path.Join(sub, "id_rsa"), new byte[8]);
    using (var create = Process.Start(new ProcessStartInfo("cmd.exe", $""" /d /c mklink /J "{link}" "{sub}" """)
        { UseShellExecute = false, CreateNoWindow = true }))
    {
        create!.WaitForExit();
        Require(create.ExitCode == 0, "fixture creates a real junction");
    }
    var folder = await Call("inspect_folder_sizes", JsonSerializer.Serialize(new { path = root, topN = 2 }), mask: true);
    Require(folder.Status == "partial" && folder.Content.Contains("普通文件.txt") && !folder.Content.Contains("id_rsa") &&
        !folder.Content.Contains("junction") && Encoding.UTF8.GetByteCount(folder.Content) <= 4096,
        "pinned metadata excludes links and credentials and labels omission (status " + folder.Status + ")");
    Require((await Call("inspect_folder_sizes", JsonSerializer.Serialize(new { path = link }))).Status is "rejected" or "unavailable",
        "direct selection of a junction must fail closed");
    Require(File.ReadAllBytes(ordinary).Length == 32, "only test read, original contents untouched");

    string scanRoot = Directory.CreateDirectory(Path.Join(root, "manual-root")).FullName;
    string scanFile = Path.Join(scanRoot, "historical.txt");
    File.WriteAllBytes(scanFile, new byte[20]);
    File.WriteAllBytes(Path.Join(scanRoot, "id_rsa"), new byte[9]);
    File.WriteAllBytes(Path.Join(scanRoot, key), new byte[7]);
    using var disk = new DesktopDiskSession();
    await disk.ExecuteAsync("disk.scan", JsonSerializer.SerializeToElement(new { path = scanRoot }), _ => { }, token);
    var snapshot = disk.GetDiagnosticSnapshot()!;
    Require(!snapshot.Partial && snapshot.ScannedBytes == 36 && snapshot.RootIdentity is not null &&
        !JsonSerializer.Serialize(snapshot).Contains("RootIdentity", StringComparison.Ordinal),
        "manual complete footprint and private root witness, not a JSON field");
    disk.InvalidateFileView(); // Moving to the optimizer keeps the bounded historical snapshot in this window.
    int fetched = 0;
    var cachedReader = new OptimizerLocalTools(disk: () => { ++fetched; return disk.GetDiagnosticSnapshot(); });
    Task<OptimizerToolResult> DiskAt(OptimizerLocalTools tool, string path) => tool.ExecuteAsync(new("fixture",
        "inspect_folder_sizes", JsonSerializer.Serialize(new { path, topN = 1 })), true, HideKey, token);

    string newFile = Path.Join(scanRoot, "newlier.txt");
    File.WriteAllBytes(newFile, new byte[50]);
    var reused = await DiskAt(cachedReader, scanRoot + "\\");
    Require(fetched == 1 && reused.Summary.Contains("复用") && reused.Content.Contains("历史") &&
        reused.Content.Contains("已统计逻辑字节=36") && reused.Content.Contains("historical.txt") &&
        !reused.Content.Contains("newlier.txt") && !reused.Content.Contains("id_rsa") && !reused.Content.Contains(key),
        "full matching pinned root is reused, scoped to historical data and scrubbed even if names were in the manual scan");

    var partialReader = new OptimizerLocalTools(disk: () => snapshot with { Partial = true });
    var rescan = await DiskAt(partialReader, scanRoot);
    Require(!rescan.Summary.Contains("复用") && rescan.Content.Contains("newlier.txt"), "partial scan is never reused");
    var wrongIdentity = new OptimizerLocalTools(disk: () => snapshot with { RootIdentity = null });
    Require(!(await DiskAt(wrongIdentity, scanRoot)).Summary.Contains("复用"), "unverified root is not reused");

    // Replace the same lexical root while retaining the old object to prevent FileId reuse.
    Directory.Move(scanRoot, Path.Join(root, "retired-root"));
    Directory.CreateDirectory(scanRoot);
    File.WriteAllBytes(Path.Join(scanRoot, "replacement.txt"), new byte[17]);
    var replaced = await DiskAt(cachedReader, scanRoot);
    Require(!replaced.Summary.Contains("复用") && replaced.Content.Contains("replacement.txt") &&
        !replaced.Content.Contains("historical.txt"), "a matching path is not permission to use a different root's scan");
    int beforeInvalid = fetched;
    var aliased = new OptimizerLocalTools(disk: () => { ++fetched; return snapshot with { RootPath = link }; });
    var rejected = await DiskAt(aliased, link);
    Require(rejected.Status is "rejected" or "unavailable" && fetched == beforeInvalid && !rejected.Content.Contains("historical.txt"),
        "junction fails before cached snapshot use");
    Require(Encoding.UTF8.GetByteCount(reused.Content) <= 3800, "reused snapshot obeys tool budget");
    Console.WriteLine("PASS same-root historical disk snapshot reuse, identity/partial/junction guards, and mandatory filename and key masking.");
}
finally
{
    var scope = new DirectoryInfo(root);
    Require(scope.Name == tag && string.Equals(scope.Parent?.FullName, Path.TrimEndingDirectorySeparator(parent),
        StringComparison.OrdinalIgnoreCase) && (scope.Attributes & FileAttributes.ReparsePoint) == 0, "test fixture cleanup scope");
    if (Directory.Exists(link)) Directory.Delete(link);
    scope.Delete(recursive: true);
}
await RejectCancellation();
await HardDeadline();
Console.WriteLine("PASS six exact schemas, no read on rejected input, current-client privacy and bounded fixed-drive metadata; junction, credential and cancellation guards.");

async Task RejectCancellation()
{
    try { await reader.ExecuteAsync(new("fixture", "get_system_overview", "{}"), true, HideKey, new(true)); }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("cancelled caller read any metadata");
}
async Task HardDeadline()
{
    using var allowReturn = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var slow = new OptimizerLocalTools(() =>
    {
        entered.TrySetResult();
        try { allowReturn.Wait(TimeSpan.FromSeconds(18)); }
        finally { finished.TrySetResult(); }
        return new([new("expired private fixture", "fixture", "fixture", "fixture")], false, 1, 1, 0, 0);
    });
    var timer = Stopwatch.StartNew();
    var expired = slow.ExecuteAsync(new("fixture", "list_startup_items", "{}"), true, HideKey, token);
    try
    {
        await entered.Task.WaitAsync(token);
        var result = await expired.WaitAsync(TimeSpan.FromSeconds(15), token);
        Require(result.Status == "timeout" && !result.Content.Contains("expired private fixture") &&
            timer.Elapsed >= TimeSpan.FromSeconds(11) && !finished.Task.IsCompleted, "caller deadline does not wait for a stalled native reader");
        var stacked = await slow.ExecuteAsync(new("fixture", "list_startup_items", "{}"), true, HideKey, token);
        Require(stacked.Status == "unavailable", "expired worker must not permit stacking more native reads");
    }
    finally
    {
        allowReturn.Set();
        await finished.Task.WaitAsync(token);
    }
}
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
