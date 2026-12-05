using System.Diagnostics;
using System.Runtime.InteropServices;
using FolderLens;

if (args is ["--fixture-browser-probe", var ready])
{
    File.WriteAllText(ready, "ready");
    Thread.Sleep(TimeSpan.FromSeconds(15));
    return;
}

string sandbox = Directory.CreateTempSubdirectory("FolderLens-TierScan-").FullName;
string? junction = null, protectedFile = null;
var browserJunctions = new List<string>();
string? offlineProfile = null;
try
{
    var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    var clock = new TestClock(now);
    string temp = Directory.CreateDirectory(Path.Join(sandbox, "Temp")).FullName;
    string nested = Directory.CreateDirectory(Path.Join(temp, "one", "two")).FullName;
    string at8 = nested;
    for (int depth = 2; depth < 8; depth++) at8 = Directory.CreateDirectory(Path.Join(at8, "d" + depth)).FullName;
    string at9 = Directory.CreateDirectory(Path.Join(at8, "beyond")).FullName;
    Sample("Temp", "legacy.tmp", 41, 10);
    Sample("Temp\\one\\two", "older.Log", 29, 7);
    Sample("Temp\\one\\two", "three.bak", 23, 3);
    Sample("Temp\\one\\two", "one.temp", 17, 1);
    Sample("Temp\\one\\two", "too-new.tmp", 13, .5);
    Sample("Temp\\one\\two", "not-temp.pdf", 131, 90);
    Sample("Temp\\one\\two", "locked.dmp", 109, 9);
    Sample("Temp\\one\\two", "hardlink.tmp", 101, 9);
    protectedFile = Sample("Temp\\one\\two", "read-only.tmp", 91, 9);
    File.SetAttributes(protectedFile, FileAttributes.ReadOnly);
    Sample(Path.GetRelativePath(sandbox, at8), "depth8.tmp", 31, 9);
    Sample(Path.GetRelativePath(sandbox, at9), "depth9.tmp", 999, 9);

    string external = Directory.CreateDirectory(Path.Join(sandbox, "outside-scope")).FullName;
    Sample("outside-scope", "not-inside.tmp", 901, 10);
    junction = Path.Join(temp, "junction");
    Junction(junction, external);
    Check(CreateHardLink(Path.Join(external, "retained-alias.tmp"), Path.Join(nested, "hardlink.tmp"), 0),
        "hardlink fixture setup failed");

    Sample("CrashDumps", "app.1.dmp", 51, 7);
    Sample("CrashDumps", "app.recent.dmp", 52, 6);
    Sample("CrashDumps", "unrelated.log", 53, 20);
    Sample("CrashDumps\\not-direct", "not-direct.dmp", 54, 20);
    Sample("Microsoft\\Windows\\Explorer", "thumbcache_32.db", 61, 0);
    string lockedThumb = Sample("Microsoft\\Windows\\Explorer", "thumbcache_64.db", 62, 0);
    Sample("Microsoft\\Windows\\Explorer", "other.db", 63, 20);

    const string chrome = "Google\\Chrome\\User Data\\Default";
    Sample(chrome + "\\Cache\\Cache_Data", "http.bin", 71, 10);
    Sample(chrome + "\\Code Cache\\js", "code.bin", 72, 10);
    Sample(chrome + "\\GPUCache", "gpu.bin", 73, 10);
    Sample(chrome + "\\Cache\\Cache_Data", "Cookies-journal", 761, 10);
    Sample(chrome + "\\Cache\\Cache_Data\\Extensions", "not-cache.bin", 762, 10);
    Sample(chrome + "\\Network", "Cookies", 763, 10);
    Sample(chrome + "\\Service Worker\\Cache_Data", "outside.bin", 764, 10);
    Sample("Google\\Chrome\\User Data\\Profile 1\\Cache\\Cache_Data", "other-profile.bin", 765, 10);
    foreach (var name in new[] { "Profile +1", "Profile -1", "Profile １", "Profile 1.0", "Profile 2 extra", "Guest Profile", "System Profile" })
        Sample("Google\\Chrome\\User Data\\" + name + "\\GPUCache", "invalid-profile.bin", 768, 10);
    string chromeProfileLink = Path.Join(sandbox, "Google", "Chrome", "User Data", "Profile 6");
    Junction(chromeProfileLink, external);
    browserJunctions.Add(chromeProfileLink);
    Sample("outside-scope\\GPUCache", "redirected-cache.bin", 1_200, 10);
    const string offlineRelative = "Google\\Chrome\\User Data\\Profile 7";
    Sample(offlineRelative + "\\GPUCache", "offline-cache.bin", 1_300, 10);
    offlineProfile = Path.Join(sandbox, offlineRelative);
    File.SetAttributes(offlineProfile, File.GetAttributes(offlineProfile) | FileAttributes.Offline);
    Check((File.GetAttributes(offlineProfile) & FileAttributes.Offline) != 0, "offline profile fixture attribute was not set");
    const string edge = "Microsoft\\Edge\\User Data\\Default\\Cache\\Cache_Data";
    Sample(edge, "edge.bin", 81, 10);
    const string edgeContainer = "Microsoft\\Edge\\User Data";
    Sample(edgeContainer + "\\Profile 0\\Code Cache\\js", "edge-profile0.bin", 83, 10);
    Sample(edgeContainer + "\\Profile 99999999999999999999999999999\\GPUCache", "edge-large-profile.bin", 87, 10);
    Sample(edgeContainer + "\\Profile 0\\Code Cache\\Session Storage", "edge-not-cache.bin", 1777, 10);
    Sample(edgeContainer + "\\Profile 0\\Code Cache", "Local State.backup", 1778, 10);
    Sample(edgeContainer + "\\Profile 0\\Cache", "not-cache-root.bin", 1779, 10);
    string edgeCacheLink = Path.Join(sandbox, edgeContainer, "Profile 8", "GPUCache");
    Directory.CreateDirectory(Path.GetDirectoryName(edgeCacheLink)!);
    Junction(edgeCacheLink, Path.Join(external, "GPUCache"));
    browserJunctions.Add(edgeCacheLink);
    const string firefox = "Mozilla\\Firefox\\Profiles";
    Sample(firefox + "\\abcd1234.default-release\\cache2\\entries", "fx.bin", 91, 10);
    Sample(firefox + "\\abcd1234.default-release\\cache2", "index", 92, 10);
    Sample(firefox + "\\abcd1234.personal\\cache2\\entries", "ignored-fx.bin", 93, 10);
    const string browserTrap = "Mozilla\\Firefox\\Profiles\\aaaa0000.default-esr";
    Directory.CreateDirectory(Path.Join(sandbox, browserTrap + "\\cache2"));
    string fxJunction = Path.Join(sandbox, browserTrap + "\\cache2\\entries");
    Junction(fxJunction, external);
    browserJunctions.Add(fxJunction);

    bool? chromeState = true;
    bool? edgeState = null;
    var preview = new TempPreviewService(sandbox, temp, clock, rule => rule switch
    {
        TempSourceRule.ChromeCache => chromeState,
        TempSourceRule.EdgeCache => edgeState,
        TempSourceRule.FirefoxCache => false,
        _ => throw new ArgumentOutOfRangeException()
    });

    using (File.OpenRead(lockedThumb)) { } // Confirm this is a normal, readable fixture before taking the exclusive lock.
    using (var tempLock = new FileStream(Path.Join(nested, "locked.dmp"), FileMode.Open, FileAccess.Read, FileShare.None))
    using (var thumbLock = new FileStream(lockedThumb, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        Check(preview.Scan(CancellationToken.None).Items.Select(x => x.Name).SequenceEqual(["legacy.tmp"]),
            "legacy Scan must still be direct, .tmp-only and seven days");
        var seven = preview.ScanTiered(7, CancellationToken.None);
        var tempRows = Rows(seven, TempSourceRule.UserTemp);
        Check(tempRows.Select(x => x.Name).Order().SequenceEqual(new[] { "legacy.tmp", "depth8.tmp", "older.Log" }.Order()),
            "seven-day recursive safe Temp files differ");
        var observed = tempRows.Single(x => x.Name == "older.Log");
        Check(observed.Witness is { AgeDays: 7 } route && route.RelativeRoot.SequenceEqual(["Temp"]) &&
            route.RelativeParent.SequenceEqual(["one", "two"]) && route.AncestorIds.Length == 2 &&
            observed.Identity?.Source == route.AncestorIds[^1] && observed.FullPath == Path.Join(nested, "older.Log"),
            "relative components, initial root and immediate parent identities not captured");
        var tempGroup = Group(seven, TempSourceRule.UserTemp);
        Check(tempGroup is { LockedCount: 1, EligibleCount: 3, EligibleBytes: 101, Quality: "partial" } &&
            tempGroup.SkippedCount >= 6, "locked files, hardlinks, unsafe attrs, depth and links must be excluded");
        Check(Group(seven, TempSourceRule.ThumbnailCache) is { Bytes: 61, LockedCount: 1, CanStage: true, EligibleCount: 1 } &&
            Rows(seven, TempSourceRule.ThumbnailCache).Single() is { Name: "thumbcache_32.db", Witness.AgeDays: 0 },
            "an exclusive handle permits staging only the unlocked thumbnail DB");
        var metadata = preview.ScanTiered(7, CancellationToken.None, metadataOnlyNameFilter: name => name != "legacy.tmp");
        Check(metadata.Items.Count == 0 && metadata.Groups.All(group => !group.CanStage) &&
            Group(metadata, TempSourceRule.ThumbnailCache) is { Bytes: 123, LockedCount: 0, EligibleCount: 0 } &&
            Group(metadata, TempSourceRule.UserTemp).Bytes == tempGroup.Bytes - 41,
            "AI metadata-only estimate never opens or locks candidate files, excludes filtered names and provides no recovery witnesses");
        Check(Rows(seven, TempSourceRule.CrashDumps).Select(x => x.Name).SequenceEqual(["app.1.dmp"]),
            "CrashDumps includes only direct eligible .dmp");
        Check(Group(seven, TempSourceRule.ChromeCache) is { Bytes: 981, CanStage: false, EligibleCount: 0 } &&
            Group(seven, TempSourceRule.EdgeCache) is { Bytes: 251, CanStage: false, EligibleCount: 0 },
            "running and unverified browsers are bounded read-only summaries");
        Check(Rows(seven, TempSourceRule.FirefoxCache).Select(x => x.Name).SequenceEqual(["fx.bin"]),
            "Firefox only uses allowlisted standard cache2/entries paths");

        var three = preview.ScanTiered(3, CancellationToken.None);
        var one = preview.ScanTiered(1, CancellationToken.None);
        Check(Rows(three, TempSourceRule.UserTemp).Length == 4 && Rows(three, TempSourceRule.UserTemp).Any(x => x.Name == "three.bak") &&
            Rows(one, TempSourceRule.UserTemp).Length == 5 && Rows(one, TempSourceRule.UserTemp).Any(x => x.Name == "one.temp") &&
            Rows(one, TempSourceRule.CrashDumps).Length == 2,
            "1/3/7 day boundaries also apply to CrashDumps");
        Reject<ArgumentOutOfRangeException>(() => preview.ScanTiered(2, CancellationToken.None));
        Reject<IOException>(() => preview.CheckStageAllowed(TempSourceRule.ChromeCache));
        Reject<IOException>(() => preview.CheckStageAllowed(TempSourceRule.EdgeCache));
        preview.CheckStageAllowed(TempSourceRule.ThumbnailCache);
        Check(File.Exists(Path.Join(nested, "locked.dmp")) && File.Exists(protectedFile), "preview changes source names or files");
    }
    Directory.Delete(fxJunction);
    Console.WriteLine("PASS: recursive cutoff, fixed CrashDumps and thumbnail roots, junction/depth/attribute/hardlink rejection and exact locked counts.");

    chromeState = false;
    edgeState = false;
    var allowed = preview.ScanTiered(7, CancellationToken.None);
    Check(Group(allowed, TempSourceRule.ChromeCache) is { CanStage: true, EligibleCount: 4, EligibleBytes: 981 },
        "closed Chrome must mint only verified known cache entries");
    Check(Group(allowed, TempSourceRule.EdgeCache) is { CanStage: true, EligibleCount: 3, EligibleBytes: 251 } &&
        Rows(allowed, TempSourceRule.EdgeCache).Select(row => row.Name).ToHashSet()
            .SetEquals(["edge.bin", "edge-profile0.bin", "edge-large-profile.bin"]) &&
        Rows(allowed, TempSourceRule.ChromeCache).Concat(Rows(allowed, TempSourceRule.EdgeCache))
            .All(row => row.Witness?.ChromiumProfileIdentity is { } id && id.File != default &&
                id.VolumeSerial == row.Witness.RootIdentity.VolumeSerial),
        "numeric ranges (including Profile 0 and overflow), no redirects/sensitive paths, identity present");
    Check(TempPreviewService.IsTierRuleRoot(TempSourceRule.ChromeCache,
        ["Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data"]) &&
        !TempPreviewService.IsTierRuleRoot(TempSourceRule.ChromeCache,
            ["Google", "Chrome", "User Data", "Default", "Network"]) &&
        !TempPreviewService.IsTierRelativePath(TempSourceRule.ChromeCache,
            ["Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data"], [], "Login Data-journal", 7) &&
        !TempPreviewService.IsTierRelativePath(TempSourceRule.UserTemp, ["Temp"], [".."], "same.tmp", 7),
        "scope helper must reject arbitrary roots, credential names, and relative traversal");

    int calls = 0;
    var opensDuringScan = new TempPreviewService(sandbox, temp, clock,
        rule => rule == TempSourceRule.ChromeCache ? ++calls >= 2 : false);
    var readOnly = opensDuringScan.ScanTiered(7, CancellationToken.None);
    Check(calls == 2 && Group(readOnly, TempSourceRule.ChromeCache) is { CanStage: false, EligibleCount: 0, Bytes: 981 },
        "browser activity on final probe invalidates would-be stage items");
    Console.WriteLine("PASS: source-name/path allowlist; running, unknown and newly started browsers yield no actionable rows.");

    string[] additionalTempExtensions = [".cab", ".old", ".chk", ".etl", ".cache", ".part", ".crdownload", ".trace", ".err", ".out"];
    foreach (string suffix in additionalTempExtensions) Sample("Temp", "expanded" + suffix, 1, 2);
    string[] alwaysProtected = ["photo.jpg.bak", "folder.zip.old", "project.cs.tmp", "notes.docx.out",
        "software.exe.cache", "private.pem.tmp", "Cookies.old", "token.log", "password.txt.tmp", "song.mp3.part"];
    foreach (string name in alwaysProtected) Sample("Temp", name, 11, 10);
    Sample("Temp\\Credentials", "nested.tmp", 7, 10);
    Sample("CrashDumps", "protected-recent.dmp", 30, .75);
    Sample(chrome + "\\GPUCache", "recent-chrome.bin", 9, .75);
    Sample(edge, "recent-edge.bin", 9, .75);
    Sample(firefox + "\\abcd1234.default-release\\cache2\\entries", "recent-firefox.bin", 9, .75);
    foreach (int age in new[] { 0, 1, 3, 7 })
    {
        var nowPreview = preview.ScanTiered(age, default);
        var observedTemp = Rows(nowPreview, TempSourceRule.UserTemp);
        Check(observedTemp.All(row => row.Witness?.AgeDays == Math.Max(1, age)) &&
            observedTemp.Count(row => row.Name.StartsWith("expanded", StringComparison.Ordinal)) == (age <= 1 ? 10 : 0) &&
            observedTemp.All(row => !alwaysProtected.Contains(row.Name) && row.Name is not ("too-new.tmp" or "nested.tmp")),
            "expanded whitelist excludes personal formats, credentials and fresh Temp regardless of requested 0");
        Check(Rows(nowPreview, TempSourceRule.CrashDumps).All(row =>
            row.Name != "protected-recent.dmp" && row.Witness?.AgeDays == Math.Max(1, age)), "CrashDumps rejects younger than one day");
        foreach (var rule in new[] { TempSourceRule.ChromeCache, TempSourceRule.EdgeCache, TempSourceRule.FirefoxCache })
            Check(Rows(nowPreview, rule).Any(row => row.Name.StartsWith("recent-", StringComparison.Ordinal)) == (age == 0) &&
                Rows(nowPreview, rule).All(row => row.Witness?.AgeDays == age), "browser cache eligibility follows scan age");
        Check(Rows(nowPreview, TempSourceRule.ThumbnailCache).Any(row => row.Name == "thumbcache_32.db"),
            "thumbnail DB eligibility is based on its lock, not its age");
    }
    var activeChrome = new TempPreviewService(sandbox, temp, clock, rule => rule == TempSourceRule.ChromeCache);
    Check(Group(activeChrome.ScanTiered(0, default), TempSourceRule.ChromeCache) is
        { BlockedByRunning: true, CanStage: false, EligibleCount: 0 }, "confirmed running browser is flagged as blocked");
    Console.WriteLine("PASS: 0/1/3/7 applies to browser caches; Temp/dump one-day floor and extra suffixes exclude disguised personal and credential names.");

    for (int i = 10; i < 48; i++)
        Sample(edgeContainer + $"\\Profile {i:D3}\\GPUCache", $"edge-budget-{i:D3}.bin", 1, 10);
    var overProfiles = preview.ScanTiered(7, default);
    Check(Rows(overProfiles, TempSourceRule.EdgeCache).Length == 32 &&
        Rows(overProfiles, TempSourceRule.EdgeCache).Any(row => row.Name == "edge.bin") &&
        Group(overProfiles, TempSourceRule.EdgeCache) is { Quality: "partial" } profileLimit &&
        profileLimit.Reason!.Contains("32 个配置目录", StringComparison.Ordinal),
        "valid profiles are capped at 32 with Default priority and honest partial quality");
    for (int i = 0; i <= TempPreviewService.ChromiumProfileEntryLimit; ++i)
    {
        string unrelated = Path.Join(sandbox, edgeContainer, $"000-non-profile-{i:D4}");
        if (i % 2 == 0) Directory.CreateDirectory(unrelated);
        else File.WriteAllBytes(unrelated, []);
    }
    var overWork = Group(preview.ScanTiered(7, default), TempSourceRule.EdgeCache);
    Check(overWork is { Quality: "partial" or "unknown", EligibleCount: <= 32 } &&
        overWork.Reason!.Contains("1024 个条目", StringComparison.Ordinal),
        "discovery budget counts unrelated direct entries and never reports unseen data as complete");
    Console.WriteLine("PASS: valid Chromium profiles at most 32/browser; separate 1024-entry discovery budget also stops unrelated names.");

    string many = Directory.CreateDirectory(Path.Join(temp, "many")).FullName;
    const int extra = 21;
    for (int i = 0; i < TempPreviewService.TierRowsPerRule + extra; i++)
        Sample(Path.GetRelativePath(sandbox, many), $"bound-{i:D4}.tmp", 1000 + i, 10);
    var bounded = preview.ScanTiered(7, CancellationToken.None);
    var big = Rows(bounded, TempSourceRule.UserTemp);
    Check(big.Length == TempPreviewService.TierRowsPerRule &&
        big[0].Bytes == 999 + TempPreviewService.TierRowsPerRule + extra &&
        big[^1].Bytes == 1000 + extra &&
        Group(bounded, TempSourceRule.UserTemp).Reason!.Contains("700", StringComparison.Ordinal),
        "bounded scan keeps an exact largest-first preview and marks omitted candidates");

    using var cancel = new CancellationTokenSource();
    Reject<OperationCanceledException>(() => preview.ScanTiered(7, cancel.Token, _ => cancel.Cancel()));
    // The app-data chain was held open when progress ran. A successful rename of
    // Temp proves the cancelled operation released its name-pinning handles.
    Directory.Move(temp, Path.Join(sandbox, "moved"));
    Directory.Move(Path.Join(sandbox, "moved"), temp);
    Console.WriteLine("PASS: 700-largest row cap and scan cancellation releases retained handles.");

    // Exercise the production Toolhelp gate without starting, stopping or
    // reading anybody's actual browser; this is our own tiny fixture process.
    string processDir = Directory.CreateDirectory(Path.Join(sandbox, "browser-probe-process")).FullName;
    string current = typeof(TestClock).Assembly.GetName().Name!;
    foreach (string ext in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
        File.Copy(Path.Join(AppContext.BaseDirectory, current + ext), Path.Join(processDir, current + ext));
    string fakeBrowser = Path.Join(processDir, "firefox.exe");
    File.Copy(Path.Join(AppContext.BaseDirectory, current + ".exe"), fakeBrowser);
    var info = new ProcessStartInfo(fakeBrowser) { UseShellExecute = false, CreateNoWindow = true };
    string readyPath = Path.Join(processDir, "ready");
    info.ArgumentList.Add("--fixture-browser-probe");
    info.ArgumentList.Add(readyPath);
    using var fake = Process.Start(info) ?? throw new IOException("fixture process did not start");
    try
    {
        Check(SpinWait.SpinUntil(() => File.Exists(readyPath) || fake.HasExited, TimeSpan.FromSeconds(5)) && !fake.HasExited,
            "fixture browser process did not signal");
        var realProbe = new TempPreviewService(sandbox, temp, clock);
        var error = Reject<IOException>(() => realProbe.CheckStageAllowed(TempSourceRule.FirefoxCache));
        Check(error.Message.Contains("仍在运行", StringComparison.Ordinal), "Toolhelp must recognize the exact live basename, not merely fail closed");
    }
    finally { if (!fake.HasExited) { fake.Kill(); fake.WaitForExit(); } }
    Console.WriteLine("PASS: Windows Toolhelp detects a disposable same-name process; no actual browser was started or stopped.");

    string Sample(string parent, string name, long bytes, double days)
    {
        string folder = Directory.CreateDirectory(Path.Join(sandbox, parent)).FullName;
        string path = Path.Join(folder, name);
        using (var stream = File.Create(path)) stream.SetLength(bytes);
        File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-days));
        return path;
    }
}
finally
{
    var root = new DirectoryInfo(sandbox);
    if (!root.Name.StartsWith("FolderLens-TierScan-", StringComparison.Ordinal) ||
        root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
        (root.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Unexpected scanner fixture path.");
    if (protectedFile is not null && File.Exists(protectedFile)) File.SetAttributes(protectedFile, FileAttributes.Normal);
    if (offlineProfile is not null && Directory.Exists(offlineProfile))
        File.SetAttributes(offlineProfile, File.GetAttributes(offlineProfile) & ~FileAttributes.Offline);
    foreach (string link in browserJunctions)
        if (Directory.Exists(link)) Directory.Delete(link);
    if (junction is not null && Directory.Exists(junction)) Directory.Delete(junction);
    root.Delete(recursive: true);
}

static TempPreviewRow[] Rows(TempPreviewResult result, TempSourceRule rule) =>
    result.Items.Where(item => item.Witness?.Rule == rule).ToArray();
static TempPreviewGroup Group(TempPreviewResult result, TempSourceRule rule) =>
    result.Groups.Single(item => item.Rule == rule);
static void Check(bool value, string message) { if (!value) throw new Exception(message); }
static T Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T error) { return error; }
    throw new Exception("Expected " + typeof(T).Name);
}
static void Junction(string path, string target)
{
    using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /j \"{path}\" \"{target}\"")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    }) ?? throw new IOException("Fixture junction command could not start.");
    if (!process.WaitForExit(5000) || process.ExitCode != 0)
        throw new IOException("Fixture junction was not created: " + process.StandardError.ReadToEnd());
}

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool CreateHardLink(string link, string existing, nint unused);

sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
