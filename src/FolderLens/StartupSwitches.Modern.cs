using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace FolderLens;

internal static partial class StartupSwitches
{
    private static readonly ConcurrentDictionary<(StartupSourceKind Kind, string Name), byte> UnverifiedManagedChanges = new();
    private const string ManagedUnverified = "未能核实原登记或新状态；没有重试或回退。请刷新后检查。";
    private const string ManagedRestricted = "当前环境未核验为非受管 Windows 11 x64，第三方启动项只读。";
    private const string ManagedAwaitingVerification = "上次更改的结果未核验。本次运行不会再次提交；请在 Windows 系统工具中核对当前设置。";

    internal static bool IsManaged(StartupSourceKind source) => source is
        StartupSourceKind.ManagedService or StartupSourceKind.ManagedTask;

    internal static string? ManagedChangeBlock(StartupTarget target) =>
        IsManaged(target.Source) && UnverifiedManagedChanges.ContainsKey(ManagedKey(target)) ? ManagedAwaitingVerification : null;

    private static (StartupSourceKind, string) ManagedKey(StartupTarget target) =>
        (target.Source, target.RawName.ToUpperInvariant());

    internal static string? ManagedPolicy() => NativeWindows11() ? ManagedDeviceReason() : ManagedRestricted;

    internal static bool HasProtectedServiceRegistration(string serviceName, CancellationToken token)
    {
        if (!StartupCatalog.IsKnownManagedUtility(StartupSourceKind.ManagedService, serviceName)) return false;
        // CurrentControlSet is itself a registry alias. Resolve the trusted
        // numeric selector and then open the physical control set without links.
        using var selector = OpenOrdinaryKey(MachineHive, ["SYSTEM", "Select"], NativeView, 0x20001);
        if (selector is null) return false;
        using var selectKey = RegistryKey.FromHandle(selector, RegistryView.Registry64);
        if (!InstalledAppsMachineAcl.IsProtected(selectKey.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), 0x000D0006) ||
            selectKey.GetValueKind("Current") != RegistryValueKind.DWord || selectKey.GetValue("Current") is not int current ||
            current is < 1 or > 999) return false;
        string[] components = ["SYSTEM", "ControlSet" + current.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), "Services", serviceName];
        for (int i = 1; i <= components.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var handle = OpenOrdinaryKey(MachineHive, components[..i], NativeView, 0x20001 /* READ_CONTROL | QUERY_VALUE */);
            if (handle is null) return false;
            using (handle)
            using (var key = RegistryKey.FromHandle(handle, RegistryView.Registry64))
            {
                var security = key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
                int writes = 0x000D0000; // DELETE | WRITE_DAC | WRITE_OWNER
                if (i == components.Length) writes |= 0x0006; // change values or create settings
                if (!InstalledAppsMachineAcl.IsProtected(security, writes)) return false;
            }
        }
        return selectKey.GetValue("Current") is int verified && verified == current;
    }

    internal static ProcessStartInfo? ManagedStartInfo(StartupSourceKind kind, string rawName,
        StartupState desired, bool elevate)
    {
        if (!StartupCatalog.IsKnownManagedUtility(kind, rawName) || desired is not (StartupState.Enabled or StartupState.Disabled) ||
            kind == StartupSourceKind.ManagedService && !elevate)
            return null;
        const string system = @"C:\Windows\System32";
        var info = new ProcessStartInfo(Path.Join(system, kind == StartupSourceKind.ManagedService ? "sc.exe" : "schtasks.exe"))
        {
            WorkingDirectory = system, UseShellExecute = elevate, Verb = elevate ? "runas" : "",
            CreateNoWindow = !elevate
        };
        if (!elevate)
        {
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.Environment.Clear();
            info.Environment.Add("SystemRoot", @"C:\Windows");
            info.Environment.Add("windir", @"C:\Windows");
        }
        string[] args = kind == StartupSourceKind.ManagedService
            ? ["config", rawName, "start=", desired == StartupState.Enabled ? "auto" : "demand"]
            : ["/Change", "/TN", rawName, desired == StartupState.Enabled ? "/ENABLE" : "/DISABLE"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static bool IsDefiniteTaskAccessDenied(int exit, string? stdout, string? stderr)
    {
        if (exit == 5) return true;
        if (exit != 1 || stdout is null || stderr is null) return false;
        string outText = stdout.Trim(), errText = stderr.Trim();
        if (outText.Length > 0 && errText.Length > 0) return false;
        return (outText.Length > 0 ? outText : errText) is "ERROR: Access is denied." or "错误: 拒绝访问。";
    }

    private static async Task<string?> ReadBoundedManagedOutput(StreamReader reader)
    {
        const int limit = 4096;
        var result = new System.Text.StringBuilder();
        char[] buffer = new char[1024];
        bool overflow = false;
        try
        {
            for (int count; (count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0;)
            {
                if (!overflow && result.Length + count <= limit) result.Append(buffer, 0, count);
                else overflow = true; // Continue draining to avoid blocking a child process.
            }
            return overflow ? null : result.ToString();
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        { return null; }
    }

    private static StartupChangeResult ApplyManaged(StartupItem item, StartupState desired, CancellationToken token,
        ManagedServiceRestoreStore restores)
    {
        if (item.Target is not { } target || item.Modern?.ProgramPath is not { } image || !item.Switch.CanChange ||
            item.Switch.Snapshot is null || item.Switch.State is not (StartupState.Enabled or StartupState.Disabled) ||
            desired is not (StartupState.Enabled or StartupState.Disabled) || desired == item.Switch.State ||
            !StartupCatalog.IsKnownManagedUtility(target.Source, target.RawName) ||
            (target.Source == StartupSourceKind.ManagedService && desired == StartupState.Enabled && !restores.Matches(target)))
            return new(false, "没有可更改的已核验第三方入口。");

        try
        {
            using var gate = new Mutex(false, @"Global\FolderLens.ManagedStartupConfig.v1");
            if (!WaitForGate(gate, token)) return new(false, "其他窗口正在更改启动设置。");
            bool outstanding = false;
            try
            {
                if (ManagedChangeBlock(target) is { } blocked) return new(false, blocked);
                if (ManagedPolicy() is { } restricted) return new(false, restricted);
                if (Environment.GetEnvironmentVariable("__COMPAT_LAYER") is not null) return new(false, ManagedRestricted);
                using var binary = StartupCatalog.PinManagedImage(image, token, out _);
                if (binary is null || !BeforeStillMatches()) return new(false, StaleTarget);

                bool service = target.Source == StartupSourceKind.ManagedService;
                int? exit = Launch(service, ref outstanding);
                if (!service && exit == 5 && !DesktopEtwHelper.IsElevated())
                {
                    // Locale-dependent generic failures, cancelled or lost receipts
                    // never trigger a second submission.
                    outstanding = false; // The first invocation definitely could not make a change.
                    if (!BeforeStillMatches()) return new(false, StaleTarget);
                    exit = Launch(elevate: true, ref outstanding);
                }
                if (exit == 1223 && !outstanding) return new(false, "已取消 Windows 管理员授权；没有重试。");
                if (exit != 0) return new(false, outstanding ? ManagedAwaitingVerification : ManagedUnverified);

                var after = ReadLive(CancellationToken.None);
                if (after?.Target != target || after.Switch.State != desired ||
                    string.IsNullOrWhiteSpace(after.Switch.Snapshot) || after.Switch.Snapshot == item.Switch.Snapshot)
                    return new(false, ManagedAwaitingVerification);
                outstanding = false;
                if (service && !restores.TryRecordVerified(target, desired, after))
                    return new(false, "已读回 Windows 的新状态，但未能保存恢复记录；请在 Windows 服务管理中核对。");
                return new(true, "已读回 Windows 登记并核验所选状态。");
            }
            finally
            {
                if (outstanding) UnverifiedManagedChanges.TryAdd(ManagedKey(target), 0);
                gate.ReleaseMutex();
            }
        }
        catch (Exception error) when (IsAccessFailure(error) || error is InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException)
        { return new(false, ManagedChangeBlock(target) ?? ManagedUnverified); }

        StartupItem? ReadLive(CancellationToken stop) => target.Source == StartupSourceKind.ManagedService
            ? StartupCatalog.ReadManagedService(target.RawName, stop)
            : StartupCatalog.ReadManagedTask(target.RawName, stop);

        bool BeforeStillMatches()
        {
            token.ThrowIfCancellationRequested();
            if (target.Source == StartupSourceKind.ManagedService && desired == StartupState.Enabled && !restores.Matches(target))
                return false;
            var before = ReadLive(token);
            return before?.Target == target && before.Switch.CanChange && before.Switch.State == item.Switch.State &&
                before.Switch.Snapshot == item.Switch.Snapshot;
        }

        int? Launch(bool elevate, ref bool outstanding)
        {
            var command = ManagedStartInfo(target.Source, target.RawName, desired, elevate);
            if (command is null) return null;
            using var native = SystemMaintenanceProcessRunner.PinnedTool.TryOpen(command.FileName);
            if (native is null || !native.StillMatches() || !BeforeStillMatches()) return null;
            token.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.Start(command);
                if (process is null) return null;
                outstanding = true;
                Task<string?[]>? output = elevate ? null : Task.WhenAll(ReadBoundedManagedOutput(process.StandardOutput),
                    ReadBoundedManagedOutput(process.StandardError));
                // Don't kill an OS operation after dispatch or turn a UI timeout
                // into a claim that the requested write was cancelled.
                if (!process.WaitForExit(120_000)) return null;
                int exit = process.ExitCode;
                if (exit != 1 || output is null) return exit;
                try
                {
                    var text = output.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                    return IsDefiniteTaskAccessDenied(exit, text[0], text[1]) ? 5 : exit;
                }
                catch (TimeoutException) { return exit; }
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 1223 or 5 or 740)
            { return error.NativeErrorCode == 740 ? 5 : error.NativeErrorCode; }
        }
    }
}

// A user-profile history, not an execution grant. The catalogue and the writer
// each rebuild the service identity from live SCM, ACL, and signed image evidence.
internal sealed class ManagedServiceRestoreStore
{
    private const string FileName = "managed-service-restores.json";
    private const int MaximumEntries = 32;
    private readonly ProfileJson<History> file;
    private readonly string mutexName;

    private sealed record Receipt([property: JsonRequired] string Name, [property: JsonRequired] string Fingerprint);
    private sealed record History([property: JsonRequired] int Version, [property: JsonRequired] Receipt[] Entries);

    internal ManagedServiceRestoreStore(string anchor, string[] segments)
    {
        file = new(anchor, [.. segments], FileName);
        string normalizedPath = Path.GetFullPath(Path.Combine([anchor, .. segments, FileName]));
        mutexName = @"Global\FolderLens.ManagedServiceRestore." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath.ToUpperInvariant())));
    }

    internal IReadOnlyDictionary<string, string> Read() => ReadCore();

    private Dictionary<string, string> ReadCore()
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (file.Read() is not { Version: 1, Entries: { Length: <= MaximumEntries } saved }) return entries;
        foreach (var entry in saved)
        {
            if (entry is not { Name: not null, Fingerprint: not null } ||
                !IsTrackedIdentity(entry.Name, entry.Fingerprint) || !entries.TryAdd(entry.Name, entry.Fingerprint))
            {
                entries.Clear();
                break;
            }
        }
        return entries;
    }

    internal bool Matches(StartupTarget target) => Matches(Read(), target);

    internal static bool Matches(IReadOnlyDictionary<string, string>? entries, StartupTarget target) =>
        target.Source == StartupSourceKind.ManagedService && IsTrackedIdentity(target.RawName, target.Fingerprint) &&
        entries is not null && entries.TryGetValue(target.RawName, out string? recorded) && recorded == target.Fingerprint;

    internal bool TryRecordVerified(StartupTarget expected, StartupState desired, StartupItem? observed)
    {
        if (expected.Source != StartupSourceKind.ManagedService || !IsTrackedIdentity(expected.RawName, expected.Fingerprint) ||
            desired is not (StartupState.Disabled or StartupState.Enabled) || observed is null || observed.Target != expected ||
            !observed.Switch.CanChange || observed.Switch.State != desired ||
            observed.Switch.Snapshot != $"{expected.Fingerprint}:{(int)desired}")
            return false;

        try
        {
            using var gate = new Mutex(false, mutexName);
            bool acquired;
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return false;
            try
            {
                var entries = ReadCore();
                if (desired == StartupState.Disabled)
                    entries[expected.RawName] = expected.Fingerprint;
                else
                {
                    if (!Matches(entries, expected)) return false;
                    entries.Remove(expected.RawName);
                }
                return entries.Count <= MaximumEntries && file.TryWrite(new(1,
                    entries.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(entry => new Receipt(entry.Key, entry.Value)).ToArray()));
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException)
        { return false; }
    }

    private static bool IsTrackedIdentity(string name, string fingerprint) =>
        StartupCatalog.IsKnownManagedUtility(StartupSourceKind.ManagedService, name) &&
        fingerprint.Length == 64 && fingerprint.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');
}
