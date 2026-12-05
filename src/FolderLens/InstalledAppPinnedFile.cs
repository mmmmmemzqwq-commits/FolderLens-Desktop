using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static class InstalledAppPinnedFile
{
    private const uint Unsafe = 0x10 | 0x40 | 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000;
    internal static string? LocalPath(string? value)
    {
        if (value is null || value.Length is < 3 or > 2048 || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] is not ('\\' or '/') || value.Any(char.IsControl) ||
            value.AsSpan(2).ContainsAny(":<>|\"?*") || value[3..].Split('\\', '/').Any(component =>
                component is "." or ".." || (component.Length > 0 && component[^1] is ('.' or ' ')))) return null;
        string path;
        try { path = LocalDirectory.NormalizePath(value); }
        catch (ArgumentException) { return null; }
        return LocalDirectory.IsFixedDrive(path) ? path : null;
    }

    internal static SafeFileHandle? Open(string? value, CancellationToken token, bool readData = true)
    {
        token.ThrowIfCancellationRequested();
        var path = LocalPath(value);
        if (path is null || path.Length <= 3) return null;
        string? parentPath = Path.GetDirectoryName(path);
        if (parentPath is null) return null;
        try
        {
            using var parent = LocalDirectory.OpenPath(parentPath, list: false, token, out _);
            if (parent is null || LocalDirectory.GetIdentity(parent) is not { } parentId) return null;
            var handle = LocalDirectory.OpenRelative(parent, Path.GetFileName(path), LocalDirectory.FileReadAttributes | (readData ? 1u : 0u),
                1, 1, 0x40, out _, refuseReparse: true);
            if (handle is null) return null;
            if (GetFileInformationByHandleEx(handle, 9, out var info, 8) && (info.Attributes & Unsafe) == 0 &&
                LocalDirectory.GetIdentity(handle) is { } fileId && fileId.VolumeSerial == parentId.VolumeSerial)
                return handle;
            handle.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal static byte[]? Read(string? value, int maximum, CancellationToken token)
    {
        using var handle = Open(value, token);
        return handle is null ? null : Read(handle, maximum, token);
    }

    internal static byte[]? Read(SafeFileHandle handle, int maximum, CancellationToken token)
    {
        try
        {
            long length = RandomAccess.GetLength(handle);
            if (length <= 0 || length > maximum) return null;
            byte[] data = new byte[(int)length];
            int total = 0;
            while (total < data.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(handle, data.AsSpan(total), total);
                if (count == 0) return null;
                total += count;
            }
            return RandomAccess.GetLength(handle) == length ? data : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { internal uint Attributes, Tag; }
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, uint infoClass, out AttributeTag info, uint size);
}
