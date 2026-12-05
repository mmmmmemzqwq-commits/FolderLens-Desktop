using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace FolderLens;

internal delegate RegisteredUninstallResult PilotRegisteredUninstallSubmit(
    InstalledAppUninstallRegistration registration, RegisteredUninstallProbe expected, CancellationToken token,
    nint owner, Func<CancellationToken, bool> confirmTarget);

internal sealed class PilotUninstallBackend(
    Func<CancellationToken, InstalledInventory> list,
    InstalledAppsUninstallService service,
    Func<InstalledAppUninstallRegistration, CancellationToken, RegisteredUninstallProbe> probeWindows,
    PilotRegisteredUninstallSubmit submitWindows,
    Func<InstalledAppUninstallRegistration, CancellationToken, RegistrationRemovalStatus> check,
    Func<ModernAppRegistration, CancellationToken, ModernRemovalStatus>? inspectModern = null,
    Func<ModernAppRegistration, CancellationToken, ModernRemovalSubmission>? submitModern = null) : IPilotUninstallBackend
{
    // ERROR_ELEVATION_REQUIRED proves the exact direct attempt did not start. It can change a
    // *later* decision for that same snapshot and image; it never sends anything on its own.
    private readonly ConcurrentDictionary<InstalledAppUninstallRegistration, string> _windowsRequired = new();

    internal PilotUninstallBackend() : this(InstalledAppsCatalog.Read, InstalledAppsUninstallService.CreateDefault(),
        InstalledAppsRegisteredUninstall.ProbeBound, InstalledAppsRegisteredUninstall.SubmitBound,
        InstalledAppsUninstallOutcome.Check) { }

    public InstalledInventory List(CancellationToken token) => list(token);

    public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration registration, CancellationToken token) =>
        ReadDecision(registration, token).Public;

    public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token) =>
        check(registration, token);

    public PilotUninstallDecision InspectModern(ModernAppRegistration registration, CancellationToken token)
    {
        return ReadPackage(registration, token) switch
        {
            ModernRemovalStatus.Available => new("store", "", registration.InstallLocation, [], false,
                HashStamp(registration)) { Signature = "Windows 应用包签名类型已核对" },
            ModernRemovalStatus.NotRemovable => new("unsupported", "Windows 未为当前用户提供此应用包的移除选项。", null, [], false, ""),
            ModernRemovalStatus.Changed or ModernRemovalStatus.Removed => new("changed", "原应用包已变化，请刷新列表。", null, [], false, ""),
            _ => new("unverified", "未能核实此应用包能否从当前用户移除。", null, [], false, "")
        };
    }

    public PilotUninstallReceipt SubmitModern(ModernAppRegistration registration, PilotUninstallDecision expected, CancellationToken token)
    {
        try
        {
            if (expected.State != "store" || !Matches(expected, InspectModern(registration, token))) return Changed();
            return (submitModern ?? ModernAppCatalog.SubmitRemoval)(registration, token) switch
            {
                ModernRemovalSubmission.Submitted => new("requested", "已向 Windows 提交当前用户的应用移除请求。可检查原应用包是否仍存在。", true),
                ModernRemovalSubmission.Changed or ModernRemovalSubmission.NotRemovable => Changed("应用包已变化或不可移除。"),
                ModernRemovalSubmission.Failed => new("failed", "Windows 未报告移除完成。可检查原应用包。", true),
                _ => new("uncertain", "未收到 Windows 的最终回执。可检查原应用包，请勿重复提交。", true)
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Cancelled(); }
    }

    public RegistrationRemovalStatus CheckModern(ModernAppRegistration registration, CancellationToken token) =>
        ReadPackage(registration, token) switch
        {
            ModernRemovalStatus.Available => RegistrationRemovalStatus.StillRegistered,
            ModernRemovalStatus.Removed => RegistrationRemovalStatus.RegistrationRemoved,
            ModernRemovalStatus.Changed => RegistrationRemovalStatus.Changed,
            _ => RegistrationRemovalStatus.Unknown
        };

    private ModernRemovalStatus ReadPackage(ModernAppRegistration registration, CancellationToken token) =>
        (inspectModern ?? ModernAppCatalog.InspectRemoval)(registration, token);

    public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration registration, PilotUninstallDecision expected,
        CancellationToken token, nint owner)
    {
        if (token.IsCancellationRequested) return Cancelled();
        if (expected.State is not ("vendor" or "windows"))
            return NotSent(expected.Message);
        Decision current;
        try { current = ReadDecision(registration, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Cancelled(); }
        if (!Matches(expected, current.Public))
        {
            // A missing file or loss of trust explains why a previously presented action changed.
            return Changed(current.Public.State is "missing" or "unverified" or "unsupported" ? current.Public.Message : null);
        }

        if (current.Windows is { } action && current.Target is { } assessment)
        {
            if (token.IsCancellationRequested) return Cancelled();
            RegisteredUninstallResult result;
            try
            {
                result = submitWindows(registration, action, token, owner, ReconfirmTarget);
            }
            catch (Exception)
            {
                // An unexpected failure after handing work to the native boundary is not a
                // negative receipt. Do not try a vendor launch or invoke another Shell action.
                return Uncertain();
            }
            return result switch
            {
                RegisteredUninstallResult.Submitted => new("requested", "已向 Windows 发出卸载请求。请在弹出的窗口继续。", true),
                RegisteredUninstallResult.Cancelled => Cancelled(),
                RegisteredUninstallResult.Changed => Changed(),
                RegisteredUninstallResult.Indeterminate or RegisteredUninstallResult.Available => Uncertain(),
                RegisteredUninstallResult.NotSubmitted => NotSent("未能向 Windows 发出这项卸载请求。"),
                _ => NotSent(WindowsMessage(result))
            };

            bool ReconfirmTarget(CancellationToken cancellation)
            {
                var live = service.Inspect(registration, cancellation);
                return SameTarget(live, assessment);
            }
        }

        if (current.Target?.Plan is not { } plan)
            return NotSent("没有可启动的已核实卸载程序。");
        InstalledAppsUninstallService.LaunchResult launch;
        UninstallReason reason;
        bool needsWindowsAfterDispatch;
        try { launch = service.StartWithDispatchAssessment(plan, token, out reason, out needsWindowsAfterDispatch); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Cancelled(); }
        if (launch == InstalledAppsUninstallService.LaunchResult.RequiresElevation)
        {
            // The manifest/context may itself have changed at the last check. Only an observed
            // runtime 740 on the unchanged direct route may authorize a new *inspection*.
            if (needsWindowsAfterDispatch)
                _windowsRequired[registration] = plan.TargetStamp;
            return NotSent(plan.RequiresElevation
                ? "Windows 未启动已确认的卸载程序。可改从 Windows 应用列表核对；FolderLens 不会自动重试。"
                : "Windows 未启动卸载程序。请刷新、重新核对 Windows 单项卸载操作后再确认。");
        }
        return launch switch
        {
            InstalledAppsUninstallService.LaunchResult.Started => new("started", plan.ProductCode is null
                ? "已启动卸载程序。请在卸载窗口继续。"
                : "已启动 Windows Installer。请在弹出的卸载窗口继续。", true),
            InstalledAppsUninstallService.LaunchResult.Cancelled => Cancelled(),
            InstalledAppsUninstallService.LaunchResult.Changed => Changed(),
            InstalledAppsUninstallService.LaunchResult.MissingFile => Changed(MissingMessage(plan.FileName)),
            InstalledAppsUninstallService.LaunchResult.Unverified => Changed(TargetMessage(reason)),
            _ => Uncertain()
        };
    }

    private Decision ReadDecision(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        UninstallAssessment assessment = service.Inspect(registration, token);
        return assessment.State switch
        {
            UninstallAvailability.Changed => Block("changed", "卸载登记已变化。请刷新后重新核对。", null),
            UninstallAvailability.MissingFile => Block("missing", MissingMessage(assessment.TargetPath), assessment.TargetPath),
            UninstallAvailability.Unsupported or UninstallAvailability.Unverified
                when assessment.Reason is not (UninstallReason.ProhibitedCommand or UninstallReason.SignatureUnverified
                    or UninstallReason.ElevationProtectionUnverified) =>
                DescribeWindows(registration, assessment, token),
            UninstallAvailability.Unsupported => Block("unsupported", TargetMessage(assessment.Reason), assessment.TargetPath),
            UninstallAvailability.Unverified => Block("unverified", TargetMessage(assessment.Reason), assessment.TargetPath),
            UninstallAvailability.WindowsHandoff => DescribeWindows(registration, assessment, token),
            UninstallAvailability.Ready => DescribeVerified(registration, assessment, token),
            _ => Block("unverified", "无法核实卸载文件。", assessment.TargetPath)
        };
    }

    private Decision DescribeVerified(InstalledAppUninstallRegistration registration, UninstallAssessment assessment,
        CancellationToken token)
    {
        string? path = assessment.TargetPath;
        if (path is null || string.IsNullOrEmpty(assessment.TargetStamp))
            return Block("unverified", "无法核实卸载文件的身份。", path);

        if (_windowsRequired.TryGetValue(registration, out string? elevatedImage) && assessment.TargetStamp == elevatedImage)
            return DescribeWindows(registration, assessment, token);
        if (assessment.Plan is not { } plan)
            return Block("unverified", "没有可启动的已核实卸载程序。", path);

        // For MSI the service has already bound the exact product GUID and installer
        // context. Only the trusted system executable and its fixed interactive argv are used.
        bool windowsInstaller = plan.ProductCode is not null;
        return Allow(registration, assessment, windowsInstaller ? "windows" : "vendor", path,
            plan.CreateStartInfo().ArgumentList.ToArray(), windowsInstaller || plan.RequiresElevation, assessment.Signature);
    }

    private Decision DescribeWindows(InstalledAppUninstallRegistration registration, UninstallAssessment assessment,
        CancellationToken token)
    {
        RegisteredUninstallProbe native = probeWindows(registration, token);
        token.ThrowIfCancellationRequested();
        string? path = assessment.TargetPath;
        if (native.Result == RegisteredUninstallResult.Available &&
            InstalledAppsRegisteredUninstall.FindRemoveAction(native.Actions) is not null &&
            native.TargetPath is { Length: > 0 } target && !string.IsNullOrEmpty(native.ItemStamp) &&
            !string.IsNullOrEmpty(native.TargetStamp))
        {
            return Allow(registration, assessment, "windows", target, native.Arguments,
                assessment.Reason != UninstallReason.RequiresStandardUser, native.Signature, native);
        }

        return Block(native.Result switch
        {
            RegisteredUninstallResult.Changed => "changed",
            RegisteredUninstallResult.NoUninstallAction or RegisteredUninstallResult.NonstandardHost => "unsupported",
            _ => "unverified"
        }, WindowsMessage(native.Result), path);
    }

    private static Decision Allow(InstalledAppUninstallRegistration registration, UninstallAssessment assessment,
        string state, string? path, string[] arguments, bool mayPrompt, string? signature, RegisteredUninstallProbe? action = null)
    {
        string? signatureLabel = signature ?? (path is not null ? "未检测到数字签名" : null);
        bool? nonStandardDirectory = (state == "vendor" || action is not null) && path is not null &&
            InstalledAppsRegisteredUninstall.IsOutsideProgramFiles(path) ? true : null;
        string message = nonStandardDirectory == true && signature is not null &&
            (assessment.Plan?.RequiresElevation == true || action is not null &&
                registration.Id.Source != InstalledAppsCatalog.CatalogSource.CurrentUser)
            ? "卸载程序不在标准 Program Files 目录；已核验数字签名和目录保护。" : "";
        // No raw registry command or opaque native item is handed to the WebView.
        // Bind the full registration, target stamp and native action to the confirmation.
        string stamp = HashStamp(new
        {
            registration,
            registration.DisplayIcon,
            registration.DisplayVersion,
            assessment.TargetStamp,
            assessment.Reason,
            state,
            path,
            arguments,
            mayPrompt,
            signatureLabel,
            nonStandardDirectory,
            elevation = assessment.Plan?.RequiresElevation,
            requiresAdministrator = assessment.Plan?.RequiresAdministrator,
            message,
            action = action is null ? null : InstalledAppsRegisteredUninstall.FindRemoveAction(action.Actions),
            item = action?.ItemStamp,
            nativeImage = action?.TargetStamp
        });
        return new(new(state, message, path, [.. arguments], mayPrompt, stamp)
        {
            Signature = signatureLabel,
            NonStandardDirectory = nonStandardDirectory
        }, assessment, action);
    }

    private static string HashStamp<T>(T identity) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));

    private static bool SameTarget(UninstallAssessment live, UninstallAssessment expected) =>
        live.State == expected.State && live.Reason == expected.Reason && live.Plan == expected.Plan &&
        live.TargetPath == expected.TargetPath && live.InteractiveArguments == expected.InteractiveArguments &&
        live.TargetStamp == expected.TargetStamp && live.Signature == expected.Signature;

    private static bool Matches(PilotUninstallDecision expected, PilotUninstallDecision live) =>
        expected.State == live.State && expected.Path == live.Path && expected.Stamp == live.Stamp &&
        expected.MayPrompt == live.MayPrompt && expected.Signature == live.Signature && expected.Message == live.Message &&
        expected.NonStandardDirectory == live.NonStandardDirectory &&
        expected.Arguments.SequenceEqual(live.Arguments, StringComparer.Ordinal);

    private sealed record Decision(PilotUninstallDecision Public, UninstallAssessment? Target = null,
        RegisteredUninstallProbe? Windows = null);

    private static Decision Block(string state, string message, string? path) =>
        new(new(state, message, path, [], false, ""));

    private static PilotUninstallReceipt Cancelled() => new("cancelled", "卸载请求已取消。", false);
    private static PilotUninstallReceipt Changed(string? message = null) =>
        new("changed", message ?? "卸载登记、文件或 Windows 单项操作已变化。请刷新后重新核对。", false);
    private static PilotUninstallReceipt NotSent(string message) => new("notSent", message, false);
    private static PilotUninstallReceipt Uncertain() =>
        new("uncertain", "还未确认卸载请求是否收到。请留意是否弹出了卸载窗口。", true);

    private static string MissingMessage(string? path) => path is null
        ? "找不到卸载文件。可先修复或重装软件，再卸载。"
        : $"找不到卸载文件：{path}。可先修复或重装软件，再卸载。";

    private static string TargetMessage(UninstallReason reason) => reason switch
    {
        UninstallReason.RegistrationUnavailable => "没有读到这条记录可用的卸载信息。",
        UninstallReason.UnsupportedCommand => "登记的卸载入口或参数不符合可安全启动的格式。",
        UninstallReason.ProhibitedCommand => "登记的卸载入口使用静默参数、受禁止程序或不安全路径，FolderLens 不会启动。",
        UninstallReason.TargetOutsideLocation => "登记的卸载文件不在这款软件登记的安装目录里。",
        UninstallReason.UnknownInstallLocation => "没有足够的安装位置信息来核对卸载文件。",
        UninstallReason.FileInaccessible => "没能按登记路径读取或核对卸载文件。",
        UninstallReason.SignatureUnverified => "没能核实卸载文件的数字签名。",
        UninstallReason.PublisherMismatch => "卸载文件的发布者与软件登记不一致。",
        UninstallReason.ProductMismatch => "卸载文件的产品信息与软件登记不一致。",
        UninstallReason.MainProgramUnverified => "没能在同一目录核实这款软件的主程序。",
        UninstallReason.SignerMismatch => "卸载文件与主程序的签名证书不同。",
        UninstallReason.UninstallerIdentityUnverified => "没能确认这个文件是该软件的卸载程序。",
        UninstallReason.RegistrationUntrusted => "没能确认这条卸载登记来自受保护的安装记录。",
        UninstallReason.ElevationProtectionUnverified => "这个卸载程序可能需要管理员权限，但未能核实签名、登记或目录保护。请改从 Windows 应用列表核对。",
        _ => "无法核实卸载文件。"
    };

    private static string WindowsMessage(RegisteredUninstallResult reason) => reason switch
    {
        RegisteredUninstallResult.Changed => "卸载登记或 Windows 单项卸载操作已变化。请刷新后重新核对。",
        RegisteredUninstallResult.Ambiguous => "Windows 有多条匹配记录，无法确认哪条卸载操作属于所选软件。",
        RegisteredUninstallResult.NoUninstallAction => "Windows 未为这条登记提供可用的单项卸载操作。",
        RegisteredUninstallResult.NonstandardHost => "当前运行环境无法将卸载交给 Windows 单项授权。",
        _ => "没能核实这条登记对应的 Windows 单项卸载操作。"
    };
}
