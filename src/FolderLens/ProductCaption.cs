using System.Reflection;

namespace FolderLens;

internal static class ProductCaption
{
    internal static string InformationalVersion { get; } = typeof(ProductCaption).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal static string VersionedName { get; } = "FolderLens " + typeof(ProductCaption).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "FolderLensDisplayVersion").Value;
    internal static string ReleaseVersion { get; } = typeof(ProductCaption).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "FolderLensReleaseVersion").Value!;
}
