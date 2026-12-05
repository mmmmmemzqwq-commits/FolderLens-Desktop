using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record CleanupLargeAppAdvisorRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("bytes")] string? Bytes,
    [property: JsonPropertyName("quality")] string Quality,
    [property: JsonPropertyName("reason")] string? Reason);

internal sealed record CleanupLargeAppAdvisorReply(
    [property: JsonPropertyName("rows")] CleanupLargeAppAdvisorRow[] Rows);

internal static class CleanupLargeAppAdvisor
{
    private const int EntryLimit = 100_000, DirectoryLimit = 8_192, DepthLimit = 8, PathLimit = 1_024;
    private static readonly (string Id, string Folder)[] Targets =
        [("wechat", "WeChat Files"), ("wechatNew", "xwechat_files"), ("qq", "Tencent Files")];
    private static readonly Guid ProfileFolder = new("5e6c858f-0e22-4760-9afe-ea3317b67173");
    private static readonly Guid DocumentsFolder = new("fdd39ad0-238f-46af-adb4-6c85480369c7");
    private static readonly Guid OneDriveFolder = new("a52bba46-e9e1-435f-b3d9-28daa648c0f6");
    private static readonly SemaphoreSlim Worker = new(1, 1);
    private const string UnsafeDocuments = "未核验本机常规「文档」目录；不统计重定向或云同步位置。";
    private const string UnsafeTarget = "目录不存在，或无法核验为普通本机目录。";
    private const string NoData = "未能安全统计此目录的逻辑体积。";
    private const string PartialData = "仅统计已核验部分；有跳过的项目或已达到统计上限。";
    private const string TimeoutData = "只读统计超时；仅展示已核验的体积下限。";

    internal static Task<CleanupLargeAppAdvisorReply> ReadAsync(CancellationToken token) =>
        ReadBoundedAsync(ReadCurrentUser, TimeSpan.FromSeconds(15), token);

    internal static async Task<CleanupLargeAppAdvisorReply> ReadBoundedAsync(
        Func<CancellationToken, Action<int, decimal>, CleanupLargeAppAdvisorReply> read, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Worker.Wait(0, token))
            return UnknownAll("上次只读统计尚未结束，请稍后重试。");
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken workerToken = abandon.Token;
        var progress = new ProgressSnapshot();
        // A slow native metadata call cannot hold up the bridge or spawn further workers.
        // Keep the slot until that call actually returns, even when the caller has timed out.
        var task = Task.Run(() =>
        {
            try { return read(workerToken, progress.Report); }
            catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
            { return UnknownAll("只读统计已取消。"); }
            finally { Worker.Release(); }
        });
        try
        {
            var result = await task.WaitAsync(timeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (TimeoutException)
        {
            token.ThrowIfCancellationRequested();
            return progress.AtDeadline();
        }
        finally { abandon.Cancel(); }
    }

    // Publish aggregate bytes only, after walking an identity-checked directory.
    // A timeout reply cannot offer a path without the final identity re-read.
    private sealed class ProgressSnapshot
    {
        private readonly decimal?[] _bytes = new decimal?[Targets.Length];
        private readonly object _gate = new();
        private bool _sealed;

        internal void Report(int index, decimal total)
        {
            lock (_gate)
            {
                if (!_sealed) _bytes[index] = total;
            }
        }

        internal CleanupLargeAppAdvisorReply AtDeadline()
        {
            lock (_gate)
            {
                _sealed = true;
                return new(Targets.Select((target, index) => _bytes[index] is { } known
                    ? new CleanupLargeAppAdvisorRow(target.Id, null, known.ToString(CultureInfo.InvariantCulture), "partial", TimeoutData)
                    : Unknown(target.Id, "只读统计超时，未能核验此目录的体积。")).ToArray());
            }
        }
    }

    private static CleanupLargeAppAdvisorReply ReadCurrentUser(CancellationToken token, Action<int, decimal> report)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return UnknownAll(UnsafeDocuments);
        uint errorMode = GetThreadErrorMode();
        if (!SetThreadErrorMode(errorMode | 1 /* SEM_FAILCRITICALERRORS */, out _))
            return UnknownAll(UnsafeDocuments);
        try
        {
            string? profile = ReadKnown(ProfileFolder);
            token.ThrowIfCancellationRequested();
            string? documents = ReadKnown(DocumentsFolder);
            token.ThrowIfCancellationRequested();
            return ReadLocated(profile, documents, ReadKnown(OneDriveFolder), token, report: report);
        }
        finally { SetThreadErrorMode(errorMode, out _); }
    }

    // Known Folder paths are hints, never traversal authority. Operate from the
    // pinned physical volume and exact current-profile Documents hierarchy only.
    internal static CleanupLargeAppAdvisorReply ReadLocated(string? profile, string? documents, string? cloud,
        CancellationToken token, int maxEntries = EntryLimit, int maxDirectories = DirectoryLimit, int maxDepth = DepthLimit,
        Action<int, decimal>? report = null)
    {
        token.ThrowIfCancellationRequested();
        profile = OrdinaryPath(profile);
        documents = OrdinaryPath(documents);
        cloud = OrdinaryPath(cloud, rejectCloudNames: false);
        if (profile is null || documents is null || documents.Length > PathLimit - 1 - Targets.Max(t => t.Folder.Length) ||
            !documents.Equals(profile + "\\Documents", StringComparison.OrdinalIgnoreCase) ||
            IsCloud(documents, cloud) || DiagnosticSystemReader.FindFixedRoot(documents[0]) is not { } deviceRoot)
            return UnknownAll(UnsafeDocuments);

        using var volume = CreateFileW(deviceRoot, LocalDirectory.FileReadAttributes, 3, 0, 3,
            0x02000000 | 0x00200000 | 0x00100000, 0); // BACKUP_SEMANTICS, OPEN_REPARSE_POINT, OPEN_NO_RECALL
        if (!Verify(volume, documents[..3], null, out var volumeIdentity))
            return UnknownAll(UnsafeDocuments);

        List<SafeFileHandle> pins = [];
        try
        {
            SafeFileHandle parent = volume;
            DirectoryIdentity documentsIdentity = default;
            string canonicalPath = documents[..3];
            foreach (string name in documents[3..].Split('\\'))
            {
                token.ThrowIfCancellationRequested();
                canonicalPath = Path.Join(canonicalPath, name);
                var found = OpenDirectory(parent, name, list: false);
                if (found is null) return UnknownAll(UnsafeDocuments);
                pins.Add(found); // Keep each ancestor without delete share while using subsequent names.
                if (!Verify(found, canonicalPath, volumeIdentity.VolumeSerial, out documentsIdentity))
                    return UnknownAll(UnsafeDocuments);
                parent = found;
            }

            var rows = new CleanupLargeAppAdvisorRow[Targets.Length];
            var measuredTargets = new List<(int Index, SafeFileHandle Handle, DirectoryIdentity Identity)>(Targets.Length);
            for (int index = 0; index < Targets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var (id, folder) = Targets[index];
                string path = Path.Join(canonicalPath, folder);
                if (IsCloud(path, cloud)) { rows[index] = Unknown(id, UnsafeTarget); continue; }
                using var hinted = OpenDirectory(parent, folder, list: false);
                if (hinted is null || !Verify(hinted, path, volumeIdentity.VolumeSerial, out var identity))
                { rows[index] = Unknown(id, UnsafeTarget); continue; }
                var target = OpenDirectory(parent, folder, list: true);
                if (target is null) { rows[index] = Unknown(id, UnsafeTarget); continue; }
                pins.Add(target);
                if (!Verify(target, path, volumeIdentity.VolumeSerial, out var listed) || listed != identity)
                { rows[index] = Unknown(id, UnsafeTarget); continue; }

                int targetIndex = index;
                var observed = new SizeReader(cloud, identity.VolumeSerial,
                    Math.Clamp(maxEntries, 1, EntryLimit), Math.Clamp(maxDirectories, 1, DirectoryLimit),
                    Math.Clamp(maxDepth, 0, DepthLimit), token,
                    report is null ? null : total => report(targetIndex, total));
                observed.Walk(target, path, depth: 0);
                token.ThrowIfCancellationRequested();
                if (observed.Partial && !observed.HasFiles)
                    rows[index] = Unknown(id, NoData);
                else
                {
                    rows[index] = new(id, path, observed.Bytes.ToString(CultureInfo.InvariantCulture),
                        observed.Partial ? "partial" : "complete", observed.Partial ? PartialData : null);
                    measuredTargets.Add((index, target, identity));
                }
            }
            token.ThrowIfCancellationRequested();
            if (!string.Equals(DiagnosticSystemReader.FindFixedRoot(documents[0]), deviceRoot, StringComparison.Ordinal) ||
                !Verify(parent, canonicalPath, volumeIdentity.VolumeSerial, out var finish) || finish != documentsIdentity)
                return UnknownAll(UnsafeDocuments);
            foreach (var (index, target, identity) in measuredTargets)
            {
                token.ThrowIfCancellationRequested();
                if (!Verify(target, rows[index].Path!, volumeIdentity.VolumeSerial, out var after) || after != identity)
                    rows[index] = Unknown(rows[index].Id, UnsafeTarget);
            }
            return new(rows);
        }
        finally { for (int i = pins.Count - 1; i >= 0; i--) pins[i].Dispose(); }
    }

    private sealed class SizeReader(string? cloud, ulong volume, int entries, int directories, int maxDepth,
        CancellationToken token, Action<decimal>? report)
    {
        internal decimal Bytes { get; private set; }
        internal bool Partial { get; private set; }
        internal bool HasFiles { get; private set; }

        internal void Walk(SafeFileHandle pinned, string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            directories--;
            var children = new List<LocalDirectory.Entry>();
            var issue = LocalDirectory.ReadContents(pinned, children, null, token, captureIds: true,
                metadata: (name, bytes, attributes, _, _, _, fileIssue, _) =>
                {
                    entries--;
                    if (fileIssue != ScanIssue.None || (attributes & FileAttributes.Device) != 0 ||
                        !SafeSegment(name, rejectCloudNames: true))
                    { Partial = true; return; }
                    HasFiles = true;
                    Bytes += bytes;
                    report?.Invoke(Bytes);
                }, maxEntries: entries, rejectCloudEntries: true);
            entries -= children.Count;
            Partial |= issue != ScanIssue.None;
            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                if (depth >= maxDepth || directories <= 0 || entries <= 0) { Partial = true; break; }
                if (child.Issue != ScanIssue.None || child.Id == default || !SafeSegment(child.Name, rejectCloudNames: true) ||
                    path.Length + 1 + child.Name.Length > PathLimit)
                { Partial = true; continue; }
                string childPath = Path.Join(path, child.Name);
                if (IsCloud(childPath, cloud)) { Partial = true; continue; }
                using var next = OpenDirectory(pinned, child.Name, list: true);
                if (next is null || !Verify(next, childPath, volume, out var listed) || listed.File != child.Id)
                { Partial = true; continue; }
                Walk(next, childPath, depth + 1);
            }
        }
    }

    private static SafeFileHandle? OpenDirectory(SafeFileHandle parent, string name, bool list) =>
        LocalDirectory.OpenRelative(parent, name, LocalDirectory.FileReadAttributes | (list ? 1u : 0u),
            3 /* hold name, no delete share */, 1 /* FILE_OPEN */, 1 /* directory only */,
            out _, refuseReparse: true);

    private static bool Verify(SafeFileHandle handle, string expected, ulong? volume, out DirectoryIdentity identity)
    {
        identity = default;
        if (handle.IsInvalid || LocalDirectory.CheckDirectory(handle, recovery: true) != ScanIssue.None ||
            LocalDirectory.GetIdentity(handle) is not { } actual || (volume is not null && actual.VolumeSerial != volume) ||
            !string.Equals(LocalHandlePath.GetCanonicalPath(handle), expected, StringComparison.OrdinalIgnoreCase)) return false;
        identity = actual;
        return true;
    }

    private static string? OrdinaryPath(string? path, bool rejectCloudNames = true)
    {
        if (path is not { Length: > 3 and <= PathLimit } || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\') return null;
        string[] names = path[3..].Split('\\');
        if (names.Length > 32 || names.Any(name => !SafeSegment(name, rejectCloudNames))) return null;
        return char.ToUpperInvariant(path[0]) + path[1..];
    }

    private static bool SafeSegment(ReadOnlySpan<char> name, bool rejectCloudNames)
    {
        if (name.Length is < 1 or > 255 || name[^1] is '.' or ' ' || name.ContainsAny("\\/:\"<>|?*")) return false;
        foreach (Rune rune in name.EnumerateRunes())
            if (rune.Value == 0xfffd || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                return false;
        if (rejectCloudNames && (name.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase))) return false;
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(stem.Length == 4 && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
            stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) && "0123456789¹²³".Contains(stem[3]));
    }

    private static bool IsCloud(string path, string? cloud) => cloud is not null &&
        (path.Equals(cloud, StringComparison.OrdinalIgnoreCase) || path.StartsWith(cloud + "\\", StringComparison.OrdinalIgnoreCase));

    private static CleanupLargeAppAdvisorRow Unknown(string id, string reason) => new(id, null, null, "unknown", reason);
    private static CleanupLargeAppAdvisorReply UnknownAll(string reason) => new(Targets.Select(t => Unknown(t.Id, reason)).ToArray());

    private static string? ReadKnown(Guid id)
    {
        int result = SHGetKnownFolderPath(in id, 0x4000 /* KF_FLAG_DONT_VERIFY */, 0, out nint path);
        try { return result >= 0 && path != 0 ? Marshal.PtrToStringUni(path) : null; }
        finally { if (path != 0) Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetThreadErrorMode();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint previous);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
}
