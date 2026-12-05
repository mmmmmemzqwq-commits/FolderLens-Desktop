using System.Text;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const string ResponsesPath = "/responses";
    private const int MaxResponseItems = 32;

    private static bool UsesResponses(string baseUrl, string model, string protocol)
    {
        if (protocol == "responses") return true;
        if (protocol != "auto") return false;
        var uri = new Uri(baseUrl, UriKind.Absolute);
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            string.Equals(uri.IdnHost, "api.openai.com", StringComparison.OrdinalIgnoreCase) &&
            (model.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("gpt-6", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("o4", StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] SerializeResponses(string model, List<string> system, List<object> input, List<object> tools)
    {
        var request = new Dictionary<string, object>
        {
            ["model"] = model,
            ["input"] = input,
            ["store"] = false,
            ["stream"] = false,
            // Stateless OpenAI returns encrypted reasoning without an include on newer models.
            // Older reasoning models opt into the same opaque context via include.
            ["include"] = new[] { "reasoning.encrypted_content" }
        };
        if (system.Count > 0) request["instructions"] = string.Join("\n\n", system);
        if (tools.Count > 0)
        {
            request["tools"] = tools;
            request["tool_choice"] = "auto";
        }
        return JsonSerializer.SerializeToUtf8Bytes(request);
    }

    private static async Task<AiToolCompletion> ParseResponsesAsync(HttpResponseMessage response, string revision,
        string? key, HashSet<string> offered, CancellationToken token)
    {
        var body = await ReadBoundedResponseAsync(response, token).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            RequireUniqueObject(root, response: true);
            string? status = ReadResponseString(root, "status");
            bool truncated = false;
            if (status == "incomplete" && root.TryGetProperty("incomplete_details", out var details))
            {
                RequireUniqueObject(details, response: true);
                truncated = ReadResponseString(details, "reason") == "max_output_tokens";
            }
            if (status != "completed" && !truncated ||
                root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw IncompleteResponse();
            if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array ||
                output.GetArrayLength() is < 1 or > MaxResponseItems) throw InvalidResponsesResult();

            var answer = new StreamingAnswer(key, null);
            var textEvidence = new StringBuilder();
            var used = new HashSet<string>(StringComparer.Ordinal);
            var replayIds = new HashSet<string>(StringComparer.Ordinal);
            var calls = new List<AiToolCall>();
            var replay = new List<Dictionary<string, object>>();
            foreach (var item in output.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                RequireUniqueObject(item, response: true);
                var type = ReadResponseString(item, "type");
                var itemStatus = ReadResponseString(item, "status");
                if (itemStatus is not (null or "completed") && !(truncated && itemStatus == "incomplete"))
                    throw IncompleteResponse();
                var id = ReadResponseString(item, "id");
                if (id is not null)
                {
                    if (!AiToolCall.IsValidId(id) || !replayIds.Add(id)) throw InvalidResponsesResult();
                    RejectToolKey(id, key, response: true);
                }
                if (type is null) throw InvalidResponsesResult();
                var next = new Dictionary<string, object> { ["type"] = type };
                if (id is not null) next["id"] = id;
                if (itemStatus is not null) next["status"] = itemStatus;
                switch (type)
                {
                    case "function_call":
                        if (truncated || offered.Count == 0 || calls.Count == MaxToolCalls) throw InvalidResponsesResult();
                        string callId = ReadResponseString(item, "call_id") ?? throw InvalidResponsesResult();
                        string name = ReadResponseString(item, "name") ?? throw InvalidResponsesResult();
                        string arguments = ReadResponseString(item, "arguments") ?? throw InvalidResponsesResult();
                        var call = new AiToolCall(callId, name, arguments);
                        ValidateToolCall(call, key, response: true);
                        if (!offered.Contains(name) || !used.Add(callId)) throw InvalidResponsesResult();
                        calls.Add(call);
                        next["call_id"] = callId;
                        next["name"] = name;
                        next["arguments"] = arguments;
                        break;
                    case "message":
                        if (ReadResponseString(item, "role") != "assistant" ||
                            !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
                            content.GetArrayLength() is < 1 or > MaxResponseItems) throw InvalidResponsesResult();
                        var clean = new List<object>();
                        foreach (var part in content.EnumerateArray())
                        {
                            RequireUniqueObject(part, response: true);
                            if (ReadResponseString(part, "type") != "output_text") throw IncompleteResponse();
                            string value = ReadResponseString(part, "text") ?? throw InvalidResponsesResult();
                            answer.Append(value, token);
                            if (key is not null) textEvidence.Append(value);
                            // Do not replay annotation/URL fields or model-supplied extensions.
                            clean.Add(new { type = "output_text", text = value, annotations = Array.Empty<object>() });
                        }
                        next["role"] = "assistant";
                        next["content"] = clean;
                        if (ReadResponseString(item, "phase") is { } phase)
                        {
                            if (phase is not ("commentary" or "final_answer")) throw InvalidResponsesResult();
                            next["phase"] = phase;
                        }
                        break;
                    case "reasoning":
                        if (ReadResponseString(item, "encrypted_content") is not { } opaque)
                            continue; // Never preserve unencrypted reasoning or summaries.
                        string unpadded = opaque.TrimEnd('=');
                        if (id is null || opaque.Length is 0 or > MaxResponseBytes || unpadded.Length == 0 ||
                            opaque.Length - unpadded.Length > 2 ||
                            !unpadded.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '/'))
                            throw InvalidResponsesResult();
                        RejectToolKey(opaque, key, response: true);
                        next["encrypted_content"] = opaque;
                        next["summary"] = Array.Empty<object>();
                        break;
                    default:
                        throw InvalidResponsesResult();
                }
                replay.Add(next);
            }

            // Extra guard for raw replay: the display parser's trailing-fragment
            // withholding alone does not make untouched output items safe to resend.
            if (key is not null && calls.Count > 0) RejectToolKey(textEvidence.ToString(), key, response: true);
            string? text = answer.FinishText(truncated, permitEmpty: calls.Count > 0, token);
            var readonlyCalls = calls.AsReadOnly();
            return new(text, readonlyCalls, truncated)
            {
                ResponsesContinuation = calls.Count == 0 ? null :
                    new(revision, readonlyCalls, replay.Select(item => JsonSerializer.SerializeToElement(item)).ToArray())
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidResponsesResult();
        }
    }

    private static string? ReadResponseString(JsonElement element, string key) =>
        !element.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null ? null :
        field.ValueKind == JsonValueKind.String ? field.GetString() : throw InvalidResponsesResult();

    private static AiProviderException InvalidResponsesResult() =>
        Fail("invalid_response", "API 未返回可用的 Responses 工具结果。请检查地址和模型是否兼容。");
}
