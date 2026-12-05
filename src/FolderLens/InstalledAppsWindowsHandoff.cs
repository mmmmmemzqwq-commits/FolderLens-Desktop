using System.Globalization;
using System.Text;

namespace FolderLens;

internal enum WindowsHandoffResult { Located, ListOnly, Unavailable }

internal static class InstalledAppsWindowsHandoff
{
    internal const string ProgramsAndFeatures = "shell:ChangeRemoveProgramsFolder";
    internal const int MaxSameNameRows = 64;

    // The only action here is to show the Windows list, with or without a selection.
    // Neither the uninstall command from the registry nor a Shell item verb is invoked.
    internal static WindowsHandoffResult Open(InstalledAppUninstallRegistration registration)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return WindowsHandoffResult.Unavailable;
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return OpenOnSta(registration);

        // Shell automation and SHOpenFolderAndSelectItems require a COM-initialized STA.
        WindowsHandoffResult result = WindowsHandoffResult.Unavailable;
        var thread = new Thread(() => result = OpenOnSta(registration)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static WindowsHandoffResult OpenOnSta(InstalledAppUninstallRegistration registration)
    {
        try
        {
            using var shell = new WindowsHandoffShell(ProgramsAndFeatures);
            return OpenCore(registration,
                id => InstalledAppsCatalog.ReadUninstallRegistration(id, CancellationToken.None),
                name => InstalledAppsCatalog.ReadWindowsHandoffNameMatches(name, CancellationToken.None),
                shell.ReadRows,
                row =>
                {
                    if (!shell.TryOpenSelected(row)) return WindowsHandoffResult.Unavailable;
                    var view = shell.WaitForView(row.Pidl);
                    if (view.ExactSelection) return WindowsHandoffResult.Located;
                    return view.Window != 0 ? WindowsHandoffResult.ListOnly : WindowsHandoffResult.Unavailable;
                },
                shell.TryOpenList);
        }
        catch (Exception ex) when (WindowsHandoffShell.IsShellFailure(ex) ||
            ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return WindowsHandoffResult.Unavailable;
        }
    }

    internal static WindowsHandoffResult OpenCore(InstalledAppUninstallRegistration registration,
        Func<InstalledAppRegistrationId, InstalledAppUninstallRegistration?> readRegistration,
        Func<string, IReadOnlyList<InstalledAppRegistrationId>?> findRegistryMatches,
        Func<string, IReadOnlyList<WindowsHandoffRow>> readShellRows,
        Func<WindowsHandoffRow, WindowsHandoffResult> showSelected,
        Func<bool> showList)
    {
        if (ReadCurrent(out var alternatives) &&
            FindBoundRow(registration, alternatives, readShellRows(registration.Name), out var row) == RegisteredUninstallResult.Available &&
            StillBound(row!))
        {
            var result = showSelected(row!);
            if (result == WindowsHandoffResult.Located && !StillBound(row!))
                return WindowsHandoffResult.ListOnly;
            if (result != WindowsHandoffResult.Unavailable) return result;
        }
        return showList() ? WindowsHandoffResult.ListOnly : WindowsHandoffResult.Unavailable;

        bool ReadCurrent(out IReadOnlyList<InstalledAppUninstallRegistration> candidates)
        {
            candidates = [];
            return readRegistration(registration.Id) == registration &&
                ReadNameCompetitors(registration, findRegistryMatches(registration.Name), readRegistration,
                    out candidates) == RegisteredUninstallResult.Available;
        }
        bool StillBound(WindowsHandoffRow row) => ReadCurrent(out var candidates) &&
            CheckBoundMetadata(registration, candidates, row, candidates.Count != 0) == RegisteredUninstallResult.Available;
    }

    internal static RegisteredUninstallResult ReadNameCompetitors(InstalledAppUninstallRegistration registration,
        IReadOnlyList<InstalledAppRegistrationId>? matches,
        Func<InstalledAppRegistrationId, InstalledAppUninstallRegistration?> read,
        out IReadOnlyList<InstalledAppUninstallRegistration> competitors)
    {
        competitors = [];
        if (matches is null || matches.Count > MaxSameNameRows) return RegisteredUninstallResult.Unavailable;
        var seen = new List<InstalledAppRegistrationId>(matches.Count);
        bool includesSelected = false;
        var others = new List<InstalledAppUninstallRegistration>(matches.Count);
        var selected = IdentityOf(registration);
        foreach (var id in matches)
        {
            if (seen.Any(previous => SameRegistration(previous, id))) return RegisteredUninstallResult.Ambiguous;
            seen.Add(id);
            if (SameRegistration(id, registration.Id)) { includesSelected = true; continue; }
            var other = read(id);
            // Hidden or unreadable registrations are still possible matches. Do not use
            // normal inventory visibility or absent presentation properties to dismiss them.
            if (other is null || !SameRegistration(id, other.Id) || !SameName(other.Name, registration.Name) ||
                !selected.Conflicts(IdentityOf(other)))
                return RegisteredUninstallResult.Ambiguous;
            others.Add(other);
        }
        if (!includesSelected) return RegisteredUninstallResult.Changed;
        competitors = others;
        return RegisteredUninstallResult.Available;
    }

    internal static RegisteredUninstallResult FindBoundRow(InstalledAppUninstallRegistration registration,
        IReadOnlyList<InstalledAppUninstallRegistration> competitors, IReadOnlyList<WindowsHandoffRow> rows,
        out WindowsHandoffRow? result)
    {
        result = null;
        var named = rows.Where(row => SameName(row.Name, registration.Name)).Take(MaxSameNameRows + 1).ToArray();
        if (named.Length > MaxSameNameRows) return RegisteredUninstallResult.Unavailable;
        if (named.Length == 0) return RegisteredUninstallResult.Changed;
        var selected = IdentityOf(registration);
        bool isDuplicate = named.Length > 1 || competitors.Count != 0;
        var plausible = isDuplicate ? named.Where(row => !selected.Conflicts(IdentityOf(row))).Take(2).ToArray() : named;
        if (plausible.Length > 1) return RegisteredUninstallResult.Ambiguous;
        if (plausible.Length == 0) return RegisteredUninstallResult.Changed;
        var verification = CheckBoundMetadata(registration, competitors, plausible[0], isDuplicate);
        if (verification == RegisteredUninstallResult.Available) result = plausible[0];
        return verification;
    }

    internal static RegisteredUninstallResult CheckBoundMetadata(InstalledAppUninstallRegistration registration,
        IReadOnlyList<InstalledAppUninstallRegistration> competitors, WindowsHandoffRow row, bool isDuplicate)
    {
        if (!HasMatchingMetadata(registration, row)) return RegisteredUninstallResult.Changed;
        if (!isDuplicate) return RegisteredUninstallResult.Available;
        var selected = IdentityOf(registration);
        var shell = IdentityOf(row);
        // ARP does not expose a supported registry key or authoritative command field.
        // Require two independently populated matching fields. The actual Shell row
        // must still contradict every competing registration on a known field.
        // PIDL checks remain separate; presentation data never substitutes for them.
        return selected.Corroborates(shell) && competitors.All(other => shell.Conflicts(IdentityOf(other)))
            ? RegisteredUninstallResult.Available : RegisteredUninstallResult.Ambiguous;
    }

    private static bool SameRegistration(InstalledAppRegistrationId left, InstalledAppRegistrationId right) =>
        left.Source == right.Source && string.Equals(left.SubKey, right.SubKey, StringComparison.OrdinalIgnoreCase);

    internal static bool HasMatchingMetadata(InstalledAppUninstallRegistration registration, WindowsHandoffRow item) =>
        string.Equals(item.Name, registration.Name, StringComparison.Ordinal) &&
        CompatibleOptional(item.Publisher, registration.Publisher) &&
        CompatibleOptional(item.Version, registration.DisplayVersion) &&
        EqualLocation(item.InstallLocation, registration.InstallLocation);

    internal static bool SameName(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    // Missing ARP presentation fields are common. When both are present they
    // must agree; this does not replace exact unique selection in both inventories.
    private static bool CompatibleOptional(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right) ||
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool EqualLocation(string? left, string? right) =>
        (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right)) ||
        (!string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
            string.Equals(left.TrimEnd('\\'), right.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    private static MetadataIdentity IdentityOf(InstalledAppUninstallRegistration row) =>
        new(KnownText(row.Publisher), KnownText(row.DisplayVersion), KnownLocation(row.InstallLocation));
    private static MetadataIdentity IdentityOf(WindowsHandoffRow row) =>
        new(KnownText(row.Publisher), KnownText(row.Version), KnownLocation(row.InstallLocation));

    private static string? KnownLocation(string? value)
    {
        string? path = value?.TrimEnd('\\');
        return path is not null && InstalledAppsUninstallService.IsCanonicalDrivePath(path) ? path : null;
    }

    private static string? KnownText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return null;
        foreach (var rune in value.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return null;
        string text = value.Trim();
        return text.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("n/a", StringComparison.OrdinalIgnoreCase) || text is "未知" or "—" or "-" ? null : text;
    }

    private readonly record struct MetadataIdentity(string? Publisher, string? Version, string? InstallLocation)
    {
        internal bool Conflicts(MetadataIdentity other) => Different(Publisher, other.Publisher) ||
            Different(Version, other.Version) || Different(InstallLocation, other.InstallLocation);
        internal bool Corroborates(MetadataIdentity other)
        {
            bool publisher = Equal(Publisher, other.Publisher);
            bool version = Equal(Version, other.Version);
            return (publisher && version) || (Equal(InstallLocation, other.InstallLocation) && (publisher || version));
        }
        private static bool Different(string? left, string? right) => left is not null && right is not null && !Equal(left, right);
        private static bool Equal(string? left, string? right) => left is not null && right is not null &&
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
