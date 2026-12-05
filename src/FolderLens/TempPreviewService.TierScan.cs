using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class TempPreviewService
{
    internal TempPreviewResult ScanTiered(int ageDays, CancellationToken token, Action<string>? progress = null,
        Func<string, bool>? metadataOnlyNameFilter = null, bool includeSoftwareCaches = false)
    {
        token.ThrowIfCancellationRequested();
        if (!ValidTierAge(ageDays))
            throw new ArgumentOutOfRangeException(nameof(ageDays), "只能选择 0 天、1 天、3 天或 7 天。");

        // Never enlarge the pre-existing autonomous, metadata-only observation scope.
        TempSourceRule[] rules = includeSoftwareCaches && metadataOnlyNameFilter is null ? TierRules :
            TierRules.Where(rule => !CleanupRuleCatalog.IsCatalogRule(rule)).ToArray();
        var appParents = new List<SafeFileHandle>();
        try
        {
            var now = _clock.GetUtcNow();
            using var appData = OpenAppDataForRecovery(appParents);
            RecoveryNative.RequireNtfs(appData);
            var rows = new List<TempPreviewRow>();
            var groups = new List<TempPreviewGroup>();
            foreach (var rule in rules)
            {
                token.ThrowIfCancellationRequested();
                progress?.Invoke("正在读取固定来源：" + TierLabel(rule));
                token.ThrowIfCancellationRequested();
                int effectiveAge = EffectiveTierAge(rule,
                    metadataOnlyNameFilter is not null && rule != TempSourceRule.UserTemp ? 7 : ageDays);
                var result = ScanRule(appData, rule, effectiveAge, now, token, metadataOnlyNameFilter);
                rows.AddRange(result.Items);
                groups.Add(result.Group);
            }
            token.ThrowIfCancellationRequested();
            if (CheckAppDataScope() is not null)
                return FailedTierScan(rules, "当前用户本地应用数据位置已变化，未生成预览。");
            if (CheckScope(out _) is not null)
            {
                rows.RemoveAll(row => row.Witness?.Rule == TempSourceRule.UserTemp);
                groups[0] = new(TempSourceRule.UserTemp, SourcePath, 0, 0, null, "unknown", 0, 0, false,
                    "Windows 当前临时目录已变化，未生成 Temp 预览。");
            }
            var ordered = OrderRows(rows);
            if (ordered.Length > TierTotalRows)
            {
                ordered = ordered.Take(TierTotalRows).ToArray();
                var actionable = ordered.ToLookup(row => row.Witness!.Rule);
                for (int i = 0; i < groups.Count; ++i)
                {
                    var group = groups[i];
                    var kept = actionable[group.Rule].ToArray();
                    if (kept.Length == group.EligibleCount) continue;
                    groups[i] = group with { EligibleCount = kept.Length, EligibleBytes = kept.Sum(row => (decimal)row.Bytes),
                        SkippedCount = group.SkippedCount + (group.EligibleCount - kept.Length),
                        Reason = string.Join(' ', new[] { group.Reason, "全页最多列出 3500 个可暂存项。" }.Where(note => note is not null)) };
                }
            }
            return new(Array.AsReadOnly(ordered)) { Groups = groups.AsReadOnly() };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EntryPointNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return FailedTierScan(rules, "无法核验当前用户的固定本地应用数据目录，未生成预览。");
        }
        finally { DisposeParents(appParents); }
    }

    private TempPreviewResult FailedTierScan(IEnumerable<TempSourceRule> rules, string message) => new([], message)
    {
        Groups = Array.AsReadOnly(rules.Select(rule =>
            new TempPreviewGroup(rule, TierSourcePath(rule), 0, 0, null, "unknown", 0, 0, false, message)).ToArray())
    };

    private string TierSourcePath(TempSourceRule rule) => _localAppData is not { } appData ? "" : rule switch
    {
        TempSourceRule.WindowsReports => Path.Join(appData, "Microsoft", "Windows", "WER"),
        TempSourceRule.ShaderCaches or TempSourceRule.DeveloperCaches => appData,
        TempSourceRule.AppCaches => "当前用户的本地和漫游应用数据（固定缓存子目录）",
        _ => Path.Join(appData, Path.Join(GroupRoot(rule)))
    };

    private (TempPreviewRow[] Items, TempPreviewGroup Group) ScanRule(SafeFileHandle appData, TempSourceRule rule,
        int ageDays, DateTimeOffset now, CancellationToken token, Func<string, bool>? metadataOnlyNameFilter)
    {
        bool browser = BrowserRule(rule);
        bool software = CleanupRuleCatalog.IsCatalogRule(rule);
        bool thumbnail = rule == TempSourceRule.ThumbnailCache;
        bool? running = browser ? IsBrowserRunning(rule, token) : false;
        var counted = new RuleCounts();
        bool canStage = running == false;
        bool softwareCanStage = false, softwareRunning = false, softwareUnknown = false, softwareBlockedItems = false;
        var origins = EnumerateOrigins(appData, rule, counted, token);
        foreach (var (parts, profileIdentity, profileContainer) in origins)
        {
            token.ThrowIfCancellationRequested();
            if (counted.Remaining == 0) { counted.Limited = true; break; }
            var pins = new List<SafeFileHandle>();
            try
            {
                using var root = TryOpenTierRoot(appData, rule, parts, pins, list: true, token, out var issue, out var roamingAnchor);
                if (root is null)
                {
                    if (issue != ScanIssue.Disappeared) counted.Miss(issue);
                    continue;
                }
                if (LocalDirectory.GetIdentity(root) is not { } identity || LocalHandlePath.GetCanonicalPath(root) is not { } rootPath ||
                    (profileIdentity is { } expected &&
                        (identity.VolumeSerial != expected.VolumeSerial || !MatchesPinnedId(pins, 3, expected))) ||
                    (profileContainer is { } container && !MatchesPinnedId(pins, 2, container)))
                {
                    counted.Miss(ScanIssue.IdentityUnavailable);
                    continue;
                }
                counted.Opened = true;
                var parentNames = new List<string>();
                var parentIds = new List<DirectoryIdentity>();
                var source = software ? CleanupRuleCatalog.Match(rule, parts) : null;
                bool? active = source is not null ? IsSoftwareRunning(source, token) : false;
                bool rootCanStage = source is null ? canStage && !software : active == false;
                var softwareRows = source is not null && rootCanStage ? new RuleCounts() : null;
                int blockableBefore = counted.BlockableCount;
                ReadNode(root, identity, rootPath);
                if (source is not null)
                {
                    if (active == false) active = IsSoftwareRunning(source, token);
                    if (active == false && softwareRows is not null)
                    {
                        softwareCanStage = true;
                        counted.RowsLimited |= softwareRows.RowsLimited;
                        counted.Skipped += softwareRows.Skipped;
                        foreach (var row in softwareRows.Items()) counted.Add(row);
                    }
                    else if (active is true)
                    {
                        softwareRunning = true;
                        softwareBlockedItems |= counted.BlockableCount > blockableBefore;
                    }
                    else softwareUnknown = true;
                }

                void ReadNode(SafeFileHandle parent, DirectoryIdentity parentIdentity, string current)
                {
                    token.ThrowIfCancellationRequested();
                    if (counted.Remaining == 0) { counted.Limited = true; return; }
                    var directories = new List<LocalDirectory.Entry>();
                    int seen = 0;
                    var readIssue = LocalDirectory.ReadContents(parent, directories, null, token, captureIds: true,
                        metadata: Consider, maxEntries: counted.Remaining);
                    counted.Remaining -= seen + directories.Count;
                    if (readIssue != ScanIssue.None)
                    {
                        if (readIssue == ScanIssue.IoError && counted.Remaining == 0) counted.Limited = true;
                        else counted.Miss(readIssue);
                    }

                    int maxDepth = MaxTierDepth(rule);
                    if (maxDepth == 0) return; // The other directories are not part of these direct-file rules.
                    foreach (var entry in directories)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Issue != ScanIssue.None || !IsSafeTierComponent(entry.Name) ||
                            IsProtectedTierName(rule, entry.Name))
                        {
                            counted.Skipped++;
                            continue;
                        }
                        if (parentNames.Count >= maxDepth || counted.Remaining == 0)
                        {
                            counted.Limited = true;
                            counted.Skipped++;
                            continue;
                        }
                        using var child = LocalDirectory.OpenChild(parent, entry.Name, list: true,
                            out var childIssue, holdName: true);
                        if (child is null)
                        {
                            if (childIssue is ScanIssue.SkippedLink or ScanIssue.Offline) counted.Skipped++;
                            else counted.Miss(childIssue);
                            continue;
                        }
                        DirectoryIdentity expectedChild = new(identity.VolumeSerial, entry.Id);
                        string path = Path.Join(current, entry.Name);
                        if (entry.Id == default || LocalDirectory.GetIdentity(child) != expectedChild ||
                            !string.Equals(LocalHandlePath.GetCanonicalPath(child), path, StringComparison.Ordinal))
                        {
                            counted.Miss(ScanIssue.Changed);
                            continue;
                        }
                        childIssue = LocalDirectory.CheckDirectory(child, recovery: true);
                        if (childIssue != ScanIssue.None)
                        {
                            if (childIssue is ScanIssue.SkippedLink or ScanIssue.Offline) counted.Skipped++;
                            else counted.Miss(childIssue);
                            continue;
                        }
                        parentNames.Add(entry.Name);
                        parentIds.Add(expectedChild);
                        try { ReadNode(child, expectedChild, path); }
                        finally
                        {
                            parentNames.RemoveAt(parentNames.Count - 1);
                            parentIds.RemoveAt(parentIds.Count - 1);
                        }
                    }

                    void Consider(ReadOnlySpan<char> name, long length, FileAttributes attributes, long created,
                        long written, long changed, ScanIssue fileIssue, FileId fileId)
                    {
                        seen++;
                        const FileAttributes notOrdinary = FileAttributes.Directory | FileAttributes.Device |
                            FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)(0x40000 | 0x80000 | 0x100000 | 0x400000);
                        var leaf = name.ToString();
                        if (fileIssue != ScanIssue.None || (attributes & notOrdinary) != 0 ||
                            !IsSafeTierComponent(leaf) || !IsTierLeaf(rule, leaf))
                        {
                            counted.Skipped++;
                            return;
                        }
                        string fullPath = Path.Join(current, leaf);
                        var fileIdentity = new DirectoryIdentity(parentIdentity.VolumeSerial, fileId);

                        // AI receives only aggregates. Do not obtain any file
                        // handle, rename rights, or actionable witnesses.
                        if (metadataOnlyNameFilter is not null)
                        {
                            if (!metadataOnlyNameFilter(leaf) || rule == TempSourceRule.UserTemp &&
                                !LegacyTemporaryExtensions.Contains(Path.GetExtension(leaf), StringComparer.OrdinalIgnoreCase))
                            { counted.Skipped++; return; }
                            if (!browser && !thumbnail && !IsOldEnough(written, now, ageDays))
                            { counted.Skipped++; return; }
                            counted.Bytes += length;
                            if (!thumbnail && rootCanStage && HasCandidateAttributes(attributes) && fileId != default &&
                                IsOldEnough(written, now, ageDays) && IsTierRelativePath(rule, parts, parentNames, leaf, ageDays))
                            {
                                counted.EstimatedEligible++;
                                counted.EstimatedEligibleBytes += length;
                            }
                            return;
                        }

                        if (!IsOldEnough(written, now, ageDays)) { counted.Skipped++; return; }
                        if (!thumbnail) counted.Bytes += length;
                        if (!HasCandidateAttributes(attributes) || fileId == default ||
                            !IsTierRelativePath(rule, parts, parentNames, leaf, ageDays))
                        {
                            counted.Skipped++;
                            return;
                        }
                        counted.BlockableCount++;
                        if (!rootCanStage) return; // Active application roots remain metadata-only.
                        try
                        {
                            using var file = RecoveryNative.OpenFile(parent, leaf, forRename: true);
                            var actual = RecoveryNative.Snapshot(file); // Metadata only; the handle is never used to read file bytes.
                            if (actual.Identity != fileIdentity || actual.Length != length ||
                                actual.Created != created || actual.Written != written || actual.Changed != changed ||
                                actual.Attributes != attributes ||
                                !string.Equals(LocalHandlePath.GetCanonicalPath(file), fullPath, StringComparison.Ordinal))
                            { counted.Skipped++; return; }

                            if (thumbnail) counted.Bytes += length;
                            (softwareRows ?? counted).Add(new TempPreviewRow(leaf, fullPath, TierLabel(rule), length,
                                new DateTimeOffset(DateTime.FromFileTimeUtc(written)))
                            {
                                Identity = new(parentIdentity, fileId, created, changed, attributes),
                                Witness = new(rule, parts.ToArray(), identity, parentNames.ToArray(), parentIds.ToArray(), ageDays)
                                    { ChromiumProfileIdentity = ChromiumRule(rule) ? profileIdentity : null, RoamingAnchorIdentity = roamingAnchor }
                            });
                        }
                        catch (RecoveryNative.FileLockException) { counted.Locked++; }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { counted.Skipped++; }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                token.ThrowIfCancellationRequested();
                counted.Miss(ScanIssue.IoError);
            }
            finally { DisposeParents(pins); }
        }

        // A browser started during the scan is still read-only; the recovery side checks again before rename.
        if (browser && canStage)
        {
            running = IsBrowserRunning(rule, token);
            canStage = running == false;
        }
        if (software) canStage = softwareCanStage;
        TempPreviewRow[] items = canStage && metadataOnlyNameFilter is null ? counted.Items() : [];
        var notes = new List<string>(3);
        if (thumbnail && metadataOnlyNameFilter is not null)
            notes.Add("只统计目录元数据，未核验缩略图是否被占用。");
        else if (running == true) notes.Add("浏览器正在运行，仅统计。请先关闭浏览器后再暂存。");
        else if (running is null) notes.Add("无法核验浏览器已关闭，仅统计。");
        if (softwareRunning) notes.Add("对应程序正在运行，相关来源只计大小，不可暂存。");
        if (softwareUnknown) notes.Add("无法核验部分程序已关闭，相关来源不可暂存。");
        if (counted.Issue != ScanIssue.None) notes.Add(TierIssue(counted.Issue) + "。");
        if (counted.Limited) notes.Add("达到扫描深度或条目上限，仅显示已统计的大小。");
        if (counted.ProfileWorkLimited) notes.Add("配置目录最多检查 1024 个条目，仅显示已统计的大小。");
        if (counted.ProfilesLimited) notes.Add("每个浏览器最多统计 32 个配置目录。");
        if (counted.RowsLimited) notes.Add("仅列出本分类最大的 700 个可暂存项。");
        bool incomplete = counted.Issue != ScanIssue.None || counted.Limited || counted.ProfileWorkLimited || counted.ProfilesLimited;
        if (!counted.Opened && !incomplete) notes.Add("未找到固定来源。");
        string quality = !incomplete ? "complete" :
            counted.Opened ? "partial" : "unknown";
        return (items, new(rule, TierSourcePath(rule),
            metadataOnlyNameFilter is null ? items.Length : canStage ? counted.EstimatedEligible : 0,
            metadataOnlyNameFilter is null ? items.Sum(item => (decimal)item.Bytes) : canStage ? counted.EstimatedEligibleBytes : 0,
            quality == "unknown" ? null : counted.Bytes, quality, counted.Locked, counted.Skipped, metadataOnlyNameFilter is null && canStage && counted.Opened,
            notes.Count == 0 ? null : string.Join(" ", notes))
        {
            BlockedByRunning = metadataOnlyNameFilter is null &&
                (softwareBlockedItems || running == true && counted.BlockableCount > 0)
        });
    }

    private (string[] Parts, DirectoryIdentity? ProfileIdentity, DirectoryIdentity? ProfileContainer)[] EnumerateOrigins(
        SafeFileHandle appData, TempSourceRule rule, RuleCounts counted, CancellationToken token)
    {
        if (CleanupRuleCatalog.IsCatalogRule(rule)) return CleanupRuleCatalog.ForRule(rule)
            .Select(root => (root.Parts.ToArray(), (DirectoryIdentity?)null, (DirectoryIdentity?)null)).ToArray();
        string[] prefix = GroupRoot(rule);
        if (!BrowserRule(rule)) return [(prefix, null, null)];

        // Read only direct names and IDs under the fixed local profile container.
        // No profiles.ini, Chromium Local State, browser preferences or file data.
        var pins = new List<SafeFileHandle>();
        try
        {
            using var profiles = OpenTierPath(appData, prefix, pins, list: true, token, out var issue);
            if (profiles is null)
            {
                if (issue != ScanIssue.Disappeared) counted.Miss(issue);
                return [];
            }
            if (LocalDirectory.GetIdentity(profiles) is not { } id)
            { counted.Miss(ScanIssue.IdentityUnavailable); return []; }
            var names = new List<LocalDirectory.Entry>();
            bool chromium = ChromiumRule(rule);
            int files = 0;
            issue = LocalDirectory.ReadContents(profiles, names, chromium ? (_, _) => files++ : null, token,
                captureIds: true, maxEntries: chromium ? ChromiumProfileEntryLimit : FirefoxProfileLimit);
            if (chromium)
            {
                if (issue == ScanIssue.IoError && names.Count + files >= ChromiumProfileEntryLimit)
                    counted.ProfileWorkLimited = true;
                else if (issue != ScanIssue.None) counted.Miss(issue);
                var candidates = new List<LocalDirectory.Entry>();
                foreach (var item in names)
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsChromiumProfile(item.Name)) continue;
                    if (item.Issue != ScanIssue.None || item.Id == default)
                    {
                        counted.Miss(item.Issue != ScanIssue.None ? item.Issue : ScanIssue.IdentityUnavailable);
                        continue;
                    }
                    candidates.Add(item);
                }
                counted.ProfilesLimited = candidates.Count > ChromiumProfileLimit;
                List<(string[], DirectoryIdentity?, DirectoryIdentity?)> result = [];
                foreach (var item in candidates.OrderBy(item => !EqualsComponent(item.Name, "Default"))
                    .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Name, StringComparer.Ordinal).Take(ChromiumProfileLimit))
                {
                    token.ThrowIfCancellationRequested();
                    DirectoryIdentity profile = new(id.VolumeSerial, item.Id);
                    result.Add(([.. prefix, item.Name, "Cache", "Cache_Data"], profile, id));
                    result.Add(([.. prefix, item.Name, "Code Cache"], profile, id));
                    result.Add(([.. prefix, item.Name, "GPUCache"], profile, id));
                }
                return result.ToArray();
            }
            if (issue != ScanIssue.None) counted.Miss(issue);
            return names.Where(item => item.Issue == ScanIssue.None && item.Id != default && IsDefaultFirefoxProfile(item.Name))
                .OrderBy(item => item.Name, StringComparer.Ordinal)
                .Select(item => (new[] { "Mozilla", "Firefox", "Profiles", item.Name, "cache2", "entries" },
                    (DirectoryIdentity?)new DirectoryIdentity(id.VolumeSerial, item.Id), (DirectoryIdentity?)null)).ToArray();
        }
        finally { DisposeParents(pins); }
    }

    private static TempPreviewRow[] OrderRows(IEnumerable<TempPreviewRow> rows) =>
        rows.OrderByDescending(row => row.Bytes).ThenBy(row => row.FullPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.FullPath, StringComparer.Ordinal).ToArray();

    private static void DisposeParents(List<SafeFileHandle> parents)
    {
        for (int i = parents.Count - 1; i >= 0; --i) parents[i].Dispose();
    }

    private sealed class RuleCounts
    {
        private static readonly IComparer<TempPreviewRow> Rank = Comparer<TempPreviewRow>.Create((left, right) =>
        {
            int size = left.Bytes.CompareTo(right.Bytes);
            if (size != 0) return size;
            int path = StringComparer.OrdinalIgnoreCase.Compare(right.FullPath, left.FullPath);
            return path != 0 ? path : StringComparer.Ordinal.Compare(right.FullPath, left.FullPath);
        });
        private readonly PriorityQueue<TempPreviewRow, TempPreviewRow> _rows = new(Rank);
        internal int Remaining = TierEntryLimit, Locked, Skipped, BlockableCount;
        internal bool Opened, Limited, RowsLimited, ProfilesLimited, ProfileWorkLimited;
        internal decimal Bytes;
        internal int EstimatedEligible;
        internal decimal EstimatedEligibleBytes;
        internal ScanIssue Issue;

        internal void Miss(ScanIssue issue)
        {
            Skipped++;
            Issue |= issue;
        }

        internal void Add(TempPreviewRow row)
        {
            if (_rows.Count < TierRowsPerRule) _rows.Enqueue(row, row);
            else
            {
                RowsLimited = true;
                Skipped++;
                if (Rank.Compare(row, _rows.Peek()) > 0) _rows.EnqueueDequeue(row, row);
            }
        }

        internal TempPreviewRow[] Items() => OrderRows(_rows.UnorderedItems.Select(value => value.Element));
    }
}
