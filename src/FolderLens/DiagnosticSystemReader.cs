using System.Globalization;
using System.Runtime.InteropServices;

namespace FolderLens;

// Created only on explicit user request. No WMI, registry, command, network,
// serial/adapter identity, user profile lookup or scan is involved.
internal static class DiagnosticSystemReader
{
    internal static DiagnosticSystemSnapshot Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return new(null, null, null, null, []);
        Version version = Environment.OSVersion.Version;
        string windows = string.Create(CultureInfo.InvariantCulture, $"Windows {version.Major}.{version.Minor} (构建 {version.Build})");
        uint? count = ReadLogicalProcessors();
        var roots = new string?[26];
        return Build(windows, count, ReadPhysicalMemory(), ReadDriveMask(),
            letter => (roots[letter - 'A'] = FindFixedRoot(letter)) is not null,
            letter => ReadDrive(roots[letter - 'A']!), token);
    }

    internal static DiagnosticSystemSnapshot Build(string? windows, uint? cpu, (ulong Bytes, uint Load)? memory,
        uint driveMask, Func<char, bool> isFixed, Func<char, (ulong Free, ulong Total)?> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        List<DiagnosticFixedDrive> drives = [];
        for (int i = 0; i < 26; ++i)
        {
            token.ThrowIfCancellationRequested();
            if ((driveMask & (1u << i)) == 0) continue;
            char letter = (char)('A' + i);
            if (!isFixed(letter)) continue;
            var capacity = read(letter);
            uint? freePercent = capacity is { Total: > 0 } ready && ready.Free <= ready.Total
                ? (uint)decimal.Floor((decimal)ready.Free * 100 / ready.Total)
                : null;
            drives.Add(new(letter, freePercent));
        }
        return new(windows, cpu is > 0 ? cpu : null, memory is { Bytes: > 0 } m ? m.Bytes : null,
            memory is { Load: <= 100 } p ? p.Load : null, drives.ToArray());
    }

    internal static (ulong Bytes, uint Load)? ReadPhysicalMemory()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref memory) ? (memory.TotalPhysical, memory.Load) : null;
    }

    internal static uint? ReadLogicalProcessors() => GetActiveProcessorCount(0xffff) is > 0 and var count ? count : null;

    internal static uint ReadDriveMask() => GetLogicalDrives();

    internal static string? FindFixedRoot(char letter)
    {
        if (letter is < 'A' or > 'Z') return null;
        // The first mapping can be a session DOS alias. Only accept an actual
        // local disk volume object and use that device path for subsequent calls,
        // so a concurrently redirected letter cannot send the query across a share.
        var buffer = new char[2048];
        uint count = QueryDosDeviceW(letter + ":", buffer, (uint)buffer.Length);
        if (count == 0) return null;
        var deviceRoot = ParseVolumeRoot(buffer);
        return deviceRoot is not null && GetDriveTypeW(deviceRoot) == 3 /* DRIVE_FIXED */ ? deviceRoot : null;
    }

    internal static string? ParseVolumeRoot(ReadOnlySpan<char> target)
    {
        int nul = target.IndexOf('\0');
        const string prefix = @"\Device\HarddiskVolume";
        if (nul <= prefix.Length || !target[..nul].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (char digit in target[prefix.Length..nul])
            if (!char.IsAsciiDigit(digit)) return null;
        return @"\\?\GLOBALROOT" + new string(target[..nul]) + @"\";
    }

    internal static (ulong Free, ulong Total)? ReadDrive(string deviceRoot) =>
        GetDiskFreeSpaceExW(deviceRoot, out ulong free, out ulong total, out _) ? (free, total) : null;
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetLogicalDrives();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDeviceW(string device, [Out] char[] buffer, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong availableBytes,
        out ulong totalBytes, out ulong totalFreeBytes);
}
