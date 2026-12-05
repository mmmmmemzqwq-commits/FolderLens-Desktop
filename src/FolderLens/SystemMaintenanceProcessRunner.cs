using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

// Only the system copy of a fixed native executable performs maintenance. Mutation
// tools launch directly; the isolated helper can capture only the fixed read-only DISM analysis.
internal static class SystemMaintenanceProcessRunner
{
    private const string WindowsPath = @"C:\Windows";
    private const string SystemPath = WindowsPath + @"\System32";
    internal const int OutputLimit = 16 * 1024; // DISM: bytes in complete stdout, never forwarded to WebView2
    private const int ErrorCancelled = 1223;
    private static int _unverifiedLaunch;

    internal static void LockAfterUncertainLaunch() => Interlocked.Exchange(ref _unverifiedLaunch, 1);

    internal static ProcessStartInfo? TryCreateStartInfo(MaintenanceCommand command)
    {
        // Rebuild the argument list from literals. No value from even the native
        // command DTO is forwarded to ProcessStartInfo without an exact match.
        (string? Name, string[]? Args) allowed = (command.Tool, command.Elevated, command.Args) switch
        {
            (MaintenanceTool.Dism, true, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"]) =>
                ("dism.exe", ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"]),
            (MaintenanceTool.Dism, true, ["/Online", "/Cleanup-Image", "/StartComponentCleanup"]) =>
                ("dism.exe", ["/Online", "/Cleanup-Image", "/StartComponentCleanup"]),
            (MaintenanceTool.Compact, false, ["/CompactOS:query"]) => ("compact.exe", ["/CompactOS:query"]),
            (MaintenanceTool.Compact, true, ["/CompactOS:always"]) => ("compact.exe", ["/CompactOS:always"]),
            (MaintenanceTool.Compact, true, ["/CompactOS:never"]) => ("compact.exe", ["/CompactOS:never"]),
            (MaintenanceTool.PowerCfg, true, ["/hibernate", "off"]) => ("powercfg.exe", ["/hibernate", "off"]),
            (MaintenanceTool.PowerCfg, true, ["/h", "/type", "reduced"]) => ("powercfg.exe", ["/h", "/type", "reduced"]),
            (MaintenanceTool.PowerCfg, true, ["/hibernate", "on"]) => ("powercfg.exe", ["/hibernate", "on"]),
            _ => (null, null)
        };
        if (allowed.Name is null || allowed.Args is null) return null;

        bool capture = !command.Elevated || IsDismAnalysis(command);
        var info = new ProcessStartInfo(SystemPath + @"\" + allowed.Name)
        {
            WorkingDirectory = SystemPath,
            UseShellExecute = !capture,
            Verb = capture ? "" : "runas",
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
            CreateNoWindow = capture,
        };
        if (capture)
        {
            // Neither capturing process inherits user DLL paths or compatibility settings.
            info.Environment.Clear();
            info.Environment.Add("SystemRoot", WindowsPath);
            info.Environment.Add("windir", WindowsPath);
        }
        foreach (string arg in allowed.Args) info.ArgumentList.Add(arg);
        return info;
    }

    private static bool IsDismAnalysis(MaintenanceCommand command) =>
        command is { Tool: MaintenanceTool.Dism, Elevated: true, Args: ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"] };

    private static bool Supported(bool elevated) => Volatile.Read(ref _unverifiedLaunch) == 0 && OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && RuntimeInformation.OSArchitecture == Architecture.X64 &&
        MatchesNativeDirectory(GetSystemWindowsDirectoryW, WindowsPath) && MatchesNativeDirectory(GetSystemDirectoryW, SystemPath) &&
        (!elevated || Environment.GetEnvironmentVariable("__COMPAT_LAYER") is null);

    internal static Task<MaintenanceProcessResult> RunAsync(MaintenanceCommand command, Func<bool> authorizeLaunch,
        Action<string> progress) => Task.Run(async () =>
    {
        if (!Supported(command.Elevated) || TryCreateStartInfo(command) is not { } info)
            return new MaintenanceProcessResult("unavailable", null);

        bool analysis = IsDismAnalysis(command);
        if (analysis && !DesktopEtwHelper.IsElevated())
        {
            // Preflight the machine tool before consent; the child independently
            // opens the same fixed system path, checks it and pins it for dispatch.
            using var pinned = PinnedTool.TryOpen(info.FileName);
            if (pinned is null || !pinned.StillMatches()) return new("unavailable", null);
            return await SystemMaintenanceDismHelper.RunParentAsync(
                () => pinned.StillMatches() && authorizeLaunch(), progress).ConfigureAwait(false);
        }
        return await RunNativeAsync(info, analysis, authorizeLaunch, progress).ConfigureAwait(false);
    });

    // Sole child capability. It accepts no command, path or arguments.
    internal static Task<MaintenanceProcessResult> CaptureElevatedAnalysisAsync(Func<bool> authorizedPeer)
    {
        if (!Supported(elevated: true) || !DesktopEtwHelper.IsElevated())
            return Task.FromResult(new MaintenanceProcessResult("unavailable", null));
        var fixedAnalysis = new MaintenanceCommand(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"], true);
        return RunNativeAsync(TryCreateStartInfo(fixedAnalysis)!, analysis: true, authorizedPeer, _ => { });
    }

    private static async Task<MaintenanceProcessResult> RunNativeAsync(ProcessStartInfo info, bool analysis,
        Func<bool> authorizeLaunch, Action<string> progress)
    {
        Encoding encoding = Encoding.UTF8;
        if (info.RedirectStandardOutput)
        {
            encoding = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) ?? Encoding.UTF8;
            info.StandardOutputEncoding = encoding;
            info.StandardErrorEncoding = encoding;
        }

        Process? process = null;
        bool submitted = false, exited = false;
        try
        {
            using (var pinned = PinnedTool.TryOpen(info.FileName))
            {
                if (pinned is null || !pinned.StillMatches()) return new("unavailable", null);
                if (info.UseShellExecute) Report(progress, "正在等待 Windows 管理员授权…");
                if (!authorizeLaunch()) return new("notStarted", null);
                process = Process.Start(info);
                submitted = true;
            }
            if (process is null) return new("failed", null); // shell did not return a process to verify
            Report(progress, info.UseShellExecute
                ? "微软系统工具正在运行；取消等待不会停止该工具。"
                : analysis ? "正在读取 WinSxS 组件存储报告…" : "正在读取系统压缩状态…");

            Task<string?>? report = info.UseShellExecute ? null : analysis
                ? ReadDismOutputAsync(process.StandardOutput.BaseStream, process.StandardError.BaseStream, encoding)
                : ReadQueryOutputAsync(process.StandardOutput, process.StandardError);
            await process.WaitForExitAsync().ConfigureAwait(false); // not cancellable, never terminate servicing
            exited = true;
            int exit = process.ExitCode;
            string? output = report is null ? null : await report.ConfigureAwait(false);
            return new("exited", exit, exit == 0 ? output : null);
        }
        catch (Win32Exception error) when (!submitted && error.NativeErrorCode == ErrorCancelled && info.UseShellExecute)
        { return new("denied", null); }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return new(submitted ? "failed" : "unavailable", null); }
        finally
        {
            if (submitted && !exited) LockAfterUncertainLaunch();
            process?.Dispose();
        }
    }

    internal static async Task<string?> ReadDismOutputAsync(Stream stdout, Stream stderr, Encoding fallback)
    {
        var read = await Task.WhenAll(ReadBoundedBytesAsync(stdout, OutputLimit), ReadBoundedBytesAsync(stderr, 0)).ConfigureAwait(false);
        return read[1] is { Length: 0 } && read[0] is { Length: > 0 } bytes ? DecodeDismOutput(bytes, fallback) : null;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream stream, int limit)
    {
        byte[] result = new byte[limit];
        byte[] buffer = new byte[1024];
        int offset = 0;
        bool overflow = false;
        while (await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) is > 0 and var count)
        {
            if (overflow || count > limit - offset) { overflow = true; continue; } // always drain
            buffer.AsSpan(0, count).CopyTo(result.AsSpan(offset));
            offset += count;
        }
        return overflow ? null : result[..offset];
    }

    private static string? DecodeDismOutput(ReadOnlySpan<byte> bytes, Encoding fallback)
    {
        Encoding utf8 = new UTF8Encoding(false, true);
        byte[] utf8Bom = [0xef, 0xbb, 0xbf];
        byte[] utf16LeBom = [0xff, 0xfe];
        byte[] utf16BeBom = [0xfe, 0xff];
        try
        {
            if (bytes.StartsWith(utf8Bom)) return utf8.GetString(bytes[3..]);
            if (bytes.StartsWith(utf16LeBom)) return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
            if (bytes.StartsWith(utf16BeBom)) return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);

            // Redirected Windows tools may produce UTF-16 without a BOM. The DISM
            // version/digits/punctuation produce multiple aligned ASCII code units.
            if (bytes.Contains((byte)0))
            {
                int even = 0, odd = 0;
                for (int i = 0; i < bytes.Length; ++i)
                    if (bytes[i] == 0) { if ((i & 1) == 0) even++; else odd++; }
                if ((bytes.Length & 1) != 0 || Math.Max(even, odd) < 4 || Math.Max(even, odd) < Math.Min(even, odd) * 3 + 1)
                    return null;
                string wide = new UnicodeEncoding(even > odd, false, true).GetString(bytes);
                return wide.Contains('\0') ? null : wide;
            }
            try { return utf8.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                var oem = (Encoding)fallback.Clone();
                oem.DecoderFallback = DecoderFallback.ExceptionFallback;
                return oem.GetString(bytes);
            }
        }
        catch (DecoderFallbackException) { return null; }
    }

    internal static async Task<string?> ReadQueryOutputAsync(TextReader stdout, TextReader stderr, int limit = OutputLimit)
    {
        var streams = await Task.WhenAll(ReadBoundedOutputAsync(stdout, limit), ReadBoundedOutputAsync(stderr, 0)).ConfigureAwait(false);
        // Even with exit 0, a second stream carrying a diagnostic is not a clean
        // state report. Drain stderr without retaining or forwarding its content.
        return streams[1] == "" ? streams[0] : null;
    }

    internal static async Task<string?> ReadBoundedOutputAsync(TextReader reader, int cap)
    {
        char[] buffer = new char[1024];
        var result = new StringBuilder(Math.Min(cap, buffer.Length));
        bool overflow = false;
        while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) is > 0 and var count)
        {
            if (overflow) continue; // keep draining; never build a partial receipt or block the process
            if (count > cap - result.Length) { overflow = true; continue; }
            result.Append(buffer, 0, count);
        }
        return overflow ? null : result.ToString();
    }

    private static void Report(Action<string> progress, string message)
    {
        try { progress(message); }
        catch (InvalidOperationException) { /* Obligation to wait survives a closed progress sink. */ }
    }

    private delegate uint NativeDirectory([Out] char[] buffer, uint size);
    private static bool MatchesNativeDirectory(NativeDirectory read, string expected)
    {
        char[] value = new char[260];
        uint length = read(value, (uint)value.Length);
        return length > 0 && length < value.Length && value.AsSpan(0, (int)length).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class PinnedTool(string path) : IDisposable
    {
        private const uint ReadControl = 0x00020000, ReadAttributes = 0x80, Traverse = 0x20;
        private const uint SecureOpen = 0x02000000 | 0x00200000 | 0x00100000; // BACKUP_SEMANTICS, no reparse/recall
        private const uint UnsafeFileAttributes = 0x10 | 0x40 | 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000;
        private const int AncestorMutation = 0x000D0150, ImageMutation = 0x000D0156;
        private readonly List<(SafeFileHandle Handle, DirectoryIdentity Id, string Path)> _pins = [];
        private string? _device;

        internal static PinnedTool? TryOpen(string path)
        {
            var lease = new PinnedTool(path);
            if (lease.Verify()) return lease;
            lease.Dispose();
            return null;
        }

        private bool Verify()
        {
            try
            {
                _device = DiagnosticSystemReader.FindFixedRoot('C');
                if (_device is null) return false;
                using var physical = CreateFileW(_device, ReadControl | ReadAttributes, 3, 0, 3, SecureOpen, 0);
                if (physical.IsInvalid || LocalDirectory.GetIdentity(physical) is not { } physicalId) return false;
                var drive = CreateFileW(@"\\?\C:\", ReadControl | ReadAttributes | Traverse, 3, 0, 3, SecureOpen, 0);
                if (!Retain(drive, @"C:\", true, AncestorMutation, physicalId)) return false;

                // In addition to the Win32 install path, compare Windows' kernel SystemRoot
                // alias against the pinned C: directory. A per-session DOS remap is not authority.
                using var os = CreateFileW(@"\\?\GLOBALROOT\SystemRoot", ReadAttributes, 3, 0, 3, SecureOpen, 0);
                if (os.IsInvalid || LocalDirectory.CheckDirectory(os, recovery: true) != ScanIssue.None ||
                    LocalDirectory.GetIdentity(os) is not { } osIdentity ||
                    !Retain(LocalDirectory.OpenRelative(drive, "Windows", ReadControl | ReadAttributes | Traverse,
                        3, 1, 1, out _, refuseReparse: true), WindowsPath, true, AncestorMutation, osIdentity))
                    return false;

                var system = LocalDirectory.OpenRelative(_pins[^1].Handle, "System32", ReadControl | ReadAttributes | Traverse,
                    3, 1, 1, out _, refuseReparse: true);
                if (!Retain(system, SystemPath, true, ImageMutation)) return false;
                return Retain(LocalDirectory.OpenRelative(_pins[^1].Handle, Path.GetFileName(path), ReadControl | ReadAttributes,
                    1, 1, 0x40, out _, refuseReparse: true), path, false, ImageMutation);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
            { return false; }
        }

        private bool Retain(SafeFileHandle? handle, string expectedPath, bool isDirectory, int mutation, DirectoryIdentity? required = null)
        {
            if (handle is null) return false;
            bool retained = false;
            try
            {
                if (handle.IsInvalid || LocalDirectory.GetIdentity(handle) is not { } id ||
                    (required is { } identity && id != identity) || (_pins.Count > 0 && id.VolumeSerial != _pins[0].Id.VolumeSerial) ||
                    !string.Equals(LocalHandlePath.GetCanonicalPath(handle), expectedPath, StringComparison.OrdinalIgnoreCase) ||
                    !(isDirectory ? LocalDirectory.CheckDirectory(handle, recovery: true) == ScanIssue.None :
                        GetFileInformationByHandleEx(handle, 9, out var info, 8) && (info.Attributes & UnsafeFileAttributes) == 0) ||
                    !HasProtectedAcl(handle, mutation)) return false;
                _pins.Add((handle, id, expectedPath));
                return retained = true;
            }
            finally { if (!retained) handle.Dispose(); }
        }

        internal bool StillMatches() => _pins.Count == 4 && _device is not null &&
            string.Equals(_device, DiagnosticSystemReader.FindFixedRoot('C'), StringComparison.Ordinal) &&
            _pins.All(pin => LocalDirectory.GetIdentity(pin.Handle) == pin.Id &&
                string.Equals(LocalHandlePath.GetCanonicalPath(pin.Handle), pin.Path, StringComparison.OrdinalIgnoreCase));

        private static bool HasProtectedAcl(SafeFileHandle handle, int mutation)
        {
            if (GetSecurityInfo(handle, 1, 5 /* OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION */,
                    out _, 0, out _, 0, out nint descriptor) != 0 || descriptor == 0)
                return false;
            try
            {
                uint length = GetSecurityDescriptorLength(descriptor);
                if (length is < 20 or > 65536) return false;
                byte[] bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                var security = new RawSecurityDescriptor(bytes, 0);
                if (!TrustedOwner(security.Owner) || security.DiscretionaryAcl is not { } acl) return false;
                foreach (GenericAce ace in acl)
                {
                    if (ace is not QualifiedAce rule) return false;
                    if (rule.AceQualifier == AceQualifier.AccessAllowed && (rule.AceFlags & AceFlags.InheritOnly) == 0 &&
                        (rule.AccessMask & (mutation | 0x50000000)) != 0 && !TrustedOwner(rule.SecurityIdentifier) &&
                        !rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) return false;
                }
                return true;
            }
            finally { _ = LocalFree(descriptor); }
        }

        private static bool TrustedOwner(SecurityIdentifier? sid) => sid is not null &&
            (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"); // TrustedInstaller

        public void Dispose()
        {
            for (int index = _pins.Count - 1; index >= 0; index--) _pins[index].Handle.Dispose();
            _pins.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { internal uint Attributes, Tag; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetSystemWindowsDirectoryW([Out] char[] buffer, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetSystemDirectoryW([Out] char[] buffer, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetOEMCP();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint mode, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, uint kind, out AttributeTag info, uint size);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint type, uint info, out nint owner, nint group,
        out nint dacl, nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint pointer);
}
