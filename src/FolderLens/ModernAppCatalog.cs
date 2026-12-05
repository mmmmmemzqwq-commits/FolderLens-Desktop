using System.Xml;
using System.Xml.Linq;

namespace FolderLens;

internal sealed record ModernAppRegistration(string PackageFamilyName, string PackageFullName, string? InstallLocation);
internal sealed record ModernStartupTask(string PackageFamilyName, string PackageName, string TaskId, string DisplayName,
    string? Publisher, string? ProgramPath, bool? ManifestEnabled);
internal sealed record ModernStartupInventory(IReadOnlyList<ModernStartupTask> Items, IReadOnlyList<string> Notes);

internal static partial class ModernAppCatalog
{
    internal const string SourceLabel = "Microsoft Store / MSIX";
    private const int ManifestLimit = 256 * 1024;
    private const string Foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private const string ManifestNamespace = "http://schemas.microsoft.com/appx/manifest/";
    internal sealed record PackageObservation(string Name, string Family, string FullName, string? DisplayName,
        string? PublisherDisplayName, string? Publisher, string Version, string? InstallLocation, DateOnly? Installed);
    internal sealed record PackageRead(IReadOnlyList<PackageObservation> Items, string? Note);

    private static IEnumerable<PackageObservation> TrustedPackages(PackageRead source, CancellationToken token)
    {
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in source.Items.Take(2048))
        {
            token.ThrowIfCancellationRequested();
            if (!IdentityText(package.Name) || !IdentityText(package.Family) || !IdentityText(package.FullName) ||
                IsKnownProtectedFamily(package.Family) ||
                !package.Family.StartsWith(package.Name + "_", StringComparison.OrdinalIgnoreCase) ||
                !package.FullName.StartsWith(package.Name + "_", StringComparison.OrdinalIgnoreCase) ||
                !families.Add(package.Family)) continue;
            yield return package;
        }
    }

    internal static ModernStartupInventory ReadStartupTasks(CancellationToken token)
    {
        PackageRead source = ReadNative(token);
        var items = new List<ModernStartupTask>();
        var notes = new List<string>();
        int unread = 0;
        if (source.Note is { } note) notes.Add($"{SourceLabel}：{note}");
        foreach (var package in TrustedPackages(source, token))
        {
            string? root = InstalledAppPinnedFile.LocalPath(package.InstallLocation);
            if (root is null) { unread++; continue; }
            byte[]? bytes = InstalledAppPinnedFile.Read(Path.Join(root, "AppxManifest.xml"), ManifestLimit, token);
            if (bytes is null) { unread++; continue; }
            using var stream = new MemoryStream(bytes, writable: false);
            var tasks = ManifestTasks(package, stream, relative =>
            {
                if (!ValidRelativeExecutable(relative)) return null;
                string path = Path.Join(root, relative.Replace('/', '\\'));
                using var image = InstalledAppPinnedFile.Open(path, token, readData: false);
                return image is null ? null : path;
            });
            if (tasks is null) { unread++; continue; }
            items.AddRange(tasks.Take(Math.Max(0, 2048 - items.Count)));
            if (items.Count == 2048) { notes.Add("现代启动项已达到显示上限。"); break; }
        }
        if (unread > 0) notes.Add($"有 {unread} 个应用的清单未能安全读取。");
        return new(items, notes);
    }

    internal static IReadOnlyList<ModernStartupTask>? ManifestTasks(PackageObservation package, Stream stream,
        Func<string, string?> verifiedExecutable)
    {
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = ManifestLimit, MaxCharactersFromEntities = 0,
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name != XName.Get("Package", Foundation)) return null;
            XNamespace ns = Foundation;
            if (!string.Equals((string?)root.Element(ns + "Identity")?.Attribute("Name"), package.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            if (package.Publisher is { } publisher &&
                !string.Equals((string?)root.Element(ns + "Identity")?.Attribute("Publisher"), publisher, StringComparison.OrdinalIgnoreCase))
                return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tasks = new List<ModernStartupTask>();
            foreach (var app in root.Element(ns + "Applications")?.Elements(ns + "Application") ?? [])
            foreach (var extension in app.Element(ns + "Extensions")?.Elements() ?? [])
            {
                if (extension.Name.LocalName != "Extension" ||
                    !StartupNamespace(extension.Name.NamespaceName) ||
                    (string?)extension.Attribute("Category") != "windows.startupTask") continue;
                foreach (var task in extension.Elements().Where(node => node.Name.LocalName == "StartupTask" && StartupNamespace(node.Name.NamespaceName)))
                {
                    string? id = (string?)task.Attribute("TaskId");
                    if (id is null || !IdentityText(id) || !seen.Add(id)) continue;
                    string? executable = (string?)extension.Attribute("Executable") ?? (string?)app.Attribute("Executable");
                    string? path = executable is not null && ValidRelativeExecutable(executable) ? verifiedExecutable(executable) : null;
                    string? label = (string?)task.Attribute("DisplayName");
                    if (label?.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) == true) label = null;
                    bool? manifestEnabled = (string?)task.Attribute("Enabled") switch
                    { "true" or "1" => true, "false" or "0" => false, _ => null };
                    tasks.Add(new(package.Family, package.Name, id, Label(label, Label(package.DisplayName, package.Name))!,
                        Label(package.PublisherDisplayName, Label(package.Publisher)), path, manifestEnabled));
                    if (tasks.Count == 64) return tasks;
                }
            }
            return tasks;
        }
        catch (XmlException) { return null; }
    }

    private static bool StartupNamespace(string value) => value.StartsWith(ManifestNamespace + "uap/windows10/", StringComparison.Ordinal) ||
        value == ManifestNamespace + "desktop/windows10" || value.StartsWith(ManifestNamespace + "desktop/windows10/", StringComparison.Ordinal);

    internal static bool ValidRelativeExecutable(string value) => value.Length <= 512 && value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        !value.AsSpan().ContainsAny(":<>|\"?*\0%") && value.Split('\\', '/').All(component =>
            component is { Length: > 0 } && component is not ("." or "..") &&
            component[^1] is not ('.' or ' ') && !component.Any(char.IsControl));

    private static bool IdentityText(string value) => value.Length is > 0 and <= 255 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    internal static string? Label(string? text, string? fallback = null)
    {
        if (text is null) return fallback;
        string value = string.Concat(text.Trim().Where(c => !char.IsControl(c) &&
            c is not (>= '\u202a' and <= '\u202e') && c is not (>= '\u2066' and <= '\u2069')));
        return value.Length == 0 ? fallback : value.Length <= 256 ? value : value[..256];
    }
}
