using System.Runtime.InteropServices;

namespace FolderLens;

internal static partial class Explorer
{
    internal static void SelectFile(ContentsFolder[] route, BrowserFileItem file, CancellationToken token)
    {
        if (file.IsDirectory != false)
            throw new InvalidOperationException("只有已经核验的文件能在所在目录中选中。");
        RunOnShellThread(() => BrowserFileOperations.WithDesktopItem(route, file, token,
            () => SelectVerifiedPath(route[^1].Path, file.FullPath, token)), token);
    }

    private static void SelectVerifiedPath(string folder, string file, CancellationToken token)
    {
        const uint fileSystem = 0x40000000;
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0x2 | 0x4));
        nint parent = 0, item = 0;
        try
        {
            parent = ParseAndVerify(folder, FolderAndFileSystem);
            item = ParseAndVerify(file, fileSystem);
            nint child = ILFindLastID(item);
            if (child == 0 || !ILIsParent(parent, item, immediate: true))
                throw new InvalidOperationException("资源管理器未找到该目录下的文件。");
            token.ThrowIfCancellationRequested();
            // File PIDLs are never handed to the Shell's open/execute verb.
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(parent, 1, [child], 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(parent);
            CoUninitialize();
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ILIsParent(nint parent, nint item, [MarshalAs(UnmanagedType.Bool)] bool immediate);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint count, [In] nint[] items, uint flags);
}
