using System.Reflection;
using System.Text.Json;
using FolderLens;

if (args is ["--check-fixture-restore", var identifier, var fingerprint] && Guid.TryParseExact(identifier, "N", out _))
{
    // Read the synthetic profile from a new process, not the test writer's memory.
    return new ManagedServiceRestoreStore(Path.Combine(AppContext.BaseDirectory, "startup-restore-fixture-" + identifier),
        ["isolated-profile"]).Matches(new(StartupSourceKind.ManagedService, "AdobeARMservice", fingerprint)) ? 0 : 3;
}

const string windows = @"C:\Windows";
const string client = @"C:\Program Files\Vendor\Startup Client.exe";
var verified = new StartupExecutableProbe(new("Vendor Client", "Vendor GmbH"), "Vendor GmbH", "Client.exe", "Client");
int probes = 0;
StartupExecutableProbe? Inspect(string path) { probes++; return path == client ? verified : null; }
static StartupExecutableProbe? Unexpected(string _) => throw new Exception("Nonordinary or hosted paths must never reach the file inspector.");

var boot = StartupCatalog.DescribeScheduledStartup(new(@"\Vendor\Startup", "Startup", true, true, false, client),
    Inspect, windows)!;
Check(boot.Target is null && boot.Switch is { State: StartupState.Enabled, CanChange: false, Snapshot: null } &&
    boot.Modern is { Kind: StartupModernKind.ScheduledTask, Location: @"\Vendor\Startup",
        SettingsTarget: StartupSettingsTarget.TaskScheduler } &&
    boot.Modern.ProgramPath == client && boot.Modern.Triggers.SequenceEqual(["开机", "登录（触发器关闭）"]) &&
    boot.Attribution is { Source: StartupAttributionSource.SignedImage, Publisher: "Vendor GmbH" } &&
    probes == 1, "literal scheduled program, task/trigger status and offline attribution");
Check(StartupCatalog.DescribeScheduledStartup(new(@"\Microsoft\Windows\Example\Builtin", "Hidden", true, true, null, client),
    Unexpected, windows) is null, "built-in Windows task namespace");
Check(StartupCatalog.DescribeScheduledStartup(new(@"\microsoft\Office\Builtin", "Office", true, true, null, client),
    Unexpected, windows) is null && StartupCatalog.IsWindowsTaskPath(@"\Microsoft") &&
    !StartupCatalog.IsWindowsTaskPath(@"\MicrosoftLike\Office\Vendor"), "all Microsoft task folders, not only Windows, remain protected");
Check(StartupCatalog.DescribeScheduledStartup(new(@"\Vendor\TimerOnly", "Timer", true, null, null, client),
    Unexpected, windows) is null, "not a boot or logon trigger");
var disabled = StartupCatalog.DescribeScheduledStartup(new(@"\Vendor\DisabledTrigger", "Disabled", true, null, false,
    @"\\untrusted.test\share\launch.exe"), Unexpected, windows)!;
Check(disabled.Switch.State == StartupState.Disabled && disabled.Modern!.ProgramPath is null,
    "disabled startup trigger or UNC program was treated as enabled/inspectable");
var hosted = StartupCatalog.DescribeScheduledStartup(new(@"\Vendor\Hosted", "Hosted", null, null, true,
    @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"), Unexpected, windows)!;
Check(hosted.Switch.State == StartupState.Unknown && hosted.Modern?.ProgramPath?.StartsWith(@"C:\Windows\") == true &&
    hosted.Attribution.Source == StartupAttributionSource.Unresolved, "host image must not identify configured script");

var thirdParty = StartupCatalog.DescribeStartupService(new("VendorService", "Vendor Service", 2, true, $"\"{client}\" --secret", false),
    Inspect, windows)!;
Check(thirdParty.Target is null && thirdParty.Switch is { State: StartupState.Enabled, CanChange: false, Snapshot: null } &&
    thirdParty.Modern is { Kind: StartupModernKind.Service, Location: "VendorService", SettingsTarget: StartupSettingsTarget.Services } &&
    thirdParty.Modern.ProgramPath == client && thirdParty.Modern.Triggers.SequenceEqual(["自动（延迟）"]) &&
    thirdParty.Attribution.Publisher == "Vendor GmbH" && !thirdParty.Evidence.Contains("--secret", StringComparison.Ordinal),
    "read-only local Services row, delayed state, no arguments");
Check(StartupCatalog.DescribeStartupService(new("Demand", "Demand", 3, null, client, false), Unexpected, windows) is null &&
    StartupCatalog.DescribeStartupService(new("Hosted", "Hosted", 2, false, client, true), Unexpected, windows) is null,
    "demand or shared-host services cannot be identified from the host binary");
var core = new StartupExecutableProbe(new("Microsoft® Windows® Operating System", "Microsoft Corporation"), "Microsoft Corporation");
Check(StartupCatalog.DescribeStartupService(new("System", "System", 2, false, @"\SystemRoot\System32\core.exe", false),
    _ => core, windows) is null, "offline verified Windows core is excluded");
var unverifiedCore = StartupCatalog.DescribeStartupService(new("Unverified", "Unverified", 2, null, @"C:\Windows\System32\maybe.exe", false),
    _ => core with { VerifiedPublisher = null }, windows)!;
Check(unverifiedCore.Attribution.Source != StartupAttributionSource.SignedImage && unverifiedCore.Attribution.Publisher is null &&
    unverifiedCore.Modern!.Triggers.Single().Contains("未核验", StringComparison.Ordinal),
    "a claimed Windows program or unknown delay state was taken as verified");
var unsafeService = StartupCatalog.DescribeStartupService(new("BadPath", "Read only unknown", 2, false, @"\\host\share\binary.exe", false),
    Unexpected, windows)!;
Check(unsafeService.Modern?.ProgramPath is null && unsafeService.Attribution.Publisher is null,
    "non-local SCM command escapes verification lane");

var package = StartupCatalog.DescribeMsixStartup("Example.Family", "Example App", "TaskID", "Example task",
    "CN=Example", @"C:\Program Files\WindowsApps\Example\launch.exe", manifestEnabled: true);
Check(package.Target is null && package.Switch is { State: StartupState.Unknown, CanChange: false, Snapshot: null } &&
    package.Attribution.Source == StartupAttributionSource.PackageRegistration && package.Modern is
    { Kind: StartupModernKind.MsixStartupTask, Location: "Example.Family · TaskID",
        SettingsTarget: StartupSettingsTarget.WindowsStartup } &&
    package.Evidence.Contains("声明默认启用", StringComparison.Ordinal),
    "MSIX default declaration cannot be reported as an effective state or create mutation authority");
Console.WriteLine("PASS: task trigger and safe path/attribution projections, service automatic/delayed/core/shared boundaries, and MSIX unknown effective state.");

const string adobe = @"C:\Program Files\Adobe\ARM\AdobeARM.exe";
const string armsvc = @"C:\Program Files\Adobe\ARM\armsvc.exe";
const string taskName = @"\Adobe Acrobat Update Task";
const string serviceName = "AdobeARMservice";
var adobeImage = new StartupExecutableProbe(new("Adobe Updater", "Adobe Inc."), "Adobe Inc.");
StartupExecutableProbe? ReadAdobe(string path) => path is adobe or armsvc ? adobeImage : null;
static string ImageWitness(string _) => "ordinary protected image identity";
var utilityService = new StartupServiceObservation(serviceName, "Adobe Update Service", 2, false, $"\"{armsvc}\"", false, "machine SCM ACL");
var utilityTask = new ScheduledStartupObservation(taskName, "Adobe Task", true, false, true, adobe,
    ManagementWitness: "protected least-privilege task definition");
var serviceOn = StartupCatalog.DescribeStartupService(utilityService, ReadAdobe, windows, ImageWitness)!;
var serviceOff = StartupCatalog.DescribeStartupService(utilityService with { StartType = 3 }, ReadAdobe, windows, ImageWitness)!;
var taskOn = StartupCatalog.DescribeScheduledStartup(utilityTask, ReadAdobe, windows, ImageWitness)!;
var taskOff = StartupCatalog.DescribeScheduledStartup(utilityTask with { Enabled = false }, ReadAdobe, windows, ImageWitness)!;
var withOtherTriggers = StartupCatalog.DescribeScheduledStartup(utilityTask with { OtherTriggers = true }, ReadAdobe, windows, ImageWitness)!;
Check(!withOtherTriggers.Switch.CanChange && withOtherTriggers.Target is null &&
    withOtherTriggers.Modern!.Triggers.Contains("其他计划"), "a scheduled task with other triggers is labeled without adding an action");
Check(serviceOn.Target is { Source: StartupSourceKind.ManagedService } && serviceOn.Target == serviceOff.Target &&
    serviceOn.Switch.CanChange && serviceOff.Switch is { State: StartupState.Disabled, CanChange: true } &&
    serviceOff.Modern!.Triggers.SequenceEqual(["手动"]) && serviceOn.Switch.Snapshot != serviceOff.Switch.Snapshot,
    "an independently verified utility service can change start type without altering its identity");
await CheckRestoreStore(serviceOn, serviceOff);
Check(taskOn.Target is { Source: StartupSourceKind.ManagedTask } && taskOn.Target == taskOff.Target &&
    taskOn.Switch.CanChange && taskOff.Switch is { State: StartupState.Disabled, CanChange: true } &&
    taskOn.Switch.Snapshot != taskOff.Switch.Snapshot, "a verified safe task enables/disables the same registration");
Check(StartupCatalog.DescribeStartupService(utilityService with { ManagementWitness = null }, ReadAdobe, windows, ImageWitness)!.Target is null &&
    StartupCatalog.DescribeStartupService(utilityService with { Delayed = true }, ReadAdobe, windows, ImageWitness)!.Target is null &&
    StartupCatalog.DescribeStartupService(utilityService with { Name = "WinDefend" }, ReadAdobe, windows, ImageWitness)!.Target is null &&
    StartupCatalog.DescribeStartupService(utilityService with { Name = "codex-windows-sandbox-service" }, ReadAdobe, windows, ImageWitness)!.Target is null &&
    StartupCatalog.DescribeStartupService(utilityService with { Command = @"C:\Windows\armsvc.exe" }, _ => adobeImage, windows, ImageWitness)!.Target is null,
    "unknown ACL, delayed startup, protected service and OS images remain locked");
foreach (var protectedName in new[] { "WinDefend", "RpcSs", "WdNisSvc", "TrustedInstaller", "BrokerInfrastructure", "codex-windows-sandbox-service" })
    Check(!StartupCatalog.SafeManagedName(StartupSourceKind.ManagedService, protectedName) &&
        StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedService, protectedName, StartupState.Disabled, true) is null,
        "a protected service cannot be sent to the writer");
Check(StartupCatalog.DescribeStartupService(utilityService, _ => adobeImage with { VerifiedPublisher = "Microsoft Corporation" },
    windows, ImageWitness)!.Target is null, "Microsoft-published programs outside Windows are not third-party controls");
Check(StartupCatalog.DescribeScheduledStartup(utilityTask with { OtherActions = true }, ReadAdobe, windows, ImageWitness)!.Target is null &&
    StartupCatalog.DescribeScheduledStartup(utilityTask with { Path = @"\Microsoft\Windows\Adobe Acrobat Update Task" }, ReadAdobe, windows, ImageWitness) is null &&
    StartupCatalog.DescribeScheduledStartup(utilityTask with { ManagementWitness = null }, ReadAdobe, windows, ImageWitness)!.Target is null,
    "mixed/unknown task or Windows system task cannot be managed");

var config = StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedService, serviceName, StartupState.Disabled, elevate: true)!;
Check(config.FileName == @"C:\Windows\System32\sc.exe" && config.UseShellExecute && config.Verb == "runas" &&
    config.Arguments == "" && config.ArgumentList.SequenceEqual(["config", serviceName, "start=", "demand"]),
    "fixed sc.exe flags, no shell string or extra actions");
Check(StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedService, serviceName, StartupState.Enabled, elevate: true)!
    .ArgumentList.SequenceEqual(["config", serviceName, "start=", "auto"]), "service restoration only changes start type");
var change = StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedTask, taskName, StartupState.Enabled, elevate: false)!;
Check(change.FileName == @"C:\Windows\System32\schtasks.exe" && !change.UseShellExecute && string.IsNullOrEmpty(change.Verb) &&
    change.Arguments == "" && change.ArgumentList.SequenceEqual(["/Change", "/TN", taskName, "/ENABLE"]),
    "fixed schtasks and literal single path argument");
Check(StartupSwitches.IsDefiniteTaskAccessDenied(5, null, null) &&
    StartupSwitches.IsDefiniteTaskAccessDenied(1, "", "ERROR: Access is denied.\r\n") &&
    StartupSwitches.IsDefiniteTaskAccessDenied(1, "错误: 拒绝访问。", "") &&
    !StartupSwitches.IsDefiniteTaskAccessDenied(1, "", "ERROR: File not found.") &&
    !StartupSwitches.IsDefiniteTaskAccessDenied(1, "different output\n", "ERROR: Access is denied.") &&
    !StartupSwitches.IsDefiniteTaskAccessDenied(1, "", null),
    "only exact, bounded access-denial receipts authorize a fresh UAC attempt");
foreach (var bad in new[] { "/TN", "Vendor\" & whoami", @"\Microsoft\Windows\Task", @"\Vendor\..\Startup",
    @"\\host\Vendor", @"\Adobe Acrobat Update Task /RU", "Vendor\nTask" })
    Check(StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedTask, bad, StartupState.Enabled, true) is null &&
        StartupSwitches.ManagedStartInfo(StartupSourceKind.ManagedService, bad, StartupState.Enabled, true) is null,
        "injection/redirected namespace cannot build process start info");
foreach (var tool in new[] { "services.msc", "taskschd.msc" })
{
    var launch = WindowsTools.StartupToolStartInfo(tool);
    Check(launch.UseShellExecute && launch.FileName == Path.Join(Environment.SystemDirectory, "mmc.exe") &&
        launch.ArgumentList.SequenceEqual([Path.Join(Environment.SystemDirectory, tool)]),
        "fixed MMC host and snap-in use shell manifest elevation handling");
}
try { WindowsTools.StartupToolStartInfo(@"C:\Other.msc"); throw new Exception("arbitrary tool accepted"); }
catch (ArgumentException) { }

foreach (var (on, off, expectedTool) in new[] { (serviceOn, serviceOff, "services.msc"), (taskOn, taskOff, "taskschd.msc") })
{
    var beforeRow = on;
    int writes = 0, tools = 0;
    using var session = new DesktopStartupSession(_ => new([beforeRow], []),
    (item, desired, _) =>
    {
        Check(item.Target == on.Target && desired == StartupState.Disabled, "writer pins exact intended native state");
        ++writes;
        beforeRow = off;
        return new(true, "fixture only");
    }, path =>
    {
        Check(path == expectedTool, "ordinary settings cannot dispatch an arbitrary executable");
        ++tools;
    });
    var inv = await Execute("startup.list", new { });
    var id = inv.GetProperty("rows")[0].GetProperty("id").GetString()!;
    Check((await Execute("startup.select", new { id })).GetProperty("selected").GetBoolean(), "selection");
    Check((await Execute("startup.settings", new { id })).GetProperty("opened").GetBoolean() && tools == 1,
        "modern tools remain available even when the row is actionable");
    var approved = await Execute("startup.prepare", new { id });
    var grant = approved.GetProperty("confirmation").GetProperty("token").GetString()!;
    Check(writes == 0, "preparation has no write");
    var changed = await Execute("startup.submit", new { id, token = grant });
    Check(changed.GetProperty("state").GetString() == "verified" && writes == 1, "confirmation and native readback required");
    Check((await Execute("startup.submit", new { id, token = grant })).GetProperty("state").GetString() == "stale" && writes == 1,
        "confirmation is consumed");
    async Task<JsonElement> Execute(string op, object args) => JsonSerializer.SerializeToElement(
        await session.ExecuteAsync(op, JsonSerializer.SerializeToElement(args), CancellationToken.None), new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
Console.WriteLine("PASS: eligible vendor identities, locked system/security rows, fixed native argv, and confirmed service/task read-back via inert writers.");

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var start = System.Diagnostics.Stopwatch.StartNew();
var observed = StartupCatalog.Read(deadline.Token);
var modern = observed.Items.Where(x => x.Modern is not null).ToArray();
Check(modern.All(x => !x.Switch.CanChange ||
    x.Target is { } target && StartupCatalog.IsKnownManagedUtility(target.Source, target.RawName) &&
    x.Modern?.ProgramPath is not null && x.Attribution.Source == StartupAttributionSource.SignedImage),
    "live modern rows require independently verified vendor utility identity");
Check(modern.Where(x => x.Modern!.Kind == StartupModernKind.ScheduledTask)
    .All(x => !StartupCatalog.IsWindowsTaskPath(x.Modern!.Location)), "built-in scheduler namespace leaked into report");
Check(modern.Where(x => x.Modern!.Kind == StartupModernKind.MsixStartupTask)
    .All(x => x.Switch.State == StartupState.Unknown), "MSIX declarations claimed live state");
Check(modern.GroupBy(x => x.Modern!.Kind).All(group => group.Count() <= 512), "live sources exceeded caps");
Console.WriteLine(FormattableString.Invariant($"PASS: real read-only inventory in {start.Elapsed.TotalMilliseconds:F1} ms; task={modern.Count(x => x.Modern?.Kind == StartupModernKind.ScheduledTask)}, service={modern.Count(x => x.Modern?.Kind == StartupModernKind.Service)}, MSIX={modern.Count(x => x.Modern?.Kind == StartupModernKind.MsixStartupTask)}, notes={observed.Notes.Count}. No task, service, or registry mutation."));
return 0;

static void Check(bool valid, string description) { if (!valid) throw new Exception(description); }

static async Task CheckRestoreStore(StartupItem on, StartupItem off)
{
    string prefix = Path.GetFullPath(AppContext.BaseDirectory);
    string identifier = Guid.NewGuid().ToString("N");
    string folder = "startup-restore-fixture-" + identifier;
    string root = Path.Combine(prefix, folder);
    Directory.CreateDirectory(root);
    try
    {
        const string profile = "isolated-profile";
        var current = new ManagedServiceRestoreStore(root, [profile]);
        var exact = on.Target!;
        Check(!current.Matches(exact) && !current.TryRecordVerified(exact, StartupState.Disabled, on),
            "no record before confirmed Windows readback");
        Check(!current.TryRecordVerified(exact, StartupState.Disabled,
            off with { Target = exact with { Fingerprint = new string('A', 64) } }),
            "a different service fingerprint is not a confirmed change");
        Check(current.TryRecordVerified(exact, StartupState.Disabled, off), "record confirmed manual transition");
        var restarted = new ManagedServiceRestoreStore(root, [profile]);
        Check(restarted.Matches(exact) && !new ManagedServiceRestoreStore(root, ["other-profile"]).Matches(exact) &&
            !restarted.Matches(exact with { Fingerprint = new string('0', 64) }),
            "reopen in same profile, require exact current service identity, and isolate profiles");
        Check(await InspectFromFreshProcess(exact.Fingerprint) == 0, "a fresh process reads the same durable receipt");
        Check(!restarted.TryRecordVerified(exact, StartupState.Enabled, off) && restarted.Matches(exact),
            "unverified restoration does not discard the recovery record");

        var second = exact with { RawName = "MozillaMaintenance", Fingerprint = new string('C', 64) };
        var secondOff = off with { Target = second, Switch = off.Switch with { Snapshot = second.Fingerprint + ":2" } };
        var concurrent = await Task.WhenAll(Task.Run(() => restarted.TryRecordVerified(second, StartupState.Disabled, secondOff)),
            Task.Run(() => current.TryRecordVerified(exact, StartupState.Disabled, off)));
        Check(concurrent.All(result => result) && restarted.Matches(exact) && restarted.Matches(second),
            "serialized writers retain changes to different entries");

        var forbidden = exact with { RawName = "codex-windows-sandbox-service" };
        Check(!restarted.TryRecordVerified(forbidden, StartupState.Disabled, off with { Target = forbidden }),
            "persistent data cannot authorize a protected service");
        Check(restarted.TryRecordVerified(exact, StartupState.Enabled, on) && !current.Matches(exact) && current.Matches(second),
            "confirmed restoration removes only its matching durable record");
        Check(await InspectFromFreshProcess(exact.Fingerprint) == 3, "a fresh process cannot restore a consumed history entry");

        string path = Path.Combine(root, profile, "managed-service-restores.json");
        string valid = File.ReadAllText(path);
        Check(valid.Contains(second.RawName, StringComparison.Ordinal) && !valid.Contains(exact.RawName, StringComparison.Ordinal) &&
            !valid.Contains("exe", StringComparison.OrdinalIgnoreCase), "persist only names and opaque fingerprints");
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(), "atomic writes leave no pending artifacts");
        File.WriteAllText(path, """{"version":1,"entries":[],"entries":[]}""");
        Check(!restarted.Matches(second), "duplicate fields in a corrupted history never create a restorable service");
        File.WriteAllText(path, valid.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal));
        Check(!restarted.Matches(second), "unknown store format is ignored");
        File.WriteAllText(path, valid.Replace(second.RawName, forbidden.RawName, StringComparison.Ordinal));
        Check(restarted.Read().Count == 0, "manually inserting a protected service into the file cannot yield a candidate");
        Console.WriteLine("PASS: a fresh process reads per-profile restore history; confirmed removal, identity change, corruption, and multiple writers handled without real service changes.");
    }
    finally { Directory.Delete(root, recursive: true); }

    async Task<int> InspectFromFreshProcess(string fingerprint)
    {
        var command = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(prefix, "FolderLens.ModernStartupAcceptance.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--check-fixture-restore", identifier, fingerprint }) command.ArgumentList.Add(arg);
        using var child = System.Diagnostics.Process.Start(command) ?? throw new IOException("Restore history test did not start.");
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return child.ExitCode;
    }
}
