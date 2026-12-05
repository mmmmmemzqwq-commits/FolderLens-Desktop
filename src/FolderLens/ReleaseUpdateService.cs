using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace FolderLens;

internal sealed record ReleaseUpdateResult(string State, string CurrentVersion, string? LatestVersion,
    string? Notes, bool CanOpenReleasePage);

// No work starts at construction. The manifest and release destinations are
// build metadata, never renderer arguments, update JSON fields or discovered URLs.
internal sealed class ReleaseUpdateService : IDisposable
{
    internal const int MaxManifestBytes = 32 * 1024;
    internal const int MaxNotes = 4096;
    private readonly ReleaseSemanticVersion _current;
    private readonly Uri? _manifest;
    private readonly Uri? _releasePage;
    private readonly HttpClient? _client;
    private readonly Action<Uri> _open;

    private ReleaseUpdateService(string current, Uri? manifest, Uri? releasePage, HttpClientHandler? handler, Action<Uri> open)
    {
        _current = ReleaseSemanticVersion.Parse(current) ??
            throw new InvalidOperationException("该构建的版本号不是有效的语义版本。");
        _manifest = manifest;
        _releasePage = releasePage;
        _client = handler is null ? null : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _open = open;
    }

    internal static ReleaseUpdateService FromBuild()
    {
        var assembly = typeof(ReleaseUpdateService).Assembly;
        string current = Metadata(assembly, "FolderLensReleaseVersion") ?? "";
        return ForBuild(current, Metadata(assembly, "FolderLensUpdateManifestUrl"), Metadata(assembly, "FolderLensReleasePageUrl"));
    }

    internal static ReleaseUpdateService ForBuild(string current, string? manifest, string? releasePage)
    {
        Uri? remote = OfficialHttpsUri(manifest);
        Uri? page = OfficialHttpsUri(releasePage);
        if (remote is null || page is null) return new(current, null, null, null, OpenFixedPage);
        return new(current, remote, page, NewHandler(), OpenFixedPage);
    }

    // Only a friend fixture can pin a local certificate. Neither a process argument
    // of FolderLens.exe nor an RPC can override production destinations or TLS trust.
    internal static ReleaseUpdateService ForLoopbackFixture(string current, Uri manifest, X509Certificate2 pinned,
        Action<Uri> open)
    {
        if (!manifest.IsAbsoluteUri || manifest.Scheme != Uri.UriSchemeHttps || manifest.Host != "127.0.0.1" ||
            manifest.UserInfo.Length != 0 || manifest.Query.Length != 0 || manifest.Fragment.Length != 0)
            throw new ArgumentException("The update fixture requires a literal local TLS endpoint.");
        string thumbprint = pinned.GetCertHashString(HashAlgorithmName.SHA256);
        var handler = NewHandler();
        handler.ServerCertificateCustomValidationCallback = (message, received, _, _) =>
            message.RequestUri == manifest && received?.GetCertHashString(HashAlgorithmName.SHA256) == thumbprint;
        return new(current, manifest, new Uri("https://127.0.0.1:" + manifest.Port + "/release"), handler, open);
    }

    internal async Task<ReleaseUpdateResult> CheckAsync(CancellationToken owner)
    {
        owner.ThrowIfCancellationRequested();
        if (_manifest is null || _client is null || _releasePage is null)
            return new("unconfigured", _current.Value, null, null, false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(owner);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _manifest);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType;
            if (!response.IsSuccessStatusCode || !string.Equals(contentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                (contentType?.CharSet is { } charset && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)) ||
                response.Content.Headers.ContentEncoding.Count != 0)
                throw new InvalidOperationException("更新服务未返回有效的 JSON 清单。");
            if (response.Content.Headers.ContentLength > MaxManifestBytes) throw Oversize();

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            byte[] bytes = new byte[MaxManifestBytes + 1];
            int count = 0;
            while (count < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(count), budget.Token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            budget.Token.ThrowIfCancellationRequested();
            if (count > MaxManifestBytes) throw Oversize();
            var (version, notes) = ParseManifest(bytes.AsMemory(0, count));
            return version.CompareTo(_current) > 0
                ? new("available", _current.Value, version.Value, notes, true)
                : new("current", _current.Value, version.Value, null, false);
        }
        catch (OperationCanceledException) when (!owner.IsCancellationRequested)
        { throw new InvalidOperationException("检查更新超时，请稍后手动重试。"); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            owner.ThrowIfCancellationRequested();
            throw new InvalidOperationException("无法读取更新服务，请稍后手动重试。");
        }
    }

    internal void OpenReleasePage()
    {
        if (_releasePage is null) throw new InvalidOperationException("此构建未配置官方发布页。");
        try { _open(_releasePage); }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("无法打开默认浏览器。"); }
    }

    public void Dispose() => _client?.Dispose();

    private static HttpClientHandler NewHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, UseDefaultCredentials = false,
        Credentials = null, PreAuthenticate = false, AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = 1, MaxResponseHeadersLength = 16,
    };

    private static string? Metadata(Assembly assembly, string key)
    {
        var values = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Where(item => item.Key == key).ToArray();
        return values.Length == 1 ? values[0].Value : null;
    }

    internal static Uri? OfficialHttpsUri(string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.HostNameType != UriHostNameType.Dns || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0 || url.IdnHost.EndsWith(".") ||
            !url.IdnHost.Contains('.') || url.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            url.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            url.IdnHost.EndsWith(".example", StringComparison.OrdinalIgnoreCase) ||
            url.IdnHost.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) ||
            url.IdnHost.EndsWith(".test", StringComparison.OrdinalIgnoreCase)) return null;
        // Require a plain DNS authority, not an explicit port (including :443) or escaped credentials.
        int authority = value.IndexOf("://", StringComparison.Ordinal);
        if (authority < 0) return null;
        var host = value.AsSpan(authority + 3);
        int slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        return host.IndexOfAny(':', '@', '%') < 0 ? url : null;
    }

    private static void OpenFixedPage(Uri page)
    {
        using var launch = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
    }

    private static (ReleaseSemanticVersion Version, string Notes) ParseManifest(ReadOnlyMemory<byte> bytes)
    {
        static InvalidOperationException Invalid() => new("更新清单格式不正确。");
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            string? version = null, notes = null;
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String) throw Invalid();
                if (entry.NameEquals("version") && version is null) version = entry.Value.GetString();
                else if (entry.NameEquals("notes") && notes is null) notes = entry.Value.GetString();
                else throw Invalid();
            }
            if (ReleaseSemanticVersion.Parse(version) is not { } parsed || notes is null || notes.Length > MaxNotes ||
                notes.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw Invalid();
            return (parsed, notes);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { throw Invalid(); }
    }

    private static InvalidOperationException Oversize() => new("更新清单超过 32 KiB。");
}
