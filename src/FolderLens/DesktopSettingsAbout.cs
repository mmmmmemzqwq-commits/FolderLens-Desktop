using System.Text.Json;

namespace FolderLens;

internal sealed record DesktopAboutInfo(string Version, string DataDirectory);

internal static class DesktopSettingsAbout
{
    internal const string Get = "settings.about.get", Open = "settings.about.openDataDirectory";
    internal static bool IsOperation(string op) => op is Get or Open;

    internal static void ValidateArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any())
            throw new ArgumentException("设置参数有误。");
    }

    internal static DesktopAboutInfo Read(string[] segments) =>
        new(ProductCaption.ReleaseVersion, @"%LOCALAPPDATA%\" + string.Join('\\', segments));

    internal static void OpenDirectory(string anchor, string[] segments, CancellationToken stop,
        Action<ContentsFolder[], CancellationToken>? launcher = null)
    {
        stop.ThrowIfCancellationRequested();
        using var profile = WebViewPathPins.Profile(anchor, segments, webView: false);
        if (profile.Identity is not { } identity) throw new IOException("无法核验本机数据目录。");
        stop.ThrowIfCancellationRequested();
        (launcher ?? Explorer.OpenCurrentFolder)([new(profile.Path, identity)], stop);
    }
}
