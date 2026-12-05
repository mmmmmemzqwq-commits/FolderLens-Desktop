using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FolderLens;

internal static class DiagnosticSettingsAcceptance
{
    internal static async Task RunAsync(string path)
    {
        const string endpoint = "http://127.0.0.1:54251/v1";
        const string key = "synthetic-diagnostics-test-credential";
        using var handler = new NoNetwork();
        using var provider = new AiProvider(path, handler);
        var empty = provider.Get();
        Check(!empty.AutoDiagnose && empty.RedactLocalNames && !File.Exists(path), "fresh defaults without writing the store");
        Reject(() => provider.ConfigureDiagnostics(empty.Revision, true, true), "not_configured");

        string legacyRevision = Guid.NewGuid().ToString("N");
        WriteProtected(path, new { FormatVersion = 1, Revision = legacyRevision, BaseUrl = endpoint, Model = "fixture", Key = key });
        byte[] legacyBytes = File.ReadAllBytes(path);
        var legacy = provider.Get();
        Check(legacy.Configured && legacy.HasKey && legacy.Revision == legacyRevision && !legacy.AutoDiagnose && legacy.RedactLocalNames &&
            legacy.Protocol == "auto" &&
            legacyBytes.SequenceEqual(File.ReadAllBytes(path)), "unmodified encrypted v1 settings with safe defaults");

        var modal = new AiDiagnosticConsent();
        int prompts = 0, invalidations = 0;
        var enable = new AiDiagnosticSettingsChange(legacy.Revision, true, true);
        var declined = await Apply(enable, note =>
        {
            prompts++;
            Check(note.Contains(endpoint, StringComparison.Ordinal) && note.Contains("目录名", StringComparison.Ordinal) &&
                note.Contains("软件名", StringComparison.Ordinal) && note.Contains("启动项", StringComparison.Ordinal) &&
                note.Contains("进程", StringComparison.Ordinal) && note.Contains("不读取文件内容", StringComparison.Ordinal) &&
                !note.Contains(key, StringComparison.Ordinal), "native consent names the exact endpoint, risk and limits without exposing Key");
            return false;
        });
        Check(prompts == 1 && invalidations == 0 && declined == legacy && legacyBytes.SequenceEqual(File.ReadAllBytes(path)),
            "cancelling consent does not write, rotate the revision or invalidate history");

        var active = await Apply(enable, _ => { prompts++; return true; });
        Check(active is { AutoDiagnose: true, RedactLocalNames: true } && prompts == 2 && invalidations == 1 &&
            active.Revision != legacy.Revision, "explicit enable separately authorizes each revision");
        var unredact = new AiDiagnosticSettingsChange(active.Revision, true, false);
        bool rejectedDuplicate = false;
        var openNames = await Apply(unredact, note =>
        {
            prompts++;
            Check(note.Contains("真实目录路径", StringComparison.Ordinal), "unredaction explicitly announces the change in disclosure");
            using var source = new CancellationTokenSource();
            Task<AiSettingsInfo> duplicate = modal.ApplyAsync(provider, unredact,
                _ => throw new Exception("duplicate showed modal"), () => { }, () => { }, source.Token);
            try { duplicate.GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { rejectedDuplicate = true; }
            return true;
        });
        Check(rejectedDuplicate && openNames is { AutoDiagnose: true, RedactLocalNames: false } &&
            prompts == 3 && invalidations == 2, "one modal, no duplicate operations, unredaction needs independent confirmation");
        using (var reopen = new AiProvider(path, new NoNetwork()))
            Check(reopen.Get() == openNames, "new booleans and revision round trip through DPAPI");
        Reject(() => provider.ConfigureDiagnostics(openNames.Revision, false, false), "invalid_diagnostics");
        Reject(() => provider.ConfigureDiagnostics(active.Revision, false, true), "stale_revision");
        var model = provider.Save(openNames.Revision, endpoint + "/chat/completions/", "new model", "keep", null);
        var rotated = provider.Save(model.Revision, endpoint, "new model", "set", key + "-rotated");
        var removedKey = provider.Save(rotated.Revision, endpoint, "new model", "remove", null);
        Check(model.AutoDiagnose && !model.RedactLocalNames && rotated.AutoDiagnose && !rotated.RedactLocalNames &&
            removedKey.AutoDiagnose && !removedKey.RedactLocalNames && !removedKey.HasKey,
            "same normalized URL preserves both flags on every model/Key action");

        var noPrompt = await Apply(new(removedKey.Revision, true, true), _ => throw new Exception("redaction is not escalation"));
        var disabled = await Apply(new(noPrompt.Revision, false, true), _ => throw new Exception("disable is not escalation"));
        Check(noPrompt is { AutoDiagnose: true, RedactLocalNames: true } && disabled is { AutoDiagnose: false, RedactLocalNames: true } &&
            noPrompt.Revision != removedKey.Revision && disabled.Revision != noPrompt.Revision && invalidations == 4,
            "privacy-preserving transitions rotate without modal and invalidate old send authority");
        byte[] disabledBytes = File.ReadAllBytes(path);
        Check(await Apply(new(disabled.Revision, false, true), _ => throw new Exception("matching flags need no prompt")) == disabled &&
            invalidations == 4 && disabledBytes.SequenceEqual(File.ReadAllBytes(path)), "same flags are a no-op");

        int assertions = 0;
        await RejectAsync<OperationCanceledException>(() => Apply(new(disabled.Revision, true, true), _ => true,
            () => { if (++assertions == 2) throw new OperationCanceledException("fixture view invalidated"); }));
        Check(assertions == 2 && invalidations == 4 && provider.Get() == disabled, "post-modal generation/epoch invalidation cannot write");
        using (var cancellation = new CancellationTokenSource())
            await RejectAsync<OperationCanceledException>(() => Apply(new(disabled.Revision, true, true), _ =>
            { cancellation.Cancel(); return true; }, token: cancellation.Token));
        Check(invalidations == 4 && provider.Get() == disabled, "post-modal cancellation cannot write");
        AiSettingsInfo? concurrent = null;
        await RejectAsync<AiProviderException>(() => Apply(new(disabled.Revision, true, true), _ =>
        {
            using var separate = new AiProvider(path, new NoNetwork());
            concurrent = separate.Save(disabled.Revision, endpoint + "-other", "next", "remove", null);
            return true;
        }));
        Check(invalidations == 4 && concurrent == provider.Get() && !concurrent!.AutoDiagnose && concurrent.RedactLocalNames,
            "approval cannot cross a concurrent endpoint/revision change");
        var authorized = provider.ConfigureDiagnostics(concurrent!.Revision, true, false);
        var changed = provider.Save(authorized.Revision, endpoint, "new", "keep", null);
        var authorizedAgain = provider.ConfigureDiagnostics(changed.Revision, true, false);
        var cleared = provider.Clear(authorizedAgain.Revision);
        Check(authorized.AutoDiagnose && !authorized.RedactLocalNames && changed is { AutoDiagnose: false, RedactLocalNames: true } &&
            cleared is { AutoDiagnose: false, RedactLocalNames: true, BaseUrl: "", Model: "", HasKey: false },
            "changing address or removing configuration strips diagnostic authority");

        WriteProtected(path, new
        {
            FormatVersion = 1, Revision = Guid.NewGuid().ToString("N"), BaseUrl = endpoint, Model = "fixture", Key = key,
            AutoDiagnose = false, RedactLocalNames = false
        });
        Check(provider.Get() is { AutoDiagnose: false, RedactLocalNames: true, Configured: true },
            "stored contradiction stays private without removing a valid configuration");
        WriteProtected(path, new
        {
            FormatVersion = 1, Revision = Guid.NewGuid().ToString("N"), BaseUrl = endpoint, Model = "fixture", Key = key,
            AutoDiagnose = "true", RedactLocalNames = false
        });
        Check(provider.Get() is { AutoDiagnose: false, RedactLocalNames: true, Configured: false }, "malformed DPAPI payload fails closed");
        Check(handler.Calls == 0, "configuration and confirmation exclusively local, no AI requests");

        Contracts();
        Console.WriteLine("PASS: diagnostic DPAPI v1 defaults, same-endpoint preservation, endpoint/clear reset, exact schemas, duplicate/cancel/stale native consent and no network.");

        Task<AiSettingsInfo> Apply(AiDiagnosticSettingsChange change, Func<string, bool> confirm, Action? live = null, CancellationToken token = default) =>
            modal.ApplyAsync(provider, change, confirm, live ?? (() => { }), () => invalidations++, token);
    }

    private static void Contracts()
    {
        Check(AiDiagnosticConsent.AllowsPage("settings") && AiDiagnosticConsent.AllowsPage("optimizer") &&
            !AiDiagnosticConsent.AllowsPage("disk") && !AiDiagnosticConsent.AllowsPage("Settings"), "only exact settings and optimizer views");
        const string args = "{\"revision\":\"test\",\"autoDiagnose\":true,\"redactLocalNames\":true}";
        using (var parsed = JsonDocument.Parse(args))
            Check(AiDiagnosticConsent.ReadArguments(parsed.RootElement) == new AiDiagnosticSettingsChange("test", true, true), "exact bool request wire");
        var invalid = new[]
        {
            "null", "{}", "{\"revision\":\"\",\"autoDiagnose\":true,\"redactLocalNames\":true}",
            "{\"revision\":\"test\",\"autoDiagnose\":1,\"redactLocalNames\":true}",
            "{\"revision\":\"test\",\"autoDiagnose\":true,\"redactLocalNames\":\"true\"}",
            "{\"revision\":\"test\",\"autoDiagnose\":false,\"redactLocalNames\":false}",
            "{\"revision\":\"test\",\"autoDiagnose\":true,\"autoDiagnose\":true,\"redactLocalNames\":true}",
            args[..^1] + ",\"confirmed\":true}", args[..^1] + ",\"baseUrl\":\"https://other.invalid\"}"
        };
        foreach (var json in invalid)
        {
            using var parsed = JsonDocument.Parse(json);
            Reject(() => AiDiagnosticConsent.ReadArguments(parsed.RootElement));
        }
        string envelope = "{\"v\":1,\"id\":\"" + Guid.NewGuid().ToString("D") + "\",\"op\":\"ai.config.diagnostics\",\"args\":" + args + "}";
        using (var parsed = JsonDocument.Parse(envelope)) AiDiagnosticConsent.ValidateEnvelope(parsed.RootElement);
        foreach (var json in new[] { envelope.Replace("\"v\":1", "\"v\":1,\"v\":1"), envelope.Replace("\"v\":1", "\"v\":\"1\""), envelope[..^1] + ",\"extra\":true}" })
        {
            using var parsed = JsonDocument.Parse(json);
            Reject(() => AiDiagnosticConsent.ValidateEnvelope(parsed.RootElement));
        }
    }

    private static void WriteProtected(string path, object oldRecord)
    {
        var cleartext = JsonSerializer.SerializeToUtf8Bytes(oldRecord);
        try
        {
            var transform = typeof(AiProvider).GetMethod("TransformDpapi", BindingFlags.Static | BindingFlags.NonPublic)!;
            File.WriteAllBytes(path, (byte[])transform.Invoke(null, [cleartext, true])!);
        }
        finally { CryptographicOperations.ZeroMemory(cleartext); }
    }

    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); }

    private static void Reject(Action action, string? code = null)
    {
        try { action(); }
        catch (ArgumentException) when (code is null) { return; }
        catch (AiProviderException ex) when (ex.Code == code) { return; }
        throw new Exception("Expected configuration rejection: " + code);
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected configuration rejection: " + typeof(T).Name);
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; throw new Exception("diagnostic settings must not contact the provider"); }
    }
}
