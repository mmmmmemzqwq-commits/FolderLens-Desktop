using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using FolderLens;

SoftwareCaches.Verify();
string home = Directory.CreateTempSubdirectory("FolderLens-TierRecovery-").FullName;
string? fixtureLink = null;
try
{
    var temp = Directory.CreateDirectory(Path.Join(home, "Temp")).FullName;
    bool? browser = false;
    int browserStartsAtProbe = 0, probeCalls = 0;
    var preview = new TempPreviewService(home, temp,
        browserRunning: _ => browserStartsAtProbe > 0 && ++probeCalls >= browserStartsAtProbe ? true : browser);
    var first = new TempRecoveryService(preview);
    string nestedA = FileAt("Temp", "nested", "deep", "old.log");
    string nestedB = FileAt("Temp", "nested", "deep", "sibling.tmp");
    string nestedC = FileAt("Temp", "nested", "deep", "restart-guard.tmp");
    Check(first.Stage(Find("old.log")).Success && first.Stage(Find("sibling.tmp")).Success &&
        first.Stage(Find("restart-guard.tmp")).Success, "nested files were not staged");
    Check(!File.Exists(nestedA) && !File.Exists(nestedB), "staging left an original payload");

    // Original service disposed by process/window; reopen the on-disk records without a scan.
    var reopened = new TempRecoveryService(preview);
    var listed = reopened.List();
    Check(listed.Failure is null && listed.Items.Count == 3 &&
        listed.Items.All(i => i.Rule == TempSourceRule.UserTemp && i.RelativePath is not null), "v2 records did not survive reopen");
    File.WriteAllText(nestedA, "do not overwrite this");
    var old = GetCopy(reopened, "old.log");
    Check(!reopened.Restore(old).Success && File.ReadAllText(nestedA) == "do not overwrite this", "same-name restoration overwrote a file");
    File.Delete(nestedA);
    Directory.Delete(Path.GetDirectoryName(nestedA)!);
    Directory.Delete(Path.Join(temp, "nested"));
    var restoredA = reopened.Restore(old);
    var restoredB = reopened.Restore(GetCopy(reopened, "sibling.tmp"));
    Check(restoredA.Success && restoredB.Success &&
        File.ReadAllText(nestedA) == "old.log" && File.ReadAllText(nestedB) == "sibling.tmp",
        "missing parent was not safely recreated for staged siblings: " + restoredA.Detail + " / " + restoredB.Detail);
    var afterRestart = new TempRecoveryService(preview);
    Check(!afterRestart.Restore(GetCopy(afterRestart, "restart-guard.tmp")).Success && !File.Exists(nestedC),
        "a reopened window guessed a replaced parent ID");
    Check(reopened.Restore(GetCopy(reopened, "restart-guard.tmp")).Success && File.Exists(nestedC),
        "the window that recreated the parent lost its own ID witness");
    Check(reopened.List().Items.Count == 0, "restored records still appear as live staged data");

    string replace = FileAt("Temp", "replacement-fixture", "original.tmp");
    Check(first.Stage(Find("original.tmp")).Success, "replacement fixture not staged");
    string originalParent = Path.GetDirectoryName(replace)!;
    string moved = Path.Join(temp, "retained-original-id");
    Directory.Move(originalParent, moved);
    Directory.CreateDirectory(originalParent);
    var target = GetCopy(reopened, "original.tmp");
    Check(!reopened.Restore(target).Success && !File.Exists(replace), "new same-path parent was accepted");
    Directory.Delete(originalParent);

    string outside = Directory.CreateDirectory(Path.Join(home, "outside")).FullName;
    using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"""/d /c mklink /J "{originalParent}" "{outside}" """)
        { UseShellExecute = false, CreateNoWindow = true }))
    {
        p!.WaitForExit();
        Check(p.ExitCode == 0, "could not create junction fixture");
    }
    fixtureLink = originalParent;
    Check(!reopened.Restore(target).Success && !File.Exists(Path.Join(outside, "original.tmp")), "junction redirected restoration");
    Directory.Delete(fixtureLink);
    fixtureLink = null;
    Directory.Move(moved, originalParent);
    Check(reopened.Restore(target).Success && File.ReadAllText(replace) == "original.tmp", "record was lost after a rejected restoration");

    string cache = FileAt("Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data", "f_000002");
    var cacheRow = Find("f_000002");
    Check(cacheRow.Witness?.Rule == TempSourceRule.ChromeCache, "browser rule not selected");
    browser = true;
    Check(!first.Stage(cacheRow).Success && File.Exists(cache), "running browser was not checked when staging");
    browser = null;
    Check(!first.Stage(cacheRow).Success && File.Exists(cache), "unverified browser fell back to writable");
    browser = false;
    browserStartsAtProbe = 2;
    Check(!first.Stage(cacheRow).Success && probeCalls == 2 && File.Exists(cache) && first.List().Items.Count == 0,
        "browser running at the commit-time recheck acquired a staged payload");
    browserStartsAtProbe = 0;
    var stagedBrowser = first.Stage(cacheRow);
    Check(stagedBrowser.Success, "closed browser could not be staged: " + stagedBrowser.Detail);
    var last = GetCopy(reopened, "f_000002");
    Check(last.Rule == TempSourceRule.ChromeCache && last.OriginalPath == cache && !File.Exists(cache), "browser origin lost during staging");

    string stored = Path.Join(home, PreviewStorage.AppFolder, "Recovery-v1", last.Key);
    string manifest = Path.Join(stored, "record.v2.bin");
    string payload = Path.Join(stored, "payload.bin");
    byte[] authentic = File.ReadAllBytes(manifest), damage = authentic.ToArray();
    damage[5] ^= 1;
    File.WriteAllBytes(manifest, damage);
    Check(!reopened.Restore(last).Success && reopened.List().Items.Count == 0 && File.Exists(payload), "changed manifest authorized a move");
    File.WriteAllBytes(manifest, authentic);

    last = GetCopy(reopened, "f_000002");
    Check(reopened.PurgeBatch([last, last]).Items.All(x => x.Status == TempPurgeStatus.Skipped) && File.Exists(payload),
        "duplicate purge selection was not rejected");
    var report = reopened.PurgeBatch([last]);
    Check(report.Items.Single().Status == TempPurgeStatus.Deleted && !File.Exists(payload) &&
        report.SelectedBytes == "f_000002".Length && report.FreeBeforeBytes is not null && report.FreeAfterBytes is not null,
        "purge did not verify data removal and independently sample space");
    Check(reopened.List().Items.Count == 0, "purged v2 record still appears");

    string nestedCache = FileAt("Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data", "gone", "nested-cache");
    Check(first.Stage(Find("nested-cache")).Success, "nested browser cache not staged");
    var browserCopy = GetCopy(reopened, "nested-cache");
    string missingCacheParent = Path.GetDirectoryName(nestedCache)!;
    Directory.Delete(missingCacheParent);
    probeCalls = 0;
    browserStartsAtProbe = 2; // Start between initial restore validation and the first directory write.
    var blockedRestore = reopened.Restore(browserCopy);
    Check(!blockedRestore.Success && probeCalls == 2 && !Directory.Exists(missingCacheParent) &&
        GetCopy(reopened, "nested-cache") == browserCopy, "running browser was detected after writing to the cache tree");
    probeCalls = 0;
    browserStartsAtProbe = 3; // Start after one valid directory write, before moving the payload.
    var partialRestore = reopened.Restore(browserCopy);
    Check(!partialRestore.Success && probeCalls == 3 && Directory.Exists(missingCacheParent) &&
        !File.Exists(nestedCache) && partialRestore.Detail.Contains("已重建 1 个父目录", StringComparison.Ordinal),
        "partial directory recreation was not reported or moved a browser file");
    browserStartsAtProbe = 0;
    Check(reopened.Restore(browserCopy).Success && File.ReadAllText(nestedCache) == "nested-cache",
        "closed browser could not restore nested data with a verified missing parent");

    string profileFile = FileAt("Microsoft", "Edge", "User Data", "Profile 27", "Code Cache", "original-cache");
    string originalCache = Path.GetDirectoryName(profileFile)!;
    string originalProfile = Path.GetDirectoryName(originalCache)!;
    string retainedProfile = Path.Join(Path.GetDirectoryName(originalProfile)!, "outside-profile-name");
    string retainedCache = Path.Join(retainedProfile, "Code Cache");
    var profileRow = Find("original-cache");
    Check(profileRow.Witness is { ChromiumProfileIdentity: not null, Rule: TempSourceRule.EdgeCache },
        "additional Edge profile did not carry identity");
    ReplaceProfileKeepingCache();
    Check(!first.Stage(profileRow).Success && File.ReadAllText(profileFile) == "original-cache",
        "preserving the cache-root and file IDs did not prove the original browser profile");
    RecoverOriginalProfile();
    Check(first.Stage(profileRow).Success && !File.Exists(profileFile), "original Edge profile no longer restores action authority");
    var profileRecovery = new TempRecoveryService(preview);
    var savedProfile = GetCopy(profileRecovery, "original-cache");
    Check(savedProfile.OriginalPath == profileFile, "reopened Chromium manifest lost the original profile path");
    ReplaceProfileKeepingCache();
    Check(!profileRecovery.Restore(savedProfile).Success && !File.Exists(profileFile) &&
        GetCopy(profileRecovery, "original-cache") == savedProfile, "reopened manifest failed to guard the replaced profile");
    RecoverOriginalProfile();
    Check(profileRecovery.Restore(savedProfile).Success && File.ReadAllText(profileFile) == "original-cache",
        "restoring into the verified original Profile 27 failed");

    string oldDefault = FileAt("Google", "Chrome", "User Data", "Default", "GPUCache", "legacy-default");
    Check(first.Stage(Find("legacy-default")).Success, "Default compatibility fixture could not be staged");
    var upgraded = GetCopy(reopened, "legacy-default");
    string storeRoot = Path.Join(home, PreviewStorage.AppFolder, "Recovery-v1");
    string upgradedEntry = Path.Join(storeRoot, upgraded.Key), upgradedManifest = Path.Join(upgradedEntry, "record.v2.bin");
    byte[] newFormat = File.ReadAllBytes(upgradedManifest);
    // Recreate the established v2 fixture format with the actual anchored payload:
    // the profile ID is the only extra field in Chromium v3, after the three existing IDs.
    const int offset = 4 + 4 + 16 + 1 + 1 + 3 * 24;
    Check(BinaryPrimitives.ReadUInt32LittleEndian(newFormat.AsSpan(4)) == 3, "new manifest did not persist the Chromium profile");
    byte[] oldFormat = [.. newFormat[..offset], .. newFormat[(offset + 24)..]];
    BinaryPrimitives.WriteUInt32LittleEndian(oldFormat.AsSpan(4), 2);
    File.WriteAllBytes(upgradedManifest, oldFormat);
    Directory.Move(upgradedEntry, Path.Join(storeRoot, "r2-" + Convert.ToHexString(SHA256.HashData(oldFormat))));
    var oldCopy = GetCopy(new TempRecoveryService(preview), "legacy-default");
    Check(reopened.Restore(oldCopy).Success && File.ReadAllText(oldDefault) == "legacy-default",
        "v2 Default recovery record no longer restores");
    Console.WriteLine("PASS: exact Chromium profile ID at stage and restore; known-cache substitution rejected; v2 Default compatibility.");

    // An old v2 Temp manifest could contain a personal double suffix the
    // current scan deliberately excludes. Do not strand the staged copy.
    string futureLegacyTemp = FileAt("Temp", "photo.tmp.bak");
    Check(first.Stage(Find("photo.tmp.bak")).Success, "could not stage manifest fixture");
    var stagedTemp = GetCopy(reopened, "photo.tmp.bak");
    string stagedFolder = Path.Join(storeRoot, stagedTemp.Key);
    string stagedManifest = Path.Join(stagedFolder, "record.v2.bin");
    byte[] stagedBytes = File.ReadAllBytes(stagedManifest);
    int storedName = stagedBytes.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes("photo.tmp.bak"));
    Check(storedName >= 0, "manifest fixture leaf missing");
    System.Text.Encoding.Unicode.GetBytes("photo.jpg.bak").CopyTo(stagedBytes.AsSpan(storedName));
    File.WriteAllBytes(stagedManifest, stagedBytes);
    Directory.Move(stagedFolder, Path.Join(storeRoot, "r2-" + Convert.ToHexString(SHA256.HashData(stagedBytes))));
    var historic = GetCopy(reopened, "photo.jpg.bak");
    string restoredPhoto = Path.Join(temp, historic.Name);
    Check(reopened.Restore(historic).Success && File.ReadAllText(restoredPhoto) == "photo.tmp.bak" &&
        !File.Exists(futureLegacyTemp) && preview.ScanTiered(0, default).Items.All(row => row.FullPath != restoredPhoto),
        "historical archive remains recoverable without re-authorizing newly protected personal names");
    Console.WriteLine("PASS: historical Temp restore still works; newly protected personal names are not eligible for another stage.");

    string legacyFile = FileAt("Temp", "legacy.tmp");
    var legacyRow = preview.Scan(default).Items.Single(x => x.Name == "legacy.tmp");
    Check(legacyRow.Witness is null && first.Stage(legacyRow).Success && !File.Exists(legacyFile),
        "legacy direct path no longer uses its original recovery record");
    string crashFile = FileAt("CrashDumps", "old-crash.dmp");
    Check(first.Stage(Find("old-crash.dmp")).Success && !File.Exists(crashFile), "crash dump was not staged");
    var mixed = reopened.List().Items;
    Check(mixed.Count == 2 && mixed.Any(x => x.Key.StartsWith("r-", StringComparison.Ordinal)) &&
        mixed.Any(x => x.Rule == TempSourceRule.CrashDumps), "legacy and classified manifests could not coexist");
    Check(reopened.PurgeBatch(mixed).Items.All(x => x.Status == TempPurgeStatus.Deleted),
        "mixed legacy and classified purge did not preserve its proof and measurement contract");
    Console.WriteLine($"tier recovery passed; selected {report.SelectedBytes} bytes, observed net {report.FreeAfterBytes - report.FreeBeforeBytes} bytes.");

    string FileAt(params string[] parts)
    {
        string path = Path.Join(home, Path.Join(parts));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, parts[^1]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        return path;
    }

    TempPreviewRow Find(string name)
    {
        var scan = preview.ScanTiered(7, default);
        return scan.Items.SingleOrDefault(x => x.Name == name) ?? throw new Exception("missing candidate " + name + ": " + scan.Failure);
    }

    void ReplaceProfileKeepingCache()
    {
        Directory.Move(originalProfile, retainedProfile);
        Directory.CreateDirectory(originalProfile);
        Directory.Move(retainedCache, originalCache);
    }

    void RecoverOriginalProfile()
    {
        Directory.Move(originalCache, retainedCache);
        Directory.Delete(originalProfile);
        Directory.Move(retainedProfile, originalProfile);
    }
}
finally
{
    if (fixtureLink is not null && Directory.Exists(fixtureLink)) Directory.Delete(fixtureLink);
    if (Path.GetFileName(home).StartsWith("FolderLens-TierRecovery-", StringComparison.Ordinal))
        Directory.Delete(home, recursive: true);
}

static TempRecoveryItem GetCopy(TempRecoveryService recovery, string name)
{
    var list = recovery.List();
    return list.Items.SingleOrDefault(x => x.Name == name) ?? throw new Exception("missing staged copy " + name + ": " + list.Failure);
}

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}
