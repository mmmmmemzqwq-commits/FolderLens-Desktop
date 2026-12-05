using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class StartupCatalog
{
    // Positive identification is required: a signed image or a non-Microsoft name
    // alone does not distinguish desktop utilities from security/management agents.
    private sealed record ManagedUtility(StartupSourceKind Kind, string Name, string Image, string Publisher);
    private static readonly ManagedUtility[] SupportedUtilities =
    [
        new(StartupSourceKind.ManagedService, "AdobeARMservice", "armsvc.exe", "Adobe Inc."),
        new(StartupSourceKind.ManagedService, "MozillaMaintenance", "maintenanceservice.exe", "Mozilla Corporation"),
        new(StartupSourceKind.ManagedService, "Apple Mobile Device Service", "AppleMobileDeviceService.exe", "Apple Inc."),
        new(StartupSourceKind.ManagedTask, @"\Adobe Acrobat Update Task", "AdobeARM.exe", "Adobe Inc."),
        new(StartupSourceKind.ManagedTask, @"\Apple\AppleSoftwareUpdate", "SoftwareUpdate.exe", "Apple Inc.")
    ];
    private static readonly HashSet<string> ProtectedServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "RpcSs", "Dhcp", "Dnscache", "EventLog", "BFE", "mpssvc", "WlanSvc", "BITS", "wuauserv",
        "CryptSvc", "AudioSrv", "Schedule", "PlugPlay", "DcomLaunch", "Power", "SamSs", "LSM",
        "SecurityHealthService", "Sense", "WdNisSvc", "TrustedInstaller", "BrokerInfrastructure",
        "codex-windows-sandbox-service"
    };

    internal static bool SafeManagedName(StartupSourceKind kind, string name)
    {
        bool task = kind == StartupSourceKind.ManagedTask;
        if (name.Length is < 1 or > 240 ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-' or '.' || task && c == '\\'))
            return false;
        if (!task) return kind == StartupSourceKind.ManagedService && !ProtectedServiceNames.Contains(name) &&
            IsSelectableName(name) && name[0] is not ('-' or '.');
        return name[0] == '\\' && !IsWindowsTaskPath(name) &&
            name[1..].Split('\\').All(part => part.Length > 0 && part[0] is not ('-' or '.') && IsSelectableName(part));
    }

    internal static bool IsKnownManagedUtility(StartupSourceKind kind, string name) =>
        SafeManagedName(kind, name) && SupportedUtilities.Any(candidate => candidate.Kind == kind &&
            candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool CanIdentifyUtility(StartupSourceKind kind, string name, string program,
        StartupAttribution attribution, string windowsDirectory)
    {
        if (!IsKnownManagedUtility(kind, name) || !IsExplicitExePath(program) || windowsDirectory.Length <= 3 ||
            program.StartsWith(windowsDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
            IsHostName(Path.GetFileName(program)) || attribution.Source != StartupAttributionSource.SignedImage ||
            IsMicrosoftStartupPublisher(attribution.Publisher))
            return false;
        return SupportedUtilities.Any(candidate => candidate.Kind == kind &&
            candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            candidate.Image.Equals(Path.GetFileName(program), StringComparison.OrdinalIgnoreCase) &&
            candidate.Publisher.Equals(attribution.Publisher, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMicrosoftStartupPublisher(string? publisher) =>
        string.Equals(publisher, "Microsoft Corporation", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(publisher, "Microsoft Windows", StringComparison.OrdinalIgnoreCase);

    private static StartupItem WithModernManagement(StartupItem row, StartupSourceKind kind, string name,
        string? authority, string windowsDirectory, Func<string, string?>? imageWitness)
    {
        if (row.Modern?.ProgramPath is not { } path || authority is null || imageWitness is null ||
            row.Switch.State == StartupState.Unknown ||
            !CanIdentifyUtility(kind, name, path, row.Attribution, windowsDirectory) || imageWitness(path) is not { } image)
            return row;
        string fingerprint = Digest(JsonSerializer.Serialize(new[] { name, path, authority, image, row.Attribution.Publisher }));
        return row with
        {
            Source = kind == StartupSourceKind.ManagedService ? "第三方自动启动服务" : "第三方计划任务",
            Target = new(kind, name, fingerprint),
            Switch = new(row.Switch.State, true, "", fingerprint + ":" + (int)row.Switch.State)
        };
    }

    private static string? GetManagedImageWitness(string path, CancellationToken token)
    {
        if (StartupSwitches.ManagedPolicy() is not null) return null;
        using var pin = PinManagedImage(path, token, out var stamp);
        return pin is null ? null : stamp;
    }

    internal static IDisposable? PinManagedImage(string path, CancellationToken token, out string? stamp)
    {
        stamp = null;
        if (!IsExplicitExePath(path)) return null;
        var retained = new List<SafeFileHandle>();
        bool transfer = false;
        try
        {
            if (OpenLocalDirectory(Path.GetDirectoryName(path)!, false, token, out _, retained) is not { } parent)
                return null;
            retained.Add(parent);
            var file = LocalDirectory.OpenRelative(parent, Path.GetFileName(path), LocalDirectory.FileReadAttributes | 1u,
                1, 1, 0x40 | OpenNoRecall, out _, refuseReparse: true);
            if (file is null) return null;
            retained.Add(file);
            if (!IsOrdinaryFile(file) || !GetStartupStandardInfo(file, 1, out var standard, 24) ||
                standard.NumberOfLinks != 1 || standard.DeletePending != 0 || standard.EndOfFile is < 1 or > 32 * 1024 * 1024 ||
                LocalDirectory.GetIdentity(file) is not { } id || !GetStartupBasicInfo(file, 0, out var basic, 40) ||
                !string.Equals(LocalHandlePath.GetCanonicalPath(file), path, StringComparison.OrdinalIgnoreCase))
                return null;
            const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
            const int allMutations = 0x000D0156, ancestorMutations = 0x000D0150;
            // Every component stays pinned; deny writable directories where the
            // existing utility could discover adjacent DLLs or other inputs.
            for (int i = 0; i < retained.Count - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                if (LocalDirectory.GetIdentity(retained[i])?.VolumeSerial != id.VolumeSerial ||
                    LocalHandlePath.GetCanonicalPath(retained[i]) is not { } directory ||
                    !InstalledAppsMachineAcl.IsProtected(new DirectoryInfo(directory).GetAccessControl(sections),
                        i == 0 ? ancestorMutations : allMutations))
                    return null;
            }
            if (!InstalledAppsMachineAcl.IsProtected(new FileInfo(path).GetAccessControl(sections), allMutations)) return null;
            stamp = FormattableString.Invariant($"{id.VolumeSerial:X16}:{id.File.High:X16}{id.File.Low:X16}:{standard.EndOfFile}:{basic.Written}:{basic.Changed}");
            transfer = true;
            return new FileTargetPin(retained);
        }
        catch (Exception error) when (ModernReadFailure(error)) { return null; }
        finally { if (!transfer) DisposeRetained(retained); }
    }

    // Windows supplies these descriptors via SCM/Task Scheduler. This helper does
    // not apply or modify a descriptor.
    private static bool ProtectedRegistrationAcl(string sddl, int writes)
    {
        if (sddl.Length is < 3 or > 16384) return false;
        try
        {
            var raw = new RawSecurityDescriptor(sddl);
            var data = new byte[raw.BinaryLength];
            raw.GetBinaryForm(data, 0);
            return ProtectedRegistrationAcl(data, writes);
        }
        catch (ArgumentException) { return false; }
    }

    private static bool ProtectedRegistrationAcl(byte[] data, int writes)
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorBinaryForm(data, AccessControlSections.Owner | AccessControlSections.Access);
        return InstalledAppsMachineAcl.IsProtected(security, writes);
    }

    private static bool IsCurrentTaskAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return (identity.User?.Value.Equals(account, StringComparison.OrdinalIgnoreCase) ?? false) ||
            identity.Name.Equals(account, StringComparison.OrdinalIgnoreCase);
    }
}
