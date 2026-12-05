using System.ComponentModel;
using System.Diagnostics;
using FolderLens;
using Source = FolderLens.InstalledAppsCatalog.CatalogSource;

const string vendor = "Fixture Software";
const string name = "Meeting Notes";
const string path = @"Y:\Data Apps\Meeting Notes\Uninstall Meeting Notes.exe";
var registration = Registration(path);
var live = registration;
UninstallReason permissions = UninstallReason.None;
UninstallReason targetFailure = UninstallReason.None;
string image = "fixture-identity-1";
RegisteredUninstallProbe windows = WindowsEvidence();
RegisteredUninstallResult windowsReceipt = RegisteredUninstallResult.Submitted;
RegistrationRemovalObservation originalRecord = new(0, 0, true, registration);
int starts = 0, requests = 0, shellProbes = 0, nativeCalls = 0;
int startError = 0;
bool mutateAtInvoke = false;
bool verifiedElevation = false;
ProcessStartInfo? started = null;
nint capturedOwner = 0;

var service = InstalledAppsUninstallService.CreateWithDetailedVerification(
    (id, token) => { token.ThrowIfCancellationRequested(); return live.Id == id ? live : null; },
    Verify,
    info =>
    {
        starts++;
        started = info;
        if (startError != 0) throw new Win32Exception(startError);
    },
    Path.Combine(Environment.SystemDirectory, "msiexec.exe"), []);
Func<CancellationToken, InstalledInventory> list = _ => new([], []);
Func<InstalledAppUninstallRegistration, CancellationToken, RegisteredUninstallProbe> probe =
    (_, _) => { shellProbes++; return windows; };
Func<InstalledAppUninstallRegistration, CancellationToken, RegistrationRemovalStatus> check =
    (selected, token) => InstalledAppsUninstallOutcome.CheckCore(selected, token, (id, _) =>
    {
        Require(id == registration.Id, "outcome did not read the original record");
        return originalRecord;
    });
IPilotUninstallBackend backend = new PilotUninstallBackend(list, service, probe, Send, check);
var token = CancellationToken.None;
ReceiptState("跨盘带空格，仅发送允许的交互参数并且不使用 Shell", () =>
{
    var decision = backend.Inspect(registration, token);
    Require(decision is { State: "vendor", MayPrompt: false, Path: path, Message.Length: 0 } &&
        decision.Arguments.SequenceEqual(["/allusers"]), "vendor preview must preserve the validated exact path and token");
    Require(decision.NonStandardDirectory == true, "the host must label a non-Program-Files vendor target");
    Require(backend.Submit(registration, decision with { NonStandardDirectory = null }, token, 551).State == "changed" &&
        starts == 0, "a changed location disclosure cannot authorize a launch");
    Require(backend.Submit(registration, decision, token, 551) is { State: "started", CanCheck: true }, "start receipt");
    Require(starts == 1 && shellProbes == 0 && requests == 0 && started!.FileName == path &&
        !started.UseShellExecute && started.ArgumentList.SequenceEqual(["/allusers"]), "only the selected EXE may receive the allowlisted token");
});
ReceiptState("新的文件身份、登记或确认参数拒绝已确认的旧计划", () =>
{
    var decision = backend.Inspect(registration, token);
    Require(backend.Submit(registration, decision with { Arguments = ["/S"] }, token, 551).State == "changed",
        "client-side replacement argument is not the confirmed argv");
    Require(backend.Submit(registration, decision with { State = "windows" }, token, 551).State == "changed",
        "client-side replacement route is not the confirmed route");
    image = "fixture-identity-2";
    Require(backend.Submit(registration, decision, token, 551).State == "changed", "image identity changed");
    image = "fixture-identity-1";
    live = registration with { DisplayVersion = "9" };
    Require(backend.Submit(registration, decision, token, 551).State == "changed", "registration changed");
    live = registration;
    Require(starts == 0 && requests == 0, "changed plans must not be sent");
});
ReceiptState("经核验的管理员卸载直启绑定所选子键；不查同名菜单，不自动换通路", () =>
{
    verifiedElevation = true;
    var previous = backend.Inspect(registration, token);
    string selectedPath = @"G:\Second installation\Uninstall.exe";
    live = Registration(selectedPath) with { Id = new(Source.LocalMachine64, "other-subkey"), Publisher = "Other publisher" };
    var selected = backend.Inspect(live, token);
    Require(selected is { State: "vendor", MayPrompt: true, NonStandardDirectory: true, Path: var chosen } &&
        chosen == selectedPath && selected.Signature == "Other publisher", "elevation, signature and exact identity shown before confirmation");
    Require(backend.Submit(live, previous, token, 551).State == "changed" && starts == 0,
        "one same-name app's approval may not authorize its neighbor");
    startError = 740;
    Require(backend.Submit(live, selected, token, 551).State == "notSent" &&
        starts == 1 && started is { UseShellExecute: true, Verb: "runas" } &&
        started.FileName == selectedPath && started.WorkingDirectory == Path.GetDirectoryName(selectedPath) &&
        started.ArgumentList.SequenceEqual(["/allusers"]), "exact elevated launch with allowlisted argv; no undisclosed retry");
    Require(backend.Inspect(live, token).State == "vendor" && shellProbes == 0 && requests == 0,
        "a failure on the approved elevated route must not arm native fallback");
    targetFailure = UninstallReason.ElevationProtectionUnverified;
    Require(backend.Inspect(live, token) is { State: "unverified", MayPrompt: false, NonStandardDirectory: null } &&
        shellProbes == 0, "failure to prove elevated trust must not authorize a broader route");
});
ReceiptState("缺失给出精确路径，未核实不能被系统菜单兜底", () =>
{
    string absent = Path.Combine(Path.GetTempPath(), "pilot-missing-" + Guid.NewGuid().ToString("N"), "Uninstall Meeting Notes.exe");
    live = Registration(absent);
    targetFailure = UninstallReason.FileMissing;
    var decision = backend.Inspect(live, token);
    Require(decision.State == "missing" && decision.Path == absent && decision.Message.Contains("修复"), "missing leaf exact path");
    Require(backend.Submit(live, decision, token, 551).State == "notSent", "missing file cannot be sent");
    live = registration;
    targetFailure = UninstallReason.SignatureUnverified;
    Require(backend.Inspect(registration, token) is { State: "unverified", Path: path }, "bad identity vs missing");
    Require(shellProbes == 0 && requests == 0 && starts == 0, "signature failure did not authorize a Windows path");
});
ReceiptState("管理员清单使用精确 Windows 单项；同名或无动作拦截", () =>
{
    permissions = UninstallReason.VendorRequiresElevation;
    var available = backend.Inspect(registration, token);
    Require(available is { State: "windows", MayPrompt: true, Path: path } &&
        available.Arguments.SequenceEqual(["/allusers"]) && available.NonStandardDirectory == true,
        "Windows preview binds exact path, args and location disclosure");
    Require(available.Message.Contains("Program Files") && available.Message.Contains("目录保护"),
        "the confirmation receives a location note for a verified signed alternate-drive target");
    Require(backend.Submit(registration, available with { Message = "" }, token, 551).State == "changed" && requests == 0,
        "the consent note must match the confirmed decision");
    Require(backend.Submit(registration, available, token, 551) is { State: "requested", CanCheck: true } &&
        requests == 1 && starts == 0 && capturedOwner == 551, "single Windows request binds owner");
    windows = new(RegisteredUninstallResult.Ambiguous, []);
    var ambiguous = backend.Inspect(registration, token);
    Require(ambiguous.State == "unverified" && ambiguous.Message.Contains("多条"), "ambiguity not disclosed");
    windows = new(RegisteredUninstallResult.NoUninstallAction, [new(1, "modify", "更改", true)]);
    var missing = backend.Inspect(registration, token);
    Require(missing.State == "unsupported" && missing.Message.Contains("单项") && missing.Path == path, "no registered action needs an explicit reason");
    Require(backend.Submit(registration, missing, token, 551).State == "notSent" && requests == 1, "no settings or broad fallback");
});
ReceiptState("直启不适用才查找安全 Windows 单项；禁止指令不降级", () =>
{
    targetFailure = UninstallReason.FileInaccessible;
    var native = backend.Inspect(registration, token);
    Require(native is { State: "windows", Path: path, Signature: vendor } && shellProbes == 1 && starts == 0,
        "independently witnessed Windows action can cover a direct verification miss");
    windows = windows with { TargetStamp = "changed-native-image" };
    Require(backend.Submit(registration, native, token, 551).State == "changed" && nativeCalls == 0, "changed pinned Windows target");
    native = backend.Inspect(registration, token);
    Require(backend.Submit(registration, native, token, 551).State == "requested" && requests == 1 && starts == 0,
        "fallback never direct launches");
    targetFailure = UninstallReason.None;
    live = registration with { UninstallString = $"\"{path}\" /silent" };
    int probesBefore = shellProbes;
    Require(backend.Inspect(live, token).State == "unsupported" && shellProbes == probesBefore,
        "silent registration not forwarded to the Shell probe");
    live = registration with { UninstallString = $"\"{path}\" --uninstall --force-uninstall" };
    Require(backend.Inspect(live, token).State == "unsupported" && shellProbes == probesBefore,
        "Chromium's silent force flag may not pass through either lane");
    live = registration with { UninstallString = $"\"{path}\" -runfromtemp -l0x0009 -removeonly" };
    windows = windows with { Arguments = ["-runfromtemp", "-l0x0009", "-removeonly"] };
    Require(backend.Inspect(live, token) is { State: "windows", Arguments.Length: 3 },
        "known native-only installer shape can receive a different independently checked route");
    windows = windows with { ItemStamp = null };
    Require(backend.Inspect(live, token).State != "windows", "a remove verb alone is not proof");
});
ReceiptState("系统动作变化或 sink 前映像被换均不给 Windows 请求", () =>
{
    permissions = UninstallReason.VendorRequiresElevation;
    var first = backend.Inspect(registration, token);
    windows = WindowsEvidence(3);
    Require(backend.Submit(registration, first, token, 551).State == "changed" && requests == 0,
        "changed Shell selection cannot be sent");
    var next = backend.Inspect(registration, token);
    mutateAtInvoke = true;
    Require(backend.Submit(registration, next, token, 551).State == "changed" && requests == 0 && nativeCalls == 1,
        "target also must be checked when Windows is about to act");
});
ReceiptState("取消、未发送、不确定回执与登记检查互不混淆", () =>
{
    permissions = UninstallReason.VendorRequiresElevation;
    var decision = backend.Inspect(registration, token);
    foreach (var item in new[]
    {
        (RegisteredUninstallResult.Cancelled, "cancelled", false),
        (RegisteredUninstallResult.NotSubmitted, "notSent", false),
        (RegisteredUninstallResult.Indeterminate, "uncertain", true)
    })
    {
        windowsReceipt = item.Item1;
        var receipt = backend.Submit(registration, decision, token, 551);
        Require(receipt.State == item.Item2 && receipt.CanCheck == item.Item3, "dispatch receipt was conflated: " + item.Item1);
    }
    Require(requests == 3 && nativeCalls == 3 && starts == 0, "no automatic resubmission or vendor fallback");
    Require(backend.Check(registration, token) == RegistrationRemovalStatus.StillRegistered, "still registered");
    originalRecord = new(0, 2, ConfirmedMissingLeaf: true);
    Require(backend.Check(registration, token) == RegistrationRemovalStatus.RegistrationRemoved, "removed");
    originalRecord = new(0, 0, true, live with { DisplayVersion = "different" });
    Require(backend.Check(registration, token) == RegistrationRemovalStatus.Changed, "changed");
    originalRecord = new(5, null);
    Require(backend.Check(registration, token) == RegistrationRemovalStatus.Unknown, "unknown");
});
ReceiptState("运行时 740 只报告未发送；新确认才可走 Windows", () =>
{
    var decision = backend.Inspect(registration, token);
    startError = 740;
    var receipt = backend.Submit(registration, decision, token, 551);
    Require(receipt is { State: "notSent", CanCheck: false } && starts == 1 && requests == 0 && shellProbes == 0, "740 is not an automatic handoff");
    var fresh = backend.Inspect(registration, token);
    Require(fresh is { State: "windows", MayPrompt: true }, "740 should permit a freshly confirmed single-item route");
    Require(backend.Submit(registration, decision, token, 551).State == "changed" && starts == 1 && requests == 0, "old approval cannot control the new route");
});
ReceiptState("MSI 只接受唯一绑定产品 GUID，启动后明确是 Windows Installer", () =>
{
    const string product = "{A3952E85-4CA4-4C9C-8EEC-EFD71BC2B76D}";
    string installer = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
    live = registration with { Id = new(Source.LocalMachine64, product), UninstallString = "MsiExec.exe /I" + product, WindowsInstaller = 1 };
    var decision = backend.Inspect(live, token);
    Require(decision is { State: "windows", MayPrompt: true, NonStandardDirectory: null } && decision.Path == installer &&
        decision.Arguments.SequenceEqual(["/x", product, "/qf", "/norestart"]), "only the exact installed product is disclosed");
    var receipt = backend.Submit(live, decision, token, 551);
    Require(receipt is { State: "started", CanCheck: true } && receipt.Message.Contains("Windows Installer") &&
        starts == 1 && requests == 0 && started!.FileName == installer && !started.UseShellExecute &&
        started.ArgumentList.SequenceEqual(["/x", product, "/qf", "/norestart"]), "receipt means Windows Installer launched, not uninstalled");
    live = live with { Id = new(Source.LocalMachine64, "{A3952E85-4CA4-4C9C-8EEC-EFD71BC2B76E}") };
    Require(backend.Inspect(live, token).State == "unsupported" && starts == 1 && requests == 0,
        "a mismatched product code should have no usable action");
});
ReceiptState("厂商提交的 1223 与未知异常不都当作未发送", () =>
{
    live = Registration(path) with { DisplayVersion = "9.1" };
    var decision = backend.Inspect(live, token);
    startError = 1223;
    Require(backend.Submit(live, decision, token, 551) is { State: "cancelled", CanCheck: false } && requests == 0, "Windows 1223 means canceled");
    startError = 1;
    Require(backend.Submit(live, decision, token, 551) is { State: "uncertain", CanCheck: true } && requests == 0, "unclassified dispatch error is not a definitive receipt");
});
ReceiptState("原生核心二次绑定精确 item 和动作；目标复核期间登记修改时拒绝调用", () =>
{
    var resolver = new FixtureResolver(registration);
    int calls = 0;
    RegisteredUninstallResult Native(IRegisteredUninstallMenu menu, RegisteredUninstallAction action, CancellationToken _)
    {
        Require(menu.Actions.SequenceEqual([action]) && action.CanonicalName == "remove", "native sink must receive its exact remove action");
        calls++;
        return RegisteredUninstallResult.Submitted;
    }
    var probed = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, false, Native, token, _ => "original-item");
    Require(probed is { Result: RegisteredUninstallResult.Available, ItemStamp: "original-item" } && calls == 0, "probe cannot submit");
    var changed = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Native,
        token, _ => "different-item", probed, _ => true);
    Require(changed.Result == RegisteredUninstallResult.Changed && calls == 0, "fresh native item does not match approval");
    resolver.Remove = resolver.Remove with { Caption = "另一个动作" };
    changed = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Native, token, _ => "original-item", probed, _ => true);
    Require(changed.Result == RegisteredUninstallResult.Changed && calls == 0, "fresh native action does not match approval");
    resolver.Remove = probed.Actions.Single();
    changed = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Native, token, _ => "original-item", probed, _ =>
    {
        resolver.Live = registration with { UninstallString = @"Y:\different.exe" };
        return true;
    });
    Require(changed.Result == RegisteredUninstallResult.Changed && calls == 0,
        "re-read registration after the last target check, before the only native call");
    resolver.Live = registration;
    var submitted = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Native,
        token, _ => "original-item", probed, _ => true);
    Require(submitted.Result == RegisteredUninstallResult.Submitted && calls == 1, "stable exact item can submit once");
});
NativeFallback.Run();
Console.WriteLine("PASS all Pilot uninstall backend cases");

InstalledAppUninstallTarget? Verify(InstalledAppUninstallPlan plan, CancellationToken cancellation, out UninstallReason reason)
{
    cancellation.ThrowIfCancellationRequested();
    Require(plan.Registration == live, "verifier saw a different registration");
    reason = targetFailure;
    return targetFailure == UninstallReason.None ? new(image)
    {
        WindowsHandoffReason = permissions,
        RequiresElevation = verifiedElevation,
        RequiresAdministrator = verifiedElevation,
        Signature = verifiedElevation ? plan.Registration.Publisher : null
    } : null;
}
RegisteredUninstallResult Send(InstalledAppUninstallRegistration selected, RegisteredUninstallProbe verified,
    CancellationToken cancellation, nint owner, Func<CancellationToken, bool> confirmTarget)
{
    nativeCalls++;
    Require(selected == registration && ReferenceEquals(verified, windows), "wrong selection or unbound menu evidence reached sink");
    capturedOwner = owner;
    if (mutateAtInvoke) image = "changed-at-the-sink";
    if (!confirmTarget(cancellation)) return RegisteredUninstallResult.Changed;
    requests++;
    return windowsReceipt;
}
void ReceiptState(string title, Action assertion)
{
    live = registration; permissions = targetFailure = UninstallReason.None; image = "fixture-identity-1";
    windows = WindowsEvidence();
    windowsReceipt = RegisteredUninstallResult.Submitted;
    originalRecord = new(0, 0, true, registration);
    starts = requests = shellProbes = nativeCalls = startError = 0;
    mutateAtInvoke = verifiedElevation = false;
    assertion();
    Console.WriteLine("PASS " + title);
}
static RegisteredUninstallProbe WindowsEvidence(uint menuId = 2) =>
    new(RegisteredUninstallResult.Available, [new(menuId, "remove", "卸载", true)])
    {
        TargetPath = path, Arguments = ["/allusers"], Signature = vendor, ItemStamp = "item", TargetStamp = "native-image"
    };
static InstalledAppUninstallRegistration Registration(string file) => new(new(Source.LocalMachine64, name),
    name, vendor, $"\"{file}\" /allusers", Path.GetDirectoryName(file), null, null, null, null, null)
    { DisplayVersion = "2.0" };
static void Require(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

sealed class FixtureResolver(InstalledAppUninstallRegistration registration) : IRegisteredUninstallResolver
{
    public InstalledAppUninstallRegistration Live = registration;
    public RegisteredUninstallAction Remove = new(1, "remove", "卸载", true);
    public bool IsStandardHost() => true;
    public InstalledAppUninstallRegistration? ReadRegistration(InstalledAppRegistrationId id, CancellationToken token) =>
        id == Live.Id ? Live : null;
    public bool IsTrustedRegistration(InstalledAppUninstallRegistration selected, CancellationToken token) => selected == Live;
    public IReadOnlyList<InstalledAppRegistrationId>? ReadRegistrations(string appName, CancellationToken token) =>
        appName == Live.Name ? [Live.Id] : [];
    public IReadOnlyList<WindowsHandoffRow>? ReadShellRows(string appName, CancellationToken token) => appName == Live.Name
        ? [new(Live.Name, Live.Publisher, Live.DisplayVersion, Live.InstallLocation, null)] : [];
    public bool IsSameShellItem(WindowsHandoffRow oldRow, WindowsHandoffRow newRow) => oldRow == newRow;
    public RegisteredUninstallTarget? PinTarget(InstalledAppUninstallRegistration selected, CancellationToken token) =>
        selected == Live ? new(@"Y:\Data Apps\Meeting Notes\Uninstall Meeting Notes.exe", ["/allusers"], "Fixture Software", "image") : null;
    public IRegisteredUninstallMenu? ReadMenu(WindowsHandoffRow row, CancellationToken token) => new FixtureMenu(Remove);

    private sealed class FixtureMenu(RegisteredUninstallAction action) : IRegisteredUninstallMenu
    {
        public IReadOnlyList<RegisteredUninstallAction> Actions { get; } = [action];
        public void Dispose() { }
    }
}

// The focused harness links the production uninstall verifier without linking StartupCatalog.
// Only the startup-only helper's return contract is required to compile here. Its real
// signature behavior is exercised against the product assembly by Pilot4Coverage.
namespace FolderLens
{
    internal sealed record StartupFileMetadata(string? ProductName, string? CompanyName);
    internal sealed record StartupExecutableProbe(StartupFileMetadata? Version, string? VerifiedPublisher,
        string? OriginalFileName = null, string? InternalName = null);
}
