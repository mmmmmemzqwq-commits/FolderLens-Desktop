using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using FolderLens;

const long MiB = 1L << 20;
if (args is ["--reopen", var existing, var originalPath])
{
    var checkedAgain = new ScanBaselineStore(existing).Compare(Scan(originalPath));
    CheckChange(checkedAgain.Rows, "增长.bin", "文件", 67_108_864, 92_274_688, 25_165_824, "增长");
    return 0;
}

var sandbox = Path.Join(Path.GetFullPath(Path.GetTempPath()), "FolderLens-Space-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
var tests = new (string Name, Action Run)[]
{
    ("mixed first-level logical size and safe file identity", RootRows),
    ("same-name file replaced after enumeration is no longer an exact ranked size", RevalidateRootFile),
    ("explicit single baseline, reopen, exact growth and membership", Changes),
    ("first save and concurrent creators never overwrite a record without confirmation", TrySaveNew),
    ("denied subtree does not hide known changes or guess another delta", Denied),
    ("partial listing does not prove membership changes", PartialRoot),
    ("same-name replacement and different kind are not size changes", Replacements),
    ("different root and same path with replaced identity do not leak names", OtherRoot),
    ("corrupt, missing and cancelled baselines never manufacture data", Invalid),
    ("v2 baseline stays readable; record paths must come from canonical local scans", LegacyRecord),
    ("oversize save keeps the prior baseline and oversized records are refused", Bounded),
    ("pure rename and case-only rename stay below actual growth", Renames),
    ("rename and growth keeps both names and measures only added bytes", RenameAndGrow),
    ("ambiguous hardlink and incomplete-list renames do not manufacture growth", AmbiguousAliases),
};
int failures = 0;
try
{
    foreach (var (name, run) in tests)
        try { run(); Console.WriteLine("PASS: " + name); }
        catch (Exception error) { ++failures; Console.Error.WriteLine("FAIL: " + name + " — " + error.Message); }
}
finally
{
    var location = new DirectoryInfo(sandbox);
    if (location.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
        !location.Name.StartsWith("FolderLens-Space-", StringComparison.Ordinal) ||
        (location.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Unexpected fixture location; no recursive cleanup performed.");
    location.Delete(recursive: true);
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} cases passed.");
return failures == 0 ? 0 : 1;

void RootRows()
{
    string root = NewDirectory("mixed");
    Blob(root, "根文件.bin", 64 * MiB);
    string child = Directory.CreateDirectory(Path.Join(root, "数据")).FullName;
    Blob(child, "内容.bin", 28 * MiB);
    Blob(root, "空.dat", 0);

    var result = Scan(root);
    Assert(result.Rows.Select(x => x.Name).SequenceEqual(["根文件.bin", "数据", "空.dat"]),
        "expected mixed order for 64 MiB file, 28 MiB folder, empty file; got " +
        string.Join(", ", result.Rows.Select(x => x.Name)));
    var top = result.Rows[0];
    Assert(top.Bytes == 67_108_864 && top.Identity.HasValue &&
        !top.CanOpen && !top.IsDirectory, "root file has exact size and verified identity but is not a directory");
    Assert(result.Rows[1].Bytes == 29_360_128 && result.Rows[1].CanOpen &&
        result.Rows[1].IsDirectory, "child folder retains exact size and safe open");
    Assert(result.Rows[2].Bytes == 0, "empty normal file has a known zero size");
    Assert(result.RootIdentity.HasValue && result.RootPath is not null, "root identity must remain available");
}

void RevalidateRootFile()
{
    string root = NewDirectory("revalidate-file");
    Blob(root, "race.bin", 64 * MiB);
    var observation = Scan(root).Rows.Single();
    using var rootHandle = LocalDirectory.OpenPath(root, list: false, CancellationToken.None, out var issue);
    Assert(rootHandle is not null && issue == ScanIssue.None, "could not open fixture parent");
    Assert(FolderScanner.RevalidateRootFile(rootHandle!, observation) == observation, "unchanged file must retain its verified size");
    File.Move(Path.Join(root, "race.bin"), Path.Join(sandbox, "saved-file-identity"));
    Blob(root, "race.bin", 1);
    var stale = FolderScanner.RevalidateRootFile(rootHandle!, observation);
    Assert(stale.Bytes is null && stale.Identity is null && !stale.CanOpen &&
        (stale.Issues & (ScanIssue.Changed | ScanIssue.IdentityUnavailable)) != 0,
        "stale 64 MiB measurement must be unknown after its name points to a new file");
}

void Changes()
{
    string root = NewDirectory("changes");
    string child = Directory.CreateDirectory(Path.Join(root, "子目录")).FullName;
    Blob(root, "增长.bin", 64 * MiB);
    Blob(root, "稍后移除.bin", 3 * MiB);
    Blob(root, "缩小.bin", 60 * MiB);
    Blob(root, "保持不变.bin", MiB);
    Blob(child, "深层.bin", 28 * MiB);
    string baseline = Path.Join(sandbox, "changes-store", "baseline");
    var firstStore = Store(baseline);
    var first = Scan(root);
    Assert(Compare(firstStore, first).Rows.Count == 0 && !Directory.Exists(Path.GetDirectoryName(baseline)),
        "read/scan must not write an unrequested baseline");
    var saveStarted = DateTimeOffset.Now;
    Save(firstStore, first);
    var saveEnded = DateTimeOffset.Now;
    Assert(File.Exists(baseline), "explicit save must persist");
    File.SetLastWriteTimeUtc(baseline, DateTime.UtcNow.AddDays(-1));

    Blob(root, "增长.bin", 88 * MiB);
    Blob(root, "缩小.bin", 19 * MiB);
    Blob(child, "深层.bin", 52 * MiB);
    File.Delete(Path.Join(root, "稍后移除.bin"));
    Blob(root, "本次新增.bin", 5 * MiB);

    ReopenInAnotherProcess(baseline, root);
    var reopened = Store(baseline);
    var current = Scan(root);
    var (message, rows) = Compare(reopened, current);
    CheckChange(rows, "增长.bin", "文件", 67_108_864, 92_274_688, 25_165_824, "增长");
    CheckChange(rows, "子目录", "文件夹", 29_360_128, 54_525_952, 25_165_824, "增长");
    CheckChange(rows, "本次新增.bin", "文件", 0, 5_242_880, 5_242_880, "新增");
    CheckChange(rows, "稍后移除.bin", "文件", 3_145_728, 0, -3_145_728, "不在清单");
    CheckChange(rows, "缩小.bin", "文件", 62_914_560, 19_922_944, -42_991_616, "减少");
    Assert(rows.Select(x => x.Delta).SequenceEqual([25_165_824m, 25_165_824m, 5_242_880m, -42_991_616m, -3_145_728m]),
        "all known increases must come before even larger decreases, sorted by byte magnitude within each group");
    AssertSavedAt(message, saveStarted, saveEnded);
    saveStarted = DateTimeOffset.Now;
    Save(reopened, current);
    saveEnded = DateTimeOffset.Now;
    var unchanged = Compare(Store(baseline), Scan(root));
    Assert(unchanged.Rows.Count == 0, "explicit save should replace the single baseline");
    AssertSavedAt(unchanged.Message, saveStarted, saveEnded);
    Assert(Directory.EnumerateFiles(Path.GetDirectoryName(baseline)!).Count() == 1, "save must not leave extra baseline copies");
}

void TrySaveNew()
{
    string root = NewDirectory("new-only");
    string baseline = Path.Join(sandbox, "new-only-store", "baseline");
    Blob(root, "data.bin", MiB);
    var first = Scan(root);
    var store = Store(baseline);
    Assert(store.TrySaveNew(first, CancellationToken.None), "first explicit record should commit without replacement");
    var recorded = File.ReadAllBytes(baseline);

    Blob(root, "data.bin", 2 * MiB);
    var second = Scan(root);
    Assert(!store.TrySaveNew(second, CancellationToken.None), "second create must ask for replacement");
    Assert(File.ReadAllBytes(baseline).SequenceEqual(recorded), "declined overwrite must preserve previous bytes");
    CheckChange(Compare(store, second).Rows, "data.bin", "文件", 1_048_576, 2_097_152, 1_048_576, "增长");

    string racePath = Path.Join(sandbox, "race-store", "baseline");
    using var go = new Barrier(2);
    Task<bool> Race(ScanResult value) => Task.Run(() =>
    {
        if (!go.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("concurrent creation fixture");
        return Store(racePath).TrySaveNew(value, CancellationToken.None);
    });
    var winners = Task.WhenAll(Race(first), Race(second)).GetAwaiter().GetResult();
    Assert(winners.Count(x => x) == 1 && Directory.EnumerateFiles(Path.GetDirectoryName(racePath)!).Count() == 1,
        "exactly one concurrent create may commit, without leaving a temp file");
    Assert(Compare(Store(racePath), winners[0] ? first : second).Rows.Count == 0,
        "loser must never replace the winning snapshot");
}

void Denied()
{
    string root = NewDirectory("denied");
    string child = Directory.CreateDirectory(Path.Join(root, "受限目录")).FullName;
    string leaf = Directory.CreateDirectory(Path.Join(child, "私有")).FullName;
    Blob(root, "可比.bin", 2 * MiB);
    Blob(child, "可见.bin", 3 * MiB);
    Blob(leaf, "不可见.bin", 4 * MiB);
    var store = Store(Path.Join(sandbox, "denied-baseline"));
    Save(store, Scan(root));
    Blob(root, "可比.bin", 5 * MiB);

    var info = new DirectoryInfo(leaf);
    DirectorySecurity original = info.GetAccessControl();
    DirectorySecurity denied = info.GetAccessControl();
    using var principal = WindowsIdentity.GetCurrent();
    denied.AddAccessRule(new FileSystemAccessRule(principal.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
    try
    {
        info.SetAccessControl(denied);
        var latest = Scan(root);
        var partial = latest.Rows.Single(x => x.Name == "受限目录");
        Assert(partial.Bytes == 3_145_728 && (partial.Issues & ScanIssue.AccessDenied) != 0,
            "ACL fixture must really hide its subtree and produce a lower bound");
        var (_, rows) = Compare(store, latest);
        CheckChange(rows, "可比.bin", "文件", 2_097_152, 5_242_880, 3_145_728, "增长");
        CheckChange(rows, "受限目录", "文件夹", 7_340_032, null, null, "未知");
    }
    finally
    {
        var restore = info.GetAccessControl();
        restore.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        info.SetAccessControl(restore);
    }
}

void PartialRoot()
{
    string root = NewDirectory("partial-root");
    Blob(root, "仍可比.bin", 2 * MiB);
    Blob(root, "前次看见.bin", 3 * MiB);
    var store = Store(Path.Join(sandbox, "partial-baseline"));
    Save(store, Scan(root));
    Blob(root, "仍可比.bin", 5 * MiB);
    File.Delete(Path.Join(root, "前次看见.bin"));
    Blob(root, "现在看见.bin", 4 * MiB);
    var after = Scan(root) with { Failure = "Synthetic partial root enumeration" };
    var (_, rows) = Compare(store, after);
    CheckChange(rows, "仍可比.bin", "文件", 2_097_152, 5_242_880, 3_145_728, "增长");
    CheckChange(rows, "前次看见.bin", "文件", 3_145_728, null, null, "未知");
    CheckChange(rows, "现在看见.bin", "文件", 0, 4_194_304, 4_194_304, "新增");

    Save(store, after);
    Blob(root, "下次看见.bin", MiB);
    var (_, fromPartial) = Compare(store, Scan(root));
    CheckChange(fromPartial, "下次看见.bin", "文件", null, 1_048_576, null, "未知");
}

void Replacements()
{
    string root = NewDirectory("replacements");
    Blob(root, "同名.bin", 2 * MiB);
    Blob(root, "变类", 4 * MiB);
    var store = Store(Path.Join(sandbox, "replacements-baseline"));
    Save(store, Scan(root));

    File.Move(Path.Join(root, "同名.bin"), Path.Join(sandbox, "retained-id"));
    Blob(root, "同名.bin", 3 * MiB);
    File.Move(Path.Join(root, "变类"), Path.Join(sandbox, "retained-kind-id"));
    var newChild = Directory.CreateDirectory(Path.Join(root, "变类")).FullName;
    Blob(newChild, "new.bin", 7 * MiB);
    var (_, rows) = Compare(store, Scan(root));
    CheckChange(rows, "同名.bin", "文件", 2_097_152, 3_145_728, null, "替换");
    CheckChange(rows, "变类", "文件夹", 4_194_304, 7_340_032, null, "替换");
}

void OtherRoot()
{
    string first = NewDirectory("other-first");
    Blob(first, "PRIVATE-name-do-not-reveal", MiB);
    var store = Store(Path.Join(sandbox, "other-root-baseline"));
    var snapshot = Scan(first);
    Save(store, snapshot);
    var different = NewDirectory("other-second");
    AssertEmpty(Compare(store, Scan(different)), "不匹配");
    Directory.Move(first, Path.Join(sandbox, "old-root-reserved"));
    Directory.CreateDirectory(first);
    AssertEmpty(Compare(store, Scan(first)), "不匹配");
}

void Invalid()
{
    string root = NewDirectory("invalid-root");
    Blob(root, "valid.bin", MiB);
    string baseline = Path.Join(sandbox, "invalid-baseline");
    var store = Store(baseline);
    var snapshot = Scan(root);
    AssertEmpty(Compare(store, snapshot), "未保存");
    Save(store, snapshot);
    var original = File.ReadAllBytes(baseline);
    Blob(root, "valid.bin", 2 * MiB);
    var newer = Scan(root);
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    ExpectCancelled(() => Save(store, newer, cancel.Token));
    ExpectCancelled(() => Compare(store, newer, cancel.Token));
    Assert(File.ReadAllBytes(baseline).SequenceEqual(original), "cancelled save must preserve existing baseline");
    var damaged = original.ToArray();
    damaged[damaged.Length / 2] ^= 1;
    File.WriteAllBytes(baseline, damaged);
    AssertEmpty(Compare(store, newer), "损坏");
}

void LegacyRecord()
{
    string root = NewDirectory("v2");
    Blob(root,"旧文件 → 样本.bin",35);
    var snapshot=Scan(root); var row=snapshot.Rows.Single(); var path=Path.Join(sandbox,"legacy-baseline");
    void WriteV2(string rootText)
    {
        using var payload=new MemoryStream();
        using(var writer=new BinaryWriter(payload,System.Text.Encoding.UTF8,true))
        {
            void Text(string value) { writer.Write(value.Length);writer.Write(MemoryMarshal.AsBytes(value.AsSpan())); }
            void Id(DirectoryIdentity id) { writer.Write(id.VolumeSerial); writer.Write(id.File.Low);writer.Write(id.File.High); }
            writer.Write(0x42534C46u); writer.Write(2u); Text(rootText); Id(snapshot.RootIdentity!.Value);
            writer.Write(DateTimeOffset.UtcNow.UtcTicks); writer.Write(true); writer.Write(1);
            Text(row.Name);writer.Write(false);writer.Write(true);writer.Write(35m);writer.Write(true);Id(row.Identity!.Value);
        }
        var bytes=payload.ToArray();
        File.WriteAllBytes(path,[.. bytes,.. System.Security.Cryptography.SHA256.HashData(bytes)]);
    }
    WriteV2(root);
    string renamed="新 → 名.bin";
    File.Move(Path.Join(root,row.Name),Path.Join(root,renamed));
    Blob(root,renamed,41);
    var compared=Store(path).Compare(Scan(root));
    var change=compared.Rows.Single();
    Assert(compared.State=="ready" && change.State=="已更名 · 增长" && change.EntryName==renamed &&
        change.Before==35 && change.After==41 && change.Delta==6, "old exact bytes and actual current rename target must survive");
    WriteV2(Path.Join(root,"..",Path.GetFileName(root)));
    var invalid=Store(path).Compare(Scan(root));
    Assert(invalid.State=="unavailable" && invalid.Baseline==null && invalid.Rows.Count==0,
        "a stored noncanonical path must never be offered for scanning");
}

void Bounded()
{
    string root = NewDirectory("bounded");
    Blob(root, "valid.bin", MiB);
    string baseline = Path.Join(sandbox, "bounded-store", "baseline");
    var store = Store(baseline);
    var snapshot = Scan(root);
    Save(store, snapshot);
    var original = File.ReadAllBytes(baseline);
    var shape = snapshot.Rows.Single();
    var oversized = snapshot with
    {
        Rows = Enumerable.Range(0, 66_000)
            .Select(i => shape with { Name = new string('长', 250) + i.ToString("D5") }).ToArray()
    };
    try
    {
        Save(store, oversized);
        throw new InvalidOperationException("oversized scan was saved");
    }
    catch (IOException ex) { Assert(ex.Message.Contains("32 MiB"), "expected stored record size limit"); }

    Assert(File.ReadAllBytes(baseline).SequenceEqual(original) &&
        Directory.EnumerateFiles(Path.GetDirectoryName(baseline)!).Count() == 1,
        "failed explicit save must preserve the existing baseline and leave no temporary file");

    Blob(Path.GetDirectoryName(baseline)!, Path.GetFileName(baseline), 33 * MiB);
    AssertEmpty(Compare(store, snapshot), "损坏");
}

void Renames()
{
    string root = NewDirectory("renames");
    Blob(root, "A.bin", 8 * MiB);
    Blob(root, "B.bin", MiB);
    Blob(root, "case.bin", 4 * MiB);
    var store = Store(Path.Join(sandbox, "renamed-baseline"));
    Save(store, Scan(root));

    File.Move(Path.Join(root, "A.bin"), Path.Join(root, "Z.bin"));
    File.Move(Path.Join(root, "case.bin"), Path.Join(root, "case-temporary.bin"));
    File.Move(Path.Join(root, "case-temporary.bin"), Path.Join(root, "CASE.BIN"));
    Blob(root, "B.bin", 2 * MiB);

    var (_, rows) = Compare(store, Scan(root));
    Assert(rows.Count == 3 && rows[0].Name == "B.bin" && rows[0].Delta == 1_048_576, "pure renames must not outrank the real 1 MiB increase");
    CheckChange(rows, "A.bin → Z.bin", "文件", 8_388_608, 8_388_608, 0, "已更名");
    CheckChange(rows, "case.bin → CASE.BIN", "文件", 4_194_304, 4_194_304, 0, "已更名");
}

void RenameAndGrow()
{
    string root = NewDirectory("rename-grow");
    string earlier = Directory.CreateDirectory(Path.Join(root, "旧项目")).FullName;
    Blob(earlier, "data.bin", 8 * MiB);
    var store = Store(Path.Join(sandbox, "rename-grow-baseline"));
    Save(store, Scan(root));
    string later = Path.Join(root, "新项目");
    Directory.Move(earlier, later);
    Blob(later, "data.bin", 10 * MiB);
    var (_, rows) = Compare(store, Scan(root));
    Assert(rows.Count == 1, "renamed folder must produce a single row");
    CheckChange(rows, "旧项目 → 新项目", "文件夹", 8_388_608, 10_485_760, 2_097_152, "已更名");
}

void AmbiguousAliases()
{
    string root = NewDirectory("aliases");
    Blob(root, "base.bin", 8 * MiB);
    if (!FixtureNative.CreateHardLinkW(Path.Join(root, "second.bin"), Path.Join(root, "base.bin"), 0))
        throw new InvalidOperationException("cannot create hardlink fixture: " + Marshal.GetLastPInvokeError());
    Blob(root, "hidden-before.bin", 4 * MiB);
    var store = Store(Path.Join(sandbox, "aliases-baseline"));
    var before = Scan(root);
    Assert(before.Rows.Single(x => x.Name == "base.bin").Identity is { } id &&
        before.Rows.Single(x => x.Name == "second.bin").Identity == id, "fixture must have multiple verified names per ID");
    Save(store, before);

    File.Move(Path.Join(root, "base.bin"), Path.Join(root, "alias-renamed.bin"));
    File.Move(Path.Join(root, "hidden-before.bin"), Path.Join(root, "hidden-after.bin"));
    var after = Scan(root);
    var (_, complete) = Compare(store, after);
    Assert(complete.Count == 3 && complete.All(row => row.Delta is null or 0), "ambiguous aliases must not be merged into a proven rename or given a numerical delta");
    CheckChange(complete, "base.bin", "文件", 8_388_608, null, null, "未知");
    CheckChange(complete, "alias-renamed.bin", "文件", null, 8_388_608, null, "未知");

    var (_, partial) = Compare(store, after with { Failure = "Synthetic incomplete listing" });
    CheckChange(partial, "hidden-before.bin", "文件", 4_194_304, null, null, "未知");
    CheckChange(partial, "hidden-after.bin", "文件", null, 4_194_304, null, "未知");
}

string NewDirectory(string name) => Directory.CreateDirectory(Path.Join(sandbox, name)).FullName;

static void Blob(string path, string name, long length)
{
    using var file = File.Open(Path.Join(path, name), FileMode.OpenOrCreate, FileAccess.Write);
    file.SetLength(length);
}

static ScanResult Scan(string path)
{
    var result = FolderScanner.Scan(path, CancellationToken.None, null);
    Assert(result.Failure is null, "test setup requires a complete root listing: " + result.Failure);
    return result;
}

static void Assert(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
}

static ScanBaselineStore Store(string path) => new(path);

static void Save(ScanBaselineStore store, ScanResult scan, CancellationToken token = default) => store.Save(scan, token);

static ScanComparisonResult Compare(ScanBaselineStore store, ScanResult scan, CancellationToken token = default) =>
    store.Compare(scan, token);

static void CheckChange(IReadOnlyList<ScanChange> rows, string name, string kind,
    decimal? before, decimal? after, decimal? delta, string state)
{
    var row = rows.SingleOrDefault(x => x.Name == name)
        ?? throw new InvalidOperationException("missing comparison for " + name);
    Assert(row.Kind == kind && row.Before == before && row.After == after && row.Delta == delta &&
        row.State.Contains(state, StringComparison.Ordinal), "unexpected comparison: " + row);
}

static void AssertSavedAt(string message, DateTimeOffset started, DateTimeOffset ended)
{
    string Stamp(DateTimeOffset date) => date.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture) + " 保存";
    Assert(message.Contains(Stamp(started), StringComparison.Ordinal) || message.Contains(Stamp(ended), StringComparison.Ordinal),
        "comparison should say when the baseline was saved in local time: " + message);
}

static void AssertEmpty(ScanComparisonResult result, string state) =>
    Assert(result.Rows.Count == 0 && result.Message.Contains(state, StringComparison.Ordinal) &&
        !result.Message.Contains("PRIVATE", StringComparison.Ordinal), "unexpected comparison status or leaked names: " + result.Message);

static void ReopenInAnotherProcess(string baseline, string root)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        CreateNoWindow = true
    };
    if (string.Equals(Path.GetFileNameWithoutExtension(info.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        info.ArgumentList.Add(typeof(FolderScanner).Assembly.Location);
    info.ArgumentList.Add("--reopen");
    info.ArgumentList.Add(baseline);
    info.ArgumentList.Add(root);
    using var child = Process.Start(info)!;
    if (!child.WaitForExit(15_000))
    {
        child.Kill();
        child.WaitForExit();
        throw new InvalidOperationException("new process did not read the baseline before the deadline");
    }
    Assert(child.ExitCode == 0, "new process could not independently recover the baseline");
}

static void ExpectCancelled(Action action)
{
    try { action(); }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("expected operation cancellation");
}

internal static class FixtureNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateHardLinkW(string name, string existing, nint attributes);
}
