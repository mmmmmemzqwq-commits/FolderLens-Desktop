using System.Text.Json;
using FolderLens;

// Protection applies to historical and current storage before opening a real handle.
string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
foreach (string storage in new[] { "FolderLens-Desktop-Pilot5", "FolderLens-Desktop-Pilot6", "FolderLens-Desktop-Pilot6-P0-02",
    "FolderLens-Desktop-Pilot6-P1-01", "FolderLens-Desktop-Pilot6-P1-02", "FolderLens-Desktop-Pilot6-P1-03",
    "FolderLens-Desktop-Pilot6-P1-04", "FolderLens-Desktop-Pilot6-P2-01", PreviewStorage.AppFolder })
{
    string recovery = Path.Join(local, storage, "Recovery-v1", "synthetic-not-opened.tmp");
    try
    {
        BrowserFileOperations.VerifyClipboardSource([], new(recovery, false, default(DirectoryIdentity)), CancellationToken.None);
        throw new Exception($"Expected protected path: {storage}");
    }
    catch (IOException ex)
    {
        Require(ex.Message.Contains("受保护位置", StringComparison.Ordinal), $"guard rejected {storage} before opening anything: {ex.Message}");
    }
}
Console.WriteLine("PASS: Pilot5 and all Pilot6 versioned recovery directories remain protected without touching user data");

using var fixture = new Fixture();
var source = Path.Join(fixture.Root, "source");
var target = Path.Join(fixture.Root, "target");
Directory.CreateDirectory(source);
Directory.CreateDirectory(target);
var data = Path.Join(source, "sample.txt");
File.WriteAllText(data, "sample contents");
var moving = Path.Join(source, "move.bin");
File.WriteAllBytes(moving, [1, 2, 3]);
Directory.CreateDirectory(Path.Join(source, "sample-folder"));
File.WriteAllText(Path.Join(source, "sample-folder", "nested.txt"), "nested synthetic data");
var root = await fixture.Scan(fixture.Root);
Require(Get(await fixture.Disk("disk.remember", new { scanId = Id(root), replace = false }), "state") == "saved", "save fixture baseline");
var origin = await fixture.Disk("disk.enter", new { scanId = Id(root), id = Row(root, "source") });
string scanId = Id(origin), id = Row(origin, "sample.txt");
await Fail(() => fixture.Files("files.copy", new { scanId = Id(root), id }), "stale scan");
await Fail(() => fixture.Files("files.copy", new { scanId, id = Row(root, "target") }), "stale row");
await Fail(() => fixture.Files("files.copy", new { scanId, id, path = data }), "raw path prohibited");
fixture.Clipboard.Put(new(data, false, null), false);
Require(!Flag(await fixture.Files("files.status", new { scanId }), "canPaste"), "unverified external clipboard");

await fixture.Files("files.copyPath", new { scanId, id });
Require(fixture.CopiedText == data, "copy path bound to row");
await fixture.Files("files.open", new { scanId, target = "root" });
Require(fixture.Opened == (fixture.Root, null), "open root");
await fixture.Files("files.open", new { scanId, target = "current" });
Require(fixture.Opened == (source, null), "open current");
await fixture.Files("files.open", new { scanId, target = "row", id });
Require(fixture.Opened == (source, data), "file always routed to selection");
await fixture.Files("files.copy", new { scanId, id });
Require(fixture.Clipboard.Read().Items is [{ Identity: not null, IsDirectory: false }], "clipboard prepared with verified NTFS identity");
root = await fixture.Disk("disk.root", new { scanId });
await fixture.Files("files.open", new { scanId = Id(root), target = "row", id = Row(root, "target") });
Require(fixture.Opened == (target, null), "open selected folder");
Console.WriteLine("PASS: scan/row scope, forbidden raw paths, clipboard/path and Explorer row routing (clipboard and Explorer simulated)");

var destination = await fixture.Disk("disk.enter", new { scanId = Id(root), id = Row(root, "target") });
scanId = Id(destination);
var offer = await fixture.Files("files.paste", new { scanId });
Confirmation(offer, "paste", data, target);
var copied = Path.Join(target, "sample.txt");
Require(!File.Exists(copied), "prepare does not copy");
var copy = await fixture.Commit(scanId, offer);
var next = copy.GetProperty("page");
Require(Get(copy, "state") == "done" && File.ReadAllText(copied) == "sample contents" && File.Exists(data), "real copy");
Require(Id(next) != scanId && Get(next, "path") == target && Row(next, "sample.txt").Length > 0, "refreshed directory issues new IDs");
await Fail(() => fixture.Commit(scanId, offer), "copy replay");
await Fail(() => fixture.Disk("disk.compare", new { scanId }), "old comparison rejected");
File.WriteAllText(copied, "conflict sentinel");
scanId = Id(next);
var conflict = await fixture.Commit(scanId, await fixture.Files("files.paste", new { scanId }));
Require(Get(conflict, "state") == "notCompleted" && File.ReadAllText(copied) == "conflict sentinel" &&
    File.ReadAllText(data) == "sample contents" && !Directory.EnumerateFileSystemEntries(target, ".folderlens-copy-*").Any(), "no overwrite or staging residue");
Console.WriteLine("PASS: real copy and bytes, refreshed mixed listing, old comparison invalid, real conflict did not overwrite");

origin = await fixture.Scan(source);
await fixture.Files("files.copy", new { scanId = Id(origin), id = Row(origin, "sample-folder") });
destination = await fixture.Scan(target);
scanId = Id(destination);
offer = await fixture.Files("files.paste", new { scanId });
fixture.Clipboard.ReplaceAfterReads = 2;
var swapDuringCopy = await fixture.Commit(scanId, offer);
Require(Get(swapDuringCopy, "state") == "notCompleted" && Directory.Exists(Path.Join(source, "sample-folder")) &&
    !Directory.Exists(Path.Join(target, "sample-folder")) &&
    !Directory.EnumerateFileSystemEntries(target, ".folderlens-copy-*").Any(), "a clipboard swap at publish rolls back only the staged copy");
origin = await fixture.Scan(source);
await fixture.Files("files.copy", new { scanId = Id(origin), id = Row(origin, "sample-folder") });
destination = await fixture.Scan(target);
scanId = Id(destination);
var folderCopy = await fixture.Commit(scanId, await fixture.Files("files.paste", new { scanId }));
Require(Get(folderCopy, "state") == "done" &&
    File.ReadAllText(Path.Join(target, "sample-folder", "nested.txt")) == "nested synthetic data", "real directory copy retains nested bytes");
Console.WriteLine("PASS: real folder copy; shim changes clipboard before publish and verified staging rollback");

origin = await fixture.Scan(fixture.Root);
root = origin;
origin = await fixture.Disk("disk.enter", new { scanId = Id(root), id = Row(root, "source") });
scanId = Id(origin);
await fixture.Files("files.cut", new { scanId, id = Row(origin, "move.bin") });
root = await fixture.Disk("disk.root", new { scanId });
destination = await fixture.Disk("disk.enter", new { scanId = Id(root), id = Row(root, "target") });
scanId = Id(destination);
offer = await fixture.Files("files.paste", new { scanId });
Confirmation(offer, "paste", moving, target);
var move = await fixture.Commit(scanId, offer);
Require(Get(move, "state") == "done" && !File.Exists(moving) &&
    File.ReadAllBytes(Path.Join(target, "move.bin")).SequenceEqual(new byte[] { 1, 2, 3 }), "real same-volume cut and move");
Require(!Flag(move, "canPaste") && fixture.Clipboard.FinishedMoves == 1, "only the completed move lease consumed");
var difference = await fixture.Disk("disk.compare", new { scanId = Id(move.GetProperty("page")) });
Require(difference.GetProperty("rows").EnumerateArray().Any(r => Get(r, "name") == "source" && Get(r, "delta") == "-3"),
    "comparison uses current root data, not cached pre-operation totals");
Console.WriteLine("PASS: real same-volume move and refreshed exact baseline delta");

origin = await fixture.Scan(source);
scanId = Id(origin);
id = Row(origin, "sample.txt");
offer = await fixture.Files("files.recycle", new { scanId, id });
Confirmation(offer, "recycle", data, null);
var cancel = await fixture.Files("files.cancel", new { scanId, token = Get(offer, "token") });
Require(Get(cancel, "state") == "cancelled", "confirmation cancelled");
await Fail(() => fixture.Commit(scanId, offer), "cancel consumed token");
offer = await fixture.Files("files.recycle", new { scanId, id });
fixture.Clock.Advance(TimeSpan.FromMinutes(3));
await Fail(() => fixture.Commit(scanId, offer), "expired token");
offer = await fixture.Files("files.recycle", new { scanId, id });
fixture.Session.InvalidateFileView();
await Fail(() => fixture.Commit(scanId, offer), "view switch withdraws pending token");
offer = await fixture.Files("files.recycle", new { scanId, id });
origin = await fixture.Scan(source);
scanId = Id(origin);
id = Row(origin, "sample.txt");
await Fail(() => fixture.Commit(scanId, offer), "fresh scan withdraws pending token");
offer = await fixture.Files("files.recycle", new { scanId, id });
await fixture.Files("files.copyPath", new { scanId, id });
await Fail(() => fixture.Commit(scanId, offer), "another row command withdraws pending token");
Require(fixture.RecycleCalls == 0 && File.Exists(data), "no unconfirmed action reached Windows recycle boundary");
Console.WriteLine("PASS: prepare is non-mutating, cancel, expiry, view switch, refresh, and superseding row action deny replay");

await fixture.Files("files.cut", new { scanId, id });
destination = await fixture.Scan(target);
scanId = Id(destination);
offer = await fixture.Files("files.paste", new { scanId });
fixture.Clipboard.Put(new(data, false, null), false);
await Fail(() => fixture.Commit(scanId, offer), "clipboard sequence changed");
Require(File.Exists(data) && !Flag(await fixture.Files("files.status", new { scanId }), "canPaste"), "clipboard swap has no disk effect");
origin = await fixture.Scan(source);
scanId = Id(origin);
id = Row(origin, "sample.txt");
offer = await fixture.Files("files.recycle", new { scanId, id });
string old = Path.Join(fixture.Sandbox, "retained-original.txt");
File.Move(data, old);
File.WriteAllText(data, "replacement contents");
await Fail(() => fixture.Commit(scanId, offer), "source identity replaced");
Require(File.ReadAllText(old) == "sample contents" && File.ReadAllText(data) == "replacement contents" &&
    fixture.RecycleCalls == 0, "original and substitute both unchanged");
origin = await fixture.Scan(source);
scanId = Id(origin);
id = Row(origin, "sample.txt");
await fixture.Files("files.cut", new { scanId, id });
destination = await fixture.Scan(target);
scanId = Id(destination);
offer = await fixture.Files("files.paste", new { scanId });
Directory.Move(target, Path.Join(fixture.Sandbox, "retained-target"));
Directory.CreateDirectory(target);
await Fail(() => fixture.Commit(scanId, offer), "destination identity replaced");
Require(!Directory.EnumerateFileSystemEntries(target).Any() && File.Exists(data), "replacement directory was not written");
Console.WriteLine("PASS: real identity replacements (source and destination) and simulated clipboard change cannot commit");

origin = await fixture.Scan(source);
scanId = Id(origin);
id = Row(origin, "sample.txt");
var denied = await fixture.Commit(scanId, await fixture.Files("files.recycle", new { scanId, id }));
Require(Get(denied, "state") == "notCompleted" && fixture.RecycleCalls == 1 && File.Exists(data) &&
    Id(denied.GetProperty("page")) != scanId, "simulated recycle refusal leaves file and refreshes");
Console.WriteLine("PASS: simulated recycle refusal honestly reported, no permanent deletion fallback");

var appArea = await fixture.Scan(AppContext.BaseDirectory);
await Fail(() => fixture.Files("files.open", new { scanId = Id(appArea), target = "current" }), "protected project/application directory");
Console.WriteLine("PASS: current FolderLens program files directory is guarded before native handoff");

if (args is [var crossParent])
{
    using var cross = new Fixture(crossParent);
    Require(!string.Equals(Path.GetPathRoot(cross.Root), Path.GetPathRoot(source), StringComparison.OrdinalIgnoreCase),
        "second fixture must be on another real NTFS volume");
    origin = await fixture.Scan(source);
    await fixture.Files("files.cut", new { scanId = Id(origin), id = Row(origin, "sample.txt") });
    destination = await fixture.Scan(cross.Root);
    scanId = Id(destination);
    offer = await fixture.Files("files.paste", new { scanId });
    Confirmation(offer, "crossVolumeMove", data, cross.Root);
    Require(Get(offer, "message")!.Contains("不会因此立即腾出") && !Directory.EnumerateFileSystemEntries(cross.Root).Any(), "cross-volume preview discloses no immediate reclaimed bytes");
    await fixture.Files("files.cancel", new { scanId, token = Get(offer, "token") });
    await Fail(() => fixture.Commit(scanId, offer), "cancelled cross-volume ticket");
    var crossConflict = Path.Join(cross.Root, "sample.txt");
    File.WriteAllText(crossConflict, "protected fixture sentinel");
    var result = await fixture.Commit(scanId, await fixture.Files("files.paste", new { scanId }));
    Require(Get(result, "state") == "notCompleted" && File.Exists(data) && File.ReadAllText(crossConflict) == "protected fixture sentinel" &&
        !Directory.EnumerateFileSystemEntries(cross.Root, ".folderlens-copy-*").Any(), "cross-volume conflict preserves both volumes");
    Console.WriteLine("PASS: real dual NTFS volumes, cross-volume preview/cancel and conflict (no real recycle here)");
}
else if (args.Length != 0)
    throw new ArgumentException("Pass at most one existing alternate NTFS test parent.");
else
    Console.WriteLine("SKIP: optional second NTFS volume (no test parent supplied)");

static void Require(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + what);
}
static async Task Fail(Func<Task<JsonElement>> action, string what)
{
    try { await action(); }
    catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or OperationCanceledException) { return; }
    throw new InvalidOperationException("FAIL: action unexpectedly accepted: " + what);
}
static string? Get(JsonElement json, string key) => json.GetProperty(key).GetString();
static bool Flag(JsonElement json, string key) => json.GetProperty(key).GetBoolean();
static string Id(JsonElement page) => Get(page, "scanId")!;
static string Row(JsonElement page, string name) =>
    Get(page.GetProperty("rows").EnumerateArray().Single(row => Get(row, "name") == name), "id")!;
static void Confirmation(JsonElement offer, string kind, string source, string? destination) =>
    Require(Get(offer, "state") == "confirm" && Get(offer, "kind") == kind && Get(offer, "sourcePath") == source &&
        Get(offer, "destinationPath") == destination && Guid.TryParseExact(Get(offer, "token"), "N", out _), "confirmation bound to the live endpoints");

sealed class Fixture : IDisposable
{
    public string Sandbox { get; }
    public string Root { get; }
    public TestClipboard Clipboard { get; } = new();
    public TestClock Clock { get; } = new();
    public DesktopDiskSession Session { get; }
    public string? CopiedText { get; private set; }
    public (string Folder, string? Selected) Opened { get; private set; }
    public int RecycleCalls { get; private set; }
    public Fixture(string? parent = null)
    {
        parent = Path.GetFullPath(parent ?? Path.GetTempPath());
        if (!Directory.Exists(parent) || new DriveInfo(Path.GetPathRoot(parent)!).DriveFormat != "NTFS")
            throw new InvalidOperationException("Fixture requires an existing local NTFS parent.");
        Sandbox = Path.Join(parent, "folderlens-pilot4-file-fixture-" + Guid.NewGuid().ToString("N"));
        Root = Directory.CreateDirectory(Path.Join(Sandbox, "scan")).FullName;
        Session = new DesktopDiskSession(Path.Join(Sandbox, "baseline.bin"),
            new DiskFileServices(Clipboard,
                path => { CopiedText = path; Clipboard.Text(); },
                (route, selection, _) => Opened = (route[^1].Path, selection?.FullPath),
                (_, _, _, _) => { RecycleCalls++; return new(0, 1, "模拟：该项不能移入 Windows 回收站，没有执行删除。"); }), Clock);
    }
    public Task<JsonElement> Scan(string path) => Disk("disk.scan", new { path });
    public async Task<JsonElement> Disk(string op, object args) => JsonSerializer.SerializeToElement(
        await Session.ExecuteAsync(op, JsonSerializer.SerializeToElement(args), _ => { }, CancellationToken.None));
    public async Task<JsonElement> Files(string op, object args) => JsonSerializer.SerializeToElement(
        await Session.ExecuteFilesAsync(op, JsonSerializer.SerializeToElement(args), 0, CancellationToken.None));
    public Task<JsonElement> Commit(string scanId, JsonElement offer) => Files("files.commit", new { scanId, token = offer.GetProperty("token").GetString() });
    public void Dispose()
    {
        Session.Dispose();
        Directory.Delete(Sandbox, recursive: true); // only this suite's own unique fixture
    }
}

sealed class TestClipboard : IBrowserClipboard
{
    private BrowserClipboardSnapshot _value = new(0, false, []);
    public int FinishedMoves { get; private set; }
    public int ReplaceAfterReads { get; set; } = -1;
    public bool HasFiles() => _value.Items.Count != 0;
    public void Put(BrowserFileItem item, bool move) => _value = new(_value.Sequence + 1, move, [item]);
    public BrowserClipboardSnapshot Read()
    {
        if (ReplaceAfterReads >= 0 && ReplaceAfterReads-- == 0) Text();
        return _value;
    }
    public void FinishMove(BrowserClipboardSnapshot snapshot)
    {
        if (_value.Sequence != snapshot.Sequence) return;
        FinishedMoves++;
        Text();
    }
    public void Text() => _value = new(_value.Sequence + 1, false, []);
}

sealed class TestClock : TimeProvider
{
    private long _stamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _stamp);
    public void Advance(TimeSpan duration) => Interlocked.Add(ref _stamp, duration.Ticks);
}
