using System.Text.Json;
using FolderLens;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is < 1 or > 2 || !Guid.TryParseExact(args[0], "N", out var id) ||
            id.ToString("N") != args[0] || (args.Length == 2 && args[1] != "--native-canary"))
            return 2;
        var stage = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (stage.Name != "host" || stage.Parent is not { } folder || folder.Name != id.ToString("N") ||
            folder.Parent?.Name != "file-fixtures" || !File.Exists(Path.Join(folder.FullName, "qa.marker")) ||
            File.ReadAllText(Path.Join(folder.FullName, "qa.marker")) != args[0])
            return 3;
        try
        {
            var fixture = new Fixture(id, folder.FullName);
            if (args.Length == 2)
            {
                fixture.RunNativeCanary().GetAwaiter().GetResult();
                return 0;
            }
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var host = new DesktopHostForm(id, new NoUninstall(), () => throw new InvalidOperationException("QA scope"),
                fileServices: fixture.Services);
            WebView2? ownedView = null;
            host.ControlAdded += (_, e) =>
            {
                if (e.Control is WebView2 view)
                    view.CoreWebView2InitializationCompleted += (_, result) =>
                    {
                        if (!result.IsSuccess) return;
                        host.ClientSize = new(900, 600);
                        view.ZoomFactor = 1.5;
                        ownedView = view;
                        fixture.Log("native-view", new { host.ClientSize.Width, host.ClientSize.Height, view.ZoomFactor, host.DeviceDpi });
                    };
            };
            using var stop = new System.Windows.Forms.Timer { Interval = 100 };
            var handledCaptures = new HashSet<string>(StringComparer.Ordinal);
            bool capturing = false;
            stop.Tick += async (_, _) =>
            {
                if (capturing) return;
                string close = Path.Join(folder.FullName, "qa-close.marker");
                if (File.Exists(close) && File.ReadAllText(close) == id.ToString("N"))
                {
                    stop.Stop();
                    host.Close();
                    return;
                }
                if (ownedView?.CoreWebView2 is not { Source: "https://folderlens.example/desktop.html" } core) return;
                foreach (string name in new[] { "01-recycle-cancel-focus", "02-cross-volume-confirm", "03-verified-recycle", "failure" })
                {
                    string request = Path.Join(folder.FullName, "qa-capture-" + name + ".request");
                    if (handledCaptures.Contains(name) || !File.Exists(request) || File.ReadAllText(request) != id.ToString("N"))
                        continue;
                    handledCaptures.Add(name);
                    capturing = true;
                    string target = Path.Join(folder.FullName, "qa-capture-" + name + ".png");
                    try
                    {
                        using (var stream = new FileStream(target + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                        File.Move(target + ".tmp", target);
                        fixture.Log("native-capture", new { name, width = ownedView.ClientSize.Width,
                            height = ownedView.ClientSize.Height, ownedView.ZoomFactor, host.DeviceDpi });
                    }
                    catch (Exception error)
                    {
                        File.WriteAllText(target + ".error", error.ToString());
                    }
                    finally { capturing = false; }
                    break;
                }
            };
            stop.Start();
            Application.Run(host);
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Join(folder.FullName, "qa-error.txt"), error.ToString());
            return 4;
        }
    }

    private sealed class Fixture
    {
        private readonly object _gate = new();
        private readonly string _id;
        private readonly string _root;
        private readonly string _source;
        private readonly string _same;
        private readonly string _cross;
        internal DiskFileServices Services { get; }

        internal Fixture(Guid id, string root)
        {
            _id = id.ToString("N");
            _root = root;
            string c = Path.Join(Path.GetTempPath(), "FolderLens-Pilot4-QA-" + _id);
            string h = Path.Join(@"H:\", "FolderLens-Pilot4-QA-" + _id);
            _source = Path.Join(c, "source");
            _same = Path.Join(c, "same-destination");
            _cross = Path.Join(h, "cross-destination");
            if (!string.Equals(Path.GetPathRoot(c), @"C:\", StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(_same) || !Directory.Exists(_cross) || !Directory.Exists(_source))
                throw new InvalidOperationException("QA must use this run's C: and H: directories only.");
            var system = DiskFileServices.System;
            Services = system with
            {
                Clipboard = new FixtureClipboard(this),
                CopyPath = path => { RequirePath(path); Log("fake-copy-path", new { path }); },
                OpenExplorer = (route, selection, _) =>
                {
                    foreach (var part in route) RequireFolder(part.Path);
                    if (selection is not null) RequirePath(selection.FullPath);
                    Log("fake-explorer", new { folder = route[^1].Path, selection = selection?.FullPath });
                },
                Recycle = (route, item, owner, token) =>
                {
                    RequirePath(item.FullPath);
                    if (!string.Equals(item.FullPath, Sample(_source, "recycle"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Only this run's recycle sample may be sent to the shell.");
                    var result = system.Recycle(route, item, owner, token);
                    Log("windows-recycle", new { original = item.FullPath, fileId = item.Identity, result.Succeeded, result.Skipped, result.Message });
                    return result;
                }
            };
        }

        internal void Log(string kind, object payload)
        {
            lock (_gate)
                File.AppendAllText(Path.Join(_root, "events.jsonl"),
                    JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, kind, payload }, JsonSerializerOptions.Web) + "\n");
        }

        private string Sample(string parent, string suffix) => Path.Join(parent, "P4-QA-" + _id + "-" + suffix + ".txt");
        private void RequireFolder(string path)
        {
            if (new[] { _source, _same, _cross }.All(folder => !string.Equals(folder, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Folder is outside this fixture ID.");
        }

        private void RequirePath(string path)
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            RequireFolder(dir);
            if (new[] { "same", "cross", "recycle" }.All(kind => !string.Equals(Sample(dir, kind), path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("File is outside this fixture ID.");
        }

        internal async Task RunNativeCanary()
        {
            using var disk = new DesktopDiskSession(Path.Join(_root, "baseline.bin"), Services);
            var token = CancellationToken.None;
            async Task<JsonElement> Command(string op, object args) => JsonSerializer.SerializeToElement(
                op.StartsWith("files.", StringComparison.Ordinal)
                ? await disk.ExecuteFilesAsync(op, JsonSerializer.SerializeToElement(args), 0, token)
                : await disk.ExecuteAsync(op, JsonSerializer.SerializeToElement(args), _ => { }, token),
                JsonSerializerOptions.Web);
            static string Text(JsonElement source, string key) => source.GetProperty(key).GetString()!;
            static string Row(JsonElement view, string path) => Text(view.GetProperty("rows").EnumerateArray()
                .Single(x => Text(x, "fullPath") == path), "id");
            static void Require(bool seen, string message)
            { if (!seen) throw new InvalidOperationException(message); }
            string recycle = Sample(_source, "recycle"), cross = Sample(_source, "cross"),
                target = Sample(_cross, "cross");
            var scan = await Command("disk.scan", new { path = _source });
            string scanId = Text(scan, "scanId");
            var offer = await Command("files.recycle", new { scanId, id = Row(scan, recycle) });
            await Command("files.cancel", new { scanId, token = Text(offer, "token") });
            Require(File.Exists(recycle), "Cancel unexpectedly touched native shell source.");
            offer = await Command("files.recycle", new { scanId, id = Row(scan, recycle) });
            var recycled = await Command("files.commit", new { scanId, token = Text(offer, "token") });
            Require(Text(recycled, "state") == "done" && !File.Exists(recycle), "Native recycle unavailable: " + recycled);
            scan = recycled.GetProperty("page");
            scanId = Text(scan, "scanId");
            byte[] original = File.ReadAllBytes(cross);
            await Command("files.cut", new { scanId, id = Row(scan, cross) });
            scan = await Command("disk.scan", new { path = _cross });
            scanId = Text(scan, "scanId");
            offer = await Command("files.paste", new { scanId });
            Require(Text(offer, "kind") == "crossVolumeMove", "Expected a verified cross-volume move.");
            var moved = await Command("files.commit", new { scanId, token = Text(offer, "token") });
            Require(Text(moved, "state") == "done" && !File.Exists(cross) && File.ReadAllBytes(target).SequenceEqual(original),
                "Native cross-volume / recycle unavailable: " + moved);
            Log("native-canary-complete", new { ordinaryOriginal = recycle, crossOriginal = cross, target,
                receipt = Text(moved, "message"), bytes = original.Length });
        }

        private sealed class FixtureClipboard(Fixture owner) : IBrowserClipboard
        {
            private BrowserClipboardSnapshot _snapshot = new(0, false, []);
            public bool HasFiles() => _snapshot.Items.Count != 0;
            public BrowserClipboardSnapshot Read() => _snapshot;
            public void Put(BrowserFileItem item, bool move)
            {
                owner.RequirePath(item.FullPath);
                if (!string.Equals(Path.GetDirectoryName(item.FullPath), owner._source, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.FullPath, owner.Sample(owner._source, "recycle"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Only the two dedicated clipboard samples may be copied or moved.");
                _snapshot = new(_snapshot.Sequence + 1, move, Array.AsReadOnly(new[] { item }));
                owner.Log("fake-clipboard-put", new { move, source = item.FullPath, fileId = item.Identity });
            }
            public void FinishMove(BrowserClipboardSnapshot snapshot)
            {
                if (!ReferenceEquals(snapshot.Items[0], _snapshot.Items[0]) || snapshot.Sequence != _snapshot.Sequence)
                    throw new InvalidOperationException("Unexpected fixture clipboard request.");
                _snapshot = new(_snapshot.Sequence + 1, false, []);
                owner.Log("fake-clipboard-finish", new { original = snapshot.Items[0].FullPath });
            }
        }
    }

    private sealed class NoUninstall : IPilotUninstallBackend
    {
        public InstalledInventory List(CancellationToken _) => new([], []);
        public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration _, CancellationToken ct) => throw new InvalidOperationException("QA scope");
        public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration _, PilotUninstallDecision __,
            CancellationToken ct, nint handle) => throw new InvalidOperationException("QA scope");
        public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration _, CancellationToken ct) => throw new InvalidOperationException("QA scope");
    }
}
