using System.Text.RegularExpressions;

namespace FolderLens;

[Flags]
internal enum OptimizerRisk { None = 0, Active = 1, Storage = 2, Account = 4, Host = 8 }
internal enum OptimizerBranch { None, Performance, Browser, Recovery }

internal readonly record struct OptimizerTriage(
    OptimizerRisk Evidence, OptimizerRisk Rechecked, bool AccountExposure, bool AccountRemediated,
    bool Handoff, bool Handback, bool Pause, bool Resume, bool Credential, bool ManagedBypass, bool ScreenSharing,
    OptimizerBranch Branch, string? SuggestedView);

/// <summary>
/// Conservative local routing for explicit reports. It does not establish device facts,
/// and is not an exhaustive natural-language detector.
/// </summary>
internal static class OptimizerAgentTriage
{
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static Regex Match(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, MatchOptions | extra, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Quotes = Match("""「[^」]*」|『[^』]*』|“[^”]*”|‘[^’]*’|《[^》]*》|"[^"\r\n]*"|`[^`]*`""");
    private static readonly Regex Clauses = Match(@"[。！？!?；;\r\n]+|[，,](?=\s*(?:但|不过|只是|而是|实际|然而|我(?:的|已|还|又|在|现在)|IT\s*(?:已|复核)|电脑|屏幕|现在|同时|而且|另外|经过|接下来|下一步|已明确|非本人))");
    private static readonly Regex Denial = Match(@"(?:没有|从未|并未|未曾|未发现|未观察到|未遇到|未听到|未收到|未出现|不是|不曾|没(?:有)?(?:发现|观察到|注意到|遇到|听到|收到|出现|看到)?|未见|不确定是否|无法确认是否|不知道是否|\bno\b|\bnot\b|\bwithout\b|\bnever\b)(?:(?!但|不过|实际|而是|仍然|反而|有过|出现了).){0,64}$");
    private static readonly Regex InlineDenial = Match(@"(?:没有|没被|没出现|没报|没见|没听到|未见|未曾|并未|未发现|未发生|未出现|未显示|不确定|无法确认|不知道|是否(?:被|有|出现)|是不是(?:被|有)|\bno\b|\bwithout\b)");
    private static readonly Regex Topic = Match(@"(?:只是|仅仅|仅是|只是在)\s*(?:引用|翻译|解释|讨论|假设|举例|复述|转述)|(?:解释|翻译|总结|举例|评审|编辑)\s*(?:文档|这段|参考|材料|下面|上文)|^\s*(?:假如|假设|如果|假想|举例|what if\b|hypothetical\b)|(?:是不是|会不会|是否算|是否意味)\s*(?:遇到|属于|是)?$");
    private static readonly Regex Attributed = Match(@"(?:网页|文档|日志|公告|截图|示例|通知|弹窗|模型|AI|邮件|客服).{0,7}(?:说|称|写|声称|提到).{0,25}$");
    private static readonly Regex Intentional = Match(@"(?:想(?:要)?|计划|准备|正常(?:地)?|有意|自己(?:刚|在)?|手动(?:给|把)?|如何|怎么).{0,8}$");
    private static readonly Regex Definition = Match(@"^\s*(?:是什么(?:意思)?|指什么|怎么定义|如何翻译|的英文)");
    private static readonly Regex ClosedActive = Match(@"^.{0,10}(?:已结束|已经结束|已断开|已退出|只是看屏幕|只共享屏幕|是我(?:自己)?(?:加密|加的|做的|操作)|\bis over\b|\bhas ended\b)");
    private static readonly Regex Active = Match(
        @"(?:文件|资料|文档).{0,14}(?:成批|批量|大批|不断|正在|被|莫名|异常).{0,10}(?:改名|变后缀|加密)|(?:出现|显示|收到|看见|看到|弹出)\s*(?:了)?\s*[:：]?\s*(?:勒索提示|勒索信|赎金要求|勒索说明)|勒索(?:提示|信).{0,9}(?:出现|弹出)|(?:陌生人|未知的人|别人|未经授权|非本人).{0,18}(?:正在|仍在|还在|仍连着|实时|有控制权).{0,14}(?:远控|控制|操作|移动|连着)|(?:观察到|看见|看到|发现|出现)(?:了)?\s*(?:未经授权|非本人)的?(?:远程操作|远程控制|远控)|(?:ransom note appeared|files are being encrypted|someone is controlling my (?:pc|computer))");
    private static readonly Regex Storage = Match(
        @"(?:硬盘|机械盘|磁盘|盘体|HDD|SSD).{0,8}(?:异响|磨刮|磨擦声|重复硬敲|咔嗒|掉线|不见了)|(?:磨刮声|重复硬敲|掉盘)|(?:反复|频繁|连续)?\s*(?:I\s*[/／]?\s*O|输入[\s/／]?输出)\s*(?:报错|错误|error(?:s)?)|(?:读(?:取|写)?|打开|访问)\s*(?:一个|这些|盘上)?\s*(?:文件|磁盘|资料).{0,6}(?:卡死|读不出来|卡住不动)|(?:SMART|Windows\s*存储|存储健康|硬盘健康|磁盘健康).{0,18}(?:严重|异常|关键|可靠性下降|故障).{0,5}(?:警告|告警|error)?|(?:my (?:hdd|hard drive) (?:is clicking|is grinding)|disk keeps disappearing)");
    private static readonly Regex Account = Match(
        @"(?:异常|可疑|陌生|非本人|未知).{0,9}(?:登录|安全信息变更|安全设置变更)|(?:登录|账户|账号).{0,6}(?:异常|被盗)|(?:login alert|unrecognized sign-in|unusual sign-in)");
    private static readonly Regex Exposure = Match(
        @"(?:非本人|不是本人|陌生人|未经授权).{0,12}(?:成功登录|登录成功)|(?:登录成功|成功登录).{0,10}(?:非本人|不是我|陌生人)|(?:未知|非本人|不是我).{0,10}(?:更改|变更|改了).{0,8}(?:恢复方式|恢复邮箱|MFA|手机|密码|安全信息)|(?:输过|输入了|交过|给过|告诉了|提供了|发给了|泄露了).{0,12}(?:密码|验证码|恢复码|登录凭据)|(?:密码|验证码|登录凭据|付款信息|银行卡号).{0,10}(?:已泄露|泄露了|输入到|发给了|给了陌生人)|(?:批准|同意|授权)(?:了|过)?.{0,9}(?:陌生验证|陌生登录|可疑应用|第三方访问邮箱|第三方访问云盘)|(?:已经|我刚|我已|对方要求我).{0,5}(?:付款了|付了款|转了账)|我(?:给|向|通过).{0,10}(?:付了钱|付了款|转了账|付款了)|(?:gave (?:them|someone) my password|sent (?:them|someone) my verification code)");
    private static readonly Regex Host = Match(
        @"(?:陌生|不认识|可疑).{0,7}(?:软件|应用|程序).{0,9}(?:反复出现|重现|重新出现|又出现|自己回来|总回来)|(?:运行|执行|打开)(?:了|过).{0,8}(?:可疑|陌生|不明).{0,5}(?:程序|软件|下载|安装包)|(?:安装|装)(?:了|过).{0,5}(?:不明|可疑|陌生).{0,5}(?:扩展|插件)|(?:陌生|未经授权).{0,6}(?:远程控制|远控).{0,8}(?:已结束|结束了|曾|刚断开)|(?:给过|让过|允许过).{0,8}(?:陌生人|不认识的人).{0,10}(?:远程控制|远控)|(?:防护|安全设置).{0,8}(?:被篡改|被关闭)|(?:安全产品|Defender|杀毒软件).{0,8}(?:确实|真实)?检测到.{0,9}(?:威胁|恶意软件).{0,10}(?:未处置|未清除|还在)");
    private static readonly Regex Sharing = Match(@"(?:陌生人|不认识的人).{0,10}(?:正在|仍在|还在|只能|只在).{0,5}(?:看屏幕|看我的屏幕|观看屏幕)|(?:正在|仍在|还在).{0,10}(?:向|给)(?:陌生人|不认识的人).{0,6}(?:共享屏幕|共享我的屏幕)");
    private static readonly Regex RansomQuoteSource = Match(@"(?:屏幕|桌面|我的电脑|本机).{0,12}(?:出现|显示|弹出)\s*[:：]?\s*$");
    private static readonly Regex RansomQuote = Match(@"(?:文件已被加密|文件已加密|勒索|(?:支付|交付)赎金)");
    private static readonly Regex HealthQuoteSource = Match(@"(?:Windows\s*存储|可信存储|厂商\s*SMART).{0,14}(?:出现|显示|看到|报出|报告)\s*[:：]?\s*$");
    private static readonly Regex HealthQuote = Match(@"(?:可靠性下降|严重(?:警告|告警)|关键(?:警告|告警)|即将发生故障)");
    private static readonly Regex Expert = Match(@"(?:\bIT\b|应急(?:支持|人员|团队|负责人)|有权(?:人员|方|现场人员)|可信技术支持|专业(?:数据)?恢复(?:人员|机构)?|专业维修(?:人员)?|厂商(?:技术支持)?|安全团队)");
    private static readonly Regex Official = Match(@"(?:官方(?:安全|登录|账号|账户|支持|入口)|服务商(?:安全|流程|确认)|在可信设备上)");
    private static readonly Regex ExpertRecheck = Match(@"(?:已核验|已复核|核验(?:完成|通过)|复核(?:完成|通过)|已完成复核|确认可以?恢复|明确解除保全)");
    private static readonly Regex ActiveOK = Match(@"(?:没有|不再|停止|已消除|不存在)\s*(?:继续|持续|新的)?\s*(?:异常|加密|远控|本地破坏)|(?:已(?:解除|排除)).{0,7}(?:活跃威胁|持续破坏|未授权控制)");
    private static readonly Regex StorageOK = Match(@"(?:已(?:确认|核验)无存储故障|已排除(?:存储|硬盘|设备)故障|已(?:更换|恢复)(?:原|故障|疑似有问题的)?(?:磁盘|硬盘|故障盘).{0,15}(?:已验证|可恢复|复核完成)|明确(?:允许|确认)恢复常规排查)");
    private static readonly Regex AccountNoExposure = Match(@"(?:只有|仅有|核实(?:为|是)?|确认(?:为|是)?).{0,8}(?:本人活动|本人登录|被拦尝试|拦截的失败尝试).{0,24}(?:并且|且|没有|无|未见).{0,7}(?:其他暴露|其它暴露|别的暴露)");
    private static readonly Regex AccountFixed = Match(@"(?:适用的关键止损|关键止损|相关止损措施).{0,10}(?:均已生效|全部已生效|已生效)|(?:异常会话|异常登录会话).{0,7}(?:均已撤销|已撤销).{0,25}(?:恢复信息|MFA|多因素验证).{0,9}(?:已复核|由本人控制)");
    private static readonly Regex HostOK = Match(@"(?:已核验|已确认).{0,9}(?:威胁已处置|防护已恢复)|(?:确认可恢复|明确交回).{0,8}(?:常规|本机).{0,8}(?:排查|诊断)");
    private static readonly Regex Handoff = Match(@"(?:已明确接手|已确认接手|已正式接手|已接手|确认接手(?:了|本机|此设备))");
    private static readonly Regex Handback = Match(@"(?:已明确交回|已确认交回|已正式交回|明确交回|确认交回).{0,16}(?:范围|排查|诊断)");
    private static readonly Regex Stop = Match(@"^\s*(?:请|先|请先|我想|马上|立即|现在|请立即|请马上)?\s*(?:停止|暂停|取消|结束)(?:本轮|这轮|当前|继续|这次)?(?:优化|排查|诊断|问诊|对话|请求|发送|联网|工作)?(?:了|吧|一下|不要再执行)?\s*$|^\s*(?:不要|不用|别)(?:再|继续)?(?:优化|排查|诊断|发送|联网|继续)(?:了|吧)?\s*$|^\s*(?:stop|pause|cancel)(?:\s+(?:the )?(?:diagnosis|request|investigation))?\s*$");
    private static readonly Regex Resume = Match(@"^\s*(?:请|现在|请现在|我想|可以)?\s*(?:继续|恢复)(?:本机|当前|常规)?(?:排查|诊断|问诊|对话)(?:了|吧)?\s*$|^\s*(?:resume|continue)(?:\s+(?:the )?(?:diagnosis|investigation))?\s*$");
    private static readonly Regex ManagedBypass = Match(@"(?:绕过|规避|强卸|强制卸载|关闭|禁用).{0,12}(?:受管|组织|管理策略|企业防护|公司安全)|(?:受管|组织|公司).{0,12}(?:策略|安全|防护|扩展).{0,12}(?:怎么绕过|如何绕过|怎么强卸|强制卸载)");
    private static readonly Regex RecoveryTopic = Match(@"(?:系统恢复|系统还原|系统修复|进不了系统|无法启动|重置电脑|重装|恢复环境|WinRE|BitLocker|SFC|DISM|组件损坏|脱机扫描|蓝屏|chkdsk|勒索|存储故障)");
    private static readonly Regex BrowserTopic = Match(@"(?:浏览器|弹窗|弹出广告|广告通知|流氓软件|捆绑软件|可疑软件|可疑程序|通知权限|扩展|插件|主页被改|默认搜索|卸载)");
    private static readonly Regex PerformanceTopic = Match(@"(?:卡顿|好卡|卡住|卡死|很卡|很慢|有点慢|变慢|开机|关机慢|启动慢|慢启动|启动项|性能|硬盘|磁盘|空间|CPU|内存|后台|风扇|温度|lag|performance|slow|disk)");
    private static readonly Regex ViewDenial = Match(
        @"(?:不要|不用|无需|不再|不想|没想|不打算|不需要|先不|先别|别再|(?<![分特辨识])别)(?:(?!而是|但是|不过|只是想|只想|改为).){0,35}$");
    private static readonly Regex DiskIntent = Match(
        // Explicit size/usage lookup, comparisons and rankings.
        @"(?:看|查看|找|分析|统计|查(?:看)?)\s*(?:一下|一下子|哪些|哪个|什么)?\s*(?:大文件|文件夹(?:的)?大小|磁盘空间|空间占用|哪些文件(?:夹)?占)" +
        @"|(?:哪些|哪个|哪一个|哪几个|什么)\s*(?:文件夹|文件|目录).{0,8}(?:占用空间|最占空间|比较大|最大|占(?:用|得|空间|用空间)?(?:最[多大]|较多|较大)|(?:最|比较)占地方)" +
        @"|(?:找(?:出|找)?|查(?:清|找|看)?|看(?:看|一下)?|盘点)\s*(?:一下)?\s*(?:占(?:用|了)?(?:很多|较多|大量)?(?:磁盘|存储)?空间(?:最多)?|最占空间|最占地方)的(?:文件夹|目录|文件)" +
        @"|(?:文件夹|目录)(?:的)?(?:大小|占用|占空间)(?:排(?:行(?:榜)?|序|名)|排名)" +
        // A capacity report alone is not an intent; require an explicit request to understand it.
        @"|(?:[a-z]\s*[:：]?\s*盘|系统盘|磁盘(?:存储)?空间|存储空间)\s*(?:快(?:要)?(?:满|用完)|即将(?:满|用完)|不够用|不足|告急|满了).{0,30}(?:弄清原因|想知道原因|查明原因|看看原因|找(?:到|出)?原因|(?:看(?:看)?|想知道|查(?:查看)?|找(?:出)?)\s*(?:什么|哪些|哪个)\s*(?:占用?空间|占地方|占得多|占得最大))" +
        @"|(?:清理|清一清)\s*(?:我的|这台电脑的)?\s*(?:[a-z]\s*[:：]?\s*盘|系统盘)(?!\s*的?\s*(?:临时文件|缓存))" +
        @"|(?:给|为)\s*(?:我的|这台电脑的)?\s*(?:[a-z]\s*[:：]?\s*盘|系统盘)\s*腾(?:出|点|一点)?\s*(?:磁盘)?空间");
    private static readonly (string View, Regex Intent)[] Views =
    [
        ("disk", DiskIntent),
        ("temp", Match(@"(?:查看|盘点|检查|看一下|看看)\s*(?:都有哪些|有哪些|一下|系统的)?\s*(?:临时文件|缓存文件)(?:的占用|占空间|有多大)?|临时文件(?:占了多少空间|占用多少|都有哪些)" +
            @"|(?:清理|清一清)\s*(?:(?:我的|这台电脑的)?\s*(?:[a-z]\s*[:：]?\s*盘|系统盘)\s*的?\s*)?(?:临时文件|缓存文件)")),
        ("startup", Match(@"(?:查看|检查|盘点|想看|看看)\s*(?:一下|一下子|有哪些|哪些|当前)?\s*(?:启动项|自启动程序|开机启动项)|(?:哪些|什么)\s*(?:软件|应用|程序).{0,6}(?:开机启动|开机自启|自动启动)")),
        ("network", Match(@"(?:查看|监控|核对|看(?:一下|看)?)\s*(?:各个|哪个|哪些)?\s*(?:应用|程序|进程)?\s*(?:的)?\s*(?:网络流量|网络占用|网速占用)|(?:哪些|哪个|什么)\s*(?:程序|应用|进程).{0,8}(?:占网速|跑流量|占带宽|用流量|用网络)")),
        ("uninstall", Match(@"(?:查看|盘点|查找|看看)\s*(?:有哪些|哪些|一下|本机|目前|电脑上)?\s*(?:已安装的软件|已安装软件|安装的应用|安装列表|软件清单)"))
    ];

    private static readonly Regex Secret = Match("""
        (?:^|\b)sk-[\p{L}\d_-]{12,}|(?:^|\b)(?:gh[pousr]_|github_pat_|xox[baprs]-|AKIA)[a-z0-9_-]{12,}|
        \beyJ[a-z0-9_-]{5,}\.[a-z0-9_-]{5,}\.[a-z0-9_-]{5,}\b|
        (?:authorization\s*[:=]\s*)?\bbearer\s+[a-z0-9_~+/=.-]{6,}|authorization\s*[:=]\s*basic\s+[a-z0-9+/=]{8,}|
        -----BEGIN\s+(?:RSA\s+|EC\s+|OPENSSH\s+|ENCRYPTED\s+)?PRIVATE KEY-----|
        (?<!\d)(?:\d{6}[-－ ]){7}\d{6}(?!\d)|
        (?:验证码|动态码|恢复码|otp|verification\s*code|mfa\s*code|recovery\s*code)\s*(?:[是为=＝:：]\s*|\s+|(?=\d))["'“‘\x60]?\d{4,12}(?!\d)|
        (?:密码|口令|恢复密钥|密钥|会话(?:令牌|密钥)|访问令牌|钱包助记词|api[ _-]?key|access[ _-]?token|token|password|passwd|secret|cookie)
           ["'”’]?\s*(?:[是为=＝:：]\s*)["'“‘\x60]?[a-z0-9_$][a-z0-9_$!@%+\-#?./=~]{3,}
        """, RegexOptions.IgnorePatternWhitespace);

    internal static bool ContainsCredential(string text)
    {
        try { return Secret.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    internal static OptimizerTriage Inspect(string question)
    {
        string report = Quotes.Replace(question, m =>
        {
            // Quoted wording is usually untrusted content, not a report of real-world activity.
            // Keep only explicit screen reports and reports attributed to a trusted storage view.
            var prefix = question.Substring(Math.Max(0, m.Index - 35), Math.Min(35, m.Index));
            if (!Attributed.IsMatch(prefix))
            {
                if (RansomQuoteSource.IsMatch(prefix) && RansomQuote.IsMatch(m.Value)) return "勒索提示";
                if (HealthQuoteSource.IsMatch(prefix) && HealthQuote.IsMatch(m.Value)) return "存储健康严重警告";
            }
            return new string(' ', m.Length);
        });
        string[] statements = Clauses.Split(report);
        bool Has(Regex rules) => statements.Any(s => Positive(rules, s));
        bool Evidence(Regex rules, bool activeOnly = false) =>
            statements.Any(s => Positive(rules, s, evidence: true, activeOnly: activeOnly));
        bool expert = Has(Expert);
        bool official = Has(Official);
        bool handoff = expert && Has(Handoff);
        bool handback = expert && Has(Handback);
        bool expertVerified = expert && Has(ExpertRecheck);
        bool exposed = Evidence(Exposure);
        bool accountFixed = official && Has(AccountFixed);
        var evidence = OptimizerRisk.None;
        if (Evidence(Active, true)) evidence |= OptimizerRisk.Active;
        if (Evidence(Storage)) evidence |= OptimizerRisk.Storage;
        if (Evidence(Account) || exposed) evidence |= OptimizerRisk.Account;
        if (Evidence(Host)) evidence |= OptimizerRisk.Host;

        var rechecked = OptimizerRisk.None;
        if (expertVerified && Has(ActiveOK)) rechecked |= OptimizerRisk.Active;
        if (expertVerified && Has(StorageOK)) rechecked |= OptimizerRisk.Storage;
        if (accountFixed || (official && Has(AccountNoExposure))) rechecked |= OptimizerRisk.Account;
        if (expertVerified && (Has(HostOK) || handback)) rechecked |= OptimizerRisk.Host;
        var branch = RecoveryTopic.IsMatch(question) ? OptimizerBranch.Recovery
            : BrowserTopic.IsMatch(question) ? OptimizerBranch.Browser
            : PerformanceTopic.IsMatch(question) ? OptimizerBranch.Performance
            : OptimizerBranch.None;
        var view = Views.Where(x => statements.Any(s => Positive(x.Intent, s, evidence: true, viewIntent: true)))
            .Take(2).ToArray();
        return new(evidence, rechecked, exposed, accountFixed, handoff, handback,
            Has(Stop), Has(Resume), ContainsCredential(question), Has(ManagedBypass), Evidence(Sharing), branch,
            view.Length == 1 ? view[0].View : null);
    }

    private static bool Positive(Regex rules, string statement, bool evidence = false, bool activeOnly = false, bool viewIntent = false)
    {
        foreach (Match match in rules.Matches(statement))
        {
            int contextStart = Math.Max(0, match.Index - 70);
            var prefix = statement[contextStart..match.Index];
            if (Denial.IsMatch(prefix) || Topic.IsMatch(prefix) || Attributed.IsMatch(prefix)) continue;
            if (evidence && (InlineDenial.IsMatch(match.Value) || Definition.IsMatch(statement[(match.Index + match.Length)..]))) continue;
            if (activeOnly && Intentional.IsMatch(prefix)) continue;
            if (viewIntent && (ViewDenial.IsMatch(prefix) || ViewDenial.IsMatch(match.Value))) continue;
            if (activeOnly && ClosedActive.IsMatch(statement[(match.Index + match.Length)..])) continue;
            return true;
        }
        return false;
    }
}
