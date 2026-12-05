using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private static readonly Guid RecycleBinFolder = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
    private static readonly Guid TransferHandler = new("D5E346A1-F753-4932-B403-4574800E2498");

    private static void RecycleInShell(FolderPin parent, string path, SafeFileHandle nameLock, ItemInfo expected,
        CancellationToken token, Action? beforeHandoff = null)
    {
        IShellItem? source = null, folder = null, recycleBin = null, recycled = null;
        ITransferSource? transfer = null;
        try
        {
            Guid shellItemId = typeof(IShellItem).GUID, transferId = typeof(ITransferSource).GUID;
            RequireShellSuccess(SHCreateItemFromParsingName(path, 0, in shellItemId, out source));
            RequireShellSuccess(SHCreateItemFromParsingName(parent.Path, 0, in shellItemId, out folder));
            RequireShellSuccess(SHGetKnownFolderItem(in RecycleBinFolder, 0, 0, in shellItemId, out recycleBin));
            RequireShellSuccess(folder!.BindToHandler(0, in TransferHandler, in transferId, out transfer));
            token.ThrowIfCancellationRequested();
            // Keep the name locked down through validation and Shell binding. The
            // recycle API needs DELETE sharing, so hand off to a checked observation
            // handle at the last possible moment; the parent chain stays pinned.
            using var observation = OpenVerified(parent.Handle, path, expected.Identity, expected.IsDirectory,
                SourceAccess.Recycle);
            VerifyUnchanged(observation, path, expected);
            token.ThrowIfCancellationRequested();
            beforeHandoff?.Invoke();
            nameLock.Dispose();
            // Only the dedicated RecycleItem method: never RemoveItem, generic delete,
            // ALLOWUNDO/RECYCLE_IF_POSSIBLE fallbacks, or affirmative dialog callbacks.
            const int dontProcessChildren = 0x00270008;
            int result = transfer!.RecycleItem(source!, recycleBin!, 0, out recycled);
            if (result != dontProcessChildren) // A recycled directory is moved as one object.
                RequireShellSuccess(result);
            if (recycled is null)
                throw new IOException("Windows 未返回可核验的回收站项目。");
            const uint fileSystemPath = 0x80058000;
            RequireShellSuccess(recycled.GetDisplayName(fileSystemPath, out var savedPath));
            try
            {
                string? current = LocalHandlePath.GetCanonicalPath(observation);
                string? returned = Marshal.PtrToStringUni(savedPath);
                if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(returned) ||
                    !string.Equals(current, returned, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetPathRoot(current), Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) ||
                    current.Length <= 3 || !current[3..].StartsWith("$Recycle.Bin\\", StringComparison.OrdinalIgnoreCase) ||
                    LocalDirectory.GetIdentity(observation) != expected.Identity)
                    throw new IOException("系统未能确认选中对象确实已进入本机回收站。");
            }
            finally { Marshal.FreeCoTaskMem(savedPath); }
        }
        finally
        {
            Release(recycled);
            Release(transfer);
            Release(recycleBin);
            Release(folder);
            Release(source);
        }
    }

    private static void RequireShellSuccess(int result)
    {
        // Other successful-severity HRESULTs are status codes (ignored, pending,
        // retry etc.), not proof that the recycle operation completed.
        if (result != 0)
            throw new IOException($"Windows 回收站未接受或未完成该操作（0x{result:X8}）。", result);
    }

    private static void Release(object? value)
    {
        if (value is not null)
            Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint bindContext, in Guid handler, in Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out ITransferSource? result);
        [PreserveSig] int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem? result);
        [PreserveSig] int GetDisplayName(uint nameType, out nint name);
    }

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        // Slots preceding RecycleItem in the Windows SDK. Not callable by this app.
        [PreserveSig] int Advise();
        [PreserveSig] int Unadvise();
        [PreserveSig] int SetProperties();
        [PreserveSig] int OpenItem();
        [PreserveSig] int MoveItem();
        [PreserveSig] int RecycleItem([MarshalAs(UnmanagedType.Interface)] IShellItem source,
            [MarshalAs(UnmanagedType.Interface)] IShellItem recycleRoot, uint flags,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem? result);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? result);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderItem(in Guid folder, uint flags, nint token, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? result);
}
