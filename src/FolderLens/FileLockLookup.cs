using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static class FileLockLookup
{
    private const uint FileProcessIdsUsingFileInformation = 47;
    private const int MaxPidBufferBytes = 2048;
    private const int MaxDisplayRows = 20;
    private const string NextStep = "\n如能识别是您打开的文件，请正常关闭该文件后手动重试。请勿为此关闭系统进程。";

    internal static string Describe(SafeFileHandle verifiedFile, string verifiedPath)
    {
        // Use only the caller's identity-bound attribute handle. Do not reopen the
        // path (even the verified spelling can subsequently refer to another file).
        _ = verifiedPath;
        try
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return "当前系统不支持按文件句柄查询使用进程。" + NextStep;
            if (verifiedFile.IsClosed)
                return "核验过的文件句柄已关闭，未查询使用进程。" + NextStep;
            if (verifiedFile.IsInvalid)
                return "核验过的文件句柄无效，未查询使用进程。" + NextStep;

            if (ReadPids(verifiedFile, out var first) is { } firstError)
                return firstError + NextStep;
            if (first.Count == 0)
                return "未发现其他进程正在使用此文件；先前的占用可能已解除。" + NextStep;

            return DescribeCandidates(verifiedFile, first) + NextStep;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "当前系统不支持按文件句柄查询使用进程。" + NextStep;
        }
        catch (ObjectDisposedException)
        {
            return "核验过的文件句柄已关闭，未能完成查询。" + NextStep;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            return "查询使用进程时发生异常，未能核验占用来源。" + NextStep;
        }
    }

    private static string DescribeCandidates(SafeFileHandle file, HashSet<uint> first)
    {
        const uint queryAndSynchronize = 0x1000 | 0x100000; // QUERY_LIMITED_INFORMATION | SYNCHRONIZE
        var candidates = new List<(uint Pid, SafeProcessHandle Process, int OpenError, string? Name)>();
        try
        {
            foreach (uint pid in first.Order().Take(MaxDisplayRows))
            {
                var process = OpenProcess(queryAndSynchronize, false, pid);
                int error = process.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
                candidates.Add((pid, process, error, process.IsInvalid ? null : TryGetExecutableName(process)));
            }

            // Hold the process object(s) across the second snapshot and require a
            // still-live object afterwards. A recycled PID alone never earns a name.
            if (ReadPids(file, out var second) is { } secondError)
                return "未能复核使用进程，未显示第一次查询结果。\n" + secondError;

            bool changed = !first.SetEquals(second);
            var rows = new StringBuilder();
            foreach (var candidate in candidates)
            {
                uint pid = candidate.Pid;
                if (!second.Contains(pid))
                    continue;

                if (candidate.Process.IsInvalid)
                {
                    if (candidate.OpenError == 87) // ERROR_INVALID_PARAMETER: PID no longer available
                    {
                        changed = true;
                        continue;
                    }
                    rows.Append("\n• PID ").Append(pid).Append(candidate.OpenError is 5 or 1314
                        ? "（权限不足，仅显示系统返回的 PID，未核验进程身份）"
                        : "（无法核验进程身份，仅显示系统返回的 PID）");
                    continue;
                }

                const uint waitObject0 = 0, waitTimeout = 258;
                uint state = WaitForSingleObject(candidate.Process, 0);
                if (state == waitObject0)
                {
                    changed = true;
                    continue;
                }

                if (state == waitTimeout && candidate.Name is { } name)
                    rows.Append("\n• ").Append(name).Append("（PID ").Append(pid).Append('）');
                else
                    rows.Append("\n• PID ").Append(pid).Append(state == waitTimeout
                        ? "（未能读取程序名）"
                        : "（未能核验进程状态，仅显示系统返回的 PID）");
            }

            bool capped = first.Count > MaxDisplayRows;
            if (rows.Length == 0)
                return (changed
                    ? "复核时使用进程已变化（文件可能已释放或进程已退出），未能确认使用进程。"
                    : "未能确认正在使用此文件的进程。")
                    + (capped ? "\n进程过多，只核验了部分结果。" : "");

            return "查询时正在使用："
                + rows.ToString()
                + "\n正在使用不代表一定造成共享冲突。"
                + (changed ? "\n部分进程在复核时已变化，未列出。" : "")
                + (capped ? "\n进程过多，只核验并显示了部分结果。" : "");
        }
        finally
        {
            foreach (var candidate in candidates)
                candidate.Process.Dispose();
        }
    }

    private static unsafe string? TryGetExecutableName(SafeProcessHandle process)
    {
        // Query only the image path, and return only its filename (no command line or directory).
        Span<char> shortBuffer = stackalloc char[260];
        Span<char> buffer = shortBuffer;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int length = buffer.Length;
            fixed (char* data = buffer)
            {
                if (QueryFullProcessImageNameW(process, 0, data, ref length))
                {
                    if (length <= 0 || length >= buffer.Length)
                        return null;
                    ReadOnlySpan<char> path = buffer[..length];
                    ReadOnlySpan<char> name = path[(path.LastIndexOfAny('\\', '/') + 1)..];
                    if (name.IsEmpty || name.Length > 255)
                        return null;

                    var displayName = new StringBuilder(name.Length);
                    foreach (char character in name)
                    {
                        var category = char.GetUnicodeCategory(character);
                        // Keep one row per process and prevent direction/line-breaking spoofing.
                        displayName.Append(category is System.Globalization.UnicodeCategory.Control
                            or System.Globalization.UnicodeCategory.Format
                            or System.Globalization.UnicodeCategory.LineSeparator
                            or System.Globalization.UnicodeCategory.ParagraphSeparator ? '\uFFFD' : character);
                    }
                    return displayName.ToString();
                }
            }

            if (attempt != 0 || Marshal.GetLastPInvokeError() != 122) // ERROR_INSUFFICIENT_BUFFER
                return null;
            buffer = new char[32768];
        }
        return null;
    }

    // Windows x64 FILE_PROCESS_IDS_USING_FILE_INFORMATION: ULONG count followed
    // by aligned ULONG_PTR slots. Class 47 is system-reserved and best-effort.
    private static unsafe string? ReadPids(SafeFileHandle file, out HashSet<uint> pids)
    {
        pids = [];
        const int headerSize = 8, pidSize = 8;
        var buffer = new byte[128];
        uint currentPid = (uint)Environment.ProcessId;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            IoStatusBlock io;
            uint status;
            fixed (byte* data = buffer)
            {
                status = NtQueryInformationFile(file, out io, data, (uint)buffer.Length, FileProcessIdsUsingFileInformation);
                if (status == 0)
                {
                    uint count = *(uint*)data;
                    if (io.Information < headerSize || io.Information > (uint)buffer.Length
                        || count > (io.Information - headerSize) / pidSize)
                        return "系统返回的使用进程信息格式无效，未显示进程。";

                    for (int index = 0; index < count; index++)
                    {
                        ulong raw = *(ulong*)(data + headerSize + index * pidSize);
                        if (raw > uint.MaxValue)
                            return "系统返回的进程标识无效，未显示进程。";
                        // The PID list doesn't separate our probe from other handles
                        // in the same process. Do not turn it into a false positive.
                        if (raw != 0 && raw != currentPid)
                            pids.Add((uint)raw);
                    }
                    return null;
                }
            }

            if (status is not (0xC0000004 or 0xC0000023 or 0x80000005))
                return status switch
                {
                    0xC0000002 or 0xC0000003 or 0xC0000010 or 0xC00000BB =>
                        "当前系统或文件系统不支持按文件句柄查询使用进程。",
                    0xC0000022 or 0xC0000061 => "权限不足，无法查询此文件的使用进程。",
                    0xC0000008 or 0xC0000056 or 0xC0000128 => "文件或核验句柄已不可用，未能完成查询。",
                    _ => $"系统未能查询此文件的使用进程（状态 0x{status:X8}）。"
                };

            if (attempt == 3 || buffer.Length == MaxPidBufferBytes || io.Information > MaxPidBufferBytes)
                return "使用进程信息超出本次诊断范围，或在查询期间持续变化。";
            buffer = new byte[Math.Min(MaxPidBufferBytes, Math.Max(buffer.Length * 2, (int)io.Information))];
        }
        return "未能完成使用进程查询。";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe uint NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock io,
        byte* buffer, uint length, uint fileInformationClass);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* name, ref int length);
}
