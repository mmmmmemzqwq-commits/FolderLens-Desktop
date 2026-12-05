using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record InstalledApp(string Name, string Publisher, long? SizeBytes, string Source)
{
    internal InstalledAppRegistrationId? RegistrationId { get; init; }
    internal InstalledAppUninstallRegistration? UninstallRegistration { get; init; }
    internal ModernAppRegistration? ModernRegistration { get; init; }
    internal string? DisplayVersion { get; init; }
    internal DateOnly? InstallDate { get; init; }
    internal string? IconDataUrl { get; init; }
}
internal sealed record InstalledAppRegistrationId(InstalledAppsCatalog.CatalogSource Source, string SubKey);
internal sealed record InstalledAppUninstallRegistration(
    InstalledAppRegistrationId Id, string Name, string? Publisher, string? UninstallString, string? InstallLocation,
    uint? WindowsInstaller, uint? NoRemove, uint? SystemComponent, string? ParentKeyName, string? ReleaseType)
{
    internal string? DisplayIcon { get; init; }
    internal string? DisplayVersion { get; init; }
}
internal sealed record InstalledInventory(IReadOnlyList<InstalledApp> Items, IReadOnlyList<string> Notes);

internal static partial class InstalledAppsCatalog
{
    private const int MaxEntriesPerSource = 2048, MaxSubKeyChars = 255, MaxValueChars = 1024, MaxDisplayChars = 256;
    private const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, MoreData = 234, NoMoreItems = 259;
    private const int LinkNotFollowed = 4395; // ERROR_REPARSE_POINT_ENCOUNTERED
    private const uint OpenLink = 0x8, QueryValue = 0x1, EnumerateSubKeys = 0x8, View64 = 0x100, View32 = 0x200;
    private const uint ReadControl = 0x20000;
    private const uint RegSz = 1, RegExpandSz = 2, RegDword = 4;
    private static readonly string[] UninstallPath = ["SOFTWARE", "Microsoft", "Windows", "CurrentVersion", "Uninstall"];
    private static readonly HashSet<string> UpdateTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Update", "Hotfix", "Security Update", "Critical Update", "Update Rollup", "Service Pack",
    };

    internal enum CatalogSource { CurrentUser, LocalMachine64, LocalMachine32, LocalMachine }
    private enum KeyProtection { None, Legacy, SignedVendor }
    internal sealed record Registration(string? Name, string? Publisher, uint? EstimatedSizeKiB,
        uint? SystemComponent = null, string? ParentKeyName = null, string? ReleaseType = null)
    {
        internal InstalledAppRegistrationId? Id { get; init; }
        internal InstalledAppUninstallRegistration? Uninstall { get; init; }
        internal string? DisplayVersion { get; init; }
        internal string? InstallDate { get; init; }
        internal string? DisplayIcon { get; init; }
    }
    internal sealed record SourceRead(IReadOnlyList<Registration> Entries, string? Note = null);

    internal static InstalledInventory Read(CancellationToken token)
    {
        var classic = Read(Environment.Is64BitOperatingSystem, ReadRegistrySource, token, loadIcons: true);
        var modern = ModernAppCatalog.Read(token);
        return new(Sort(classic.Items.Concat(modern.Items)), classic.Notes.Concat(modern.Notes).ToArray());
    }

    internal static InstalledInventory Read(bool hasWowViews, Func<CatalogSource, CancellationToken, SourceRead> readSource,
        CancellationToken token, bool loadIcons = false)
    {
        var items = new List<InstalledApp>();
        var notes = new List<string>();
        int iconBudget = 32;

        // On Windows 11 x64 this HKCU\Software path is shared (not below a redirected Classes subkey).
        // The HKLM\Software path is redirected; keep its views separate and label registrations accordingly.
        ReadSource(CatalogSource.CurrentUser, "当前用户 · HKCU（共享视图）");
        if (hasWowViews)
        {
            ReadSource(CatalogSource.LocalMachine64, "所有用户 · HKLM（64 位视图）");
            ReadSource(CatalogSource.LocalMachine32, "所有用户 · HKLM（32 位视图）");
        }
        else
            ReadSource(CatalogSource.LocalMachine, "所有用户 · HKLM");

        token.ThrowIfCancellationRequested();
        var sorted = Sort(items);
        token.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(sorted), Array.AsReadOnly(notes.ToArray()));

        void ReadSource(CatalogSource source, string label)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                SourceRead data = readSource(source, token);
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(data.Note))
                    notes.Add($"{label}：{data.Note}");
                int count = 0;
                foreach (Registration row in data.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (count++ == MaxEntriesPerSource)
                    {
                        notes.Add($"{label}：只显示部分结果（达到条目上限）。");
                        break;
                    }
                    if (!IsVisible(row.SystemComponent, row.ParentKeyName, row.ReleaseType))
                        continue;
                    string name = Display(row.Name, "");
                    if (name.Length == 0) continue;
                    long? sizeBytes = row.EstimatedSizeKiB is uint kib and > 0 ? (long)kib * 1024 : null;
                    items.Add(new(name, Display(row.Publisher, "未知"), sizeBytes, label)
                    {
                        RegistrationId = row.Id,
                        UninstallRegistration = row.Uninstall,
                        DisplayVersion = ModernAppCatalog.Label(row.DisplayVersion),
                        InstallDate = ParseInstallDate(row.InstallDate),
                        IconDataUrl = ReadIcon(row.DisplayIcon)
                    });
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
            {
                string reason = ex is IOException ? "注册表读取中断" : "没有读取权限";
                notes.Add($"{label}：未能完整读取（{reason}）。");
            }
            token.ThrowIfCancellationRequested();
        }

        string? ReadIcon(string? registered)
        {
            if (!loadIcons || iconBudget <= 0 || InstalledAppSmallIcon.PathFromRegistration(registered) is not { } path) return null;
            iconBudget--;
            return InstalledAppSmallIcon.ReadCandidate(path, token);
        }
    }

    private static InstalledApp[] Sort(IEnumerable<InstalledApp> items) => items
        .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(item => item.Source, StringComparer.Ordinal)
        .ThenBy(item => item.Name, StringComparer.Ordinal)
        .ThenBy(item => item.Publisher, StringComparer.Ordinal)
        .ThenBy(item => item.SizeBytes).ToArray();

    internal static DateOnly? ParseInstallDate(string? text) =>
        DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    internal static Registration ReadRegistration(Func<string, string?> readText, Func<string, uint?> readDword) =>
        new(readText("DisplayName"), readText("Publisher"), readDword("EstimatedSize"), readDword("SystemComponent"),
            readText("ParentKeyName"), readText("ReleaseType"));

    internal static bool IsVisible(uint? component, string? parent, string? release) =>
        component.GetValueOrDefault() == 0 && string.IsNullOrWhiteSpace(parent) &&
        (release is null || !UpdateTypes.Contains(release.Trim()));

    internal static uint? DecodeDword(uint type, ReadOnlySpan<byte> data) =>
        type == RegDword && data.Length == sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(data) : null;

    internal static InstalledInventory ReadDiagnosticRegistry(CancellationToken token) =>
        Read(Environment.Is64BitOperatingSystem, (source, stop) => ReadRegistrySource(source, stop, metadataOnly: true), token);

    private static SourceRead ReadRegistrySource(CatalogSource source, CancellationToken token) =>
        ReadRegistrySource(source, token, metadataOnly: false);

    private static unsafe SourceRead ReadRegistrySource(CatalogSource source, CancellationToken token, bool metadataOnly)
    {
        var (hive, view) = SourceHandles(source);
        int status = OpenRoot(hive, view, token, out var root);
        if (root is null)
            return new([], status switch
            {
                FileNotFound or PathNotFound => "未找到卸载登记路径。",
                AccessDenied => "未读取（没有读取权限）。",
                LinkNotFollowed => "未读取（未跟随注册表链接）。",
                _ => "未读取（注册表访问失败）。",
            });

        using (root)
        {
            var rows = new List<Registration>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int unread = 0;
            string? note = null;
            char* nameBuffer = stackalloc char[MaxSubKeyChars + 1];
            for (uint index = 0; index <= MaxEntriesPerSource; ++index)
            {
                token.ThrowIfCancellationRequested();
                uint length = MaxSubKeyChars + 1;
                status = RegEnumKeyExW(root, index, nameBuffer, ref length, 0, 0, 0, 0);
                if (status == NoMoreItems) break;
                if (index == MaxEntriesPerSource)
                {
                    note = "只显示部分结果（达到条目上限）。";
                    break;
                }
                if (status == MoreData || (status == 0 && length > MaxSubKeyChars))
                {
                    ++unread;
                    continue;
                }
                if (status != 0)
                {
                    note = "未能完整读取（枚举中断）。";
                    break;
                }

                string name = new(nameBuffer, 0, (int)length);
                if (!IsSingleComponent(name))
                {
                    ++unread;
                    continue;
                }
                // Enumerating a changing source can repeat an index's former key. Never dedupe display names.
                if (!seen.Add(name)) continue;
                using var child = OpenComponent(root.DangerousGetHandle(), name, QueryValue | view, out _);
                GC.KeepAlive(root);
                if (child is null)
                {
                    ++unread;
                    continue;
                }

                var metadata = new RegistryMetadata(child, token);
                Registration row = metadataOnly
                    ? ReadRegistration(metadata.ReadText, metadata.ReadDword) with { InstallDate = metadata.ReadText("InstallDate", optional: true) }
                    : ReadBoundRegistration(metadata, new(source, name));
                if (metadata.HadDisplayFailure) ++unread;
                if (!metadata.CouldNotClassify) rows.Add(row);
            }
            if (unread != 0)
                note += $"有 {unread} 个条目被跳过或未能完整读取（条目不可访问、疑似链接或字段超过长度上限等）。";
            return new(rows, note);
        }
    }

    internal static InstalledAppUninstallRegistration? ReadUninstallRegistration(
        InstalledAppRegistrationId id, CancellationToken token) => ReadExact(id, KeyProtection.None, token);

    internal static bool IsMachineProtectedRegistration(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        // For unsigned uninstallers, the registration must itself be machine-protected.
        return registration.Id.Source != CatalogSource.CurrentUser &&
            ReadExact(registration.Id, KeyProtection.Legacy, token) == registration;
    }

    internal static bool IsSignedVendorProtectedRegistration(InstalledAppUninstallRegistration registration,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (registration.Id.Source == CatalogSource.CurrentUser) return false;
        using var identity = WindowsIdentity.GetCurrent();
        var terminalSid = new SecurityIdentifier(WellKnownSidType.TerminalServerSid, null);
        bool localToken = identity.Groups is { } groups && !groups.Contains(terminalSid);
        return ReadExact(registration.Id, KeyProtection.SignedVendor, token, localToken) == registration;
    }

    private static InstalledAppUninstallRegistration? ReadExact(InstalledAppRegistrationId id,
        KeyProtection protection, CancellationToken token, bool localToken = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(id.Source) || !IsSingleComponent(id.SubKey) ||
            (id.Source != CatalogSource.CurrentUser &&
                (Environment.Is64BitOperatingSystem == (id.Source == CatalogSource.LocalMachine))))
            return null;
        var (hive, view) = SourceHandles(id.Source);
        _ = OpenRoot(hive, view, token, out var root, protection, localToken);
        using var owningRoot = root;
        if (root is null) return null;
        uint access = QueryValue | view | (protection != KeyProtection.None ? ReadControl : 0);
        using var child = OpenComponent(root.DangerousGetHandle(), id.SubKey, access, out _);
        GC.KeepAlive(root);
        return child is null || (protection != KeyProtection.None && !HasMachineProtectedKey(child, protection, true, localToken))
            ? null : ReadBoundRegistration(new(child, token), id).Uninstall;
    }

    private static (nint Hive, uint View) SourceHandles(CatalogSource source) =>
        (source == CatalogSource.CurrentUser ? unchecked((int)0x80000001) : unchecked((int)0x80000002),
            source switch { CatalogSource.LocalMachine64 => View64, CatalogSource.LocalMachine32 => View32, _ => 0 });

    private static Registration ReadBoundRegistration(RegistryMetadata metadata, InstalledAppRegistrationId id)
    {
        Registration row = ReadRegistration(metadata.ReadText, metadata.ReadDword) with { Id = id };
        if (metadata.HadDisplayFailure || metadata.InvalidValue || row.Name is not { Length: > 0 } ||
            !IsVisible(row.SystemComponent, row.ParentKeyName, row.ReleaseType))
            return row;

        metadata.ReadingUninstall = true;
        row = row with
        {
            DisplayVersion = metadata.ReadText("DisplayVersion", optional: true),
            InstallDate = metadata.ReadText("InstallDate", optional: true),
            DisplayIcon = metadata.ReadText("DisplayIcon", optional: true)
        };
        // Windows Installer itself stores literal "MsiExec.exe /I{GUID}" as REG_EXPAND_SZ.
        // Read the exact stored characters for either string type; never expand variables.
        string? command = metadata.ReadText("UninstallString");
        string? location = metadata.ReadText("InstallLocation");
        uint? installer = metadata.ReadDword("WindowsInstaller");
        uint? noRemove = metadata.ReadDword("NoRemove");
        if (metadata.InvalidValue || string.IsNullOrWhiteSpace(command) || noRemove.GetValueOrDefault() != 0)
            return row;

        // Optional corroboration only: malformed icon data cannot authorize a new route,
        // nor invalidate a registration independently proven by a different route.
        return row with
        {
            Uninstall = new(id, row.Name, row.Publisher, command, location, installer, noRemove,
                row.SystemComponent, row.ParentKeyName, row.ReleaseType)
            {
                DisplayIcon = row.DisplayIcon,
                DisplayVersion = row.DisplayVersion
            }
        };
    }

    private static int OpenRoot(nint hive, uint view, CancellationToken token, out SafeRegistryHandle? result,
        KeyProtection protection = KeyProtection.None, bool localToken = false)
    {
        result = null;
        SafeRegistryHandle? parent = null;
        try
        {
            for (int index = 0; index < UninstallPath.Length; ++index)
            {
                token.ThrowIfCancellationRequested();
                uint access = QueryValue | view | (protection != KeyProtection.None ? ReadControl : 0);
                if (index == UninstallPath.Length - 1) access |= EnumerateSubKeys;
                var child = OpenComponent(parent?.DangerousGetHandle() ?? hive, UninstallPath[index], access, out int status);
                parent?.Dispose();
                parent = child;
                if (child is null) return status;
                if (protection != KeyProtection.None &&
                    !HasMachineProtectedKey(child, protection, false, localToken, index == UninstallPath.Length - 1))
                    return AccessDenied;
            }
            result = parent;
            parent = null;
            return 0;
        }
        finally { parent?.Dispose(); }
    }

    private static bool HasMachineProtectedKey(SafeRegistryHandle handle, KeyProtection protection, bool leaf, bool localToken,
        bool isUninstallRoot = false)
    {
        try
        {
            using var alias = new SafeRegistryHandle(handle.DangerousGetHandle(), ownsHandle: false);
            using var key = RegistryKey.FromHandle(alias);
            const int mutation = (int)(RegistryRights.SetValue | RegistryRights.CreateSubKey |
                RegistryRights.Delete | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership) | 0x20; // KEY_CREATE_LINK
            var security = key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            return protection == KeyProtection.SignedVendor
                ? InstalledAppsMachineAcl.IsProtectedVendorRegistration(security, leaf, localToken, isUninstallRoot)
                : InstalledAppsMachineAcl.IsProtected(security, mutation);
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
        finally { GC.KeepAlive(handle); }
    }

    private static unsafe SafeRegistryHandle? OpenComponent(nint parent, string name, uint access, out int status)
    {
        // Only open one component, never a concatenated pathname. No operation is allowed to follow a link.
        status = RegOpenKeyExW(parent, name, OpenLink, access, out var key);
        if (status == 0)
        {
            // Probe the reserved link marker only. Never obtain the stored target string.
            uint length = 0;
            int queried = RegQueryValueExW(key, "SymbolicLinkValue", 0, out _, null, ref length);
            if (queried == FileNotFound) return key;
            status = queried is 0 or MoreData ? LinkNotFollowed : queried;
        }
        key?.Dispose();
        return null;
    }

    private static bool IsSingleComponent(string name)
    {
        if (name.Length is < 1 or > MaxSubKeyChars || name is "." or ".." || name.AsSpan().ContainsAny('\\', '/'))
            return false;
        foreach (Rune rune in name.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        return true;
    }

    private static string Display(string? raw, string fallback)
    {
        if (string.IsNullOrEmpty(raw)) return fallback;
        var text = new StringBuilder(Math.Min(raw.Length, MaxDisplayChars));
        bool truncated = false;
        foreach (Rune rune in raw.EnumerateRunes())
        {
            if (text.Length + rune.Utf16SequenceLength > MaxDisplayChars) { truncated = true; break; }
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                text.Append(' ');
            else
                text.Append(rune.ToString());
        }
        string display = text.ToString().Trim();
        return display.Length == 0 ? fallback : truncated ? display + "…" : display;
    }

    private sealed class RegistryMetadata(SafeRegistryHandle key, CancellationToken token)
    {
        internal bool ReadingUninstall { get; set; }
        internal bool HadDisplayFailure { get; private set; }
        internal bool InvalidValue { get; private set; }
        internal bool CouldNotClassify { get; private set; }

        internal string? ReadText(string field) => ReadText(field, optional: false);

        internal unsafe string? ReadText(string field, bool optional)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> data = stackalloc byte[(MaxValueChars + 1) * sizeof(char)];
            uint length = (uint)data.Length;
            int result;
            uint type;
            fixed (byte* pointer = data)
                result = RegQueryValueExW(key, field, 0, out type, pointer, ref length);
            if (result == FileNotFound) return null;
            if (result != 0 || length > data.Length) { if (!optional) Failed(field); return null; }
            if (type is not (RegSz or RegExpandSz))
            {
                if (!optional) InvalidValue = true;
                return null;
            }
            if ((length & 1) != 0) { if (!optional) Failed(field); return null; }
            // Use text as registered, including literal %VARIABLE% text; never expand or interpret it.
            string text = Encoding.Unicode.GetString(data[..(int)length]).TrimEnd('\0');
            if (text.Length > MaxValueChars || text.Contains('\0')) { if (!optional) Failed(field); return null; }
            return text;
        }

        internal unsafe uint? ReadDword(string field)
        {
            token.ThrowIfCancellationRequested();
            // EstimatedSize is display-only. A malformed size is unknown, not an
            // invalid uninstall registration; eligibility DWORDs still fail closed.
            bool optionalSize = string.Equals(field, "EstimatedSize", StringComparison.Ordinal);
            Span<byte> data = stackalloc byte[sizeof(uint)];
            uint length = (uint)data.Length;
            int result;
            uint type;
            fixed (byte* pointer = data)
                result = RegQueryValueExW(key, field, 0, out type, pointer, ref length);
            if (result == FileNotFound) return null;
            if (result != 0 || length > data.Length)
            {
                if (!optionalSize) Failed(field);
                return null;
            }
            uint? value = DecodeDword(type, data[..(int)length]);
            if (!value.HasValue && !optionalSize) InvalidValue = true;
            return value;
        }

        private void Failed(string field)
        {
            InvalidValue = true;
            if (ReadingUninstall) return;
            HadDisplayFailure = true;
            if (field is "SystemComponent" or "ParentKeyName" or "ReleaseType") CouldNotClassify = true;
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint key, string subKey, uint options, uint requested, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern unsafe int RegEnumKeyExW(SafeRegistryHandle key, uint index, char* name, ref uint nameLength,
        nint reserved, nint keyClass, nint keyClassLength, nint lastWriteTime);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out uint type,
        byte* data, ref uint dataLength);
}
