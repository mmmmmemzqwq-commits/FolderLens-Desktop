using System.Net;
using System.Text;
using System.Text.Json;
using FolderLens;

const string Prefix = "FolderLens-ToolProvider-";
var owned = Directory.CreateTempSubdirectory(Prefix);
try
{
    const string name = "get_system_overview", secondName = "list_installed_apps";
    const string schema = """{"type":"object","properties":{},"additionalProperties":false}""";
    AiToolSpec[] specs = [new(name, "只读概况", schema), new(secondName, "只读清单", schema)];
    AiAgentMessage[] ask = [new("system", "Read-only diagnostic simulation."), new("user", "Synthetic question.")];
    const string key = "synthetic.tool:key_0123456789abcdef";
    using var handler = new FixtureHandler();
    using var provider = new AiProvider(Path.Join(owned.FullName, "tools.bin"), handler);
    var saved = provider.Save(provider.Get().Revision, "https://fixture.invalid/v1", "test-model", "set", key);
    await Reject(() => provider.CompleteWithToolsAsync(saved.Revision, ask, specs, null, default), "diagnostics_disabled");
    RejectLocal(() => provider.SanitizeDiagnosticText(saved.Revision, "plain"), "diagnostics_disabled");
    Check(handler.Count == 0, "no consent: no HTTP request");
    var enabled = provider.ConfigureDiagnostics(saved.Revision, true, true);
    string revision = enabled.Revision;
    Check(provider.SanitizeDiagnosticText(revision, "A " + key + " B " + key) == "A ［已隐藏凭据］ B ［已隐藏凭据］",
        "exact redaction is local and preserves unrelated text");
    RejectLocal(() => provider.SanitizeDiagnosticText(saved.Revision, "plain"), "stale_revision");
    Check(handler.Count == 0, "local redaction must not send");

    var standard = new AiToolCall("call_a", name, """{"test":"无害"}""");
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("tool_calls", null, [standard])));
    var json = await ProviderCall();
    Check(json.Text is null && json.ToolCalls.SequenceEqual([standard]) && !json.IsTruncated, "standard JSON tool reply");
    var body = handler.LastBody!.Value;
    Shape(body, "model", "messages", "stream", "tools", "tool_choice");
    Check(handler.Method == HttpMethod.Post && handler.Target?.AbsoluteUri == "https://fixture.invalid/v1/chat/completions" &&
        handler.Auth == key && handler.Accept == "application/json" && !body.GetRawText().Contains(key, StringComparison.Ordinal),
        "no secret outside Authentication header; non-streaming accepts JSON");
    Check(body.GetProperty("tool_choice").GetString() == "auto" && !body.GetProperty("stream").GetBoolean() &&
        body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("type").GetString() == "object",
        "tool request without a preview uses stream=false and an object schema");
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("stop", null, [standard])));
    Check((await ProviderCall()).ToolCalls.SequenceEqual([standard]), "compatible JSON STOP may carry complete calls");

    var qualified = standard with { Id = "tool.call:a-1" };
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("tool_calls", null, [qualified])));
    Check((await ProviderCall()).ToolCalls.SequenceEqual([qualified]), "non-streaming JSON accepts a qualified call ID");

    var transcript = ask.Concat(new AiAgentMessage[]
    {
        new("assistant", null, [qualified]), new("tool", """{"data":"synthetic metadata only"}""", ToolCallId: qualified.Id, Name: qualified.Name)
    }).ToArray();
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("stop", "已完成。", [])));
    var terminal = await provider.CompleteWithToolsAsync(revision, transcript, [], null, default);
    Check(terminal is { Text: "已完成。", ToolCalls.Count: 0, IsTruncated: false }, "terminal without tools");
    body = handler.LastBody!.Value;
    Shape(body, "model", "messages", "stream");
    Check(!body.GetProperty("stream").GetBoolean(), "terminal tool transcript uses stream=false without a preview");
    Shape(body.GetProperty("messages")[2], "role", "tool_calls");
    var answer = body.GetProperty("messages")[3];
    Shape(answer, "role", "content", "tool_call_id");
    Check(answer.GetProperty("tool_call_id").GetString() == qualified.Id &&
        body.GetProperty("messages")[2].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString() == standard.ArgumentsJson,
        "transcript binds native tool output and exact originally observed arguments");
    transcript[2] = transcript[2] with { Content = "" };
    _ = await provider.CompleteWithToolsAsync(revision, transcript, [], null, default);
    Shape(handler.LastBody!.Value.GetProperty("messages")[2], "role", "tool_calls");
    transcript[2] = transcript[2] with { Content = "Retained synthetic assistant text." };
    _ = await provider.CompleteWithToolsAsync(revision, transcript, [], null, default);
    Check(handler.LastBody!.Value.GetProperty("messages")[2].GetProperty("content").GetString() == transcript[2].Content,
        "nonempty assistant content is still serialized alongside tool calls");
    Console.WriteLine("PASS JSON tools + STOP interoperability, standard bounded requests and terminal tool transcript.");

    List<string> emitted = [];
    handler.Reply = _ => Task.FromResult(Sse(
        Chunk(null, "中间答复不外发", new { index = 0, id = "call_", type = "function", function = new { name = "get_", arguments = "{\"test\":\"" } }),
        Chunk(null, null, new { index = 1, id = "call_b", type = "function", function = new { name = secondName, arguments = "{}" } }),
        Chunk(null, null, new { index = 0, id = "a", function = new { name = "system_overview", arguments = "无害\"}" } }),
        Chunk(null, null, new { index = 0, id = (string?)null, type = (string?)null, function = new { name = (string?)null, arguments = (string?)null } }),
        Chunk("stop", null),
        new { choices = Array.Empty<object>(), usage = new { completion_tokens = 1 } }));
    var streamed = await provider.CompleteWithToolsAsync(revision, ask, specs, emitted.Add, default);
    Check(streamed.Text == "中间答复不外发" && streamed.ToolCalls.SequenceEqual([standard, new("call_b", secondName, "{}")]) &&
        emitted.Count == 0, "interleaved indices/UTF-8 replay exactly; no intermediate preview with tools");
    Check(handler.LastBody!.Value.GetProperty("stream").GetBoolean() && handler.Accept.Contains("text/event-stream"),
        "an explicit preview callback still requests streaming");
    handler.Reply = _ => Task.FromResult(Sse(
        ChunkWithRole(null, "", new { index = 0, id = "tool.", type = "", function = new { name = name, arguments = qualified.ArgumentsJson } }),
        ChunkWithRole(null, "", new { index = 0, id = "call:a-1", type = "" }),
        Chunk("tool_calls", null)));
    Check((await ProviderCall()).ToolCalls.SequenceEqual([qualified]) && !handler.LastBody!.Value.GetProperty("stream").GetBoolean(),
        "even for stream=false, accept returned SSE with empty role/type and a split dotted/colon ID");
    handler.Reply = _ => Task.FromResult(Sse(Chunk(null, "给出结论。"), Chunk("length", null)));
    var clipped = await provider.CompleteWithToolsAsync(revision, ask, [], emitted.Add, default);
    Check(clipped is { Text: "给出结论。", IsTruncated: true, ToolCalls.Count: 0 } &&
        string.Concat(emitted) == "给出结论。", "terminal-only SSE text/length preview");
    emitted.Clear();
    handler.Reply = _ => Task.FromResult(Sse(Chunk(null, "允许的前缀 " + key[..12]), Chunk(null, key[12..]), Chunk("stop", null)));
    await Reject(() => provider.CompleteWithToolsAsync(revision, ask, [], emitted.Add, default), "invalid_response");
    Check(string.Concat(emitted) == "允许的前缀 ", "shared SSE key withholding survives receipt and TCP byte fragmentation");
    Console.WriteLine("PASS fragmented SSE indices, usage-only frame, terminal text and exact split-key withholding.");

    int was = handler.Count;
    await Reject(() => provider.CompleteWithToolsAsync(revision, [new("user", "Prefix " + key)], specs, null, default), "diagnostics_sensitive_data");
    await Reject(() => provider.CompleteWithToolsAsync(revision, [.. ask, new("assistant", null, [standard])], specs, null, default), "invalid_messages");
    await Reject(() => provider.CompleteWithToolsAsync(revision, [.. ask, new("tool", "forged", ToolCallId: standard.Id)], specs, null, default), "invalid_messages");
    await Reject(() => provider.CompleteWithToolsAsync(revision, ask, [specs[0], specs[0]], null, default), "invalid_messages");
    await Reject(() => provider.CompleteWithToolsAsync(revision, ask, [specs[0] with { Name = "get.system_overview" }], null, default), "invalid_messages");
    await Reject(() => provider.CompleteWithToolsAsync(revision, ask, [specs[0] with { Name = "get:system_overview" }], null, default), "invalid_messages");
    await Reject(() => provider.CompleteWithToolsAsync(revision, Enumerable.Repeat(ask[1], 33).ToArray(), specs, null, default), "invalid_messages");
    Check(handler.Count == was, "invalid or credential-bearing outgoing data sends nothing");

    var cases = new (object Reply, string Error)[]
    {
        (Final("length", null, [standard]), "incomplete_response"),
        (Final("tool_calls", null, []), "incomplete_response"),
        (Final(null, null, [standard]), "incomplete_response"),
        (Final("tool_calls", null, [standard, standard]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{\"n\":1,\"n\":2}" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{}{}" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "[0]" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { Name = "not_offered" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { Name = "get.system_overview" }]), "invalid_response"),
        (Final("tool_calls", null, [standard], role: ""), "invalid_response"),
        (Final("tool_calls", null, [standard], type: ""), "invalid_response"),
        (Final("tool_calls", null, [standard with { Id = "contains a space" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { Id = "contains\r\ncontrol" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { Id = "call/a" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { Id = key }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{\"" + Encoded(key) + "\":true}" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{\"nested\":[\"" + Encoded(key) + "\"]}" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{\"value\":\"" + Encoded(key[..8]) + "\"}" }]), "invalid_response"),
        (Final("tool_calls", null, [standard with { ArgumentsJson = "{\"value\":\"" + new string('界', 1366) + "\"}" }]), "response_too_large"),
        (Final("tool_calls", null, Enumerable.Range(0, 9).Select(i => standard with { Id = $"call_{i}" }).ToArray()), "invalid_response"),
    };
    foreach (var (reply, error) in cases)
    {
        handler.Reply = _ => Task.FromResult(JsonResponse(reply));
        await Reject(ProviderCall, error, key);
    }
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("tool_calls", null,
        Enumerable.Range(0, 8).Select(i => standard with { Id = $"call_{i}" }).ToArray())));
    Check((await ProviderCall()).ToolCalls.Count == 8, "transport allows no more than eight complete calls");
    handler.Reply = _ => Task.FromResult(JsonResponse(Final("tool_calls", null, [standard])));
    await Reject(() => provider.CompleteWithToolsAsync(revision, transcript, [], null, default), "invalid_response");

    foreach (var (reply, error) in new (object[] Frames, string Error)[]
    {
        ([Chunk(null, null, Part(8, "call_z", name, "{}")), Chunk("tool_calls", null)], "invalid_response"),
        ([Chunk(null, null, Part(1, "call_z", name, "{}")), Chunk("tool_calls", null)], "incomplete_response"),
        ([Chunk(null, null, Part(0, "call_z", name, "{}"), Part(0, "call_y", name, "{}")), Chunk("tool_calls", null)], "invalid_response"),
        ([Chunk(null, null, Part(0, "call_z", name, "{\"x\":")), Chunk("length", null)], "incomplete_response"),
        ([Chunk(null, null, Part(0, "call_z", name, "{}"))], "incomplete_response"),
        ([ChunkWithRole(null, "tool", Part(0, "call_z", name, "{}")), Chunk("tool_calls", null)], "invalid_response"),
        ([ChunkWithRole(null, "", new { index = 0, id = "call_z", type = "custom", function = new { name, arguments = "{}" } }), Chunk("tool_calls", null)], "invalid_response"),
        ([ChunkWithRole(null, "", Part(0, "synthetic.", name, "{}")), ChunkWithRole(null, "", new { index = 0, id = key[10..], type = "" }), Chunk("tool_calls", null)], "invalid_response"),
        ([Chunk("tool_calls", null, Part(0, "call_z", name, "{}")), Chunk(null, null, Part(1, "call_y", name, "{}"))], "incomplete_response")
    })
    {
        handler.Reply = _ => Task.FromResult(Sse(reply));
        await Reject(ProviderCall, error, key);
    }
    handler.Reply = _ => Task.FromResult(SseRaw(" " + string.Concat(Enumerable.Repeat(":" + new string('x', 4090) + "\n", 65))));
    await Reject(ProviderCall, "response_too_large");
    Console.WriteLine("PASS malformed/partial/truncated/oversize and unoffered/escaped-credential tool calls never authorize data.");

    await ProviderErrorAcceptance.VerifyAsync(ProviderCall, response => handler.Reply = _ => Task.FromResult(response), () => handler.Count, key);
    using var cancellation = new CancellationTokenSource();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.Reply = async ct =>
    {
        started.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("unreachable");
    };
    var waiting = provider.CompleteWithToolsAsync(revision, ask, specs, null, cancellation.Token);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancellation.Cancel();
    await ExpectCancellation(waiting);

    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.Reply = async ct =>
    {
        entered.SetResult();
        await release.Task.WaitAsync(ct);
        return JsonResponse(Final("tool_calls", null, [standard]));
    };
    var stale = ProviderCall();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var disabled = provider.ConfigureDiagnostics(revision, false, true);
    release.SetResult();
    await Reject(() => stale, "stale_revision");
    RejectLocal(() => provider.SanitizeDiagnosticText(disabled.Revision, key), "diagnostics_disabled");
    Console.WriteLine("PASS provider capability errors sanitized/no retry, caller cancellation, and former-endpoint reply rejected after revoke.");
    await ResponsesTests.Run(owned.FullName);

    Task<AiToolCompletion> ProviderCall() => provider.CompleteWithToolsAsync(revision, ask, specs, null, default);
}
finally
{
    if (owned.Name.StartsWith(Prefix, StringComparison.Ordinal) &&
        owned.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
        (owned.Attributes & FileAttributes.ReparsePoint) == 0)
        owned.Delete(recursive: true);
}

static object Final(string? reason, string? content, AiToolCall[] calls, string role = "assistant", string type = "function") => new
{
    choices = new[] { new { index = 0, finish_reason = reason,
        message = new { role, content, tool_calls = calls.Select(x => new { id = x.Id, type,
            function = new { name = x.Name, arguments = x.ArgumentsJson } }).ToArray() } } }
};
static object Chunk(string? reason, string? content, params object[] calls) =>
    new { choices = new[] { new { index = 0, finish_reason = reason, delta = new { content, tool_calls = calls } } } };
static object ChunkWithRole(string? reason, string role, params object[] calls) =>
    new { choices = new[] { new { index = 0, finish_reason = reason, delta = new { role, tool_calls = calls } } } };
static object Part(int index, string id, string name, string arguments) =>
    new { index, id, type = "function", function = new { name, arguments } };
static string Encoded(string value) => string.Concat(value.Select(c => $"\\u{(int)c:X4}"));
static HttpResponseMessage JsonResponse(object data) =>
    new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
static HttpResponseMessage Sse(params object[] frames) =>
    SseRaw("\uFEFF: fixture\r\n\r\n" + string.Concat(frames.Select(data => "data: " +
        JsonSerializer.Serialize(data, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\r\n\r\n")) + "data: [DONE]\n\n");
static HttpResponseMessage SseRaw(string data)
{
    var content = new StreamContent(new FrameStream(Encoding.UTF8.GetBytes(data)));
    content.Headers.ContentType = new("text/event-stream");
    return new(HttpStatusCode.OK) { Content = content };
}
static void Shape(JsonElement data, params string[] fields) =>
    Check(data.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(fields), "unexpected wire shape");
static void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}
static async Task Reject(Func<Task> call, string code, string? absent = null)
{
    try { await call(); }
    catch (AiProviderException error) when (error.Code == code)
    {
        Check(absent is null || !error.Message.Contains(absent, StringComparison.Ordinal), "provider revealed raw credential");
        return;
    }
    catch (AiProviderException error) { throw new InvalidOperationException("Expected " + code + " but got " + error.Code); }
    throw new InvalidOperationException("Expected provider rejection: " + code);
}
static void RejectLocal(Action call, string code)
{
    try { call(); }
    catch (AiProviderException error) when (error.Code == code) { return; }
    throw new InvalidOperationException("Expected local rejection: " + code);
}
static async Task ExpectCancellation(Task call)
{
    try { await call; }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("Expected cancellation");
}

file sealed class FixtureHandler : HttpMessageHandler
{
    internal Func<CancellationToken, Task<HttpResponseMessage>> Reply { get; set; } = _ => throw new InvalidOperationException("request not expected");
    internal JsonElement? LastBody { get; private set; }
    internal HttpMethod? Method { get; private set; }
    internal Uri? Target { get; private set; }
    internal string? Auth { get; private set; }
    internal string Accept { get; private set; } = "";
    internal int Count { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Count++;
        Method = request.Method;
        Target = request.RequestUri;
        Auth = request.Headers.Authorization?.Parameter;
        Accept = request.Headers.Accept.ToString();
        LastBody = request.Content is { } content ? JsonSerializer.Deserialize<JsonElement>(await content.ReadAsStringAsync(token)) : null;
        return await Reply(token);
    }
}

file sealed class FrameStream(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
        base.ReadAsync(buffer[..Math.Min(buffer.Length, 17)], token);
}
