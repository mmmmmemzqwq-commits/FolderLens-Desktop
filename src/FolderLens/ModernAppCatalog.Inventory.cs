namespace FolderLens;

internal static partial class ModernAppCatalog
{
    internal static InstalledInventory Read(CancellationToken token) => Project(ReadNative(token), token);

    internal static InstalledInventory Project(PackageRead source, CancellationToken token)
    {
        var items = new List<InstalledApp>();
        foreach (var package in TrustedPackages(source, token))
        {
            items.Add(new(Label(package.DisplayName, package.Name)!, Label(package.PublisherDisplayName, Label(package.Publisher, "未知"))!,
                null, SourceLabel)
            {
                DisplayVersion = Label(package.Version),
                InstallDate = package.Installed,
                ModernRegistration = new(package.Family, package.FullName,
                    InstalledAppPinnedFile.LocalPath(package.InstallLocation))
            });
        }
        return new(items, source.Note is { } note ? [$"{SourceLabel}：{note}"] : []);
    }
}
