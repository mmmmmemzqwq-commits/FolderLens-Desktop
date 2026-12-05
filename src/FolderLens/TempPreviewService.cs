using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record TempPreviewRow(string Name, string FullPath, string Source, long Bytes,
    DateTimeOffset LastWriteUtc)
{
    internal TempPreviewFileIdentity? Identity { get; init; }
    internal TempPreviewWitness? Witness { get; init; }
}

internal readonly record struct TempPreviewFileIdentity(DirectoryIdentity Source, FileId File,
    long CreationFileTime, long ChangeFileTime, FileAttributes Attributes);

internal sealed record TempPreviewResult(IReadOnlyList<TempPreviewRow> Items, string? Failure = null)
{
    internal IReadOnlyList<TempPreviewGroup> Groups { get; init; } = [];
}

internal sealed partial class TempPreviewService
{
    private const string SourceLabel = "当前用户 Temp";
    private const FileAttributes ExcludedAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden |
        FileAttributes.System | FileAttributes.Device | FileAttributes.Directory | FileAttributes.ReparsePoint |
        FileAttributes.Offline | (FileAttributes)(0x40000 | 0x400000); // recall-on-open / recall-on-data-access
    private static readonly TimeSpan MinimumAge = TimeSpan.FromDays(7);
    private static readonly long MaximumFileTime = DateTimeOffset.MaxValue.ToFileTime();
    private static readonly Guid LocalAppDataId = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
    private static readonly Guid RoamingAppDataId = new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D");

    private readonly string? _localAppData;
    private readonly string? _testTempPath;
    private readonly string? _testRoamingAppData;
    private readonly bool _useWindowsPaths;
    private readonly TimeProvider _clock;
    private readonly Func<TempSourceRule, bool?>? _browserRunning;
    private readonly Func<IReadOnlyList<string>, bool?>? _softwareRunning;

    internal TempPreviewService() : this(GetLocalAppData(defaultLocation: true), "")
    {
        _useWindowsPaths = true;
    }

    // The app never supplies a user-configurable scope. Only tests inject fixture paths.
    internal TempPreviewService(string localAppData, string actualTempPath, TimeProvider? clock = null,
        Func<TempSourceRule, bool?>? browserRunning = null, string? roamingAppData = null,
        Func<IReadOnlyList<string>, bool?>? softwareRunning = null)
    {
        _localAppData = NormalizeScopePath(localAppData);
        _testTempPath = NormalizeScopePath(actualTempPath);
        _testRoamingAppData = NormalizeScopePath(roamingAppData);
        _clock = clock ?? TimeProvider.System;
        _browserRunning = browserRunning;
        _softwareRunning = softwareRunning;
        SourcePath = _localAppData is { Length: > 3 } ? Path.Join(_localAppData, "Temp") : "";
    }

    internal string SourcePath { get; }
    internal DateTimeOffset UtcNow => _clock.GetUtcNow();

    internal TempPreviewResult Scan(CancellationToken token, Action<string>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var retainedParents = new List<SafeFileHandle>();
        try
        {
            DateTimeOffset scanUtc = _clock.GetUtcNow();
            progress?.Invoke("正在核验当前用户的固定临时目录…");
            token.ThrowIfCancellationRequested();
            string? failure = CheckScope(out string? actualPath);
            if (failure is not null)
                return new([], failure);

            // Pin the complete no-follow handle chain until validation and enumeration have finished.
            using var directory = LocalDirectory.OpenPath(SourcePath, list: true, token, out var issue, retainedParents);
            if (directory is null)
                return Unavailable(issue);
            var identity = LocalDirectory.GetIdentity(directory);
            if (identity is null)
                return Unavailable(ScanIssue.IdentityUnavailable);
            if (!string.Equals(LocalHandlePath.GetCanonicalPath(directory), SourcePath, StringComparison.OrdinalIgnoreCase) ||
                !MatchesDirectory(actualPath!, identity.Value, token))
                return new([], "无法确认 Windows 临时目录与固定来源为同一个本机目录。");

            var rows = new List<TempPreviewRow>();
            progress?.Invoke("正在仅读取固定临时目录的直属条目元数据…");
            issue = LocalDirectory.ReadContents(directory, children: null, file: null, token, captureIds: true,
                metadata: Consider);
            if (issue != ScanIssue.None)
                return new([], "临时目录条目读取不完整，未生成预览。");

            var sorted = rows.OrderByDescending(row => row.Bytes)
                .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

            token.ThrowIfCancellationRequested();
            failure = CheckScope(out actualPath);
            if (failure is not null)
                return new([], failure);
            using var atPath = LocalDirectory.OpenPath(SourcePath, list: true, token, out issue);
            if (atPath is null)
                return Unavailable(issue);
            if (LocalDirectory.GetIdentity(atPath) != identity ||
                !MatchesDirectory(actualPath!, identity.Value, token))
                return Unavailable(ScanIssue.Changed);

            token.ThrowIfCancellationRequested();
            return new(Array.AsReadOnly(sorted));

            void Consider(ReadOnlySpan<char> name, long length, FileAttributes attributes, long creationFileTime,
                long lastWriteFileTime, long changeFileTime, ScanIssue fileIssue, FileId fileId)
            {
                // Reject by metadata and the borrowed name span before allocating a candidate row.
                if (fileIssue != ScanIssue.None || !IsCandidateName(name) || !HasCandidateAttributes(attributes) ||
                    !IsOldEnough(lastWriteFileTime, scanUtc))
                    return;
                string fileName = name.ToString();
                rows.Add(new(fileName, Path.Join(SourcePath, fileName), SourceLabel, length,
                    new DateTimeOffset(DateTime.FromFileTimeUtc(lastWriteFileTime)))
                {
                    Identity = fileId == default ? null
                        : new(identity.Value, fileId, creationFileTime, changeFileTime, attributes)
                });
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException
            or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return new([], "无法核验或读取固定临时目录：" + exception.Message);
        }
        finally
        {
            for (int i = retainedParents.Count - 1; i >= 0; --i)
                retainedParents[i].Dispose();
        }
    }

    internal static bool IsCandidateName(ReadOnlySpan<char> name) =>
        Path.GetExtension(name).Equals(".tmp", StringComparison.OrdinalIgnoreCase) &&
        !name.ContainsAny("\\/:*?\"<>|") && !name.ContainsAnyInRange('\0', '\u001f');

    internal static bool HasCandidateAttributes(FileAttributes attributes) => (attributes & ExcludedAttributes) == 0;

    internal static bool IsOldEnough(long lastWriteFileTime, DateTimeOffset now) =>
        lastWriteFileTime > 0 && lastWriteFileTime <= MaximumFileTime &&
        now - new DateTimeOffset(DateTime.FromFileTimeUtc(lastWriteFileTime)) >= MinimumAge;

    // The caller owns and keeps all these handles alive through the eventual name change.
    internal SafeFileHandle OpenSourceForRecovery(List<SafeFileHandle> parents)
    {
        if (CheckScope(out _) is string failure)
            throw new IOException(failure);
        if (!LocalDirectory.IsFixedDrive(SourcePath))
            throw new IOException("只支持固定本机 NTFS 磁盘。");
        var directory = LocalDirectory.OpenPath(SourcePath, list: false, default, out var issue, parents)
            ?? throw new IOException(Unavailable(issue).Failure);
        try
        {
            VerifyRecoverySource(directory);
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal void VerifyRecoverySource(SafeFileHandle directory)
    {
        if (CheckScope(out string? actualPath) is string failure)
            throw new IOException(failure);
        if (LocalDirectory.GetIdentity(directory) is not { } id ||
            !string.Equals(LocalHandlePath.GetCanonicalPath(directory), SourcePath, StringComparison.OrdinalIgnoreCase) ||
            !MatchesDirectory(actualPath!, id, default))
            throw new IOException("无法确认当前 Temp 与固定来源是同一个本机目录。");
    }

    internal SafeFileHandle OpenAppDataForRecovery(List<SafeFileHandle> parents)
    {
        if (CheckAppDataScope() is string failure)
            throw new IOException(failure);
        if (!LocalDirectory.IsFixedDrive(_localAppData!))
            throw new IOException("只支持固定本机 NTFS 磁盘。");
        var directory = LocalDirectory.OpenPath(_localAppData!, list: false, default, out var issue, parents)
            ?? throw new IOException("无法打开当前用户的固定本地应用数据目录：" + issue);
        if (string.Equals(LocalHandlePath.GetCanonicalPath(directory), _localAppData, StringComparison.OrdinalIgnoreCase))
            return directory;
        directory.Dispose();
        throw new IOException("无法确认当前用户的固定本地应用数据目录。");
    }

    private string? CheckScope(out string? actualPath)
    {
        actualPath = null;
        if (CheckAppDataScope() is string failure)
            return failure;

        actualPath = _useWindowsPaths ? NormalizeScopePath(GetWindowsTempPath()) : _testTempPath;
        return string.Equals(actualPath, SourcePath, StringComparison.OrdinalIgnoreCase)
            ? null : "Windows 当前临时目录不是固定的本地应用数据 Temp，未读取。";
    }

    private string? CheckAppDataScope()
    {
        if (SourcePath.Length == 0)
            return "无法确定当前用户的固定临时目录。";
        return _useWindowsPaths &&
            !string.Equals(NormalizeScopePath(GetLocalAppData(defaultLocation: false)), _localAppData,
                StringComparison.Ordinal)
            ? "当前用户的本地应用数据目录已重定向或无法核验。" : null;
    }

    private bool MatchesDirectory(string actualPath, DirectoryIdentity expected, CancellationToken token)
    {
        if (string.Equals(actualPath, SourcePath, StringComparison.Ordinal))
            return true;
        // Per-directory Windows case sensitivity can make case-only spellings different objects.
        using var actual = LocalDirectory.OpenPath(actualPath, list: false, token, out _);
        return actual is not null && LocalDirectory.GetIdentity(actual) == expected;
    }

    private static string? NormalizeScopePath(string? input)
    {
        if (input is null || input.Length <= 3 || input.Length > 32767 ||
            !char.IsAsciiLetter(input[0]) || input[1] != ':' || input[2] != '\\')
            return null;

        // Do not resolve dot segments, aliases, or other spellings that would require a path lookup.
        string path = input[^1] == '\\' ? input[..^1] : input;
        var components = path.AsSpan(3);
        foreach (Range range in components.Split('\\'))
        {
            var component = components[range];
            if (component.IsEmpty || component[^1] is '.' or ' ' ||
                component.ContainsAny("/:<>|\"?*") || component.ContainsAnyInRange('\0', '\u001f'))
                return null;
        }
        return char.ToUpperInvariant(path[0]) + path[1..];
    }

    private static unsafe string GetWindowsTempPath()
    {
        // Use the same Win32 path lookup as Path.GetTempPath, without its subsequent
        // short-name expansion (which might traverse an unverified path containing '~').
        Span<char> buffer = stackalloc char[261]; // Win32 maximum: MAX_PATH + 1
        fixed (char* pointer = buffer)
        {
            uint length = GetTempPath2W((uint)buffer.Length, pointer);
            return length > 0 && length < buffer.Length ? buffer[..(int)length].ToString() : "";
        }
    }

    private static string GetLocalAppData(bool defaultLocation) => GetKnownAppData(LocalAppDataId, defaultLocation);

    private static string GetKnownAppData(Guid folder, bool defaultLocation)
    {
        // DONT_VERIFY is a path lookup only, never CREATE. Read the real and non-redirected
        // KnownFolder paths rather than trusting LOCALAPPDATA or deriving a path from TEMP.
        const uint dontVerify = 0x4000;
        const uint defaultPathNotParentRelative = 0x0400 | 0x0200;
        int result = SHGetKnownFolderPath(in folder,
            dontVerify | (defaultLocation ? defaultPathNotParentRelative : 0), 0, out nint path);
        try
        {
            return result == 0 ? Marshal.PtrToStringUni(path) ?? "" : "";
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    private static TempPreviewResult Unavailable(ScanIssue issue) => new([], issue switch
    {
        ScanIssue.AccessDenied => "没有权限读取固定临时目录，或目录正被占用。",
        ScanIssue.Disappeared => "固定临时目录不存在或已无法访问。",
        ScanIssue.SkippedLink or ScanIssue.Offline => "固定临时目录或其上级包含链接、重解析点或脱机项。",
        ScanIssue.Changed => "固定临时目录在读取期间发生变化，请重试。",
        _ => "无法确认固定临时目录为可读取的本机普通目录。"
    });

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe uint GetTempPath2W(uint bufferLength, char* buffer);
}
