using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static class RecoveryNative
{
    internal const uint Open = 1;
    internal const uint CreateNew = 2;
    internal const uint OpenOrCreate = 3;
    private const uint ReadData = 1;
    private const uint Traverse = 0x20;
    private const uint Delete = 0x10000;
    private const uint ShareReadWrite = 1 | 2;
    private const uint ShareAll = ShareReadWrite | 4;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorUserMappedFile = 1224;

    internal sealed class FileLockException(string message, int error) : IOException(message)
    {
        internal bool IsMappedFile => error == ErrorUserMappedFile;
    }

    internal static SafeFileHandle? OpenDirectory(SafeFileHandle parent, string name, uint disposition, bool list)
    {
        var handle = LocalDirectory.OpenRelative(parent, name,
            LocalDirectory.FileReadAttributes | Traverse | (list ? ReadData : 0), ShareReadWrite,
            disposition, 1 /* FILE_DIRECTORY_FILE */, out int error, refuseReparse: true);
        if (handle is null)
        {
            if (disposition == Open && error is 2 or 3)
                return null;
            throw Failure("无法打开暂存目录", error);
        }

        if (LocalDirectory.CheckDirectory(handle, recovery: true) == ScanIssue.None)
            return handle;
        handle.Dispose();
        throw new IOException("暂存目录不是普通本机目录，或包含链接、脱机属性。");
    }

    internal static SafeFileHandle OpenFile(SafeFileHandle parent, string name, bool forRename)
    {
        // Require read-data access for the exclusive open, but never actually read file data.
        // This makes even an existing FileShare.None reader/writer a per-file skip.
        const uint nonDirectoryFile = 0x40;
        return LocalDirectory.OpenRelative(parent, name, LocalDirectory.FileReadAttributes |
            (forRename ? ReadData | Delete : 0), forRename ? 0u : ShareAll, Open,
            nonDirectoryFile, out int error, refuseReparse: true)
            ?? throw (forRename ? FileOperationFailure("无法打开文件", error) : Failure("无法打开文件", error));
    }

    internal readonly record struct FileSnapshot(DirectoryIdentity Identity, long Length,
        long Created, long Written, long Changed, FileAttributes Attributes);

    internal static FileSnapshot Snapshot(SafeFileHandle file)
    {
        if (GetFileType(file) != 1 || !GetStandard(file, 1, out var standard, 24) ||
            standard.Directory != 0 || standard.DeletePending != 0 || standard.NumberOfLinks != 1 ||
            standard.EndOfFile < 0 || !GetBasic(file, 0, out var basic, 40) ||
            !TempPreviewService.HasCandidateAttributes(basic.Attributes) ||
            (basic.Attributes & (FileAttributes)(0x80000 | 0x100000)) != 0 || // pinned / unpinned cloud items
            LocalDirectory.GetIdentity(file) is not { } id)
            throw new IOException("文件不是可核验的单链接普通本地文件，或属性已不符合条件。");
        return new(id, standard.EndOfFile, basic.CreationTime, basic.LastWriteTime, basic.ChangeTime, basic.Attributes);
    }

    internal static unsafe void RequireNtfs(SafeFileHandle directory)
    {
        Span<char> fs = stackalloc char[32];
        fixed (char* pointer = fs)
        {
            if (!GetVolumeInformationByHandleW(directory, 0, 0, 0, 0, 0, pointer, (uint)fs.Length) ||
                !fs.StartsWith("NTFS\0", StringComparison.OrdinalIgnoreCase))
                throw new IOException("只支持固定本机 NTFS 磁盘。");
        }
    }

    internal static void Rename(SafeFileHandle file, SafeFileHandle destinationDirectory, string name)
    {
        if (!TempPreviewService.IsCandidateName(name) || name.Length > 255)
            throw new IOException("文件名不符合固定临时目录的单级条目规则。");
        RenameRelative(file, destinationDirectory, name, replaceExisting: false);
    }

    internal static SafeFileHandle OpenTierManifest(SafeFileHandle parent, bool create)
    {
        const uint writeData = 2, nonDirectoryFile = 0x40;
        var handle = LocalDirectory.OpenRelative(parent, "record.v2.bin",
            LocalDirectory.FileReadAttributes | ReadData | (create ? writeData : 0),
            create ? 0u : 1u, create ? CreateNew : Open, nonDirectoryFile, out int error, refuseReparse: true)
            ?? throw Failure("无法打开分类暂存清单", error);
        try { _ = Snapshot(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static void RenameTierPayload(SafeFileHandle file, SafeFileHandle destinationDirectory, string name)
    {
        // This API moves an already verified classified payload using a pinned
        // parent and one basename, never an absolute or renderer-supplied path.
        if (name.Length is < 1 or > 255 || name[^1] is '.' or ' ' ||
            name.AsSpan().ContainsAny("\\/:*?\"<>|") || name.AsSpan().ContainsAnyInRange('\0', '\u001f'))
            throw new IOException("分类暂存文件名无效。");
        RenameRelative(file, destinationDirectory, name, replaceExisting: false);
    }

    internal static void PublishProfileFile(SafeFileHandle file, SafeFileHandle destinationDirectory, string name, bool replaceExisting)
    {
        if (name is not ("ui-prefs.json" or "window-placement.json" or "managed-service-restores.json"))
            throw new IOException("配置文件名无效。");
        RenameRelative(file, destinationDirectory, name, replaceExisting);
    }

    private static unsafe void RenameRelative(SafeFileHandle file, SafeFileHandle destinationDirectory, string name, bool replaceExisting)
    {
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException("可恢复暂存操作需要 Windows x64。");

        // Windows x64 FILE_RENAME_INFORMATION: do not replace unless the caller opted in; use
        // the destination directory handle, not a mutable absolute pathname.
        const int rootOffset = 8, lengthOffset = 16, nameOffset = 20;
        int nameBytes = name.Length * sizeof(char);
        int byteCount = 24 + nameBytes;
        byte* buffer = stackalloc byte[byteCount];
        new Span<byte>(buffer, byteCount).Clear();
        if (replaceExisting) buffer[0] = 1;
        *(nint*)(buffer + rootOffset) = destinationDirectory.DangerousGetHandle();
        *(uint*)(buffer + lengthOffset) = (uint)nameBytes;
        name.AsSpan().CopyTo(new Span<char>(buffer + nameOffset, name.Length));
        int status = NtSetInformationFile(file, out _, buffer, (uint)byteCount, 10);
        GC.KeepAlive(destinationDirectory);
        if (status < 0)
            throw FileOperationFailure("无法安全改名", (int)RtlNtStatusToDosError(status));
    }

    internal static void MarkForDeletion(SafeFileHandle file)
    {
        const uint fileDispositionInfo = 4;
        // FILE_DISPOSITION_INFO contains a single BOOLEAN. Do not use POSIX or
        // ignore-read-only semantics, and never retry via a different deletion API.
        byte deleteFile = 1;
        if (!SetDisposition(file, fileDispositionInfo, in deleteFile, sizeof(byte)))
            throw FileOperationFailure("系统没有接受删除请求", Marshal.GetLastPInvokeError());
    }

    internal static long GetCallerAvailableBytes(SafeFileHandle directory)
    {
        // Query this pinned directory's volume, not a mutable drive-letter path.
        const uint fileFsFullSizeInformation = 7;
        const uint informationSize = 32;
        int status = NtQueryVolumeInformationFile(directory, out var io, out var info,
            informationSize, fileFsFullSizeInformation);
        if (status != 0)
            throw Failure("无法读取暂存卷的用户可用空间", (int)RtlNtStatusToDosError(status));
        if (io.Information != informationSize || info.CallerAvailableAllocationUnits < 0 ||
            info.SectorsPerAllocationUnit == 0 || info.BytesPerSector == 0)
            throw new IOException("暂存卷未返回有效的用户可用空间信息。");
        try
        {
            return checked(info.CallerAvailableAllocationUnits * info.SectorsPerAllocationUnit * info.BytesPerSector);
        }
        catch (OverflowException ex)
        {
            throw new IOException("暂存卷返回的用户可用空间超出支持范围。", ex);
        }
    }

    // A generic permission failure, directory failure or measurement failure must
    // never trigger a process lookup for a selected file.
    private static IOException FileOperationFailure(string action, int error) =>
        error is ErrorSharingViolation or ErrorLockViolation or ErrorUserMappedFile
            ? new FileLockException(FailureMessage(action, error), error)
            : Failure(action, error);

    private static IOException Failure(string action, int error) => new(FailureMessage(action, error));

    private static string FailureMessage(string action, int error) => action + "：" + (error switch
    {
        2 or 3 or 303 => "文件或目录已不存在",
        5 or 65 or 1314 => "没有相应权限",
        17 => "源与目标不在同一卷",
        ErrorSharingViolation or ErrorLockViolation or ErrorUserMappedFile => "文件或目录正被占用",
        80 or 183 => "目标已存在，不覆盖且不另起名称",
        4395 or 4350 => "重解析点或脱机项不能处理",
        _ => new Win32Exception(error).Message
    }) + "。";

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint NumberOfLinks;
        internal byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        internal FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FullSizeInfo
    {
        internal long TotalAllocationUnits, CallerAvailableAllocationUnits, ActualAvailableAllocationUnits;
        internal uint SectorsPerAllocationUnit, BytesPerSector;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandard(SafeFileHandle handle, uint infoClass, out StandardInfo value, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle handle, uint infoClass, out BasicInfo value, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle file, uint infoClass, in byte information, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetVolumeInformationByHandleW(SafeFileHandle handle, nint volumeName,
        uint volumeNameLength, nint serial, nint maxComponentLength, nint flags, char* fs, uint fsLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock io,
        byte* buffer, uint length, uint fileInformationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryVolumeInformationFile(SafeFileHandle file, out IoStatusBlock io,
        out FullSizeInfo information, uint length, uint fileInformationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
}
