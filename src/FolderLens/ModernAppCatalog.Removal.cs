using System.Diagnostics;

namespace FolderLens;

internal enum ModernRemovalStatus { Available, NotRemovable, Changed, Removed, Unknown }
internal enum ModernRemovalSubmission { Submitted, Changed, NotRemovable, Failed, Indeterminate }

internal static partial class ModernAppCatalog
{
    internal sealed record RemovalPackage(string Family, string FullName, string? Path, bool Eligible);

    internal static ModernRemovalStatus InspectRemovalCore(ModernAppRegistration registration,
        Func<ModernAppRegistration, CancellationToken, IReadOnlyList<RemovalPackage>?> read, CancellationToken token) =>
        InspectRemovalCore(registration, read, token, out _);

    private static ModernRemovalStatus InspectRemovalCore(ModernAppRegistration registration,
        Func<ModernAppRegistration, CancellationToken, IReadOnlyList<RemovalPackage>?> read, CancellationToken token,
        out string? verifiedFullName)
    {
        verifiedFullName = null;
        token.ThrowIfCancellationRequested();
        if (!MatchingPackageIdentity(registration.PackageFamilyName, registration.PackageFullName) ||
            IsKnownProtectedFamily(registration.PackageFamilyName)) return ModernRemovalStatus.NotRemovable;

        IReadOnlyList<RemovalPackage>? family = read(registration, token);
        token.ThrowIfCancellationRequested();
        if (family is not { Count: <= 64 }) return ModernRemovalStatus.Unknown;

        const StringComparison identity = StringComparison.OrdinalIgnoreCase;
        RemovalPackage? target = null;
        foreach (RemovalPackage package in family)
        {
            if (!package.Family.Equals(registration.PackageFamilyName, identity) ||
                !MatchingPackageIdentity(package.Family, package.FullName)) return ModernRemovalStatus.Unknown;
            if (!package.FullName.Equals(registration.PackageFullName, identity)) continue;
            if (target is not null) return ModernRemovalStatus.Unknown;
            target = package;
        }

        if (target is null) return family.Count == 0 ? ModernRemovalStatus.Removed : ModernRemovalStatus.Changed;
        if (!target.Eligible) return ModernRemovalStatus.NotRemovable;
        if (!string.Equals(target.Path, registration.InstallLocation, identity)) return ModernRemovalStatus.Changed;
        verifiedFullName = target.FullName;
        return ModernRemovalStatus.Available;
    }

    internal static ModernRemovalSubmission SubmitRemovalCore(ModernAppRegistration registration,
        Func<ModernAppRegistration, CancellationToken, IReadOnlyList<RemovalPackage>?> read,
        Func<string, CancellationToken, ModernRemovalSubmission> submit, CancellationToken token)
    {
        ModernRemovalStatus status = InspectRemovalCore(registration, read, token, out string? verifiedFullName);
        token.ThrowIfCancellationRequested();
        return status switch
        {
            ModernRemovalStatus.Available when verifiedFullName is not null => submit(verifiedFullName, token),
            ModernRemovalStatus.Changed or ModernRemovalStatus.Removed => ModernRemovalSubmission.Changed,
            ModernRemovalStatus.NotRemovable => ModernRemovalSubmission.NotRemovable,
            _ => ModernRemovalSubmission.Failed
        };
    }

    // The full name is name_version_architecture_resourceId_publisherId. This
    // lexical check is only a precondition: authorize against the WinRT object.
    private static bool MatchingPackageIdentity(string family, string fullName)
    {
        if (!IdentityText(family) || !IdentityText(fullName)) return false;
        int separator = family.IndexOf('_');
        if (separator < 1 || family.Length - separator - 1 != 13) return false;
        string[] parts = fullName.Split('_');
        return parts is [var name, var version, var arch, _, var publisherId] &&
            name.Equals(family[..separator], StringComparison.OrdinalIgnoreCase) &&
            publisherId.Equals(family[(separator + 1)..], StringComparison.OrdinalIgnoreCase) &&
            Version.TryParse(version, out Version? parsed) && parsed.Revision >= 0 && arch.Length > 0;
    }

    internal static ModernRemovalSubmission WaitForRemoval(Func<int> readStatus, Func<int> readDeploymentResult,
        CancellationToken token, TimeSpan limit)
    {
        long start = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            TimeSpan remaining = limit - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) break;
            // Windows.Foundation.AsyncStatus: Started, Completed, Canceled, Error.
            switch (readStatus())
            {
                case 0: break;
                case 1: return readDeploymentResult() >= 0 ? ModernRemovalSubmission.Submitted : ModernRemovalSubmission.Failed;
                case 3: return ModernRemovalSubmission.Failed;
                default: return ModernRemovalSubmission.Indeterminate;
            }
            if (token.WaitHandle.WaitOne(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100)))
                break;
        }
        // Windows may still be processing the request; do not issue Cancel, retry
        // or claim it did not run. Check the current-user registration separately.
        return ModernRemovalSubmission.Indeterminate;
    }
}
