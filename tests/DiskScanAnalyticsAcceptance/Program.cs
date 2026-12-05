using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text.Json;
using FolderLens;

string fixture = Directory.CreateTempSubdirectory("FolderLens-Analytics-").FullName;
string? junction = null;
try
{
    string root = Directory.CreateDirectory(Path.Join(fixture, "scan-root")).FullName;
    var expected = new List<(string Path, long Bytes, int Category)>();
    string narrow = Directory.CreateDirectory(Path.Join(root, "narrow")).FullName;
    Sample(narrow, "existing.txt", 50, 5);
    string depth3 = Directory.CreateDirectory(Path.Join(narrow, "second", "third")).FullName;
    string depth5 = Directory.CreateDirectory(Path.Join(depth3, "fourth", "fifth")).FullName;
    Sample(depth5, "depth.archive.zip", 4, 1);
    string wide = Directory.CreateDirectory(Path.Join(root, "wide")).FullName;
    for (int i = 0; i < DiskScanBuilder.CacheNodeRows + 1; i++) Sample(wide, $"wide-{i:D4}.jpg", i % 32 + 1, 4);
    string[] extensions = ["MP4", "ISO", "MSIX", "MP3", "PNG", "PDF", "BIN"];
    for (int branch = 0; branch < 6; branch++)
    {
        string level = Directory.CreateDirectory(Path.Join(root, "branch-" + branch, "nested")).FullName;
        for (int i = 0; i < 500; i++)
        {
            int category = i % extensions.Length;
            long bytes = category == 0 ? 10_000 + branch * 500 + i : 100 + (i % 105);
            Sample(level, $"sample-{i:D3}.{extensions[category]}", bytes, category);
        }
    }
    Sample(root, "root-marker.txt", 31, 5);

    string external = Directory.CreateDirectory(Path.Join(fixture, "outside-scan")).FullName;
    Write(external, "never-measure.mp4", 99_000_000);
    junction = Path.Join(root, "skipped-link");
    CreateJunction(junction, external);

    var single = FolderScanner.Scan(root, CancellationToken.None, progress: null, maxWorkers: 1);
    var parallel = FolderScanner.Scan(root, CancellationToken.None, progress: null, maxWorkers: 6);
    Check(single.Rows.SequenceEqual(parallel.Rows) && single.Failure == parallel.Failure,
        "parallel rows differ in size, order, identity or issue bits from the single worker");
    Check(parallel.Rows.Sum(row => row.Bytes ?? 0) == expected.Sum(row => row.Bytes),
        "logical sizes differ from the independently assembled fixture");
    Check(parallel.Rows.Single(row => row.Name == "skipped-link") is { Bytes: null, Issues: ScanIssue.SkippedLink, Identity: null },
        "junction contents or identity entered scan output");
    Console.WriteLine($"PASS: {expected.Count:N0} files, 1 vs 6 workers, exact independently known bytes, stable identity/issues/order, junction skipped.");

    var details = parallel.Details ?? throw new Exception("Root scan must collect bounded cache and analytics during enumeration.");
    Check(details.CachedSlots <= DiskScanBuilder.CacheSlots, "aggregate cache limit exceeded");
    Check(!details.TryGet(parallel.Rows.Single(row => row.Name == "wide").Identity!.Value, out _),
        "an over-limit page should not enter cache as a complete page");
    Check(details.TryGet(parallel.Rows.Single(row => row.Name == "narrow").Identity!.Value, out var cached) && cached!.Rows.Length == 2,
        "small verified node not cached");
    using (var handle = LocalDirectory.OpenPath(depth5, list: false, CancellationToken.None, out _))
        Check(!details.TryGet(LocalDirectory.GetIdentity(handle!)!.Value, out _), "cache ignored its depth limit");

    for (int category = 0; category < extensions.Length; category++)
    {
        var chosen = expected.Where(row => row.Category == category).ToArray();
        Check(details.Categories[category] == new DiskCategoryTotals(chosen.Sum(row => row.Bytes), chosen.Length),
            $"category count or logical bytes differ for {extensions[category]}");
        CompareTop(details.Top(category + 1), chosen);
    }
    CompareTop(details.Top(0), expected);
    Check(details.Top(0).All(row => row.Category == DiskFileCategory.Video) &&
        details.Top((int)DiskFileCategory.Image + 1).Count == 100, "category Top100 cannot be a filter of the already truncated global heap");
    Console.WriteLine("PASS: exact category counts/bytes, deterministic global and per-category Top100, cache row/depth budgets.");

    using var session = new DesktopDiskSession(Path.Join(fixture, "scan-history.bin"));
    var page = await Call("disk.scan", new { path = root });
    var large = await Call("disk.analysis", new { scanId = Id(page) });
    Check(Text(large, "quality") == "partial" && Items(large, "topFiles").Length == 100 &&
        Items(large, "categories").Length == 7 && large.GetProperty("category").ValueKind == JsonValueKind.Null,
        "wire analytics quality or bounded shape");
    var top = Items(large, "topFiles")[0];
    string topId = Text(top, "id");
    await Reject<InvalidOperationException>(() => Call("disk.locate", new { scanId = Id(page), id = topId }));
    await Reject<InvalidOperationException>(() => PrepareRecycle(page, topId));
    var images = await Call("disk.analysis", new { scanId = Id(page), category = "image" });
    Check(Items(images, "topFiles").All(file => Text(file, "category") == "image") && Items(images, "topFiles").Length == 100,
        "wire category ranking should have its own cap");
    var located = await Call("disk.locateTop", new { scanId = Id(page), id = topId });
    Check(!Flag(located, "fromCache") && Items(located, "rows").Any(row => Text(row, "id") == Text(located, "locatedId")),
        "top locate must publish a fresh verified directory and live row ID");
    await Reject<InvalidOperationException>(() => Call("disk.locateTop", new { scanId = Id(located), id = topId }));
    page = await Call("disk.root", new { scanId = Id(located) });

    // A list-only ACL loss must block a cache hit even though attributes and FileId remain readable.
    var childInfo = new DirectoryInfo(narrow);
    var unchangedChildAcl = childInfo.GetAccessControl();
    var deniedChildAcl = childInfo.GetAccessControl();
    using var account = WindowsIdentity.GetCurrent();
    deniedChildAcl.AddAccessRule(new FileSystemAccessRule(account.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
    try
    {
        childInfo.SetAccessControl(deniedChildAcl);
        using var attrs = LocalDirectory.OpenPath(narrow, list: false, CancellationToken.None, out var attrIssue);
        Check(attrs is not null && attrIssue == ScanIssue.None && LocalDirectory.GetIdentity(attrs).HasValue,
            "ACL test must permit the former attribute-only cache check");
        await Reject<IOException>(() => Enter(page, "narrow"));
    }
    finally { RestoreAcl(childInfo, unchangedChildAcl); }

    var rootInfo = new DirectoryInfo(root);
    var unchangedRootAcl = rootInfo.GetAccessControl();
    var deniedRootAcl = rootInfo.GetAccessControl();
    deniedRootAcl.AddAccessRule(new FileSystemAccessRule(account.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
    try
    {
        rootInfo.SetAccessControl(deniedRootAcl);
        await Reject<IOException>(() => Call("disk.analysis", new { scanId = Id(page) }));
    }
    finally { RestoreAcl(rootInfo, unchangedRootAcl); }
    Console.WriteLine("PASS: lost directory list permission blocks cache and analytics publication, despite readable FileId.");
    var warm = await Enter(page, "narrow");
    Check(Flag(warm, "fromCache"), "narrow should enter cache");
    page = await Call("disk.up", new { scanId = Id(warm) });
    Write(narrow, "existing.txt", 111);
    var clock = Stopwatch.StartNew();
    var below = await Enter(page, "narrow");
    clock.Stop();
    Check(Flag(below, "fromCache") && Text(below, "currentBytes") == "54" && Text(below, "currentQuality") == "complete",
        "cache should reflect the original observation without silently enumerating it");
    Check(clock.Elapsed.TotalMilliseconds < 50, $"warm cache response exceeded 50 ms: {clock.Elapsed.TotalMilliseconds:F2}");
    Console.WriteLine(FormattableString.Invariant($"PASS: warm verified cache response {clock.Elapsed.TotalMilliseconds:F2} ms."));
    below = await Call("disk.refresh", new { scanId = Id(below) });
    Check(!Flag(below, "fromCache") && Text(below, "currentBytes") == "115" &&
        Text(Row(below, "existing.txt"), "bytes") == "111", "explicit refresh must read current bytes");
    page = await Call("disk.up", new { scanId = Id(below) });
    below = await Enter(page, "narrow");
    Check(!Flag(below, "fromCache") && Text(Row(below, "existing.txt"), "bytes") == "111",
        "refresh must prevent reusing the old subtree cache on re-entry");
    page = await Call("disk.up", new { scanId = Id(below) });

    Directory.Move(narrow, Path.Join(fixture, "original-narrow"));
    Directory.CreateDirectory(narrow);
    Write(narrow, "replacement.txt", 997);
    await Reject<IOException>(() => Enter(page, "narrow"));
    var freshRoot = await Call("disk.refresh", new { scanId = Id(page) });
    var replaced = await Enter(freshRoot, "narrow");
    Check(Text(Row(replaced, "replacement.txt"), "bytes") == "997",
        "only explicit refresh may establish the replaced child as a fresh result");

    string cachedId = Text(Row(replaced, "replacement.txt"), "id");
    Check(Flag(replaced, "fromCache"), "replaced fixture was freshly cached for the stale action probe");
    File.Move(Path.Join(narrow, "replacement.txt"), Path.Join(fixture, "cached-original"));
    Write(narrow, "replacement.txt", 1);
    await Reject<IOException>(() => PrepareRecycle(replaced, cachedId));
    freshRoot = await Call("disk.root", new { scanId = Id(replaced) });
    var newLarge = await Call("disk.analysis", new { scanId = Id(freshRoot) });
    var victim = Items(newLarge, "topFiles")[0];
    string victimPath = Text(victim, "fullPath");
    File.Move(victimPath, Path.Join(fixture, "original-top-file"));
    Write(Path.GetDirectoryName(victimPath)!, Path.GetFileName(victimPath), 1);
    await Reject<IOException>(() => Call("disk.locateTop", new { scanId = Id(freshRoot), id = Text(victim, "id") }));
    Console.WriteLine("PASS: current-page top IDs, no ordinary row authority, live locate, file/ancestor replacement rejection, and branch/root refresh.");

    // The initial progress callback runs inside a verified branch after opening
    // its handle. Cancel precisely there, independent of disk/cache speed.
    int peakHandles = 0;
    for (int i = 0; i < 5; i++) CancelInBranch();
    int startHandles = Handles();
    var cancelWatch = Stopwatch.StartNew();
    for (int i = 0; i < 12; i++) CancelInBranch();
    int finishHandles = Handles();
    Check(finishHandles <= startHandles + 4 && peakHandles >= startHandles + 2,
        $"native handles not reclaimed: steady {startHandles}→{finishHandles}, live peak {peakHandles}");
    Console.WriteLine(FormattableString.Invariant($"PASS: 12/12 verified-branch cancellations, native handles {startHandles}→{finishHandles} (peak {peakHandles}), {cancelWatch.Elapsed.TotalMilliseconds:F1} ms total."));

    void CancelInBranch()
    {
        using var stop = new CancellationTokenSource();
        int reports = 0;
        try
        {
            _ = FolderScanner.Scan(root, stop.Token, _ =>
            {
                reports++;
                peakHandles = Math.Max(peakHandles, Handles());
                stop.Cancel();
            }, maxWorkers: 6);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
        {
            Check(reports == 1, "cancellation must be issued only once from a running verified branch");
            return;
        }
        throw new Exception("active scan did not cancel");
    }
    async Task<JsonElement> Call(string op, object input) =>
        JsonSerializer.SerializeToElement(await session.ExecuteAsync(op, JsonSerializer.SerializeToElement(input), _ => { }, CancellationToken.None));
    Task<object> PrepareRecycle(JsonElement page, string id) =>
        session.ExecuteFilesAsync("files.recycle", JsonSerializer.SerializeToElement(new { scanId = Id(page), id }),
            0, CancellationToken.None);
    Task<JsonElement> Enter(JsonElement source, string name) =>
        Call("disk.enter", new { scanId = Id(source), id = Text(Row(source, name), "id") });
    void Sample(string directory, string name, long bytes, int category)
    {
        string file = Write(directory, name, bytes);
        expected.Add((file, bytes, category));
    }
}
finally
{
    var directory = new DirectoryInfo(fixture);
    if (!directory.Name.StartsWith("FolderLens-Analytics-", StringComparison.Ordinal) ||
        directory.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
        (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Unexpected fixture location.");
    if (junction is not null && Directory.Exists(junction)) Directory.Delete(junction);
    directory.Delete(recursive: true);
}

static void RestoreAcl(DirectoryInfo directory, DirectorySecurity original)
{
    var current = directory.GetAccessControl();
    current.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
    directory.SetAccessControl(current);
}
static string Write(string directory, string name, long bytes)
{
    string full = Path.Join(directory, name);
    using var file = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
    file.SetLength(bytes);
    return full;
}

static void CreateJunction(string junction, string target)
{
    var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /j \"{junction}\" \"{target}\"")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true
    };
    using var child = Process.Start(start) ?? throw new IOException("Could not create test junction.");
    if (!child.WaitForExit(5000) || child.ExitCode != 0)
        throw new IOException("Test junction could not be created: " + child.StandardError.ReadToEnd());
}

static void CompareTop(IReadOnlyList<ScannedLargeFile> rows, IEnumerable<(string Path, long Bytes, int Category)> expected)
{
    var top = expected.OrderByDescending(file => file.Bytes)
        .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
        .ThenBy(file => file.Path, StringComparer.Ordinal)
        .Take(100).Select(file => (file.Path, file.Bytes, file.Category));
    Check(rows.Select(row => (row.FullPath, row.Bytes, (int)row.Category)).SequenceEqual(top),
        "Top100 bytes or deterministic order differ");
}

static JsonElement[] Items(JsonElement value, string name) => value.GetProperty(name).EnumerateArray().ToArray();
static string Text(JsonElement value, string name) => value.GetProperty(name).GetString() ?? throw new Exception(name + " null");
static bool Flag(JsonElement value, string name) => value.GetProperty(name).GetBoolean();
static string Id(JsonElement value) => Text(value, "scanId");
static JsonElement Row(JsonElement page, string name) => Items(page, "rows").Single(row => Text(row, "name") == name);
static void Check(bool valid, string description) { if (!valid) throw new Exception(description); }

static async Task Reject<T>(Func<Task> operation) where T : Exception
{
    try { await operation(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}

static int Handles()
{
    if (!GetProcessHandleCount(-1, out int count)) throw new IOException("Could not read native handle count.");
    return count;
}

[DllImport("kernel32.dll", ExactSpelling = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool GetProcessHandleCount(nint process, out int count);
