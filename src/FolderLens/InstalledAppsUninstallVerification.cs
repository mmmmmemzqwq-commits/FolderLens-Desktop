using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class InstalledAppsUninstallVerification
{
    private const uint Traverse = 0x20, ReadAttributes = 0x80, ReadControl = 0x00020000, GenericRead = 0x80000000;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, OpenNoRecall = 0x00100000;
    private const uint DirectoryAttribute = 0x10;
    private const uint UnsafeAttributes = 0x40 | 0x400 | 0x1000 | 0x40000 | 0x80000 | 0x100000 | 0x400000;
    private const int FileNotFound = 2, PathNotFound = 3;
    private const int MaximumImageSize = 256 * 1024 * 1024;
    private const int TrustNoSignature = unchecked((int)0x800B0100);

    internal sealed record VerifiedSigner(string Organization, string CertificateSha256);

    internal static InstalledAppUninstallTarget? OpenValidatedTarget(
        InstalledAppUninstallPlan plan, CancellationToken token) =>
        OpenValidatedTarget(plan, token, out _);

    internal static InstalledAppUninstallTarget? OpenValidatedTarget(
        InstalledAppUninstallPlan plan, CancellationToken token, out UninstallReason reason)
    {
        return OpenValidatedTarget(plan, token, InstalledAppsCatalog.IsSignedVendorProtectedRegistration,
            ReadAuthenticodeSigner, out reason);
    }

    internal static InstalledAppUninstallTarget? OpenValidatedTarget(
        InstalledAppUninstallPlan plan, CancellationToken token,
        Func<InstalledAppUninstallRegistration, CancellationToken, bool> readProtectedRegistration,
        Func<string, SafeFileHandle, string?> readVerifiedSignerOrganization) =>
        OpenValidatedTarget(plan, token, readProtectedRegistration, (path, image) =>
            readVerifiedSignerOrganization(path, image) is { Length: > 0 } organization
                ? new(organization, "") : null, out _);

    internal static InstalledAppUninstallTarget? OpenValidatedTarget(
        InstalledAppUninstallPlan plan, CancellationToken token,
        Func<InstalledAppUninstallRegistration, CancellationToken, bool> readProtectedRegistration,
        Func<string, SafeFileHandle, VerifiedSigner?> readVerifiedSigner, out UninstallReason reason) =>
        OpenValidatedTarget(plan, token, readProtectedRegistration, readVerifiedSigner, IsStandardProcess, out reason);

    internal static InstalledAppUninstallTarget? OpenValidatedTarget(
        InstalledAppUninstallPlan plan, CancellationToken token,
        Func<InstalledAppUninstallRegistration, CancellationToken, bool> readProtectedRegistration,
        Func<string, SafeFileHandle, VerifiedSigner?> readVerifiedSigner,
        Func<bool> isStandardProcess, out UninstallReason reason,
        Func<InstalledAppUninstallRegistration, CancellationToken, bool>? isElevatedRegistrationProtected = null,
        Func<SafeFileHandle, int, bool>? isElevatedFileSystemProtected = null)
    {
        var locks = new TargetLocks();
        var release = true;
        reason = UninstallReason.FileInaccessible;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!InstalledAppsUninstallService.IsCanonicalDrivePath(plan.FileName))
            {
                reason = UninstallReason.UnsupportedCommand;
                return null;
            }
            string root = Path.GetPathRoot(plan.FileName)!;
            if (new DriveInfo(root).DriveType != DriveType.Fixed || !LockRoot(root, locks, out var volume) ||
                !IsNtfsVolume(volume) || LocalDirectory.GetIdentity(volume) is not { } volumeId)
                return null;

            // Refuse junctions and links along the entire path and deny ancestor renames while
            // hashing, verifying and launching. The last handle also denies writes/deletes.
            string[] parts = plan.FileName[root.Length..].Split('\\');
            string current = root;
            var parent = volume;
            bool protectedPath = false;
            for (int i = 0; i < parts.Length - 1; ++i)
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, parts[i]);
                if (!LockDirectory(current, locks, out parent, out int error))
                {
                    reason = CannotOpen(plan.FileName, error, token);
                    return null;
                }
                protectedPath |= string.Equals(current, plan.ProtectedRoot, StringComparison.OrdinalIgnoreCase);
                if (protectedPath && !HasProtectedAcl(new DirectoryInfo(current).GetAccessControl(
                    AccessControlSections.Owner | AccessControlSections.Access)))
                {
                    reason = UninstallReason.FileInaccessible;
                    return null;
                }
            }

            if (!TryLockImage(parent, plan.FileName, locks, out var image, out var info, out int imageError))
            {
                reason = CannotOpen(plan.FileName, imageError, token);
                return null;
            }
            if (LocalDirectory.GetIdentity(image) is not { } imageId || imageId.VolumeSerial != volumeId.VolumeSerial ||
                info.Links != 1) return null;

            string? mainStamp = null;
            string stamp;
            VerifiedSigner? signer;
            if (plan.ProductCode is { } product)
            {
                if (plan.VendorRoute || !MatchesInstalledMsi(plan.Registration, product))
                {
                    reason = UninstallReason.RegistrationUntrusted;
                    return null;
                }
                signer = readVerifiedSigner(plan.FileName, image);
                stamp = Stamp(imageId, HashImage(image, token));
            }
            else
            {
                if (!plan.VendorRoute || InstalledAppsUninstallService.IsBlockedExecutableName(plan.FileName) ||
                    HasBlockedOriginalExecutable(image))
                {
                    reason = UninstallReason.ProhibitedCommand;
                    return null;
                }
                if ((plan.Registration.Id.Source != InstalledAppsCatalog.CatalogSource.CurrentUser &&
                        !readProtectedRegistration(plan.Registration, token)) ||
                    (plan.ProtectedRoot is not null && (!protectedPath ||
                        !HasProtectedAcl(new FileInfo(plan.FileName).GetAccessControl(
                            AccessControlSections.Owner | AccessControlSections.Access)))))
                {
                    reason = UninstallReason.RegistrationUntrusted;
                    return null;
                }

                signer = readVerifiedSigner(plan.FileName, image);
                // Only a truly unsigned file may take the standard-user unsigned route.
                // An invalid signature (or a successful verification without a trusted
                // organization) must not be presented as if there simply were no signature.
                if (signer is null && (plan.RequiresSignature ||
                    VerifyAuthenticode(plan.FileName, image, false, out _) != TrustNoSignature))
                {
                    reason = UninstallReason.SignatureUnverified;
                    return null;
                }
                if (string.IsNullOrWhiteSpace(plan.Registration.InstallLocation) && plan.ProtectedRoot is null)
                {
                    reason = VerifyInferredVendor(plan, parent, image, imageId, locks, signer!, readVerifiedSigner, token,
                        out stamp, out mainStamp);
                    if (reason != UninstallReason.None) return null;
                }
                else
                    stamp = Stamp(imageId, HashImage(image, token));
            }

            token.ThrowIfCancellationRequested();
            // FolderLens must be medium-integrity. Only Windows can approve the vendor's elevated launch.
            UninstallReason handoffReason = !isStandardProcess() ? UninstallReason.RequiresStandardUser :
                plan.ProductCode is null ? ReadManifestHandoffReason(image, token) : UninstallReason.None;

            // A user's editable registry record must not be used as authority to prompt
            // for stronger privileges for its selected EXE. Windows-internal MSI and the
            // independently pinned/verified native route own their own checks.
            if (plan.ProductCode is null && plan.Registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser &&
                handoffReason is UninstallReason.VendorRequiresElevation or UninstallReason.WindowsMayNeedElevation)
            {
                reason = UninstallReason.ProhibitedCommand;
                return null;
            }

            bool requiresAdministrator = handoffReason == UninstallReason.VendorRequiresElevation;
            bool requiresElevation = requiresAdministrator || handoffReason == UninstallReason.WindowsMayNeedElevation;
            if (requiresElevation)
            {
                if (signer is null || !IsCertificateDigest(signer.CertificateSha256) ||
                    !CanElevateVendor(plan, volumeId, token,
                        isElevatedRegistrationProtected ?? InstalledAppsCatalog.IsMachineProtectedRegistration,
                        isElevatedFileSystemProtected ?? HasProtectedHandleAcl))
                {
                    reason = UninstallReason.ElevationProtectionUnverified;
                    return null;
                }
                handoffReason = UninstallReason.None;
            }

            token.ThrowIfCancellationRequested();
            stamp = mainStamp is null ? stamp : stamp + "|" + mainStamp;
            if (signer is not null) stamp += "|" + signer.CertificateSha256;
            var target = new InstalledAppUninstallTarget(stamp, locks)
            {
                WindowsHandoffReason = handoffReason,
                RequiresElevation = requiresElevation,
                RequiresAdministrator = requiresAdministrator,
                Signature = signer is null ? (plan.ProductCode is null ? null : "未能验证数字签名")
                    : DisplayOrganization(signer.Organization) ?? "签名有效，组织名称不可显示"
            };
            reason = UninstallReason.None;
            release = false;
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or System.ComponentModel.Win32Exception)
        {
            reason = UninstallReason.FileInaccessible;
            return null;
        }
        finally
        {
            if (release) locks.Dispose();
        }
    }

    private static bool CanElevateVendor(InstalledAppUninstallPlan plan, DirectoryIdentity volume, CancellationToken token,
        Func<InstalledAppUninstallRegistration, CancellationToken, bool> checkRegistration,
        Func<SafeFileHandle, int, bool> checkAcl)
    {
        try
        {
            return checkRegistration(plan.Registration, token) && HasProtectedElevatedTree(plan, volume, token, checkAcl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            // Distinguish protection failures from ordinary unreadable inspection,
            // so a failed elevation check cannot opt into a different launch route.
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static bool HasProtectedElevatedTree(InstalledAppUninstallPlan plan, DirectoryIdentity volume,
        CancellationToken token, Func<SafeFileHandle, int, bool> checkAcl)
    {
        const int mutation = (int)(FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.TakeOwnership | FileSystemRights.ChangePermissions);
        const int rootMutation = (int)(FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.TakeOwnership | FileSystemRights.ChangePermissions);
        const int maxEntries = 4096, maxDepth = 16;
        string root = Path.GetPathRoot(plan.FileName)!;
        string working = Path.GetDirectoryName(plan.FileName)!;
        // Inferred and GUID-cache uninstalls have already been bound to this product's directory.
        // A declared installation tree can contain adjacent/side-by-side dependencies even
        // when the executable itself is in a deeper subdirectory.
        string product = plan.ProtectedRoot is not null || string.IsNullOrWhiteSpace(plan.Registration.InstallLocation)
            ? working : plan.Registration.InstallLocation.Trim().TrimEnd('\\');
        if (!InstalledAppsUninstallService.IsCanonicalDrivePath(product) ||
            !InstalledAppsUninstallService.IsInInstallDirectory(working, product))
            return false;

        using var pins = new TargetLocks();
        var parent = pins.Add(CreateFileW(root, ReadControl | ReadAttributes, ShareRead | ShareWrite | ShareDelete,
            0, OpenExisting, BackupSemantics | OpenReparsePoint | OpenNoRecall, 0));
        if (!IsOrdinaryDirectory(parent) || !HasExactFinalPath(parent, root) ||
            LocalDirectory.GetIdentity(parent) != volume || !checkAcl(parent, rootMutation))
            return false;

        string current = root;
        foreach (string component in product[root.Length..].Split('\\'))
        {
            token.ThrowIfCancellationRequested();
            current = Path.Combine(current, component);
            uint list = string.Equals(current, product, StringComparison.OrdinalIgnoreCase) ? 1u : 0u;
            var directory = LocalDirectory.OpenRelative(parent, component, ReadControl | ReadAttributes | Traverse | list,
                ShareRead | ShareWrite, 1, 1, out _, refuseReparse: true);
            if (directory is null) return false;
            parent = pins.Add(directory);
            if (LocalDirectory.CheckDirectory(parent, recovery: true) != ScanIssue.None ||
                LocalDirectory.GetIdentity(parent)?.VolumeSerial != volume.VolumeSerial || !checkAcl(parent, mutation))
                return false;
        }
        int remaining = maxEntries;
        return Walk(parent, 0);

        bool Walk(SafeFileHandle directory, int depth)
        {
            if (depth >= maxDepth) return false;
            List<LocalDirectory.Entry> folders = [], files = [];
            if (LocalDirectory.ReadContents(directory, folders, null, token, captureIds: true,
                metadata: (name, length, attributes, created, written, changed, issue, id) =>
                    files.Add(new(name.ToString(), issue, id)), maxEntries: remaining, rejectCloudEntries: true) != ScanIssue.None)
                return false;
            remaining -= files.Count + folders.Count;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Issue != ScanIssue.None || file.Id == default) return false;
                using var opened = LocalDirectory.OpenRelative(directory, file.Name, ReadControl | ReadAttributes,
                    ShareRead, 1, 0x40, out _, refuseReparse: true);
                if (opened is null || !GetFileInformationByHandle(opened, out var info) ||
                    (info.Attributes & (DirectoryAttribute | UnsafeAttributes)) != 0 || info.Links != 1 ||
                    LocalDirectory.GetIdentity(opened) != new DirectoryIdentity(volume.VolumeSerial, file.Id) ||
                    !checkAcl(opened, mutation))
                    return false;
            }
            foreach (var folder in folders)
            {
                token.ThrowIfCancellationRequested();
                if (folder.Issue != ScanIssue.None || folder.Id == default) return false;
                using var opened = LocalDirectory.OpenRelative(directory, folder.Name, ReadControl | ReadAttributes | Traverse | 1u,
                    ShareRead | ShareWrite, 1, 1, out _, refuseReparse: true);
                if (opened is null || LocalDirectory.CheckDirectory(opened, recovery: true) != ScanIssue.None ||
                    LocalDirectory.GetIdentity(opened) != new DirectoryIdentity(volume.VolumeSerial, folder.Id) ||
                    !checkAcl(opened, mutation) || !Walk(opened, depth + 1))
                    return false;
            }
            return true;
        }
    }

    private static bool HasProtectedHandleAcl(SafeFileHandle handle, int mutation)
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
            var security = new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Owner | AccessControlSections.Access);
            return InstalledAppsMachineAcl.IsProtected(security, mutation);
        }
        finally { _ = LocalFree(descriptor); }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint type, uint info, out nint owner, nint group,
        out nint dacl, nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint pointer);

    private static string? DisplayOrganization(string organization)
    {
        var clean = new StringBuilder(Math.Min(organization.Length, 160));
        foreach (Rune rune in organization.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (clean.Length + rune.Utf16SequenceLength > 160) break;
            clean.Append(rune.ToString());
        }
        return clean.ToString().Trim() is { Length: > 0 } text ? text : null;
    }

    private static unsafe bool IsNtfsVolume(SafeFileHandle volume)
    {
        Span<char> name = stackalloc char[16];
        fixed (char* buffer = name)
        {
            return GetVolumeInformationByHandleW(volume, 0, 0, 0, 0, 0, buffer, (uint)name.Length) &&
                name[..5].SequenceEqual("NTFS\0");
        }
    }

    private static UninstallReason CannotOpen(string path, int error, CancellationToken token) =>
        (error is FileNotFound or PathNotFound) && ProbeMissingFile(path, token)
            ? UninstallReason.FileMissing : UninstallReason.FileInaccessible;

    private static bool TryLockImage(SafeFileHandle parent, string path, TargetLocks locks, out SafeFileHandle image,
        out FileInfoByHandle info, out int error)
    {
        info = default;
        image = null!;
        var leaf = LocalDirectory.OpenRelative(parent, Path.GetFileName(path), GenericRead, ShareRead,
            1, 0x40, out error, refuseReparse: true); // FILE_OPEN, FILE_NON_DIRECTORY_FILE, no recall
        if (leaf is null) return false;
        image = locks.Add(leaf);
        return GetFileInformationByHandle(image, out info) &&
            (info.Attributes & (DirectoryAttribute | UnsafeAttributes)) == 0 &&
            HasExactFinalPath(image, path) && info.SizeHigh == 0 && info.SizeLow is > 0 and <= MaximumImageSize &&
            GetBinaryTypeW(path, out uint binaryType) && binaryType is 0 or 6;
    }

    private static UninstallReason ReadManifestHandoffReason(SafeFileHandle image, CancellationToken token)
    {
        const int manifestType = 24, executableManifestId = 1, maxManifestBytes = 128 * 1024;
        const UninstallReason unknown = UninstallReason.ExecutionLevelUnverified;
        // Consult only the PE's executable RT_MANIFEST, not a sidecar, a DLL's manifest
        // resource ID, or bytes elsewhere in the image. Use the same held handle as the hash.
        try
        {
            using var stream = new FileStream(new SafeFileHandle(image.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
            stream.Position = 0;
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.PEHeader?.ResourceTableDirectory is not { RelativeVirtualAddress: > 0, Size: >= 16 } table)
                return unknown;
            var section = pe.GetSectionData(table.RelativeVirtualAddress);
            if (section.Length < table.Size) return unknown;
            ReadOnlySpan<byte> directory = section.GetContent(0, table.Size).AsSpan();
            if (!TryResourceIds(directory, 0, out var types, out _) ||
                !TryResourceChild(directory, types, manifestType, out var names, out _) ||
                !TryResourceChild(directory, names, executableManifestId, out var languages, out int namedLanguages) ||
                namedLanguages != 0 || languages.Length is 0 or > 64 * 8)
                return unknown;

            // Windows can choose a manifest by UI language. Do not infer a single level
            // from one translation when another declaration is different or unreadable.
            UninstallReason? selected = null;
            for (int i = 0; i < languages.Length; i += 8)
            {
                token.ThrowIfCancellationRequested();
                uint entry = BinaryPrimitives.ReadUInt32LittleEndian(languages[(i + 4)..]);
                if (entry > (uint)(directory.Length - 16) || (entry & 3) != 0) return unknown;
                uint rva = BinaryPrimitives.ReadUInt32LittleEndian(directory[(int)entry..]);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(directory[((int)entry + 4)..]);
                if (rva is 0 or > int.MaxValue || size is 0 or > maxManifestBytes) return unknown;
                var resource = pe.GetSectionData((int)rva);
                if (resource.Length < size) return unknown;
                var level = ReadExecutionLevel(resource.GetContent(0, (int)size).ToArray());
                if (level == unknown || (selected is { } previous && previous != level)) return unknown;
                selected = level;
            }
            return selected ?? unknown;
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException
            or XmlException or NotSupportedException)
        {
            return unknown;
        }
        finally { GC.KeepAlive(image); }
    }

    private static bool TryResourceIds(ReadOnlySpan<byte> directory, int offset, out ReadOnlySpan<byte> ids, out int named)
    {
        ids = default;
        named = 0;
        if ((offset & 3) != 0 || !TryDirectory(directory, offset, out var entries)) return false;
        named = BinaryPrimitives.ReadUInt16LittleEndian(directory[(offset + 12)..]);
        int byteCount = named * 8;
        for (int i = 0; i < byteCount; i += 8)
            if ((entries[i + 3] & 0x80) == 0) return false; // Name offset must not be mistaken for a number.
        ids = entries[byteCount..];
        int previous = -1;
        for (int i = 0; i < ids.Length; i += 8)
        {
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(ids[i..]);
            if (id > ushort.MaxValue || (int)id <= previous) return false;
            previous = (int)id;
        }
        return true;
    }

    private static bool TryResourceChild(ReadOnlySpan<byte> directory, ReadOnlySpan<byte> ids, uint sought,
        out ReadOnlySpan<byte> children, out int named)
    {
        children = default;
        named = 0;
        for (int i = 0; i < ids.Length; i += 8)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(ids[i..]) != sought) continue;
            uint entry = BinaryPrimitives.ReadUInt32LittleEndian(ids[(i + 4)..]);
            return (entry & 0x80000000) != 0 && TryResourceIds(directory, (int)(entry & 0x7fffffff), out children, out named);
        }
        return false;
    }

    private static UninstallReason ReadExecutionLevel(byte[] resource)
    {
        XNamespace assembly = "urn:schemas-microsoft-com:asm.v1";
        XNamespace trustV2 = "urn:schemas-microsoft-com:asm.v2";
        XNamespace trustV3 = "urn:schemas-microsoft-com:asm.v3";
        const UninstallReason unknown = UninstallReason.ExecutionLevelUnverified;
        using var stream = new MemoryStream(resource, writable: false);
        using var xml = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = resource.Length
        });
        XElement? root = XDocument.Load(xml).Root;
        if (root?.Name != assembly + "assembly" || (string?)root.Attribute("manifestVersion") != "1.0")
            return unknown;

        // UAC manifests use v3 throughout or the v2 trust container documented for older
        // toolchains. Match full names and the direct schema path, not local-name searches.
        var trust = Single(root.Elements().Where(e => e.Name == trustV3 + "trustInfo" || e.Name == trustV2 + "trustInfo"));
        if (trust is null || Single(trust.Elements(trust.Name.Namespace + "security")) is not { } security)
            return unknown;
        var privileges = Single(security.Elements().Where(e => e.Name == trustV3 + "requestedPrivileges" ||
            (trust.Name.Namespace == trustV2 && e.Name == trustV2 + "requestedPrivileges")));
        if (privileges is null || Single(privileges.Elements(privileges.Name.Namespace + "requestedExecutionLevel")) is not { } requested ||
            requested.HasElements || !string.IsNullOrWhiteSpace(requested.Value) ||
            requested.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != "level" && a.Name != "uiAccess") ||
            (string?)requested.Attribute("uiAccess") is not (null or "false"))
            return unknown;

        return (string?)requested.Attribute("level") switch
        {
            "asInvoker" => UninstallReason.None,
            "requireAdministrator" => UninstallReason.VendorRequiresElevation,
            "highestAvailable" => UninstallReason.WindowsMayNeedElevation,
            _ => unknown
        };

        static XElement? Single(IEnumerable<XElement> nodes)
        {
            using var enumerator = nodes.GetEnumerator();
            if (!enumerator.MoveNext()) return null;
            var first = enumerator.Current;
            return enumerator.MoveNext() ? null : first;
        }
    }

    private static string HashImage(SafeFileHandle image, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int count;
        long position = 0;
        while ((count = RandomAccess.Read(image, buffer, position)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer.AsSpan(0, count));
            position += count;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string Stamp(DirectoryIdentity identity, string hash) =>
        $"{identity.VolumeSerial:X16}:{identity.File.High:X16}{identity.File.Low:X16}:{hash}";

    internal static bool ProbeMissingFile(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!InstalledAppsUninstallService.IsCanonicalDrivePath(path)) return false;
        using var locks = new TargetLocks();
        try
        {
            string root = Path.GetPathRoot(path)!;
            if (new DriveInfo(root).DriveType != DriveType.Fixed || !LockRoot(root, locks, out var volume)) return false;
            string[] parts = path[root.Length..].Split('\\');
            string current = root;
            for (int i = 0; i < parts.Length - 1; ++i)
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, parts[i]);
                if (!LockDirectory(current, locks, out _, out int error))
                    return (error is FileNotFound or PathNotFound) && VolumeStillPresent();
            }

            token.ThrowIfCancellationRequested();
            using var leaf = CreateFileW(path, ReadAttributes, ShareRead | ShareWrite | ShareDelete,
                0, OpenExisting, BackupSemantics | OpenReparsePoint | OpenNoRecall, 0);
            return leaf.IsInvalid && (Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound) && VolumeStillPresent();

            bool VolumeStillPresent()
            {
                token.ThrowIfCancellationRequested();
                // A disconnected device can surface a not-found status while the old
                // root is still held. Require the same live volume path after the probe.
                return new DriveInfo(root).IsReady && IsOrdinaryDirectory(volume) && HasExactFinalPath(volume, root);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool LockRoot(string path, TargetLocks locks, out SafeFileHandle handle)
    {
        // A volume root cannot be renamed through a directory handle. A full-volume share
        // requirement here can conflict with Windows' own root handles.
        handle = locks.Add(CreateFileW(path, ReadAttributes, ShareRead | ShareWrite | ShareDelete,
            0, OpenExisting, BackupSemantics | OpenReparsePoint | OpenNoRecall, 0));
        return IsOrdinaryDirectory(handle) && HasExactFinalPath(handle, path);
    }

    private static bool LockDirectory(string path, TargetLocks locks, out SafeFileHandle handle, out int error)
    {
        // FILE_READ_ATTRIBUTES alone does not establish a share reservation. Include
        // FILE_TRAVERSE (the directory equivalent of FILE_EXECUTE) to deny rename/delete.
        handle = locks.Add(CreateFileW(path, ReadAttributes | Traverse, ShareRead | ShareWrite,
            0, OpenExisting, BackupSemantics | OpenReparsePoint | OpenNoRecall, 0));
        error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return IsOrdinaryDirectory(handle) && HasExactFinalPath(handle, path);
    }

    private static bool IsOrdinaryDirectory(SafeFileHandle handle) =>
        !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) &&
        (info.Attributes & (DirectoryAttribute | UnsafeAttributes)) == DirectoryAttribute;

    private static bool HasExactFinalPath(SafeFileHandle image, string path)
    {
        var final = new StringBuilder(path.Length + 8);
        uint length = GetFinalPathNameByHandleW(image, final, (uint)final.Capacity, 0);
        return length > 4 && length < final.Capacity &&
            string.Equals(final.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasProtectedAcl(FileSystemSecurity security)
    {
        // A user-writable target directory can supply DLLs to an otherwise valid signed image.
        // Accept only directories/files owned and mutable by trusted machine principals.
        const int mutation = (int)(FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.TakeOwnership |
            FileSystemRights.ChangePermissions);
        return InstalledAppsMachineAcl.IsProtected(security, mutation);
    }

    private static UninstallReason VerifyInferredVendor(InstalledAppUninstallPlan plan, SafeFileHandle parentHandle,
        SafeFileHandle image, DirectoryIdentity imageId, TargetLocks locks, VerifiedSigner signer,
        Func<string, SafeFileHandle, VerifiedSigner?> readSigner, CancellationToken token,
        out string stamp, out string? mainStamp)
    {
        stamp = "";
        mainStamp = null;
        string parent = Path.GetDirectoryName(plan.FileName)!;
        string actualName = Path.GetFileName(plan.FileName);
        var boundDirectory = InstalledAppsUninstallService.MatchesProductIdentity(Path.GetFileName(parent), plan.Registration);
        var genericName = InstalledAppsUninstallService.LooksLikeUninstaller(actualName);
        _ = TryReadEmbeddedVersion(image, out var version);
        bool uninstallRole = version is not null && (IsNamedUninstaller(version.Original) ||
            IsNamedUninstaller(version.Internal) || HasUninstallDescription(version.Description));
        const string prefix = "Uninstall ";
        bool productNamed = actualName.Length > prefix.Length + 4 && actualName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            InstalledAppsUninstallService.MatchesProductIdentity(actualName[prefix.Length..^4], plan.Registration);

        // An inferred location is narrower than an explicit registration path. When
        // the parent has the product's name, require a corroborated role (signed PE
        // metadata or product-specific executable basename), not localized PE equality.
        if (boundDirectory && (uninstallRole || productNamed))
        {
            stamp = Stamp(imageId, HashImage(image, token));
            return UninstallReason.None;
        }

        // A generic vendor-generated uninstaller that has no self-name metadata and whose
        // description merely names the product needs independently signed application evidence.
        bool ambiguousGeneric = genericName && (version is null ||
            (string.IsNullOrWhiteSpace(version.Original) && string.IsNullOrWhiteSpace(version.Internal)));
        if (!uninstallRole && !ambiguousGeneric)
            return UninstallReason.UninstallerIdentityUnverified;
        if (!InstalledAppsUninstallService.TryGetMainExecutable(plan.Registration.DisplayIcon, plan.FileName, out string mainPath))
            return boundDirectory ? UninstallReason.MainProgramUnverified : UninstallReason.UnknownInstallLocation;
        if (!IsCertificateDigest(signer.CertificateSha256))
            return UninstallReason.SignatureUnverified;

        token.ThrowIfCancellationRequested();
        // Follow only a bounded path below the already held uninstall directory.
        // Versioned examples are common; unrelated siblings cannot supply evidence.
        if (LockCorroboratingParent(parentHandle, parent, mainPath, imageId.VolumeSerial, locks, token) is not { } mainParent ||
            !TryLockImage(mainParent, mainPath, locks, out var mainImage, out var mainInfo, out _) ||
            mainInfo.Links != 1 || LocalDirectory.GetIdentity(mainImage) is not { } mainId ||
            mainId.VolumeSerial != imageId.VolumeSerial || mainId == imageId)
            return UninstallReason.MainProgramUnverified;
        if (readSigner(mainPath, mainImage) is not { } mainSigner || string.IsNullOrWhiteSpace(mainSigner.Organization) ||
            !IsCertificateDigest(mainSigner.CertificateSha256))
            return UninstallReason.MainProgramUnverified;
        if (HasBlockedOriginalExecutable(mainImage) || !TryReadEmbeddedVersion(mainImage, out var mainVersion) ||
            !MatchesMainProgram(mainPath, parent, plan.Registration, mainVersion, requireOriginal: !uninstallRole) ||
            mainVersion == version)
            return UninstallReason.MainProgramUnverified;
        string imageHash = HashImage(image, token);
        string mainHash = HashImage(mainImage, token);
        if (string.Equals(imageHash, mainHash, StringComparison.Ordinal))
            return UninstallReason.MainProgramUnverified;
        if (!SameIdentity(mainSigner.CertificateSha256, signer.CertificateSha256) ||
            !SameIdentity(mainSigner.Organization, signer.Organization))
            return UninstallReason.SignerMismatch;
        stamp = Stamp(imageId, imageHash);
        mainStamp = Stamp(mainId, mainHash);
        return UninstallReason.None;
    }

    private static SafeFileHandle? LockCorroboratingParent(SafeFileHandle parent, string directory, string mainPath,
        ulong volume, TargetLocks locks, CancellationToken token)
    {
        if (Path.GetDirectoryName(mainPath) is not { } mainDirectory ||
            !InstalledAppsUninstallService.IsInInstallDirectory(mainDirectory, directory))
            return null;
        if (mainDirectory.Length == directory.Length)
            return parent;

        string current = directory;
        foreach (string segment in mainDirectory[(directory.Length + 1)..].Split('\\'))
        {
            token.ThrowIfCancellationRequested();
            current = Path.Join(current, segment);
            if (LocalDirectory.OpenRelative(parent, segment, ReadAttributes | Traverse, ShareRead | ShareWrite,
                    1, 1, out _, refuseReparse: true) is not { } child)
                return null;
            parent = locks.Add(child);
            if (LocalDirectory.CheckDirectory(parent, recovery: true) != ScanIssue.None ||
                !HasExactFinalPath(parent, current) || LocalDirectory.GetIdentity(parent)?.VolumeSerial != volume)
                return null;
        }
        return parent;
    }

    private static bool MatchesMainProgram(string path, string parent, InstalledAppUninstallRegistration registration,
        ImageVersion version, bool requireOriginal)
    {
        string name = Path.GetFileName(path);
        if (InstalledAppsUninstallService.MatchesUninstallerIdentity(name) ||
            HasUninstallDescription(name) || HasUninstallDescription(version.Description) ||
            HasUninstallDescription(version.Original) || HasUninstallDescription(version.Internal) ||
            IsNamedUninstaller(version.Original) || IsNamedUninstaller(version.Internal) ||
            version.Product is not { Length: > 0 } product)
            return false;

        bool hasOriginal = SameIdentity(version.Original, name);
        if (requireOriginal && !hasOriginal) return false;
        if (InstalledAppsUninstallService.MatchesProductIdentity(product, registration))
            return true;

        // A localized display name may not be recoverable from the manufacturer's PE
        // strings. Require the signed product and original filename to identify the
        // installation directory, permitting only a separate publisher prefix.
        string stem = Path.GetFileNameWithoutExtension(name);
        if (!hasOriginal || !SameIdentity(stem, Path.GetFileName(parent)) ||
            InstalledAppsUninstallService.NormalizeProductIdentity(stem) is not { } normalizedStem)
            return false;
        return MatchesStem(product) ||
            (version.Company is { Length: > 0 } company && product.Length > company.Length + 1 &&
             product.StartsWith(company, StringComparison.OrdinalIgnoreCase) && product[company.Length] == ' ' &&
             MatchesStem(product[(company.Length + 1)..]));

        bool MatchesStem(string candidate) =>
            SameIdentity(InstalledAppsUninstallService.NormalizeProductIdentity(candidate), normalizedStem);
    }

    private static bool IsCertificateDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);

    private static bool SameIdentity(string? left, string right) =>
        string.Equals(left?.Trim(), right, StringComparison.OrdinalIgnoreCase);

    private static bool IsNamedUninstaller(string? name) => name is { Length: > 0 } &&
        InstalledAppsUninstallService.LooksLikeUninstaller(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name : name + ".exe");

    private static bool HasUninstallDescription(string? value) => value is not null &&
        (value.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("désinstall", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("deinstall", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("desinstal", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("卸载", StringComparison.Ordinal) ||
         value.Contains("アンインストール", StringComparison.Ordinal));

    private sealed record ImageVersion(string? Company, string? Product, string? Description, string? Internal, string? Original);

    private static bool HasBlockedOriginalExecutable(SafeFileHandle image)
    {
        _ = TryReadEmbeddedVersion(image, out _, out bool blocked);
        return blocked;
    }

    private static bool TryReadEmbeddedVersion(SafeFileHandle image, out ImageVersion result) =>
        TryReadEmbeddedVersion(image, out result, out _);

    private static bool TryReadEmbeddedVersion(SafeFileHandle image, out ImageVersion result, out bool blocked)
    {
        result = null!;
        blocked = false;
        // FileVersionInfo can merge strings from an adjacent .mui. Read the PE resources
        // through the held image handle instead, so the exact version fields are signed.
        try
        {
            using var stream = new FileStream(new SafeFileHandle(image.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
            stream.Position = 0; // Trust providers and resource reads share the held OS handle.
            using var pe = new PEReader(stream);
            var headers = pe.PEHeaders;
            const Characteristics executableFlags = Characteristics.ExecutableImage | Characteristics.Dll | Characteristics.System;
            if (headers.PEHeader is not { } header || (headers.CoffHeader.Characteristics & executableFlags) !=
                Characteristics.ExecutableImage || header.AddressOfEntryPoint == 0 ||
                header.ResourceTableDirectory is not { RelativeVirtualAddress: > 0, Size: >= 16 } table)
                return false;
            var section = pe.GetSectionData(table.RelativeVirtualAddress);
            if (section.Length < table.Size) return false;
            ReadOnlySpan<byte> directory = section.GetContent(0, table.Size).AsSpan();
            if (!TryDirectory(directory, 0, out var types)) return false;
            ImageVersion? selected = null;
            bool consistent = true;
            int resources = 0;
            for (int t = 0; t < types.Length; t += 8)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(types[t..]) != 16) continue; // RT_VERSION
                if (!TryChildDirectory(directory, types[t..], out var names)) return false;
                for (int n = 0; n < names.Length; n += 8)
                {
                    if (!TryChildDirectory(directory, names[n..], out var languages)) return false;
                    for (int l = 0; l < languages.Length; l += 8)
                    {
                        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(languages[(l + 4)..]);
                        if (++resources > 64 || entry > (uint)(directory.Length - 16)) return false;
                        uint rva = BinaryPrimitives.ReadUInt32LittleEndian(directory[(int)entry..]);
                        uint size = BinaryPrimitives.ReadUInt32LittleEndian(directory[((int)entry + 4)..]);
                        if (rva > int.MaxValue || size is < 6 or > ushort.MaxValue) return false;
                        var resource = pe.GetSectionData((int)rva);
                        if (resource.Length < size ||
                            !ReadVersionStrings(resource.GetContent(0, (int)size).AsSpan(), ref selected, ref blocked, ref consistent)) return false;
                    }
                }
            }
            if (selected is null || !consistent) return false;
            result = selected;
            return true;
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
        finally { GC.KeepAlive(image); }
    }

    private static bool TryDirectory(ReadOnlySpan<byte> directory, int offset, out ReadOnlySpan<byte> entries)
    {
        entries = default;
        if (offset > directory.Length - 16) return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(directory[(offset + 12)..]) +
            BinaryPrimitives.ReadUInt16LittleEndian(directory[(offset + 14)..]);
        if (count * 8 > directory.Length - offset - 16) return false;
        entries = directory.Slice(offset + 16, count * 8);
        return true;
    }

    private static bool TryChildDirectory(ReadOnlySpan<byte> directory, ReadOnlySpan<byte> entry,
        out ReadOnlySpan<byte> entries)
    {
        entries = default;
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        return (offset & 0x80000000) != 0 && TryDirectory(directory, (int)(offset & 0x7fffffff), out entries);
    }

    private static bool ReadVersionStrings(ReadOnlySpan<byte> resource, ref ImageVersion? selected,
        ref bool blocked, ref bool consistent)
    {
        if (!TryVersionBlock(resource, out var name, out _, out var children, out _) ||
            !name.SequenceEqual("VS_VERSION_INFO")) return false;
        while (children.Length >= 6)
        {
            if (!TryVersionBlock(children, out name, out _, out var tables, out children))
                return false;
            if (!name.SequenceEqual("StringFileInfo")) continue;
            while (tables.Length >= 6)
            {
                if (!TryVersionBlock(tables, out _, out _, out var values, out tables))
                    return false;
                var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (values.Length >= 6)
                {
                    if (!TryVersionBlock(values, out name, out var text, out _, out values)) return false;
                    string key = name.ToString();
                    if (key is not ("CompanyName" or "ProductName" or "FileDescription" or "InternalName" or "OriginalFilename"))
                        continue;
                    ReadOnlySpan<char> utf16 = MemoryMarshal.Cast<byte, char>(text);
                    int terminator = utf16.IndexOf('\0');
                    var value = (terminator < 0 ? utf16 : utf16[..terminator]).ToString().Trim();
                    if (key is "InternalName" or "OriginalFilename" && value.Length > 0 &&
                        InstalledAppsUninstallService.IsBlockedExecutableName(value)) blocked = true;
                    // Reject inconsistent duplicate properties within one table.
                    if (strings.TryGetValue(key, out string? old) && !SameIdentity(old, value)) consistent = false;
                    strings[key] = value;
                }
                var candidate = new ImageVersion(Get("CompanyName"), Get("ProductName"), Get("FileDescription"),
                    Get("InternalName"), Get("OriginalFilename"));
                if (candidate is { Company: null, Product: null, Description: null, Internal: null, Original: null })
                    continue;
                // Keep each language/code page as a unit. In a conflicting or partial
                // alternative, a missing field cannot be supplied by a different table.
                if (selected is not null && !SameVersionIdentity(selected, candidate)) consistent = false;
                selected = candidate;

                string? Get(string key) => strings.GetValueOrDefault(key) is { Length: > 0 } value ? value : null;
            }
        }
        return true;
    }

    private static bool SameVersionIdentity(ImageVersion left, ImageVersion right) =>
        string.Equals(left.Company, right.Company, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Product, right.Product, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Description, right.Description, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Internal, right.Internal, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Original, right.Original, StringComparison.OrdinalIgnoreCase);

    private static bool TryVersionBlock(ReadOnlySpan<byte> raw, out ReadOnlySpan<char> name, out ReadOnlySpan<byte> value,
        out ReadOnlySpan<byte> children, out ReadOnlySpan<byte> following)
    {
        name = default;
        value = children = following = default;
        if (raw.Length < 6) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(raw);
        int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(raw[2..]);
        int type = BinaryPrimitives.ReadUInt16LittleEndian(raw[4..]);
        if (length < 8 || length > raw.Length || type is not (0 or 1)) return false;
        ReadOnlySpan<char> text = MemoryMarshal.Cast<byte, char>(raw[6..length]);
        int end = text.IndexOf('\0');
        if (end < 0) return false;
        name = text[..end];
        int valueStart = AlignVersion(6 + (end + 1) * 2);
        int valueSize = type == 1 ? valueLength * 2 : valueLength;
        if (valueSize > 0 && (valueStart > length || valueSize > length - valueStart)) return false;
        if (valueSize > 0) value = raw.Slice(valueStart, valueSize);
        children = raw[Math.Min(AlignVersion(valueStart + valueSize), length)..length];
        following = raw[Math.Min(AlignVersion(length), raw.Length)..];
        return true;
    }

    private static int AlignVersion(int offset) => (offset + 3) & ~3;

    private static bool MatchesInstalledMsi(InstalledAppUninstallRegistration registration, Guid product)
    {
        const uint UserManaged = 1, UserUnmanaged = 2, Machine = 4, UnknownProduct = 1605;
        string code = product.ToString("B").ToUpperInvariant();
        bool matched = false;
        foreach (uint context in new[] { UserManaged, UserUnmanaged, Machine })
        {
            var value = new StringBuilder(1025);
            uint length = (uint)value.Capacity;
            uint status = MsiGetProductInfoExW(code, null, context, "State", value, ref length);
            if (status == UnknownProduct) continue;
            // The command line cannot select between duplicated product registrations in
            // different contexts; reject any advertised, ambiguous, or unreadable identity.
            if (status != 0 || value.ToString() != "5" || matched ||
                ((context != Machine) != (registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser)))
                return false;

            length = (uint)value.Capacity;
            value.Clear();
            status = MsiGetProductInfoExW(code, null, context, "InstalledProductName", value, ref length);
            if (status != 0 || !string.Equals(value.ToString().Trim(), registration.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(registration.Publisher))
            {
                length = (uint)value.Capacity;
                value.Clear();
                status = MsiGetProductInfoExW(code, null, context, "Publisher", value, ref length);
                if (status != 0 || !string.Equals(value.ToString().Trim(), registration.Publisher.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            matched = true;
        }
        return matched;
    }

    // Startup attribution may show only the product name from these very bytes. No installed
    // registration or startup behavior is inferred from a successful file verification.
    internal static StartupExecutableProbe? ReadSignedStartupIdentity(string path, SafeFileHandle image)
    {
        if (!TryReadEmbeddedVersion(image, out var version) ||
            string.IsNullOrWhiteSpace(version.Product) || string.IsNullOrWhiteSpace(version.Company) ||
            ReadAuthenticodeSigner(path, image) is not { } signer)
            return null;
        return new(new(version.Product, version.Company), signer.Organization, version.Original, version.Internal);
    }

    internal static string? ReadAuthenticodeSignerOrganization(string path, SafeFileHandle image) =>
        ReadAuthenticodeSigner(path, image)?.Organization;

    internal static VerifiedSigner? ReadAuthenticodeSigner(string path, SafeFileHandle image)
    {
        _ = VerifyAuthenticode(path, image, true, out VerifiedSigner? signer);
        return signer;
    }

    private static unsafe int VerifyAuthenticode(string path, SafeFileHandle image, bool readSigner, out VerifiedSigner? signer)
    {
        signer = null;
        fixed (char* fileName = path)
        {
            var file = new TrustFile
            {
                Size = (uint)sizeof(TrustFile),
                Path = (nint)fileName,
                File = image.DangerousGetHandle()
            };
            var request = new TrustData
            {
                Size = (uint)sizeof(TrustData),
                UIChoice = 2, // WTD_UI_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = (nint)(&file),
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x10 | 0x1000 | 0x2000 // no revocation fetch; cache only; disable MD2/MD4
            };
            var verify = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            try
            {
                int status = WinVerifyTrust(new nint(-1), ref verify, ref request);
                if (status == 0 && readSigner && request.State != 0)
                    signer = GetVerifiedSigner(request.State);
                return status;
            }
            finally
            {
                request.StateAction = 2; // WTD_STATEACTION_CLOSE
                _ = WinVerifyTrust(new nint(-1), ref verify, ref request);
                GC.KeepAlive(image);
            }
        }
    }

    private static VerifiedSigner? GetVerifiedSigner(nint state)
    {
        try
        {
            nint provider = WTHelperProvDataFromStateData(state);
            if (provider == 0) return null;
            nint signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == 0) return null;
            nint leaf = ProviderCertificateContext(signer, 0);
            if (leaf == 0) return null;
            nint root = leaf;
            for (uint index = 1; index < 32; ++index)
            {
                nint next = ProviderCertificateContext(signer, index);
                if (next != 0) { root = next; continue; }

                // Bind the leaf from the same successful WinVerifyTrust call to a root in
                // the read-only machine store, not to a root installed just by this user.
                if (leaf == root) return null;
                using var rootCertificate = LoadProviderCertificate(root);
                if (!IsMachineRoot(rootCertificate)) return null;
                using var leafCertificate = LoadProviderCertificate(leaf);
                return ReadSingleOrganization(leafCertificate.SubjectName) is { Length: > 0 } organization
                    ? new VerifiedSigner(organization, leafCertificate.GetCertHashString(HashAlgorithmName.SHA256)) : null;
            }
        }
        catch (Exception error) when (error is CryptographicException or AsnContentException or
            ArgumentException or EntryPointNotFoundException)
        {
            return null;
        }
        return null;
    }

    private static nint ProviderCertificateContext(nint signer, uint index)
    {
        nint providerCertificate = WTHelperGetProvCertFromChain(signer, index);
        if (providerCertificate == 0) return 0;
        return Marshal.PtrToStructure<ProviderCertPrefix>(providerCertificate).CertificateContext;
    }

    private static unsafe X509Certificate2 LoadProviderCertificate(nint certificate)
    {
        var context = Marshal.PtrToStructure<CertificateContextPrefix>(certificate);
        if (context.Encoded == 0 || context.EncodedLength is 0 or > 1024 * 1024)
            throw new CryptographicException("Invalid signing certificate context.");
        return X509CertificateLoader.LoadCertificate(new ReadOnlySpan<byte>((void*)context.Encoded, (int)context.EncodedLength));
    }

    private static bool IsMachineRoot(X509Certificate2 root)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificates = store.Certificates;
        byte[] rootBytes = root.RawData;
        try { return certificates.Cast<X509Certificate2>().Any(item => item.RawData.AsSpan().SequenceEqual(rootBytes)); }
        finally { foreach (X509Certificate2 item in certificates) item.Dispose(); }
    }

    private static string? ReadSingleOrganization(X500DistinguishedName name)
    {
        string? organization = null;
        var reader = new AsnReader(name.RawData, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        while (sequence.HasData)
        {
            var set = sequence.ReadSetOf();
            while (set.HasData)
            {
                var attribute = set.ReadSequence();
                if (attribute.ReadObjectIdentifier() == "2.5.4.10")
                {
                    if (organization is not null || attribute.PeekTag().TagClass != TagClass.Universal)
                        return null;
                    organization = attribute.ReadCharacterString((UniversalTagNumber)attribute.PeekTag().TagValue);
                }
                else
                    _ = attribute.ReadEncodedValue();
                attribute.ThrowIfNotEmpty();
            }
        }
        reader.ThrowIfNotEmpty();
        return organization?.Trim();
    }

    private static unsafe bool IsStandardProcess()
    {
        if (!OpenProcessToken(new nint(-1), 0x0008, out var token)) return false; // TOKEN_QUERY
        using (token)
        {
            uint elevated = 1;
            if (!GetTokenInformation(token, 20, (nint)(&elevated), sizeof(uint), out uint received) ||
                received != sizeof(uint) || elevated != 0)
                return false;

            byte* label = stackalloc byte[128];
            if (!GetTokenInformation(token, 25, (nint)label, 128, out received) || received < sizeof(nint))
                return false;
            nint sid = *(nint*)label; // TOKEN_MANDATORY_LABEL.Label.Sid
            if (sid == 0) return false;
            nint count = GetSidSubAuthorityCount(sid);
            if (count == 0 || *(byte*)count != 1) return false;
            nint level = GetSidSubAuthority(sid, 0);
            return level != 0 && *(uint*)level == 0x2000; // SECURITY_MANDATORY_MEDIUM_RID
        }
    }

    private sealed class TargetLocks : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        internal SafeFileHandle Add(SafeFileHandle handle) { _handles.Add(handle); return handle; }
        public void Dispose()
        {
            for (int i = _handles.Count - 1; i >= 0; --i) _handles[i].Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        internal uint Size;
        internal nint Path, File, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal nint Policy, Client;
        internal uint UIChoice, RevocationChecks, UnionChoice;
        internal nint File;
        internal uint StateAction;
        internal nint State, Url;
        internal uint ProviderFlags, UIContext;
        internal nint SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertPrefix
    {
        internal uint Size;
        internal nint CertificateContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContextPrefix
    {
        internal uint EncodingType;
        internal nint Encoded;
        internal uint EncodedLength;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint attributes,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetVolumeInformationByHandleW(SafeFileHandle file, nint volumeName,
        uint volumeNameLength, nint serial, nint maximumComponent, nint flags, char* fileSystemName, uint fileSystemNameLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBinaryTypeW(string fileName, out uint type);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiGetProductInfoExW(string product, string? sid, uint context, string property,
        StringBuilder result, ref uint length);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData request);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, uint informationClass,
        nint data, uint size, out uint received);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern nint GetSidSubAuthorityCount(nint sid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern nint GetSidSubAuthority(nint sid, uint subAuthority);
}
