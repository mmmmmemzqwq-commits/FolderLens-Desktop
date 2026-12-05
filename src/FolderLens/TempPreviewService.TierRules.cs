using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal enum TempSourceRule
{
    UserTemp, CrashDumps, ThumbnailCache, ChromeCache, EdgeCache, FirefoxCache,
    WindowsReports, ShaderCaches, AppCaches, DeveloperCaches
}

internal sealed record TempPreviewWitness(TempSourceRule Rule, string[] RelativeRoot, DirectoryIdentity RootIdentity,
    string[] RelativeParent, DirectoryIdentity[] AncestorIds, int AgeDays)
{
    internal DirectoryIdentity? ChromiumProfileIdentity { get; init; }
    internal DirectoryIdentity? RoamingAnchorIdentity { get; init; }
}

internal sealed record TempPreviewGroup(TempSourceRule Rule, string SourcePath, int EligibleCount,
    decimal EligibleBytes, decimal? Bytes, string Quality, int LockedCount, int SkippedCount,
    bool CanStage, string? Reason)
{
    internal bool BlockedByRunning { get; init; }
}

internal sealed partial class TempPreviewService
{
    internal const int TierDepthLimit = 8;
    internal const int TierEntryLimit = 32_000;
    internal const int TierRowsPerRule = 700;
    internal const int TierTotalRows = 3500;
    private const int FirefoxProfileLimit = 64;
    internal const int ChromiumProfileLimit = 32;
    internal const int ChromiumProfileEntryLimit = 1024; // Includes unrelated names, files and links.
    private const int TierRelativePathLimit = 2_048;
    private static readonly TempSourceRule[] TierRules = Enum.GetValues<TempSourceRule>();
    private static readonly string[] FirefoxProfiles = ["Mozilla", "Firefox", "Profiles"];
    private static readonly string[] LegacyTemporaryExtensions = [".tmp", ".temp", ".bak", ".log", ".dmp"];
    private static readonly string[] TemporaryExtensions =
        [.. LegacyTemporaryExtensions, ".cab", ".old", ".chk", ".etl", ".cache", ".part", ".crdownload", ".trace", ".err", ".out"];
    private static readonly HashSet<string> ProtectedTempStemExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "pdf", "odt", "ods", "odp", "rtf", "txt", "md", "csv", "epub",
        "png", "jpg", "jpeg", "gif", "webp", "heic", "avif", "tiff", "svg", "bmp", "raw",
        "mp3", "wav", "flac", "aac", "m4a", "mp4", "mov", "mkv", "avi", "webm", "wmv",
        "zip", "7z", "rar", "gz", "bz2", "xz", "tar", "cab", "iso",
        "c", "cc", "cpp", "cs", "go", "rs", "java", "py", "rb", "php", "js", "jsx", "ts", "tsx", "html", "css", "sql",
        "exe", "com", "bat", "cmd", "dll", "msi", "msix", "ps1", "sh", "vbs", "jar", "sys",
        "key", "pem", "pfx", "p12", "ppk", "kdb", "kdbx",
    };
    private static readonly string[] ReportExtensions = [".wer", ".dmp", ".mdmp", ".hdmp", ".etl", ".xml", ".txt", ".cab"];
    private static readonly string[] BrowserSensitiveNames =
    [
        "Cookies", "Login Data", "History", "Extensions", "Extension State", "Extension Rules",
        "Secure Preferences", "Preferences", "Local State", "Bookmarks", "Web Data", "Network",
        "Sessions", "Session Storage", "Local Storage", "IndexedDB", "Service Worker", "Sync Data",
        "logins.json", "key4.db", "cert9.db", "cookies.sqlite", "places.sqlite", "formhistory.sqlite",
        "sessionstore.jsonlz4", "sessionstore-backups", "extensions.json"
    ];

    private static bool BrowserRule(TempSourceRule rule) =>
        rule is TempSourceRule.ChromeCache or TempSourceRule.EdgeCache or TempSourceRule.FirefoxCache;

    internal static bool ChromiumRule(TempSourceRule rule) =>
        rule is TempSourceRule.ChromeCache or TempSourceRule.EdgeCache;

    private static string TierLabel(TempSourceRule rule) => rule switch
    {
        TempSourceRule.UserTemp => "当前用户 Temp",
        TempSourceRule.CrashDumps => "应用崩溃转储",
        TempSourceRule.ThumbnailCache => "Windows 缩略图缓存",
        TempSourceRule.ChromeCache => "Chrome 缓存",
        TempSourceRule.EdgeCache => "Edge 缓存",
        TempSourceRule.FirefoxCache => "Firefox 缓存",
        TempSourceRule.WindowsReports => "Windows 错误报告",
        TempSourceRule.ShaderCaches => "显卡着色器缓存",
        TempSourceRule.AppCaches => "软件缓存",
        TempSourceRule.DeveloperCaches => "开发者下载缓存",
        _ => throw new ArgumentException("暂存来源无效。")
    };

    private static string[] GroupRoot(TempSourceRule rule) => rule switch
    {
        TempSourceRule.UserTemp => ["Temp"],
        TempSourceRule.CrashDumps => ["CrashDumps"],
        TempSourceRule.ThumbnailCache => ["Microsoft", "Windows", "Explorer"],
        TempSourceRule.ChromeCache => ["Google", "Chrome", "User Data"],
        TempSourceRule.EdgeCache => ["Microsoft", "Edge", "User Data"],
        TempSourceRule.FirefoxCache => FirefoxProfiles,
        _ => throw new ArgumentException("暂存来源无效。")
    };

    private static bool IsSafeTierComponent(string? name)
    {
        if (name is not { Length: > 0 and <= 255 } || name[^1] is '.' or ' ' ||
            name.AsSpan().ContainsAny("\\/:*?\"<>|") || name.AsSpan().ContainsAnyInRange('\0', '\u001f'))
            return false;
        var span = name.AsSpan();
        int extension = span.IndexOf('.');
        var stem = (extension < 0 ? span : span[..extension]).TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)) return false;
        return stem.Length != 4 || !(stem[3] is >= '1' and <= '9' or '¹' or '²' or '³') ||
            !(stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
                stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDefaultFirefoxProfile(string name)
    {
        if (!IsSafeTierComponent(name) || name.Length <= 9 || name[8] != '.') return false;
        foreach (char item in name.AsSpan(0, 8))
            if (!char.IsAsciiLetterOrDigit(item)) return false;
        return name[9..].ToLowerInvariant() is "default" or "default-release" or "default-esr";
    }

    private static bool IsChromiumProfile(string name) => IsSafeTierComponent(name) &&
        (EqualsComponent(name, "Default") || (name.Length > 8 &&
            name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) &&
            !name.AsSpan(8).ContainsAnyExceptInRange('0', '9')));

    private static bool IsBrowserSensitive(string name) =>
        BrowserSensitiveNames.Any(item => name.Equals(item, StringComparison.OrdinalIgnoreCase) ||
            (name.StartsWith(item, StringComparison.OrdinalIgnoreCase) && name.Length > item.Length &&
             name[item.Length] is '.' or '-' or ' '));

    internal static bool IsTierRuleRoot(TempSourceRule rule, IReadOnlyList<string> relativeRoot)
    {
        if (!Enum.IsDefined(rule) || relativeRoot.Count > 6 || !relativeRoot.All(IsSafeTierComponent))
            return false;
        if (CleanupRuleCatalog.IsCatalogRule(rule)) return CleanupRuleCatalog.Match(rule, relativeRoot) is not null;
        string[] prefix = GroupRoot(rule);
        if (relativeRoot.Count < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (!string.Equals(prefix[i], relativeRoot[i], StringComparison.OrdinalIgnoreCase)) return false;
        return rule switch
        {
            TempSourceRule.ChromeCache or TempSourceRule.EdgeCache =>
                relativeRoot.Count >= 5 && IsChromiumProfile(relativeRoot[3]) &&
                ((relativeRoot.Count == 5 && (EqualsComponent(relativeRoot[4], "Code Cache") ||
                    EqualsComponent(relativeRoot[4], "GPUCache"))) ||
                (relativeRoot.Count == 6 && EqualsComponent(relativeRoot[4], "Cache") &&
                    EqualsComponent(relativeRoot[5], "Cache_Data"))),
            TempSourceRule.FirefoxCache => relativeRoot.Count == 6 && IsDefaultFirefoxProfile(relativeRoot[3]) &&
                EqualsComponent(relativeRoot[4], "cache2") && EqualsComponent(relativeRoot[5], "entries"),
            _ => relativeRoot.Count == prefix.Length
        };
    }

    private static bool EqualsComponent(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static bool IsTierRelativePath(TempSourceRule rule, IReadOnlyList<string> relativeRoot,
        IReadOnlyList<string> relativeParent, string name, int ageDays, bool allowHistoricalUserTemp = false)
    {
        if (!ValidTierAge(ageDays) || ageDays != EffectiveTierAge(rule, ageDays) ||
            !IsTierRuleRoot(rule, relativeRoot) || !IsSafeTierComponent(name) ||
            relativeParent.Count > MaxTierDepth(rule) || !relativeParent.All(IsSafeTierComponent) ||
            relativeRoot.Sum(part => part.Length + 1) + relativeParent.Sum(part => part.Length + 1) + name.Length > TierRelativePathLimit)
            return false;
        // Old recovery records keep their original restore scope. This exception
        // is never used while discovering or staging a new file.
        if (allowHistoricalUserTemp && rule == TempSourceRule.UserTemp &&
            LegacyTemporaryExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            return true;
        return IsTierLeaf(rule, name) && !relativeParent.Any(part => IsProtectedTierName(rule, part));
    }

    internal static bool ValidTierAge(int ageDays) => ageDays is 0 or 1 or 3 or 7;

    private static int EffectiveTierAge(TempSourceRule rule, int ageDays) => rule switch
    {
        TempSourceRule.ThumbnailCache => 0,
        TempSourceRule.UserTemp or TempSourceRule.CrashDumps => Math.Max(1, ageDays),
        _ => ageDays
    };

    private static int MaxTierDepth(TempSourceRule rule) =>
        rule is TempSourceRule.CrashDumps or TempSourceRule.ThumbnailCache ? 0 : TierDepthLimit;

    private static bool IsTierLeaf(TempSourceRule rule, string name) => rule switch
    {
        TempSourceRule.UserTemp => TemporaryExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) &&
            !IsProtectedTierName(rule, name) && !HasProtectedTempStemExtension(name),
        TempSourceRule.CrashDumps => Path.GetExtension(name).Equals(".dmp", StringComparison.OrdinalIgnoreCase),
        TempSourceRule.WindowsReports => ReportExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) &&
            !IsProtectedTierName(rule, name),
        TempSourceRule.ThumbnailCache => name.Length > 14 &&
            name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".db", StringComparison.OrdinalIgnoreCase),
        _ => (BrowserRule(rule) || CleanupRuleCatalog.IsCatalogRule(rule)) && !IsProtectedTierName(rule, name)
    };

    private static bool IsProtectedTierName(TempSourceRule rule, string name) =>
        (rule == TempSourceRule.UserTemp || BrowserRule(rule) || CleanupRuleCatalog.IsCatalogRule(rule)) && IsBrowserSensitive(name) ||
        (rule == TempSourceRule.UserTemp || CleanupRuleCatalog.IsCatalogRule(rule)) && CleanupRuleCatalog.IsProtectedName(name);

    private static bool HasProtectedTempStemExtension(string name)
    {
        // A transient suffix does not authorize notes.docx.bak, photo.jpg.tmp,
        // archive.zip.part, script.ps1.old, or a backup of a private key.
        string[] parts = name.Split('.');
        for (int i = 1; i < parts.Length - 1; i++)
            if (ProtectedTempStemExtensions.Contains(parts[i])) return true;
        return false;
    }

    internal static bool IsOldEnough(long lastWrite, DateTimeOffset now, int ageDays) =>
        ValidTierAge(ageDays) && lastWrite > 0 && lastWrite <= MaximumFileTime &&
        now - new DateTimeOffset(DateTime.FromFileTimeUtc(lastWrite)) >= TimeSpan.FromDays(ageDays);

    internal void CheckStageAllowed(TempPreviewWitness witness, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var rule = witness.Rule;
        if (CleanupRuleCatalog.IsCatalogRule(rule))
        {
            var cache = CleanupRuleCatalog.Match(rule, witness.RelativeRoot)
                ?? throw new IOException("来源不在固定缓存规则内，未处理。");
            bool? active = IsSoftwareRunning(cache, token);
            if (active != false)
                throw new IOException(active is true ? "对应程序仍在运行，未处理缓存。" : "无法核验对应程序已关闭，未处理缓存。");
            return;
        }
        CheckStageAllowed(rule, token);
    }

    // The earlier rules can be checked by category. A new catalog category never
    // suffices: only its exact source witness can prove that product closed.
    internal void CheckStageAllowed(TempSourceRule rule, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(rule))
            throw new IOException("暂存来源无效。");
        if (CleanupRuleCatalog.IsCatalogRule(rule)) throw new IOException("未核验固定来源，不能暂存。");
        if (!BrowserRule(rule)) return;
        bool? running = IsBrowserRunning(rule, token);
        if (running != false)
            throw new IOException(running is true ? "浏览器仍在运行，请先关闭浏览器后再暂存。"
                : "无法核验浏览器已关闭，未暂存。");
    }

    internal SafeFileHandle OpenTierRoot(SafeFileHandle appData, TempSourceRule rule, IReadOnlyList<string> relativeRoot,
        List<SafeFileHandle> parents, bool list = false, CancellationToken token = default,
        DirectoryIdentity? expectedChromiumProfile = null, DirectoryIdentity? expectedRoamingAnchor = null)
    {
        if (!IsTierRuleRoot(rule, relativeRoot) || CheckAppDataScope() is not null ||
            !string.Equals(LocalHandlePath.GetCanonicalPath(appData), _localAppData, StringComparison.Ordinal))
            throw new IOException("无法核验固定来源目录。");
        int start = parents.Count;
        var root = TryOpenTierRoot(appData, rule, relativeRoot, parents, list, token, out var issue, out var roamingAnchor)
            ?? throw new IOException("无法核验固定来源目录：" + TierIssue(issue));
        if (expectedRoamingAnchor != roamingAnchor)
        {
            root.Dispose();
            throw new IOException("当前用户漫游应用数据目录的身份已变化，未处理。");
        }
        if (expectedChromiumProfile is { } expected && (!ChromiumRule(rule) ||
            !MatchesPinnedId(parents, start + 3, expected)))
        {
            root.Dispose();
            throw new IOException("浏览器配置目录的身份已变化，未处理。");
        }
        return root;
    }

    private static bool MatchesPinnedId(IReadOnlyList<SafeFileHandle> handles, int index, DirectoryIdentity expected) =>
        index < handles.Count && LocalDirectory.GetIdentity(handles[index]) == expected;

    private SafeFileHandle? TryOpenTierRoot(SafeFileHandle appData, TempSourceRule rule, IReadOnlyList<string> relativeRoot,
        List<SafeFileHandle> parents, bool list, CancellationToken token, out ScanIssue issue, out DirectoryIdentity? roamingAnchor)
    {
        issue = ScanIssue.None;
        roamingAnchor = null;
        if (rule == TempSourceRule.UserTemp && CheckScope(out _) is not null)
        {
            issue = ScanIssue.Changed;
            return null;
        }

        SafeFileHandle anchor = appData;
        string expected = _localAppData!;
        if (IsRoamingTierRoot(rule, relativeRoot))
        {
            string? path = RoamingPath();
            if (path is null || !LocalDirectory.IsFixedDrive(path) ||
                (_useWindowsPaths && !string.Equals(path, NormalizeScopePath(GetKnownAppData(RoamingAppDataId, defaultLocation: false)),
                    StringComparison.Ordinal)))
            { issue = ScanIssue.Changed; return null; }
            var opened = LocalDirectory.OpenPath(path, list: false, token, out issue, parents);
            if (opened is null) return null;
            parents.Add(opened);
            if (!string.Equals(LocalHandlePath.GetCanonicalPath(opened), path, StringComparison.Ordinal) ||
                LocalDirectory.CheckDirectory(opened, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(opened) is not { } id || LocalDirectory.GetIdentity(appData)?.VolumeSerial != id.VolumeSerial)
            { issue = ScanIssue.Changed; return null; }
            anchor = opened;
            expected = path;
            roamingAnchor = id;
        }
        var result = OpenTierPath(anchor, relativeRoot, parents, list, token, out issue, expected);
        if (result is null || rule != TempSourceRule.UserTemp) return result;
        try
        {
            VerifyRecoverySource(result);
            return result;
        }
        catch (IOException)
        {
            result.Dispose();
            token.ThrowIfCancellationRequested();
            issue = ScanIssue.Changed;
            return null;
        }
    }

    internal static bool IsRoamingTierRoot(TempSourceRule rule, IReadOnlyList<string> relativeRoot) =>
        CleanupRuleCatalog.IsCatalogRule(rule) && CleanupRuleCatalog.Match(rule, relativeRoot)?.Anchor == CleanupCacheAnchor.Roaming;

    private string? RoamingPath() => _useWindowsPaths
        ? NormalizeScopePath(GetKnownAppData(RoamingAppDataId, defaultLocation: true)) : _testRoamingAppData;

    internal string? TierAnchorPath(TempSourceRule rule, IReadOnlyList<string> relativeRoot) =>
        IsRoamingTierRoot(rule, relativeRoot) ? RoamingPath() : _localAppData;

    private SafeFileHandle? OpenTierPath(SafeFileHandle appData, IReadOnlyList<string> path,
        List<SafeFileHandle> parents, bool list, CancellationToken token, out ScanIssue issue, string? expectedAnchor = null)
    {
        SafeFileHandle? current = null;
        string expected = expectedAnchor ?? _localAppData!;
        issue = ScanIssue.None;
        try
        {
            for (int i = 0; i < path.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var next = LocalDirectory.OpenChild(current ?? appData, path[i], list && i == path.Count - 1,
                    out issue, holdName: true);
                if (next is null) return null;
                if (current is not null) parents.Add(current);
                current = next;
                expected = Path.Join(expected, path[i]);
                issue = LocalDirectory.CheckDirectory(current, recovery: true);
                if (issue != ScanIssue.None) return null;
                if (!string.Equals(LocalHandlePath.GetCanonicalPath(current), expected, StringComparison.Ordinal))
                {
                    issue = ScanIssue.Changed;
                    return null;
                }
            }
            var result = current;
            current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }

    private static string TierIssue(ScanIssue issue) => issue switch
    {
        ScanIssue.Disappeared => "固定目录不存在",
        ScanIssue.AccessDenied => "没有权限读取或目录被占用",
        ScanIssue.Changed => "固定目录已变化或未通过路径核验",
        ScanIssue.IdentityUnavailable => "无法核验目录身份",
        ScanIssue.SkippedLink or ScanIssue.Offline => "链接、重解析点或脱机项已跳过",
        _ => "部分目录无法完整读取"
    };
}
