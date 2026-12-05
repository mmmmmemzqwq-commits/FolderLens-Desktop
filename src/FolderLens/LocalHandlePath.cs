using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static class LocalHandlePath
{
    internal static string? GetCanonicalPath(SafeFileHandle handle)
    {
        char[] buffer = new char[512];
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length && length <= 32768)
        {
            buffer = new char[length + 1];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        // Accept only DOS paths on local volumes, matching the local path contract.
        if (length < 7 || length >= buffer.Length || !buffer.AsSpan().StartsWith(@"\\?\") ||
            !char.IsAsciiLetter(buffer[4]) || buffer[5] != ':' || buffer[6] != '\\')
            return null;
        buffer[4] = char.ToUpperInvariant(buffer[4]);
        return Path.TrimEndingDirectorySeparator(new string(buffer, 4, (int)length - 4));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,
        [Out] char[] path, uint pathLength, uint flags);
}
