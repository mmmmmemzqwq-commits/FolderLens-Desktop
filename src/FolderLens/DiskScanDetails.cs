using System.Collections.Concurrent;

namespace FolderLens;

internal enum DiskFileCategory { Video, Archive, Installer, Audio, Image, Document, Other }

internal static class DiskFileCategories
{
    internal static readonly string[] Names = ["video", "archive", "installer", "audio", "image", "document", "other"];

    internal static DiskFileCategory Classify(ReadOnlySpan<char> name) =>
        Path.GetExtension(name).ToString().ToLowerInvariant() switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v" or ".mpeg" or ".mpg" or ".ts" or ".m2ts" =>
                DiskFileCategory.Video,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst" or ".iso" or ".img" or ".vhd" or ".vhdx" or ".wim" =>
                DiskFileCategory.Archive,
            ".exe" or ".msi" or ".msp" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".apk" or ".dmg" or ".pkg" or ".deb" or ".rpm" =>
                DiskFileCategory.Installer,
            ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" or ".opus" or ".wma" or ".aiff" =>
                DiskFileCategory.Audio,
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".tiff" or ".tif" or ".heic" or ".raw" or ".svg" or ".avif" =>
                DiskFileCategory.Image,
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".rtf" or ".odt" or ".ods" or ".odp" =>
                DiskFileCategory.Document,
            _ => DiskFileCategory.Other
        };
}

internal sealed record ScanDirectoryRoute(string Path, DirectoryIdentity Identity, ScanDirectoryRoute? Parent);
internal sealed record ScannedLargeFile(string Name, string FullPath, long Bytes, DiskFileCategory Category,
    ScanDirectoryRoute? Parent, DirectoryIdentity? Identity);
internal readonly record struct DiskCategoryTotals(decimal Bytes, long FileCount);
internal sealed record CachedDiskEntry(string Name, bool IsDirectory, decimal? Bytes, ScanIssue Issues, DirectoryIdentity? Identity)
{
    internal FolderRow AsRow(string parent) => new(Name, Path.Join(parent, Name), Bytes, Issues, Identity, IsDirectory);
}
internal sealed record CachedDiskDirectory(CachedDiskEntry[] Rows, string? Failure);

internal sealed class DiskScanDetails(
    Dictionary<DirectoryIdentity, CachedDiskDirectory> cache, ScannedLargeFile[][] tops,
    DiskCategoryTotals[] categories)
{
    private readonly HashSet<DirectoryIdentity> _invalidated = [];
    internal IReadOnlyList<ScannedLargeFile> Top(int bucket) => tops[bucket];
    internal IReadOnlyList<DiskCategoryTotals> Categories => categories;
    internal bool IsInvalidated(DirectoryIdentity identity) => _invalidated.Contains(identity);
    internal void Invalidate(DirectoryIdentity identity) => _invalidated.Add(identity);
    internal bool TryGet(DirectoryIdentity identity, out CachedDiskDirectory? node) => cache.TryGetValue(identity, out node);
    internal int CachedSlots => cache.Count + cache.Values.Sum(x => x.Rows.Length);
}

internal sealed class DiskScanBuilder
{
    internal const int CacheDepth = 4;
    internal const int CacheNodeRows = 1500;
    internal const int CacheSlots = 24_000;
    private readonly ConcurrentDictionary<DirectoryIdentity, CachedDiskDirectory> _cache = new();
    private readonly DiskScanMetrics _totals = new();
    private int _slots;

    private bool Claim()
    {
        for (int prior; (prior = Volatile.Read(ref _slots)) < CacheSlots;)
            if (Interlocked.CompareExchange(ref _slots, prior + 1, prior) == prior) return true;
        return false;
    }

    internal CacheDraft? Draft(DirectoryIdentity? identity, int depth) =>
        identity is { } id && depth <= CacheDepth && Claim() ? new CacheDraft(this, id) : null;

    internal void Merge(DiskScanMetrics branch)
    {
        lock (_totals) _totals.Merge(branch);
    }

    internal void RootFile(FolderRow row, ScanDirectoryRoute? route)
    {
        if (row.Bytes is { } bytes && row.Issues == ScanIssue.None)
            _totals.Add(row.Name, Path.GetDirectoryName(row.FullPath)!, (long)bytes, route, row.Identity);
    }

    internal DiskScanDetails Finish() => new(new Dictionary<DirectoryIdentity, CachedDiskDirectory>(_cache), _totals.TopLists(), _totals.Categories.ToArray());

    internal sealed class CacheDraft(DiskScanBuilder owner, DirectoryIdentity identity)
    {
        private List<CachedDiskEntry>? _rows = [];

        internal void Add(CachedDiskEntry entry)
        {
            if (_rows is not { } rows) return;
            if (rows.Count >= CacheNodeRows || !owner.Claim())
            {
                // Never return a truncated cache node as if it were the complete listing.
                Interlocked.Add(ref owner._slots, -(1 + rows.Count));
                _rows = null;
                return;
            }
            rows.Add(entry);
        }

        internal void Seal(ScanIssue enumerationIssue)
        {
            if (_rows is not { } rows) return;
            var sorted = rows.OrderByDescending(r => r.Bytes)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.Ordinal).ToArray();
            string? failure = enumerationIssue == ScanIssue.None ? null :
                "当前目录的条目列表不完整：" + FolderScanner.Describe(enumerationIssue);
            if (!owner._cache.TryAdd(identity, new(sorted, failure)))
                Interlocked.Add(ref owner._slots, -(1 + rows.Count));
            _rows = null;
        }
    }
}

internal sealed class DiskScanMetrics
{
    internal const int Limit = 100;
    private const int Buckets = 8;
    private static readonly IComparer<ScannedLargeFile> Rank = Comparer<ScannedLargeFile>.Create((left, right) =>
    {
        int order = left.Bytes.CompareTo(right.Bytes);
        if (order != 0) return order;
        order = StringComparer.OrdinalIgnoreCase.Compare(right.FullPath, left.FullPath);
        return order != 0 ? order : StringComparer.Ordinal.Compare(right.FullPath, left.FullPath);
    });

    private readonly PriorityQueue<ScannedLargeFile, ScannedLargeFile>?[] _heaps = new PriorityQueue<ScannedLargeFile, ScannedLargeFile>?[Buckets];
    internal DiskCategoryTotals[] Categories { get; } = new DiskCategoryTotals[Buckets - 1];

    internal void Add(ReadOnlySpan<char> name, string parent, long bytes, ScanDirectoryRoute? route, DirectoryIdentity? identity)
    {
        DiskFileCategory category = DiskFileCategories.Classify(name);
        int group = (int)category;
        var prior = Categories[group];
        Categories[group] = new(prior.Bytes + bytes, prior.FileCount + 1);
        int categoryBucket = group + 1;
        if (!MayRank(0, bytes) && !MayRank(categoryBucket, bytes)) return;
        string local = name.ToString();
        var candidate = new ScannedLargeFile(local, Path.Join(parent, local), bytes, category, route, identity);
        Offer(0, candidate);
        Offer(categoryBucket, candidate);
    }

    private bool MayRank(int bucket, long bytes) =>
        _heaps[bucket] is not { Count: Limit } heap || bytes >= heap.Peek().Bytes;

    private void Offer(int bucket, ScannedLargeFile file)
    {
        var heap = _heaps[bucket] ??= new PriorityQueue<ScannedLargeFile, ScannedLargeFile>(Rank);
        if (heap.Count < Limit)
            heap.Enqueue(file, file);
        else if (Rank.Compare(file, heap.Peek()) > 0)
            heap.EnqueueDequeue(file, file);
    }

    internal void Merge(DiskScanMetrics other)
    {
        for (int i = 0; i < Categories.Length; ++i)
        {
            Categories[i] = new(Categories[i].Bytes + other.Categories[i].Bytes,
                Categories[i].FileCount + other.Categories[i].FileCount);
        }
        for (int i = 0; i < _heaps.Length; ++i)
        {
            if (other._heaps[i] is not { } heap) continue;
            foreach (var file in heap.UnorderedItems)
                Offer(i, file.Element);
        }
    }

    internal ScannedLargeFile[][] TopLists() =>
        _heaps.Select(heap => heap is null ? [] : heap.UnorderedItems.Select(x => x.Element)
            .OrderByDescending(x => x, Rank).ToArray()).ToArray();
}
