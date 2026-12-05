using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class AppTrafficSource
{
    private const string TcpCoverage = "只读快照，仅显示有可核实的已建立 TCP 连接的进程（IPv4/IPv6，按本机端点计）；不含 UDP。连接数不代表正在传输；上传和下载速率未知。";
    private const string NameUnknown = "名称未知";
    private const int MaxTcpTableBytes = 4 * 1024 * 1024;
    private const uint Ipv4 = 2, Ipv6 = 23;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint SynchronizeProcess = 0x00100000;
    private const uint QueryIdentityAccess = QueryLimitedInformation | SynchronizeProcess;

    private static AppTrafficReading ReadTcpOwners(CancellationToken token)
    {
        if (!TryReadTcpSnapshot(token, out var owners, out bool capped, out string? issue))
        {
            return new([], issue + "连接数和速率未知。", false)
                { Mode = AppNetworkMode.Unavailable, Issue = issue };
        }

        var rows = MatchTcpOwners(owners, static pid => TryReadIdentity(pid, out long start, out string name)
            ? (start, name) : default, token);
        string coverage = TcpCoverage;
        if (capped) coverage += " 已达到进程采样上限，列表不完整。";
        if (rows.Length == 0) coverage += " 当前未找到归属可核实的已建立 TCP 连接。";
        else if (rows.Any(static row => row.EstablishedTcpConnections == null))
            coverage += " 部分连接的归属时间无法核实，相应进程的连接数未知。";

        return new(rows, coverage, false) { Mode = AppNetworkMode.TcpConnections };
    }

    private static bool TryReadTcpSnapshot(CancellationToken token, out Dictionary<int, List<long>> owners,
        out bool capped, out string? issue)
    {
        owners = [];
        capped = false;
        if (!OperatingSystem.IsWindows())
        {
            issue = "无法读取 Windows TCP 连接归属。";
            return false;
        }
        if (!TryReadTcpOwners(Ipv4, owners, token, out bool cappedV4, out uint error) ||
            !TryReadTcpOwners(Ipv6, owners, token, out bool cappedV6, out error))
        {
            issue = $"无法完整读取 TCP 连接表（Windows {error}）。";
            return false;
        }
        capped = cappedV4 || cappedV6;
        issue = null;
        return true;
    }

    private static TcpCountSnapshot? ReadTcpCounts(CancellationToken token, out string? issue)
    {
        long clockBefore = Stopwatch.GetTimestamp();
        long snapshotStart = DateTime.UtcNow.ToFileTimeUtc();
        if (!TryReadTcpSnapshot(token, out var owners, out bool capped, out issue))
            return null;

        long snapshotEnd = DateTime.UtcNow.ToFileTimeUtc();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(clockBefore);
        if (elapsed > TimeSpan.FromSeconds(1) || snapshotEnd < snapshotStart ||
            Math.Abs(snapshotEnd - snapshotStart - elapsed.Ticks) > TimeSpan.TicksPerSecond / 2)
            return null;

        return new(owners, capped, snapshotStart);
    }

    internal sealed class TcpCountSnapshot(Dictionary<int, List<long>> owners, bool capped, long snapshotStart)
    {
        internal int? Match(int pid, long verifiedStart)
        {
            // Accumulate verifies the current owner after both family snapshots; reject
            // owners born during the snapshot. Absence is known only for an uncapped table.
            if (pid <= 4 || verifiedStart <= 0 || verifiedStart >= snapshotStart)
                return null;
            if (owners.TryGetValue(pid, out var binds))
                return CountMatchingTcpBinds(binds, verifiedStart).Verified;
            return capped ? null : 0;
        }
    }

    private static (int Positive, int? Verified) CountMatchingTcpBinds(List<long> binds, long start)
    {
        int positive = 0;
        bool ambiguous = false;
        foreach (long bind in binds)
        {
            if (bind > start) positive++;
            else if (bind == 0 || bind == start) ambiguous = true;
        }
        return (positive, ambiguous ? null : positive);
    }

    private static AppTrafficCounter[] MatchTcpOwners(Dictionary<int, List<long>> owners,
        Func<int, (long Start, string Name)> readIdentity, CancellationToken token)
    {
        var rows = new List<AppTrafficCounter>(owners.Count);
        foreach (var (pid, binds) in owners.OrderBy(static item => item.Key))
        {
            token.ThrowIfCancellationRequested();
            var (start, name) = readIdentity(pid);
            if (start <= 0) continue;

            // Checking just the newest socket per PID would let any older sockets with
            // that recycled PID inflate the count. Check every socket against this lifetime.
            var (positive, verified) = CountMatchingTcpBinds(binds, start);
            if (positive > 0)
                rows.Add(new(pid, start, name, null, null) { EstablishedTcpConnections = verified });
        }
        return rows.ToArray();
    }

    private static unsafe bool TryReadTcpOwners(uint family, Dictionary<int, List<long>> owners, CancellationToken token,
        out bool capped, out uint status)
    {
        const uint insufficientBuffer = 122;
        const uint ownerModuleConnections = 7;
        uint size = 0;
        capped = false;
        status = ProcessNative.GetExtendedTcpTable(null, ref size, 0, family, ownerModuleConnections, 0);
        if (status == 0) { status = 13; return false; } // No count header returned.

        for (int attempt = 0; attempt < 3 && status == insufficientBuffer; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (size < sizeof(uint) || size > MaxTcpTableBytes) return false;
            uint capacity = size;
            byte* buffer = (byte*)NativeMemory.Alloc(capacity);
            try
            {
                status = ProcessNative.GetExtendedTcpTable(buffer, ref size, 0, family, ownerModuleConnections, 0);
                if (status != 0) continue;
                if (size <= capacity && TryCollectEstablishedTcpRows(new ReadOnlySpan<byte>(buffer, (int)size), family,
                    DateTime.UtcNow.ToFileTimeUtc(), owners, token, out capped))
                    return true;
                status = 13;  // ERROR_INVALID_DATA
                return false;
            }
            finally
            {
                NativeMemory.Clear(buffer, capacity);
                NativeMemory.Free(buffer);
            }
        }
        return false;
    }

    private static bool TryCollectEstablishedTcpRows(ReadOnlySpan<byte> table, uint family, long observedAt,
        Dictionary<int, List<long>> owners, CancellationToken token, out bool capped)
    {
        capped = false;
        if (table.Length < sizeof(uint) || family is not (Ipv4 or Ipv6)) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        if (count == 0) return true;

        int rowSize = family == Ipv4 ? 160 : 192;  // MIB_TCP[6]ROW_OWNER_MODULE
        int stateOffset = family == Ipv4 ? 0 : 48;
        int pidOffset = family == Ipv4 ? 20 : 52;
        int bindOffset = family == Ipv4 ? 24 : 56;
        const int firstRowOffset = 8;  // DWORD count + alignment for LARGE_INTEGER.
        const uint established = 5;
        if (table.Length < firstRowOffset || count > (table.Length - firstRowOffset) / rowSize)
            return false;

        for (int i = 0; i < count; i++)
        {
            if ((i & 63) == 0) token.ThrowIfCancellationRequested();
            var entry = table.Slice(firstRowOffset + i * rowSize, rowSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry[stateOffset..]) != established) continue;
            int pid = BinaryPrimitives.ReadInt32LittleEndian(entry[pidOffset..]);
            if (pid <= 4) continue;

            if (!owners.TryGetValue(pid, out var binds))
            {
                if (owners.Count >= MaxProcesses)
                {
                    capped = true;
                    continue;
                }
                owners.Add(pid, binds = []);
            }
            // Preserve even untrustworthy timestamps as "unknown", so we never mark a
            // count complete for a PID with some verified and some ambiguous endpoints.
            long boundAt = BinaryPrimitives.ReadInt64LittleEndian(entry[bindOffset..]);
            binds.Add(boundAt > 0 && boundAt <= observedAt ? boundAt : 0);
        }
        return true;
    }

    private static unsafe bool TryReadIdentity(int pid, out long start, out string name, bool readName = true)
    {
        start = 0;
        name = NameUnknown;
        using var handle = ProcessNative.OpenProcess(QueryIdentityAccess, 0, pid);
        if (!TryReadLiveStart(handle, out start)) return false;

        // Retain only the image basename, never command line or full path.
        if (readName)
        {
            Span<char> path = stackalloc char[1024];
            uint count = (uint)path.Length;
            fixed (char* buffer = path)
                if (ProcessNative.QueryFullProcessImageNameW(handle, 0, buffer, ref count) != 0 &&
                    count > 0 && count <= (uint)path.Length)
                {
                    var basename = Path.GetFileName(path[..(int)count]);
                    if (!basename.IsEmpty) name = basename.ToString();
                }
            path.Clear();
        }
        return !readName || IsProcessRunning(handle);
    }

    private static bool TryReadLiveStart(SafeProcessHandle handle, out long start)
    {
        start = 0;
        if (handle.IsInvalid ||
            ProcessNative.GetProcessTimes(handle, out var creation, out _, out _, out _) == 0 ||
            !IsProcessRunning(handle)) return false;

        // FILETIME is two DWORDs (4-byte alignment), not a Windows local time.
        start = ((long)creation.High << 32) | creation.Low;
        return start > 0;
    }

    // GetProcessTimes' exit FILETIME is undefined before termination. A zero wait on
    // this specific process handle is an unambiguous, read-only liveness check.
    private static bool IsProcessRunning(SafeProcessHandle handle) =>
        ProcessNative.WaitForSingleObject(handle, 0) == 0x102; // WAIT_TIMEOUT

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileTime(uint Low, uint High);

    private static unsafe class ProcessNative
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        internal static extern uint GetExtendedTcpTable(byte* table, ref uint size, int ordered, uint family,
            uint tableClass, uint reserved);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern SafeProcessHandle OpenProcess(uint desiredAccess, int inheritHandle, int pid);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern int GetProcessTimes(SafeProcessHandle process, out FileTime creation,
            out FileTime exit, out FileTime kernel, out FileTime user);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern int QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            char* imageName, ref uint characters);
    }
}
