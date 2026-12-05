using System.Text;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const int MaxEventSize = 128 * 1024;
    private const int MinSuspiciousKeyPrefix = 8;
    private static readonly Encoding StreamUtf8 = new UTF8Encoding(false, true);

    private static async Task<AiCompletion> ParseEventStreamAsync(HttpResponseMessage response, string? key,
        Action<string>? onDelta, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw ResponseTooLarge();

        var answer = new StreamingAnswer(key, onDelta);
        var data = new StringBuilder();
        var input = new byte[8 * 1024];
        var line = new byte[MaxEventSize];
        int totalBytes = 0, lineBytes = 0;
        bool firstLine = true, skipLf = false;
        string? finishReason = null;

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                int count = await stream.ReadAsync(input.AsMemory(0, Math.Min(input.Length, MaxResponseBytes - totalBytes + 1)), token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                totalBytes += count;
                if (totalBytes > MaxResponseBytes) throw ResponseTooLarge();

                for (int i = 0; i < count; i++)
                {
                    byte b = input[i];
                    if (skipLf)
                    {
                        skipLf = false;
                        if (b == '\n') continue;
                    }
                    if (b is (byte)'\r' or (byte)'\n')
                    {
                        skipLf = b == '\r';
                        if (ProcessLine())
                            return answer.Finish(finishReason == "length", token);
                        lineBytes = 0;
                    }
                    else
                    {
                        if (lineBytes == line.Length) throw ResponseTooLarge();
                        line[lineBytes++] = b;
                    }
                }
            }
            // A clean EOF after an explicit finish is accepted; EOF during a frame/answer is not.
            if (finishReason is not null && lineBytes == 0 && data.Length == 0)
                return answer.Finish(finishReason == "length", token);
            throw IncompleteResponse();
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException or InvalidOperationException)
        {
            throw InvalidResponse();
        }

        bool ProcessLine()
        {
            token.ThrowIfCancellationRequested();
            string text = StreamUtf8.GetString(line, 0, lineBytes);
            if (firstLine)
            {
                firstLine = false;
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            }
            if (text.Length != 0)
            {
                int colon = text.IndexOf(':');
                if ((colon < 0 && text == "data") || (colon == 4 && text.AsSpan(0, 4).SequenceEqual("data")))
                {
                    int start = colon < 0 ? text.Length : colon + 1;
                    if (start < text.Length && text[start] == ' ') start++;
                    if (data.Length + text.Length - start + 1 > MaxEventSize) throw ResponseTooLarge();
                    data.Append(text.AsSpan(start)).Append('\n');
                }
                return false;
            }
            if (data.Length == 0) return false;
            string payload = data.ToString(0, data.Length - 1);
            data.Clear();
            if (payload == "[DONE]") return true;
            if (string.IsNullOrWhiteSpace(payload)) return false;

            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array)
                throw InvalidResponse();
            // A usage-only event can have an empty choices array. Ignore other choices.
            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                if (choice.TryGetProperty("index", out var index))
                {
                    if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number < 0)
                        throw InvalidResponse();
                    if (number != 0) continue;
                }
                if (finishReason is not null) throw IncompleteResponse();
                finishReason = ReadFinishReason(choice, allowTruncated: true);
                if (!choice.TryGetProperty("delta", out var delta))
                {
                    if (finishReason is null) throw InvalidResponse();
                }
                else
                {
                    if (delta.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    if (delta.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
                    {
                        if (content.ValueKind != JsonValueKind.String) throw InvalidResponse();
                        answer.Append(content.GetString()!, token);
                    }
                }
                break;
            }
            return false;
        }
    }

    // A compatible gateway may still choose SSE for a non-streaming request.
    private static Task<AiToolCompletion> ParseToolCompletionAsync(HttpResponseMessage response, string? key,
        HashSet<string> offered, Action<string>? onDelta, CancellationToken token) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? ParseToolEventStreamAsync(response, new(key, offered, onDelta), token)
            : ParseToolResponseAsync(response, new(key, offered, null), token);

    private static async Task<AiToolCompletion> ParseToolEventStreamAsync(HttpResponseMessage response, ToolReply assembled,
        CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes) throw ResponseTooLarge();
        byte[] input = new byte[8 * 1024], line = new byte[MaxEventSize];
        var data = new StringBuilder();
        int total = 0, used = 0;
        bool first = true, skipLf = false;
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                int count = await stream.ReadAsync(input.AsMemory(0, Math.Min(input.Length, MaxResponseBytes - total + 1)), token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > MaxResponseBytes) throw ResponseTooLarge();
                for (int i = 0; i < count; i++)
                {
                    byte value = input[i];
                    if (skipLf)
                    {
                        skipLf = false;
                        if (value == '\n') continue;
                    }
                    if (value is (byte)'\r' or (byte)'\n')
                    {
                        skipLf = value == '\r';
                        if (ReadLine()) return assembled.Finish(token);
                        used = 0;
                    }
                    else
                    {
                        if (used == line.Length) throw ResponseTooLarge();
                        line[used++] = value;
                    }
                }
            }
            if (used == 0 && data.Length == 0) return assembled.Finish(token);
            throw IncompleteResponse();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        { throw InvalidResponse(); }

        bool ReadLine()
        {
            token.ThrowIfCancellationRequested();
            string text = StreamUtf8.GetString(line, 0, used);
            if (first)
            {
                first = false;
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            }
            if (text.Length == 0)
            {
                if (data.Length == 0) return false;
                string payload = data.ToString(0, data.Length - 1);
                data.Clear();
                if (payload == "[DONE]") return true;
                if (!string.IsNullOrWhiteSpace(payload)) assembled.Consume(payload, token);
                return false;
            }
            if (text == "data" || text.StartsWith("data:", StringComparison.Ordinal))
            {
                int start = text.Length == 4 ? 4 : 5;
                if (start < text.Length && text[start] == ' ') start++;
                if (data.Length + text.Length - start + 1 > MaxEventSize) throw ResponseTooLarge();
                data.Append(text.AsSpan(start)).Append('\n');
            }
            return false;
        }
    }

    private sealed class StreamingAnswer(string? key, Action<string>? publish)
    {
        private readonly int[]? failure = key is null ? null : SecretFailureTable(key);
        private readonly StringBuilder answer = new();
        private int bytes, matched, emitted, trailingWhitespace, matchedBeforeWhitespace;

        internal void Append(string delta, CancellationToken token)
        {
            bytes += Encoding.UTF8.GetByteCount(delta);
            if (bytes > MaxAnswerBytes) throw ResponseTooLarge();
            if (key is not null)
            {
                // Carry the longest matching suffix across event boundaries and emit none of it
                // until the next character rules out the saved Key.
                foreach (char c in delta)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        if (trailingWhitespace++ == 0) matchedBeforeWhitespace = matched;
                    }
                    else
                    {
                        trailingWhitespace = matchedBeforeWhitespace = 0;
                    }
                    matched = AdvanceSecret(c, key, failure!, matched);
                }
            }
            answer.Append(delta);
            // Keep a candidate before trailing whitespace, too: the final answer trims it.
            int pending = matchedBeforeWhitespace > 0 ? matchedBeforeWhitespace + trailingWhitespace : matched;
            EmitThrough(answer.Length - pending, token);
        }

        internal AiCompletion Finish(bool truncated, CancellationToken token) =>
            new(FinishText(truncated, permitEmpty: false, token)!, truncated);

        internal string? FinishText(bool truncated, bool permitEmpty, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int finalMatch = trailingWhitespace == 0 ? matched : matchedBeforeWhitespace;
            int withheld = KeySuffixToWithhold(finalMatch, truncated);
            int length = answer.Length - (withheld > 0 ? withheld + trailingWhitespace : 0);
            string text = answer.ToString(0, length).Trim();
            if (text.Length == 0)
            {
                if (permitEmpty) return null;
                throw InvalidResponse();
            }
            EmitThrough(length, token);
            return text;
        }
        private void EmitThrough(int length, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (publish is not null && length > emitted)
                publish(answer.ToString(emitted, length - emitted));
            emitted = length;
        }
    }

    private static int[] SecretFailureTable(string key)
    {
        var result = new int[key.Length];
        for (int i = 1, j = 0; i < key.Length; i++)
        {
            while (j > 0 && key[i] != key[j]) j = result[j - 1];
            if (key[i] == key[j]) j++;
            result[i] = j;
        }
        return result;
    }

    private static int AdvanceSecret(char value, string key, int[] failure, int matched)
    {
        while (matched > 0 && value != key[matched]) matched = failure[matched - 1];
        if (value == key[matched]) matched++;
        if (matched == key.Length) throw InvalidResponse();
        return matched;
    }

    // A normal finish can still be an intentionally clipped echo of the saved Key.
    private static int KeySuffixToWithhold(int matched, bool truncated) =>
        truncated || matched >= MinSuspiciousKeyPrefix ? matched : 0;

    private static int SecretSuffixLength(string value, string key, int[] failure)
    {
        int matched = 0;
        foreach (char c in value)
            matched = AdvanceSecret(c, key, failure, matched);
        return matched;
    }
}
