using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class StartupCatalog
{
    private const int MaxRegistryNameChars = 16384;
    private const int MaxRawRunBytes = (MaxCommandChars + 1) * sizeof(char);
    private const int MaxTargetNameChars = 240;
    private const string AmbiguousName = "此来源中有无法从界面区分的同名条目。";

    private static bool TryGetRunLocation(StartupSourceKind source, out nint hive, out uint view)
    {
        hive = source == StartupSourceKind.UserRun ? unchecked((int)0x80000001) : unchecked((int)0x80000002);
        view = !Environment.Is64BitOperatingSystem ? 0 : source == StartupSourceKind.MachineRun32 ? 0x200u : 0x100u;
        return source is StartupSourceKind.UserRun or StartupSourceKind.MachineRun64 ||
            (source == StartupSourceKind.MachineRun32 && Environment.Is64BitOperatingSystem);
    }

    private static string? GetStartupFolder(StartupSourceKind source)
    {
        if (source is not (StartupSourceKind.UserFolder or StartupSourceKind.CommonFolder)) return null;
        Guid id = source == StartupSourceKind.UserFolder ? UserStartup : CommonStartup;
        // Obtain a pathname only; don't verify or ask the shell to create anything.
        int result = SHGetKnownFolderPath(in id, 0x4000 /* KF_FLAG_DONT_VERIFY */, 0, out nint raw);
        try { return result == 0 ? Marshal.PtrToStringUni(raw) : null; }
        finally { Marshal.FreeCoTaskMem(raw); }
    }

    private static bool IsSelectableName(string name)
    {
        if (name.Length > MaxTargetNameChars || !IsSafeComponent(name) ||
            !string.Equals(name, Display(name, MaxTargetNameChars, ""), StringComparison.Ordinal))
            return false;
        // Suppress invisible name code points that aren't already excluded by IsSafeComponent.
        foreach (Rune rune in name.EnumerateRunes())
            if ((Rune.IsWhiteSpace(rune) && rune.Value != ' ') ||
                (rune.Value & 0xFFFF) >= 0xFFFE || rune.Value is >= 0xFDD0 and <= 0xFDEF ||
                rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFFA0
                    or >= 0x180B and <= 0x180F or >= 0xFE00 and <= 0xFE0F or >= 0xE0000 and <= 0xE0FFF)
                return false;
        return true;
    }

    private static string ComparableName(string displayName)
    {
        try { return displayName.Normalize(NormalizationForm.FormKC).Trim(); }
        catch (ArgumentException) { return displayName.Trim(); } // Unnormalizable names remain visible but untargetable.
    }

    private static string ComparableRawName(string rawName) =>
        ComparableName(Display(rawName, MaxTargetNameChars, ""));

    private static void ForgetTargets(List<StartupItem> items, int start)
    {
        for (int i = start; i < items.Count; i++)
            if (items[i].Target is not null)
                items[i] = items[i] with
                {
                    Target = null, Switch = new(StartupState.Unknown, false, "此来源未完整读取，无法确认条目身份。", null)
                };
    }

    private static void LoadSwitches(List<StartupItem> items, CancellationToken token)
    {
        var indexed = items.Select((item, index) => (item, index));
        foreach (var source in indexed.GroupBy(x => x.item.Source, StringComparer.Ordinal))
        {
            foreach (var sameName in source.GroupBy(x => ComparableName(x.item.Name), StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (sameName.Skip(1).Any())
                {
                    foreach (var (item, index) in sameName)
                        items[index] = item with { Target = null, Switch = new(StartupState.Unknown, false, AmbiguousName, null) };
                    continue;
                }
                var (single, at) = sameName.First();
                if (single.Target is { } target)
                {
                    var approved = StartupSwitches.Inspect(target, token);
                    items[at] = single with
                    {
                        Switch = approved,
                        Evidence = StartupSwitches.IsDefaultRun(approved) ? single.Evidence + " " + approved.Reason : single.Evidence
                    };
                }
            }
        }
        token.ThrowIfCancellationRequested();
    }

    private static unsafe int ReadRunNameAt(SafeRegistryHandle key, uint index, char[] names, out string name)
    {
        uint count = (uint)names.Length;
        fixed (char* pNames = names)
        {
            int result = RegEnumValueW(key, index, pNames, ref count, 0, null, null, null);
            name = result == 0 && count < names.Length ? new(pNames, 0, (int)count) : "";
            return result == 0 && count >= names.Length ? 234 : result;
        }
    }

    private static unsafe bool ReadRunDataAt(SafeRegistryHandle key, uint index, string expected, char[] names,
        byte[] data, out uint type, out int length)
    {
        uint count = (uint)names.Length, cb = (uint)data.Length;
        uint rawType = 0;
        fixed (char* pNames = names)
        fixed (byte* pData = data)
        {
            // Get the name and the raw bytes together. The name may have changed since the
            // bounded name-only pass, especially if a concurrent registry edit moved indices.
            int status = RegEnumValueW(key, index, pNames, ref count, 0, &rawType, pData, &cb);
            if (status == 0 && count < names.Length && cb <= data.Length &&
                names.AsSpan(0, (int)count).SequenceEqual(expected))
            {
                type = rawType;
                length = (int)cb;
                return true;
            }
        }
        type = 0;
        length = 0;
        return false;
    }

    private static bool IsUsableRunData(uint type, ReadOnlySpan<byte> raw)
    {
        if (type is not (1 or 2) || raw.Length < 2 || (raw.Length & 1) != 0) return false;
        var command = MemoryMarshal.Cast<byte, char>(raw).TrimEnd('\0');
        if (command.IsEmpty || command.Contains('\0') || command.Trim().IsEmpty) return false;
        foreach (Rune rune in command.EnumerateRunes())
            if (rune == Rune.ReplacementChar) return false;
        return true;
    }

    private static string RunFingerprint(StartupSourceKind source, string name, uint type, ReadOnlySpan<byte> raw) =>
        Digest(FormattableString.Invariant($"startup-run-v1:{(int)source}:{name}:{type}:{Convert.ToHexString(SHA256.HashData(raw))}"));

    private static string Digest(string material) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));

    private static bool RunValueMatches(SafeRegistryHandle key, StartupTarget target, CancellationToken token)
    {
        var names = new char[MaxRegistryNameChars];
        var bytes = new byte[MaxRawRunBytes];
        string comparable = ComparableRawName(target.RawName);
        uint? found = null;
        try
        {
            for (uint index = 0; index <= MaxEntriesPerSource; index++)
            {
                token.ThrowIfCancellationRequested();
                int result = ReadRunNameAt(key, index, names, out string name);
                if (result == 259) break; // End of source, so no unidentified collision.
                if (result != 0 || index == MaxEntriesPerSource) return false;
                if (!string.Equals(ComparableRawName(name), comparable, StringComparison.OrdinalIgnoreCase)) continue;
                if (found.HasValue || !string.Equals(name, target.RawName, StringComparison.Ordinal))
                    return false;
                found = index;
            }
            // Query the exact enumerated name and hash at the last possible moment.
            token.ThrowIfCancellationRequested();
            if (found is not { } at || !ReadRunDataAt(key, at, target.RawName, names, bytes, out uint type, out int len))
                return false;
            var raw = bytes.AsSpan(0, len);
            return IsUsableRunData(type, raw) &&
                string.Equals(RunFingerprint(target.Source, target.RawName, type, raw), target.Fingerprint, StringComparison.Ordinal);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static IDisposable? PinTarget(StartupTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (target.RawName is not { Length: > 0 } || !IsSelectableName(target.RawName) ||
            target.Fingerprint is not { Length: 64 } ||
            !target.Fingerprint.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F'))
            return null;

        try
        {
            if (TryGetRunLocation(target.Source, out nint hive, out uint view))
            {
                int opened = OpenRunKey(hive, view, token, out var key);
                try
                {
                    if (opened != 0 || key is null || !RunValueMatches(key, target, token)) return null;
                    token.ThrowIfCancellationRequested();
                    // Registry handles do not block other writers; the caller should recheck
                    // immediately before/after its separate StartupApproved value write.
                    var result = key;
                    key = null;
                    return result;
                }
                finally { key?.Dispose(); }
            }
            if (target.RawName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return null;
            return GetStartupFolder(target.Source) is { Length: > 0 } path ? PinStartupFile(path, target, token) : null;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private readonly record struct FolderEntry(long Length, FileAttributes Attributes, long Created, long Written,
        long Changed, FileId Id);

    private static string? CaptureFolderFingerprint(SafeFileHandle directory, StartupSourceKind source, string name,
        FolderEntry entry, out SafeFileHandle? receipt)
    {
        receipt = null;
        if (entry.Id == default || ((uint)entry.Attributes & UnsafeFileAttributes) != 0 ||
            GetFileType(directory) != 1 || LocalDirectory.CheckDirectory(directory, recovery: true) != ScanIssue.None ||
            LocalDirectory.GetIdentity(directory) is not { } folder)
            return null;

        const uint fileReadData = 1, shareRead = 1, fileOpen = 1, nonDirectory = 0x40;
        // Holding a read-data handle with only READ sharing rules out existing or
        // new data writers and prevents a rename or replacement. No bytes are read here.
        var file = LocalDirectory.OpenRelative(directory, name, LocalDirectory.FileReadAttributes | fileReadData,
            shareRead, fileOpen, nonDirectory | OpenNoRecall, out _, refuseReparse: true);
        if (file is null) return null;
        try
        {
            if (!IsOrdinaryFile(file) || LocalDirectory.GetIdentity(file) is not { } id ||
                id.File != entry.Id || id.VolumeSerial != folder.VolumeSerial ||
                !GetStartupStandardInfo(file, 1, out var standard, 24) ||
                standard.Directory != 0 || standard.DeletePending != 0 || standard.NumberOfLinks != 1 ||
                standard.EndOfFile < 0 || standard.EndOfFile != entry.Length ||
                !GetStartupBasicInfo(file, 0, out var basic, 40) ||
                (basic.Attributes & (UnsafeFileAttributes | 0x10u | 0x40u)) != 0 ||
                basic.Attributes != (uint)entry.Attributes || basic.Created != entry.Created ||
                basic.Written != entry.Written || basic.Changed != entry.Changed || !HasExactFileName(file, name))
                return null;

            string fingerprint = Digest(FormattableString.Invariant(
                $"startup-file-v1:{(int)source}:{name}:{folder.VolumeSerial:X16}:{folder.File.Low:X16}:{folder.File.High:X16}:{id.File.Low:X16}:{id.File.High:X16}:{entry.Length}:{entry.Created}:{entry.Written}:{entry.Changed}:{basic.Attributes}"));
            receipt = file;
            file = null;
            return fingerprint;
        }
        finally { file?.Dispose(); }
    }

    private static unsafe bool HasExactFileName(SafeFileHandle file, string name)
    {
        // FileNormalizedNameInfo gives the filesystem's actual case and long name,
        // not a case-insensitive or short alias supplied when opening the handle.
        Span<byte> result = stackalloc byte[sizeof(uint) + sizeof(char) * (MaxPathChars + 1)];
        fixed (byte* buffer = result)
            if (!GetStartupNameInfo(file, 24, buffer, (uint)result.Length)) return false;
        uint length = MemoryMarshal.Read<uint>(result);
        if (length < 2 || (length & 1) != 0 || length > result.Length - sizeof(uint)) return false;
        var path = MemoryMarshal.Cast<byte, char>(result.Slice(sizeof(uint), (int)length));
        int slash = path.LastIndexOf('\\');
        return slash >= 0 && path[(slash + 1)..].SequenceEqual(name);
    }

    private static IDisposable? PinStartupFile(string path, StartupTarget target, CancellationToken token)
    {
        var retained = new List<SafeFileHandle>();
        bool transferred = false;
        try
        {
            if (OpenLocalDirectory(path, list: true, token, out _, retained) is not { } directory) return null;
            retained.Add(directory);
            string comparable = ComparableRawName(target.RawName);
            FolderEntry? observed = null;
            int matchingNames = 0;
            ScanIssue issue = LocalDirectory.ReadContents(directory, null, null, token, captureIds: true,
                metadata: (name, len, attributes, created, written, changed, fileIssue, id) =>
                {
                    if (!string.Equals(ComparableRawName(name.ToString()), comparable, StringComparison.OrdinalIgnoreCase))
                        return;
                    ++matchingNames;
                    if (fileIssue == ScanIssue.None && name.SequenceEqual(target.RawName))
                        observed = new(len, attributes, created, written, changed, id);
                }, maxEntries: MaxEntriesPerSource);
            if (issue != ScanIssue.None || matchingNames != 1 || observed is not { } entry) return null;
            string? fingerprint = CaptureFolderFingerprint(directory, target.Source, target.RawName, entry, out var file);
            if (file is null) return null;
            retained.Add(file);
            token.ThrowIfCancellationRequested();
            if (!string.Equals(fingerprint, target.Fingerprint, StringComparison.Ordinal)) return null;
            var guard = new FileTargetPin(retained);
            transferred = true;
            return guard;
        }
        finally { if (!transferred) DisposeRetained(retained); }
    }

    private sealed class FileTargetPin(List<SafeFileHandle> handles) : IDisposable
    {
        public void Dispose() => DisposeRetained(handles);
    }

    private static void DisposeRetained(List<SafeFileHandle> handles)
    {
        for (int i = handles.Count - 1; i >= 0; i--)
            handles[i].Dispose();
        handles.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupFileStandardInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint NumberOfLinks;
        internal byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupFileBasicInfo
    {
        internal long Created, Accessed, Written, Changed;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStartupStandardInfo(SafeFileHandle file, int infoClass,
        out StartupFileStandardInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStartupBasicInfo(SafeFileHandle file, int infoClass,
        out StartupFileBasicInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetStartupNameInfo(SafeFileHandle file, int infoClass, byte* info, uint size);
}
