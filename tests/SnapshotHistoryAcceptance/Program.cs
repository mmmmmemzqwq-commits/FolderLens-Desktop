using System.Diagnostics;
using System.Runtime.InteropServices;
using FolderLens;

string box = Directory.CreateTempSubdirectory("FolderLens-SnapshotHistory-").FullName;
try
{
    string archiveHome = Path.Join(box, "profile");
    string legacy = Path.Join(archiveHome, "space-baseline.bin");
    string archive = Path.Join(archiveHome, "space-snapshots-v1.bin");
    var store = new ScanBaselineStore(legacy);
    var first = Fixture("A");
    Check(store.ListHistory(first, default).Length == 0 && !Directory.Exists(archiveHome), "list created an unrequested archive");
    store.Save(first);
    byte[] oldBytes = File.ReadAllBytes(legacy);
    var original = store.ListHistory(first, default).Single();
    Check(original.ReadOnly, "valid legacy not listed read-only");
    Throws<InvalidOperationException>(() => store.ObserveHistoryDeletion(first, original.Id, default));

    const decimal start = 9_007_199_254_740_993m;
    var a = WithBytes(first, start);
    int publishes = 0;
    var one = store.SaveHistory(a, default, () => publishes++);
    var two = store.SaveHistory(WithBytes(a, start + 7), default);
    Check(publishes == 1 && one.Id != two.Id && !one.ReadOnly && File.Exists(archive), "explicit append did not publish exactly once");
    Check(oldBytes.SequenceEqual(File.ReadAllBytes(legacy)), "history append edited the legacy baseline");
    var reopened = new ScanBaselineStore(legacy);
    var versions = reopened.ListHistory(a, default);
    Check(versions.Select(x => x.Id).SequenceEqual([two.Id, one.Id, original.Id]), "saved order or read-only selection changed on reopen");
    var latest = WithBytes(a, start + 23);
    Check(reopened.CompareHistory(latest, one.Id, default).Rows.Single().Delta == 23 &&
        reopened.CompareHistory(latest, two.Id, default).Rows.Single().Delta == 16, "time selection lost precise differences");
    var partial = latest with { Rows = [latest.Rows.Single() with { Issues = ScanIssue.AccessDenied }] };
    var result = reopened.CompareHistory(partial, two.Id, default).Rows.Single();
    Check(result.Delta is null && result.AfterLower == start + 23 && result.AfterQuality == "partial", "partial data incorrectly became exact");
    var unknown = latest with { Rows = [latest.Rows.Single() with { Bytes = null, Issues = ScanIssue.Offline }] };
    result = reopened.CompareHistory(unknown, two.Id, default).Rows.Single();
    Check(result.Delta is null && result.After is null && result.AfterQuality == "unknown", "unknown data incorrectly became zero");

    var b = Fixture("B");
    Check(reopened.ListHistory(b, default).Length == 0 && reopened.CompareHistory(b, one.Id, default).Rows.Count == 0,
        "wrong root exposed historic data");
    var newIdentity = latest with { RootIdentity = b.RootIdentity };
    Check(reopened.ListHistory(newIdentity, default).Length == 0, "replaced root retained old history");
    var proof = reopened.ObserveHistoryDeletion(a, one.Id, default);
    Throws<InvalidOperationException>(() => reopened.DeleteHistory(b, proof, default));
    reopened.SaveHistory(a, default);
    Throws<InvalidOperationException>(() => reopened.DeleteHistory(a, proof, default));
    var confirmed = reopened.ObserveHistoryDeletion(a, one.Id, default);
    byte[] before = File.ReadAllBytes(archive);
    Throws<OperationCanceledException>(() => reopened.DeleteHistory(a, confirmed, default, () => throw new OperationCanceledException()));
    Check(before.SequenceEqual(File.ReadAllBytes(archive)), "interrupted commit changed the archive");
    reopened.DeleteHistory(a, confirmed, default);
    Throws<InvalidOperationException>(() => reopened.DeleteHistory(a, confirmed, default));
    Check(reopened.ListHistory(a, default).All(v => v.Id != one.Id) && oldBytes.SequenceEqual(File.ReadAllBytes(legacy)),
        "delete did not remove only the observed version");

    BaselineVersion oldest = reopened.SaveHistory(a, default);
    for (int n = 0; n < 3; n++) reopened.SaveHistory(a, default);
    versions = reopened.ListHistory(a, default);
    Check(versions.Count(v => !v.ReadOnly) == 3 && versions.All(v => v.Id != oldest.Id), "per-path retention did not evict oldest");
    var roots = new[] { b, Fixture("C"), Fixture("D"), Fixture("E") };
    foreach (var root in roots) for (int n = 0; n < 3; n++) reopened.SaveHistory(root, default);
    Check(roots.Sum(root => reopened.ListHistory(root, default).Length) == 12 &&
        reopened.ListHistory(a, default).All(v => v.ReadOnly), "global oldest eviction exceeds twelve");

    string boundHome = Path.Join(box, "bound");
    string bounded = Path.Join(boundHome, "space-snapshots-v1.bin");
    var limited = new ScanBaselineStore(Path.Join(boundHome, "space-baseline.bin"));
    var sampleRow = first.Rows.Single();
    var large = first with { Rows = Enumerable.Range(0, 34_000).Select(i =>
        sampleRow with { Name = i.ToString("D6") + new string('x', 240) }).ToArray() };
    limited.SaveHistory(large, default);
    byte[] baseline = File.ReadAllBytes(bounded);
    Throws<IOException>(() => limited.SaveHistory(large, default));
    Check(baseline.SequenceEqual(File.ReadAllBytes(bounded)), "oversize append changed previous archive");

    byte[] damage = File.ReadAllBytes(archive);
    damage[15] ^= 0x40;
    File.WriteAllBytes(archive, damage);
    Throws<IOException>(() => reopened.SaveHistory(a, default));
    Check(damage.SequenceEqual(File.ReadAllBytes(archive)), "damaged archive was silently replaced");
    Check(!Directory.EnumerateFiles(archiveHome, "*.tmp").Any(), "temporary write survived a rejected transaction");

    string linked = Path.Join(box, "linked");
    using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"""/d /c mklink /J "{linked}" "{archiveHome}" """)
        { UseShellExecute = false, CreateNoWindow = true }))
    {
        p!.WaitForExit();
        Check(p.ExitCode == 0, "could not create junction fixture");
    }
    try
    {
        var unsafeProfile = new ScanBaselineStore(Path.Join(linked, "space-baseline.bin"));
        Throws<IOException>(() => unsafeProfile.ListHistory(a, default));
        Throws<IOException>(() => unsafeProfile.SaveHistory(a, default));
        Throws<IOException>(() => unsafeProfile.Save(a));
        Throws<IOException>(() => unsafeProfile.ObserveExisting(default));
        Check(unsafeProfile.Compare(a).Rows.Count == 0 && oldBytes.SequenceEqual(File.ReadAllBytes(legacy)),
            "legacy compatibility followed a parent link");
        Check(damage.SequenceEqual(File.ReadAllBytes(archive)), "parent junction redirected writes");
    }
    finally { Directory.Delete(linked); }

    string linkedHome = Directory.CreateDirectory(Path.Join(box, "linked-file")).FullName;
    string archiveLink = Path.Join(linkedHome, "space-snapshots-v1.bin");
    Check(CreateHardLink(archiveLink, archive, 0), "could not create archive hard-link fixture");
    string legacyLink = Path.Join(linkedHome, "space-baseline.bin");
    Check(CreateHardLink(legacyLink, legacy, 0), "could not create legacy hard-link fixture");
    var unsafeFile = new ScanBaselineStore(legacyLink);
    Throws<IOException>(() => unsafeFile.ListHistory(a, default));
    Throws<IOException>(() => unsafeFile.SaveHistory(a, default));
    Throws<IOException>(() => unsafeFile.Save(a));
    Throws<IOException>(() => unsafeFile.ObserveExisting(default));
    Check(unsafeFile.Compare(a).Rows.Count == 0 && oldBytes.SequenceEqual(File.ReadAllBytes(legacy)),
        "legacy compatibility followed a hard link");
    Check(damage.SequenceEqual(File.ReadAllBytes(archive)) && damage.SequenceEqual(File.ReadAllBytes(archiveLink)),
        "linked archive or its target was modified");
    Console.WriteLine("snapshot history acceptance passed");
}
finally { Directory.Delete(box, recursive: true); }

ScanResult Fixture(string label)
{
    string root = Directory.CreateDirectory(Path.Join(box, label)).FullName;
    File.WriteAllBytes(Path.Join(root, "sample.bin"), [1, 2, 3]);
    var scan = FolderScanner.Scan(root, default, null);
    Check(scan.Rows.Count == 1 && scan.RootIdentity is not null, "fixture scan was not verified");
    return scan;
}

static ScanResult WithBytes(ScanResult scan, decimal bytes) => scan with { Rows = [scan.Rows.Single() with { Bytes = bytes }] };

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<T>(Action work) where T : Exception
{
    try { work(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool CreateHardLink(string link, string existing, nint reserved);
