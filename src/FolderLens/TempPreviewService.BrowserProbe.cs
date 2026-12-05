using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class TempPreviewService
{
    private bool? IsBrowserRunning(TempSourceRule rule, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string exe = rule switch
        {
            TempSourceRule.ChromeCache => "chrome.exe",
            TempSourceRule.EdgeCache => "msedge.exe", // The app's msedgewebview2.exe is a different profile.
            TempSourceRule.FirefoxCache => "firefox.exe",
            _ => throw new ArgumentException("不是受支持的浏览器。")
        };
        try
        {
            var result = _browserRunning is null ? SnapshotContainsProcess([exe], token) : _browserRunning(rule);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private bool? IsSoftwareRunning(CleanupCacheRoot root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (root.Processes.Count == 0) return false;
        try
        {
            bool? result = _softwareRunning is null ? SnapshotContainsProcess(root.Processes, token) : _softwareRunning(root.Processes);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static unsafe bool? SnapshotContainsProcess(IReadOnlyList<string> executables, CancellationToken token)
    {
        const uint snapProcess = 2;
        const int noMoreFiles = 18;
        // Only process basenames; no access to per-process memory, accounts or command lines.
        using var snapshot = CreateToolhelp32Snapshot(snapProcess, 0);
        if (snapshot.IsInvalid) return null;
        var entry = new ProcessEntry { Size = (uint)sizeof(ProcessEntry) };
        if (!Process32First(snapshot, ref entry)) return null;
        for (int count = 0; count < 65_536; count++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<char> value = new(entry.Executable, 260);
            int length = value.IndexOf('\0');
            if (length < 0) return null;
            foreach (string executable in executables)
                if (value[..length].Equals(executable, StringComparison.OrdinalIgnoreCase)) return true;
            if (!Process32Next(snapshot, ref entry))
                return Marshal.GetLastPInvokeError() == noMoreFiles ? false : null;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ProcessEntry
    {
        internal uint Size, Usage, ProcessId;
        internal nuint DefaultHeapId;
        internal uint ModuleId, Threads, ParentProcessId;
        internal int BasePriority;
        internal uint Flags;
        internal fixed char Executable[260];
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
