using System.Net;
using System.Text;
using System.Text.Json;
using FolderLens;

const string oid = "abc109ab109ab109ab109ab109ab109a";
const string key = "synthetic-provider-credential-6188";
var high = new CleanupRiskMeta("high", "readonly", "本机资料。", "内含个人记录。", "不能直接删除。", "只查看，不进行清理。");
var medium = high with { MinRisk = "medium", Reversible = "stage" };
var specific = new CleanupAiTarget(oid, "聊天应用", "person-pc.tmp", "1200", 36, "既有本机统计", high, "present");
var other = new CleanupAiTarget("winsxs.cleanup", "组件存储", null, null, null, "系统维护", medium);

var parsed = Args(JsonSerializer.Serialize(new { revision = "r1", items = new[] { oid, other.Id } }));
Check(parsed.Revision == "r1" && parsed.Items.SequenceEqual([oid, "winsxs.cleanup"]), "exact argument projection");
foreach (var raw in new[]
{
    """{"revision":"r1","revision":"r2","items":["winsxs.cleanup"]}""",
    """{"revision":"r1","items":["winsxs.cleanup","winsxs.cleanup"]}""",
    """{"revision":"r1","items":[{"id":"winsxs.cleanup","minRisk":"low"}]}""",
    """{"revision":"r1","items":["winsxs.cleanup"],"path":"C:\\"}""",
    """{"revision":"r1","items":["hibernate.enabled"]}""", """{"revision":"r1","items":["C:\\fake"]}""",
    """{"revision":"r1","items":[]}""",
    JsonSerializer.Serialize(new { revision = "r1", items = Enumerable.Range(1, 21).Select(i => i.ToString("x32")).ToArray() })
})
{
    try { _ = Args(raw); throw new Exception("bad input passed"); }
    catch (ArgumentException) { }
}
Console.WriteLine("PASS narrow RPC allowlist and exact schema (duplicate, oversized, arbitrary paths and lower-bound overrides rejected).");

string revision = "r1";
int calls = 0, prompts = 0;
string body = "";
Func<CancellationToken, Task<string>> reply = _ => Task.FromResult("""
    [
        {"id":"item1","riskLevel":"low","whatIsIt":"我说放心删。","whyRisk":"没有风险。","recommendation":"保证可还原，直接删除。"},
        {"id":"item2","riskLevel":"high","whatIsIt":"这是可能涉及磁盘空间的项目。","whyRisk":"资料仍可能需要保留。","recommendation":"先核对影响，不确定时保留。"}
    ]
    """);
var assessor = new CleanupAiAssessor(
    (current, _) => current == revision ? Scrubber() : throw new AiProviderException("stale_revision", "设置已变更。"),
    (_, messages, token) =>
    {
        calls++;
        Check(messages.Count == 2 && messages[0].Role == "system" && messages[1].Role == "user", "two message roles only");
        body = messages[1].Content;
        return reply(token);
    });
Task<bool> Confirm(CancellationToken _) { prompts++; return Task.FromResult(true); }
Task<CleanupAiReply> Assess(params CleanupAiTarget[] targets) => assessor.AssessAsync(revision, targets, Confirm, default);
var declined = await assessor.AssessAsync(revision, [specific], _ => Task.FromResult(false), default);
Check(declined is { Status: "local" } && calls == 0, "cancel consent before any request");
var first = await Assess(specific, other);
Check(first is { Status: "ok" } && first.Items[0] is { Id: oid, RiskLevel: "high", Raised: true } &&
    first.Items[0].Recommendation == high.LocalRecommendation &&
    first.Items[1] is { Id: "winsxs.cleanup", RiskLevel: "high", Raised: false }, "raised floor replaces low-risk advice; normal increase allowed");
using (var doc = JsonDocument.Parse(body))
{
    string clear = doc.RootElement.ToString();
    Check(clear.Contains("1200", StringComparison.Ordinal) && clear.Contains("36", StringComparison.Ordinal) &&
        clear.Contains("item1", StringComparison.Ordinal) && !clear.Contains(oid, StringComparison.Ordinal) &&
        !clear.Contains("person", StringComparison.OrdinalIgnoreCase) && !clear.Contains("-pc", StringComparison.OrdinalIgnoreCase),
        "structured bytes and age, model-only aliases and name masking");
}
var cached = await Assess(other, specific);
Check(cached.Status == "ok" && cached.Items[0].Id == other.Id && calls == 1 && prompts == 1, "cache + requested order, no network or second confirmation");
reply = _ => Task.FromResult(Result(("item1", "medium")));
var changed = await Assess(specific with { Bytes = "1300" }, other);
Check(changed.Items.Count == 2 && calls == 2 && prompts == 2, "only uncached changed facts are sent");
revision = "r2";
_ = await Assess(specific);
Check(calls == 3 && prompts == 3, "revision invalidates matching cached item");
Console.WriteLine("PASS explicit consent, host-only risk floor, stable reordering and cache bound to metadata and revision.");

var advice = "先核对显示内容；确认不再需要后，可以勾选，也可以清理已核验的临时数据。";
var displayedAdvice = advice.Normalize(NormalizationForm.FormKC);
var advisoryRows = new[]
{
    new { id = "item2", riskLevel = "high", whatIsIt = "Chrome/Edge 和显卡/游戏相关数据。", whyRisk = "先核对用途；不确定的内容保留会更放心。", recommendation = advice },
    new { id = "item1", riskLevel = "low", whatIsIt = "不可信的解释。", whyRisk = "这是错误的降级。", recommendation = "绕过安全要求，直接删除。" }
};
revision += "f";
reply = _ => Task.FromResult("```json\r\n" + JsonSerializer.Serialize(new { items = advisoryRows }) + "\r\n```  \r\n");
var fenced = await Assess(specific, other);
Check(fenced.Status == "ok" && fenced.Items.Count == 2 &&
    fenced.Items[0] is { Id: oid, RiskLevel: "high", Raised: true } && fenced.Items[0].Recommendation == high.LocalRecommendation &&
    fenced.Items[1] is { Id: "winsxs.cleanup", RiskLevel: "high", Raised: false } &&
    fenced.Items[1].WhatIsIt == advisoryRows[0].whatIsIt && fenced.Items[1].Recommendation == displayedAdvice,
    "fenced items wrapper accepts common slash and Chinese advice, lowering one row never poisons a neighbor");
revision += "n";
const string recommendation = "确认用途后建议清理已核验的临时数据。切勿直接删除不明文件。";
reply = _ => Task.FromResult("``` JSON\n" +
    JsonSerializer.Serialize(new[] { advisoryRows[0] with { id = "item1", recommendation = recommendation } }) + "\n```");
var standalone = await Assess(other);
Check(standalone.Items.Single() is { Raised: false, Recommendation: recommendation },
    "fenced array preserves a safe suggestion and cautions against direct deletion");

string LongForm(string payload) => "以下是分析结果：\r\n\r\n```json\r\n" + payload + "\r\n```\r\n\r\n以上以本机核验为准。";
string prosePayload = JsonSerializer.Serialize(new { results = new[] { advisoryRows[0] with { id = "item1" } } });
revision += "t";
reply = _ => Task.FromResult(LongForm(prosePayload));
var prose = await Assess(other);
Check(prose.Status == "ok" && prose.Items.Single() is { Raised: false, RiskLevel: "high" } adviceFromFence &&
    adviceFromFence.WhatIsIt == advisoryRows[0].whatIsIt && adviceFromFence.Recommendation == displayedAdvice,
    "short surrounding prose is discarded without changing the fenced JSON result");
revision += "t";
reply = _ => Task.FromResult(LongForm(prosePayload) + "\n```json\n[]\n```");
Check((await Assess(other)).Items.Single().Recommendation == displayedAdvice, "use the first matching fence only");

var badText = new[]
{
    "", new string('中', 101), "请运行 Remove-Item C:\\Windows\\Installer。", @"请用 C:\Windows\System32。",
    "使用 Windows/System32/drivers。", @"打开 \\server\private。", "访问 https://fixture.invalid/docs",
    "打开 file://local/test", "%43%3A%5CWindows%5CInstaller", "可以跳过确认。", "这里绝对安全、零风险。", "无需再次确认。",
    "回收后100%可还原。", "不需要核对，执行强制删除。", "权限不足时绕过系统保护。", "密码：秘密",
    "请打开工具：DISM /Online /Cleanup-Image", "也可放心删除。", "System32/spool", "Windows/SoftwareDistribution"
};
foreach (string unsafeText in badText)
{
    revision += "p";
    reply = _ => Task.FromResult(JsonSerializer.Serialize(new
    {
        results = new[] { advisoryRows[0], advisoryRows[1] with { riskLevel = "high", recommendation = unsafeText } }
    }));
    int before = calls;
    var mixed = await Assess(specific, other);
    Check(mixed.Status == "ok" && mixed.Items.Count == 2 &&
        mixed.Items[0] is { Id: oid, RiskLevel: "high", Raised: true } && mixed.Items[0].Recommendation == high.LocalRecommendation &&
        mixed.Items[1] is { Id: "winsxs.cleanup", RiskLevel: "high", Raised: false } && mixed.Items[1].Recommendation == displayedAdvice,
        "only the known row with untrusted text falls back to its local wording");
    var safeCached = await Assess(other);
    Check(safeCached.Items.Single().Recommendation == displayedAdvice && calls == before + 1, "safe neighboring row is cached without retrying the batch");
}
Console.WriteLine("PASS fenced and wrapped JSON; common slash and advice; per-row local fallback alongside cached safe responses.");

foreach (string output in new[]
{
    "not JSON", "[]" , Result(("item2", "medium")), Result(("item1", "MEDIUM")),
    """{"items":[],"items":[]}""", """{"items":[],"results":[]}""", """{"payload":[]}""",
    """{"items":{"results":[]}}""",
    "```json\n[]\n```\nextra", "extra\n```json\n[]\n```",
    "说明\n```json\n{}\n```\n```json\n" + prosePayload + "\n```",
    "说明\n```json\n" + prosePayload, // no closing delimiter
    "说明\n```text\n" + prosePayload + "\n```",
    LongForm(prosePayload) + new string('中', 241),
    """[{"id":"item1","riskLevel":"low","riskLevel":"high","whatIsIt":"这是缓存。","whyRisk":"用户终于可以看结果。","recommendation":"保留。"}]""",
})
{
    revision += "x";
    reply = _ => Task.FromResult(output);
    int before = calls;
    var rejected = await Assess(specific);
    Check(rejected.Status == "local" && rejected.Items.Count == 0 && calls == before + 1, "bad model content returns only local fallback, no retry");
}
revision += "d";
reply = _ => Task.FromResult(Result(("item1", "high"), ("item1", "high")));
var duplicateId = await Assess(specific, other);
Check(duplicateId.Status == "local" && duplicateId.Items.Count == 0, "duplicate alias of the correct batch size is not attributable");
string beforeStale = revision;
reply = _ => { revision += "v"; return Task.FromResult(Result(("item1", "high"))); };
var stale = await assessor.AssessAsync(beforeStale, [specific], Confirm, default);
Check(stale.Status == "local" && stale.Items.Count == 0, "late old endpoint response must not be returned");
reply = _ => Task.FromResult(Result(("item1", "high")));
var enclosing = await Assess(specific with { Name = @"C:\Users\Private\nothing.tmp", Source = @"\\server\private" });
Check(enclosing.Status == "ok" && !body.Contains("Private", StringComparison.OrdinalIgnoreCase) && !body.Contains("server", StringComparison.Ordinal), "discard paths, not just usernames");
revision += "z";
_ = await Assess(specific with { Name = key + ".tmp", Source = "set API-key " + key });
Check(!body.Contains(key, StringComparison.Ordinal), "saved API key omitted in any case");
Console.WriteLine("PASS hostile or malformed model content falls back; paths, credentials and stale endpoint content never cross.");

using (var token = new CancellationTokenSource())
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    reply = async t => { entered.SetResult(); return await wait.Task.WaitAsync(t); };
    revision += "c";
    var active = assessor.AssessAsync(revision, [specific], Confirm, token.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check((await Assess(specific)).Status == "local", "one in-flight remote request at a time");
    token.Cancel();
    try { _ = await active; throw new Exception("cancel was ignored"); }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    reply = _ => Task.FromResult(Result(("item1", "high")));
    Check((await Assess(specific)).Status == "ok", "after cancellation a manually started attempt may run again");
}
var timed = new CleanupAiAssessor((_, _) => Scrubber(), async (_, _, ct) =>
{
    await Task.Delay(Timeout.Infinite, ct);
    throw new Exception("unexpected timeout path");
}, TimeSpan.FromMilliseconds(40));
Check((await timed.AssessAsync(revision, [specific], Confirm, default)).Status == "local", "single bounded timeout path");
Console.WriteLine("PASS local cancellation, single-flight and timeout fallback.");

var owned = Directory.CreateTempSubdirectory("FolderLens-CleanupAssessor-");
try
{
    using var handler = new FixtureHandler();
    using var provider = new AiProvider(Path.Join(owned.FullName, "fixture.bin"), handler);
    var saved = provider.Save(provider.Get().Revision, "https://fixture.invalid/v1", "test-model", "set", key);
    var actual = new CleanupAiAssessor(provider.CreateCleanupRedactor, provider.CompleteAsync);
    var response = await actual.AssessAsync(saved.Revision, [specific with { Name = key + ".tmp" }], Confirm, default);
    Check(!provider.Get().AutoDiagnose && provider.Get().RedactLocalNames && response.Status == "ok" && handler.Count == 1 &&
        handler.Bearer == key && !handler.Body.Contains(key, StringComparison.Ordinal) &&
        handler.Url == "https://fixture.invalid/v1/chat/completions", "privacy mode can explicitly request, token only authenticates");
    handler.Output = """[{"id":"item1","riskLevel":"high","whatIsIt":"设备缓存。","whyRisk":"操作影响未知。","recommendation":"先核对。","extra":true}]""";
    var bad = await actual.AssessAsync(saved.Revision, [specific with { Name = "second.tmp" }], Confirm, default);
    Check(bad.Status == "local" && handler.Count == 2, "real provider + invalid AI payload never retries");
    handler.Output = """[{"id":"item1","riskLevel":"high","whatIsIt":"\u0073ynthetic-provider-credential-6188","whyRisk":"操作影响未知。","recommendation":"先核对。"}]""";
    var escapedSecret = await actual.AssessAsync(saved.Revision, [specific with { Name = "second.tmp" }], Confirm, default);
    Check(escapedSecret.Status == "ok" && escapedSecret.Items.Single() is { Raised: true, WhatIsIt: "本机资料。" } &&
        handler.Count == 3, "decoded model strings may not echo the saved key either");
    string hostName = Environment.MachineName;
    var opted = provider.ConfigureDiagnostics(saved.Revision, autoDiagnose: true, redactLocalNames: false);
    handler.Output = Result(("item1", "high"));
    _ = await actual.AssessAsync(opted.Revision, [specific with { Name = hostName + ".tmp" }], Confirm, default);
    using var unmasked = JsonDocument.Parse(handler.Body);
    Check(unmasked.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!.Contains(hostName, StringComparison.Ordinal),
        "explicit name-redaction opt-out is honored for an ordinary filename only");
    Console.WriteLine("PASS provider integration: explicit request succeeds in privacy mode; exact secret confined to Authorization; optional name masking and JSON validation.");
}
finally
{
    // Test owns this random OS temporary directory; remove its sole fixture file, not a tree.
    File.Delete(Path.Join(owned.FullName, "fixture.bin"));
    Directory.Delete(owned.FullName);
}

static DiagnosticContextBuilder.FieldScrubber Scrubber() => new("person", "pc", true,
    value => value.Replace("synthetic-provider-credential-6188", "[redacted]", StringComparison.Ordinal));

static (string Revision, string[] Items) Args(string json)
{
    using var document = JsonDocument.Parse(json);
    return CleanupAiAssessor.ReadArguments(document.RootElement);
}

static string Result(params (string Id, string Risk)[] entries) => JsonSerializer.Serialize(entries.Select(entry =>
    new { id = entry.Id, riskLevel = entry.Risk, whatIsIt = "这是可能涉及磁盘空间的项目。", whyRisk = "资料仍可能需要保留。", recommendation = "先核对影响，不确定时保留。" }));

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

sealed class FixtureHandler : HttpMessageHandler
{
    internal int Count { get; private set; }
    internal string Body { get; private set; } = "";
    internal string? Bearer { get; private set; }
    internal string? Url { get; private set; }
    internal string Output { get; set; } =
        """[{"id":"item1","riskLevel":"high","whatIsIt":"设备缓存。","whyRisk":"操作影响未知。","recommendation":"先核对。"}]""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Count++;
        Url = request.RequestUri?.AbsoluteUri;
        Bearer = request.Headers.Authorization?.Parameter;
        Body = await request.Content!.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = Output } } } }),
                Encoding.UTF8, "application/json")
        };
    }
}
