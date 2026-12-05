using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record DesktopDiskInfo(
    [property: JsonPropertyName("systemRoot")] string? SystemRoot,
    [property: JsonPropertyName("freeBytes")] string? FreeBytes,
    [property: JsonPropertyName("totalBytes")] string? TotalBytes,
    [property: JsonPropertyName("fixedRoots")] string[] FixedRoots,
    [property: JsonPropertyName("knownFolders")] DesktopDiskShortcut[] KnownFolders);
internal sealed record DesktopDiskShortcut(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("path")] string Path);

internal sealed partial class DesktopDiskSession
{
    private static readonly Guid ProfileFolder = new("5e6c858f-0e22-4760-9afe-ea3317b67173");
    private static readonly Guid OneDriveFolder = new("a52bba46-e9e1-435f-b3d9-28daa648c0f6");
    private static readonly (string Kind, Guid Id)[] ShortcutFolders = [
        ("downloads", new("374de290-123f-4565-9164-39c4925e467b")),
        ("desktop", new("b4bfcc3a-db2c-424c-b029-7fe99a87c641")),
        ("documents", new("fdd39ad0-238f-46af-adb4-6c85480369c7")),
    ];

    private static DesktopDiskInfo ReadDiskInfo(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return new(null, null, null, [], []);
        uint mode = GetThreadErrorMode();
        if (!SetThreadErrorMode(mode | 1 /* SEM_FAILCRITICALERRORS */, out _))
            return new(null, null, null, [], []);
        try
        {
            return BuildDiskInfo(DiagnosticSystemReader.ReadDriveMask(), Environment.SystemDirectory,
                DiagnosticSystemReader.FindFixedRoot, DiagnosticSystemReader.ReadDrive, ReadKnownFolder, token);
        }
        finally { SetThreadErrorMode(mode, out _); }
    }

    internal static DesktopDiskInfo BuildDiskInfo(uint mask, string? systemDirectory,
        Func<char, string?> fixedDeviceRoot, Func<string, (ulong Free, ulong Total)?> readCapacity,
        Func<Guid, string?> readKnown, CancellationToken token)
    {
        var devices = new Dictionary<char, string>();
        var roots = new List<string>();
        for (int index = 0; index < 26; index++)
        {
            token.ThrowIfCancellationRequested();
            if ((mask & (1u << index)) == 0) continue;
            char drive = (char)('A' + index);
            if (fixedDeviceRoot(drive) is not { } device) continue;
            devices.Add(drive, device);
            roots.Add(drive + ":\\");
        }

        string? systemRoot = null, free = null, total = null;
        if (systemDirectory is { Length: >= 3 } && systemDirectory[1] == ':' && systemDirectory[2] == '\\' &&
            devices.TryGetValue(char.ToUpperInvariant(systemDirectory[0]), out var systemDevice))
        {
            token.ThrowIfCancellationRequested();
            systemRoot = char.ToUpperInvariant(systemDirectory[0]) + ":\\";
            if (readCapacity(systemDevice) is { Total: > 0 } cap && cap.Free <= cap.Total)
            {
                free = cap.Free.ToString(CultureInfo.InvariantCulture);
                total = cap.Total.ToString(CultureInfo.InvariantCulture);
            }
        }

        var shortcuts = new List<DesktopDiskShortcut>();
        token.ThrowIfCancellationRequested();
        string? profile = ShortcutPath(readKnown(ProfileFolder));
        if (profile is not null && devices.TryGetValue(profile[0], out var profileDevice))
        {
            token.ThrowIfCancellationRequested();
            string? cloud = ShortcutPath(readKnown(OneDriveFolder), rejectCloudNames: false);
            foreach (var (kind, id) in ShortcutFolders)
            {
                token.ThrowIfCancellationRequested();
                string? candidate = ShortcutPath(readKnown(id));
                // Only ordinary descendants of this user's profile are offered. A
                // custom redirection can still be selected manually, without probing it here.
                if (candidate is null || !candidate.StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase) ||
                    (cloud is not null && (candidate.Equals(cloud, StringComparison.OrdinalIgnoreCase) ||
                        candidate.StartsWith(cloud + "\\", StringComparison.OrdinalIgnoreCase))))
                    continue;
                if (PinShortcut(candidate, profileDevice, token) is { } canonical &&
                    string.Equals(fixedDeviceRoot(candidate[0]), profileDevice, StringComparison.Ordinal))
                    shortcuts.Add(new(kind, canonical));
            }
        }
        token.ThrowIfCancellationRequested();
        return new(systemRoot, free, total, [.. roots], [.. shortcuts]);
    }

    private static string? ReadKnownFolder(Guid id)
    {
        int result = SHGetKnownFolderPath(in id, 0x4000 /* KF_FLAG_DONT_VERIFY */, 0, out nint path);
        try { return result >= 0 && path != 0 ? Marshal.PtrToStringUni(path) : null; }
        finally { if (path != 0) Marshal.FreeCoTaskMem(path); }
    }

    internal static string? ReadCleanupDownloadsPath()
    {
        string? account = ShortcutPath(ReadKnownFolder(ProfileFolder));
        string? downloads = ShortcutPath(ReadKnownFolder(ShortcutFolders[0].Id));
        string? cloud = ShortcutPath(ReadKnownFolder(OneDriveFolder), rejectCloudNames: false);
        // A redirected Known Folder is deliberately not a deletion scope.
        return account is not null && downloads is not null &&
            downloads.Equals(account + "\\Downloads", StringComparison.OrdinalIgnoreCase) &&
            (cloud is null || (!downloads.Equals(cloud, StringComparison.OrdinalIgnoreCase) &&
                !downloads.StartsWith(cloud + "\\", StringComparison.OrdinalIgnoreCase))) ? downloads : null;
    }

    private static string? ShortcutPath(string? path, bool rejectCloudNames = true)
    {
        if (path is not { Length: > 3 and <= 1024 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return null;
        foreach (Rune rune in path.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format || rune.Value == 0xfffd)
                return null;
        string[] names = path[3..].Split('\\');
        if (names.Length > 32 || names.Any(name => !SafeShortcutSegment(name) ||
                (rejectCloudNames && (name.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase))))) return null;
        return char.ToUpperInvariant(path[0]) + path[1..];
    }

    private static bool SafeShortcutSegment(string name)
    {
        if (name.Length is < 1 or > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.AsSpan().ContainsAny("/:\"<>|?*")) return false;
        string stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    private static string? PinShortcut(string path, string deviceRoot, CancellationToken token)
    {
        List<SafeFileHandle> pins = [];
        try
        {
            token.ThrowIfCancellationRequested();
            // Device-root form is resolved before use: a change to the DOS letter
            // cannot redirect these opens. Retain every parent without delete share.
            var current = CreateFileW(deviceRoot, LocalDirectory.FileReadAttributes, 3, 0, 3,
                0x02000000 | 0x00200000 | 0x00100000, 0); // BACKUP_SEMANTICS, OPEN_REPARSE_POINT, OPEN_NO_RECALL
            pins.Add(current);
            if (current.IsInvalid || LocalDirectory.CheckDirectory(current, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(current) is not { } root) return null;
            foreach (string name in path[3..].Split('\\'))
            {
                token.ThrowIfCancellationRequested();
                var child = LocalDirectory.OpenRelative(current, name, LocalDirectory.FileReadAttributes,
                    3, 1, 0, out _, refuseReparse: true);
                if (child is null) return null;
                pins.Add(child);
                if (LocalDirectory.CheckDirectory(child, recovery: true) != ScanIssue.None ||
                    LocalDirectory.GetIdentity(child) is not { } id || id.VolumeSerial != root.VolumeSerial) return null;
                current = child;
            }
            token.ThrowIfCancellationRequested();
            string? canonical = LocalHandlePath.GetCanonicalPath(current);
            return string.Equals(canonical, path, StringComparison.OrdinalIgnoreCase) ? ShortcutPath(canonical) : null;
        }
        finally { for (int index = pins.Count - 1; index >= 0; index--) pins[index].Dispose(); }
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
