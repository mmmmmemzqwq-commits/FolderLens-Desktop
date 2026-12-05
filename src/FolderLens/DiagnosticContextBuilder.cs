using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FolderLens;

internal static class DiagnosticContextBuilder
{
    internal const int MaxUtf8Bytes = 8192;
    private const int MaxFieldChars = 4096;
    private const int MaxFieldUtf8Bytes = 192;
    private const string Unknown = "未知";
    private const string Redacted = "[已脱敏]";
    private const string Limit = "[部分条目超过长度限制，未附带]\n";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions FieldJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Order = ["disk", "startup", "apps", "network", "system"];

    private static Regex Pattern(string expression, RegexOptions extra = RegexOptions.None) => new(expression,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | extra, TimeSpan.FromMilliseconds(100));

    // Metadata and file names commonly embed credentials without key=value syntax.
    // Treat paths, labels and process names the same; reject a whole field on a hit.
    private static readonly Regex SensitiveMetadata = Pattern("""
        (?:^|[^\p{L}\p{N}])
        (?:\.?(?:ssh|aws|azure|gnupg|npmrc|netrc|env)(?=$|[\s/\\.])|
        (?:api|access|auth|refresh|client|session|private|consumer|s[3e]cr[3e]t|service)[\s_.-]*(?:key|token|secret|password)|
        pass(?:word|wd|phrase)|token|credentials?|s[3e]cr[3e]ts?|cookies?|bearer|key(?:store|ring)?|
        id[_-](?:rsa|ecdsa|ed25519)|密码|口令|令牌|密钥|凭据|助记词|验证码)
        (?=$|[^\p{L}\p{N}])|\.(?:pfx|p12|ppk|pem|key|kdbx)(?=$|[^\p{L}\p{N}])
        """, RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex OpaqueCredential = Pattern(@"(?:^|[^a-z0-9])(?:[a-f0-9]{28,}|(?=[a-z0-9_-]{32,})(?=[a-z0-9_-]*\d)[a-z0-9_-]+)(?=$|[^a-z0-9])");
    private static readonly Regex PercentEscaped = Pattern(@"%[a-f0-9]{2}");
    private static readonly Regex Endpoint = Pattern(
        @"(?:[a-z][a-z0-9+.-]{1,20})://|mailto:|[\w.!#$%&'*+/=?^`{|}~-]+@[\w.-]+\.[\p{L}]{2,}|" +
        @"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?![\w.])|(?<![\w:\\])\[?[a-f0-9:]{0,24}::[a-f0-9:]{0,24}[a-f0-9](?:\]|\b)|" +
        @"(?<![\w:])(?:[a-f0-9]{1,4}:){7}[a-f0-9]{1,4}(?![\w:])|\b[\w.-]{2,}:\d{1,5}\b");
    private static readonly Regex AccountPath = Pattern(
        @"(?<parent>(?:^|[\\/])(?:users|documents and settings)[\\/])[^\\/\s][^\\/""\r\n]*");
    // A share basename can contain spaces. Consume the whole component, not the
    // first word, and leave the next slash and directory component untouched.
    private static readonly Regex SharePath = Pattern(
        @"(?<![\\/])(?:\\\\|//)(?:\?[\\/]UNC[\\/])?[^\\/\s?:""]+[\\/][^\\/""\r\n]+");
    private static readonly Regex UserAlias = Pattern(
        @"%(?:username|userprofile|homepath|homedrive|appdata|localappdata|onedrive)%|\$env:(?:username|userprofile|homepath|homedrive|appdata|localappdata|onedrive)\b|\b(?:HOME|USERPROFILE)[\\/]|^~(?=[\\/])");
    private static readonly Regex HostAlias = Pattern(@"%(?:computername|hostname)%|\$env:(?:computername|hostname)\b");

    internal static DiagnosticAttachment Build(DiagnosticSnapshots captured, string[] modules, DiagnosticSystemSnapshot? system,
        string userName, string machineName)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        if (modules.Length > Order.Length || modules.Any(id => !Order.Contains(id, StringComparer.Ordinal) || !unique.Add(id)))
            throw new ArgumentException("摘要模块选择无效。", nameof(modules));
        string[] chosen = Order.Where(unique.Contains).ToArray();
        if (chosen.Length == 0) return new("", chosen);
        var scrub = new FieldScrubber(userName, machineName);
        var result = new StringBuilder();
        int budget = MaxUtf8Bytes;
        for (int i = 0; i < chosen.Length; ++i)
        {
            IEnumerable<string> rows = chosen[i] switch
            {
                "disk" when captured.Disk is { } disk => Disk(disk, scrub),
                "startup" when captured.Startup is { } startup => Startup(startup, scrub),
                "apps" when captured.Apps is { } apps => Apps(apps, scrub),
                "network" when captured.Network is { } network => Network(network, scrub),
                "system" when system is not null => System(system, scrub),
                _ => throw new InvalidOperationException("所选的诊断摘要没有可用的本次快照。")
            };
            // Reserve at least an equal share for every remaining requested module;
            // after small modules are complete, later modules can use their spare budget.
            int slice = budget / (chosen.Length - i);
            int remaining = slice - Utf8.GetByteCount(Limit);
            foreach (var row in rows)
            {
                string line = row + "\n";
                int size = Utf8.GetByteCount(line);
                if (size > remaining)
                {
                    result.Append(Limit);
                    budget -= Utf8.GetByteCount(Limit);
                    break;
                }
                result.Append(line);
                budget -= size;
                remaining -= size;
            }
        }
        return new(result.ToString(), chosen);
    }

    private static IEnumerable<string> Disk(DiagnosticDiskSnapshot data, FieldScrubber s)
    {
        yield return "[磁盘占用摘要]";
        yield return $"扫描根目录={s.Field(data.RootPath)}；盘符可用字节={Bytes(data.FreeBytes)}；盘符总容量字节={Bytes(data.TotalBytes)}；已统计逻辑字节={Bytes(data.ScannedBytes)}；质量={Quality(data.Partial)}";
        foreach (var entry in data.Top.Take(10))
            yield return $"最大子项 名称={s.Field(entry.Name)}；逻辑字节={Bytes(entry.Bytes)}";
        foreach (var entry in data.Changes.Take(5))
            yield return $"对比增长项 名称={s.Field(entry.Name)}；增长字节={Bytes(entry.DeltaBytes)}";
    }

    private static IEnumerable<string> Startup(DiagnosticStartupSnapshot data, FieldScrubber s)
    {
        yield return "[开机启动摘要]";
        yield return $"总数={Count(data.Count)}；已开启={Count(data.EnabledCount)}；已关闭={Count(data.DisabledCount)}；未知状态={Count(data.UnknownCount)}；质量={Quality(data.Partial)}";
        foreach (var row in data.Rows.Take(20))
            yield return $"已开启项 名称={s.Field(row.Name)}；归属级别={s.Field(row.Attribution)}；发布者={s.Field(row.Publisher)}；来源={s.Field(row.Source)}";
    }

    private static IEnumerable<string> Apps(DiagnosticAppsSnapshot data, FieldScrubber s)
    {
        yield return "[软件列表摘要]";
        yield return $"总数={Count(data.Count)}；质量={Quality(data.Partial)}；大小只用软件登记值";
        foreach (var row in data.Rows.Take(15))
            yield return $"软件 名称={s.Field(row.Name)}；发布者={s.Field(row.Publisher)}；登记字节={Bytes(row.Bytes)}；来源={s.Field(row.Source)}";
    }

    private static IEnumerable<string> Network(DiagnosticNetworkSnapshot data, FieldScrubber s)
    {
        yield return "[网络占用摘要]";
        bool traffic = data.Mode == "traffic";
        string mode = data.Mode switch
        {
            "traffic" => "速率视图",
            "tcp" or "tcpConnections" or "tcp-connections" => "TCP 连接视图",
            _ => "不可用"
        };
        yield return $"采样模式={mode}；质量={Quality(data.Partial)}；整机上传字节/秒={Rate(data.MachineUpBps)}；整机下载字节/秒={Rate(data.MachineDownBps)}";
        foreach (var row in data.Rows.Take(10))
            yield return $"活跃进程 名称={s.Field(row.Name)}；已建立 TCP={Count(row.TcpConnections)}；上传字节/秒={Rate(traffic ? row.UploadRate : null)}；下载字节/秒={Rate(traffic ? row.DownloadRate : null)}";
    }

    private static IEnumerable<string> System(DiagnosticSystemSnapshot data, FieldScrubber s)
    {
        yield return "[基础系统概况]";
        yield return $"Windows={s.Field(data.Windows)}；逻辑处理器={Unsigned(data.LogicalProcessors)}；物理内存总字节={Unsigned(data.MemoryBytes)}；内存占用率={Percent(data.MemoryLoadPercent)}";
        var seen = new HashSet<char>();
        foreach (var drive in data.FixedDrives.Take(26))
            if (drive.Letter is >= 'A' and <= 'Z' && seen.Add(drive.Letter))
                yield return $"固定盘 {drive.Letter}: 剩余容量={Percent(drive.FreePercent)}";
    }

    private static string Quality(bool partial) => partial ? "部分或有未知" : "完整观测";
    private static string Bytes(decimal? value) => value is >= 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : Unknown;
    private static string Count(int? value) => value is >= 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : Unknown;
    private static string Unsigned(ulong? value) => value is > 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : Unknown;
    private static string Percent(uint? value) => value is <= 100 ? value.Value.ToString(CultureInfo.InvariantCulture) + "%" : Unknown;
    private static string Rate(double? value) =>
        value is >= 0 && double.IsFinite(value.Value) ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : Unknown;

    internal sealed class FieldScrubber(string userName, string machineName, bool maskIdentities = true,
        Func<string, string>? redactSavedKey = null, Action? releaseRedactor = null) : IDisposable
    {
        private Action? _releaseRedactor = releaseRedactor;
        private readonly (string Match, string Mask)[] identities =
            new[] { (CleanIdentity(userName), "<USER>"), (CleanIdentity(machineName), "<HOST>") }
                .Where(pair => pair.Item1.Length > 0)
                .OrderByDescending(pair => pair.Item1.Length).ToArray();

        internal string Field(string? value) => Field(value, MaxFieldUtf8Bytes);

        internal string Field(string? value, int maxUtf8Bytes)
        {
            if (string.IsNullOrWhiteSpace(value)) return Unknown;
            if (value.Length > MaxFieldChars) return Redacted;
            try
            {
                _ = Utf8.GetByteCount(value); // reject malformed surrogates, not replacement characters
                if (HasSavedKey(value)) return Redacted;
                string clean = Clean(value);
                // URI-ish values embedded in names can disguise credentials or
                // identity delimiters. Inspect the normalized value, fail closed on nesting.
                for (int pass = 0; pass < 2 && PercentEscaped.IsMatch(clean); pass++)
                    clean = Clean(Uri.UnescapeDataString(clean));
                if (PercentEscaped.IsMatch(clean)) return Redacted;
                if (clean.Length == 0) return Unknown;
                if (ContainsPrivateData(clean) || HasSavedKey(clean)) return Redacted;
                // Angle brackets from source data can never supply a role/tag delimiter.
                clean = clean.Replace('<', '＜').Replace('>', '＞');
                if (maskIdentities)
                {
                    clean = SharePath.Replace(clean, @"\\<HOST>\<SHARE>");
                    clean = AccountPath.Replace(clean, "${parent}<USER>");
                    clean = UserAlias.Replace(clean, "<USER>");
                    clean = HostAlias.Replace(clean, "<HOST>");
                    clean = RemoveKnownIdentities(clean);
                }
                string quoted = JsonSerializer.Serialize(clean, FieldJson);
                return Utf8.GetByteCount(quoted) <= Math.Min(maxUtf8Bytes, 1024) ? quoted : "[内容过长]";
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return Redacted; }
        }

        internal bool IsToolNameSafe(string value)
        {
            if (value.Length is 0 or > MaxFieldChars) return false;
            try
            {
                if (HasSavedKey(value)) return false;
                _ = Utf8.GetByteCount(value);
                string clean = Clean(value);
                for (int pass = 0; pass < 2 && PercentEscaped.IsMatch(clean); pass++)
                    clean = Clean(Uri.UnescapeDataString(clean));
                return clean.Length > 0 && !PercentEscaped.IsMatch(clean) &&
                    !ContainsPrivateData(clean) && !HasSavedKey(clean);
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return false; }
        }

        internal bool HasSavedKey(string value) =>
            redactSavedKey is not null && !string.Equals(redactSavedKey(value), value, StringComparison.Ordinal);

        public void Dispose() => Interlocked.Exchange(ref _releaseRedactor, null)?.Invoke();

        private static bool ContainsPrivateData(string text) =>
            OptimizerAgentTriage.ContainsCredential(text) || SensitiveMetadata.IsMatch(text) ||
            OpaqueCredential.IsMatch(text) || Endpoint.IsMatch(text);

        private static string CleanIdentity(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 256) return "";
            try { return Clean(value); }
            catch (ArgumentException) { return ""; }
        }

        private static string Clean(string value)
        {
            var result = new StringBuilder(value.Length);
            foreach (Rune rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            {
                if (Rune.IsWhiteSpace(rune)) { result.Append(' '); continue; }
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned)
                    continue;
                result.Append(rune.ToString());
            }
            return result.ToString().Trim();
        }

        private string RemoveKnownIdentities(string value)
        {
            if (identities.Length == 0) return value;
            var result = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length;)
            {
                var tail = value.AsSpan(i);
                // These placeholders were introduced by this sanitizer, not the supplied data.
                if (tail.StartsWith("<USER>") || tail.StartsWith("<HOST>")) { result.Append(tail[..6]); i += 6; continue; }
                if (tail.StartsWith("<SHARE>")) { result.Append(tail[..7]); i += 7; continue; }
                bool masked = false;
                foreach (var (match, mask) in identities)
                {
                    if (!tail.StartsWith(match, StringComparison.OrdinalIgnoreCase)) continue;
                    result.Append(mask);
                    i += match.Length;
                    masked = true;
                    break;
                }
                if (!masked) result.Append(value[i++]);
            }
            return result.ToString();
        }
    }
}
