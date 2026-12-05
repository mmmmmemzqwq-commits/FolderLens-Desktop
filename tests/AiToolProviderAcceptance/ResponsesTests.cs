using System.Net;
using System.Text;
using System.Text.Json;
using FolderLens;

internal static class ResponsesTests
{
    private const string Key = "q7x9Y2Qa6p-fixture-only-responses-not-valid";
    private const string Name = "get_system_overview";
    private const string Note = "只读诊断。";
    private const string Opaque = "gAAAA_stateless-fixture-context_86p==";
    private const string Local = "【本机只读观测数据】合成元数据";
    private const string Discard = "only opaque replay may be retained";
    private static readonly AiToolCall Tool = new("call.fixture:one", Name, """{"sample":null}""");
    private static readonly AiAgentMessage[] Ask = [new("system", Note), new("user", "读取样本概况")];
    private static readonly AiToolSpec[] Specs =
        [new(Name, "只读概况", """{"type":"object","properties":{"sample":{"type":"string"}}}""")];

    public static async Task Run(string directory)
    {
        using var fixture = new Handler();
        using var provider = new AiProvider(Path.Combine(directory, "responses.bin"), fixture);
        string revision = Save("https://api.openai.com/v1", "gpt-6.2-sol", "auto");
        var preview = new List<string>();
        fixture.Result = Response(Output(Reasoning(Opaque), Message("请稍候。", phase: "commentary"), Function()));
        var initial = await provider.CompleteWithToolsAsync(revision, Ask, Specs, preview.Add, default);
        Check(initial is { Text: "请稍候。", IsTruncated: false, ResponsesContinuation: not null } &&
            initial.ToolCalls.SequenceEqual([Tool]) && preview.Count == 0, "Responses parses tool call and does not stream unreviewed text");
        var first = fixture.Body;
        Check(fixture.Uri == "https://api.openai.com/v1/responses" && fixture.Auth == Key &&
            fixture.Accept == "application/json" && !first.GetRawText().Contains(Key, StringComparison.Ordinal),
            "the exact official endpoint auto-routes, same credentials stay in Authorization");
        Check(first.GetProperty("model").GetString() == "gpt-6.2-sol" &&
            first.GetProperty("instructions").GetString() == Note &&
            first.GetProperty("input")[0].GetProperty("role").GetString() == "user" &&
            first.GetProperty("input").GetArrayLength() == 1 && first.GetProperty("tool_choice").GetString() == "auto" &&
            !first.GetProperty("store").GetBoolean() && !first.GetProperty("stream").GetBoolean() &&
            !first.TryGetProperty("reasoning_effort", out _) && !first.TryGetProperty("previous_response_id", out _),
            "nonstreaming and stateless without disabling reasoning or mixing instructions into user messages");
        var flat = first.GetProperty("tools")[0];
        Check(flat.GetProperty("type").GetString() == "function" && flat.GetProperty("name").GetString() == Name &&
            flat.GetProperty("parameters").GetProperty("properties").TryGetProperty("sample", out _) &&
            !flat.GetProperty("strict").GetBoolean() && !flat.TryGetProperty("function", out _),
            "flat tools preserve optional parameters; native validation still applies");

        var history = Ask.Concat(new AiAgentMessage[]
        {
            new("assistant", null, initial.ToolCalls) { ResponsesContinuation = initial.ResponsesContinuation },
            new("tool", Local, ToolCallId: Tool.Id, Name: Tool.Name)
        }).ToArray();
        fixture.Result = Response(Output(Message("本机数据只读。", phase: "final_answer", another: "已完成。")));
        var completed = await provider.CompleteWithToolsAsync(revision, history, [], null, default);
        var terminal = fixture.Body;
        var input = terminal.GetProperty("input");
        Check(completed is { Text: "本机数据只读。已完成。", ToolCalls.Count: 0, ResponsesContinuation: null } &&
            input.GetArrayLength() == 5 && !terminal.TryGetProperty("tools", out _) && !terminal.TryGetProperty("tool_choice", out _),
            "ordered terminal Responses transcript, concatenated text and tool calls disabled");
        Check(input[1].GetProperty("id").GetString() == "rs_one" &&
            input[1].GetProperty("encrypted_content").GetString() == Opaque &&
            input[1].GetProperty("summary").GetArrayLength() == 0 &&
            input[2].GetProperty("phase").GetString() == "commentary" &&
            input[3].GetProperty("id").GetString() == "fc_one" &&
            input[3].GetProperty("call_id").GetString() == Tool.Id &&
            input[3].GetProperty("arguments").GetString() == Tool.ArgumentsJson &&
            input[4].GetProperty("type").GetString() == "function_call_output" &&
            input[4].GetProperty("call_id").GetString() == Tool.Id &&
            input[4].GetProperty("output").GetString() == Local &&
            !terminal.GetRawText().Contains(Discard, StringComparison.Ordinal),
            "only vetted Responses output items replay; summaries, annotations and unknown fields are stripped");
        Check(!JsonSerializer.Serialize(initial).Contains(Opaque, StringComparison.Ordinal), "reasoning context is native and not serializable");

        int count = fixture.Count;
        var mismatched = history.ToArray();
        mismatched[2] = mismatched[2] with { ToolCalls = [Tool with { Name = "list_installed_apps" }] };
        mismatched[3] = mismatched[3] with { Name = "list_installed_apps" };
        await Reject(() => provider.CompleteWithToolsAsync(revision, mismatched, [], null, default), "invalid_messages");
        Check(fixture.Count == count, "ordering and authorized call identity cannot be replaced for replay");
        Console.WriteLine("PASS OpenAI reasoning-family routing, flat tools, stateless validated reasoning replay and output_text.");

        foreach (object candidate in new object[]
        {
            Output(Function() with { call_id = "call/bad" }),
            Output(Function() with { name = "not_offered" }),
            Output(Function() with { arguments = """{"a":1,"a":2}""" }),
            Output(Function() with { call_id = Key }),
            Output(Function() with { arguments = JsonSerializer.Serialize(new { nested = new[] { Key } }) }),
            Output(Function(), Function()),
            Output(Reasoning(Key), Function()),
            Output(Message(Key[..13], "commentary", Key[13..]), Function()),
            Output(Message(Key[..10], "commentary"), Function()),
            Output(new { type = "unoffered_native_tool", id = "bad" }),
            Output(new { type = "message", role = "user", content = new[] { new { type = "output_text", text = "spoof" } } }),
            Output(Message("not finalized") with { status = "in_progress" }),
            new { status = "incomplete", incomplete_details = new { reason = "max_output_tokens" }, output = new[] { Function() } }
        })
        {
            fixture.Result = Response(candidate);
            await Reject(() => provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default),
                "invalid_response", "incomplete_response");
        }
        fixture.Result = Response(new
        {
            status = "incomplete",
            incomplete_details = new { reason = "max_output_tokens" },
            output = new[] { Message("有限文本") with { status = "incomplete" } }
        });
        Check(await provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default)
            is { Text: "有限文本", IsTruncated: true, ToolCalls.Count: 0 }, "explicit output limit exposes only bounded terminal text");
        fixture.Result = Response(Output(Message(new string('x', 32 * 1024 + 1))));
        await Reject(() => provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default), "response_too_large");
        Console.WriteLine("PASS Responses fails closed on unknown tools, malformed/partial calls, oversized output and credentials.");

        fixture.Result = ChatText();
        Check(await provider.CompleteAsync(revision, [new("user", "ordinary diagnostic-disabled chat")] , default) == "兼容对话。" &&
            fixture.Uri == "https://api.openai.com/v1/chat/completions", "ordinary completions are unchanged on official model");
        foreach (var (url, model, protocol) in new[]
        {
            ("https://api.openai.com/v1", "gpt-4.1-mini", "auto"),
            ("https://api.openai.com.gateway.invalid/v1", "gpt-6.2-sol", "auto"),
            ("https://gateway.invalid/compat/v1", "gpt-5-mini", "auto"),
            ("https://api.openai.com:9443/v1", "gpt-6.2-sol", "auto"),
            ("https://api.openai.com/v1", "gpt-6.2-sol", "chat")
        })
        {
            revision = Save(url, model, protocol);
            await provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default);
            Check(fixture.Uri == url + "/chat/completions" && !fixture.Body.TryGetProperty("reasoning_effort", out _),
                "automatic routing does not switch gateways or allow a hidden reasoning downgrade");
        }
        revision = Save("https://gateway.invalid/compat/v1", "gpt-6.2-sol", "auto");
        fixture.Result = Response(new
        {
            error = new { message = "Function tools with reasoning_effort are not supported in /v1/chat/completions. Use /v1/responses. " + Key }
        }, HttpStatusCode.BadRequest);
        count = fixture.Count;
        var notice = await Reject(() => provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default), "reasoning_tool_protocol");
        Check(fixture.Count == count + 1 && notice.Message.Contains("OpenAI Responses API", StringComparison.Ordinal) &&
            !notice.Message.Contains(Key, StringComparison.Ordinal), "sanitized compatibility hint, no automatic retries");
        revision = Save("https://gateway.invalid/compat/v1", "gpt-6.2-sol", "responses");
        fixture.Result = Response(Output(Message("兼容网关。")));
        Check((await provider.CompleteWithToolsAsync(revision, Ask, Specs, null, default)).Text == "兼容网关。" &&
            fixture.Uri == "https://gateway.invalid/compat/v1/responses", "explicit override stays within selected gateway");
        count = fixture.Count;
        await Reject(() => provider.CompleteWithToolsAsync(revision, history, [], null, default), "invalid_messages");
        Check(fixture.Count == count, "continuation cannot be sent to new settings revision or different endpoint");
        Console.WriteLine("PASS gateway routing stays on configured endpoint; reasoning conflict hint; no raw keys, retry or former-endpoint replay.");

        string Save(string url, string model, string protocol)
        {
            var settings = provider.Save(provider.Get().Revision, url, model, "set", Key, protocol);
            return provider.ConfigureDiagnostics(settings.Revision, true, true).Revision;
        }
    }

    private sealed record FunctionFixture(string type, string id, string call_id, string name, string arguments, string status);
    private sealed record MessageFixture(string type, string id, string role, object[] content, string? phase, string status);
    private static FunctionFixture Function() => new("function_call", "fc_one", Tool.Id, Tool.Name, Tool.ArgumentsJson, "completed");
    private static MessageFixture Message(string text, string? phase = null, string? another = null) =>
        new("message", "msg_one", "assistant", another is null ? [Part(text)] : [Part(text), Part(another)], phase, "completed");
    private static object Part(string text) => new { type = "output_text", text, annotations = new[] { new { secret = Discard } } };
    private static object Reasoning(string opaque) => new { type = "reasoning", id = "rs_one", encrypted_content = opaque,
        summary = new[] { new { type = "summary_text", text = Discard } }, extension = Discard };
    private static object Output(params object[] output) => new { status = "completed", output };
    private static (HttpStatusCode, string) Response(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        (status, JsonSerializer.Serialize(value));
    private static (HttpStatusCode, string) ChatText() =>
        Response(new { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = "兼容对话。" } } } });

    private static async Task<AiProviderException> Reject(Func<Task> request, params string[] codes)
    {
        try { await request(); }
        catch (AiProviderException failure) when (codes.Contains(failure.Code) &&
            !failure.Message.Contains(Key, StringComparison.Ordinal)) { return failure; }
        throw new InvalidOperationException("Expected rejected response: " + string.Join(", ", codes));
    }

    private static void Check(bool valid, string description)
    {
        if (!valid) throw new InvalidOperationException(description);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal (HttpStatusCode Status, string Json) Result;
        internal string? Uri, Auth, Accept;
        internal JsonElement Body;
        internal int Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Uri = request.RequestUri?.AbsoluteUri;
            Auth = request.Headers.Authorization?.Parameter;
            Accept = request.Headers.Accept.ToString();
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Body = body.RootElement.Clone();
            return new(Result.Status) { Content = new StringContent(Result.Json, Encoding.UTF8, "application/json") };
        }
    }
}
