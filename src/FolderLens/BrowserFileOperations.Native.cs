using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private static string Copy(SafeFileHandle source, string path, ItemInfo sourceInfo, FolderPin target,
        string name, bool sameFolder, CancellationToken token, Action? beforePublish)
    {
        if (!sameFolder)
        {
            using var conflict = LocalDirectory.OpenRelative(target.Handle, name, LocalDirectory.FileReadAttributes,
                ShareRead | ShareWrite | ShareDelete, OpenExisting, 0, out int error, refuseReparse: true);
            if (conflict is not null || error is not (2 or 3))
                throw new IOException("目标同名项目已存在或无法核验，没有覆盖。");
        }
        // Create the entire copy under one fresh, reserved name on the target volume.
        // Publish it only after all child data and metadata were copied. The final rename
        // never replaces an existing item, even if it appeared after validation.
        string stagedName = CopyPrefix + Guid.NewGuid().ToString("N");
        CopyNode? root = null;
        int created = 0;
        bool published = false;
        using var pool = MemoryPool<byte>.Shared.Rent(128 * 1024);
        var visited = new HashSet<DirectoryIdentity>();
        try
        {
            Clone(source, path, sourceInfo, target.Handle, stagedName, null, 0);
            var copy = root!.Handle!;
            // NTFS refuses to rename a directory with any open descendants.
            // Keep the never-replaced root pinned; retain each child's identity
            // so rollback can never delete an unrelated replacement.
            CloseDescendants(root);
            VerifyCopy(root, copy, Path.Join(target.Path, stagedName), target.Identity.VolumeSerial, token);
            token.ThrowIfCancellationRequested();
            beforePublish?.Invoke();
            string finalName = name;
            if (sameFolder)
            {
                for (int attempt = 1; ; attempt++)
                {
                    finalName = CopyName(name, sourceInfo.IsDirectory, attempt);
                    try { Rename(copy, target.Handle, finalName); break; }
                    catch (IOException error) when (attempt < 99 && IsCollision(error))
                    {
                        token.ThrowIfCancellationRequested();
                    }
                }
            }
            else
            {
                Rename(copy, target.Handle, finalName);
            }
            published = true;
            return finalName;
        }
        catch (Exception failure)
        {
            if (!published && root is not null && !Rollback(root, target.Handle))
                throw new IOException("复制未提交；未能完全清理本次创建的中间副本：" +
                    Path.Join(target.Path, stagedName) + "。 " + failure.Message, failure);
            throw;
        }
        finally
        {
            if (root is not null)
            {
                CloseDescendants(root);
                root.Handle?.Dispose();
            }
        }

        void Clone(SafeFileHandle old, string oldPath, ItemInfo info, SafeFileHandle newParent,
            string newName, CopyNode? container, int depth)
        {
            token.ThrowIfCancellationRequested();
            if ((info.Basic.Attributes & FileAttributes.Encrypted) != 0)
                throw new IOException("不复制加密的 EFS 项目，以免丢失加密属性。");
            if (created >= 16_384 || depth > 128 || (info.IsDirectory && !visited.Add(info.Identity)))
                throw new IOException("单次复制的目录过大、嵌套过深或包含循环，未提交。");

            uint access = LocalDirectory.FileReadAttributes | ReadData | WriteData | WriteEa | WriteAttributes | DeleteAccess;
            if (info.IsDirectory)
                access |= AppendData | Traverse;
            var createdItem = LocalDirectory.OpenRelative(newParent, newName, access, ShareRead, CreateNew,
                info.IsDirectory ? DirectoryOnly : FileOnly, out int code, refuseReparse: true)
                ?? throw NativeFailure("无法创建副本", code);
            var node = new CopyNode(newName, info.IsDirectory, createdItem);
            if (container is null)
                root = node;
            else
                container.Children.Add(node);
            created++;
            node.Identity = LocalDirectory.GetIdentity(createdItem) ??
                throw new IOException("无法确认刚创建副本的文件系统标识。");

            if (info.IsDirectory)
            {
                foreach (var entry in ReadTreeLevel(old, info.Identity.VolumeSerial, token))
                {
                    string childPath = Path.Join(oldPath, entry.Name);
                    using var child = OpenVerified(old, childPath, entry.Id, entry.IsDirectory, SourceAccess.Copy);
                    Clone(child, childPath, Inspect(child), createdItem, entry.Name, node, depth + 1);
                }
            }
            // Windows streams also preserve alternate streams such as Zone.Identifier.
            // Do not copy ACLs: a copy inherits its destination's security.
            CopyBackupStreams(old, createdItem, pool.Memory.Span, token);
            VerifyUnchanged(old, oldPath, info);
            if (Inspect(createdItem).Identity != node.Identity)
                throw new IOException("无法确认新建的副本，没有提交。");
            WriteCopyMetadata(createdItem, info.Basic);
        }
    }

    private sealed class CopyNode(string name, bool directory, SafeFileHandle handle)
    {
        internal readonly string Name = name;
        internal readonly bool IsDirectory = directory;
        internal readonly List<CopyNode> Children = [];
        internal SafeFileHandle? Handle = handle;
        internal DirectoryIdentity? Identity;
    }

    private static void CloseDescendants(CopyNode node)
    {
        foreach (var child in node.Children)
        {
            CloseDescendants(child);
            child.Handle?.Dispose();
            child.Handle = null;
        }
    }

    private static void VerifyCopy(CopyNode node, SafeFileHandle handle, string path, ulong volume,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = Inspect(handle, path);
        if (current.Identity != node.Identity || current.IsDirectory != node.IsDirectory)
            throw new IOException("中间副本的标识与创建时不一致，未提交。");
        if (!node.IsDirectory)
            return;

        var checkedChildren = ReadTreeLevel(handle, volume, token);
        if (checkedChildren.Count != node.Children.Count)
            throw new IOException("中间副本的目录内容已变化，未提交。");
        var actual = checkedChildren.ToDictionary(item => item.Name, StringComparer.Ordinal);
        foreach (var child in node.Children)
        {
            if (!actual.TryGetValue(child.Name, out var entry) || entry.Id != child.Identity ||
                entry.IsDirectory != child.IsDirectory)
                throw new IOException("中间副本的目录内容已变化，未提交。");
            string childPath = Path.Join(path, child.Name);
            using var opened = OpenVerified(handle, childPath, child.Identity, child.IsDirectory, SourceAccess.Check);
            VerifyCopy(child, opened, childPath, volume, token);
        }
        VerifyUnchanged(handle, path, current);
    }

    private static bool IsCollision(IOException error) =>
        error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7);

    private static string CopyName(string name, bool directory, int attempt)
    {
        string extension = directory ? "" : Path.GetExtension(name);
        string stem = name[..(name.Length - extension.Length)];
        string suffix = attempt == 1 ? " - 副本" : $" - 副本 ({attempt})";
        if (extension.Length + suffix.Length >= 255)
        {
            extension = "";
            stem = name;
        }
        int size = Math.Min(stem.Length, 255 - extension.Length - suffix.Length);
        if (size < stem.Length && char.IsHighSurrogate(stem[size - 1]))
            size--;
        return stem[..size] + suffix + extension;
    }

    private static bool Rollback(CopyNode node, SafeFileHandle parent, string? publishedName = null)
    {
        // This is private rollback, not a user delete route. Only objects that
        // this invocation itself created by exclusive CREATE_NEW are eligible.
        const uint dispositionInfoEx = 21;
        uint deleteIgnoringReadOnly = 1 | 16;
        using var handle = node.Handle ?? LocalDirectory.OpenRelative(parent, publishedName ?? node.Name,
            LocalDirectory.FileReadAttributes | ReadData | DeleteAccess, ShareRead, OpenExisting,
            node.IsDirectory ? DirectoryOnly : FileOnly, out _, refuseReparse: true);
        if (handle is null || (node.Handle is null &&
            (node.Identity is null || LocalDirectory.GetIdentity(handle) != node.Identity)))
            return false;
        bool cleaned = true;
        for (int i = node.Children.Count - 1; i >= 0; i--)
        {
            if (!Rollback(node.Children[i], handle))
                cleaned = false;
        }
        return cleaned && SetDisposition(handle, dispositionInfoEx, in deleteIgnoringReadOnly, sizeof(uint));
    }

    private static unsafe void CopyBackupStreams(SafeFileHandle from, SafeFileHandle to, Span<byte> buffer,
        CancellationToken token)
    {
        nint read = 0, write = 0;
        try
        {
            fixed (byte* data = buffer)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!BackupRead(from, data, (uint)buffer.Length, out uint bytes, false, false, ref read))
                        throw NativeFailure("无法读取文件数据流", Marshal.GetLastPInvokeError());
                    if (bytes == 0)
                        break;
                    if (!BackupWrite(to, data, bytes, out uint written, false, false, ref write))
                        throw NativeFailure("无法写入文件数据流", Marshal.GetLastPInvokeError());
                    if (written != bytes)
                        throw new IOException("没有完整写入文件数据流。");
                }
            }
        }
        finally
        {
            if (write != 0)
                _ = BackupWrite(to, null, 0, out _, true, false, ref write);
            if (read != 0)
                _ = BackupRead(from, null, 0, out _, true, false, ref read);
        }
    }

    private static void WriteCopyMetadata(SafeFileHandle item, BasicInfo original)
    {
        original.ChangeTime = 0; // a new file has its own change time
        original.Attributes &= FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive |
            FileAttributes.NotContentIndexed;
        if (original.Attributes == 0)
            original.Attributes = FileAttributes.Normal;
        if (!SetBasic(item, 0, in original, 40))
            throw NativeFailure("无法写入副本的时间或属性", Marshal.GetLastPInvokeError());
    }

    private static unsafe void Rename(SafeFileHandle item, SafeFileHandle destination, string name)
    {
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException("安全移动与复制提交需要 Windows x64。");
        if (!IsOrdinaryName(name))
            throw new IOException("目标名称无法安全使用。");

        // x64 FILE_RENAME_INFORMATION; ReplaceIfExists stays zero.
        int nameBytes = checked(name.Length * sizeof(char)), size = 24 + nameBytes;
        byte* data = stackalloc byte[size];
        new Span<byte>(data, size).Clear();
        *(nint*)(data + 8) = destination.DangerousGetHandle();
        *(int*)(data + 16) = nameBytes;
        name.CopyTo(new Span<char>(data + 20, name.Length));
        int status = NtSetInformationFile(item, out _, data, (uint)size, 10);
        GC.KeepAlive(destination);
        if (status < 0)
            throw NativeFailure("无法提交操作", (int)RtlNtStatusToDosError(status));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock status,
        byte* buffer, uint length, uint fileInformationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle handle, uint infoClass, in uint value, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBasic(SafeFileHandle handle, uint infoClass, in BasicInfo value, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool BackupRead(SafeFileHandle handle, byte* buffer, uint length, out uint read,
        [MarshalAs(UnmanagedType.Bool)] bool abort, [MarshalAs(UnmanagedType.Bool)] bool processSecurity, ref nint context);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool BackupWrite(SafeFileHandle handle, byte* buffer, uint length, out uint written,
        [MarshalAs(UnmanagedType.Bool)] bool abort, [MarshalAs(UnmanagedType.Bool)] bool processSecurity, ref nint context);
}
