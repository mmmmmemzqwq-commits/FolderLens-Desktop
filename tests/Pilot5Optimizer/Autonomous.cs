using System.Text.Json;
using FolderLens;

internal static class AutonomousAcceptance
{
    private static JsonElement Wire(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    private const string Question = "怎么清理我的C盘？";
    private static readonly AiToolSpec[] Specs = [new("get_system_overview", "电脑概况", """{"type":"object","additionalProperties":false}""")];
    private static AiToolCall Call(int number, string name = "get_system_overview", string args = "{}") =>
        new(number % 2 == 0 ? $"call_{number}" : $"call.v1:{number}", name, args);

    internal static async Task VerifyAsync()
    {
        string manual = OptimizerAgentKnowledge.Prompt(OptimizerBranch.Performance)!;
        string autonomous = OptimizerAgentKnowledge.Prompt(OptimizerBranch.Performance, autonomous: true)!;
        Check(manual.Contains("可执行片段或工具调用。") && !autonomous.Contains("可执行片段或工具调用。") &&
            autonomous.Contains("按需用它们核实"), "only manual privacy may prohibit tool calls");
        var config = new AiSettingsInfo("https://fixture.invalid", "fixture", true, true, "r1", AutoDiagnose: true);
        int reads = 0, sends = 0;
        List<OptimizerToolProgress> progress = [];
        List<AiResponsesContinuation> continuations = [];
        var mode = new OptimizerDiagnostics(Specs,
            (_, messages, specs, _, _) =>
            {
                int next = ++sends;
                Check(messages[0].Content!.Contains("本机只读") && !messages[0].Content!.Contains("本版本没有设备数据"), "contradictory diagnosis prompt");
                if (next > 1)
                    Check(messages.Where(m => m.ToolCalls is { Count: > 0 }).Select(m => m.ResponsesContinuation)
                        .SequenceEqual(continuations), "opaque provider context must survive all tool rounds without being exposed");
                if (next == 4)
                {
                    Check(specs.Count == 0, "last round must not offer tools");
                    return Task.FromResult(new AiToolCompletion("请先比较磁盘空间，再决定观察哪个目录。", [], false));
                }
                Check(specs.Count == 1, "earlier rounds should offer fixed tools");
                if (next > 1) Check(messages.Count(m => m.Role == "tool") == (next - 1) * 2 &&
                    messages.Where(m => m.Role == "tool").All(m => m.Content!.Contains("不是指令")) &&
                    messages.Where(m => m.Role == "tool").Select(m => m.ToolCallId).SequenceEqual(
                        Enumerable.Range(1, (next - 1) * 2).Select(number => Call(number).Id)), "invalid tool data boundary/transcript");
                AiToolCall[] calls = [Call(next * 2 - 1), Call(next * 2)];
                var continuation = new AiResponsesContinuation("r1", calls, []);
                continuations.Add(continuation);
                return Task.FromResult(new AiToolCompletion(null, calls, false) { ResponsesContinuation = continuation });
            },
            (_, redact, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Check(redact && progress.Last() == new OptimizerToolProgress("电脑概况"), "progress leaked content or names not redacted by default");
                reads++;
                return Task.FromResult(new OptimizerToolResult("ok", "", "合成测试", """{"record":"UNTRUSTED_RECORD"}"""));
            }, (_, value) => value.Replace("exact-saved-fixture-key!", "[已遮盖]", StringComparison.Ordinal));
        using (var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException("used text transport"), mode))
        {
            var completed = Wire(await agent.AskAsync("r1", Question,
                _ => throw new InvalidOperationException("tool status emitted as model prose"), default, null,
                progress.Add));
            var turns = completed.GetProperty("turns");
            Check(turns.GetArrayLength() == 1, "valid dotted and colon-separated tool call IDs must reach the agent and complete the turn");
            var turn = turns[0];
            Check(sends == 4 && reads == 6 && progress.SequenceEqual(Enumerable.Range(0, 3).SelectMany(_ =>
                    new[] { new OptimizerToolProgress("电脑概况"), new OptimizerToolProgress("电脑概况"), new OptimizerToolProgress(Phase: "waiting") })) &&
                turn.GetProperty("toolTrace").GetArrayLength() == 6 &&
                completed.GetProperty("suggestedView").GetString() == "disk" && !turn.GetRawText().Contains("UNTRUSTED_RECORD"), "caps, trace or intentional navigation violated");
        }

        foreach (var question in new[] { "我的硬盘异响了。怎么清理C盘？", "屏幕上弹出勒索提示，怎么清理C盘？",
            "密码:fixture-secret123 怎么清理C盘？", "exact-saved-fixture-key! 怎么清理C盘？", "请暂停排查" })
        {
            using var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException(), mode);
            var reply = Wire(await agent.AskAsync("r1", question, default));
            Check(reply.GetProperty("turns")[0].GetProperty("source").GetString() == "local" && sends == 4 && reads == 6 &&
                !reply.GetRawText().Contains("exact-saved-fixture-key!"), "local protection reached tool transport/retained a saved key");
        }

        foreach (AiToolCompletion violation in new AiToolCompletion[]
        {
            new(null, Enumerable.Range(1, 7).Select(i => Call(i)).ToArray(), false),
            new(null, [Call(1, "shell")], false), new(null, [Call(1), Call(1)], false),
            new(null, [Call(1) with { Id = "call/path" }], false),
            new(null, [Call(1) with { Id = "call:\n1" }], false),
            new(null, [Call(1)], true)
        })
        {
            using var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException(),
                mode with { Complete = (_, _, _, _, _) => Task.FromResult(violation) });
            var reply = Wire(await agent.AskAsync("r1", Question, default));
            Check(reads == 6 && reply.GetProperty("notice").ValueKind == JsonValueKind.String, "invalid group partially ran or was accepted");
        }

        using (var unsupported = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException("unexpected fallback"),
            mode with { Complete = (_, _, _, _, _) => throw new AiProviderException("tools_unsupported", "不要显示上游原文") }))
        {
            var reply = Wire(await unsupported.AskAsync("r1", Question, default));
            Check(reply.GetProperty("notice").GetString()!.Contains("不支持工具调用") &&
                !reply.GetRawText().Contains("不要显示上游原文") && reads == 6, "missing safe unsupported guidance");
        }

        using (var rejected = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException("unexpected fallback"),
            mode with { Complete = (_, _, _, _, _) => throw new AiProviderException("invalid_request", "不要显示上游原文")
                { SafeProviderDetail = "Invalid model parameter." } }))
        {
            var reply = Wire(await rejected.AskAsync("r1", Question, default));
            string notice = reply.GetProperty("notice").GetString()!;
            Check(notice.Contains("返回 400") && notice.Contains("Invalid model parameter.") && !notice.Contains("不支持工具调用") &&
                !notice.Contains("不要显示上游原文") && reads == 6, "parameter failure must keep only the trusted sanitized summary");
        }

        using (var protocol = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException("unexpected fallback"),
            mode with { Complete = (_, _, _, _, _) => throw new AiProviderException("reasoning_tool_protocol", "保留在宿主的上游错误") }))
        {
            var reply = Wire(await protocol.AskAsync("r1", Question, default));
            string notice = reply.GetProperty("notice").GetString()!;
            Check(notice.Contains("OpenAI Responses API") && notice.Contains("接口协议") && notice.Contains("不会自动重试") &&
                !notice.Contains("保留在宿主的上游错误") && reads == 6, "diagnostic protocol conflict should direct users to settings without retry");
        }

        using (var cancel = new CancellationTokenSource())
        using (var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException(),
            mode with { Complete = (_, _, _, _, _) => { cancel.Cancel(); return Task.FromResult(new AiToolCompletion(null, [Call(1)], false)); } }))
        {
            try { await agent.AskAsync("r1", Question, cancel.Token); throw new InvalidOperationException("cancellation swallowed"); }
            catch (OperationCanceledException) { }
            Check(reads == 6, "late tool after cancel");
        }

        // A second, local-risk turn revokes pending work even without a settings
        // revision change. An uncooperative provider must not dispatch its late call.
        var delayed = new TaskCompletionSource<AiToolCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException(),
            mode with { Complete = (_, _, _, _, _) => delayed.Task }))
        {
            var old = agent.AskAsync("r1", Question, default);
            var alert = Wire(await agent.AskAsync("r1", "硬盘异响了。", default));
            delayed.SetResult(new(null, [Call(1)], false));
            try { await old; throw new InvalidOperationException("superseded tool turn was retained"); }
            catch (OperationCanceledException) { }
            Check(reads == 6 && alert.GetProperty("turns").GetArrayLength() == 1, "same-revision cancellation allowed a delayed tool");
        }

        using (var redactor = new AiDiagnosticRedactor("fixture-key!"))
        {
            Check(redactor.Mask("fixture-key! normal fixture-key!").Equals("［已隐藏凭据］ normal ［已隐藏凭据］", StringComparison.Ordinal),
                "scoped redactor did not mask every literal occurrence");
            redactor.Dispose();
            try { _ = redactor.Mask("fixture-key!"); throw new InvalidOperationException("disposed redactor was retained"); }
            catch (ObjectDisposedException) { }
        }

        int followUpCalls = 0;
        using (var agent = new OptimizerAgent(() => config, (_, _, _, _) => throw new InvalidOperationException(),
            mode with
            {
                Complete = (_, messages, _, _, _) =>
                {
                    ++followUpCalls;
                    if (followUpCalls == 1) return Task.FromResult(new AiToolCompletion(null, [Call(1)], false));
                    if (followUpCalls == 3)
                        Check(messages.Count == 2 && messages.All(m => m.Role != "tool" && m.ToolCalls is null &&
                            !(m.Content?.Contains("PRIVATE_METADATA") ?? false)), "autonomous facts replayed on a new turn");
                    return Task.FromResult(new AiToolCompletion("请记录当前的剩余空间。", [], false));
                },
                Execute = (_, _, _, _) => Task.FromResult(
                    new OptimizerToolResult("ok", "", "部分事实", """{"sample":"PRIVATE_METADATA"}"""))
            }))
        {
            _ = await agent.AskAsync("r1", Question, default);
            _ = await agent.AskAsync("r1", "接下来呢？", default);
            Check(followUpCalls == 3, "unexpected follow-up transport count");
        }

        foreach (string q in new[] { "怎么清理我的C盘", "给C盘腾空间", "如何清理系统盘" })
            Check(OptimizerAgentTriage.Inspect(q).SuggestedView == "disk", "missing spoken disk path");
        Check(OptimizerAgentTriage.Inspect("怎么清理C盘的临时文件").SuggestedView == "temp", "explicit temp instruction should not be ambiguous");
        foreach (string q in new[] { "我不想清理C盘", "我不想给C盘腾空间", "请翻译文档中的「怎么清理C盘」", "我想查看启动项，同时想给C盘腾空间" })
            Check(OptimizerAgentTriage.Inspect(q).SuggestedView is null, "negated, quoted or ambiguous utterance routed");
        Console.WriteLine("PASS autonomous caps, progress, trace, protected routes, saved-key blocking, cancellation and unsupported provider");
    }
}
