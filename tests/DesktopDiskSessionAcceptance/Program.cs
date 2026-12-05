using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FolderLens;

if (args is not [var workspaceArtifacts])
    throw new ArgumentException("Provide the Pilot workspace artifacts directory.");

string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceArtifacts));
string sandbox = Directory.CreateDirectory(Path.Join(parent, "DesktopDiskSession-" + Guid.NewGuid().ToString("N"))).FullName;
var tests = new (string Name, Func<Task> Run)[]
{
    ("real mixed ranking, byte strings and volume capacity", Ranking),
    ("disk info has exact empty args and returns only shaped local shortcuts", ShortcutWire),
    ("known folders are existing pinned profile children, never redirects or missing paths", ShortcutBoundaries),
    ("drill down, locate one verified file, up and return to root", Navigate),
    ("stale scan and row IDs never act on the current page", StaleIds),
    ("explicit baseline and exact deltas restored by a new session", PersistedChanges),
    ("baseline metadata and changing confirmations use the observed saved record", BaselineProof),
    ("different root and replaced root do not disclose baseline names", IsolatedRoots),
    ("existing baseline replacement requires a fresh same-page confirmation", ReplaceConfirm),
    ("ACL limits produce lower bounds, unknown sizes and no invented deltas", Partial),
    ("same-name file or folder replacement cannot be treated as an old target", ReplacedEntries),
    ("a preserved child identity cannot hide a replaced ancestor", AncestorReplacement),
    ("request-scoped cancellation is off the caller thread and preserves active page", Cancellation),
    ("acknowledged cancellation wins a concurrent worker error", CancellationWinsError),
    ("snapshot RPC pins current root, opaque selection and one-time deletion", SnapshotRpc)
};
int failures = 0;
try
{
    foreach (var (name, run) in tests)
    {
        try { await run(); Console.WriteLine("PASS: " + name); }
        catch (Exception error) { ++failures; Console.Error.WriteLine("FAIL: " + name + " — " + error.Message); }
    }
}
finally
{
    var directory = new DirectoryInfo(sandbox);
    Check(directory.Parent?.FullName == parent &&
          directory.Name.StartsWith("DesktopDiskSession-", StringComparison.Ordinal) &&
          (directory.Attributes & FileAttributes.ReparsePoint) == 0, "Unexpected fixture location; refusing cleanup.");
    directory.Delete(recursive: true);
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} desktop disk cases passed.");
return failures == 0 ? 0 : 1;

async Task SnapshotRpc()
{
    string first = Folder("快照-RPC-范围");
    string second = Folder("快照-RPC-另一范围");
    string state = Folder("快照-RPC-数据");
    Blob(first, "测量.bin", 9_999_999);
    Blob(second, "另一范围.bin", 128);
    using var session = Open(Path.Join(state, "space-baseline.bin"));
    var page = await Scan(session, first);
    var listed = await session.Call("disk.snapshots.list", new { scanId = PageId(page) });
    Check(listed.GetProperty("snapshots").GetArrayLength() == 0 &&
        !File.Exists(Path.Join(state, "space-snapshots-v1.bin")), "listing must not create a snapshot");
    await Reject<ArgumentException>(() => session.Call("disk.snapshots.save", new { scanId = PageId(page), path = second }));
    var firstSave = await session.Call("disk.snapshots.save", new { scanId = PageId(page) });
    string firstId = Required(firstSave.GetProperty("snapshot"), "id");
    Blob(first, "测量.bin", 10_000_001);
    page = await Scan(session, first);
    var nextSave = await session.Call("disk.snapshots.save", new { scanId = PageId(page) });
    string nextId = Required(nextSave.GetProperty("snapshot"), "id");
    Check(nextId != firstId, "each explicit save adds a new visible snapshot");
    var compared = await session.Call("disk.snapshots.compare", new { scanId = PageId(page), snapshotId = firstId });
    Check(Required(compared, "snapshotId") == firstId && Required(Row(compared, "测量.bin"), "delta") == "2",
        "comparison binds exact history identity and subtracts exact bytes");
    var other = await Scan(session, second);
    Check((await session.Call("disk.snapshots.list", new { scanId = PageId(other) })).GetProperty("snapshots").GetArrayLength() == 0,
        "an unrelated root cannot list or select another root's snapshots");
    await Reject<InvalidOperationException>(() => session.Call("disk.snapshots.prepareDelete", new { scanId = PageId(other), snapshotId = firstId }));
    page = await Scan(session, first);
    var action = await session.Call("disk.snapshots.prepareDelete", new { scanId = PageId(page), snapshotId = firstId });
    string token = Required(action, "token");
    session.InvalidateFileView();
    await Reject<InvalidOperationException>(() => session.Call("disk.snapshots.delete", new { scanId = PageId(page), snapshotId = firstId, token }));
    var action2 = await session.Call("disk.snapshots.prepareDelete", new { scanId = PageId(page), snapshotId = firstId });
    token = Required(action2, "token");
    var result = await session.Call("disk.snapshots.delete", new { scanId = PageId(page), snapshotId = firstId, token });
    Check(Flag(result, "deleted"), "explicit confirmation deletes only the selected snapshot");
    await Reject<InvalidOperationException>(() => session.Call("disk.snapshots.delete", new { scanId = PageId(page), snapshotId = firstId, token }));
    var remaining = (await session.Call("disk.snapshots.list", new { scanId = PageId(page) })).GetProperty("snapshots");
    Check(remaining.GetArrayLength() == 1 && Required(remaining[0], "id") == nextId, "compare and deletion cannot rebind selected snapshot");
}

async Task Ranking()
{
    string root = Folder("排行");
    Blob(root, "根文件.bin", 4098);
    Blob(Sub(root, "子目录"), "指标.bin", 2049);
    Blob(root, "空白.txt", 0);
    using var session = Open();
    var system = await session.Call("disk.info", new { });
    Check(Path.IsPathFullyQualified(Required(system, "systemRoot")), "expected a system drive path");
    Capacity(system, "freeBytes", "totalBytes");
    var page = await Scan(session, root);
    Check(Required(page, "path") == root && Required(page, "rootPath") == root, "unexpected initial page path");
    Capacity(page, "volumeFreeBytes", "volumeTotalBytes");
    Check(Required(page, "rootBytes") == "6147" && Required(page,"rootQuality")=="complete","logical size must not come from disk capacity");
    var rows = Rows(page);
    Check(rows.Select(row => Required(row, "name")).SequenceEqual(["根文件.bin", "子目录", "空白.txt"]),
        "expected descending mixed file and folder ranking");
    Check(rows.Select(row => Required(row, "bytes")).SequenceEqual(["4098", "2049", "0"]),
        "expected precise string bytes, including a known zero");
    Check(rows.All(row => Required(row, "quality") == "complete"), "complete rows must be labeled");
    Check(Required(rows[0], "kind") == "file" && !Flag(rows[0], "canBrowse") && Flag(rows[0], "canLocate"),
        "normal verified file may only be located");
    Check(Required(rows[1], "kind") == "folder" && Flag(rows[1], "canBrowse") && !Flag(rows[1], "canLocate"),
        "normal verified folder may only be browsed");
}

async Task ShortcutWire()
{
    using var session = Open();
    await Reject<ArgumentException>(() => session.Call("disk.info", new { path = sandbox }));
    var info = await session.Call("disk.info", new { });
    string[] roots = info.GetProperty("fixedRoots").EnumerateArray().Select(row => row.GetString()!).ToArray();
    Check(roots.Length is > 0 and <= 26 && roots.Distinct(StringComparer.Ordinal).Count() == roots.Length &&
          roots.All(root => root.Length == 3 && root[0] is >= 'A' and <= 'Z' && root.EndsWith(":\\")),
          "expected unique canonical fixed-drive roots");
    var folders = info.GetProperty("knownFolders").EnumerateArray().ToArray();
    Check(folders.Length <= 3 && folders.Select(row => Required(row, "kind")).Distinct().Count() == folders.Length,
          "only unique supported shortcut kinds");
    foreach (var folder in folders)
    {
        Check(Required(folder, "kind") is "downloads" or "desktop" or "documents", "unsupported shortcut kind");
        string path = Required(folder, "path");
        Check(path.Length > 3 && roots.Contains(path[..3], StringComparer.Ordinal) && !path.EndsWith('\\'),
              "shortcut must belong to a listed fixed drive");
    }
}

Task ShortcutBoundaries()
{
    string profile = Folder("用户快捷路径"),
        downloads = Sub(profile, "下载"),
        redirected = Sub(profile, "CloudFixture"),
        documents = Sub(redirected, "Documents"),
        outside = Folder("其他账户目录"),
        desktop = Path.Join(profile, "Desktop");
    Blob(downloads, "不可读取内容的样本.txt", 25);
    Blob(outside, "隔离.txt", 17);
    using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $""" /d /c mklink /J "{desktop}" "{outside}" """)
        { UseShellExecute = false, CreateNoWindow = true }))
    {
        process!.WaitForExit();
        Check(process.ExitCode == 0, "isolated fixture junction creation failed");
    }

    var values = new Dictionary<Guid, string>
    {
        [new("5e6c858f-0e22-4760-9afe-ea3317b67173")] = profile,
        [new("a52bba46-e9e1-435f-b3d9-28daa648c0f6")] = redirected,
        [new("374de290-123f-4565-9164-39c4925e467b")] = downloads,
        [new("b4bfcc3a-db2c-424c-b029-7fe99a87c641")] = desktop,
        [new("fdd39ad0-238f-46af-adb4-6c85480369c7")] = documents,
    };
    var downloadsId = new Guid("374de290-123f-4565-9164-39c4925e467b");
    var desktopId = new Guid("b4bfcc3a-db2c-424c-b029-7fe99a87c641");
    var documentId = new Guid("fdd39ad0-238f-46af-adb4-6c85480369c7");
    var letter = char.ToUpperInvariant(profile[0]);
    uint mask = 1u << (letter - 'A');
    try
    {
        DesktopDiskInfo Read() => DesktopDiskSession.BuildDiskInfo(mask, profile,
            DiagnosticSystemReader.FindFixedRoot, _ => (1, 8), folder => values.GetValueOrDefault(folder), CancellationToken.None);
        var first = Read();
        Check(first.FixedRoots.SequenceEqual([letter + ":\\"]) && first.FreeBytes == "1" && first.TotalBytes == "8" &&
            first.KnownFolders.SequenceEqual([new("downloads", downloads)]),
            "only the real descendant is offered, not a junction or the configured cloud folder");
        values[downloadsId] = outside;
        values[desktopId] = @"\\127.0.0.1\not-opened\Desktop";
        values[documentId] = Path.Join(profile, "不存在");
        Check(Read().KnownFolders.Length == 0, "outside profile, UNC and missing directories fail closed");
        values[downloadsId] = Path.Join(downloads, "不可读取内容的样本.txt");
        values[desktopId] = profile;
        values[documentId] = Path.Join(profile, "..", Path.GetFileName(outside));
        Check(Read().KnownFolders.Length == 0, "files, profile root and dot-segment paths are not selectable");
        Check(File.ReadAllBytes(Path.Join(outside, "隔离.txt")).Length == 17, "isolated target remains untouched");
    }
    finally { Directory.Delete(desktop); } // Unlink this exact fixture junction, never recurse into it.
    return Task.CompletedTask;
}

async Task Navigate()
{
    string root = Folder("浏览");
    string child = Sub(root, "子目录");
    string grandchild = Sub(child, "下一层");
    Blob(child, "选中.dat", 14);
    Blob(child, "另一文件.bat", 4);
    Blob(grandchild, "深层.bin", 6);
    using var session = Open();
    var initial = await Scan(session, root);
    var below = await session.Call("disk.enter", new { scanId = PageId(initial), id = RowId(Row(initial, "子目录")) });
    Check(Required(below, "rootPath") == root && Required(below, "path") == child && Rows(below).Length == 3,
        "verified child navigation must retain root and show direct entries");
    var file = Row(below, "选中.dat");
    Blob(child, "选中.dat", 25);
    var located = await session.Call("disk.locate", new { scanId = PageId(below), id = RowId(file) });
    var only = Row(located, "选中.dat");
    Check(Rows(located).Length==3,"location retains the full containing directory");
    Check(Required(located, "path") == child && Required(located, "locatedId") == RowId(only) &&
        Required(only, "fullPath") == Path.Join(child, "选中.dat") && Required(only, "bytes") == "25",
        "location must use re-read parent metadata and highlight only the verified row");
    var upstairs = await session.Call("disk.up", new { scanId = PageId(located) });
    Check(Required(upstairs, "path") == root, "up must return to the verified parent");
    var entered = await session.Call("disk.enter", new { scanId = PageId(upstairs), id = RowId(Row(upstairs, "子目录")) });
    var deep = await session.Call("disk.enter", new { scanId = PageId(entered), id = RowId(Row(entered, "下一层")) });
    var overview = await session.Call("disk.root", new { scanId = PageId(deep) });
    Check(Required(overview, "path") == root, "root must return to the original overview");
}

async Task StaleIds()
{
    string first = Folder("旧位置");
    Sub(first, "同名");
    string next = Folder("新位置");
    Sub(next, "同名");
    using var session = Open();
    var earlier = await Scan(session, first);
    var later = await Scan(session, next);
    string staleRow = RowId(Row(earlier, "同名"));
    await Reject<InvalidOperationException>(() => session.Call("disk.enter", new { scanId = PageId(earlier), id = staleRow }));
    await Reject<InvalidOperationException>(() => session.Call("disk.enter", new { scanId = PageId(later), id = staleRow }));
    await Reject<InvalidOperationException>(() => session.Call("disk.compare", new { scanId = PageId(earlier) }));
    await Reject<InvalidOperationException>(() => session.Call("disk.root", new { scanId = PageId(earlier) }));
    var below = await session.Call("disk.enter", new { scanId = PageId(later), id = RowId(Row(later, "同名")) });
    Check(Required(below, "path") == Path.Join(next, "同名"), "rejected operations changed the active route");
    await Reject<InvalidOperationException>(() => session.Call("disk.up", new { scanId = PageId(later) }));
}

async Task PersistedChanges()
{
    string context = Folder("对比");
    string root = Sub(context, "数据");
    string baseline = Path.Join(context, "baselines", "space.bin");
    Blob(root, "增长.dat", 67_108);
    Blob(root, "移除.dat", 31);
    Blob(Sub(root, "目录"), "缩小.dat", 90);
    using (var first = Open(baseline))
    {
        var page = await Scan(first, root);
        var empty = await Compare(first, page);
        Check(Rows(empty).Length == 0 && !File.Exists(baseline), "scan and compare must not remember implicitly");
        Check(Required(await Remember(first, page, false), "state") == "saved" && File.Exists(baseline), "explicit save must persist");
    }

    Blob(root, "增长.dat", 92_274);
    Blob(Path.Join(root, "目录"), "缩小.dat", 11);
    File.Delete(Path.Join(root, "移除.dat"));
    Blob(root, "新增.dat", 15);
    using var second = Open(baseline);
    var current = await Scan(second, root);
    var comparison = await Compare(second, current);
    Change(comparison, "增长.dat", "文件", "67108", "92274", "25166", "增长");
    Change(comparison, "移除.dat", "文件", "31", "0", "-31", "不在清单");
    Change(comparison, "目录", "文件夹", "90", "11", "-79", "减少");
    Change(comparison, "新增.dat", "文件", "0", "15", "15", "新增");
}

async Task BaselineProof()
{
    string area=Folder("记录元数据");var a=Sub(area,"原目录");var b=Sub(area,"新目录");
    Blob(a,"旧名字.bin",845);Blob(b,"新名字.bin",845);string store=Path.Join(area,"record.bin");
    using var s=Open(store);var first=await Scan(s,a);
    Check(Required(await Compare(s,first),"state")=="missing","missing baseline has no rows");
    var saved=await Remember(s,first,false);var meta=saved.GetProperty("baseline");
    Check(Required(meta,"path")==a && DateTimeOffset.TryParse(Required(meta,"savedAt"),out _),"saved root and persisted time");
    var other=await Scan(s,b);var mismatch=await Compare(s,other);
    Check(Required(mismatch,"state")=="mismatch" && Required(mismatch.GetProperty("baseline"),"path")==a && !mismatch.GetRawText().Contains("旧名字"),"mismatch carries header only");
    var draft=await Remember(s,other,false);
    Check(Required(draft.GetProperty("baseline"),"savedAt")==Required(meta,"savedAt"),"replacement shows previous record");
    using(var second=Open(store)){var secondScan=await Scan(second,a);await Remember(second,secondScan,false);await Remember(second,secondScan,true);}
    var changed=File.ReadAllBytes(store);
    await Reject<InvalidOperationException>(()=>Remember(s,other,true));
    Check(File.ReadAllBytes(store).SequenceEqual(changed),"consent for old record cannot overwrite a newer one");
}

async Task IsolatedRoots()
{
    string context = Folder("切换");
    string first = Sub(context, "位置甲");
    string second = Sub(context, "位置乙");
    Blob(first, "PRIVATE-name", 32);
    Blob(second, "PUBLIC-name", 19);
    using var session = Open(Path.Join(context, "space.bin"));
    await Remember(session, await Scan(session, first), false);
    var other = await Compare(session, await Scan(session, second));
    Check(Rows(other).Length == 0 && !other.GetRawText().Contains("PRIVATE", StringComparison.Ordinal),
        "wrong root must not expose names or manufacturing changes");
    Directory.Move(first, Path.Join(context, "保留旧目录"));
    Directory.CreateDirectory(first);
    Blob(first, "新目录文件", 54);
    var replaced = await Compare(session, await Scan(session, first));
    Check(Rows(replaced).Length == 0 && !replaced.GetRawText().Contains("PRIVATE", StringComparison.Ordinal),
        "same pathname with a new directory identity must not expose names");
}

async Task ReplaceConfirm()
{
    string context = Folder("确认");
    string root = Sub(context, "目录");
    string baseline = Path.Join(context, "space.bin");
    Blob(root, "数据.dat", 1);
    using var session = Open(baseline);
    var old = await Scan(session, root);
    await Reject<InvalidOperationException>(() => Remember(session, old, true));
    Check(!File.Exists(baseline), "replace without a pending confirmation must not create a record");
    await Remember(session, old, false);
    Blob(root, "数据.dat", 5);
    var later = await Scan(session, root);
    byte[] original = File.ReadAllBytes(baseline);
    Check(Required(await Remember(session, later, false), "state") == "replaceRequired" &&
        File.ReadAllBytes(baseline).SequenceEqual(original), "first call must ask, not overwrite");
    var newest = await Scan(session, root);
    await Reject<InvalidOperationException>(() => Remember(session, newest, true));
    Check(Required(await Remember(session, newest, false), "state") == "replaceRequired", "new scan needs a new prompt");
    Check(Required(await Remember(session, newest, true), "state") == "saved", "fresh confirmation authorizes replacement");
    await Reject<InvalidOperationException>(() => Remember(session, newest, true));
    Check(Rows(await Compare(session, newest)).Length == 0, "replacement must reflect the latest scan");
}

async Task Partial()
{
    string context = Folder("统计");
    string root = Sub(context, "数据");
    string incomplete = Sub(root, "不完整");
    string hidden = Sub(incomplete, "无法读取");
    string unknown = Sub(root, "未知");
    Blob(incomplete, "已知.dat", 47);
    Blob(hidden, "不可见.dat", 29);
    Blob(unknown, "全部不可见.dat", 100);
    Blob(root, "可比.dat", 10);
    using var session = Open(Path.Join(context, "space.bin"));
    await Remember(session, await Scan(session, root), false);
    Blob(root, "可比.dat", 23);
    using var denyHidden = DenyList(hidden);
    using var denyUnknown = DenyList(unknown);
    var page = await Scan(session, root);
    var partial = Row(page, "不完整");
    var notKnown = Row(page, "未知");
    Check(Required(partial, "quality") == "partial" && Required(partial, "bytes") == "47" &&
        Required(partial, "status").Contains("无权", StringComparison.Ordinal), "bounded partial total must remain a lower bound");
    Check(Required(notKnown, "quality") == "unknown" && Optional(notKnown, "bytes") is null && !Flag(notKnown, "canBrowse"),
        "unreadable total must not be turned into zero or browsable");
    var changes = await Compare(session, page);
    Change(changes, "不完整", "文件夹", "76", "47", null, "未知");
    var low=Row(changes,"不完整");
    Check(Required(low,"beforeQuality")=="complete" && Required(low,"afterQuality")=="partial" && Required(low,"path")==incomplete,"keep partial bytes and source path, not a known delta");
    Check(Required(page,"rootQuality")=="partial" && Required(page,"rootBytes")=="70","root reports 23 + at least 47");
    Change(changes, "未知", "文件夹", "100", null, null, "未知");
    Change(changes, "可比.dat", "文件", "10", "23", "13", "增长");
    await Remember(session,page,false);
    await Remember(session,page,true);
    using var reopened=Open(Path.Join(context,"space.bin"));
    var afterReopen=await Compare(reopened,await Scan(reopened,root));
    var again=Row(afterReopen,"不完整");
    Change(afterReopen,"不完整","文件夹","47","47",null,"未知");
    Check(Required(again,"beforeQuality")=="partial" && Required(again,"afterQuality")=="partial","saved lower bound survives reopening without inventing zero change");
}

async Task ReplacedEntries()
{
    string context = Folder("替换");
    string root = Sub(context, "数据");
    string child = Sub(root, "同名文件夹");
    Blob(child, "原.dat", 21);
    string file = Blob(root, "同名.dat", 15);
    using var session = Open(Path.Join(context, "space.bin"));
    var page = await Scan(session, root);
    await Remember(session, page, false);
    File.Move(file, Path.Join(context, "旧文件"));
    Directory.Move(child, Path.Join(context, "旧文件夹"));
    Blob(root, "同名.dat", 70);
    Blob(Sub(root, "同名文件夹"), "新.dat", 99);
    await Reject<IOException>(() => session.Call("disk.locate", new { scanId = PageId(page), id = RowId(Row(page, "同名.dat")) }));
    await Reject<IOException>(() => session.Call("disk.enter", new { scanId = PageId(page), id = RowId(Row(page, "同名文件夹")) }));
    var comparison = await Compare(session, await Scan(session, root));
    Change(comparison, "同名.dat", "文件", "15", "70", null, "替换");
    Change(comparison, "同名文件夹", "文件夹", "21", "99", null, "替换");
}

async Task AncestorReplacement()
{
    string context = Folder("祖先替换");
    string root = Sub(context, "Root");
    string child = Sub(root, "Child");
    Blob(child, "目标.dat", 21);
    using var session = Open(Path.Join(context, "space.bin"));
    var overview = await Scan(session, root);
    var page = await session.Call("disk.enter", new { scanId = PageId(overview), id = RowId(Row(overview, "Child")) });
    string priorRoot = Path.Join(context, "OldRoot");
    Directory.Move(root, priorRoot);
    Directory.CreateDirectory(root);
    Directory.Move(Path.Join(priorRoot, "Child"), child);
    await Reject<IOException>(() => session.Call("disk.locate", new { scanId = PageId(page), id = RowId(Row(page, "目标.dat")) }));
    await Reject<IOException>(() => Remember(session, page, false));
    Check(!File.Exists(Path.Join(context, "space.bin")), "unverified root cannot be saved");
}

async Task Cancellation()
{
    string root = Folder("取消");
    Blob(Sub(root, "子目录"), "初始.dat", 2);
    string other = Folder("取消后不应显示");
    Blob(other, "其他.dat", 500);
    using var session = Open();
    var initial = await Scan(session, root);
    using var source = new CancellationTokenSource();
    using var wrongSource = new CancellationTokenSource();
    using var release = new ManualResetEventSlim();
    var worker = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    int caller = Environment.CurrentManagedThreadId;
    var running = session.Call("disk.scan", new { path = other }, message =>
    {
        worker.TrySetResult(Environment.CurrentManagedThreadId);
        if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("worker was blocked");
    }, source.Token);
    try
    {
        Check(await worker.Task.WaitAsync(TimeSpan.FromSeconds(3)) != caller && !running.IsCompleted,
            "scanning must run off the caller thread");
        var info = await session.Call("disk.info", new { }).WaitAsync(TimeSpan.FromSeconds(5));
        Check(info.GetProperty("fixedRoots").GetArrayLength() > 0 && !running.IsCompleted,
            "reading disk metadata on re-entry preserves the live scan lane");
        await Reject<InvalidOperationException>(() => session.Call("disk.root", new { scanId = PageId(initial) }));
        Check(!session.Cancel(wrongSource.Token), "other request cannot cancel the active scan");
        Check(session.Cancel(source.Token), "the active request should acknowledge cancellation");
        Check(!session.Cancel(source.Token), "a request may only acknowledge cancellation once");
    }
    finally { release.Set(); }
    await Reject<OperationCanceledException>(() => running);
    var after = await session.Call("disk.enter", new { scanId = PageId(initial), id = RowId(Row(initial, "子目录")) });
    Check(Required(after, "path") == Path.Join(root, "子目录"), "cancellation must discard unapplied pages");
    var success = await session.Call("disk.scan", new { path = other }, token: wrongSource.Token);
    Check(Required(success, "path") == other && !session.Cancel(wrongSource.Token), "a completed page cannot be cancelled later");
    source.Cancel();
    await Reject<OperationCanceledException>(() => session.Call("disk.scan", new { path = root }, token: source.Token));
    var stillCurrent = await session.Call("disk.root", new { scanId = PageId(success) });
    Check(Required(stillCurrent, "path") == other, "externally cancelled scan must not publish");
}

async Task CancellationWinsError()
{
    using var session = Open();
    using var owner = new CancellationTokenSource();
    using var release = new ManualResetEventSlim();
    var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var running = session.Call("disk.scan", new { path = Folder("取消优先") }, _ =>
    {
        worker.TrySetResult();
        if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("worker was blocked");
        throw new IOException("fixture observer error");
    }, owner.Token);
    try
    {
        await worker.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(session.Cancel(owner.Token), "expected cancellation before observed failure");
    }
    finally { release.Set(); }
    await Reject<OperationCanceledException>(() => running);
}

string Folder(string name) => Sub(sandbox, name);
static string Sub(string root, string name) => Directory.CreateDirectory(Path.Join(root, name)).FullName;
static string Blob(string root, string name, long length)
{
    string path = Path.Join(root, name);
    using var stream = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write);
    stream.SetLength(length);
    return path;
}
static Session Open(string? baseline = null) => new(baseline);
static Task<JsonElement> Scan(Session disk, string path) => disk.Call("disk.scan", new { path });
static Task<JsonElement> Remember(Session disk, JsonElement page, bool replace) =>
    disk.Call("disk.remember", new { scanId = PageId(page), replace });
static Task<JsonElement> Compare(Session disk, JsonElement page) =>
    disk.Call("disk.compare", new { scanId = PageId(page) });
static string PageId(JsonElement page) => Required(page, "scanId");
static string RowId(JsonElement row) => Required(row, "id");
static JsonElement[] Rows(JsonElement result) => result.GetProperty("rows").EnumerateArray().ToArray();
static JsonElement Row(JsonElement result, string name) => Rows(result).Single(r => Required(r, "name") == name);
static string? Optional(JsonElement obj, string key) => obj.GetProperty(key).GetString();
static string Required(JsonElement obj, string key) => Optional(obj, key) ?? throw new InvalidOperationException("Missing " + key);
static bool Flag(JsonElement obj, string key) => obj.GetProperty(key).GetBoolean();
static void Capacity(JsonElement result, string freeName, string totalName)
{
    Check(long.TryParse(Optional(result, freeName), out var free) &&
        long.TryParse(Optional(result, totalName), out var total) && free >= 0 && total > 0 && free <= total,
        "expected real capacity as nonnegative byte strings");
}
static void Change(JsonElement result, string name, string type, string? before, string? after, string? delta, string state)
{
    var change = Row(result, name);
    Check(Required(change, "kind") == type && Optional(change, "before") == before &&
        Optional(change, "after") == after && Optional(change, "delta") == delta &&
        Required(change, "state").Contains(state, StringComparison.Ordinal), "unexpected comparison: " + change);
}
static void Check(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException(detail);
}
static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("expected " + typeof(T).Name);
}
static Denial DenyList(string path) => new(new DirectoryInfo(path));

sealed class Denial : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly DirectorySecurity _original;

    public Denial(DirectoryInfo directory)
    {
        _directory = directory;
        _original = directory.GetAccessControl();
        var denied = directory.GetAccessControl();
        using var principal = WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new FileSystemAccessRule(principal.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
        directory.SetAccessControl(denied);
    }

    public void Dispose()
    {
        var restore = _directory.GetAccessControl();
        restore.SetSecurityDescriptorBinaryForm(_original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        _directory.SetAccessControl(restore);
    }
}

sealed class Session(string? baseline) : IDisposable
{
    private readonly DesktopDiskSession _instance = new(baseline);
    public void InvalidateFileView() => _instance.InvalidateFileView();

    public async Task<JsonElement> Call(string op, object args, Action<string>? progress = null, CancellationToken token = default)
    {
        var result = await _instance.ExecuteAsync(op, JsonSerializer.SerializeToElement(args), progress ?? (_ => { }), token);
        return JsonSerializer.SerializeToElement(result);
    }

    public bool Cancel(CancellationToken owner) => _instance.TryCancelActive(owner);

    public void Dispose() => _instance.Dispose();
}
