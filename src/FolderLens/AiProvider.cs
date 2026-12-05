using System.Net;
using System.Net.Sockets;

namespace FolderLens;

internal sealed record AiSettingsInfo(string BaseUrl, string Model, bool HasKey, bool Configured, string Revision,
    bool CanListModels, bool AutoDiagnose = false, bool RedactLocalNames = true, string Protocol = "auto");
internal sealed record AiMessage(string Role, string Content);
internal sealed record AiCompletion(string Text, bool IsTruncated);

internal sealed class AiProviderException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
    internal string? SafeProviderDetail { get; init; }
}

internal sealed partial class AiProvider : IDisposable
{
    private const string CompletionPath = "/chat/completions";
    private const string ModelsPath = "/models";
    private const string EmptyRevision = "empty";
    private const int MaxBaseUrl = 2048;
    private const int MaxModel = 200;
    private const int MaxKey = 2048;
    private readonly string configPath;
    private readonly Mutex settingsMutex;
    private readonly HttpClient http;
    private readonly HttpClient localHttp;
    private readonly TimeProvider clock;

    internal AiProvider(string configPath, HttpMessageHandler? handler = null) : this(configPath, handler, TimeProvider.System) { }

    internal AiProvider(string configPath, HttpMessageHandler? handler, TimeProvider clock)
    {
        this.configPath = Path.GetFullPath(configPath);
        this.clock = clock;
        settingsMutex = new Mutex(false, MutexName(this.configPath));
        if (handler is not null)
        {
            http = CreateClient(handler);
            localHttp = http;
        }
        else
        {
            http = CreateClient(CreateHandler(local: false));
            localHttp = CreateClient(CreateHandler(local: true));
        }
    }

    internal AiSettingsInfo Get() => WithStore(() => ReadRecord().Info);

    internal AiSettingsInfo Save(string revision, string baseUrl, string model, string keyAction, string? key,
        string? protocol = null) => WithStore(() =>
    {
        var record = ReadExpectedRecord(revision);
        string endpoint = NormalizeBaseUrl(baseUrl);
        string normalizedModel = NormalizeModel(model);
        if (protocol is not null && !ValidToolProtocol(protocol))
            throw Fail("invalid_protocol", "请选择受支持的自主诊断接口协议。");
        string? nextKey = keyAction switch
        {
            "keep" when record.Key is not null && !string.Equals(record.BaseUrl, endpoint, StringComparison.Ordinal) =>
                throw Fail("key_endpoint_changed", "API 地址已更改。请重新输入 API Key，或选择移除旧 Key。"),
            "keep" => record.Key,
            "set" => IsValidKey(key) ? key : throw Fail("invalid_key", "请输入有效的 API Key（最多 2048 个不含空格的可见 ASCII 字符）。"),
            "remove" => null,
            _ => throw Fail("invalid_key_action", "无法识别 API Key 的保存方式。")
        };
        bool sameEndpoint = string.Equals(record.BaseUrl, endpoint, StringComparison.Ordinal);
        return WriteRecord(new StoredSettings(1, NewRevision(), endpoint, normalizedModel, nextKey,
            AutoDiagnose: sameEndpoint && record.AutoDiagnose, RedactLocalNames: !sameEndpoint || record.RedactLocalNames,
            Protocol: protocol ?? (sameEndpoint ? record.Protocol : "auto"))).Info;
    });

    internal AiSettingsInfo Clear(string revision) => WithStore(() =>
    {
        ReadExpectedRecord(revision);
        // Keep only a protected, credential-free revision so another window cannot restore an old draft.
        return WriteRecord(new StoredSettings(1, NewRevision(), "", "", null)).Info;
    });

    internal AiSettingsInfo ReadDiagnosticSettings(string revision) => WithStore(() => ReadExpectedRecord(revision).Info);

    internal AiSettingsInfo ConfigureDiagnostics(string revision, bool autoDiagnose, bool redactLocalNames,
        CancellationToken token = default) => WithStore(() =>
    {
        token.ThrowIfCancellationRequested();
        var record = ReadExpectedRecord(revision);
        var change = new AiDiagnosticSettingsChange(revision, autoDiagnose, redactLocalNames);
        var info = record.Info;
        change.ValidateFor(info);
        if (!change.IsDifferent(info)) return info;
        token.ThrowIfCancellationRequested();
        return WriteRecord(record with { Revision = NewRevision(), AutoDiagnose = autoDiagnose, RedactLocalNames = redactLocalNames }).Info;
    });

    public void Dispose()
    {
        if (!ReferenceEquals(localHttp, http)) localHttp.Dispose();
        http.Dispose();
        settingsMutex.Dispose();
    }

    private StoredSettings ReadExpectedRecord(string revision)
    {
        var latest = ReadRecord();
        if (!string.Equals(revision, latest.Revision, StringComparison.Ordinal))
            throw Fail("stale_revision", "API 设置已变更。请刷新设置后重试。");
        return latest;
    }

    private static string NewRevision() => Guid.NewGuid().ToString("N");

    private static string NormalizeBaseUrl(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaxBaseUrl ||
            value.Any(char.IsWhiteSpace) || value.Any(char.IsControl) || value.Contains('\\') ||
            value.Contains('?') || value.Contains('#') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme is not ("https" or "http") || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            HasUserInfo(value, uri) || uri.Port <= 0 ||
            (uri.Scheme == "http" && !IsLocalHost(uri)))
            throw Fail("invalid_endpoint", "请填写有效的 HTTPS API 地址；仅本机回环地址可用 HTTP。地址不可含用户名、密码、查询参数或片段。");

        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(CompletionPath, StringComparison.Ordinal))
        {
            path = path[..^CompletionPath.Length].TrimEnd('/');
            if (path.EndsWith(CompletionPath, StringComparison.Ordinal))
                throw Fail("invalid_endpoint", "API 地址重复了 /chat/completions。请填写 Base URL 或完整接口地址。");
        }
        // Use the canonical origin and escaped absolute path for both credential binding and requests.
        // Reject scoped IPv6 addresses; Uri does not round-trip the scope in its displayed authority.
        if (uri.HostNameType == UriHostNameType.IPv6 && value[..AuthorityEnd(value)].Contains('%'))
            throw Fail("invalid_endpoint", "API 地址不可包含 IPv6 区域标识。");
        string normalized = uri.GetLeftPart(UriPartial.Authority) + path;
        if (normalized.Length > MaxBaseUrl)
            throw Fail("invalid_endpoint", "API 地址长度不能超过 2048 个字符。");
        return normalized;
    }

    private static bool HasUserInfo(string original, Uri uri) =>
        uri.UserInfo.Length != 0 || original.AsSpan(0, AuthorityEnd(original)).Contains('@');

    private static int AuthorityEnd(string original)
    {
        int from = original.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = original.IndexOf('/', from);
        return end >= 0 ? end : original.Length;
    }

    private static bool IsLocalHost(Uri uri, bool allowAliases = false) =>
        IsLocalhostName(uri.IdnHost, allowAliases) ||
        (IPAddress.TryParse(uri.IdnHost, out var ip) && IsLoopback(ip, allowAliases));

    private static bool IsLocalhostName(string host, bool allowAliases) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (allowAliases && string.Equals(host, "localhost.", StringComparison.OrdinalIgnoreCase));

    private static bool IsLoopback(IPAddress ip, bool allowAliases) =>
        ip.IsIPv4MappedToIPv6 ? allowAliases && IPAddress.IsLoopback(ip.MapToIPv4()) : IPAddress.IsLoopback(ip);

    private static string NormalizeModel(string? model)
    {
        if (model is null || model.Length > MaxModel || model.Any(char.IsControl))
            throw Fail("invalid_model", "模型名称最多 200 个字符，不可包含控制字符。");
        if (model.Length == 0) return "";
        string trimmed = model.Trim();
        if (trimmed.Length == 0) throw Fail("invalid_model", "请填写有效的模型名称，或留空以先保存接口。");
        return trimmed;
    }

    private static bool IsValidKey(string? key) =>
        key is { Length: > 0 and <= MaxKey } && key.All(c => c is >= '!' and <= '~');

    private static bool ValidToolProtocol(string? protocol) => protocol is "auto" or "chat" or "responses";

    private static AiProviderException Fail(string code, string message) => new(code, message);

    private sealed record StoredSettings(int FormatVersion, string Revision, string BaseUrl, string Model, string? Key,
        bool AutoDiagnose = false, bool RedactLocalNames = true, string Protocol = "auto")
    {
        internal AiSettingsInfo Info
        {
            get
            {
                bool hasKey = Key is not null;
                bool canListModels = BaseUrl.Length > 0 &&
                    (hasKey || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) && IsLocalHost(url, allowAliases: url.Scheme == "https")));
                return new(BaseUrl, Model, hasKey, canListModels && Model.Length > 0, Revision, canListModels,
                    AutoDiagnose, RedactLocalNames, Protocol);
            }
        }
    }
}
