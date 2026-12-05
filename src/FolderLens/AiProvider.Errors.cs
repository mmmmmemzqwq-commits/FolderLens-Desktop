using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const int MaxErrorBytes = 4 * 1024, MaxProviderDetail = 160;
    private static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex EscapedCharacter = ErrorPattern(@"\\(?:u([a-f\d]{4})|x([a-f\d]{2}))");
    private static readonly Regex HtmlTag = ErrorPattern("<[^<>]*>");
    private static readonly Regex ErrorUrl = ErrorPattern("""(?:\b(?:[a-z][a-z0-9+.-]*://|www\.|mailto:)|(?<!:)//(?=[a-z0-9]))[^\s<>"'`，。！？、；（）【】]+""");
    private static readonly Regex OthersCredentials = ErrorPattern("""(?:\bbearer\s+|\b(?:api[ _-]?key|access[ _-]?token|password|secret)\b\s*[:=]\s*)["']?[^\s<>"'`,，;；]+|\b(?:sk-|ghp_|github_pat_|eyJ)[a-z0-9_.\-*]{8,}""");
    private static readonly Regex NestedToolError = ErrorPattern("""(?:\b(?:tools|functions|tool_choice|function_call)\s*(?:\[|\.)\s*\w|\bschema\b|additionalProperties|\b(?:invalid|unsupported)\s+value\b|no extra (?:fields|properties)|架构|参数值)""");
    private static readonly Regex ReasoningToolOption = ErrorPattern("""\b(?:tools?|(?:function|tool)[ _-]call(?:s|ing)?)\b""");
    private static readonly Regex ReasoningOption = ErrorPattern("""\breasoning[_ ]effort\b""");
    private const string ReasoningConflictHint = "此模型的推理工具调用与 Chat Completions 不兼容。若当前服务支持，请在「设置 → AI 助手配置 → 接口协议」切换到 OpenAI Responses API。";
    private const string ToolFeature = "(?:tools|tool_choice|functions|function_call|tool_calling|function_calling|tool calls?|(?:tools?|functions?)[ -]calling)";
    private static readonly Regex DirectToolUnsupported = ErrorPattern($$"""
        (?x)(?:
        \b(?:does\s+not|doesn['’]t|do\s+not|cannot|can['’]t)\s+(?:support|accept)\s+['"`]?{{ToolFeature}}['"`]?(?=\s*(?:$|[.,;!?]|(?:with|for|on|by)\s+(?:(?:this|that|the|current|selected)\s+)*(?:model|endpoint|api|provider)\b))
        | \b{{ToolFeature}}['"`]?\s+(?:(?:is|are)\s+)?(?:not\s+supported|unsupported)(?=\s*(?:$|[.,;!?]|(?:with|for|on|by)\s+(?:(?:this|that|the|current|selected)\s+)*(?:model|endpoint|api|provider)\b))
        | \b(?:unrecognized|unknown|unsupported)\s+(?:request\s+)?(?:parameter|argument)(?:\s+supplied)?\s*:\s*['"`]?{{ToolFeature}}['"`]?(?=\s*(?:$|[.,;!?]))
        | (?:模型|接口|服务)(?:目前|当前|暂时)?(?:不支持|不接受)\s*(?:工具调用|函数调用|工具选择|{{ToolFeature}})
        )
        """);

    private sealed record ErrorFields(string? Code, string? Type, string? Param, string? Message);

    private static async Task<AiProviderException> ReadStatusFailureAsync(HttpResponseMessage response, string? key,
        bool toolRequest, bool chatCompletion, CancellationToken token)
    {
        var fallback = StatusFailure(response.StatusCode);
        var fields = await ReadErrorFieldsAsync(response.Content, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (fields is null || (int)response.StatusCode is not (400 or 415 or 422)) return fallback;
        try
        {
            string? message = fields.Message is null ? null : NormalizeErrorText(fields.Message);
            var failure = toolRequest && chatCompletion && message is not null && IsReasoningToolConflict(fields, message)
                ? Fail("reasoning_tool_protocol", ReasoningConflictHint)
                : toolRequest && IsExplicitToolRejection(fields, message)
                    ? Fail("tools_unsupported", "当前模型或接口不支持工具调用。请尝试支持 Function Calling 的 gpt-4o、gpt-4.1-mini，或服务仍提供的 deepseek-chat。")
                    : fallback;
            string? summary = ScrubErrorDetail(message, key);
            if (summary is null) return failure;
            return new(failure.Code, failure.Message + " 服务提示：" + summary) { SafeProviderDetail = summary };
        }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
        {
            return fallback;
        }
    }

    private static bool IsReasoningToolConflict(ErrorFields fields, string message) =>
        ReasoningToolOption.IsMatch(message) && (ReasoningOption.IsMatch(message) ||
            string.Equals(fields.Param, "reasoning_effort", StringComparison.OrdinalIgnoreCase)) &&
        (message.Contains("/responses", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("incompatible", StringComparison.OrdinalIgnoreCase));

    private static async Task<ErrorFields?> ReadErrorFieldsAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is > MaxErrorBytes) return null;
        using var budget = new CancellationTokenSource(ErrorBodyTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            byte[] bytes = new byte[MaxErrorBytes];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(offset), deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
            }
            // With no Content-Length, reading exactly 4 KiB cannot prove the JSON is complete.
            if (offset == 0 || (offset == bytes.Length && content.Headers.ContentLength != offset)) return null;
            var payload = bytes.AsMemory(0, offset);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            JsonElement error = default;
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (!field.NameEquals("error")) continue;
                if (error.ValueKind != JsonValueKind.Undefined || field.Value.ValueKind != JsonValueKind.Object) return null;
                error = field.Value;
            }
            if (error.ValueKind == JsonValueKind.Undefined) return null;
            var data = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var field in error.EnumerateObject())
            {
                if (field.Name is not ("code" or "type" or "param" or "message")) continue;
                // Some providers use a numeric error code; only textual fields carry diagnostics.
                if (!data.TryAdd(field.Name, field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() : null))
                    return null;
            }
            return new(data.GetValueOrDefault("code"), data.GetValueOrDefault("type"),
                data.GetValueOrDefault("param"), data.GetValueOrDefault("message"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or HttpRequestException or
            SocketException or NotSupportedException) { return null; }
    }

    private static bool IsExplicitToolRejection(ErrorFields fields, string? message)
    {
        var param = fields.Param?.Trim().ToLowerInvariant();
        bool toolParam = param is "tools" or "tool_choice" or "functions" or "function_call" or "tool_calls" or
            "function_calling" or "tool_calling";
        // Schema validation and unsupported enum values are distinct from an unavailable tool protocol.
        if ((param is { Length: > 0 } && !toolParam) || (message is not null && NestedToolError.IsMatch(message))) return false;
        if (message is not null && DirectToolUnsupported.IsMatch(message)) return true;
        var code = fields.Code?.Trim().ToLowerInvariant();
        var type = fields.Type?.Trim().ToLowerInvariant();
        // A root-level unsupported-parameter code is sufficient only when it
        // doesn't come with text that could describe a conflicting option/value.
        return ToolCapabilityCode(code) || ToolCapabilityCode(type) || (toolParam && string.IsNullOrWhiteSpace(message) &&
            (code is "unsupported_parameter" or "unrecognized_request_argument" or "unknown_parameter" || type == "unsupported_parameter"));
    }

    private static bool ToolCapabilityCode(string? code) => code is "tools_unsupported" or "unsupported_tools" or
        "tool_calling_not_supported" or "function_calling_not_supported" or "unsupported_tool_choice";

    private static string NormalizeErrorText(string value)
    {
        for (int count = 0; count < 3; count++)
        {
            string decoded = EscapedCharacter.Replace(Uri.UnescapeDataString(WebUtility.HtmlDecode(value)), match =>
                ((char)int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value,
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            if (decoded == value) break;
            value = decoded;
        }
        var text = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (text.Length > 0 && text[^1] != ' ') text.Append(' ');
            }
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned))
                text.Append(rune.ToString());
        }
        return text.ToString().Trim();
    }

    private static string? ScrubErrorDetail(string? message, string? key)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        string summary = HtmlTag.Replace(message, "");
        if (key is not null)
        {
            summary = summary.Replace(key, "［已隐藏凭据］", StringComparison.OrdinalIgnoreCase);
            if (key.Length >= 8)
            {
                byte[] ascii = Encoding.ASCII.GetBytes(key);
                try
                {
                    string encoded = Convert.ToBase64String(ascii);
                    string urlEncoded = encoded.Replace('+', '-').Replace('/', '_');
                    summary = summary.Replace(encoded, "［已隐藏凭据］", StringComparison.Ordinal)
                        .Replace(urlEncoded, "［已隐藏凭据］", StringComparison.Ordinal)
                        .Replace(encoded.TrimEnd('='), "［已隐藏凭据］", StringComparison.Ordinal)
                        .Replace(urlEncoded.TrimEnd('='), "［已隐藏凭据］", StringComparison.Ordinal)
                        .Replace(Convert.ToHexString(ascii), "［已隐藏凭据］", StringComparison.OrdinalIgnoreCase);
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(ascii); }
            }
            // If markup or inserted separators obscured a credential after cleaning,
            // drop the detail altogether rather than guessing where to redact it.
            var compact = new string(summary.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            if (compact.Contains(key, StringComparison.OrdinalIgnoreCase)) return null;
        }
        summary = ErrorUrl.Replace(summary, "［链接已移除］");
        summary = OthersCredentials.Replace(summary, "［已隐藏凭据］");
        summary = summary.Replace('<', ' ').Replace('>', ' ').Trim();
        if (summary.Length <= MaxProviderDetail) return summary.Length > 0 ? summary : null;
        int take = char.IsHighSurrogate(summary[MaxProviderDetail - 2]) ? MaxProviderDetail - 2 : MaxProviderDetail - 1;
        return summary[..take].TrimEnd() + "…";
    }

    private static Regex ErrorPattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
}
