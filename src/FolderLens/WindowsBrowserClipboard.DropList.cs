using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed partial class WindowsBrowserClipboard
{
    private const int DropFilesHeader = 20, MaxDropBytes = 4 * 1024 * 1024, MaxDropItems = 1024, MaxPathChars = 32_767;

    private static byte[] EncodeDropList(string path)
    {
        byte[] bytes = new byte[DropFilesHeader + (path.Length + 2) * sizeof(char)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, DropFilesHeader);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1); // DROPFILES.fWide
        MemoryMarshal.AsBytes(path.AsSpan()).CopyTo(bytes.AsSpan(DropFilesHeader));
        return bytes; // Both null terminators come from the zero-initialized allocation.
    }

    private static byte[] EncodeEffect(uint effect)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, effect);
        return bytes;
    }

    private static unsafe string[]? ReadDropList(nint memory)
    {
        nuint length = memory == 0 ? 0 : GlobalSize(memory);
        if (length is not (>= DropFilesHeader + 2 and <= MaxDropBytes))
            return null;
        int size = (int)length;
        nint address = GlobalLock(memory);
        if (address == 0)
            return null;
        try
        {
            var bytes = new ReadOnlySpan<byte>((void*)address, size);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (offset < DropFilesHeader || offset > size - 2)
                return null;
            bool wide = BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]) != 0;
            if (wide && ((offset & 1) != 0 || size - offset < 4))
                return null;
            return wide
                ? ReadWidePaths(MemoryMarshal.Cast<byte, char>(bytes[offset..]))
                : ReadAnsiPaths(bytes[offset..]);
        }
        finally { GlobalUnlock(memory); }
    }

    private static string[]? ReadWidePaths(ReadOnlySpan<char> raw)
    {
        var paths = new List<string>();
        while (!raw.IsEmpty)
        {
            int end = raw.IndexOf('\0');
            if (end == 0)
                return paths.Count == 0 ? null : paths.ToArray();
            if (end < 0 || end > MaxPathChars || paths.Count == MaxDropItems ||
                !TryLocalPath(raw[..end].ToString(), out string path))
                return null;
            paths.Add(path);
            raw = raw[(end + 1)..];
        }
        return null;
    }

    private static unsafe string[]? ReadAnsiPaths(ReadOnlySpan<byte> raw)
    {
        var paths = new List<string>();
        while (!raw.IsEmpty)
        {
            int end = raw.IndexOf((byte)0);
            if (end == 0)
                return paths.Count == 0 ? null : paths.ToArray();
            if (end < 0 || end > MaxPathChars * 4 || paths.Count == MaxDropItems)
                return null;
            string? value;
            fixed (byte* input = raw)
            {
                const uint systemAnsi = 0, rejectInvalidBytes = 8;
                int length = MultiByteToWideChar(systemAnsi, rejectInvalidBytes, input, end, null, 0);
                if (length <= 0 || length > MaxPathChars)
                    return null;
                char[] text = new char[length];
                fixed (char* output = text)
                    value = MultiByteToWideChar(systemAnsi, rejectInvalidBytes, input, end, output, length) == length
                        ? new string(text) : null;
            }
            if (value is null || !TryLocalPath(value, out string path))
                return null;
            paths.Add(path);
            raw = raw[(end + 1)..];
        }
        return null;
    }

    private static bool TryLocalPath(string value, out string path)
    {
        path = "";
        if (value.Length is < 4 or > MaxPathChars || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] != '\\')
            return false; // No UNC, device namespace, drive-relative path or URL.
        var parts = value.AsSpan(3);
        if (parts[^1] == '\\')
            parts = parts[..^1]; // A directory may come with one final separator.
        if (parts.IsEmpty || parts[^1] == '\\')
            return false;
        foreach (var segment in parts.Split('\\'))
        {
            var component = parts[segment];
            if (component.IsEmpty || component[^1] is '.' or ' ' ||
                component.ContainsAny("/:<>|\"?*") || IsDosDevice(component))
                return false;
            foreach (char character in component)
                if (character < ' ')
                    return false;
        }
        path = value[^1] == '\\' ? value[..^1] : value;
        return true;
    }

    private static bool IsDosDevice(ReadOnlySpan<char> component)
    {
        int dot = component.IndexOf('.');
        var stem = (dot >= 0 ? component[..dot] : component).TrimEnd(' ');
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && stem[^1] is >= '1' and <= '9' or '¹' or '²' or '³' &&
                (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
                 stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int MultiByteToWideChar(uint codePage, uint flags,
        byte* input, int byteCount, char* output, int charCount);
}
