using System.Security;

namespace FolderLens;

internal enum RegistrationRemovalStatus { StillRegistered, RegistrationRemoved, Changed, Unknown }

internal readonly record struct RegistrationRemovalObservation(int RootError, int? ChildError,
    bool ValuesReadable = false, InstalledAppUninstallRegistration? Current = null, bool ConfirmedMissingLeaf = false);

internal static class InstalledAppsUninstallOutcome
{
    internal static RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        try
        {
            return CheckCore(registration, token, InstalledAppsCatalog.ObserveUninstallRegistration);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            token.ThrowIfCancellationRequested();
            return RegistrationRemovalStatus.Unknown;
        }
    }

    internal static RegistrationRemovalStatus CheckCore(InstalledAppUninstallRegistration registration,
        CancellationToken token, Func<InstalledAppRegistrationId, CancellationToken, RegistrationRemovalObservation> probe)
    {
        token.ThrowIfCancellationRequested();
        RegistrationRemovalObservation observation = probe(registration.Id, token);
        token.ThrowIfCancellationRequested();

        const int Success = 0, ErrorFileNotFound = 2;
        if (observation.RootError != Success) return RegistrationRemovalStatus.Unknown;
        if (observation.ChildError == ErrorFileNotFound && observation.ConfirmedMissingLeaf)
            return RegistrationRemovalStatus.RegistrationRemoved;
        if (observation.ChildError != Success || !observation.ValuesReadable)
            return RegistrationRemovalStatus.Unknown;

        // A readable key that no longer defines this uninstall registration was replaced or edited.
        if (observation.Current is not { } live) return RegistrationRemovalStatus.Changed;
        if (live.Id.Source != registration.Id.Source ||
            !string.Equals(live.Id.SubKey, registration.Id.SubKey, StringComparison.OrdinalIgnoreCase))
            return RegistrationRemovalStatus.Unknown;
        return (live with { Id = registration.Id }) == registration
            ? RegistrationRemovalStatus.StillRegistered : RegistrationRemovalStatus.Changed;
    }
}

internal static partial class InstalledAppsCatalog
{
    internal static RegistrationRemovalObservation ObserveUninstallRegistration(
        InstalledAppRegistrationId id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const int InvalidParameter = 87;
        if (!Enum.IsDefined(id.Source) || !IsSingleComponent(id.SubKey) ||
            (id.Source != CatalogSource.CurrentUser &&
                (Environment.Is64BitOperatingSystem == (id.Source == CatalogSource.LocalMachine))))
            return new(InvalidParameter, null);

        var (hive, view) = SourceHandles(id.Source);
        int rootStatus = OpenRoot(hive, view, token, out var root);
        using (root)
        {
            token.ThrowIfCancellationRequested();
            if (rootStatus != 0 || root is null) return new(rootStatus, null);
            using var child = OpenComponent(root.DangerousGetHandle(), id.SubKey, QueryValue | view, out int childStatus);
            GC.KeepAlive(root);
            token.ThrowIfCancellationRequested();
            if (child is null)
            {
                if (childStatus != FileNotFound) return new(rootStatus, childStatus);
                // An absent or disappearing root does not prove removal of its child. Confirm an
                // explicit leaf-level ERROR_FILE_NOT_FOUND under a newly opened exact-view root.
                int recheckRootStatus = OpenRoot(hive, view, token, out var recheckRoot);
                using (recheckRoot)
                {
                    token.ThrowIfCancellationRequested();
                    if (recheckRootStatus != 0 || recheckRoot is null) return new(recheckRootStatus, null);
                    using var recheckChild = OpenComponent(recheckRoot.DangerousGetHandle(), id.SubKey,
                        QueryValue | view, out int recheckChildStatus);
                    GC.KeepAlive(recheckRoot);
                    token.ThrowIfCancellationRequested();
                    return new(rootStatus, childStatus,
                        ConfirmedMissingLeaf: recheckChild is null && recheckChildStatus == FileNotFound);
                }
            }

            var metadata = new RegistryMetadata(child, token);
            InstalledAppUninstallRegistration? live = ReadBoundRegistration(metadata, id).Uninstall;
            if (metadata.InvalidValue || metadata.HadDisplayFailure) return new(rootStatus, childStatus);
            if (live is not null)
            {
                // These optional display fields are part of the saved snapshot. At outcome time,
                // malformed/unreadable values must not be mistaken for an intentional change.
                string? icon = metadata.ReadText("DisplayIcon");
                string? version = metadata.ReadText("DisplayVersion");
                if (metadata.InvalidValue || metadata.HadDisplayFailure) return new(rootStatus, childStatus);
                live = live with { DisplayIcon = icon, DisplayVersion = version };
            }
            token.ThrowIfCancellationRequested();
            return new(rootStatus, childStatus, ValuesReadable: true, Current: live);
        }
    }
}
