using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

[Flags]
internal enum ScanIssue
{
    None = 0,
    SkippedLink = 1,
    Offline = 2,
    AccessDenied = 4,
    Disappeared = 8,
    IoError = 16,
    Changed = 32,
    IdentityUnavailable = 64
}

internal readonly record struct FileId(ulong Low, ulong High);
internal readonly record struct DirectoryIdentity(ulong VolumeSerial, FileId File);

internal static class LocalDirectory
{
    private const uint DirectoryAttribute = 0x10;
    private const uint ReparsePoint = 0x400;
    private const uint OfflineOrRecall = 0x1000 | 0x40000 | 0x400000;
    private const uint CloudPinState = 0x80000 | 0x100000;
    private const uint FileListDirectory = 1;
    private const uint FileTraverse = 0x20;
    internal const uint FileReadAttributes = 0x80;
    private const uint Synchronize = 0x00100000;
    private const uint ShareReadWrite = 1 | 2;
    private const uint ShareAll = 1 | 2 | 4;
    private const uint FileAttributeTagInfo = 9;
    private const uint FileFullDirectoryInfo = 14;
    private const uint FileIdInfo = 18;
    private const uint FileIdExtdDirectoryInfo = 19;

    internal readonly record struct Entry(string Name, ScanIssue Issue, FileId Id);
    internal delegate void NamedFileMetadata(ReadOnlySpan<char> name, long length, FileAttributes attributes,
        long creationFileTime, long lastWriteFileTime, long changeFileTime, ScanIssue issue, FileId id);

    internal static bool IsFixedDrive(string path) => GetDriveTypeW(path[..3]) == 3;

    internal static string NormalizePath(string input)
    {
        string path = input.Trim().Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).ContainsAny(":<>|\"?*\0"))
            throw new ArgumentException("请输入本机磁盘上的完整目录路径，例如 C:\\资料。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static SafeFileHandle? OpenPath(string path, bool list, CancellationToken token, out ScanIssue issue,
        List<SafeFileHandle>? retainedParents = null)
    {
        string drive = path[..3];
        token.ThrowIfCancellationRequested();
        uint driveType = GetDriveTypeW(drive);
        if (driveType == 4)
            throw new ArgumentException("不支持网络驱动器。请选择本机磁盘上的目录。");
        if (driveType is 0 or 1)
        {
            issue = ScanIssue.Disappeared;
            return null;
        }

        // Refuse DOS aliases such as SUBST; they can disguise an ancestor reparse point.
        var target = new char[4096];
        if (QueryDosDeviceW(drive[..2], target, (uint)target.Length) == 0)
        {
            issue = FromError(Marshal.GetLastPInvokeError());
            return null;
        }
        if (target.AsSpan().StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("不支持替代驱动器盘符（SUBST）。请选择磁盘原始路径。");

        bool holdName = retainedParents is not null;
        uint access = FileReadAttributes | (path.Length == 3 && list ? FileListDirectory : 0) | (holdName ? FileTraverse : 0);
        var current = CreateFileW(@"\\?\" + drive, access, holdName ? ShareReadWrite : ShareAll, IntPtr.Zero, 3,
            0x02000000 | 0x00200000 | 0x00100000, IntPtr.Zero); // BACKUP_SEMANTICS, OPEN_REPARSE_POINT, OPEN_NO_RECALL
        try
        {
            if (current.IsInvalid)
            {
                issue = FromError(Marshal.GetLastPInvokeError());
                return null;
            }

            issue = CheckDirectory(current);
            if (issue != ScanIssue.None)
                return null;

            string[] segments = path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                var next = OpenChild(current, segments[i], list && i == segments.Length - 1, out issue, holdName);
                if (next is null)
                    return null;
                if (retainedParents is null)
                    current.Dispose();
                else
                    retainedParents.Add(current);
                current = next;
            }

            var result = current;
            current = null;
            return result;
        }
        finally
        {
            current?.Dispose();
        }
    }

    // Each open has one relative path component and never resolves a reparse point.
    // Renaming or replacing an ancestor pathname therefore cannot redirect a traversal.
    internal static SafeFileHandle? OpenChild(SafeFileHandle parent, string name, bool list, out ScanIssue issue,
        bool holdName = false)
    {
        uint access = FileReadAttributes | (list ? FileListDirectory : 0) | (holdName ? FileTraverse : 0);
        var handle = OpenRelative(parent, name, access, holdName ? ShareReadWrite : ShareAll, 1, 0, out int error);
        if (handle is null)
        {
            issue = FromError(error);
            return null;
        }

        issue = CheckDirectory(handle);
        if (issue == ScanIssue.None)
            return handle;
        handle.Dispose();
        return null;
    }

    internal static unsafe SafeFileHandle? OpenRelative(SafeFileHandle parent, string name, uint access, uint share,
        uint disposition, uint options, out int error, bool refuseReparse = false)
    {
        const uint directoryFile = 1, noRecall = 0x00400000;
        if (name.Length == 0 || name is "." or ".." || name.AsSpan().ContainsAny("\\/:\0") || name.Length > 32767)
        {
            error = 123; // ERROR_INVALID_NAME
            return null;
        }

        nint raw;
        int status;
        fixed (char* chars = name)
        {
            var relativeName = new UnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)(name.Length * sizeof(char))),
                Buffer = chars
            };
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = &relativeName,
                Attributes = 0x40 | (refuseReparse ? 0x1000u : 0) // CASE_INSENSITIVE, optionally DONT_REPARSE
            };
            status = NtCreateFile(out raw, access | Synchronize, &attributes, out _, 0, 0, share, disposition,
                options | 0x20 | 0x00200000 | ((options & directoryFile) == 0 ? noRecall : 0), 0, 0);
        }

        GC.KeepAlive(parent);
        if (status < 0)
        {
            error = (int)RtlNtStatusToDosError(status);
            return null;
        }

        error = 0;
        return new SafeFileHandle(raw, ownsHandle: true);
    }

    internal static ScanIssue CheckDirectory(SafeFileHandle handle, bool recovery = false)
    {
        if (!GetAttributes(handle, FileAttributeTagInfo, out var info, 8))
            return FromError(Marshal.GetLastPInvokeError());
        if ((info.Attributes & DirectoryAttribute) == 0)
            return ScanIssue.Disappeared;
        if (recovery && (info.Attributes & CloudPinState) != 0)
            return ScanIssue.Offline;
        return FromAttributes(info.Attributes);
    }

    internal static DirectoryIdentity? GetIdentity(SafeFileHandle handle)
    {
        if (GetFileId(handle, FileIdInfo, out var identity, 24) && (identity.Low != 0 || identity.High != 0))
            return new(identity.VolumeSerial, new(identity.Low, identity.High));
        return null;
    }

    internal static unsafe ScanIssue ReadContents(SafeFileHandle handle, List<Entry>? children,
        Action<long, ScanIssue>? file, CancellationToken token, bool captureIds = false,
        Action<string, long, ScanIssue>? namedFile = null, NamedFileMetadata? metadata = null,
        int? maxEntries = null, bool rejectCloudEntries = false)
    {
        // The kernel returns name, flags and logical length together; regular file data is never opened.
        // When needed, file and directory IDs are captured in the same call that observes their names.
        int header = captureIds ? 88 : 68;
        bool firstBatch = true;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            fixed (byte* bytes = buffer)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!GetEntries(handle, captureIds ? FileIdExtdDirectoryInfo : FileFullDirectoryInfo, bytes, (uint)buffer.Length))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (captureIds && firstBatch && error is 1 or 50 or 87 or 124)
                        {
                            // Still provide sizes on filesystems without extended IDs, but no open action.
                            captureIds = false;
                            header = 68;
                            continue;
                        }
                        return error is 18 ? ScanIssue.None : FromError(error);
                    }
                    firstBatch = false;

                    int offset = 0;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (offset > buffer.Length - header)
                            return ScanIssue.IoError;
                        var entry = buffer.AsSpan(offset);
                        int next = BinaryPrimitives.ReadInt32LittleEndian(entry);
                        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]);
                        int nameLength = BinaryPrimitives.ReadInt32LittleEndian(entry[60..]);
                        int entryLength = next == 0 ? entry.Length : next;
                        if (entryLength < header || entryLength > entry.Length ||
                            nameLength < 2 || (nameLength & 1) != 0 || nameLength > entryLength - header)
                            return ScanIssue.IoError;

                        var entryIssue = FromAttributes(flags);
                        if (rejectCloudEntries && (flags & CloudPinState) != 0)
                            entryIssue |= ScanIssue.Offline;
                        var name = MemoryMarshal.Cast<byte, char>(entry.Slice(header, nameLength));
                        if (!name.SequenceEqual(".") && !name.SequenceEqual(".."))
                        {
                            if (maxEntries is <= 0)
                                return ScanIssue.IoError;
                            maxEntries--;
                            FileId id = captureIds ? new(BinaryPrimitives.ReadUInt64LittleEndian(entry[72..]),
                                BinaryPrimitives.ReadUInt64LittleEndian(entry[80..])) : default;
                            if ((flags & DirectoryAttribute) != 0)
                            {
                                children?.Add(new(name.ToString(), entryIssue, id));
                            }
                            else if (file is not null || namedFile is not null || metadata is not null)
                            {
                                long length = BinaryPrimitives.ReadInt64LittleEndian(entry[40..]);
                                var fileIssue = length < 0 ? entryIssue | ScanIssue.IoError : entryIssue;
                                file?.Invoke(length, fileIssue);
                                namedFile?.Invoke(name.ToString(), length, fileIssue);
                                metadata?.Invoke(name, length, (FileAttributes)flags,
                                    BinaryPrimitives.ReadInt64LittleEndian(entry[8..]),
                                    BinaryPrimitives.ReadInt64LittleEndian(entry[24..]),
                                    BinaryPrimitives.ReadInt64LittleEndian(entry[32..]), fileIssue, id);
                            }
                        }

                        if (next == 0)
                            break;
                        offset += next;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ScanIssue FromAttributes(uint attributes)
    {
        if ((attributes & OfflineOrRecall) != 0)
            return ScanIssue.Offline;
        return (attributes & ReparsePoint) != 0 ? ScanIssue.SkippedLink : ScanIssue.None;
    }

    private static ScanIssue FromError(int error) => error switch
    {
        2 or 3 or 15 or 21 or 267 or 303 => ScanIssue.Disappeared,
        5 or 32 or 33 or 65 or 1314 => ScanIssue.AccessDenied,
        4350 => ScanIssue.Offline,
        _ => ScanIssue.IoError
    };

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        internal uint Length;
        internal nint RootDirectory;
        internal UnicodeString* ObjectName;
        internal uint Attributes;
        internal nint SecurityDescriptor;
        internal nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        internal uint Attributes;
        internal uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileIdentity
    {
        internal ulong VolumeSerial;
        internal ulong Low;
        internal ulong High;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint maxChars);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtCreateFile(out nint handle, uint access, ObjectAttributes* attributes,
        out IoStatusBlock io, nint allocationSize, uint fileAttributes, uint share, uint disposition,
        uint options, nint ea, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle, uint infoClass, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileId(SafeFileHandle handle, uint infoClass, out NativeFileIdentity info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetEntries(SafeFileHandle handle, uint infoClass, byte* info, uint size);
}
