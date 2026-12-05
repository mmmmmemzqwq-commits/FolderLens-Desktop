using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderLens;

internal sealed record AiToolSpec(string Name, string Description, string ParametersSchemaJson);
internal sealed record AiToolCall(string Id, string Name, string ArgumentsJson)
{
    internal const int MaxIdLength = 128;
    internal static bool IsIdCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':';
    internal static bool IsValidId(string? value) => value is { Length: > 0 and <= MaxIdLength } && value.All(IsIdCharacter);
}
internal sealed record AiAgentMessage(string Role, string? Content, IReadOnlyList<AiToolCall>? ToolCalls = null,
    string? ToolCallId = null, string? Name = null)
{
    [JsonIgnore]
    internal AiResponsesContinuation? ResponsesContinuation { get; init; }
}
internal sealed record AiToolCompletion(string? Text, IReadOnlyList<AiToolCall> ToolCalls, bool IsTruncated)
{
    [JsonIgnore]
    internal AiResponsesContinuation? ResponsesContinuation { get; init; }
}

// Ordered, vetted Responses output; carried only in the native diagnostic turn.
// It is neither stored on the server as conversation state nor sent to WebView.
internal sealed class AiResponsesContinuation(string revision, IReadOnlyList<AiToolCall> calls, JsonElement[] items)
{
    internal bool Matches(string expectedRevision, IReadOnlyList<AiToolCall> expectedCalls) =>
        revision == expectedRevision && calls.SequenceEqual(expectedCalls);
    internal void AppendTo(List<object> input)
    {
        foreach (var item in items) input.Add(item);
    }
}

// A bounded diagnostic turn may sanitize thousands of metadata names. Read the
// DPAPI record once for that work, then wipe this private mutable copy on exit.
internal sealed class AiDiagnosticRedactor(string? savedKey) : IDisposable
{
    private readonly object _gate = new();
    private char[]? _key = savedKey?.ToCharArray() ?? [];

    internal string Mask(string value)
    {
        lock (_gate)
        {
            var key = _key ?? throw new ObjectDisposedException(nameof(AiDiagnosticRedactor));
            if (key.Length == 0) return value;
            ReadOnlySpan<char> rest = value.AsSpan();
            int match = rest.IndexOf(key, StringComparison.Ordinal);
            if (match < 0) return value;
            var masked = new StringBuilder(value.Length);
            do
            {
                masked.Append(rest[..match]).Append("［已隐藏凭据］");
                rest = rest[(match + key.Length)..];
                match = rest.IndexOf(key, StringComparison.Ordinal);
            } while (match >= 0);
            return masked.Append(rest).ToString();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_key is not { } key) return;
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(key.AsSpan()));
            _key = null;
        }
    }
}
