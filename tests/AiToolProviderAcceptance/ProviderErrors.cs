using System.Net;
using System.Text;
using System.Text.Json;
using FolderLens;

internal static class ProviderErrorAcceptance
{
    internal static async Task VerifyAsync(Func<Task<AiToolCompletion>> call, Action<HttpResponseMessage> respond,
        Func<int> requestCount, string key)
    {
        using (var specific = Error(400, "unsupported_parameter", "invalid_request_error", "tools",
            "Unsupported parameter: 'tools' is not supported with this model."))
        {
            string notice = await Reject(specific, "tools_unsupported");
            Check(notice.Contains("not supported with this model", StringComparison.Ordinal) &&
                notice.Contains("gpt-4.1-mini", StringComparison.Ordinal), "an explicit tools capability error should keep its sanitized reason and guidance");
        }
        using (var unsupported = Error(422, null, "invalid_request_error", null, "This model does not support function calling."))
            Check((await Reject(unsupported, "tools_unsupported")).Contains("function calling", StringComparison.Ordinal), "an explicit message qualifies without a param");

        using (var schema = Error(400, "unsupported_parameter", "invalid_request_error", "tools[0].function.parameters.additionalProperties",
            "Invalid schema for function 'sample': additionalProperties is not supported."))
            Check((await Reject(schema, "invalid_request")).Contains("additionalProperties", StringComparison.Ordinal), "nested schema errors are not tool capability failures");

        using (var choice = Error(400, "invalid_value", "invalid_request_error", "tool_choice", "Unsupported value: 'forced' for parameter 'tool_choice'."))
            Check((await Reject(choice, "invalid_request")).Contains("Unsupported value", StringComparison.Ordinal), "unsupported choice value is not an unsupported feature");

        using (var conflict = Error(400, "unsupported_parameter", "invalid_request_error", "tool_choice", "tool_choice is not supported with parallel_tool_calls enabled."))
            Check((await Reject(conflict, "invalid_request")).Contains("parallel_tool_calls", StringComparison.Ordinal), "incompatible options do not imply missing tool support");

        string escaped = string.Concat(key.Select(c => $"\\u{(int)c:X4}"));
        string html = string.Concat(key.Select(c => $"&#x{(int)c:X};"));
        string percent = string.Concat(key.Select(c => $"%{(int)c:X2}"));
        string base64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(key));
        using (var parameters = Error(422, "invalid_schema", "invalid_request_error", "messages",
            $"<b>Invalid messages</b>\u0001\r\n{key} {escaped} {html} {percent} {base64} https://fixture.invalid/?token=sensitive <i>{new string('X', 300)}</i>"))
        {
            string notice = await Reject(parameters, "invalid_parameters");
            Check(notice.Contains("Invalid messages", StringComparison.Ordinal) && !notice.Contains("<b>", StringComparison.Ordinal) &&
                !notice.Contains("fixture.invalid", StringComparison.Ordinal) && !notice.Contains("sensitive", StringComparison.Ordinal) &&
                !notice.Contains(escaped, StringComparison.Ordinal) && !notice.Contains(html, StringComparison.Ordinal) &&
                !notice.Contains(percent, StringComparison.Ordinal) && !notice.Contains(base64, StringComparison.Ordinal) && !notice.Any(char.IsControl),
                "unsafe representations must be removed from upstream detail");
            int start = notice.IndexOf("Invalid messages", StringComparison.Ordinal);
            Check(notice.Length - start <= 160, "provider detail is at most 160 characters");
        }

        using (var duplicate = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"message":"This model does not support tools.","message":"duplicate marker"}}""", Encoding.UTF8, "application/json")
        })
            Check(!(await Reject(duplicate, "invalid_request")).Contains("marker", StringComparison.Ordinal), "ambiguous error JSON remains constant");

        foreach (var (status, code) in new[] { (400, "invalid_request"), (415, "unsupported_media_type"),
                     (422, "invalid_parameters"), (307, "redirect_not_allowed") })
        {
            using var plain = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("raw marker " + key) };
            Check(!(await Reject(plain, code)).Contains("raw marker", StringComparison.Ordinal), "non-JSON body remains constant");
        }

        using var probe = new ReadProbe(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"This model does not support tools.\",\"x\":\"" + new string('a', 8192)));
        using var oversized = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(probe) };
        _ = await Reject(oversized, "invalid_request");
        Check(probe.BytesRead is > 0 and <= 4096, "unknown-length body is read through an actual 4 KiB cap, not buffered by the HTTP API");
        Console.WriteLine("PASS explicit tool capability errors vs malformed/schema/parameter errors, 4 KiB error-body cap, and scrubbed bounded summaries.");

        async Task<string> Reject(HttpResponseMessage response, string expected)
        {
            respond(response);
            int before = requestCount();
            try { await call(); }
            catch (AiProviderException failure)
            {
                Check(failure.Code == expected, "unexpected status classification: " + failure.Code + " instead of " + expected);
                Check(requestCount() == before + 1 && !failure.Message.Contains(key, StringComparison.Ordinal) && failure.InnerException is null,
                    "provider rejection is redacted and never retried");
                return failure.Message;
            }
            throw new InvalidOperationException("expected status failure");
        }
    }

    private static HttpResponseMessage Error(int status, string? code, string? type, string? param, string message) =>
        new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code, type, param, message } }), Encoding.UTF8, "application/json") };

    private static void Check(bool condition, string why)
    {
        if (!condition) throw new InvalidOperationException(why);
    }

    private sealed class ReadProbe(byte[] payload) : MemoryStream(payload)
    {
        internal int BytesRead { get; private set; }
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            int read = Read(buffer.Span[..Math.Min(43, buffer.Length)]);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }
}
