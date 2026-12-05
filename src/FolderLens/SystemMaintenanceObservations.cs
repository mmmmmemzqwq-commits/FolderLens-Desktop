using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record MaintenanceHibernation(string State, string? Bytes, string Battery, string Mode = "unknown");
internal sealed record MaintenanceComponentAnalysis(string? EstimatedBytes, bool? Recommended);

internal static class SystemMaintenanceObservations
{
    private const int MaxOutputChars = 64 * 1024;
    private const string Windows = @"C:\Windows";
    private const uint PinDirectory = 0x02000000 | 0x00200000 | 0x00100000; // DIRECTORY, OPEN_REPARSE_POINT, OPEN_NO_RECALL
    private const uint UnsafeFileAttributes = 0x10 | 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000;
    private static readonly MaintenanceComponentAnalysis UnknownDism = new(null, null);

    internal static MaintenanceHibernation ReadHibernation()
    {
        if (!OperatingSystem.IsWindows()) return new("unknown", null, "unknown");
        bool haveStatus = GetSystemPowerStatus(out var status);
        string battery = DecodeBattery(haveStatus, status.BatteryFlag);
        using var root = OpenSystemVolume(out var device, out var identity);
        if (root is null) return new("unknown", null, battery);
        var result = ReadHibernationMetadata(root, identity, battery);
        bool haveCapabilities = GetPwrCapabilities(out var capability);
        return SameSystemVolume(root, device, identity)
            ? result with { Mode = DecodeHiberMode(result.State, haveCapabilities, capability.HiberFilePresent, capability.HiberFileType) }
            : new("unknown", null, battery);
    }

    internal static string DecodeBattery(bool success, byte flag) => !success ? "unknown" : flag switch
    {
        128 => "absent",
        <= 15 => "present", // 0 is normal charge, not 'no battery'; 1, 2, 4, 8 are bit flags.
        _ => "unknown",   // Includes 255 and undocumented/conflicting bits.
    };

    // Public WinSDK HIBERFILE_TYPE_NONE / REDUCED / FULL values. No size heuristic,
    // registry access, or PowerCfg fallback if the two observations disagree.
    internal static string DecodeHiberMode(string state, bool success, byte filePresent, byte fileType) =>
        (state, success, filePresent, fileType) switch
        {
            ("absent", true, 0, 0) => "none",
            ("present", true, 1, 1) => "reduced",
            ("present", true, 1, 2) => "full",
            _ => "unknown"
        };

    internal static MaintenanceHibernation ReadHibernationMetadata(SafeFileHandle root, DirectoryIdentity identity, string battery)
    {
        MaintenanceHibernation unknown = new("unknown", null, battery);
        if (LocalDirectory.GetIdentity(root) != identity) return unknown;
        // Attribute-only, no FILE_READ_DATA, no sharing bypass, and no traversal of the final object.
        using var file = LocalDirectory.OpenRelative(root, "hiberfil.sys", LocalDirectory.FileReadAttributes,
            1 | 2 | 4, 1 /* FILE_OPEN */, 0x40 /* FILE_NON_DIRECTORY_FILE */, out int error, refuseReparse: true);
        if (file is null) return error == 2 && LocalDirectory.GetIdentity(root) == identity
            ? new("absent", null, battery) : unknown;
        if (!GetAttributes(file, 9 /* FileAttributeTagInfo */, out var attributes, 8) ||
            (attributes.Attributes & UnsafeFileAttributes) != 0 ||
            LocalDirectory.GetIdentity(file) is not { } child || child.VolumeSerial != identity.VolumeSerial ||
            !GetStandard(file, 1 /* FileStandardInfo */, out var standard, 24) || standard.EndOfFile < 0 ||
            standard.NumberOfLinks != 1 || standard.DeletePending != 0 || standard.Directory != 0 ||
            LocalDirectory.GetIdentity(root) != identity)
            return unknown;
        return new("present", standard.EndOfFile.ToString(CultureInfo.InvariantCulture), battery);
    }

    internal static (string Volume, ulong Free)? ReadCapacity()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var root = OpenSystemVolume(out var device, out var identity);
        if (root is null || DiagnosticSystemReader.ReadDrive(device) is not { Total: > 0 } stats ||
            stats.Free > stats.Total || !SameSystemVolume(root, device, identity)) return null;
        return (device + "|" + identity.VolumeSerial.ToString("X16", CultureInfo.InvariantCulture), stats.Free);
    }

    private static SafeFileHandle? OpenSystemVolume(out string device, out DirectoryIdentity identity)
    {
        device = ""; identity = default;
        if (DiagnosticSystemReader.FindFixedRoot('C') is not { } volume) return null;

        // Pin the physical root, then compare its Windows directory to the kernel-owned
        // SystemRoot object. Neither a session DOS alias nor an environment variable can
        // establish that this is the actual running Windows installation.
        using var systemRoot = CreateFileW(@"\\?\GLOBALROOT\SystemRoot", LocalDirectory.FileReadAttributes,
            3, 0, 3, PinDirectory, 0);
        if (systemRoot.IsInvalid || LocalDirectory.CheckDirectory(systemRoot, recovery: true) != ScanIssue.None ||
            !string.Equals(LocalHandlePath.GetCanonicalPath(systemRoot), Windows, StringComparison.OrdinalIgnoreCase) ||
            LocalDirectory.GetIdentity(systemRoot) is not { } systemId) return null;
        var root = CreateFileW(volume, LocalDirectory.FileReadAttributes | 0x20 /* traverse */, 3, 0, 3, PinDirectory, 0);
        try
        {
            if (root.IsInvalid || LocalDirectory.CheckDirectory(root, recovery: true) != ScanIssue.None ||
                !string.Equals(LocalHandlePath.GetCanonicalPath(root), @"C:\", StringComparison.OrdinalIgnoreCase) ||
                LocalDirectory.GetIdentity(root) is not { } volumeId || volumeId.VolumeSerial != systemId.VolumeSerial) return null;
            using var fixedWindows = LocalDirectory.OpenChild(root, "Windows", list: false, out _, holdName: true);
            if (fixedWindows is null || LocalDirectory.CheckDirectory(fixedWindows, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(fixedWindows) != systemId || !SameSystemVolume(root, volume, volumeId)) return null;
            device = volume; identity = volumeId;
            var pinned = root;
            root = null;
            return pinned;
        }
        finally { root?.Dispose(); }
    }

    private static bool SameSystemVolume(SafeFileHandle volume, string expectedDevice, DirectoryIdentity expectedIdentity) =>
        string.Equals(DiagnosticSystemReader.FindFixedRoot('C'), expectedDevice, StringComparison.OrdinalIgnoreCase) &&
        LocalDirectory.GetIdentity(volume) == expectedIdentity;

    internal static MaintenanceComponentAnalysis ParseDism(string? output)
    {
        if (string.IsNullOrWhiteSpace(output) || output.Length > MaxOutputChars) return UnknownDism;
        decimal? backups = null, cache = null;
        bool? recommended = null;
        bool seenBackups = false, seenCache = false, seenRecommendation = false;
        foreach (var range in output.AsSpan().SplitAny("\r\n"))
        {
            var line = output.AsSpan()[range].Trim().TrimStart('\ufeff');
            if (IsCommonError(line)) return UnknownDism;
            int separator = line.IndexOfAny(':', '：');
            if (separator < 0) continue;
            var field = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (EqualsAny(field, "Backups and Disabled Features", "备份和禁用的功能", "备份和已禁用的功能"))
            {
                if (seenBackups) return UnknownDism;
                seenBackups = true;
                backups = ReadQuantity(value);
            }
            else if (EqualsAny(field, "Cache and Temporary Data", "缓存和临时数据"))
            {
                if (seenCache) return UnknownDism;
                seenCache = true;
                cache = ReadQuantity(value);
            }
            else if (EqualsAny(field, "Component Store Cleanup Recommended", "推荐使用组件存储清理", "建议的组件存储清理",
                "建议清理组件存储", "是否建议清理组件存储"))
            {
                if (seenRecommendation) return UnknownDism;
                seenRecommendation = true;
                recommended = EqualsAny(value, "Yes", "是") ? true : EqualsAny(value, "No", "否") ? false : null;
            }
        }
        // DISM's rounded fields describe overhead, not the number of bytes cleanup will reclaim.
        decimal? estimate = backups is { } a && cache is { } b && a + b <= long.MaxValue ? decimal.Round(a + b, 0) : null;
        return new(estimate?.ToString(CultureInfo.InvariantCulture), recommended);
    }

    private static decimal? ReadQuantity(ReadOnlySpan<char> value)
    {
        int end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] == '.')) end++;
        if (end == 0 || end > 22 || !char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[end - 1]) ||
            !decimal.TryParse(value[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number)) return null;
        var unit = value[end..].Trim();
        decimal multiplier = EqualsAny(unit, "B", "byte", "bytes", "字节") ? 1 :
            EqualsAny(unit, "KB", "KiB") ? 1_024 : EqualsAny(unit, "MB", "MiB") ? 1_048_576 :
            EqualsAny(unit, "GB", "GiB") ? 1_073_741_824 : EqualsAny(unit, "TB", "TiB") ? 1_099_511_627_776 : 0;
        return multiplier > 0 && number <= long.MaxValue / multiplier ? number * multiplier : null;
    }

    internal static string ParseCompact(string? output)
    {
        if (string.IsNullOrWhiteSpace(output) || output.Length > MaxOutputChars) return "unknown";
        string? result = null;
        foreach (var range in output.AsSpan().SplitAny("\r\n"))
        {
            var line = output.AsSpan()[range].Trim().TrimStart('\ufeff');
            if (IsCommonError(line) || StartsAny(line, "Cannot query system's Compact state", "无法查询系统的压缩状态")) return "unknown";
            string? state = StartsAny(line, "The system is not in the Compact state", "系统未处于 Compact 状态", "系统不处于 Compact 状态",
                "系统未处于压缩状态", "系统不处于压缩状态") ? "disabled" :
                StartsAny(line, "The system is in the Compact state", "系统处于 Compact 状态", "系统处于压缩状态") ? "enabled" : null;
            if (state is null) continue;
            if (result is not null && result != state) return "unknown";
            result = state;
        }
        return result ?? "unknown";
    }

    internal static bool HasPowerCfgError(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        if (output.Length > MaxOutputChars) return true;
        foreach (var range in output.AsSpan().SplitAny("\r\n"))
        {
            var line = output.AsSpan()[range].Trim().TrimStart('\ufeff');
            if (IsCommonError(line) || StartsAny(line, "Unable to perform operation", "Hibernation failed", "无法执行操作",
                "无法执行该操作", "休眠失败", "The following items are preventing hibernation", "以下项目正在阻止此系统休眠",
                "下列项目使此系统的休眠操作无法执行", "没有报告说明休眠无法执行")) return true;
        }
        return false;
    }

    private static bool IsCommonError(ReadOnlySpan<char> line) => StartsAny(line, "Error:", "Error :", "错误:", "错误：", "错误 :",
        "Access is denied", "拒绝访问", "Elevated permissions are required", "需要提升权限才能运行", "无法访问");

    private static bool EqualsAny(ReadOnlySpan<char> value, params ReadOnlySpan<string> options)
    {
        foreach (var option in options)
            if (value.Equals(option, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    private static bool StartsAny(ReadOnlySpan<char> value, params ReadOnlySpan<string> options)
    {
        foreach (var option in options)
            if (value.StartsWith(option, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        internal byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        internal uint BatteryLifeTime, BatteryFullLifeTime;
    }
    // SYSTEM_POWER_CAPABILITIES in the Windows 10+ SDK (WinNT.h): byte-sized
    // fields through offset 31, then three 8-byte battery scales and five DWORD enums.
    [StructLayout(LayoutKind.Explicit, Size = 76)]
    private struct PowerCapabilities
    {
        [FieldOffset(8)] internal byte HiberFilePresent;
        [FieldOffset(22)] internal byte HiberFileType;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal uint Attributes, Tag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StandardFileInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint NumberOfLinks;
        internal byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)] private static extern bool GetPwrCapabilities(out PowerCapabilities capability);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetAttributes(SafeFileHandle file, uint info,
        out AttributeTag attributes, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetStandard(SafeFileHandle file, uint info,
        out StandardFileInfo standard, uint size);
}
