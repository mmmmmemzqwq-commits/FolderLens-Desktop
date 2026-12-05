using System.Text;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const int MaxAgentMessages = 32;
    private const int MaxToolCalls = 8;
    private const int MaxToolArgumentBytes = 4 * 1024;
    private const int MaxToolDescriptionBytes = 2 * 1024;
    private const int MaxToolName = 64;
    private const string MaskedToolKey = "［已隐藏凭据］"; // Saved keys consist solely of ASCII.

    internal async Task<AiToolCompletion> CompleteWithToolsAsync(string revision, IReadOnlyList<AiAgentMessage> messages,
        IReadOnlyList<AiToolSpec> tools, Action<string>? onDelta, CancellationToken token)
    {
        var record = ReadToolRecord(revision, token);
        bool responses = UsesResponses(record.BaseUrl, record.Model, record.Protocol);
        bool stream = !responses && onDelta is not null;
        var (body, offered) = SerializeToolRequest(record, revision, messages, tools, stream, responses, token);
        _ = ReadToolRecord(revision, token);
        var result = await RequestAsync(record, HttpMethod.Post, responses ? ResponsesPath : CompletionPath,
            body, stream, CompletionTimeout, token,
            (response, stop) => responses ? ParseResponsesAsync(response, revision, record.Key, offered, stop)
                : ParseToolCompletionAsync(response, record.Key, offered, onDelta, stop),
            toolRequest: true).ConfigureAwait(false);
        _ = ReadToolRecord(revision, token); // No former-endpoint tool authorization survives a different app window saving.
        return result;
    }

    internal string SanitizeDiagnosticText(string revision, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var record = ReadToolRecord(revision, default);
        return record.Key is { } key ? value.Replace(key, MaskedToolKey, StringComparison.Ordinal) : value;
    }

    internal AiDiagnosticRedactor CreateDiagnosticRedactor(string revision, CancellationToken token) =>
        new(ReadToolRecord(revision, token).Key);

    private StoredSettings ReadToolRecord(string revision, CancellationToken token)
    {
        var record = ReadAuthorizedRecord(revision, token);
        if (!record.Info.AutoDiagnose)
            throw Fail("diagnostics_disabled", "自主诊断未开启。");
        return record;
    }

    private static (byte[] Body, HashSet<string> Offered) SerializeToolRequest(StoredSettings record, string revision,
        IReadOnlyList<AiAgentMessage> messages, IReadOnlyList<AiToolSpec> tools, bool stream, bool responses, CancellationToken token)
    {
        if (messages is null || messages.Count is < 1 or > MaxAgentMessages || tools is null || tools.Count > MaxToolCalls)
            throw InvalidToolRequest();
        int contentBytes = 0;
        var offered = new HashSet<string>(StringComparer.Ordinal);
        var specs = new List<object>(tools.Count);
        foreach (var spec in tools)
        {
            token.ThrowIfCancellationRequested();
            if (spec is null || !IsToolIdentifier(spec.Name, MaxToolName) || !offered.Add(spec.Name) ||
                string.IsNullOrWhiteSpace(spec.Description) || !FitsBytes(spec.Description, MaxToolDescriptionBytes))
                throw InvalidToolRequest();
            RejectToolKey(spec.Name, record.Key, response: false);
            RejectToolKey(spec.Description, record.Key, response: false);
            var schema = ReadToolObject(spec.ParametersSchemaJson, record.Key, response: false);
            if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
                throw InvalidToolRequest();
            specs.Add(responses
                ? new { type = "function", name = spec.Name, description = spec.Description, parameters = schema, strict = false }
                : new { type = "function", function = new { name = spec.Name, description = spec.Description, parameters = schema } });
        }
        var wireMessages = new List<object>(messages.Count);
        var instructions = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        RejectToolKey(record.Model, record.Key, response: false);
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            if (message is null || message.Role is not ("system" or "user" or "assistant" or "tool") ||
                (message.Role != "tool" && pending.Count != 0) ||
                (message.ResponsesContinuation is not null && (!responses || message.Role != "assistant" ||
                    message.ToolCalls is not { Count: > 0 }))) throw InvalidToolRequest();
            if (message.Content is { } content)
            {
                if (content.Length > MaxContentBytes || (contentBytes += Encoding.UTF8.GetByteCount(content)) > MaxContentBytes)
                    throw ToolRequestTooLarge();
                RejectToolKey(content, record.Key, response: false);
            }
            if (message.Role == "tool")
            {
                if (message.ToolCalls is { Count: > 0 } || message.ToolCallId is not { } id ||
                    !pending.Remove(id, out string? expected) || (message.Name is not null && message.Name != expected) ||
                    string.IsNullOrWhiteSpace(message.Content)) throw InvalidToolRequest();
                // Chat Completions' tool role is linked by tool_call_id, not a model-supplied name.
                wireMessages.Add(responses
                    ? new { type = "function_call_output", call_id = id, output = message.Content }
                    : new { role = "tool", tool_call_id = id, content = message.Content });
            }
            else if (message.ToolCalls is { Count: > 0 } calls)
            {
                if (message.Role != "assistant" || message.ToolCallId is not null || message.Name is not null ||
                    calls.Count > MaxToolCalls) throw InvalidToolRequest();
                var wireCalls = new List<object>(calls.Count);
                foreach (var call in calls)
                {
                    ValidateToolCall(call, record.Key, response: false);
                    if (!seenIds.Add(call.Id)) throw InvalidToolRequest();
                    pending.Add(call.Id, call.Name);
                    contentBytes += Encoding.UTF8.GetByteCount(call.ArgumentsJson);
                    if (contentBytes > MaxContentBytes) throw ToolRequestTooLarge();
                    wireCalls.Add(responses
                        ? new { type = "function_call", call_id = call.Id, name = call.Name, arguments = call.ArgumentsJson }
                        : new { id = call.Id, type = "function", function = new { name = call.Name, arguments = call.ArgumentsJson } });
                }
                if (responses)
                {
                    if (message.ResponsesContinuation is { } continuation)
                    {
                        if (!string.IsNullOrEmpty(message.Content) || !continuation.Matches(revision, calls)) throw InvalidToolRequest();
                        continuation.AppendTo(wireMessages);
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(message.Content))
                            wireMessages.Add(new { role = "assistant", content = message.Content });
                        wireMessages.AddRange(wireCalls);
                    }
                }
                else if (string.IsNullOrEmpty(message.Content))
                    wireMessages.Add(new { role = "assistant", tool_calls = wireCalls });
                else
                    wireMessages.Add(new { role = "assistant", content = message.Content, tool_calls = wireCalls });
            }
            else
            {
                if (message.ToolCallId is not null || message.Name is not null || string.IsNullOrWhiteSpace(message.Content))
                    throw InvalidToolRequest();
                if (responses && message.Role == "system") instructions.Add(message.Content);
                else wireMessages.Add(new { role = message.Role, content = message.Content });
            }
        }
        if (pending.Count != 0) throw InvalidToolRequest();
        byte[] body = responses ? SerializeResponses(record.Model, instructions, wireMessages, specs)
            : specs.Count == 0
            ? JsonSerializer.SerializeToUtf8Bytes(new { model = record.Model, messages = wireMessages, stream })
            : JsonSerializer.SerializeToUtf8Bytes(new { model = record.Model, messages = wireMessages, stream, tools = specs, tool_choice = "auto" });
        if (body.Length > MaxRequestBytes) throw ToolRequestTooLarge();
        return (body, offered);
    }

    private static bool IsToolIdentifier(string? value, int limit) =>
        value is { Length: > 0 } && value.Length <= limit && value.All(IsToolNameCharacter);

    private static bool IsToolNameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private static bool IsStreamPlaceholder(JsonElement element, bool streaming) =>
        streaming && (element.ValueKind == JsonValueKind.Null ||
            (element.ValueKind == JsonValueKind.String && element.GetString() == ""));

    private static bool FitsBytes(string? value, int limit) =>
        value is not null && value.Length <= limit && Encoding.UTF8.GetByteCount(value) <= limit;

    private static void RejectToolKey(string value, string? key, bool response)
    {
        if (key is null || !value.Contains(key, StringComparison.Ordinal) &&
            (!response || key.Length < MinSuspiciousKeyPrefix ||
                !value.Contains(key.AsSpan(0, Math.Min(key.Length, MinSuspiciousKeyPrefix)).ToString(), StringComparison.Ordinal))) return;
        throw response ? InvalidResponse() : Fail("diagnostics_sensitive_data", "发现已保存的 API Key，本轮未发送。");
    }

    private static JsonElement ReadToolObject(string? json, string? key, bool response)
    {
        if (!FitsBytes(json, MaxToolArgumentBytes))
            throw response ? ResponseTooLarge() : ToolRequestTooLarge();
        RejectToolKey(json!, key, response);
        try
        {
            using var parsed = JsonDocument.Parse(json!, new JsonDocumentOptions { MaxDepth = 8 });
            RequireUniqueObject(parsed.RootElement, response);
            ValidateFields(parsed.RootElement);
            return parsed.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw response ? InvalidResponse() : InvalidToolRequest();
        }

        void ValidateFields(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    RequireUniqueObject(element, response);
                    foreach (var property in element.EnumerateObject())
                    {
                        RejectToolKey(property.Name, key, response);
                        ValidateFields(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var value in element.EnumerateArray()) ValidateFields(value);
                    break;
                case JsonValueKind.String:
                    RejectToolKey(element.GetString()!, key, response);
                    break;
            }
        }
    }

    private static void RequireUniqueObject(JsonElement value, bool response)
    {
        if (value.ValueKind != JsonValueKind.Object) throw response ? InvalidResponse() : InvalidToolRequest();
        HashSet<string> fields = new(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!fields.Add(field.Name)) throw response ? InvalidResponse() : InvalidToolRequest();
    }

    private static void ValidateToolCall(AiToolCall call, string? key, bool response)
    {
        if (call is null || !AiToolCall.IsValidId(call.Id) || !IsToolIdentifier(call.Name, MaxToolName))
            throw response ? InvalidResponse() : InvalidToolRequest();
        RejectToolKey(call.Id, key, response);
        RejectToolKey(call.Name, key, response);
        _ = ReadToolObject(call.ArgumentsJson, key, response);
    }

    private static async Task<AiToolCompletion> ParseToolResponseAsync(HttpResponseMessage response, ToolReply assembled,
        CancellationToken token)
    {
        var body = await ReadBoundedResponseAsync(response, token).ConfigureAwait(false);
        try { assembled.Consume(body, token); return assembled.Finish(token); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { throw InvalidResponse(); }
    }

    private sealed class ToolReply(string? key, HashSet<string> offered, Action<string>? onDelta)
    {
        private readonly StreamingAnswer answer = new(key, offered.Count == 0 ? onDelta : null);
        private readonly PartialCall?[] partial = new PartialCall?[MaxToolCalls];
        private int count;
        private string? finish;

        internal void Consume(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 16 });
            Read(json.RootElement, streaming: false, token);
        }

        internal void Consume(string data, CancellationToken token)
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 16 });
            Read(json.RootElement, streaming: true, token);
        }

        private void Read(JsonElement document, bool streaming, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequireUniqueObject(document, response: true);
            if (!document.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                throw InvalidResponse();
            if (streaming && choices.GetArrayLength() == 0) return; // Usage-only frame.
            if (choices.GetArrayLength() != 1 || finish is not null) throw IncompleteResponse();
            var choice = choices[0];
            RequireUniqueObject(choice, response: true);
            if (choice.TryGetProperty("index", out var index) && (index.ValueKind != JsonValueKind.Number ||
                !index.TryGetInt32(out int selected) || selected != 0)) throw InvalidResponse();
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind != JsonValueKind.Null)
            {
                finish = reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
                if (finish is not ("stop" or "length" or "tool_calls")) throw IncompleteResponse();
            }
            if (!choice.TryGetProperty(streaming ? "delta" : "message", out var message))
            {
                if (streaming && finish is not null) return;
                throw InvalidResponse();
            }
            RequireUniqueObject(message, response: true);
            if ((message.TryGetProperty("role", out var role) && !IsStreamPlaceholder(role, streaming) &&
                (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant")) ||
                (message.TryGetProperty("function_call", out var oldCall) && oldCall.ValueKind != JsonValueKind.Null))
                throw InvalidResponse();
            if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
            {
                if (content.ValueKind != JsonValueKind.String) throw InvalidResponse();
                answer.Append(content.GetString()!, token);
            }
            if (!message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind == JsonValueKind.Null) return;
            if (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() > MaxToolCalls ||
                calls.GetArrayLength() > 0 && offered.Count == 0) throw InvalidResponse();
            int implicitIndex = 0;
            var seenIndices = new HashSet<int>();
            foreach (var call in calls.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                RequireUniqueObject(call, response: true);
                int callIndex = implicitIndex++;
                if (streaming && (!call.TryGetProperty("index", out var field) || field.ValueKind != JsonValueKind.Number ||
                    !field.TryGetInt32(out callIndex))) throw InvalidResponse();
                if (callIndex < 0 || callIndex >= MaxToolCalls || !seenIndices.Add(callIndex)) throw InvalidResponse();
                if (partial[callIndex] is not { } combined)
                {
                    combined = partial[callIndex] = new();
                    count++;
                }
                combined.Read(call, streaming);
            }
        }

        internal AiToolCompletion Finish(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (finish is null || (count == 0 && finish == "tool_calls") || (count > 0 && finish == "length"))
                throw IncompleteResponse();
            var calls = new AiToolCall[count];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                var combined = partial[i] ?? throw IncompleteResponse();
                AiToolCall call = new(combined.Id.ToString(), combined.Name.ToString(), combined.Args.ToString());
                ValidateToolCall(call, key, response: true);
                if (!ids.Add(call.Id) || !offered.Contains(call.Name)) throw InvalidResponse();
                calls[i] = call;
            }
            // Some compatible gateways use STOP despite a complete tool call list.
            return new(answer.FinishText(finish == "length", permitEmpty: count > 0, token),
                Array.AsReadOnly(calls), finish == "length");
        }
    }

    private sealed class PartialCall
    {
        internal readonly StringBuilder Id = new(), Name = new(), Args = new();
        private int argsBytes;

        internal void Read(JsonElement call, bool streaming)
        {
            if (call.TryGetProperty("type", out var type) && !IsStreamPlaceholder(type, streaming))
            {
                if (type.ValueKind != JsonValueKind.String || type.GetString() != "function") throw InvalidResponse();
            }
            else if (!streaming) throw InvalidResponse();
            Append(call, "id", Id, AiToolCall.MaxIdLength, streaming, callId: true);
            if (!call.TryGetProperty("function", out var fn) || (streaming && fn.ValueKind == JsonValueKind.Null))
            {
                if (streaming) return;
                throw InvalidResponse();
            }
            RequireUniqueObject(fn, response: true);
            Append(fn, "name", Name, MaxToolName, streaming);
            if (fn.TryGetProperty("arguments", out var arg) && arg.ValueKind == JsonValueKind.String)
            {
                string text = arg.GetString()!;
                argsBytes += Encoding.UTF8.GetByteCount(text);
                if (argsBytes > MaxToolArgumentBytes) throw ResponseTooLarge();
                Args.Append(text);
            }
            else if (!streaming || arg.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) throw InvalidResponse();
        }

        private static void Append(JsonElement data, string field, StringBuilder target, int limit, bool streaming, bool callId = false)
        {
            if (!data.TryGetProperty(field, out var delta) || (streaming && delta.ValueKind == JsonValueKind.Null))
            {
                if (streaming) return;
                throw InvalidResponse();
            }
            if (delta.ValueKind != JsonValueKind.String) throw InvalidResponse();
            string text = delta.GetString()!;
            if (target.Length + text.Length > limit || !text.All(callId ? AiToolCall.IsIdCharacter : IsToolNameCharacter))
                throw InvalidResponse();
            target.Append(text);
        }
    }

    private static AiProviderException InvalidToolRequest() =>
        Fail("invalid_messages", "工具调用输入不符合要求，本轮未发送。");

    private static AiProviderException ToolRequestTooLarge() =>
        Fail("request_too_large", "工具调用输入过大，本轮未发送。");
}
