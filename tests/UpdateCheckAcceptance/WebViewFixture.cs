using FolderLens;

internal static partial class Program
{
    private static int RunWebView(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var profile)) return 2;
        var host = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (host.Name != "host" || host.Parent is not { } root || root.Name != id ||
            root.Parent?.Name != "update-fixtures" || File.ReadAllText(Path.Join(root.FullName, "qa.marker")) != id) return 3;

        object journal = new();
        void Log(string line)
        {
            lock (journal) File.AppendAllText(Path.Join(root.FullName, "events.txt"), line + "\n");
        }
        Log("profile:" + PreviewStorage.AppFolder);
        int RunLocalForm()
        {
            using var cert = CreateCertificate();
            var server = new TlsEndpoint(cert, headers => Log("request:" + headers[0]));
            try
            {
                server.Reply(Json(Current, "same version: not displayed"));
                server.Reply(Json("4.2.7", Notes));
                server.Responses.Enqueue(async (stream, stop) =>
                {
                    try { _ = await stream.ReadAsync(new byte[1], stop); } catch (IOException) { }
                    if (!stop.IsCancellationRequested) Log("request:cancelled");
                });
                server.ReplyRaw(Join("HTTP/1.1 302 Found\r\nLocation: " + new Uri(server.Manifest, "must-not-follow") +
                    "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []));
                using var service = ReleaseUpdateService.ForLoopbackFixture(Current, server.Manifest, cert,
                    uri => Log("open:" + uri.AbsoluteUri));
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using var form = new DesktopHostForm(profile, fixtureUpdates: service);
                using var close = new System.Windows.Forms.Timer { Interval = 100 };
                close.Tick += (_, _) =>
                {
                    if (File.Exists(Path.Join(root.FullName, "close"))) { close.Stop(); form.Close(); }
                };
                close.Start();
                Application.Run(form);
                return 0;
            }
            finally { server.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        return RunLocalForm();
    }
}
