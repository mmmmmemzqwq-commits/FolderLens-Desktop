using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const int MaxMessageCount = 16;
    private const int MaxContentBytes = 96 * 1024;
    private const int MaxRequestBytes = 640 * 1024; // ASCII escape representation can be larger than the source text.
    private const int MaxResponseBytes = 256 * 1024;
    private const int MaxAnswerBytes = 32 * 1024;
    private const int MaxModels = 300;
    private static readonly Regex NonChatModelFamily = new(
        @"(?:^|[-_/:.])(?:whisper|tts|dall-e|embedding|moderation|transcribe|realtime|sora|babbage|davinci)(?:$|[-_/:.])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(120);

    internal async Task TestAsync(string revision, CancellationToken token) =>
        _ = await CompleteCoreAsync(revision, [new("user", "Reply with OK.")], false, null, TestTimeout, token).ConfigureAwait(false);

    internal async Task<string> CompleteAsync(string revision, IReadOnlyList<AiMessage> messages, CancellationToken token) =>
        (await CompleteCoreAsync(revision, messages, false, null, CompletionTimeout, token).ConfigureAwait(false)).Text;

    internal async Task<AiCompletion> CompleteAsync(string revision, IReadOnlyList<AiMessage> messages,
        Action<string>? onDelta, CancellationToken token) =>
        await CompleteCoreAsync(revision, messages, true, onDelta, CompletionTimeout, token).ConfigureAwait(false);

    internal async Task<IReadOnlyList<string>> ListModelsAsync(string revision, CancellationToken token)
    {
        var record = ReadAuthorizedRecord(revision, token, forModelListing: true);
        var ids = await RequestAsync(record, HttpMethod.Get, ModelsPath, null, false, TestTimeout, token,
            (response, stop) => ParseModelsAsync(response, record.Key, stop)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // A concurrent save in another app window invalidates results from the former endpoint.
        WithStore(() => ReadExpectedRecord(revision));
        token.ThrowIfCancellationRequested();
        return ids;
    }

    private StoredSettings ReadAuthorizedRecord(string revision, CancellationToken token, bool forModelListing = false)
    {
        token.ThrowIfCancellationRequested();
        var record = WithStore(() => ReadExpectedRecord(revision));
        var info = record.Info;
        if (forModelListing ? !info.CanListModels : !info.Configured)
            throw Fail("not_configured", forModelListing
                ? "请先保存接口地址；远程服务需要 API Key。"
                : "请先保存接口地址和模型名称；远程服务需要 API Key。");
        token.ThrowIfCancellationRequested();
        return record;
    }

    private Task<AiCompletion> CompleteCoreAsync(string revision, IReadOnlyList<AiMessage> messages,
        bool stream, Action<string>? onDelta, TimeSpan requestTimeout, CancellationToken token)
    {
        var record = ReadAuthorizedRecord(revision, token);
        byte[] body = SerializeRequest(record.Model, messages, stream);
        return RequestAsync(record, HttpMethod.Post, CompletionPath, body, stream, requestTimeout, token,
            (response, stop) => stream && string.Equals(response.Content.Headers.ContentType?.MediaType,
                "text/event-stream", StringComparison.OrdinalIgnoreCase)
                ? ParseEventStreamAsync(response, record.Key, onDelta, stop)
                : ParseResponseAsync(response, record.Key, allowTruncated: stream, stop));
    }

    private async Task<T> RequestAsync<T>(StoredSettings record, HttpMethod method, string path, byte[]? body,
        bool acceptsStream, TimeSpan requestTimeout, CancellationToken token,
        Func<HttpResponseMessage, CancellationToken, Task<T>> parse, bool toolRequest = false)
    {
        var baseUri = new Uri(record.BaseUrl, UriKind.Absolute);
        using var request = new HttpRequestMessage(method, new Uri(record.BaseUrl + path, UriKind.Absolute));
        if (acceptsStream)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Avoid reusing sockets across separately consented operations.
        request.Headers.ConnectionClose = true;
        if (record.Key is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", record.Key);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        using var timer = new CancellationTokenSource(requestTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
        var client = IsLocalHost(baseUri, allowAliases: baseUri.Scheme == "https") ? localHttp : http;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await ReadStatusFailureAsync(response, record.Key, toolRequest, path == CompletionPath, deadline.Token)
                    .ConfigureAwait(false);
            T result = await parse(response, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (OperationCanceledException) { throw Fail("timeout", "连接或等待 API 响应超时，请重试。"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            if (deadline.IsCancellationRequested || ex.InnerException is TimeoutException)
                throw Fail("timeout", "连接或等待 API 响应超时，请重试。");
            throw Fail("network_error", "无法连接 API。请检查网络状态和服务是否可用。");
        }
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static SocketsHttpHandler CreateHandler(bool local) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // Remote requests may use the platform proxy (no custom proxy credentials). Local requests are always direct.
        UseProxy = !local,
        ConnectCallback = local ? ConnectLoopbackAsync : null,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0
    };

    private static async ValueTask<Stream> ConnectLoopbackAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        // Never resolve localhost through DNS or the hosts file for a cleartext connection.
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses;
        if (IsLocalhostName(endpoint.Host, allowAliases: true))
            addresses = Socket.OSSupportsIPv6 ? [IPAddress.IPv6Loopback, IPAddress.Loopback] : [IPAddress.Loopback];
        else if (IPAddress.TryParse(endpoint.Host, out var ip) && IsLoopback(ip, allowAliases: true))
            addresses = [ip];
        else
            throw new HttpRequestException();

        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                // localhost can listen on only one protocol family. This fallback happens before any request is sent.
                socket.Dispose();
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException();
    }

    private static byte[] SerializeRequest(string model, IReadOnlyList<AiMessage> messages, bool stream)
    {
        if (messages is null || messages.Count is < 1 or > MaxMessageCount)
            throw Fail("invalid_messages", "发送内容不符合要求。");
        int contentBytes = 0;
        var input = new object[messages.Count];
        for (int i = 0; i < input.Length; i++)
        {
            var message = messages[i];
            if (message is null || message.Role is not ("system" or "user" or "assistant") ||
                string.IsNullOrWhiteSpace(message.Content) || message.Content.Length > MaxContentBytes)
                throw Fail("invalid_messages", "发送内容不符合要求。");
            contentBytes += Encoding.UTF8.GetByteCount(message.Content);
            if (contentBytes > MaxContentBytes)
                throw Fail("request_too_large", "发送内容过大，请缩短输入后重试。");
            input[i] = new { role = message.Role, content = message.Content };
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { model, messages = input, stream });
        if (bytes.Length > MaxRequestBytes)
            throw Fail("request_too_large", "发送内容过大，请缩短输入后重试。");
        return bytes;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedResponseAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw ResponseTooLarge();
        byte[] payload = new byte[MaxResponseBytes + 1];
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        int available = 0;
        while (available < payload.Length)
        {
            int count = await stream.ReadAsync(payload.AsMemory(available), token).ConfigureAwait(false);
            if (count == 0) break;
            available += count;
        }
        if (available > MaxResponseBytes)
            throw ResponseTooLarge();
        return payload.AsMemory(0, available);
    }

    private static async Task<AiCompletion> ParseResponseAsync(HttpResponseMessage response, string? key,
        bool allowTruncated, CancellationToken token)
    {
        var payload = await ReadBoundedResponseAsync(response, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            var data = json.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object)
                throw InvalidResponse();
            var first = choices[0];
            string? reason = ReadFinishReason(first, allowTruncated);
            if (!first.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("content", out var value) || value.ValueKind != JsonValueKind.String)
                throw InvalidResponse();
            string? answer = value.GetString();
            if (string.IsNullOrWhiteSpace(answer) || (key is not null && answer.Contains(key, StringComparison.Ordinal)))
                throw InvalidResponse();
            if (Encoding.UTF8.GetByteCount(answer) > MaxAnswerBytes)
                throw ResponseTooLarge();
            answer = answer.Trim();
            if (allowTruncated && key is not null)
            {
                int matched = SecretSuffixLength(answer, key, SecretFailureTable(key));
                answer = answer[..(answer.Length - KeySuffixToWithhold(matched, reason == "length"))];
            }
            if (string.IsNullOrWhiteSpace(answer))
                throw InvalidResponse();
            return new(answer.TrimEnd(), reason == "length");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw InvalidResponse(); }
    }

    private static async Task<IReadOnlyList<string>> ParseModelsAsync(HttpResponseMessage response, string? key, CancellationToken token)
    {
        var payload = await ReadBoundedResponseAsync(response, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw InvalidModelsResponse();
            var ids = new List<string>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in data.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("id", out var idField) || idField.ValueKind != JsonValueKind.String)
                    continue;
                string? id = idField.GetString();
                if (id is not { Length: > 0 and <= MaxModel } || char.IsWhiteSpace(id[0]) ||
                    char.IsWhiteSpace(id[^1]) || id.Any(char.IsControl) || NonChatModelFamily.IsMatch(id) ||
                    (key is not null && id.Contains(key, StringComparison.Ordinal)) || !distinct.Add(id))
                    continue;
                ids.Add(id);
                if (ids.Count == MaxModels) break;
            }
            return ids.AsReadOnly();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw InvalidModelsResponse(); }
    }

    private static string? ReadFinishReason(JsonElement choice, bool allowTruncated)
    {
        if (!choice.TryGetProperty("finish_reason", out var finish) || finish.ValueKind == JsonValueKind.Null) return null;
        if (finish.ValueKind != JsonValueKind.String) throw IncompleteResponse();
        string? reason = finish.GetString();
        if (reason == "stop" || (allowTruncated && reason == "length")) return reason;
        throw IncompleteResponse();
    }

    private static AiProviderException IncompleteResponse() =>
        Fail("incomplete_response", "API 未返回完整的文本答复。");

    private static AiProviderException ResponseTooLarge() =>
        Fail("response_too_large", "API 响应过大，请缩短输入后重试。");

    private static AiProviderException InvalidModelsResponse() =>
        Fail("invalid_response", "API 未返回可用的模型列表，仍可手动输入模型 ID。");

    private static AiProviderException InvalidResponse() =>
        Fail("invalid_response", "API 未返回可用的 Chat Completions 文本。请检查地址和模型是否兼容。");

    private static AiProviderException StatusFailure(HttpStatusCode status) => (int)status switch
    {
        >= 300 and <= 399 => Fail("redirect_not_allowed", "API 返回了重定向。请填写服务的最终 Base URL。"),
        401 or 403 => Fail("authentication", "API 验证失败，请检查 API Key 和模型权限。"),
        404 or 405 => Fail("invalid_endpoint", "API 地址或模型未找到，请检查设置。"),
        408 or 504 => Fail("timeout", "连接或等待 API 响应超时，请重试。"),
        413 => Fail("request_too_large", "发送内容过大，请缩短输入后重试。"),
        400 => Fail("invalid_request", "API 返回 400，请检查模型名和请求参数。"),
        415 => Fail("unsupported_media_type", "API 返回 415，请核对接口与请求格式。"),
        422 => Fail("invalid_parameters", "API 返回 422，请检查模型和参数格式。"),
        429 => Fail("rate_limit", "API 请求受限，请检查额度或稍后重试。"),
        >= 500 => Fail("provider_unavailable", "API 服务暂不可用，请稍后重试。"),
        _ => Fail("provider_rejected", "API 拒绝了请求，请检查服务设置。")
    };
}
