using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class InstalledAppsRegisteredUninstall
{
    internal enum NativeLocation { Unverified, InstallDirectory, ProtectedCache, MachineProductDirectory, AlternateDriveProduct }

    private static readonly HashSet<string> NativeScopeSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "/uninstall", "--uninstall", "-uninstall", "/u", "/uninst", "/removeonly", "-removeonly",
        "/remove", "-remove", "--system-level", "--allusers", "/allusers",
        "/modify", "--chrome", "--msedge", "--multi-install", "--verbose-logging",
        "-runfromtemp"
    };

    private static readonly HashSet<string> NativeRemovalSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "/uninstall", "--uninstall", "-uninstall", "/u", "/uninst", "/removeonly", "-removeonly",
        "/remove", "-remove"
    };

    // Only evidence: AppWiz receives the exact Shell remove action, not this command.
    // Nonetheless verify what it can dispatch. Unknown quoting, payload-bearing options,
    // silent switches and interpreter/proxy commands must never be delegated to AppWiz.
    internal static bool TryReadInteractiveTarget(InstalledAppUninstallRegistration registration,
        out string path, out string[] arguments)
    {
        path = "";
        arguments = [];
        if (registration.WindowsInstaller.GetValueOrDefault() != 0 || registration.NoRemove.GetValueOrDefault() != 0 ||
            !Enum.IsDefined(registration.Id.Source) ||
            !InstalledAppsCatalog.IsVisible(registration.SystemComponent, registration.ParentKeyName, registration.ReleaseType) ||
            !InstalledAppsUninstallService.TrySplitCommand(registration.UninstallString, out string image, out string tail) ||
            InstalledAppsUninstallService.HasForbiddenShellSyntax(image) ||
            InstalledAppsUninstallService.HasUnsafeInteractiveArguments(tail) ||
            !InstalledAppsUninstallService.IsCanonicalDrivePath(image) ||
            !Path.GetExtension(image).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            InstalledAppsUninstallService.IsBlockedExecutableName(image))
            return false;

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (windows.Length != 0 && image.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase))
            return false;
        string file = Path.GetFileName(image);
        string name = Path.GetFileNameWithoutExtension(file);
        if (name.Equals("msiexec", StringComparison.OrdinalIgnoreCase)) return false;

        string[] tokens = tail.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 12 || tokens.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tokens.Length ||
            !tokens.All(option => NativeScopeSwitches.Contains(option) || IsInstallShieldLanguage(option)))
            return false;
        bool namedUninstaller = IsNamedNativeUninstaller(file);
        // setup/update and vendor-specific filenames require an explicit uninstall
        // mode. A name alone must not turn an install/unknown mode into "remove".
        if (!namedUninstaller && !tokens.Any(NativeRemovalSwitches.Contains)) return false;

        path = image;
        arguments = tokens;
        return true;
    }

    internal static bool IsNamedNativeUninstaller(string file)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        return stem.Contains("uninst", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("unwise", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 8 && stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
                stem[5..].All(char.IsAsciiDigit));
    }

    internal static NativeLocation ClassifyLocation(InstalledAppUninstallRegistration registration, string path,
        string commonAppData, string[] programRoots)
    {
        if (!InstalledAppsUninstallService.IsCanonicalDrivePath(path) ||
            Path.GetDirectoryName(path) is not { } directory) return NativeLocation.Unverified;
        bool inPackageCache = IsBelow(directory, Path.Combine(commonAppData, "Package Cache"));
        string[] installShieldRoots = programRoots.Where(root => IsBelow(directory,
            Path.Combine(root, "InstallShield Installation Information"))).ToArray();
        // A registry-provided InstallLocation cannot turn a shared cache into
        // an unsigned or per-user route. The cache binding always takes priority.
        if (inPackageCache || installShieldRoots.Length > 0)
        {
            if (registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser) return NativeLocation.Unverified;
            if (IsGuidCache(directory, commonAppData, "Package Cache") ||
                (Path.GetFileName(path).Equals("setup.exe", StringComparison.OrdinalIgnoreCase) &&
                    installShieldRoots.Any(root => IsGuidCache(directory, root, "InstallShield Installation Information"))))
                return NativeLocation.ProtectedCache;
            return NativeLocation.Unverified;
        }

        string? location = registration.InstallLocation?.Trim().TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(location) && InstalledAppsUninstallService.IsCanonicalDrivePath(location) &&
            InstalledAppsUninstallService.IsInInstallDirectory(directory, location))
            return NativeLocation.InstallDirectory;
        if (registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser) return NativeLocation.Unverified;

        // A named product folder on another fixed volume may have no InstallLocation.
        // Inference remains signed-only; this is not authority to elevate from an
        // unprotected directory or to replace a conflicting recorded InstallLocation.
        string productFolder = Path.GetFileName(directory);
        if (!string.IsNullOrWhiteSpace(location) ||
            !InstalledAppsUninstallService.MatchesProductIdentity(productFolder, registration))
            return NativeLocation.Unverified;
        if (programRoots.Any(root => IsBelow(directory, root)))
            return NativeLocation.MachineProductDirectory;
        if (!IsIndependentProductFolder(directory, productFolder, programRoots) ||
            Path.GetDirectoryName(directory) is not { } parent)
            return NativeLocation.Unverified;
        if (parent.Length > 3)
            return NativeLocation.MachineProductDirectory;

        // Root-level product folders are eligible for a stronger check on a
        // fixed alternate drive, not merely because their name looks familiar.
        return parent.Length == 3 &&
            Path.GetPathRoot(Environment.SystemDirectory) is { Length: 3 } systemDrive &&
            !parent.Equals(systemDrive, StringComparison.OrdinalIgnoreCase) &&
            IsNamedNativeUninstaller(Path.GetFileName(path))
            ? NativeLocation.AlternateDriveProduct : NativeLocation.Unverified;

        static bool IsGuidCache(string directory, string root, string child)
        {
            if (!InstalledAppsUninstallService.IsCanonicalDrivePath(root)) return false;
            string prefix = Path.Combine(root, child) + "\\";
            return directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(directory.AsSpan(prefix.Length), "B", out var guid) && guid != Guid.Empty;
        }

        static bool IsIndependentProductFolder(string directory, string name, string[] roots)
        {
            if (!InstalledAppsUninstallService.IsCanonicalDrivePath(directory) ||
                roots.Any(root => string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)))
                return false; // never infer a volume root or shared container
            return InstalledAppsUninstallService.NormalizeProductIdentity(name)?.ToLowerInvariant() is
                not (null or "apps" or "applications" or "software" or "programs" or "programfiles" or
                    "programfilesx86" or "programdata" or "users" or "public" or "downloads" or "documents" or
                    "desktop" or "pictures" or "videos" or "music" or "onedrive" or "temp" or "tools" or
                    "windows" or "installer" or "install" or "uninstall" or "cache");
        }
    }

    private static bool IsBelow(string child, string parent) => InstalledAppsUninstallService.IsCanonicalDrivePath(parent) &&
        child.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static bool IsOutsideProgramFiles(string path)
    {
        if (!InstalledAppsUninstallService.IsCanonicalDrivePath(path)) return false;
        string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        return roots.Any(InstalledAppsUninstallService.IsCanonicalDrivePath) && !roots.Any(root => IsBelow(path, root));
    }

    private static bool IsInstallShieldLanguage(string option) =>
        option.Length == 8 && option.StartsWith("-l0x", StringComparison.OrdinalIgnoreCase) &&
        option[4..].All(char.IsAsciiHexDigit);
}

internal static partial class InstalledAppsUninstallVerification
{
    internal static RegisteredUninstallTarget? OpenPinnedWindowsUninstall(InstalledAppUninstallRegistration registration,
        string path, string[] arguments, CancellationToken token)
    {
        var locks = new TargetLocks();
        bool transferred = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!LocalDirectory.IsFixedDrive(path) || Path.GetDirectoryName(path) is not { } parentPath) return null;
            string[] programRoots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
            var location = InstalledAppsRegisteredUninstall.ClassifyLocation(registration, path,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), programRoots);
            if (location == InstalledAppsRegisteredUninstall.NativeLocation.Unverified) return null;
            var ancestors = new List<SafeFileHandle>();
            SafeFileHandle? parent;
            try { parent = LocalDirectory.OpenPath(parentPath, list: false, token, out _, ancestors); }
            finally { foreach (var ancestor in ancestors) locks.Add(ancestor); }
            if (parent is null) return null;
            locks.Add(parent);
            if (LocalDirectory.CheckDirectory(parent, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(parent) is not { } parentId || !IsNtfsVolume(parent))
                return null;

            var imageCandidate = LocalDirectory.OpenRelative(parent, Path.GetFileName(path), GenericRead, ShareRead,
                OpenExistingDisposition, NonDirectoryFile, out _, refuseReparse: true);
            if (imageCandidate is null) return null;
            locks.Add(imageCandidate);
            if (!GetFileInformationByHandle(imageCandidate, out var info) ||
                (info.Attributes & (DirectoryAttribute | UnsafeAttributes | 0x80000 | 0x100000)) != 0 ||
                info.Links != 1 || info.SizeHigh != 0 || info.SizeLow is 0 or > MaximumImageSize ||
                LocalDirectory.GetIdentity(imageCandidate) is not { } imageId || imageId.VolumeSerial != parentId.VolumeSerial ||
                !HasExactFinalPath(imageCandidate, path) || !IsHandoffExecutable(imageCandidate) ||
                HasBlockedOriginalExecutable(imageCandidate))
                return null;

            int trust = VerifyAuthenticode(path, imageCandidate, readSigner: true, out var signer);
            if (registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser)
            {
                // AppWiz must not broker a potentially elevated machine operation from a
                // user-writable registration/directory. Native HKCU is asInvoker only.
                if (signer is null || arguments.Any(InstalledAppsUninstallService.IsMachineScope) ||
                    ReadManifestHandoffReason(imageCandidate, token) != UninstallReason.None)
                    return null;
            }
            else
            {
                // Signing an image alone does not pin DLLs/configuration loaded beside it.
                // For a possible native UAC route the installer directory must also be protected.
                if (!IsProtectedMachineHandoff(path, token)) return null;
                if (location == InstalledAppsRegisteredUninstall.NativeLocation.AlternateDriveProduct &&
                    (signer is null || !IsCertificateDigest(signer.CertificateSha256) || ancestors.Count != 1 ||
                        LocalDirectory.GetIdentity(ancestors[0]) is not { } volume ||
                        !CanElevateVendor(new(registration, path, null), volume, token,
                            InstalledAppsCatalog.IsMachineProtectedRegistration, HasProtectedHandleAcl)))
                    return null;
                if (signer is null && (trust != TrustNoSignature ||
                    location != InstalledAppsRegisteredUninstall.NativeLocation.InstallDirectory ||
                    !InstalledAppsRegisteredUninstall.IsNamedNativeUninstaller(Path.GetFileName(path)) ||
                    !InstalledAppsCatalog.IsMachineProtectedRegistration(registration, token)))
                    return null;
            }

            string stamp = $"{imageId.VolumeSerial:X16}:{imageId.File.High:X16}{imageId.File.Low:X16}:" +
                HashImage(imageCandidate, token);
            token.ThrowIfCancellationRequested();
            // The lease keeps the target's write/delete reservation and all directory names held.
            var result = new RegisteredUninstallTarget(path, arguments,
                signer is null ? null : DisplayOrganization(signer.Organization) ?? "签名有效，组织名称不可显示", stamp, locks);
            transferred = true;
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or BadImageFormatException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
        finally { if (!transferred) locks.Dispose(); }
    }

    private const uint OpenExistingDisposition = 1, NonDirectoryFile = 0x40;

    private static bool IsHandoffExecutable(SafeFileHandle image)
    {
        using var stream = new FileStream(new SafeFileHandle(image.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
        stream.Position = 0;
        using var pe = new PEReader(stream);
        return pe.PEHeaders.PEHeader is { AddressOfEntryPoint: > 0 } &&
            (pe.PEHeaders.CoffHeader.Characteristics & (Characteristics.ExecutableImage | Characteristics.Dll)) ==
                Characteristics.ExecutableImage;
    }

    private static bool IsProtectedMachineHandoff(string path, CancellationToken token)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        const int rootRenameRights = (int)(FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.TakeOwnership | FileSystemRights.ChangePermissions);
        string current = Path.GetPathRoot(path)!;
        // NTFS roots may allow ordinary users to create their own top-level directory,
        // but not to remove/replace protected children or change the root ACL/ownership.
        if (!InstalledAppsMachineAcl.IsProtected(new DirectoryInfo(current).GetAccessControl(sections), rootRenameRights))
            return false;

        string[] components = path[current.Length..].Split('\\');
        for (int i = 0; i < components.Length - 1; ++i)
        {
            token.ThrowIfCancellationRequested();
            current = Path.Combine(current, components[i]);
            if (!HasProtectedAcl(new DirectoryInfo(current).GetAccessControl(sections))) return false;
        }
        return HasProtectedAcl(new FileInfo(path).GetAccessControl(sections));
    }
}
