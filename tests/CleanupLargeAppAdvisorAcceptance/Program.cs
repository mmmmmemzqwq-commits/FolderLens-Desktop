using System.Text.Json;
using FolderLens;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
string fixture = Directory.CreateTempSubdirectory("FolderLens-CleanupAdvisor-").FullName;
string outside = Make(fixture, "outside");
string profile = Make(fixture, "profile");
string documents = Make(profile, "Documents");
string wechat = Make(documents, "WeChat Files");
string empty = Make(documents, "xwechat_files");
string nested = Make(wechat, "inside");
string qq = Path.Join(documents, "Tencent Files");
string link = Path.Join(wechat, "linked");
string redirectedProfile = Make(fixture, "redirected-profile");
string redirectedDocs = Path.Join(redirectedProfile, "Documents");
var token = CancellationToken.None;
List<string> links = [];
try
{
    string f = Write(wechat, "chat-data.private", 11);
    Write(nested, "nested.private", 19);
    Write(outside, "must-not-be-read.private", 4500);
    Write(Make(documents, "WeChat Files Backup"), "off-scope.private", 500);

    using (File.Open(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var rows = CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, token).Rows;
        Check(rows.Select(row => row.Id).SequenceEqual(["wechat", "wechatNew", "qq"]), "fixed ordered app IDs only");
        Check(rows[0] is { Bytes: "30", Quality: "complete", Reason: null } && rows[0].Path == wechat,
            "directory metadata includes an exclusively locked file and safe descendants, not siblings");
        Check(rows[1] is { Bytes: "0", Quality: "complete", Reason: null } && rows[1].Path == empty,
            "verified empty directory is known zero");
        Check(rows[2] is { Bytes: null, Path: null, Quality: "unknown", Reason: not null },
            "missing directory must not become zero or a shortcut");
        string wire = JsonSerializer.Serialize(new CleanupLargeAppAdvisorReply(rows));
        Check(!wire.Contains(".private"), "no file names, even local ones, enter the wire");
        using var json = JsonDocument.Parse(wire);
        var row = json.RootElement.GetProperty("rows")[0];
        Check(row.EnumerateObject().Select(p => p.Name).SequenceEqual(["id", "path", "bytes", "quality", "reason"]),
            "closed wire DTO contains aggregate data only");
    }
    Check(new FileInfo(f).Length == 11, "inspection did not change existing data");

    AddJunction(qq, outside);
    AddJunction(link, outside);
    AddJunction(redirectedDocs, documents);
    string offline = Write(wechat, "offline.private", 700);
    File.SetAttributes(offline, FileAttributes.Offline);
    var suspicious = CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, token).Rows;
    Check(suspicious[0] is { Bytes: "30", Quality: "partial", Reason: not null },
        "junction and offline metadata are not counted; existing lower bound remains");
    Check(suspicious[2] is { Bytes: null, Path: null, Quality: "unknown" }, "top-level junction is never a shortcut");
    UnknownRows(CleanupLargeAppAdvisor.ReadLocated(redirectedProfile, redirectedDocs, cloud: null, token),
        "Documents junction rejected before contents");
    UnknownRows(CleanupLargeAppAdvisor.ReadLocated(profile, outside, cloud: null, token), "custom redirected Documents is not probed");
    UnknownRows(CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: profile, token), "known sync root is not probed");
    UnknownRows(CleanupLargeAppAdvisor.ReadLocated(@"\\server\share", @"\\server\share\Documents", cloud: null, token),
        "UNC is not probed");
    UnknownRows(CleanupLargeAppAdvisor.ReadLocated(profile + @"\.", documents, cloud: null, token),
        "no lexical normalizing of components");
    Check(CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: nested, token).Rows[0]
        is { Bytes: "11", Quality: "partial" }, "known cloud subtree skipped before open");

    var depthCut = CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, token, maxDepth: 0).Rows[0];
    Check(depthCut is { Quality: "partial", Bytes: "11", Reason: not null }, "depth bound is a lower bound");
    var directoryCut = CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, token, maxDirectories: 1).Rows[0];
    Check(directoryCut is { Quality: "partial", Bytes: "11", Reason: not null }, "directory-opening bound is a lower bound");
    var countCut = CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, token, maxEntries: 1).Rows[0];
    Check(countCut is { Quality: "partial", Bytes: "11" } or { Quality: "unknown", Bytes: null },
        "entry cap consumes skipped entries too and never yields a complete estimate");
    using (var canceled = new CancellationTokenSource())
    {
        canceled.Cancel();
        bool didCancel = false;
        try { CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, canceled.Token); }
        catch (OperationCanceledException) { didCancel = true; }
        Check(didCancel, "cancelled scan returned results");
    }
    Console.WriteLine("PASS: fixed Documents scopes, exact logical bytes, no content access, links/cloud/offline, bounds and cancellation.");

    using var release = new ManualResetEventSlim();
    using var entered = new ManualResetEventSlim();
    var interrupted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var work = CleanupLargeAppAdvisor.ReadBoundedAsync((workerToken, report) =>
        CleanupLargeAppAdvisor.ReadLocated(profile, documents, cloud: null, workerToken, report: (index, bytes) =>
        {
            report(index, bytes); // Real metadata was added; simulate a blocked successor operation.
            entered.Set();
            release.Wait();
            interrupted.TrySetResult(workerToken.IsCancellationRequested);
            workerToken.ThrowIfCancellationRequested();
        }), TimeSpan.FromMilliseconds(500), token);
    try
    {
        Check(entered.Wait(TimeSpan.FromSeconds(3)), "isolated worker never started");
        var elapsed = await work.WaitAsync(TimeSpan.FromSeconds(5));
        Check(elapsed.Rows[0] is { Bytes: "11", Quality: "partial", Path: null, Reason: not null },
            "wall-clock timeout keeps the verified lower bound without an unconfirmed shortcut");
        Check(elapsed.Rows.Skip(1).All(row => row is { Bytes: null, Path: null, Quality: "unknown" }),
            "unvisited targets remain unknown");
        var busy = await CleanupLargeAppAdvisor.ReadBoundedAsync((_, _) => throw new Exception("parallel worker escaped gate"),
            TimeSpan.FromSeconds(1), token);
        UnknownRows(busy, "timed-out unfinished system calls still occupy the lone worker slot");
    }
    finally { release.Set(); }
    Check(await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(3)), "timeout did not signal cancellation to the native worker");
    Console.WriteLine("PASS: wall-clock timeout preserves verified bytes; unvisited targets and shortcuts stay unknown, and the worker remains bounded.");
}
finally
{
    foreach (string linked in links) Directory.Delete(linked);
    string temp = Path.GetFullPath(Path.GetTempPath());
    string full = Path.GetFullPath(fixture);
    if (Path.GetDirectoryName(full)?.Equals(Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase) == true &&
        Path.GetFileName(full).StartsWith("FolderLens-CleanupAdvisor-", StringComparison.Ordinal))
        Directory.Delete(full, recursive: true);
}

void AddJunction(string path, string target)
{
    var info = new System.Diagnostics.ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"),
        $"/d /c mklink /j \"{path}\" \"{target}\"")
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    using var child = System.Diagnostics.Process.Start(info) ?? throw new IOException("Could not create isolated test junction.");
    if (!child.WaitForExit(5000) || child.ExitCode != 0) throw new IOException("Isolated test junction could not be created.");
    links.Add(path);
}

static string Make(string path, string name) => Directory.CreateDirectory(Path.Join(path, name)).FullName;
static string Write(string path, string name, int size)
{
    string file = Path.Join(path, name);
    File.WriteAllBytes(file, new byte[size]);
    return file;
}
static void UnknownRows(CleanupLargeAppAdvisorReply reply, string message) =>
    Check(reply.Rows.Length == 3 && reply.Rows.All(row => row is { Path: null, Bytes: null, Quality: "unknown", Reason: not null }), message);
static void Check(bool ok, string reason)
{
    if (!ok) throw new Exception(reason);
}
