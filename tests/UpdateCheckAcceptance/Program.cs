using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FolderLens;

internal static partial class Program
{
    private const string Current = "4.2.7-preview.6";
    private const string Notes = "<img src='https://notes.invalid/image'> **普通文本**\n第二行";

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--webview", var id]) return RunWebView(id);
            if (args.Length != 0) throw new ArgumentException("Unexpected update test arguments.");
            TestNative().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task TestNative()
    {
        TestVersionsAndSource();
        using var cert = CreateCertificate();
        await using var server = new TlsEndpoint(cert);
        var opened = new List<Uri>();
        using var service = ReleaseUpdateService.ForLoopbackFixture(Current, server.Manifest, cert, opened.Add);
        Require(server.Requests.Count == 0 && opened.Count == 0, "construction must not connect or open");
        using (var disabled = ReleaseUpdateService.ForBuild(Current, null, "https://releases.example.org/folderlens"))
        {
            Require(await disabled.CheckAsync(default) == new ReleaseUpdateResult("unconfigured", Current, null, null, false),
                "absence of a build-pinned manifest is an explicit no-network state");
            RejectOpen(disabled);
        }
        using (var disabled = ReleaseUpdateService.ForBuild(Current, "https://updates.example.org/manifest.json", null))
        {
            Require((await disabled.CheckAsync(default)).State == "unconfigured", "both build settings are required");
            RejectOpen(disabled);
        }

        server.Reply(Json("4.2.7-preview.6+different-build", "same semantic precedence"));
        var current = await service.CheckAsync(default);
        Require(current == new ReleaseUpdateResult("current", Current, "4.2.7-preview.6+different-build", null, false),
            "build metadata does not affect update precedence");
        server.Reply(Json("4.2.7-preview.5", ""));
        Require((await service.CheckAsync(default)).State == "current", "older prerelease is not an update");
        server.Reply(Json("4.2.7", Notes));
        Require(await service.CheckAsync(default) == new ReleaseUpdateResult("available", Current, "4.2.7", Notes, true),
            "stable release supersedes preview and preserves bounded plain text");
        Require(opened.Count == 0, "checking never opens a page");
        service.OpenReleasePage();
        Require(opened.SequenceEqual(new[] { new Uri(server.Manifest, "release") }), "separate native open uses only pinned release URI");
        Require(server.Requests.Count == 3, "three explicit clicks perform exactly three GETs; open is separately handed off");

        await Reject(service, server, Join("HTTP/1.1 302 Found\r\nLocation: " + new Uri(server.Manifest, "must-not-follow") +
            "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []), "未返回有效");
        await Reject(service, server, Join("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"fixture\"\r\n" +
            "Content-Length: 0\r\nConnection: close\r\n\r\n", []), "未返回有效");
        await Reject(service, server, Http(Json("4.2.8", "not valid for this MIME"), "text/html"), "未返回有效");
        await Reject(service, server, Http(Json("4.2.8", ""), "application/json; charset=iso-8859-1"), "未返回有效");
        await Reject(service, server, Join("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
            "Content-Encoding: gzip\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []), "未返回有效");
        await Reject(service, server, Join("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 32769\r\n" +
            "Connection: close\r\n\r\n", []), "超过 32 KiB");
        var large = Enumerable.Repeat((byte)' ', ReleaseUpdateService.MaxManifestBytes + 1).ToArray();
        await Reject(service, server, Join("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n8001\r\n", large, "\r\n0\r\n\r\n"), "超过 32 KiB");
        var padded = Json("4.2.8", "").Concat(Enumerable.Repeat((byte)' ', ReleaseUpdateService.MaxManifestBytes)).Take(32768).ToArray();
        server.Reply(padded);
        Require((await service.CheckAsync(default)).State == "available", "exactly 32 KiB is permitted");

        foreach (var invalid in new[]
        {
            """{"version":"4.2.8","notes":"","url":"https://redirect.invalid/"}""",
            """{"version":"4.2.8","version":"8.0.0","notes":""}""",
            """{"version":"4.2.8","notes":"a","notes":"b"}""",
            """{"version":"4.2.8","notes":null}""",
            """{"version":"4.2.8","notes":"\u0000"}""",
            """{"version":"4.2.8","notes":"\ud800"}""",
            """{"Version":"4.2.8","notes":""}""",
            """{"version":"4.02.8","notes":""}""",
            """{"version":"4.2.8-preview.01","notes":""}""",
            """{"version":"4.2.8","notes":{"html":"x"}}""",
            """{"version":"4.2.8"}""",
            """{"version":"4.2.8","notes":"trailing",}""",
            "{not-json"
        }) await Reject(service, server, Http(Encoding.UTF8.GetBytes(invalid)), "格式不正确");
        await Reject(service, server, Http(Json("4.2.8", new string('雪', 4097))), "格式不正确");
        await Reject(service, server, Http(Join("{\"version\":\"4.2.8\",\"notes\":\"", [0xff], "\"}")), "格式不正确");

        using (var cancelled = new CancellationTokenSource())
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Responses.Enqueue(async (_, ct) => { gate.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
            var pending = service.CheckAsync(cancelled.Token);
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancelled.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("Expected owner cancellation."); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
        int beforeUntrusted = server.Requests.Count;
        using (var differentCertificate = CreateCertificate())
        using (var wrongPin = ReleaseUpdateService.ForLoopbackFixture(Current, server.Manifest, differentCertificate, opened.Add))
        {
            try { await wrongPin.CheckAsync(default); throw new Exception("Expected TLS pin mismatch."); }
            catch (InvalidOperationException error) when (error.Message.Contains("无法读取更新服务", StringComparison.Ordinal)) { }
        }
        Require(server.Requests.Count == beforeUntrusted, "untrusted TLS hits no HTTP request");
        foreach (var headers in server.Requests)
        {
            Require(headers[0] == "GET /manifest HTTP/1.1", "exact GET only; redirects and installer paths were not requested");
            Require(headers.Skip(1).Select(line => line.Split(':', 2)[0]).All(name =>
                name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept", StringComparison.OrdinalIgnoreCase)),
                "no credentials, cookies, machine metadata, query data or personalization headers");
        }
        Console.WriteLine($"PASS update TLS: {server.Requests.Count} isolated GETs; no redirects, auth, cookies, installs or raw URL; size/strict schema/SemVer/cancellation verified");
    }

    private static void TestVersionsAndSource()
    {
        string[] sorted = ["1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
            "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "2.0.0", "11111111111111111111111111.0.0"];
        for (int i = 1; i < sorted.Length; i++)
            Require(ReleaseSemanticVersion.Parse(sorted[i-1])!.CompareTo(ReleaseSemanticVersion.Parse(sorted[i])) < 0, "SemVer ordering");
        foreach (string invalid in new[] { "1", "1.0", "1.00.0", "1.0.0-", "1.0.0+?", "v1.0.0", "1.0.0-01", "1.0.0\n" })
            Require(ReleaseSemanticVersion.Parse(invalid) is null, "invalid SemVer");
        foreach (string invalid in new[] { "http://releases.example.org/", "https://name@releases.example.org/",
            "https://releases.example.org:443/", "https://releases.example.org/?q=1", "https://releases.example.org/#a",
            "https://releases.example.org./", "https://releases.localhost/", "https://releases.local/", "https://releases.example/",
            "https://127.0.0.1/", "https://example.invalid/", "https://example.test/", "https://[::1]/", @"https://releases.example.org\a" })
            Require(ReleaseUpdateService.OfficialHttpsUri(invalid) is null, "source must be a plain build-defined HTTPS DNS name");
        Require(ReleaseUpdateService.OfficialHttpsUri("https://releases.example.org/folderlens/manifest.json") is not null,
            "well-formed pinned HTTPS source");
    }

    private static void RejectOpen(ReleaseUpdateService disabled)
    {
        try { disabled.OpenReleasePage(); throw new Exception("Unconfigured service must not open."); }
        catch (InvalidOperationException error) when (error.Message.Contains("未配置官方发布页", StringComparison.Ordinal)) { }
    }

    private static async Task Reject(ReleaseUpdateService service, TlsEndpoint server, byte[] raw, string message)
    {
        int before = server.Requests.Count;
        server.ReplyRaw(raw);
        try { _ = await service.CheckAsync(default); throw new Exception("Expected update check rejection: " + message); }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal)) { }
        Require(server.Requests.Count == before + 1, "malformed response never redirects, authenticates or automatically retries");
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel needs a native key handle, not an ephemeral CNG handle. Import
        // into a temporary key container only, never into a system trust store.
        string password = Guid.NewGuid().ToString("N");
        byte[] pfx = selfSigned.Export(X509ContentType.Pkcs12, password);
        try { return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static byte[] Json(string version, string notes) => JsonSerializer.SerializeToUtf8Bytes(new { version, notes },
        new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static byte[] Join(string header, byte[] raw, string trailer = "") =>
        [.. Encoding.ASCII.GetBytes(header), .. raw, .. Encoding.ASCII.GetBytes(trailer)];
    private static byte[] Http(byte[] raw, string mime = "application/json") =>
        Join($"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {raw.Length}\r\nConnection: close\r\n\r\n", raw);
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class TlsEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2 _certificate;
        private readonly Action<string[]>? _onRequest;
        private readonly Task _worker;
        public Uri Manifest { get; }
        public ConcurrentQueue<string[]> Requests { get; } = new();
        public ConcurrentQueue<Func<Stream, CancellationToken, Task>> Responses { get; } = new();

        internal TlsEndpoint(X509Certificate2 certificate, Action<string[]>? onRequest = null)
        {
            _certificate = certificate;
            _onRequest = onRequest;
            _listener.Start(4);
            Manifest = new Uri("https://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/manifest");
            _worker = ServeAsync();
        }

        internal void Reply(byte[] body) => ReplyRaw(Http(body));
        internal void ReplyRaw(byte[] raw) => Responses.Enqueue(async (stream, ct) => await stream.WriteAsync(raw, ct));

        private async Task ServeAsync()
        {
            var clients = new List<Task>();
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    clients.Add(RespondAsync(client));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(clients); }
        }

        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            await using (var stream = new SslStream(client.GetStream(), false))
            {
                try
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                    }, _stop.Token);
                    var request = new List<byte>();
                    byte[] datum = new byte[1];
                    while (request.Count < 4096)
                    {
                        if (await stream.ReadAsync(datum, _stop.Token) == 0) return;
                        request.Add(datum[0]);
                        if (request.Count >= 4 && request[^4] == 13 && request[^3] == 10 && request[^2] == 13 && request[^1] == 10)
                        {
                            var headers = Encoding.ASCII.GetString(request.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                            Requests.Enqueue(headers);
                            _onRequest?.Invoke(headers);
                            if (Responses.TryDequeue(out var reply)) await reply(stream, _stop.Token);
                            return;
                        }
                    }
                }
                catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
                { if (Environment.GetEnvironmentVariable("FOLDERLENS_UPDATE_FIXTURE_DEBUG") == "1") Console.Error.WriteLine(error); }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _worker;
            _stop.Dispose();
        }
    }
}
