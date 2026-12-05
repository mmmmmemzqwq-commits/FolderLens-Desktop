using System.Collections;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

// An extracted portable folder does not become an elevation target merely because it
// contains FolderLens.exe. Managed startup resolves native/managed neighbors before
// Main can enforce helper mode. All runtime inputs in this app-local layout must be
// on a fixed NTFS drive in a Windows Program Files subtree owned by machine principals.
internal sealed class DesktopEtwInstall : IDisposable
{
    private const uint ReadControl = 0x20000;
    private const uint ReadAttributes = 0x80;
    private const uint Traverse = 0x20;
    private const uint ShareRead = 1;
    private const int Mutation = 0x000D0156; // delete/change owner+DACL, data/add/append, delete children, attrs
    private const int AncestorMutation = 0x000D0150; // sibling additions cannot redirect pinned existing ancestors
    private const int MaxEntries = 2048;
    private const int MaxDepth = 15;
    private readonly List<SafeFileHandle> handles = [];
    internal string Exe { get; }
    internal string Directory { get; }

    private DesktopEtwInstall(string exe, string directory) { Exe = exe; Directory = directory; }

    internal static DesktopEtwInstall? TryPin(CancellationToken token)
    {
        DesktopEtwInstall? install = null;
        try
        {
            if (!EnvironmentSafe() || InstalledAppPinnedFile.LocalPath(Environment.ProcessPath) is not { } exe ||
                !Path.GetFileName(exe).Equals("FolderLens.exe", StringComparison.OrdinalIgnoreCase) ||
                Path.GetDirectoryName(exe) is not { } directory)
                return null;
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrEmpty(programFiles) ||
                !directory.StartsWith(Path.TrimEndingDirectorySeparator(programFiles) + "\\", StringComparison.OrdinalIgnoreCase))
                return null;

            install = new(exe, directory);
            if (!install.VerifyTree(token)) return null;
            var result = install;
            install = null;
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        finally { install?.Dispose(); }
    }

    private static bool EnvironmentSafe()
    {
        // Refuse runtime probing/startup hooks, profiler/shim settings and alternate
        // host settings inherited by ShellExecute. Do not edit shared process environment.
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string name) return false;
            if (name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("COREHOST_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("__COMPAT_LAYER", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private bool VerifyTree(CancellationToken token)
    {
        using var root = LocalDirectory.OpenPath(Directory[..3], list: false, token, out _, handles);
        if (root is null) return false;
        RecoveryNative.RequireNtfs(root);
        var volume = LocalDirectory.GetIdentity(root)?.VolumeSerial;
        if (volume is null) return false;
        // At the drive root ordinary Windows DACLs may allow creation of unrelated
        // sibling directories. Only properties that can affect this existing child
        // path matter; all app-directory additions and descendant grants are rejected.
        using var rootAcl = CreateFileW(@"\\?\" + Directory[..3], ReadControl | ReadAttributes, ShareRead,
            0, 3, 0x02200000, 0); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        if (rootAcl.IsInvalid || LocalDirectory.GetIdentity(rootAcl) != LocalDirectory.GetIdentity(root) ||
            !TrustedAcl(rootAcl, AncestorMutation))
            return false;
        var path = Directory[3..].Split('\\');
        SafeFileHandle parent = root;
        for (int i = 0; i < path.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            bool leaf = i == path.Length - 1;
            var next = LocalDirectory.OpenRelative(parent, path[i], ReadControl | ReadAttributes | Traverse | (leaf ? 1u : 0u),
                ShareRead, 1, 1, out _, refuseReparse: true);
            if (next is null) return false;
            handles.Add(next);
            if (LocalDirectory.CheckDirectory(next, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(next)?.VolumeSerial != volume ||
                !TrustedAcl(next, leaf ? Mutation : AncestorMutation))
                return false;
            parent = next;
        }

        int budget = MaxEntries;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Walk(parent, volume.Value, "", found, ref budget, 0, token)) return false;
        if (!found.Contains("FolderLens.exe") || !found.Contains("FolderLens.dll") ||
            !found.Contains("FolderLens.deps.json") || !found.Contains("FolderLens.runtimeconfig.json"))
            return false;
        bool selfContained = found.Contains("hostfxr.dll") && found.Contains("hostpolicy.dll") && found.Contains("coreclr.dll");
        bool appLocal = found.Any(path => path.StartsWith("runtime\\host\\fxr\\", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(path).Equals("hostfxr.dll", StringComparison.OrdinalIgnoreCase)) &&
            found.Any(path => path.StartsWith("runtime\\shared\\Microsoft.NETCore.App\\", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(path).Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase));
        return selfContained || appLocal;
    }

    private bool Walk(SafeFileHandle directory, ulong volume, string prefix, HashSet<string> found,
        ref int budget, int depth, CancellationToken token)
    {
        if (depth >= MaxDepth || budget <= 0) return false;
        List<LocalDirectory.Entry> children = [];
        var files = new List<LocalDirectory.Entry>();
        var issue = LocalDirectory.ReadContents(directory, children, null, token, captureIds: true,
            metadata: (name, length, attributes, created, written, changed, problem, id) =>
                files.Add(new(name.ToString(), problem, id)), maxEntries: budget);
        if (issue != ScanIssue.None || files.Count + children.Count > budget) return false;
        budget -= files.Count + children.Count;
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Issue != ScanIssue.None) return false;
            var file = LocalDirectory.OpenRelative(directory, entry.Name, ReadControl | ReadAttributes, ShareRead,
                1, 0x40, out _, refuseReparse: true);
            if (file is null) return false;
            handles.Add(file);
            var state = RecoveryNative.Snapshot(file);
            if (state.Identity.VolumeSerial != volume || state.Identity.File != entry.Id ||
                !TrustedAcl(file, Mutation) || !found.Add(prefix + entry.Name))
                return false;
        }
        foreach (var entry in children)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Issue != ScanIssue.None) return false;
            var child = LocalDirectory.OpenRelative(directory, entry.Name, ReadControl | ReadAttributes | Traverse | 1,
                ShareRead, 1, 1, out _, refuseReparse: true);
            if (child is null) return false;
            handles.Add(child);
            if (LocalDirectory.CheckDirectory(child, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(child) != new DirectoryIdentity(volume, entry.Id) ||
                !TrustedAcl(child, Mutation) ||
                !Walk(child, volume, prefix + entry.Name + "\\", found, ref budget, depth + 1, token))
                return false;
        }
        return true;
    }

    private static bool TrustedAcl(SafeFileHandle handle, int mutation)
    {
        if (GetSecurityInfo(handle, 1, 5 /* owner + DACL */, out _, 0, out _, 0, out nint security) != 0)
            return false;
        try
        {
            uint length = GetSecurityDescriptorLength(security);
            if (length is < 20 or > 65536) return false;
            byte[] bytes = new byte[length];
            Marshal.Copy(security, bytes, 0, bytes.Length);
            var descriptor = new RawSecurityDescriptor(bytes, 0);
            if (!TrustedPrincipal(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl) return false;
            foreach (GenericAce ace in acl)
            {
                if (ace is not QualifiedAce rule) return false;
                if (rule.AceQualifier == AceQualifier.AccessAllowed && (rule.AceFlags & AceFlags.InheritOnly) == 0 &&
                    (rule.AccessMask & (mutation | 0x50000000)) != 0 && !TrustedPrincipal(rule.SecurityIdentifier) &&
                    !rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                    return false;
            }
            return true;
        }
        finally { LocalFree(security); }
    }

    private static bool TrustedPrincipal(SecurityIdentifier? sid) =>
        sid is not null && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"); // TrustedInstaller

    public void Dispose()
    {
        for (int i = handles.Count - 1; i >= 0; --i) handles[i].Dispose();
        handles.Clear();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint mode,
        uint flags, nint template);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint type, uint info, out nint owner, nint group,
        out nint dacl, nint sacl, out nint security);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(nint security);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint memory);
}
