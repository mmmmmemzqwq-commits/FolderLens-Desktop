using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private const uint ReadControl = 0x20000, WriteDacl = 0x40000;
    private const uint ReadMoveData = LocalDirectory.FileReadAttributes | ReadData | ReadEa;
    private const uint ShareAll = ShareRead | ShareWrite | ShareDelete;

    private static void MoveCrossVolume(FolderPin source, FolderPin target, SafeFileHandle initial, string sourcePath,
        ItemInfo initialInfo, string finalName, CancellationToken token, Action<CrossVolumeStage, string, string>? probe,
        Action? checkAuthority)
    {
        // The ordinary create/copy route is deliberately separate: a move must prove
        // both ends before allowing the source to leave its current name.
        using (var conflict = LocalDirectory.OpenRelative(target.Handle, finalName, LocalDirectory.FileReadAttributes,
            ShareAll, OpenExisting, 0, out int error, refuseReparse: true))
            if (conflict is not null || error is not (2 or 3))
                throw new IOException("目标同名项目已存在或无法核验，没有覆盖；原件未改动。");

        string stageName = CopyPrefix + Guid.NewGuid().ToString("N");
        string stagePath = Path.Join(target.Path, stageName), finalPath = Path.Join(target.Path, finalName);
        var manifest = new Dictionary<CopyNode, MoveEntry>();
        CopyNode? root = null;
        bool published = false, recycleRequested = false, originalStillThere = false;
        SafeFileHandle? targetRoot = null;
        var sourcePins = new List<SafeFileHandle>();
        var targetPins = new List<SafeFileHandle>();
        Exception? failure = null;
        try
        {
            Clone(initial, sourcePath, initialInfo, target.Handle, stageName, null, 0);
            initial.Dispose();
            CloseDescendants(root!);
            root!.Handle!.Dispose();
            root.Handle = null;
            Checkpoint(CrossVolumeStage.StageCopied, stagePath);
            Checkpoint(CrossVolumeStage.BeforePublish, stagePath);

            targetRoot = OpenMoveNode(target.Handle, stageName, stagePath, root.Identity,
                root.IsDirectory, ReadMoveData | ReadControl | WriteDacl | DeleteAccess, ShareRead);
            root.Handle = targetRoot;
            FreezeTree(root, targetRoot, stagePath);
            using (var sourceRoot = OpenVerified(source.Handle, sourcePath, initialInfo.Identity, root.IsDirectory, SourceAccess.Copy))
                VerifyMoveTree(root, source.Handle, sourceRoot, sourcePath, true, null);
            VerifyMoveTree(root, target.Handle, targetRoot, stagePath, false, null);
            token.ThrowIfCancellationRequested();
            checkAuthority?.Invoke();
            // Directory rename needs closed descendants. Their DACLs remain in force
            // during the rename, and the root remains impossible to replace.
            Rename(targetRoot, target.Handle, finalName);
            published = true;

            Checkpoint(CrossVolumeStage.BeforeRecycle, finalPath);
            // The rename handle has DELETE access, which would require DELETE sharing
            // on named streams. Reacquire an identity-checked read pin while the
            // unpublished-copy DACL still protects every item in the now-visible tree.
            targetRoot.Dispose();
            targetRoot = root.Handle = null;
            targetRoot = OpenMoveNode(target.Handle, finalName, finalPath, root.Identity,
                root.IsDirectory, ReadMoveData | ReadControl | WriteDacl, ShareRead);
            VerifyMoveTree(root, target.Handle, targetRoot, finalPath, sourceSide: false, targetPins);
            Checkpoint(CrossVolumeStage.BeforeRestorePermissions, finalPath);
            var restoreErrors = new List<string>();
            RestoreTree(root, targetRoot, finalPath, restoreErrors);
            if (restoreErrors.Count > 0)
                throw new IOException("副本的正常权限未能全部恢复：" + string.Join("；", restoreErrors.Take(3)));

            using var lastSource = OpenVerified(source.Handle, sourcePath, initialInfo.Identity,
                root.IsDirectory, SourceAccess.Copy);
            VerifyMoveTree(root, source.Handle, lastSource, sourcePath, sourceSide: true, sourcePins);
            Checkpoint(CrossVolumeStage.BeforeHandoff, finalPath);
            RecycleInShell(source, sourcePath, lastSource, initialInfo, token, () =>
            {
                // The Shell is already bound, but has not touched either path.
                // The known objects/data still deny writes and name replacement
                // after restoring normal ACLs; verify each live namespace again.
                VerifyMoveTree(root, target.Handle, targetRoot, finalPath, false, null);
                VerifyMoveTree(root, source.Handle, lastSource, sourcePath, true, null);
                token.ThrowIfCancellationRequested();
                checkAuthority?.Invoke();
                // Holding descendants bars the Windows Shell from moving an entire
                // NTFS directory into its source volume's Recycle Bin.
                ReleasePins(sourcePins);
                recycleRequested = true;
            });
        }
        catch (Exception error)
        {
            failure = error;
            if (recycleRequested)
            {
                try
                {
                    using var remaining = OpenVerified(source.Handle, sourcePath, initialInfo.Identity,
                        initialInfo.IsDirectory, SourceAccess.Check);
                    originalStillThere = true;
                }
                catch (Exception checkError) when (IsFileFailure(checkError)) { }
            }
        }
        finally
        {
            ReleasePins(sourcePins);
            ReleasePins(targetPins);
            if (root is not null && !recycleRequested && failure is not null)
            {
                string candidate = published ? finalPath : stagePath;
                var restoreErrors = new List<string>();
                if (manifest.TryGetValue(root, out var entry) && entry.OriginalDacl is not null)
                {
                    if (targetRoot is null)
                    {
                        try
                        {
                            targetRoot = OpenMoveNode(target.Handle, published ? finalName : stageName, candidate,
                                root.Identity, root.IsDirectory, ReadMoveData | ReadControl | WriteDacl, ShareRead);
                        }
                        catch (Exception error) when (IsFileFailure(error)) { restoreErrors.Add(error.Message); }
                    }
                    RestoreTree(root, targetRoot, candidate, restoreErrors);
                }
                if (restoreErrors.Count > 0)
                    failure = new IOException("副本的正常权限未能全部恢复：" + string.Join("；", restoreErrors.Take(3)), failure);
                targetRoot?.Dispose();
                if (ReferenceEquals(root.Handle, targetRoot))
                    root.Handle = null;
                if (!Rollback(root, target.Handle, published ? finalName : null))
                    failure = new IOException("未提交；未能完全清理本次创建的副本：" + candidate + "。 " + failure.Message, failure);
            }
            targetRoot?.Dispose();
            if (root is not null)
            {
                CloseDescendants(root);
                root.Handle?.Dispose();
            }
        }
        if (failure is not null)
        {
            if (recycleRequested)
                throw new IOException((originalStillThere ? "原件仍在源位置，未进入 Windows 回收站。"
                    : "未能确认原件已移入 Windows 回收站。") + "没有尝试永久删除。" +
                    " 已校验副本保留在 " + finalPath + "。 " + failure.Message, failure);
            if (failure is OperationCanceledException)
                token.ThrowIfCancellationRequested();
            throw new IOException("未移动原件。 " + failure.Message, failure);
        }

        void Checkpoint(CrossVolumeStage stage, string candidate)
        {
            token.ThrowIfCancellationRequested();
            probe?.Invoke(stage, sourcePath, candidate);
            token.ThrowIfCancellationRequested();
        }

        void Clone(SafeFileHandle old, string oldPath, ItemInfo info, SafeFileHandle newParent,
            string name, CopyNode? container, int depth)
        {
            token.ThrowIfCancellationRequested();
            if ((info.Basic.Attributes & (FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0 ||
                manifest.Count >= 16_384 || depth > 128)
                throw new IOException("不移动加密、稀疏、过深或过大的目录树。");
            uint access = ReadMoveData | WriteData | WriteEa | WriteAttributes | DeleteAccess | ReadControl | WriteDacl;
            if (info.IsDirectory)
                access |= AppendData | Traverse;
            var copy = LocalDirectory.OpenRelative(newParent, name, access, ShareRead, CreateNew,
                info.IsDirectory ? DirectoryOnly : FileOnly, out int error, refuseReparse: true)
                ?? throw NativeFailure("无法独占创建中间副本", error);
            var node = new CopyNode(name, info.IsDirectory, copy);
            if (container is null)
                root = node;
            else
                container.Children.Add(node);
            node.Identity = LocalDirectory.GetIdentity(copy) ?? throw new IOException("无法读取新建副本的文件系统标识。");
            var item = new MoveEntry(info, ReadMoveStreams(old, info.IsDirectory, token, copy));
            manifest.Add(node, item);
            if (info.IsDirectory)
            {
                foreach (var child in ReadTreeLevel(old, info.Identity.VolumeSerial, token))
                {
                    string childPath = Path.Join(oldPath, child.Name);
                    using var oldChild = OpenVerified(old, childPath, child.Id, child.IsDirectory, SourceAccess.Copy);
                    Clone(oldChild, childPath, Inspect(oldChild, childPath), copy, child.Name, node, depth + 1);
                }
            }
            else if (!FlushMoveFile(copy))
                throw NativeFailure("无法刷新副本的数据", Marshal.GetLastPInvokeError());
            VerifyUnchanged(old, oldPath, info);
            WriteCopyMetadata(copy, info.Basic);
        }

        void FreezeTree(CopyNode node, SafeFileHandle handle, string path)
        {
            token.ThrowIfCancellationRequested();
            // Only set security on objects matched to our own successful CREATE_NEW.
            var actual = Inspect(handle, path);
            if (actual.Identity != node.Identity || actual.IsDirectory != node.IsDirectory)
                throw new IOException("中间副本已在同名位置被替换，没有改动替代项。");
            var entry = manifest[node];
            byte[] previous = ReadMoveDacl(handle);
            entry.OriginalDacl = previous;
            ApplyMoveDacl(handle, DenyMoveChanges(previous));
            foreach (var child in node.Children)
            {
                string childPath = Path.Join(path, child.Name);
                using var opened = OpenMoveNode(handle, child.Name, childPath, child.Identity, child.IsDirectory,
                    ReadMoveData | ReadControl | WriteDacl, ShareRead);
                FreezeTree(child, opened, childPath);
            }
        }

        void RestoreTree(CopyNode node, SafeFileHandle? rootHandle, string path, List<string> errors)
        {
            if (!manifest.TryGetValue(node, out var entry) || entry.OriginalDacl is null)
                return;
            if (rootHandle is null || rootHandle.IsClosed)
            {
                errors.Add(path);
                return;
            }
            int before = errors.Count;
            foreach (var child in node.Children)
            {
                if (!manifest.TryGetValue(child, out var childEntry) || childEntry.OriginalDacl is null)
                    continue;
                string childPath = Path.Join(path, child.Name);
                try
                {
                    using var opened = OpenMoveNode(rootHandle, child.Name, childPath, child.Identity,
                        child.IsDirectory, ReadMoveData | ReadControl | WriteDacl, ShareAll);
                    RestoreTree(child, opened, childPath, errors);
                }
                catch (Exception error) when (IsFileFailure(error)) { errors.Add(childPath + "：" + error.Message); }
            }
            if (errors.Count != before)
                return;
            try
            {
                ApplyMoveDacl(rootHandle, entry.OriginalDacl);
                entry.OriginalDacl = null;
            }
            catch (Exception error) when (IsFileFailure(error)) { errors.Add(path + "：" + error.Message); }
        }

        void VerifyMoveTree(CopyNode node, SafeFileHandle parent, SafeFileHandle handle, string path, bool sourceSide,
            List<SafeFileHandle>? pins)
        {
            token.ThrowIfCancellationRequested();
            var spec = manifest[node];
            var actual = Inspect(handle, path);
            var identity = sourceSide ? spec.Source.Identity : node.Identity;
            if (actual.Identity != identity || actual.IsDirectory != node.IsDirectory)
                throw new IOException("源或副本在核验期间改变了标识或类型。");
            uint streamSharing = sourceSide ? ShareRead | ShareDelete : ShareRead;
            if (pins is not null)
            {
                foreach (var stream in spec.Streams)
                    if (stream.Name.Length != 0)
                        pins.Add(LockMoveStream(path, stream.Name, actual.Identity, streamSharing));
            }
            RequireMoveStreams(spec.Streams, ReadMoveStreams(handle, node.IsDirectory, token));
            if (sourceSide)
                VerifyUnchanged(handle, path, spec.Source);
            if (!node.IsDirectory)
                return;

            // Directory enumeration on a handle has a cursor. Open a fresh handle
            // for every pass, including when root/children themselves stay pinned.
            using var fresh = OpenMoveNode(parent, Path.GetFileName(path), path, actual.Identity, true, ReadMoveData, ShareAll);
            var contents = ReadTreeLevel(fresh, actual.Identity.VolumeSerial, token);
            if (contents.Count != node.Children.Count)
                throw new IOException("源或副本的目录清单已变化。");
            var names = contents.ToDictionary(item => item.Name, StringComparer.Ordinal);
            foreach (var child in node.Children)
            {
                var childId = sourceSide ? manifest[child].Source.Identity : child.Identity;
                if (!names.TryGetValue(child.Name, out var observed) || observed.Id != childId ||
                    observed.IsDirectory != child.IsDirectory)
                    throw new IOException("源或副本的目录清单已变化。");
                string childPath = Path.Join(path, child.Name);
                var opened = OpenMoveNode(handle, child.Name, childPath, childId, child.IsDirectory, ReadMoveData, ShareRead);
                if (pins is not null)
                {
                    pins.Add(opened);
                    VerifyMoveTree(child, handle, opened, childPath, sourceSide, pins);
                }
                else
                {
                    using (opened)
                        VerifyMoveTree(child, handle, opened, childPath, sourceSide, null);
                }
            }
            if (sourceSide)
                VerifyUnchanged(handle, path, spec.Source);
        }
    }

    private sealed class MoveEntry(ItemInfo source, MoveStream[] streams)
    {
        internal readonly ItemInfo Source = source;
        internal readonly MoveStream[] Streams = streams;
        internal byte[]? OriginalDacl;
    }

    private static SafeFileHandle OpenMoveNode(SafeFileHandle parent, string name, string path,
        DirectoryIdentity? identity, bool directory, uint access, uint sharing)
    {
        var handle = LocalDirectory.OpenRelative(parent, name, access, sharing, OpenExisting,
            directory ? DirectoryOnly : FileOnly, out int error, refuseReparse: true)
            ?? throw NativeFailure("无法锁定待核验项目", error);
        try
        {
            var actual = Inspect(handle, path);
            if (!identity.HasValue || actual.Identity != identity || actual.IsDirectory != directory)
                throw new IOException("项目已在同名位置被替换。");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ReleasePins(List<SafeFileHandle> pins)
    {
        for (int i = pins.Count - 1; i >= 0; --i)
            pins[i].Dispose();
        pins.Clear();
    }

    [DllImport("kernel32.dll", EntryPoint = "FlushFileBuffers", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushMoveFile(SafeFileHandle item);
}
