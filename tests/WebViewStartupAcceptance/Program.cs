using System.Reflection;
using System.Text.Json;
using FolderLens;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        Assembly app = typeof(WebView2RecoveryForm).Assembly;
        foreach (string type in new[] { "MainForm", "ContentsForm", "InstalledAppsForm", "PilotClassicUninstallForm",
            "NetworkMonitorForm", "StartupAssistantForm", "TempPreviewForm", "TempRecoveryForm" })
            Check(app.GetType("FolderLens." + type) is null, "legacy product type still present: " + type);
        using var folder = new Fixture();
        CheckPackage(folder.Path);
        CheckProfile(folder.Path);
        CheckClipboardAndControls();
        CheckSettingsAbout(folder.Path);
        CheckSameVersionRecovery(folder.Path);
        Console.WriteLine("WebView startup acceptance: ordinary pinned package, typed asset/profile faults, safe diagnostic controls, same-version restore and legacy boundary all passed.");
        return 0;
    }

    private static void CheckSettingsAbout(string root)
    {
        string anchor = Directory.CreateDirectory(Path.Join(root, "settings-fixture")).FullName;
        string testId = Guid.NewGuid().ToString("N");
        string[] segments = [PreviewStorage.AppFolder, "test-profiles", testId];
        string directory = Path.Join(anchor, Path.Join(segments));
        var metadata = DesktopSettingsAbout.Read(segments);
        Check(metadata.Version == "4.2.7-preview.6" &&
            metadata.DataDirectory == @"%LOCALAPPDATA%\" + string.Join('\\', segments) &&
            !metadata.DataDirectory.Contains(anchor, StringComparison.OrdinalIgnoreCase),
            "About exposes the shipped version and symbolic data directory, never the local account path");
        Check(!Directory.Exists(directory), "About metadata does not create a directory");

        foreach (string value in new[] { "[]", "null", """{"path":"C:/"}""", """{"uri":"ms-settings:appsfeatures"}""",
            """{"unused":0,"unused":1}""" })
        {
            using var invalid = JsonDocument.Parse(value);
            try { DesktopSettingsAbout.ValidateArguments(invalid.RootElement); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("About accepted non-empty settings arguments");
        }
        using (var empty = JsonDocument.Parse("{}")) DesktopSettingsAbout.ValidateArguments(empty.RootElement);

        Action<ContentsFolder[], CancellationToken> unexpected = (_, _) => throw new InvalidOperationException("Unexpected Explorer launch");
        Reject(WebViewFailure.ProfileUnwritable, () => DesktopSettingsAbout.OpenDirectory(anchor, segments, default, unexpected));
        Check(!Directory.Exists(directory), "Open Data does not create a missing directory");
        Directory.CreateDirectory(directory);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        bool cancelled = false;
        try { DesktopSettingsAbout.OpenDirectory(anchor, segments, stop.Token, unexpected); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancelled About action does not open Explorer");
        int launched = 0;
        DesktopSettingsAbout.OpenDirectory(anchor, segments, default, (route, stopToken) =>
        {
            using var actual = LocalDirectory.OpenPath(directory, list: false, stopToken, out _);
            Check(route.Length == 1 && route[0].Path == directory && actual is not null &&
                LocalDirectory.GetIdentity(actual) == route[0].Identity,
                "the active fixture's own profile is passed with its real identity");
            try { Directory.Move(directory, directory + "-changed"); throw new InvalidOperationException("settings target was not pinned"); }
            catch (IOException) { }
            launched++;
        });
        Check(launched == 1, "opens once via the verified folder-only receiver");

        string redirect = Directory.CreateDirectory(Path.Join(root, "redirect-fixture")).FullName;
        string sentinel = Path.Join(redirect, "untouched.txt");
        File.WriteAllText(sentinel, "untouched");
        Directory.Delete(directory);
        using (var cmd = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"""/d /c mklink /J "{directory}" "{redirect}" """) { UseShellExecute = false, CreateNoWindow = true }))
        {
            cmd!.WaitForExit();
            Check(cmd.ExitCode == 0, "created isolated test junction");
        }
        try
        {
            Reject(WebViewFailure.ProfileUnwritable, () => DesktopSettingsAbout.OpenDirectory(anchor, segments, default, unexpected));
            Check(File.ReadAllText(sentinel) == "untouched", "no access through the linked settings folder");
        }
        finally { Directory.Delete(directory, recursive: false); }
        Console.WriteLine("PASS About schema, symbolic profile, fixed pinned open, cancellation and junction refusal.");
    }

    private static void CheckPackage(string root)
    {
        string package = Directory.CreateDirectory(Path.Join(root, "payload")).FullName;
        Reject(WebViewFailure.AssetsIncomplete, () => WebViewPathPins.Assets(package).Dispose());
        string wwwroot = Directory.CreateDirectory(Path.Join(package, "wwwroot")).FullName;
        string assets = Directory.CreateDirectory(Path.Join(wwwroot, "assets")).FullName;
        string entry = Path.Join(wwwroot, "desktop.html");
        File.WriteAllText(entry, "<script src=\"./assets/desktop-fixture.js\"></script><link href=\"./assets/desktop-fixture.css\">");
        string script = Path.Join(assets, "desktop-fixture.js");
        string css = Path.Join(assets, "desktop-fixture.css");
        File.WriteAllText(css, ":root{}");
        Reject(WebViewFailure.AssetsIncomplete, () => WebViewPathPins.Assets(package).Dispose());
        File.WriteAllText(script, "");
        Reject(WebViewFailure.AssetsIncomplete, () => WebViewPathPins.Assets(package).Dispose());
        File.WriteAllText(script, "const ok = true;");
        using (var lease = WebViewPathPins.Assets(package))
        {
            Check(lease.Path == wwwroot, "verified wwwroot mapped");
            try { File.Move(script, Path.Join(assets, "changed.js")); throw new InvalidOperationException("asset name was not pinned"); }
            catch (IOException) { }
            try { Directory.Move(wwwroot, Path.Join(package, "swapped")); throw new InvalidOperationException("asset root name was not pinned"); }
            catch (IOException) { }
        }
        File.Move(script, Path.Join(assets, "changed.js"));
        Reject(WebViewFailure.AssetsIncomplete, () => WebViewPathPins.Assets(package).Dispose());
    }

    private static void CheckProfile(string root)
    {
        string local = Directory.CreateDirectory(Path.Join(root, "profile-fixture")).FullName;
        const string part = "pinned-profile";
        string profile = Path.Join(local, part);
        Reject(WebViewFailure.ProfileUnwritable, () => WebViewPathPins.Profile(local, [part], webView: false).Dispose());
        Check(!Directory.Exists(profile), "read-only Open Data does not create a profile");
        Directory.CreateDirectory(profile);
        string webview = Path.Join(profile, "webview");
        File.WriteAllText(webview, "ordinary file boundary");
        Reject(WebViewFailure.ProfileUnwritable, () => WebViewPathPins.Profile(local, [part], webView: true).Dispose());
        Check(File.ReadAllText(webview) == "ordinary file boundary", "unwritable directory blocker left unchanged");
        File.Delete(webview);
        using (var pin = WebViewPathPins.Profile(local, [part], webView: true))
        {
            Check(pin.Path == webview && pin.Identity.HasValue, "writable profile pinned");
            Check(!Directory.EnumerateFileSystemEntries(webview).Any(), "delete-on-close write probe left no data");
            try { Directory.Move(profile, Path.Join(local, "swapped")); throw new InvalidOperationException("profile ancestor was not pinned"); }
            catch (IOException) { }
        }
    }

    private static void CheckClipboardAndControls()
    {
        foreach (var failure in Enum.GetValues<WebViewFailure>())
        {
            var diagnostic = new WebViewDiagnostic(failure, unchecked((int)0x80070005));
            string text = diagnostic.ClipboardText;
            Check(text.Contains(diagnostic.Code, StringComparison.Ordinal) && text.Contains("0x80070005", StringComparison.Ordinal) &&
                !text.Contains(":\\", StringComparison.Ordinal) && !text.Contains("://", StringComparison.Ordinal),
                "clipboard text is fixed fields, no path or URL");
            using var form = new WebView2RecoveryForm(diagnostic, () => throw new InvalidOperationException("not invoked"), null);
            var controls = form.Controls[0].Controls.OfType<Button>().ToArray();
            Check(controls.Length == 5 && controls.Select(c => c.TabIndex).SequenceEqual(Enumerable.Range(0, 5)) &&
                controls.All(c => !string.IsNullOrWhiteSpace(c.AccessibleName)) &&
                controls.Single(c => c.Name == "RecoveryRestore").Enabled == false,
                "native recovery tab order, accessibility, fixture restore read disabled");
        }
        Check(Uri.TryCreate(WindowsTools.WebViewDownload, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.Host == "developer.microsoft.com" &&
            uri.AbsolutePath.Contains("/microsoft-edge/webview2/", StringComparison.Ordinal),
            "WebView help target is fixed Microsoft HTTPS");
    }

    private static void CheckSameVersionRecovery(string root)
    {
        string local = Directory.CreateDirectory(Path.Join(root, "restore-fixture")).FullName;
        string temp = Directory.CreateDirectory(Path.Join(local, "Temp")).FullName;
        string sentinel = Path.Join(Directory.CreateDirectory(Path.Join(local, "FolderLens-Desktop-Pilot6-P2-01", "Recovery-v1")).FullName,
            "previous-generation-sentinel");
        File.WriteAllText(sentinel, "previous generation untouched");
        var preview = new TempPreviewService(local, temp);
        var recovery = new TempRecoveryService(preview);
        const string name = "old-cache.tmp";
        string source = Path.Join(temp, name);
        File.WriteAllText(source, "staged payload");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-9));
        Check(recovery.Stage(preview.Scan(default).Items.Single(x => x.Name == name)).Success, "same-version fixture staged");
        var item = recovery.List().Items.Single();
        Check(!File.Exists(source), "source absent before restore");
        File.WriteAllText(source, "new same-name file");
        Check(!recovery.Restore(item).Success && File.ReadAllText(source) == "new same-name file", "restore does not overwrite");
        File.Delete(source);
        Check(recovery.Restore(item).Success && File.ReadAllText(source) == "staged payload" &&
            File.ReadAllText(sentinel) == "previous generation untouched", "same-version restore and separate previous generation");
    }

    private static void Reject(WebViewFailure expected, Action action)
    {
        try { action(); }
        catch (WebViewStartupException ex) when (ex.Diagnostic.Failure == expected) { return; }
        throw new InvalidOperationException("Expected startup failure: " + expected);
    }

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Prefix = "FolderLens-WebViewStartup-";
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory(Prefix);
        internal string Path => _directory.FullName;
        public void Dispose()
        {
            if (!_directory.Name.StartsWith(Prefix, StringComparison.Ordinal) ||
                !string.Equals(_directory.Parent?.FullName, System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetTempPath()),
                    StringComparison.OrdinalIgnoreCase) ||
                (_directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected fixture directory.");
            _directory.Delete(recursive: true);
        }
    }
}
