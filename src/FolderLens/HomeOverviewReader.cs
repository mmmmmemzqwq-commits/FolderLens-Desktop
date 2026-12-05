using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace FolderLens;

internal sealed record HomeOverview(HomeDrive[] Drives, HomeMemory Memory, string? WindowsName);
internal sealed record HomeDrive(string Root, string? Label, string? FreeBytes, string? TotalBytes, bool IsSystem);
internal sealed record HomeMemory(string? TotalBytes, uint? UsedPercent);

internal static class HomeOverviewReader
{
    internal const string Operation = "home.overview";
    private const uint FailCriticalErrors = 0x1;

    internal static void ValidateArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any())
            throw new ArgumentException("首页概览不接受参数。");
    }

    internal static HomeOverview Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return new([], new(null, null), null);
        // Never ask the user to insert a disk or unlock a volume from this background read.
        // The temporary error mode applies only to this worker thread.
        uint originalMode = GetThreadErrorMode();
        bool quiet = SetThreadErrorMode(originalMode | FailCriticalErrors, out _);
        try
        {
            string? windows = ReadWindowsName();
            string? systemDirectory;
            try { systemDirectory = Environment.SystemDirectory; }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            { systemDirectory = null; }
            return Build(quiet ? DiagnosticSystemReader.ReadDriveMask() : 0, systemDirectory, windows,
                DiagnosticSystemReader.ReadPhysicalMemory(), DiagnosticSystemReader.FindFixedRoot,
                DiagnosticSystemReader.ReadDrive, ReadLabel, token);
        }
        finally
        {
            if (quiet) SetThreadErrorMode(originalMode, out _);
        }
    }

    internal static HomeOverview Build(uint mask, string? systemDirectory, string? windows,
        (ulong Bytes, uint Load)? memory, Func<char, string?> fixedRoot,
        Func<string, (ulong Free, ulong Total)?> readCapacity, Func<string, string?> readLabel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        char? system = SystemLetter(systemDirectory);
        List<HomeDrive> drives = [];
        for (int i = 0; i < 26; i++)
        {
            token.ThrowIfCancellationRequested();
            if ((mask & (1u << i)) == 0) continue;
            char letter = (char)('A' + i);
            // The resolver returns a verified fixed *device* path, never a
            // DOS alias. Both queries reuse the same local binding.
            if (fixedRoot(letter) is not { } deviceRoot) continue;
            token.ThrowIfCancellationRequested();
            var capacity = readCapacity(deviceRoot);
            token.ThrowIfCancellationRequested();
            string? label = SafeLabel(readLabel(deviceRoot));
            (string? free, string? total) = capacity is { Total: > 0 } candidate && candidate.Free <= candidate.Total
                ? (Exact(candidate.Free), Exact(candidate.Total)) : (null, null);
            drives.Add(new(letter + ":\\", label, free, total, letter == system));
        }
        token.ThrowIfCancellationRequested();
        return new([.. drives], new(memory is { Bytes: > 0 } physical ? Exact(physical.Bytes) : null,
            memory is { Load: <= 100 } loaded ? loaded.Load : null), windows);
    }

    private static char? SystemLetter(string? directory)
    {
        if (directory is not { Length: >= 3 } || !char.IsAsciiLetter(directory[0]) ||
            directory[1] != ':' || directory[2] != '\\') return null;
        return char.ToUpperInvariant(directory[0]);
    }

    private static string Exact(ulong bytes) => bytes.ToString(CultureInfo.InvariantCulture);

    private static string? SafeLabel(string? label)
    {
        if (label is null) return null;
        label = label.Trim();
        if (label.Length is < 1 or > 64 || label.AsSpan().ContainsAny('\u0000', ':', '\\') ||
            label.AsSpan().ContainsAny('/', '@')) return null;
        foreach (var item in label.EnumerateRunes())
            if (System.Text.Rune.GetUnicodeCategory(item) is UnicodeCategory.Control or UnicodeCategory.Format ||
                item.Value == 0xfffd) return null;
        return label;
    }

    private static string? ReadLabel(string deviceRoot)
    {
        var name = new char[261];
        // Only the label buffer is supplied. Serial, filesystem flags and names
        // are deliberately not queried or retained by the home view.
        if (!GetVolumeInformationW(deviceRoot, name, (uint)name.Length, 0, 0, 0, 0, 0)) return null;
        int end = name.AsSpan().IndexOf('\0');
        return end > 0 ? new string(name, 0, end) : null;
    }

    private static string? ReadWindowsName()
    {
        var version = new OsVersion { Size = (uint)Marshal.SizeOf<OsVersion>() };
        return RtlGetVersion(ref version) == 0 && version.Platform == 2
            ? WindowsName(version.Major, version.Minor, version.Build, version.ProductType) : null;
    }

    internal static string? WindowsName(uint major, uint minor, uint build, byte productType) =>
        (major, minor, build, productType) switch
        {
            (10, 0, >= 10240, 2 or 3) => "Windows Server",
            (10, 0, >= 22000, 1) => "Windows 11",
            (10, 0, >= 10240, 1) => "Windows 10",
            _ => null
        };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersion
    {
        public uint Size, Major, Minor, Build, Platform;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string ServicePack;
        public ushort ServicePackMajor, ServicePackMinor, Suite;
        public byte ProductType, Reserved;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int RtlGetVersion(ref OsVersion version);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetThreadErrorMode();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint flags, out uint previous);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, [Out] char[] label, uint labelLength,
        nint serial, nint maxComponent, nint flags, nint fileSystem, uint fileSystemLength);
}
