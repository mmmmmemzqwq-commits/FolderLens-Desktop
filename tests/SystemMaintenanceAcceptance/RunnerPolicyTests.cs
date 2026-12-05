using System.Text;
using FolderLens;

internal static class RunnerPolicyTests
{
    internal static async Task RunAsync()
    {
        static void Check(bool condition, string reason)
        { if (!condition) throw new InvalidOperationException(reason); }

        (MaintenanceTool Tool, string Name, bool Elevated, string[] Arguments)[] allowed =
        [
            (MaintenanceTool.Dism, "dism.exe", true, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"]),
            (MaintenanceTool.Dism, "dism.exe", true, ["/Online", "/Cleanup-Image", "/StartComponentCleanup"]),
            (MaintenanceTool.Compact, "compact.exe", false, ["/CompactOS:query"]),
            (MaintenanceTool.Compact, "compact.exe", true, ["/CompactOS:always"]),
            (MaintenanceTool.Compact, "compact.exe", true, ["/CompactOS:never"]),
            (MaintenanceTool.PowerCfg, "powercfg.exe", true, ["/hibernate", "off"]),
            (MaintenanceTool.PowerCfg, "powercfg.exe", true, ["/h", "/type", "reduced"]),
            (MaintenanceTool.PowerCfg, "powercfg.exe", true, ["/hibernate", "on"]),
        ];
        foreach (var item in allowed)
        {
            var input = item.Arguments.ToArray();
            var info = SystemMaintenanceProcessRunner.TryCreateStartInfo(new(item.Tool, input, item.Elevated));
            const string system32 = @"C:\Windows\System32";
            Check(info is not null && info.FileName == Path.Join(system32, item.Name) &&
                info.WorkingDirectory == system32 && info.ArgumentList.SequenceEqual(item.Arguments) && info.Arguments == "",
                "fixed protected image and native argument list required");
            input[0] = "unexpected";
            Check(info!.ArgumentList.SequenceEqual(item.Arguments), "input mutation cannot change the built command");
            bool captures = !item.Elevated || item.Arguments.Contains("/AnalyzeComponentStore");
            if (!captures)
                Check(info.UseShellExecute && info.Verb == "runas" && !info.RedirectStandardOutput && !info.RedirectStandardError,
                    "write operations open the fixed Windows tool directly, without a capture wrapper");
            else
                Check(!info.UseShellExecute && info.Verb == "" && info.RedirectStandardOutput && info.RedirectStandardError &&
                    info.CreateNoWindow &&
                    info.Environment.Count == 2 && info.Environment["SystemRoot"] == @"C:\Windows" && info.Environment["windir"] == @"C:\Windows",
                    "read-only capture cannot inherit a user environment or use ShellExecute");
        }

        MaintenanceCommand[] refused =
        [
            new(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/StartComponentCleanup", "/ResetBase"], true),
            new(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore", @"/LogPath:C:\temp\dism.log"], true),
            new(MaintenanceTool.Dism, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"], false),
            new(MaintenanceTool.Compact, ["/CompactOS:always"], false),
            new(MaintenanceTool.Compact, ["/CompactOS:query"], true),
            new(MaintenanceTool.Compact, ["/CompactOS:query", @"/WinDir:D:\Windows"], false),
            new(MaintenanceTool.PowerCfg, ["/h", "/type", "full"], true),
            new((MaintenanceTool)int.MaxValue, [], true),
        ];
        Check(refused.All(command => SystemMaintenanceProcessRunner.TryCreateStartInfo(command) is null),
            "unknown, broadened, extra, and wrong-privilege commands must all be refused");

        Check(await SystemMaintenanceProcessRunner.ReadQueryOutputAsync(new StringReader("abcd"), new StringReader(""), 4) == "abcd",
            "a complete stdout report at its exact limit is supported");
        Check(await SystemMaintenanceProcessRunner.ReadQueryOutputAsync(new StringReader("abcde"), new StringReader(""), 4) is null,
            "stdout overflow invalidates the entire report");
        Check(await SystemMaintenanceProcessRunner.ReadQueryOutputAsync(new StringReader("abcd"), new StringReader("unexpected diagnostic"), 4) is null,
            "mixed or ambiguous stderr cannot confirm even otherwise valid stdout");
        // Labels from the installed Windows zh-CN CbsProvider resource.
        string dism = "备份和已禁用的功能 : 2.00 GB\n缓存和临时数据 : 3 MB\n推荐使用组件存储清理 : 是";
        var unicode = new UnicodeEncoding(false, true, true);
        byte[] utf16 = [.. unicode.GetPreamble(), .. unicode.GetBytes(dism)];
        Check(await SystemMaintenanceProcessRunner.ReadDismOutputAsync(new MemoryStream(utf16), new MemoryStream([]), Encoding.UTF8) == dism,
            "redirected DISM in UTF-16 with BOM works even under a different OEM page");
        var oem = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        Check(await SystemMaintenanceProcessRunner.ReadDismOutputAsync(new MemoryStream(unicode.GetBytes(dism)), new MemoryStream([]), oem) == dism &&
            await SystemMaintenanceProcessRunner.ReadDismOutputAsync(new MemoryStream(oem.GetBytes(dism)), new MemoryStream([]), oem) == dism,
            "wide output without BOM and Simplified Chinese OEM reports both survive redirection");
        Check(await SystemMaintenanceProcessRunner.ReadDismOutputAsync(new MemoryStream(new byte[16 * 1024 + 1]), new MemoryStream([]), Encoding.UTF8) is null,
            "report output limit is measured in raw bytes, not text characters");
        Check(await SystemMaintenanceProcessRunner.ReadDismOutputAsync(new MemoryStream(utf16), new MemoryStream([42]), Encoding.UTF8) is null,
            "stderr is drained, never included as clean DISM output");
        var frame = SystemMaintenanceDismHelper.Encode(new("exited", 0, dism));
        var forwarded = await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream(frame), default);
        Check(forwarded is { Status: "exited", ExitCode: 0 } &&
            SystemMaintenanceObservations.ParseDism(forwarded.Output) == new MaintenanceComponentAnalysis("2150629376", true),
            "authenticated helper stdout round-trips in a complete bounded receipt");
        Check(await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream([.. frame, 0]), default) is null &&
            await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream(frame[..^1]), default) is null,
            "truncated or trailing receipts cannot be parsed");
        var noisy = await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream(
            SystemMaintenanceDismHelper.Encode(new("exited", 3, dism))), default);
        Check(noisy is { Status: "exited", ExitCode: 3, Output: null }, "no report if DISM failed");
        var failed = await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream(
            SystemMaintenanceDismHelper.Encode(new("failed", null, dism))), default);
        Check(failed is { Status: "failed", ExitCode: null, Output: null }, "uncertain native launch cannot encode a clean report or success");
        var over = await SystemMaintenanceDismHelper.ReadAsync(new MemoryStream(
            SystemMaintenanceDismHelper.Encode(new("exited", 0, new string('甲', 5462)))), default);
        Check(over is { Status: "exited", ExitCode: 0, Output: null }, "also cap UTF-8 pipe report to 16 KiB");
        string mode = SystemMaintenanceDismHelper.Mode;
        string nonce = Guid.NewGuid().ToString("N");
        string[] launch = [mode, nonce, "500", "1000"];
        Check(SystemMaintenanceDismHelper.TryReadArguments(launch, out var id, out var pid, out var created) &&
            id.ToString("N") == nonce && pid == 500 && created == 1000, "bind helper to nonce, PID and process creation time");
        Check(!SystemMaintenanceDismHelper.TryReadArguments([.. launch, "/ResetBase"], out _, out _, out _) &&
            !SystemMaintenanceDismHelper.TryReadArguments([mode, nonce, "-500", "1000"], out _, out _, out _) &&
            !SystemMaintenanceDismHelper.TryReadArguments([mode, nonce, "500", "0"], out _, out _, out _) &&
            !SystemMaintenanceDismHelper.TryReadArguments([mode, nonce.ToUpperInvariant(), "500", "1000"], out _, out _, out _),
            "helper accepts no arbitrary tool or path, signed PIDs, or malformed binding");
        if (OperatingSystem.IsWindows())
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            string pipeName = SystemMaintenanceDismHelper.PipeName(Guid.NewGuid());
            using var server = DesktopEtwPipe.CreateServer(pipeName);
            using var client = DesktopEtwPipe.CreateClient(pipeName);
            await Task.WhenAll(server.WaitForConnectionAsync(limit.Token), client.ConnectAsync(limit.Token));
            Check(DesktopEtwPipe.IsPeer(server.SafePipeHandle, Environment.ProcessId, serverSide: true) &&
                DesktopEtwPipe.IsPeer(client.SafePipeHandle, Environment.ProcessId, serverSide: false) &&
                !DesktopEtwPipe.IsPeer(server.SafePipeHandle, int.MaxValue, serverSide: true),
                "both local pipe ends verify the OS-supplied peer PID");
            await client.WriteAsync(frame, limit.Token);
            client.Dispose();
            var onPipe = await SystemMaintenanceDismHelper.ReadAsync(server, limit.Token);
            Check(onPipe?.Output == dism, "local ACL pipe delivers complete stdout; no DISM or UAC is invoked by fixture");
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            // This test executable cannot be the pinned FolderLens desktop app.
            // Keep the authorizer denying dispatch even if a regression reaches it.
            int launches = 0, progress = 0;
            var portable = await SystemMaintenanceDismHelper.RunParentAsync(
                () => { launches++; return false; }, _ => progress++);
            Check(portable is { Status: "untrustedLocation", ExitCode: null, Output: null } &&
                launches == 0 && progress == 0, "preflight denial must explain the installation restriction and never attempt UAC");
        }
        Console.WriteLine("PASS fixed allowlist, no helper for mutations, byte-capped DISM stdout and bounded peer-verified receipt (no real DISM or UAC)");
    }
}
