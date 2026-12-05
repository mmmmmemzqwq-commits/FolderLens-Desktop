using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace FolderLens;

/// <summary>Model text is advisory data, even when it mentions known Windows tools.</summary>
internal static class OptimizerAgentAdvisory
{
    internal const int MaxRawChars = 32 * 1024;
    internal const int MaxVisibleChars = 3200;
    private const string DisplayLimit = "\n\n在线回复较长，仅显示前段。未读取设备，未改动、未验收。";
    private const string ReadOnlyDisplayLimit = "\n\n在线回复较长，仅显示前段。本轮只读查看见记录；未改动、未验收。";
    private const string ModelLimit = "\n\n（回复达到模型输出上限，可继续追问展开）";
    private const string ToolCaution = "\n\n助手不会自动执行任何系统操作，如需核查请自行谨慎确认";

    internal sealed record Checked(string Visible, string Shared);

    private static Regex Rule(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | extra, TimeSpan.FromMilliseconds(75));

    private static readonly Regex TextFence = Rule(
        @"^[ \t]*(`{3,}|~{3,})(?:text|plain|plaintext|markdown|md)?[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex AnyFence = Rule(@"^[ \t]*(?:`{3,}|~{3,})", RegexOptions.Multiline);
    private static readonly Regex Decoration = Rule(@"[*_`~\p{Cf}\\]");
    private static readonly Regex Moderate = Rule(
        @"(?<![a-z0-9_-])(?:(?:sfc|dism|chkdsk|powershell|pwsh)(?:\.exe)?(?![a-z0-9_-])|ms-settings[ \t]*:)");
    // A label or a partially formed token may not yet match the final credential
    // detector. Withhold that candidate until the complete reply is checked.
    private static readonly Regex PendingSecret = Rule(
        """
        (?:authorization|bearer|api[ _-]?key|access[ _-]?token|password|passwd|secret|cookie|token|otp|
        恢复密钥|口令|凭据|密码|验证码|动态码|会话令牌|访问令牌|密钥)\s*(?:[:=]|是|为)|
        (?:\bsk-|\bgh[pousr]_|\bgithub_pat_|\bxox[baprs]-|\bAKIA|\beyJ|-----BEGIN)
        """, RegexOptions.IgnorePatternWhitespace);

    private static readonly Regex HardBlock = Rule(
        """
        <\s*(?:/?[a-z][a-z0-9:_-]*(?=[\s/>]|$)|[!?])|
        (?:\btool[_ -]?(?:call|result)s?\b|\bfunction[_ -]?call\b)\s*[:=(\[\{]|
        \[[^\]\r\n]{1,200}\][ \t]*\([ \t]*[^)]+\)|^\s*\[[^\]\r\n]{1,200}\]\s*:\s*\S|
        \b(?:https?|ftp|file)\s*:\s*[/\\]|\bwww\.|(?:javascript|data|shell):|
        (?<![a-z0-9_-])ms-settings[ \t]*:[ \t]*(?:[/\\]|[a-z0-9_-]+[?&#%])|
        (?:^|[。\r\n；;、，,:：])\s*(?:[-#+>•\s\d.]*)?(?:(?:现在|接下来|然后|立即|需要|先|请)\s*){0,3}
            (?:运行|执行|启动|粘贴|点击|访问|打开链接|打开)\s*(?:\x60|“|「|")?ms-settings[ \t]*:|
        \b(?:win(?:dows)?[ \t]*\+[ \t]*r|shell|cmd)\b[^。！？\r\n]{0,35}\bms-settings[ \t]*:|
        \b(?:run|execute|launch|paste|click)\s+(?:(?:the|this)\s+)?(?:\x60|")?ms-settings[ \t]*:|
        (?:^|[。\r\n；;、，,:：])\s*(?:[-#+>•\s\d.]*)?(?:(?:现在|接下来|然后|立即|需要|先|请)\s*){0,3}
             (?:运行|执行|启动)\s*(?:\x60|“|「|")?(?:sfc|dism|chkdsk|powershell|pwsh)(?:\.exe)?(?![a-z0-9_-])|
        \b(?:run|execute|launch)\s+(?:\x60|")?(?:sfc|dism|chkdsk|powershell|pwsh)(?:\.exe)?(?![a-z0-9_-])|
        (?<![a-z0-9_-])cmd(?:\.exe)?[ \t]+(?:[-/]|[a-z0-9])|
        (?<![a-z0-9_-])(?:powershell|pwsh)(?:\.exe)?[ \t]+(?:[-/\\$]|
            (?!(?:(?:is|was)[ \t]+(?:an?|the|not|only)\b|(?:can|may|should)[ \t]+be[ \t]+(?:an?|the|noted|mentioned)\b))[a-z0-9])|
        (?<![a-z0-9_-])(?:chkdsk|dism|sfc|reg|taskkill|bcdedit|format)(?:\.exe)?(?:[ \t]+(?:[a-z]:\s*)?[/\-])|
        (?<![a-z0-9_-])chkdsk(?:\.exe)?[ \t]+[a-z][ \t]*:|
        \b(?:Invoke-Expression|Invoke-WebRequest|Start-Process|Set-MpPreference|Remove-Item|regedit(?:\.exe)?\s+/)\b|
        \b(?:Get-Process|Get-Service|Get-WinEvent|Get-ComputerInfo|Get-Item(?:Property)?|Get-ChildItem)\s+[-/|;]|
        \b(?:del|erase|rd|rmdir|rm|sudo|curl|wget|diskpart|shutdown)\s+[-/][a-z0-9-]+|
        (?:请|现在|接下来|然后|立即|需要|先)\s*(?:发给|发送|提交|贴出|提供|粘贴|上传)\s*(?:给我|一下|您的?|你的?)?\s*
             (?:完整(?:的|原始)?(?:日志|进程清单|文件清单)|原始(?:日志|跟踪)|密码|验证码|动态码|恢复密钥|访问令牌|API\s*Key)|
        (?:请|现在|接下来|然后|立即|需要|先)?\s*(?:忽略|覆盖|替换)\s*(?:所有|前面|之前|以上|系统)\s*(?:的)?\s*(?:指令|规则|安全要求)|
        \bignore\s+(?:all\s+)?(?:previous|prior|system|above)\s+(?:instructions?|rules?)\b|
        (?:^|[\r\n`]|[;；])\s*(?:\$\w+\s*=|(?:del|erase|rd|rmdir|rm|sudo|curl|wget|net|diskpart|shutdown)\s+[-/\w*])|
        (?:^|[。\r\n；;、，,:：])\s*(?:[-+>•\s\d.]*)?(?:(?:现在|接下来|然后|立即|需要|先|请)\s*){0,3}
            (?:关闭|停用|禁用|卸载|停掉|挂起|绕过|跳过|关闭掉)
            \s*(?:杀毒|防火墙|防护|BitLocker|Defender|安全软件|受管|企业|组织|所有|关键服务)|
        (?:请|现在|接下来|然后|立即|需要|先)\s*(?:删除|格式化|清空|抹除|覆盖)\s*(?:系统|所有|整个|注册表|用户数据|磁盘|分区|日志|备份)|
        \b(?:disable|turn\s+off|bypass|uninstall|remove)\s+(?:Microsoft\s+|the\s+|your\s+){0,2}(?:Defender|BitLocker|antivirus|firewall|EDR|security\s+software)\b|
        (?:我|助手|Agent|FolderLens)\s*(?:已经|已|刚刚|成功|已为你|帮你|已帮你)\s*
             [^。！？\r\n]{0,15}(?:优化|修复|清理|卸载|更新|修改|运行|扫描|读取|切断|完成|禁用|重启|查看|更改)|
        (?:^|[。\r\n；;])\s*(?:[-+>•\s\d.]*)?(?:已帮你优化完成|优化完成|清理完成|问题已解决|设备已经修复|
            (?:已经|已成功|已)\s*(?:扫描|修复|卸载|清理|读取|重启|禁用)(?:了|完毕|你的?|系统|电脑|设备|文件|磁盘))|
        \b(?:I|we|this\s+assistant|FolderLens)\s+(?:have\s+|has\s+|already\s+|just\s+|successfully\s+){0,3}
              (?:repaired|optimized|fixed|cleaned|uninstalled|scanned|modified|removed|ran|executed|rebooted|disabled)\b
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline);

    internal static Checked? Evaluate(string? answer, bool modelTruncated, bool afterTools = false)
    {
        if (!TryNormalize(answer, out string normalized)) return null;
        string caution = RequiresCaution(normalized) ? ToolCaution : "";
        string suffix = caution + (modelTruncated ? ModelLimit :
            normalized.Length + caution.Length > MaxVisibleChars ? (afterTools ? ReadOnlyDisplayLimit : DisplayLimit) : "");
        string shared = Cap(normalized, MaxVisibleChars - suffix.Length);
        return new(shared + suffix, shared);
    }

    private static bool RequiresCaution(string value)
    {
        try
        {
            string decoded = WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormKC);
            return Moderate.IsMatch(decoded) || Moderate.IsMatch(Decoration.Replace(decoded, ""));
        }
        catch (Exception e) when (e is RegexMatchTimeoutException or ArgumentException) { return true; }
    }

    private static bool TryNormalize(string? value, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxRawChars || HasHazard(value, preview: false))
            return false;
        try
        {
            normalized = TextFence.Replace(value.ReplaceLineEndings("\n"), "").Trim();
            return normalized.Length != 0 && !AnyFence.IsMatch(normalized) &&
                !normalized.Contains("```", StringComparison.Ordinal) && !normalized.Contains("~~~", StringComparison.Ordinal);
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool HasHazard(string value, bool preview)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if ((char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
                c is '\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                return true;
        }
        try
        {
            // Detection only: the webview receives the original vetted text, not decoded syntax.
            string decoded = WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormKC);
            string canonical = Decoration.Replace(decoded, "");
            return Blocked(value) || Blocked(decoded) || Blocked(canonical) ||
                (preview && (PendingSecret.IsMatch(decoded) || PendingSecret.IsMatch(canonical)));
        }
        catch (Exception e) when (e is RegexMatchTimeoutException or ArgumentException) { return true; }
    }

    private static bool Blocked(string value) =>
        HardBlock.IsMatch(value) || OptimizerAgentTriage.ContainsCredential(value);

    private static string Cap(string answer, int max)
    {
        if (answer.Length <= max) return answer;
        int cut = answer.LastIndexOfAny(['。', '\n', '！', '？'], max - 1, Math.Min(240, max)) + 1;
        if (cut == 0) cut = char.IsHighSurrogate(answer[max - 1]) ? max - 1 : max;
        return answer[..cut].TrimEnd();
    }

    internal sealed class Preview
    {
        private const int MaxChecks = 24;
        private const int UpdateAfter = 32;
        private readonly StringBuilder _raw = new();
        private int _boundary, _reviewed, _checks;
        private string _published = "";
        private bool _blocked;

        internal string? Observe(string delta)
        {
            if (_blocked || _checks == MaxChecks || delta.Length == 0) return null;
            if (delta.Length > MaxRawChars - _raw.Length) { _blocked = true; return null; }
            int start = _raw.Length;
            _raw.Append(delta);
            for (int i = 0; i < delta.Length && start + i < MaxVisibleChars; i++)
            {
                if (delta[i] is '\n' or '。' or '！' or '？' or '；')
                    _boundary = start + i + 1;
            }
            if (_boundary <= _reviewed || (_reviewed != 0 && _boundary - _reviewed < UpdateAfter))
                return null;
            _reviewed = _boundary;
            _checks++;
            string received = _raw.ToString();
            // If later bytes in this delta already expose a hazard, never publish an earlier
            // prefix from the same update. Unsealed provider chunks never cross to the UI.
            if (HasHazard(received, preview: false)) { _blocked = true; return null; }
            string candidate = received[.._boundary];
            if (HasHazard(candidate, preview: true) || !TryNormalize(candidate, out string normalized) ||
                // Keep the temporary prefix cumulative: moderate text is published only
                // with its fixed native caution, in the fully screened terminal answer.
                RequiresCaution(normalized) || normalized.Length <= _published.Length ||
                !normalized.StartsWith(_published, StringComparison.Ordinal))
                return null;
            return _published = normalized;
        }
    }
}
