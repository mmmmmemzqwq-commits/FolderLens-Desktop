using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FolderLens;

using var fixture = new Fixture();
await Store();
await DiagnosticSettingsAcceptance.RunAsync(fixture.File("diagnostics.bin"));
ProtocolSettings();
await ConcurrentWrites();
await Wire();
await ExactRoutes();
await Failure();
await Streaming();
await ModelListing();
await IndependentDeadlineBudgets();
await ProxyPolicy();
Console.WriteLine("Pilot5Provider passed: credential storage, revision/Clear, URL policy, serialized probe/completion, bounded streaming/JSON fallback, cancellation and Key withholding, model discovery, sanitized statuses, real loopback transport and proxy policy.");

void ProtocolSettings()
{
    var path = fixture.File("protocol.bin");
    using var handler = new Stub(Success);
    using var provider = new AiProvider(path, handler);
    var initial = provider.Get();
    const string first = "https://gateway.fixture.invalid/v1";
    const string second = "https://other.fixture.invalid/v1";
    const string key = "synthetic-protocol-key";
    Require(initial.Protocol == "auto", "empty config defaults to automatic protocol");
    Rejected(() => provider.Save(initial.Revision, first, "gpt-5", "set", key, "Responses"), "invalid_protocol");
    var saved = provider.Save(initial.Revision, first, "gpt-5", "set", key, "responses");
    using var reopened = new AiProvider(path, new Stub(Success));
    var fromDisk = reopened.Get();
    Require(fromDisk == saved && fromDisk.Protocol == "responses", "explicit protocol persists under DPAPI");
    var edit = provider.Save(saved.Revision, first, "gpt-6.2-sol", "keep", null);
    Require(edit.Protocol == "responses", "legacy same-address save preserves selection");
    var moved = provider.Save(edit.Revision, second, edit.Model, "set", key);
    Require(moved.Protocol == "auto" && !moved.AutoDiagnose, "changed endpoint does not inherit protocol or consent");
    var next = provider.Save(moved.Revision, second, edit.Model, "keep", null, "chat");
    Require(next.Protocol == "chat" && provider.Clear(next.Revision).Protocol == "auto" && handler.Count == 0,
        "explicit override and clearing are offline");
}

async Task Store()
{
    string config = fixture.File("settings.bin");
    string key1 = "synthetic-p5-" + Guid.NewGuid().ToString("N");
    string key2 = "synthetic-p5-" + Guid.NewGuid().ToString("N");
    using var handler = new Stub(Success);
    using var provider = new AiProvider(config, handler);
    var initial = provider.Get();
    Require(initial == provider.Get() && !initial.Configured && !initial.HasKey && !File.Exists(config) && handler.Count == 0, "stable empty store without I/O");
    Rejected(() => provider.Save(initial.Revision, "http://example.test/v1", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "https://user@example.test/v1", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "https://example.test/v1?token=no", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "https://example.test/v1#", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "https://example.test/v1", "demo", "set", key1 + "\r\n"), "invalid_key");
    Rejected(() => provider.Save(initial.Revision, "http://localhost.example.test/v1", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "http://localhost./v1", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "http://[::ffff:127.0.0.1]/v1", "demo", "set", key1), "invalid_endpoint");
    Rejected(() => provider.Save(initial.Revision, "https://example.test/v1/chat/completions/chat/completions", "demo", "set", key1), "invalid_endpoint");
    var saved = provider.Save(initial.Revision, "https://example.test/gateway/v1/chat/completions/", "demo", "set", key1);
    Require(saved == provider.Get() && saved.BaseUrl == "https://example.test/gateway/v1" && saved.Configured && saved.HasKey && saved.Revision != initial.Revision, "save and normalize complete endpoint");
    var disk = File.ReadAllBytes(config);
    Require(!Encoding.UTF8.GetString(disk).Contains(key1) && !Encoding.Unicode.GetString(disk).Contains(key1), "cleartext key absent");
    Require(!JsonSerializer.Serialize(saved).Contains(key1), "getter lacks key");
    Require(handler.Count == 0, "save never contacts provider");

    using var reopenHandler = new Stub(Success);
    using var reopened = new AiProvider(config, reopenHandler);
    Require(reopened.Get() == saved, "DPAPI reopens protected state");
    Rejected(() => reopened.Save(initial.Revision, saved.BaseUrl, saved.Model, "keep", null), "stale_revision");
    Rejected(() => reopened.Save(saved.Revision, "https://second.example.test/v1", saved.Model, "keep", null), "key_endpoint_changed");
    Rejected(() => reopened.Save(saved.Revision, "https://example.test/gateway/v2", saved.Model, "keep", null), "key_endpoint_changed");
    var edited = reopened.Save(saved.Revision, saved.BaseUrl, "demo-edited", "keep", null);
    await reopened.TestAsync(edited.Revision, CancellationToken.None);
    Require(reopenHandler.Auth == key1 && reopenHandler.Model == "demo-edited", "model edit preserves key for same endpoint");
    var rotated = provider.Save(edited.Revision, "https://second.example.test/v1", edited.Model, "set", key2);
    await provider.TestAsync(rotated.Revision, CancellationToken.None);
    Require(handler.Auth == key2, "explicit endpoint change rotates key");
    RejectDiskPlaintext(key1, key2);

    var removed = reopened.Save(rotated.Revision, rotated.BaseUrl, rotated.Model, "remove", null);
    Require(!removed.HasKey && !removed.Configured && !removed.CanListModels, "remove leaves remote without a usable credential");
    await RejectedAsync(() => provider.TestAsync(removed.Revision, CancellationToken.None), "not_configured");
    await RejectedAsync(async () => { _ = await provider.ListModelsAsync(removed.Revision, CancellationToken.None); }, "not_configured");
    var cleared = provider.Clear(removed.Revision);
    Require(!cleared.Configured && !cleared.HasKey && cleared.BaseUrl == "" && cleared.Model == "" && cleared.Revision != removed.Revision, "clear whole configuration with fresh revision");
    Rejected(() => reopened.Clear(removed.Revision), "stale_revision");
    Require(reopened.Get() == cleared && Directory.GetFiles(fixture.Root).Length == 1, "clear persists with no backups");

    var vulnerable = provider.Save(cleared.Revision, "http://localhost:54321/v1", "demo", "keep", null);
    Require(!vulnerable.HasKey && vulnerable.Configured, "explicit loopback works without a key");
    var bytes = File.ReadAllBytes(config);
    bytes[bytes.Length / 2] ^= 128;
    File.WriteAllBytes(config, bytes);
    var corrupted = provider.Get();
    Require(!corrupted.HasKey && !corrupted.Configured && corrupted.Revision != vulnerable.Revision, "tampered state is unavailable");
    await RejectedAsync(() => reopened.TestAsync(vulnerable.Revision, CancellationToken.None), "stale_revision");
    await RejectedAsync(() => reopened.TestAsync(corrupted.Revision, CancellationToken.None), "not_configured");
    Require(reopened.Clear(corrupted.Revision) == provider.Get() && provider.Get().BaseUrl == "", "clear recovers corrupted store");

    void RejectDiskPlaintext(params string[] secrets)
    {
        foreach (var path in Directory.GetFiles(fixture.Root))
        foreach (var secret in secrets)
            Require(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(secret), "no cleartext in primary or sibling files");
    }
}

async Task ConcurrentWrites()
{
    string config = fixture.File("concurrent.bin");
    using var one = new AiProvider(config, new Stub(Success));
    using var two = new AiProvider(config, new Stub(Success));
    using var start = new ManualResetEventSlim();
    string revision = one.Get().Revision;
    var a = Save(one, "model-a");
    var b = Save(two, "model-b");
    start.Set();
    var outcomes = await Task.WhenAll(a, b);
    Require(outcomes.Count(s => s is not null) == 1 && outcomes.Single(s => s is not null) == one.Get() &&
        one.Get() == two.Get(), "only one simultaneous writer wins a revision");

    Task<AiSettingsInfo?> Save(AiProvider provider, string model) => Task.Run(() =>
    {
        start.Wait();
        try { return provider.Save(revision, "http://127.0.0.1:54321/v1", model, "keep", null); }
        catch (AiProviderException ex) when (ex.Code == "stale_revision") { return null; }
    });
}

async Task Wire()
{
    using var handler = new Stub(Success);
    using var provider = new AiProvider(fixture.File("wire.bin"), handler);
    var settings = provider.Save(provider.Get().Revision, "http://[::1]:54321", "local-model", "keep", null);
    await provider.TestAsync(settings.Revision, CancellationToken.None);
    Require(handler.Url == "http://[::1]:54321/chat/completions" && handler.Auth == null && handler.Count == 1, "probe same route, optional loopback auth");
    using (var probe = JsonDocument.Parse(handler.Body!))
    {
        var root = probe.RootElement;
        var msgs = root.GetProperty("messages");
        Require(root.GetProperty("model").GetString() == "local-model" && root.GetProperty("stream").ValueKind == JsonValueKind.False
            && msgs.GetArrayLength() == 1 && msgs[0].GetProperty("role").GetString() == "user"
            && msgs[0].GetProperty("content").GetString() == "Reply with OK.", "probe only static non-private message");
    }
    const string syntheticContext = "仅用于测试：不会读取实际文件";
    var output = await provider.CompleteAsync(settings.Revision, [new("system", syntheticContext), new("user", "Summary?")], CancellationToken.None);
    using (var completion = JsonDocument.Parse(handler.Body!))
    {
        var msgs = completion.RootElement.GetProperty("messages");
        Require(output == "OK" && msgs.GetArrayLength() == 2 && msgs[0].GetProperty("content").GetString() == syntheticContext
            && msgs[1].GetProperty("role").GetString() == "user" && handler.Count == 2, "assistant content from one non-streaming request");
    }
    await RejectedAsync(() => provider.CompleteAsync(settings.Revision, [new("tool", "unexpected")], CancellationToken.None), "invalid_messages");
    Require(handler.Count == 2, "invalid input never reaches service");
}

async Task ExactRoutes()
{
    using var handler = new Stub(Success);
    using var provider = new AiProvider(fixture.File("routes.bin"), handler);
    (string input, string normalized, string request)[] cases =
    [
        ("https://service.example.test", "https://service.example.test", "https://service.example.test/chat/completions"),
        ("https://service.example.test/chat/completions", "https://service.example.test", "https://service.example.test/chat/completions"),
        ("https://service.example.test/v1/", "https://service.example.test/v1", "https://service.example.test/v1/chat/completions"),
        ("https://service.example.test/team/api/chat/completions/", "https://service.example.test/team/api", "https://service.example.test/team/api/chat/completions")
    ];
    var current = provider.Get();
    foreach (var (input, normalized, request) in cases)
    {
        current = provider.Save(current.Revision, input, "demo", "set", "synthetic-" + Guid.NewGuid().ToString("N"));
        await provider.TestAsync(current.Revision, CancellationToken.None);
        Require(current.BaseUrl == normalized && current == provider.Get() && handler.Url == request, "only send to the exact configured base path");
    }
    Require(handler.Count == cases.Length, "no automatic endpoint discovery");
}

async Task Failure()
{
    string privateMarker = "sensitive-provider-body-" + Guid.NewGuid().ToString("N");
    (int status, string code)[] failures =
        [(401, "authentication"), (403, "authentication"), (429, "rate_limit"), (404, "invalid_endpoint"), (409, "provider_rejected"),
         (400, "invalid_request"), (415, "unsupported_media_type"), (422, "invalid_parameters"),
         (307, "redirect_not_allowed"), (503, "provider_unavailable"), (504, "timeout")];
    foreach (var (status, code) in failures)
    {
        using var handler = new Stub((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(privateMarker) };
            response.Headers.Location = new Uri("http://127.0.0.1:2/should-not-follow");
            return Task.FromResult(response);
        });
        using var provider = new AiProvider(fixture.File("fail-" + status + ".bin"), handler);
        var local = provider.Save(provider.Get().Revision, "http://127.0.0.1:54321/v1", "demo", "keep", null);
        var failure = await RejectedAsync(() => provider.TestAsync(local.Revision, CancellationToken.None), code);
        Require(!failure.ToString().Contains(privateMarker) && failure.InnerException == null && handler.Count == 1, "status mapping has no raw response or retry");
    }
    await WireFailure((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(privateMarker) }), "invalid_response");
    await WireFailure((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(new string('x', 300 * 1024)) }), "response_too_large");
    await WireFailure((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new UnboundedBody()) }), "response_too_large");
    await WireFailure((_, _) => throw new HttpRequestException(privateMarker), "network_error");
    await WireFailure((_, _) => throw new TaskCanceledException(privateMarker, new TimeoutException(privateMarker)), "timeout");
    await WireFailure((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("""{"choices":[{"message":{"content":"partial"},"finish_reason":"length"}]}""") }), "incomplete_response");

    using var stop = new CancellationTokenSource();
    using var delayed = new Stub(async (_, token) => { stop.Cancel(); await Task.Delay(Timeout.Infinite, token); return await Success(null!, token); });
    using var client = new AiProvider(fixture.File("cancel.bin"), delayed);
    var configured = client.Save(client.Get().Revision, "http://127.0.0.1:54321", "demo", "keep", null);
    try { await client.TestAsync(configured.Revision, stop.Token); }
    catch (OperationCanceledException exception) when (exception.CancellationToken == stop.Token)
    {
        Require(delayed.Count == 1, "caller cancellation reaches transport");
        return;
    }
    throw new Exception("expected caller cancellation");

    async Task WireFailure(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action, string code)
    {
        using var handler = new Stub(action);
        using var provider = new AiProvider(fixture.File("edge-" + code + ".bin"), handler);
        var settings = provider.Save(provider.Get().Revision, "http://127.0.0.1:54321", "demo", "keep", null);
        var failure = await RejectedAsync(() => provider.TestAsync(settings.Revision, CancellationToken.None), code);
        Require(!failure.ToString().Contains(privateMarker) && failure.InnerException == null && handler.Count == 1, "wire failure sanitized and only attempted once");
    }
}

async Task Streaming()
{
    const string key = "synthetic-ABABAC-part";
    static string Frame(string text, string? finish = null) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = finish } }
    }) + "\r\n\r\n";
    static HttpResponseMessage EventStream(Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new("text/event-stream") { CharSet = "utf-8" };
        return new(HttpStatusCode.OK) { Content = content };
    }

    string first = "\uFEFF: keepalive\r\nevent: message\r\ndata: {\"choices\":[\r\ndata: " +
        "{\"index\":0,\"delta\":{\"content\":\"你好🙂\"},\"finish_reason\":null}]}\r\n\r\n";
    string last = Frame("，系统已检查。") + "data: {\"choices\":[],\"usage\":{\"total_tokens\":5}}\r\r" +
        Frame("", "stop") + "data: [DONE]\n\n";
    using var body = new SegmentedEventBody(first, last, fragment: 2);
    using var handler = new Stub((_, _) => Task.FromResult(EventStream(body)));
    using var provider = new AiProvider(fixture.File("stream.bin"), handler);
    var settings = provider.Save(provider.Get().Revision, "http://127.0.0.1:54321/v1", "demo", "set", key);
    var updates = new List<string>();
    var waiting = provider.CompleteAsync(settings.Revision, [new("user", "usage?")], updates.Add, CancellationToken.None);
    await body.Blocked.WaitAsync(TimeSpan.FromSeconds(5));
    Require(!waiting.IsCompleted && updates.SequenceEqual(["你好🙂"]), "stream publishes a well-framed UTF-8 delta before terminal response");
    body.Release();
    var output = await waiting;
    using var request = JsonDocument.Parse(handler.Body!);
    Require(output == new AiCompletion("你好🙂，系统已检查。", false) && string.Concat(updates) == output.Text &&
        request.RootElement.GetProperty("stream").GetBoolean() && handler.Count == 1 &&
        handler.Accept.SequenceEqual(["text/event-stream", "application/json"]) && handler.Auth == key,
        "one streaming opt-in request with SSE/JSON accept, no retry");

    var expected = await Case(Frame("keep " + key[..12]) + Frame(key[12..]) + Frame("", "stop") + "data: [DONE]\n\n",
        code: "invalid_response");
    Require(expected.SequenceEqual(["keep "]), "a Key split across events reveals neither prefix nor suffix");
    expected = await Case(Frame("public " + key[..12]) + Frame("", "length") + "data: [DONE]\n\n",
        result: new("public", true));
    Require(expected.SequenceEqual(["public "]), "truncation does not release a clipped Key prefix");
    expected = await Case(Frame("public " + key[..8]) + Frame(key[8..^1], "stop") + "data: [DONE]\n\n",
        result: new("public", false));
    Require(expected.SequenceEqual(["public "]), "normal STOP does not release a long Key prefix");
    expected = await Case(Frame("public " + key[..^1]) + Frame(" \n", "stop") + "data: [DONE]\n\n",
        result: new("public", false));
    Require(expected.SequenceEqual(["public "]), "trailing whitespace cannot reveal a long Key prefix");
    expected = await Case(Frame("public " + key[..7], "stop") + "data: [DONE]\n\n",
        result: new("public " + key[..7], false));
    Require(string.Concat(expected) == "public " + key[..7], "normal STOP preserves a short coincidental suffix");

    expected = await Case(Frame("Short prefix ordinary") + Frame(".", "length") + "data: [DONE]\n\n",
        result: new("Short prefix ordinary.", true));
    Require(string.Concat(expected) == "Short prefix ordinary.", "finish_reason length produces typed partial text");
    await Case(Frame("unsealed"), code: "incomplete_response");
    await Case(Frame("sealed", "stop"), result: new("sealed", false));
    await Case("data: " + new string('x', 133 * 1024) + "\n\n", code: "response_too_large");
    const int responseLimit = 256 * 1024;
    string terminal = Frame("wire limit", "stop") + "data: [DONE]\n\n";
    await Case(WirePadding(responseLimit - terminal.Length) + terminal, result: new("wire limit", false));
    await Case(WirePadding(responseLimit - terminal.Length + 1) + terminal, code: "response_too_large");

    static string WirePadding(int bytes)
    {
        var result = new StringBuilder(bytes);
        while (bytes > 0)
        {
            int line = Math.Min(bytes, 4096);
            if (line > 1) result.Append(':').Append('x', line - 2);
            result.Append('\n');
            bytes -= line;
        }
        return result.ToString();
    }
    await Case(Frame(new string('x', 33 * 1024)), code: "response_too_large");

    using var fallback = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"choices":[{"message":{"content":"partial JSON"},"finish_reason":"length"}]}""",
            Encoding.UTF8, "application/json")
    }));
    using var fallbackProvider = new AiProvider(fixture.File("stream-fallback.bin"), fallback);
    var fallbackConfig = fallbackProvider.Save(fallbackProvider.Get().Revision, settings.BaseUrl, settings.Model, "keep", null);
    output = await fallbackProvider.CompleteAsync(fallbackConfig.Revision, [new("user", "try")],
        _ => throw new Exception("JSON fallback publishes only a final response"), CancellationToken.None);
    Require(output == new AiCompletion("partial JSON", true) && fallback.Count == 1, "JSON fallback is a response to the same streaming POST");

    string jsonText = "public " + key[..^1] + " \t";
    using var jsonStop = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = jsonText }, finish_reason = "stop" } }
        }), Encoding.UTF8, "application/json")
    }));
    using var jsonProvider = new AiProvider(fixture.File("stream-fallback-stop.bin"), jsonStop);
    var jsonConfig = jsonProvider.Save(jsonProvider.Get().Revision, settings.BaseUrl, settings.Model, "set", key);
    output = await jsonProvider.CompleteAsync(jsonConfig.Revision, [new("user", "try")], null, CancellationToken.None);
    Require(output == new AiCompletion("public", false) && jsonStop.Count == 1,
        "JSON fallback normal STOP does not expose a long partial Key or retry");
    jsonText = "public " + key[..7];
    output = await jsonProvider.CompleteAsync(jsonConfig.Revision, [new("user", "try")], null, CancellationToken.None);
    Require(output == new AiCompletion(jsonText, false) && jsonStop.Count == 2,
        "JSON fallback normal STOP preserves a short coincidental suffix");

    using var stop = new CancellationTokenSource();
    var clock = new DeadlineClock();
    await CheckStopped(false);
    await CheckStopped(true);

    async Task CheckStopped(bool timeout)
    {
        using var blocked = new SegmentedEventBody(Frame("waiting"), Frame("late", "stop"), fragment: 17);
        using var blockedHandler = new Stub((_, _) => Task.FromResult(EventStream(blocked)));
        using var blockedProvider = new AiProvider(fixture.File("stream-stop-" + timeout + ".bin"), blockedHandler, clock);
        var current = blockedProvider.Save(blockedProvider.Get().Revision, settings.BaseUrl, settings.Model, "keep", null);
        List<string> emitted = [];
        var running = blockedProvider.CompleteAsync(current.Revision, [new("user", "try")], emitted.Add,
            timeout ? CancellationToken.None : stop.Token);
        await blocked.Blocked.WaitAsync(TimeSpan.FromSeconds(5));
        if (timeout)
        {
            clock.Expire();
            await RejectedAsync(() => running, "timeout");
        }
        else
        {
            stop.Cancel();
            try { await running; throw new Exception("expected cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { }
        }
        blocked.Release();
        Require(emitted.SequenceEqual(["waiting"]) && blockedHandler.Count == 1 &&
            clock.Due == TimeSpan.FromSeconds(120), "blocked stream respects caller cancellation and same total deadline");
    }

    async Task<List<string>> Case(string payload, AiCompletion? result = null, string? code = null)
    {
        using var wire = new SegmentedEventBody(payload, "", fragment: 8192);
        wire.Release();
        using var local = new Stub((_, _) => Task.FromResult(EventStream(wire)));
        using var client = new AiProvider(fixture.File("sse-" + Guid.NewGuid().ToString("N") + ".bin"), local);
        var saved = client.Save(client.Get().Revision, settings.BaseUrl, settings.Model, "set", key);
        List<string> deltas = [];
        var task = client.CompleteAsync(saved.Revision, [new("user", "try")], deltas.Add, CancellationToken.None);
        if (code is not null)
        {
            var failure = await RejectedAsync(() => task, code);
            Require(failure.InnerException is null && !failure.ToString().Contains(key, StringComparison.Ordinal), "stream failure does not expose the Key");
        }
        else Require(await task == result, "stream final response matches");
        Require(local.Count == 1, "SSE is never retried");
        return deltas;
    }
}

async Task ModelListing()
{
    const string key = "synthetic-model-secret";
    string[] excluded = ["whisper-1", "namespace/tts-1-hd", "dall-e-3", "text-embedding-3-small", "omni-moderation-latest",
        "gpt-4o-transcribe", "gpt-4o-realtime-preview", "sora-2", "babbage-002", "text-davinci-003"];
    string[] kept = ["gpt-4.1-mini", "gpt-4o", "chatgpt-4o-latest", "namespace/whispering-chat"];
    var ids = new[] { "alpha", "alpha", "name " + key, "bad\nid", " leading", new string('a', 201), new string('b', 200) }
        .Concat(excluded).Concat(kept).Concat(Enumerable.Range(0, 330).Select(i => "model-" + i))
        .Select(i => new { id = i, description = key });
    string models = JsonSerializer.Serialize(new { data = ids });
    AiProvider? client = null;
    AiSettingsInfo? initial = null;
    int choice = 0;
    using var transport = new Stub((_, _) =>
    {
        if (choice == 2) client!.Clear(initial!.Revision);
        var response = new HttpResponseMessage(choice == 1 ? HttpStatusCode.TemporaryRedirect : HttpStatusCode.OK)
        {
            Content = new StringContent(choice == 3 ? key : models, Encoding.UTF8, "application/json")
        };
        if (choice == 1) response.Headers.Location = new Uri("https://example.test/not-allowed");
        return Task.FromResult(response);
    });
    using var provider = new AiProvider(fixture.File("models.bin"), transport);
    client = provider;
    await RejectedAsync(() => provider.ListModelsAsync(provider.Get().Revision, CancellationToken.None), "not_configured");
    initial = provider.Save(provider.Get().Revision, "https://example.test/gateway/v1/chat/completions/", "", "set", key);
    Require(initial == provider.Get() && initial.Model == "" && initial.HasKey && !initial.Configured && initial.CanListModels,
        "endpoint-only setup persists and can list without enabling chat");
    await RejectedAsync(() => provider.TestAsync(initial.Revision, CancellationToken.None), "not_configured");
    await RejectedAsync(async () => { _ = await provider.CompleteAsync(initial.Revision, [new("user", "Synthetic")], CancellationToken.None); }, "not_configured");
    await RejectedAsync(async () => { _ = await provider.CompleteAsync(initial.Revision, [new("user", "Synthetic")], _ => { }, CancellationToken.None); }, "not_configured");
    Rejected(() => provider.Save(initial.Revision, "https://different.example.test/v1", "", "keep", null), "key_endpoint_changed");
    Rejected(() => provider.Save(initial.Revision, initial.BaseUrl, "trim-must-not-hide\n", "keep", null), "invalid_model");
    Rejected(() => provider.Save(initial.Revision, initial.BaseUrl, "trim-must-not-hide\u0085", "keep", null), "invalid_model");
    await RejectedAsync(() => provider.ListModelsAsync("obsolete", CancellationToken.None), "stale_revision");
    Require(transport.Count == 0, "unconfigured and stale model-list actions make no HTTP request");
    IReadOnlyList<string> modelsListed = await provider.ListModelsAsync(initial.Revision, CancellationToken.None);
    Require(transport.Url == "https://example.test/gateway/v1/models" && transport.Body is null && transport.Method == HttpMethod.Get &&
        transport.Auth == key && transport.Accept.SequenceEqual(["application/json"]) &&
        modelsListed.Count == 300 && modelsListed[0] == "alpha" && modelsListed[1].Length == 200 &&
        modelsListed.Distinct(StringComparer.Ordinal).Count() == 300 && kept.All(modelsListed.Contains) &&
        excluded.All(name => !modelsListed.Contains(name)) &&
        !JsonSerializer.Serialize(modelsListed).Contains(key, StringComparison.Ordinal), "saved-config GET yields bounded unique IDs, no provider metadata or echoed Key");
    choice = 1;
    await RejectedAsync(() => provider.ListModelsAsync(initial.Revision, CancellationToken.None), "redirect_not_allowed");
    choice = 3;
    var badPayload = await RejectedAsync(() => provider.ListModelsAsync(initial.Revision, CancellationToken.None), "invalid_response");
    Require(badPayload.InnerException is null && !badPayload.ToString().Contains(key, StringComparison.Ordinal), "model JSON failure is sanitized");
    choice = 2;
    await RejectedAsync(() => provider.ListModelsAsync(initial.Revision, CancellationToken.None), "stale_revision");
    Require(transport.Count == 4, "discovery never retries on a redirect, malformed model data or a new revision");
}

async Task IndependentDeadlineBudgets()
{
    var clock = new DeadlineClock();
    using var handler = new Stub(async (_, token) =>
    {
        clock.Expire();
        await Task.Delay(Timeout.Infinite, token);
        return await Success(null!, token);
    });
    using var client = new AiProvider(fixture.File("budget.bin"), handler, clock);
    var configured = client.Save(client.Get().Revision, "http://127.0.0.1:54321", "demo", "keep", null);
    await RejectedAsync(() => client.TestAsync(configured.Revision, CancellationToken.None), "timeout");
    Require(clock.Due == TimeSpan.FromSeconds(40), "probe deadline is 40 seconds");
    await RejectedAsync(() => client.CompleteAsync(configured.Revision, [new("user", "Synthetic")], CancellationToken.None), "timeout");
    Require(clock.Due == TimeSpan.FromSeconds(120) && handler.Count == 2, "completion deadline is 120 seconds");
}

async Task ProxyPolicy()
{
    using var remote = AiProvider.CreateHandler(local: false);
    using var loopback = AiProvider.CreateHandler(local: true);
    Require(remote.UseProxy && remote.Proxy is null && remote.DefaultProxyCredentials is null &&
        remote.ConnectCallback is null, "remote uses the platform proxy without custom credentials");
    Require(!loopback.UseProxy && loopback.ConnectCallback is not null, "local requests select a direct loopback dialer");

    var previousProxy = HttpClient.DefaultProxy;
    var traps = new TrapProxy();
    try
    {
        HttpClient.DefaultProxy = traps;
        await DefaultLoopback();
        Require(traps.Lookups == 0, "real loopback transport never consults the configured default proxy");
    }
    finally { HttpClient.DefaultProxy = previousProxy; }
}

async Task DefaultLoopback()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var provider = new AiProvider(fixture.File("live-loopback.bin"));
    var settings = provider.Save(provider.Get().Revision, $"http://localhost:{port}/v1", "demo", "keep", null);

    Task<string> redirect = Reply("HTTP/1.1 307 Temporary Redirect", "", $"Location: http://localhost:{port}/next\r\nSet-Cookie: probe=synthetic\r\n");
    await RejectedAsync(() => provider.TestAsync(settings.Revision, deadline.Token), "redirect_not_allowed");
    string redirectRequest = await redirect;
    Require(redirectRequest.StartsWith("POST /v1/chat/completions HTTP/1.1\r\n", StringComparison.Ordinal) && !listener.Pending(), "real transport does not follow redirects");

    Task<string> success = Reply("HTTP/1.1 200 OK", """{"choices":[{"message":{"content":"OK"}}]}""", "");
    await provider.TestAsync(settings.Revision, deadline.Token);
    string successRequest = await success;
    Require(successRequest.StartsWith("POST /v1/chat/completions HTTP/1.1\r\n", StringComparison.Ordinal)
        && !successRequest.Contains("\r\nCookie:", StringComparison.OrdinalIgnoreCase)
        && !successRequest.Contains("\r\nAuthorization:", StringComparison.OrdinalIgnoreCase), "real localhost transport does not share cookies or fabricate auth");

    settings = provider.Save(settings.Revision, settings.BaseUrl, "", "keep", null);
    Require(!settings.HasKey && !settings.Configured && settings.Model == "" && settings.CanListModels,
        "keyless loopback can be saved before a model is chosen");
    await RejectedAsync(() => provider.TestAsync(settings.Revision, deadline.Token), "not_configured");
    Task<string> modelList = Reply("HTTP/1.1 200 OK", """{"data":[{"id":"fixture-model"}]}""", "");
    var modelIds = await provider.ListModelsAsync(settings.Revision, deadline.Token);
    string modelRequest = await modelList;
    Require(modelIds.SequenceEqual(["fixture-model"]) && modelRequest.StartsWith("GET /v1/models HTTP/1.1", StringComparison.Ordinal)
        && !modelRequest.Contains("\r\nAuthorization:", StringComparison.OrdinalIgnoreCase),
        "real loopback model discovery uses saved GET with no fabricated credentials");

    Task<string> modelRedirect = Reply("HTTP/1.1 307 Temporary Redirect", "", $"Location: http://localhost:{port}/next\r\n");
    await RejectedAsync(() => provider.ListModelsAsync(settings.Revision, deadline.Token), "redirect_not_allowed");
    Require((await modelRedirect).StartsWith("GET /v1/models HTTP/1.1", StringComparison.Ordinal)
        && !listener.Pending(), "real model-list transport does not follow redirects");
    async Task<string> Reply(string status, string body, string extraHeaders)
    {
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, leaveOpen: true);
        var headers = new List<string>();
        int size = 0;
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } line)
        {
            headers.Add(line);
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                size = int.Parse(line.AsSpan("Content-Length:".Length));
        }
        var input = new char[size];
        int read = 0;
        while (read < input.Length)
        {
            int count = await reader.ReadAsync(input.AsMemory(read), deadline.Token);
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }
        byte[] response = Encoding.ASCII.GetBytes($"{status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{extraHeaders}\r\n{body}");
        await stream.WriteAsync(response, deadline.Token);
        return string.Join("\r\n", headers);
    }
}

static Task<HttpResponseMessage> Success(HttpRequestMessage _, CancellationToken __) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    { Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"OK"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json") });

static void Rejected(Action action, string code)
{
    try { action(); }
    catch (AiProviderException ex) when (ex.Code == code) { return; }
    throw new Exception("expected " + code);
}
static async Task<AiProviderException> RejectedAsync(Func<Task> action, string code)
{
    try { await action(); }
    catch (AiProviderException ex) when (ex.Code == code) { return ex; }
    throw new Exception("expected " + code);
}
static void Require(bool result, string title)
{
    if (!result) throw new Exception(title);
}

sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) : HttpMessageHandler
{
    internal string? Url { get; private set; }
    internal string? Auth { get; private set; }
    internal string? Model { get; private set; }
    internal string? Body { get; private set; }
    internal HttpMethod? Method { get; private set; }
    internal string?[] Accept { get; private set; } = [];
    internal int Count { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Count++;
        Url = request.RequestUri?.AbsoluteUri;
        Auth = request.Headers.Authorization?.Parameter;
        Method = request.Method;
        Accept = request.Headers.Accept.Select(h => h.MediaType).ToArray();
        if (Method == HttpMethod.Get)
        {
            if (request.Content is not null) throw new Exception("GET must have no body");
            Body = null; Model = null;
            return await next(request, token);
        }
        if (request.Method != HttpMethod.Post || request.Content?.Headers.ContentType?.MediaType != "application/json") throw new Exception("expected JSON POST");
        Body = await request.Content.ReadAsStringAsync(token);
        using var parsed = JsonDocument.Parse(Body);
        Model = parsed.RootElement.GetProperty("model").GetString();
        return await next(request, token);
    }
}

sealed class SegmentedEventBody(string first, string second, int fragment) : MemoryStream(Encoding.UTF8.GetBytes(first + second))
{
    private readonly int split = Encoding.UTF8.GetByteCount(first);
    private readonly TaskCompletionSource arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Blocked => arrival.Task;
    internal void Release() => release.TrySetResult();
    public override bool CanSeek => false;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (Position >= split)
        {
            arrival.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        int count = Position < split ? Math.Min(fragment, split - (int)Position) : fragment;
        return await base.ReadAsync(buffer[..Math.Min(buffer.Length, count)], token);
    }
}

sealed class DeadlineClock : TimeProvider
{
    private ManualTimer? current;
    internal TimeSpan Due { get; private set; }
    internal void Expire() => current?.Fire();
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Due = dueTime;
        return current = new ManualTimer(callback, state);
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool disposed;
        internal void Fire() { if (!disposed) callback(state); }
        public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
        public void Dispose() => disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

sealed class TrapProxy : IWebProxy
{
    internal int Lookups { get; private set; }
    public ICredentials? Credentials { get; set; }
    public Uri GetProxy(Uri destination) { Lookups++; return new Uri("http://127.0.0.1:1"); }
    public bool IsBypassed(Uri host) { Lookups++; return false; }
}

sealed class UnboundedBody : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        buffer.AsSpan(offset, count).Fill((byte)'x');
        return count;
    }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class Fixture : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("folderlens-p5-provider-").FullName;
    internal string File(string name) => Path.Join(Root, name);
    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(Root)) System.IO.File.Delete(file);
        Directory.Delete(Root);
    }
}
