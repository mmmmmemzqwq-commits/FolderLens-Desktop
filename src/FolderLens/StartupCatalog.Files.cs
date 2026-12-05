using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class StartupCatalog
{
    private const uint UnsafeFileAttributes = 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000;
    private const uint OpenNoRecall = 0x00400000;
    private const int MaxLinkBytes = 65536, MaxVersionBytes = 65536;
    private static readonly SemaphoreSlim SigningProbe = new(1, 1);
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");

    private sealed class FileInspection(CancellationToken token)
    {
        private const int MaxProbes = 192, MaxTrustProbes = 8, MaxTrustImageBytes = 32 * 1024 * 1024;
        private static readonly TimeSpan TrustBudget = TimeSpan.FromMilliseconds(850);
        private TimeSpan _trustTime;
        private int _probes, _trustProbes;
        private bool _limitReached;
        internal CancellationToken Token { get; } = token;

        private bool RequestProbe()
        {
            Token.ThrowIfCancellationRequested();
            if (_probes < MaxProbes) { ++_probes; return true; }
            _limitReached = true;
            return false;
        }

        internal void AppendLimitNote(List<string> notes)
        {
            if (_limitReached) notes.Add("达到了文件内容读取上限；其余条目仅保留名称或已有线索。");
        }

        internal StartupExecutableProbe? ReadDirectImage(string path) => ReadImage(path, direct: true);
        internal StartupExecutableProbe? ReadShortcutImage(string path) => ReadImage(path, direct: false);

        private StartupExecutableProbe? ReadImage(string path, bool direct)
        {
            if (!RequestProbe()) return null;
            List<SafeFileHandle> retained = [];
            try
            {
                int separator = path.LastIndexOf('\\');
                string parent = path[..(separator == 2 ? 3 : separator)];
                string file = path[(separator + 1)..];
                if (direct)
                {
                    using var pinned = OpenLocalDirectory(parent, list: false, Token, out _, retained);
                    if (pinned is not null) return ReadImageCore(pinned, file, path);
                    DisposeRetained(retained);
                }

                using var directory = OpenLocalDirectory(parent, list: false, Token, out _);
                return directory is null ? null : ReadImageCore(directory, file, null);
            }
            catch (Exception ex) when (IsReadFailure(ex)) { return null; }
            finally { DisposeRetained(retained); }
        }

        internal StartupExecutableProbe? ReadDirectoryImage(SafeFileHandle parent, string file, string path, bool pinned) =>
            RequestProbe() ? ReadImageCore(parent, file, pinned ? path : null) : null;

        private StartupExecutableProbe? ReadImageCore(SafeFileHandle parent, string file, string? trustPath)
        {
            try
            {
                using var stream = OpenOrdinaryFile(parent, file);
                if (stream is null) return null;
                var version = ReadVersionResource(stream, Token);
                return version is null ? null : TryVerifyImage(stream, trustPath, version) ?? new(version, null);
            }
            catch (Exception ex) when (IsReadFailure(ex) || ex is BadImageFormatException) { return null; }
        }

        private StartupExecutableProbe? TryVerifyImage(FileStream stream, string? path, StartupFileMetadata version)
        {
            var remaining = TrustBudget - _trustTime;
            if (path is null || _trustProbes >= MaxTrustProbes || remaining <= TimeSpan.Zero ||
                stream.Length > MaxTrustImageBytes || string.IsNullOrWhiteSpace(version.ProductName) ||
                string.IsNullOrWhiteSpace(version.CompanyName) || !SigningProbe.Wait(0))
                return null;

            ++_trustProbes;
            long started = Stopwatch.GetTimestamp();
            SafeFileHandle? lease = null;
            bool retained = false, scheduled = false;
            try
            {
                var image = lease = stream.SafeFileHandle;
                image.DangerousAddRef(ref retained);
                var work = Task.Run(() =>
                {
                    try
                    {
                        // Both the embedded identity and the signature use this held image; never apply
                        // a signature obtained from another path, a sibling MUI, or a shell-resolved link.
                        return string.Equals(path, LocalHandlePath.GetCanonicalPath(image), StringComparison.OrdinalIgnoreCase)
                            ? InstalledAppsUninstallVerification.ReadSignedStartupIdentity(path, image)
                            : null;
                    }
                    catch (Exception ex) when (IsReadFailure(ex) || ex is System.Security.Cryptography.CryptographicException
                        or BadImageFormatException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                    {
                        return null;
                    }
                    finally
                    {
                        image.DangerousRelease();
                        SigningProbe.Release();
                    }
                });
                scheduled = true;
                var result = work.WaitAsync(remaining, Token).GetAwaiter().GetResult();
                return Stopwatch.GetElapsedTime(started) < remaining ? result : null;
            }
            catch (TimeoutException) { return null; }
            finally
            {
                _trustTime += Stopwatch.GetElapsedTime(started);
                // WinVerifyTrust cannot be interrupted. At most one offline probe can finish
                // after timeout/cancellation, holding its own reference; its result is discarded.
                if (!scheduled)
                {
                    if (retained) lease!.DangerousRelease();
                    SigningProbe.Release();
                }
            }
        }

        internal string? ReadLink(SafeFileHandle parent, string file, long observedLength)
        {
            if (observedLength is < 76 or > MaxLinkBytes || !RequestProbe()) return null;
            try
            {
                using var stream = OpenOrdinaryFile(parent, file);
                if (stream is null || stream.Length is < 76 or > MaxLinkBytes || stream.Length != observedLength)
                    return null;
                Span<byte> header = stackalloc byte[76];
                if (!ReadAt(stream, 0, header) || !TryGetLinkFlags(header, out bool hasIdList)) return null;
                int offset = header.Length;
                Span<byte> field = stackalloc byte[4];
                if (hasIdList)
                {
                    if (!ReadAt(stream, offset, field[..2])) return null;
                    offset += 2 + U16(field, 0);
                }
                if (!ReadAt(stream, offset, field)) return null;
                int size = I32(field, 0);
                if (size < 28 || size > stream.Length - offset) return null;
                var bytes = new byte[size];
                if (!ReadAt(stream, offset, bytes)) return null;
                Token.ThrowIfCancellationRequested();
                return ParseLinkInfo(bytes);
            }
            catch (Exception ex) when (IsReadFailure(ex)) { return null; }
        }
    }

    private static bool IsReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;

    // Pin the physical-volume root, then resolve one component against each already-open
    // parent. Never re-open an untrusted/previously checked pathname.
    private static SafeFileHandle? OpenLocalDirectory(string path, bool list, CancellationToken token, out ScanIssue issue,
        List<SafeFileHandle>? retainedParents = null)
    {
        token.ThrowIfCancellationRequested();
        if (path.Length > 3 && path.EndsWith('\\')) path = path[..^1];
        if (!IsLocalPath(path) || GetFixedVolumeRoot(path[..2]) is not { } deviceRoot)
        {
            issue = ScanIssue.SkippedLink;
            return null;
        }

        // Attribute-only handles do not enforce file sharing. Traverse access makes
        // no-DELETE sharing effective when retaining the path during a state change.
        const uint fileListDirectory = 1, fileTraverse = 0x20;
        uint attributes = LocalDirectory.FileReadAttributes | (retainedParents is null ? 0 : fileTraverse);
        uint share = retainedParents is null ? 7u : 3u;
        var current = OpenVolumeRoot(deviceRoot,
            attributes | (list && path.Length == 3 ? fileListDirectory : 0),
            share, 0, 3 /* OPEN_EXISTING */, 0x02000000 | 0x00200000 | 0x00100000, 0);
        try
        {
            if (current.IsInvalid)
            {
                issue = Marshal.GetLastPInvokeError() == 5 ? ScanIssue.AccessDenied : ScanIssue.IoError;
                return null;
            }
            issue = LocalDirectory.CheckDirectory(current, recovery: true);
            if (issue != ScanIssue.None) return null;
            var components = path.Length == 3 ? Array.Empty<string>() : path[3..].Split('\\');
            for (int i = 0; i < components.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                const uint fileDirectoryFile = 1;
                var next = LocalDirectory.OpenRelative(current, components[i],
                    attributes | (list && i == components.Length - 1 ? fileListDirectory : 0),
                    share, 1 /* FILE_OPEN */, fileDirectoryFile, out int error, refuseReparse: true);
                if (next is null)
                {
                    issue = error switch
                    {
                        2 or 3 => ScanIssue.Disappeared,
                        5 or 65 => ScanIssue.AccessDenied,
                        1920 or 4350 or 4395 or 741 => ScanIssue.SkippedLink,
                        _ => ScanIssue.IoError
                    };
                    return null;
                }
                if (retainedParents is null)
                    current.Dispose();
                else
                    retainedParents.Add(current);
                current = next;
                issue = LocalDirectory.CheckDirectory(current, recovery: true);
                if (issue != ScanIssue.None) return null;
            }
            var result = current;
            current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }

    private static unsafe string? GetFixedVolumeRoot(string drive)
    {
        // Resolving a DOS device name does not touch the drive. A mapped share (Mup or
        // LanmanRedirector), SUBST, removable media, and other device aliases are not opened.
        Span<char> mapping = stackalloc char[512];
        uint mapped;
        fixed (char* p = mapping)
            mapped = QueryDosDeviceW(drive, p, (uint)mapping.Length);
        if (mapped == 0 || mapped > mapping.Length) return null;
        int end = mapping[..(int)mapped].IndexOf('\0');
        const string prefix = @"\Device\HarddiskVolume";
        if (end <= prefix.Length || end > prefix.Length + 10 ||
            !mapping[..end].StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (char c in mapping[prefix.Length..end])
            if (!char.IsAsciiDigit(c)) return null;
        // Only use the stable native device path returned by the OS, not the DOS alias
        // which could otherwise be changed between a classification check and an open.
        string root = @"\\?\GLOBALROOT" + mapping[..end].ToString() + "\\";
        return GetDriveTypeW(root) == 3 /* DRIVE_FIXED */ ? root : null;
    }

    private static FileStream? OpenOrdinaryFile(SafeFileHandle parent, string name)
    {
        if (!IsSafeComponent(name)) return null;
        const uint fileReadData = 1, shareRead = 1, fileOpen = 1, nonDirectoryFile = 0x40;
        // Check attributes first without data access. A second handle also refuses reparse points,
        // checks its own attributes, and disallows writers while its data is being read.
        using (var attributes = LocalDirectory.OpenRelative(parent, name, LocalDirectory.FileReadAttributes,
            7, fileOpen, nonDirectoryFile | OpenNoRecall, out _, refuseReparse: true))
        {
            if (attributes is null || !IsOrdinaryFile(attributes)) return null;
        }
        var handle = LocalDirectory.OpenRelative(parent, name, LocalDirectory.FileReadAttributes | fileReadData,
            shareRead, fileOpen, nonDirectoryFile | OpenNoRecall, out _, refuseReparse: true);
        if (handle is null) return null;
        try
        {
            if (!IsOrdinaryFile(handle)) return null;
            var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
            handle = null; // Transfer ownership to the stream.
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    private static bool IsOrdinaryFile(SafeFileHandle handle) => GetFileType(handle) == 1 &&
        GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out AttributeTagInfo info, 8) &&
        (info.Attributes & (UnsafeFileAttributes | 0x10 /* directory */ | 0x40 /* device */)) == 0;

    // MS-SHLLINK 2.1–2.3: inspect bounded bytes from LinkInfo only. The stored path can be
    // stale or disagree with other link fields; never interpret ID lists, arguments, or ExtraData.
    internal static string? ReadStaticLinkTarget(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 76 or > MaxLinkBytes || !TryGetLinkFlags(bytes[..76], out bool hasIdList)) return null;
        int start = 76;
        if (hasIdList)
        {
            if (bytes.Length < start + 2) return null;
            start += 2 + U16(bytes, start);
        }
        return start > bytes.Length - 28 ? null : ParseLinkInfo(bytes[start..]);
    }

    private static bool TryGetLinkFlags(ReadOnlySpan<byte> header, out bool hasIdList)
    {
        const uint idListFlag = 1, linkInfoFlag = 2, forceNoLinkInfo = 0x100, hasExpString = 0x200,
            hasDarwinId = 0x1000, preferEnvironmentPath = 0x2000000;
        hasIdList = false;
        if (U32(header, 0) != 76 || new Guid(header.Slice(4, 16)) != ShellLinkClass) return false;
        uint flags = U32(header, 20);
        hasIdList = (flags & idListFlag) != 0;
        return (flags & linkInfoFlag) != 0 && (flags & (forceNoLinkInfo | hasExpString | hasDarwinId | preferEnvironmentPath)) == 0;
    }

    private static string? ParseLinkInfo(ReadOnlySpan<byte> info)
    {
        int size = I32(info, 0), header = I32(info, 4);
        // Only a local volume, with no network alternative.
        if (size < 28 || size > info.Length || header > size || (header != 28 && header < 36) ||
            U32(info, 8) != 1 || U32(info, 20) != 0)
            return null;
        info = info[..size];
        int volume = I32(info, 12);
        if (volume < header || volume > size - 16 || I32(info, volume) < 16 || I32(info, volume) > size - volume || U32(info, volume + 4) == 4)
            return null;
        int afterVolume = volume + I32(info, volume);

        int wideBase = header >= 36 ? I32(info, 28) : 0;
        int wideSuffix = header >= 36 ? I32(info, 32) : 0;
        bool wide = wideBase != 0 || wideSuffix != 0;
        string? basePath = LinkText(info, wide ? wideBase : I32(info, 16), afterVolume, wide);
        string? suffix = LinkText(info, wide ? wideSuffix : I32(info, 24), afterVolume, wide);
        if (string.IsNullOrEmpty(basePath) || suffix is null || basePath.Length + suffix.Length > MaxPathChars)
            return null;
        string candidate = basePath + suffix;
        return IsExplicitExePath(candidate) ? candidate : null;
    }

    private static string? LinkText(ReadOnlySpan<byte> data, int offset, int lowerBound, bool wide)
    {
        if (offset < lowerBound || offset >= data.Length) return null;
        var tail = data[offset..];
        int stride = wide ? 2 : 1;
        for (int i = 0; i <= MaxPathChars * stride && i <= tail.Length - stride; i += stride)
        {
            bool nul = wide ? U16(tail, i) == 0 : tail[i] == 0;
            if (nul) return (wide ? Encoding.Unicode : Encoding.ASCII).GetString(tail[..i]);
            if (!wide && tail[i] >= 128) return null; // Legacy code page is not self-identifying; don't guess a path.
        }
        return null;
    }

    // Read the embedded PE RT_VERSION resource by offsets on the same open handle. This neither
    // loads the image nor lets FileVersionInfo/the Windows version APIs probe a sibling .mui file.
    private static StartupFileMetadata? ReadVersionResource(Stream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> dos = stackalloc byte[64];
        if (!ReadAt(file, 0, dos) || U16(dos, 0) != 0x5a4d) return null;
        int peStart = I32(dos, 60);
        Span<byte> coff = stackalloc byte[24];
        if (peStart is < 64 or > 1048576 || !ReadAt(file, peStart, coff) || U32(coff, 0) != 0x4550 || U16(coff, 6) is 0 or > 96)
            return null;

        file.Position = 0;
        var headers = new PEHeaders(file);
        if (headers.PEHeader is not { } pe || (headers.CoffHeader.Characteristics & Characteristics.Dll) != 0)
            return null;
        var resources = pe.ResourceTableDirectory;
        if (resources.Size < 16 || !headers.TryGetDirectoryOffset(resources, out int root) || root < 0 ||
            (long)root + resources.Size > file.Length)
            return null;

        var rootEntries = ReadResourceEntries(file, root, resources.Size, 0);
        if (rootEntries is null) return null;
        for (int type = 0; type < rootEntries.Length; type += 8)
        {
            int typeNode = I32(rootEntries, type + 4);
            if (U32(rootEntries, type) != 16 /* RT_VERSION */ || typeNode >= 0) continue;
            var names = ReadResourceEntries(file, root, resources.Size, typeNode & int.MaxValue);
            if (names is null) return null;
            int attempted = 0;
            StartupFileMetadata? partial = null;
            for (int name = 0; name < Math.Min(names.Length, 8 * 8) && attempted < 16; name += 8)
            {
                int nameNode = I32(names, name + 4);
                if (nameNode >= 0) continue;
                var languages = ReadResourceEntries(file, root, resources.Size, nameNode & int.MaxValue);
                if (languages is null) continue;
                for (int language = 0; language < languages.Length && attempted < 16; language += 8, attempted++)
                {
                    token.ThrowIfCancellationRequested();
                    StartupFileMetadata? metadata = ReadVersionLeaf(file, headers, root, resources.Size, I32(languages, language + 4));
                    if (!string.IsNullOrWhiteSpace(metadata?.ProductName) && !string.IsNullOrWhiteSpace(metadata?.CompanyName))
                        return metadata;
                    partial ??= metadata;
                }
            }
            return partial;
        }
        return null;
    }

    private static byte[]? ReadResourceEntries(Stream file, int root, int size, int offset)
    {
        Span<byte> header = stackalloc byte[16];
        if (offset < 0 || offset > size - header.Length || !ReadAt(file, (long)root + offset, header)) return null;
        int count = U16(header, 12) + U16(header, 14);
        if (count > 4096 || count * 8 > size - offset - header.Length) return null;
        var entries = new byte[count * 8];
        return ReadAt(file, (long)root + offset + header.Length, entries) ? entries : null;
    }

    private static StartupFileMetadata? ReadVersionLeaf(Stream file, PEHeaders headers, int root, int size, int dataOffset)
    {
        Span<byte> descriptor = stackalloc byte[16];
        if (dataOffset < 0 || dataOffset > size - descriptor.Length || !ReadAt(file, (long)root + dataOffset, descriptor))
            return null;
        int dataRva = I32(descriptor, 0), length = I32(descriptor, 4);
        if (dataRva <= 0 || length is < 16 or > MaxVersionBytes || !headers.TryGetDirectoryOffset(new DirectoryEntry(dataRva, length), out int offset) ||
            offset < root || (long)offset + length > (long)root + size)
            return null;
        var bytes = new byte[length];
        return ReadAt(file, offset, bytes) ? ParseVersionStrings(bytes) : null;
    }

    private static StartupFileMetadata? ParseVersionStrings(ReadOnlySpan<byte> bytes)
    {
        if (!ReadVersionBlock(bytes, 0, bytes.Length, out var root) || root.Key != "VS_VERSION_INFO") return null;
        StartupFileMetadata? partial = null;
        for (int i = root.Children; ReadVersionBlock(bytes, i, root.End, out var info); i = Align4(info.End))
        {
            if (info.Key != "StringFileInfo") continue;
            for (int j = info.Children; ReadVersionBlock(bytes, j, info.End, out var table); j = Align4(table.End))
            {
                string? product = null, company = null;
                for (int k = table.Children; ReadVersionBlock(bytes, k, table.End, out var field); k = Align4(field.End))
                {
                    if (!field.Text || field.ValueLength < 2 || field.Key is not ("ProductName" or "CompanyName")) continue;
                    // Enough for the UI; don't decode arbitrarily long fields.
                    int length = Math.Min(field.ValueLength, 512);
                    string value = Encoding.Unicode.GetString(bytes.Slice(field.Value, length)).Split('\0', 2)[0];
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (field.Key == "ProductName") product ??= value;
                    else company ??= value;
                }
                if (product is not null && company is not null) return new(product, company);
                if (product is not null || company is not null) partial ??= new(product, company);
            }
        }
        return partial;
    }

    private readonly record struct VersionBlock(string Key, bool Text, int End, int Value, int ValueLength, int Children);

    private static bool ReadVersionBlock(ReadOnlySpan<byte> bytes, int offset, int limit, out VersionBlock block)
    {
        block = default;
        if (offset > limit - 8) return false;
        int length = U16(bytes, offset);
        if (length < 8 || length > limit - offset) return false;
        int end = offset + length, key = offset + 6, terminator = key;
        for (; terminator <= end - 2 && terminator - key <= 64; terminator += 2)
            if (U16(bytes, terminator) == 0) break;
        if (terminator > end - 2 || terminator - key > 64) return false;
        int value = Align4(terminator + 2);
        bool text = U16(bytes, offset + 4) == 1;
        int valueLength = U16(bytes, offset + 2) * (text ? 2 : 1);
        if (valueLength != 0 && (value > end || valueLength > end - value)) return false;
        block = new(Encoding.Unicode.GetString(bytes[key..terminator]), text, end, value, valueLength, Align4(value + valueLength));
        return true;
    }

    private static bool ReadAt(Stream file, long offset, Span<byte> bytes)
    {
        if (offset < 0 || offset > file.Length || bytes.Length > file.Length - offset) return false;
        file.Position = offset;
        file.ReadExactly(bytes);
        return true;
    }

    private static int Align4(int offset) => (offset + 3) & ~3;
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static int I32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { internal uint Attributes, ReparseTag; }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe uint QueryDosDeviceW(string drive, char* mapping, uint length);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenVolumeRoot(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);
}
