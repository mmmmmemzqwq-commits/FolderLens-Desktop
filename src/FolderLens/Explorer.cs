using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class Explorer
{
    private const uint FolderAndFileSystem = 0x20000000 | 0x40000000;

    internal static void OpenFolder(string path, DirectoryIdentity expected) =>
        OpenFolderOnShellThread([new(path, expected)], CancellationToken.None);

    internal static void OpenCurrentFolder(ContentsFolder[] route, CancellationToken token) =>
        OpenFolderOnShellThread(route, token);

    private static void OpenFolderOnShellThread(ContentsFolder[] route, CancellationToken token) =>
        RunOnShellThread(() => OpenFolderOnSta(route, token), token);

    private static void RunOnShellThread(Action work, CancellationToken token)
    {
        // The UI awaits us in a worker task; use a dedicated STA for shell extensions.
        token.ThrowIfCancellationRequested();
        ExceptionDispatchInfo? failure = null;
        var shellThread = new Thread(() =>
        {
            try { work(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };
        shellThread.SetApartmentState(ApartmentState.STA);
        shellThread.Start();
        shellThread.Join();
        failure?.Throw();
    }

    private static nint ParseAndVerify(string expected, uint required)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(expected, 0, out nint item, required, out uint found));
        try
        {
            var actual = new char[32768];
            if ((found & required) != required || !SHGetPathFromIDListEx(item, actual, (uint)actual.Length, 0))
                throw new InvalidOperationException("资源管理器无法识别该位置。");
            int end = Array.IndexOf(actual, '\0');
            if (end < 0 || !actual.AsSpan(0, end).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("资源管理器解析到了不同的位置。");
            nint result = item;
            item = 0;
            return result;
        }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    private static void OpenFolderOnSta(ContentsFolder[] route, CancellationToken token)
    {
        var target = route[^1];
        var retainedParents = new List<SafeFileHandle>();
        try
        {
            // Keep the checked names from being deleted or renamed while passing the path to Explorer.
            using var directory = LocalDirectory.OpenPath(target.Path, list: true, token, out var issue, retainedParents);
            if (directory is null)
                throw new InvalidOperationException(FolderScanner.Describe(issue));
            if (LocalDirectory.GetIdentity(directory) != target.Identity)
                throw new InvalidOperationException("该目录已经变化或无法核验身份。请重新扫描。");

            // Check browser ancestors against the same retained chain as the target,
            // so a moved subtree cannot pass by preserving only the final directory ID.
            string prefix = target.Path;
            int ancestor = retainedParents.Count;
            for (int i = route.Length - 2; i >= 0; --i)
            {
                token.ThrowIfCancellationRequested();
                prefix = Path.GetDirectoryName(prefix) ?? "";
                if (--ancestor < 0 || !string.Equals(prefix, route[i].Path, StringComparison.OrdinalIgnoreCase) ||
                    LocalDirectory.GetIdentity(retainedParents[ancestor]) != route[i].Identity)
                    throw new InvalidOperationException("上级目录已更名、被替换或无法核验，请返回总览重新扫描。");
            }

            token.ThrowIfCancellationRequested();
            OpenVerifiedPath(target.Path, token);
        }
        finally
        {
            foreach (var parent in retainedParents)
                parent.Dispose();
        }
    }

    private static void OpenVerifiedPath(string path, CancellationToken token)
    {
        // Pass a verified filesystem folder PIDL, not an executable or command line.
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0x2 | 0x4)); // APARTMENTTHREADED | DISABLE_OLE1DDE
        try
        {
            nint pidl = ParseAndVerify(path, FolderAndFileSystem);
            try
            {
                token.ThrowIfCancellationRequested();
                OpenFolderItem(pidl);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
        finally
        {
            CoUninitialize();
        }
    }

    private static unsafe void OpenFolderItem(nint pidl)
    {
        // Open the folder itself; SHOpenFolderAndSelectItems with zero items opens its parent.
        const uint mask = 0x4 | 0x100 | 0x400; // IDLIST | NOASYNC (this thread has no message loop) | NO_UI
        fixed (char* verb = "open")
        {
            var info = new ShellExecuteInfo
            {
                Size = (uint)sizeof(ShellExecuteInfo),
                Mask = mask,
                Verb = (nint)verb,
                ShowCommand = 1, // SW_SHOWNORMAL
                ItemIdList = pidl
            };
            if (!ShellExecuteExW(ref info))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        internal uint Size;
        internal uint Mask;
        internal nint Window;
        internal nint Verb;
        internal nint File;
        internal nint Parameters;
        internal nint WorkingDirectory;
        internal int ShowCommand;
        internal nint Instance;
        internal nint ItemIdList;
        internal nint ClassName;
        internal nint ClassKey;
        internal uint HotKey;
        internal nint IconOrMonitor;
        internal nint Process;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint item, uint requested, out uint attributes);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(nint item, [Out] char[] path, uint maxChars, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);
}
