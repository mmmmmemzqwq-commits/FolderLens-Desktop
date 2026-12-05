using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private const uint ReadData = 1, WriteData = 2, AppendData = 4, ReadEa = 8, WriteEa = 0x10,
        Traverse = 0x20, WriteAttributes = 0x100, DeleteAccess = 0x10000;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const uint OpenExisting = 1, CreateNew = 2, DirectoryOnly = 1, FileOnly = 0x40;
    private const string CopyPrefix = ".folderlens-copy-";
    private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.System |
        FileAttributes.Device | FileAttributes.Offline | (FileAttributes)(0x40000 | 0x80000 | 0x100000 | 0x400000);
    private static readonly HashSet<string> ProtectedTopNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "Recycler", "Recycled", "System Volume Information", "Recovery", "Boot", "EFI",
        "Documents and Settings", "Config.Msi", "Windows", "Windows.old", "WinSxS", "Program Files",
        "Program Files (x86)", "ProgramData", "PerfLogs", "pagefile.sys", "swapfile.sys", "hiberfil.sys",
        "bootmgr", "bootnxt"
    };
    private static readonly string[] ProtectedPaths = new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-M4.2-Preview"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot1"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot2"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot3"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot4"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot5"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P0-02"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P1-01"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P1-02"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P1-03"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P1-04"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderLens-Desktop-Pilot6-P2-01"),
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), PreviewStorage.AppFolder)
    }.Where(path => Path.IsPathFullyQualified(path)).ToArray();

    private enum SourceAccess { Check, Copy, Move, Recycle }

    private static string RoutePath(ContentsFolder[] route) => route.Length != 0 ? route[^1].Path :
        throw new IOException("无法验证当前目录。");

    private static string ParentOf(string path) => Path.GetDirectoryName(path) ??
        throw new IOException("不支持直接操作磁盘根目录。");

    private static bool ContainsPath(string parent, string path) =>
        string.Equals(parent, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + "\\", StringComparison.OrdinalIgnoreCase);

    private static string CheckedPath(string raw, bool source, bool allowRoot = false)
    {
        string path = LocalDirectory.NormalizePath(raw);
        if (!string.Equals(path, raw.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
            !LocalDirectory.IsFixedDrive(path))
            throw new IOException("只支持普通本机固定磁盘上的规范文件系统路径。");
        if (path.Length == 3)
        {
            if (allowRoot)
                return path;
            throw new IOException("不支持直接操作磁盘根目录。");
        }

        string[] components = path[3..].Split('\\');
        if (components.Any(name => !IsOrdinaryName(name)))
            throw new IOException("路径包含不受支持的文件系统名称。");
        if (ProtectedTopNames.Contains(components[0]) || components.Any(name =>
                name.StartsWith(CopyPrefix, StringComparison.OrdinalIgnoreCase)) ||
            ProtectedPaths.Any(protectedPath => ContainsPath(protectedPath, path) ||
                (source && ContainsPath(path, protectedPath))))
            throw new IOException("不支持操作系统、回收站、应用恢复数据或其他受保护位置。");
        return path;
    }

    private static bool IsOrdinaryName(string name)
    {
        if (name.Length is < 1 or > 255 || name.AsSpan().ContainsAny("\\/:*?\"<>|") ||
            name.AsSpan().ContainsAnyInRange('\0', '\u001f') || name[^1] is '.' or ' ')
            return false;
        var stem = name.AsSpan();
        int dot = stem.IndexOf('.');
        if (dot >= 0)
            stem = stem[..dot].TrimEnd();
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return false;
        return stem.Length != 4 || !(stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
            stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) ||
            stem[3] is not (>= '0' and <= '9' or '¹' or '²' or '³');
    }

    private static void RequirePath(SafeFileHandle handle, string expected)
    {
        if (!string.Equals(LocalHandlePath.GetCanonicalPath(handle), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件或目录的真实路径与所选路径不一致，或名称已改变。");
    }

    private sealed class FolderPin : IDisposable
    {
        private readonly List<SafeFileHandle> _parents;
        internal string Path { get; }
        internal SafeFileHandle Handle { get; }
        internal DirectoryIdentity Identity { get; }

        private FolderPin(string path, List<SafeFileHandle> parents, SafeFileHandle handle, DirectoryIdentity identity) =>
            (Path, _parents, Handle, Identity) = (path, parents, handle, identity);

        internal static FolderPin Open(string path, ContentsFolder[]? route, CancellationToken token)
        {
            path = CheckedPath(path, source: false, allowRoot: true);
            var parents = new List<SafeFileHandle>();
            SafeFileHandle? handle = null;
            try
            {
                handle = LocalDirectory.OpenPath(path, list: true, token, out var issue, parents) ??
                    throw new IOException("无法验证目录：" + issue);
                var info = Inspect(handle, path, allowSystemVolumeRoot: path.Length == 3);
                if (!info.IsDirectory)
                    throw new IOException("当前路径不是普通文件夹。");
                RequireRegularVolume(handle);
                if (route is not null)
                {
                    if (!string.Equals(CheckedPath(RoutePath(route), false, allowRoot: true), path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("选中项不在当前目录。");
                    var previous = (string?)null;
                    foreach (var entry in route)
                    {
                        token.ThrowIfCancellationRequested();
                        string expected = CheckedPath(entry.Path, false, allowRoot: true);
                        if (!ContainsPath(expected, path) || (previous is not null &&
                            !string.Equals(ParentOf(expected), previous, StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("目录导航路径已变化。");
                        int index = expected.Length == 3 ? 0 : 1 + expected[3..].Count(c => c == '\\');
                        var atRoute = index == parents.Count ? handle : parents[index];
                        if (!string.Equals(LocalHandlePath.GetCanonicalPath(atRoute), expected, StringComparison.OrdinalIgnoreCase)
                            || LocalDirectory.GetIdentity(atRoute) != entry.Identity)
                            throw new IOException("目录已改名、替换或移除；请刷新后重试。");
                        previous = expected;
                    }
                }
                return new FolderPin(path, parents, handle, info.Identity);
            }
            catch
            {
                handle?.Dispose();
                for (int i = parents.Count - 1; i >= 0; i--)
                    parents[i].Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Handle.Dispose();
            for (int i = _parents.Count - 1; i >= 0; --i)
                _parents[i].Dispose();
        }
    }

    private readonly record struct ItemInfo(DirectoryIdentity Identity, bool IsDirectory, BasicInfo Basic);

    private static ItemInfo Inspect(SafeFileHandle handle, string? expectedPath = null, bool allowSystemVolumeRoot = false)
    {
        // The mounted NTFS root itself can carry SYSTEM; permit that attribute
        // only on the already-validated drive root used as a parent, never an item.
        var disallowed = allowSystemVolumeRoot ? UnsafeAttributes & ~FileAttributes.System : UnsafeAttributes;
        if (GetFileType(handle) != 1 || !GetStandard(handle, 1, out var standard, 24) ||
            standard.DeletePending != 0 || (standard.Directory == 0 && standard.NumberOfLinks != 1) ||
            !GetBasic(handle, 0, out var basic, 40) || (basic.Attributes & disallowed) != 0 ||
            LocalDirectory.GetIdentity(handle) is not { } identity)
            throw new IOException("项目不是可核验的普通本机文件或文件夹，或包含链接、系统、脱机属性。");
        if (expectedPath is not null)
            RequirePath(handle, expectedPath);
        return new(identity, standard.Directory != 0, basic);
    }

    private static SafeFileHandle OpenSource(FolderPin parent, string path, BrowserFileItem item,
        SourceAccess mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!string.Equals(ParentOf(path), parent.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("找不到项目对应的已验证父目录。");
        return OpenVerified(parent.Handle, path, item.Identity, item.IsDirectory, mode);
    }

    private static SafeFileHandle OpenVerified(SafeFileHandle parent, string path, DirectoryIdentity? identity,
        bool? isDirectory, SourceAccess mode)
    {
        string name = System.IO.Path.GetFileName(path);
        if (!IsOrdinaryName(name) || name.StartsWith(CopyPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("项目的名称不适合安全操作。");
        uint access = LocalDirectory.FileReadAttributes | ReadData;
        uint share = ShareRead;
        if (mode is SourceAccess.Copy)
            access |= ReadEa;
        if (mode is SourceAccess.Move)
            access |= DeleteAccess;
        if (mode is SourceAccess.Check)
            share |= ShareWrite;
        if (mode is SourceAccess.Recycle)
            share |= ShareDelete;
        var result = LocalDirectory.OpenRelative(parent, name, access, share,
            OpenExisting, 0, out int error, refuseReparse: true)
            ?? throw NativeFailure("无法打开项目", error);
        try
        {
            var actual = Inspect(result, path);
            if ((identity is not null && identity != actual.Identity) ||
                (isDirectory is not null && isDirectory != actual.IsDirectory))
                throw new IOException("项目已在同名位置被替换，原操作未执行。");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void CheckTree(SafeFileHandle root, string path, ItemInfo rootInfo, CancellationToken token)
    {
        var visited = new HashSet<DirectoryIdentity>();
        Visit(root, path, rootInfo, 0);
        void Visit(SafeFileHandle handle, string current, ItemInfo info, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (!info.IsDirectory)
                return;
            if (depth > 128 || !visited.Add(info.Identity))
                throw new IOException("目录嵌套过深或包含循环，未处理。");
            foreach (var entry in ReadTreeLevel(handle, info.Identity.VolumeSerial, token))
            {
                string childPath = Path.Join(current, entry.Name);
                using var child = OpenVerified(handle, childPath, entry.Id, entry.IsDirectory, SourceAccess.Check);
                Visit(child, childPath, Inspect(child), depth + 1);
            }
            VerifyUnchanged(handle, current, info);
        }
    }

    private readonly record struct TreeEntry(string Name, DirectoryIdentity Id, bool IsDirectory);

    private static List<TreeEntry> ReadTreeLevel(SafeFileHandle folder, ulong volume, CancellationToken token)
    {
        var directories = new List<LocalDirectory.Entry>();
        var entries = new List<TreeEntry>();
        var issue = LocalDirectory.ReadContents(folder, directories, null, token, captureIds: true,
            metadata: (name, _, flags, _, _, _, fileIssue, id) =>
            {
                if (fileIssue != ScanIssue.None || (flags & UnsafeAttributes) != 0 || id == default)
                    throw new IOException("目录中含有链接、受保护、脱机或身份未知的项目。");
                entries.Add(new(name.ToString(), new(volume, id), false));
            });
        if (issue != ScanIssue.None || directories.Any(item => item.Issue != ScanIssue.None || item.Id == default))
            throw new IOException("目录中含有链接、受保护、脱机或无法完整验证的子目录。");
        entries.AddRange(directories.Select(item => new TreeEntry(item.Name, new(volume, item.Id), true)));
        return entries;
    }

    private static void VerifyUnchanged(SafeFileHandle handle, string path, ItemInfo before)
    {
        var after = Inspect(handle, path);
        if (after.Identity != before.Identity || after.IsDirectory != before.IsDirectory ||
            after.Basic.ChangeTime != before.Basic.ChangeTime || after.Basic.LastWriteTime != before.Basic.LastWriteTime)
            throw new IOException("操作期间文件或文件夹发生变化，未提交。");
    }

    private static unsafe void RequireRegularVolume(SafeFileHandle handle)
    {
        Span<char> fs = stackalloc char[32];
        fixed (char* pointer = fs)
        {
            if (!GetVolumeInformationByHandleW(handle, 0, 0, 0, 0, 0, pointer, (uint)fs.Length) ||
                !(fs.StartsWith("NTFS\0", StringComparison.OrdinalIgnoreCase) ||
                  fs.StartsWith("ReFS\0", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("只支持可验证身份的固定本机 NTFS 或 ReFS 卷。");
        }
    }

    private static IOException NativeFailure(string action, int error) => new(action + "：" + (error switch
    {
        2 or 3 or 303 => "文件或目录已不存在",
        5 or 65 or 1314 => "当前用户没有相应权限",
        17 => "源与目标不在同一卷",
        32 or 33 or 1224 => "文件或目录正在使用",
        80 or 183 => "目标已存在，没有覆盖",
        4350 or 4395 => "不处理链接或脱机项目",
        _ => new Win32Exception(error).Message
    }) + "。", unchecked((int)(0x80070000u | (uint)error)));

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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandard(SafeFileHandle handle, uint infoClass, out StandardInfo value, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle handle, uint infoClass, out BasicInfo value, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetVolumeInformationByHandleW(SafeFileHandle handle, nint volumeName,
        uint volumeNameLength, nint serial, nint maxComponentLength, nint flags, char* fs, uint fsLength);
}
