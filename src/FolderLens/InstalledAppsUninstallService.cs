using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FolderLens;

internal enum UninstallAvailability { Ready, MissingFile, Unsupported, Changed, Unverified, WindowsHandoff }

internal enum UninstallReason
{
    None, RegistrationUnavailable, UnsupportedCommand, TargetOutsideLocation, UnknownInstallLocation,
    FileMissing, FileInaccessible, SignatureUnverified, PublisherMismatch, ProductMismatch, MainProgramUnverified,
    SignerMismatch, UninstallerIdentityUnverified, RegistrationUntrusted, RequiresStandardUser, Changed, Other,
    VendorRequiresElevation, WindowsMayNeedElevation, ExecutionLevelUnverified, ProhibitedCommand, ElevationProtectionUnverified
}

internal sealed record UninstallAssessment(UninstallAvailability State, InstalledAppUninstallPlan? Plan = null,
    string? TargetPath = null)
{
    internal UninstallReason Reason { get; init; }
    // Evidence for an in-app confirmation, not an executable plan. Bind the next
    // check to the same image(s) even when the OS owns the interactive uninstall action.
    internal string? TargetStamp { get; init; }
    internal string InteractiveArguments { get; init; } = "";
    internal string? Signature { get; init; }
}

internal sealed record InstalledAppUninstallPlan(
    InstalledAppUninstallRegistration Registration, string FileName, Guid? ProductCode, string TargetStamp = "",
    string? ProtectedRoot = null)
{
    internal string InteractiveArguments { get; init; } = "";
    internal bool VendorRoute { get; init; }
    internal bool RequiresMainProgram { get; init; }
    internal bool RequiresSignature { get; init; }
    internal bool RequiresElevation { get; init; }
    internal bool RequiresAdministrator { get; init; }

    internal ProcessStartInfo CreateStartInfo()
    {
        if ((RequiresAdministrator && !RequiresElevation) || (RequiresElevation && (!VendorRoute || ProductCode is not null ||
            Registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser ||
            !InstalledAppsUninstallService.IsCanonicalDrivePath(FileName))))
            throw new InvalidOperationException("Invalid elevated uninstaller plan.");
        var startInfo = new ProcessStartInfo
        {
            FileName = FileName,
            WorkingDirectory = Path.GetDirectoryName(FileName)!,
            UseShellExecute = RequiresElevation,
            Verb = RequiresAdministrator ? "runas" : RequiresElevation ? "open" : ""
        };
        if (ProductCode is { } product)
        {
            startInfo.ArgumentList.Add("/x");
            startInfo.ArgumentList.Add(product.ToString("B").ToUpperInvariant());
            startInfo.ArgumentList.Add("/qf");
            startInfo.ArgumentList.Add("/norestart");
        }
        else if (InteractiveArguments.Length != 0)
        {
            if (!VendorRoute || !InstalledAppsUninstallService.TryParseVendorInteractiveArguments(InteractiveArguments, out var arguments))
                throw new InvalidOperationException("Invalid interactive uninstaller argument.");
            foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        }
        return startInfo;
    }
}

// Holds the exact validated image and parent directories until the launch request returns.
internal sealed class InstalledAppUninstallTarget(string stamp, IDisposable? lease = null) : IDisposable
{
    internal string Stamp { get; } = stamp;
    internal UninstallReason WindowsHandoffReason { get; init; }
    internal bool RequiresElevation { get; init; }
    internal bool RequiresAdministrator { get; init; }
    internal string? Signature { get; init; }
    public void Dispose() => lease?.Dispose();
}

internal delegate InstalledAppUninstallTarget? InstalledAppUninstallTargetCheck(
    InstalledAppUninstallPlan plan, CancellationToken token, out UninstallReason reason);

internal sealed class InstalledAppsUninstallService(
    Func<InstalledAppRegistrationId, CancellationToken, InstalledAppUninstallRegistration?> readRegistration,
    Func<InstalledAppUninstallPlan, CancellationToken, InstalledAppUninstallTarget?> checkTarget,
    Action<ProcessStartInfo> launch,
    string systemInstallerPath,
    IReadOnlyList<string> programFilesRoots)
{
    internal enum LaunchResult { Started, Changed, Failed, RequiresElevation, MissingFile, Unverified, Cancelled }

    private InstalledAppUninstallTargetCheck? DetailedCheck { get; init; }

    internal static InstalledAppsUninstallService CreateWithDetailedVerification(
        Func<InstalledAppRegistrationId, CancellationToken, InstalledAppUninstallRegistration?> readRegistration,
        InstalledAppUninstallTargetCheck checkTarget,
        Action<ProcessStartInfo> launch,
        string systemInstallerPath,
        IReadOnlyList<string> programFilesRoots) =>
        new(readRegistration, (plan, token) => checkTarget(plan, token, out _), launch, systemInstallerPath, programFilesRoots)
        {
            DetailedCheck = checkTarget
        };

    internal static InstalledAppsUninstallService CreateDefault() => CreateWithDetailedVerification(
        InstalledAppsCatalog.ReadUninstallRegistration,
        InstalledAppsUninstallVerification.OpenValidatedTarget,
        LaunchProcess,
        Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
        [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)]);

    internal InstalledAppUninstallPlan? Prepare(InstalledAppUninstallRegistration registration, CancellationToken token) =>
        Inspect(registration, token).Plan;

    internal UninstallAssessment Inspect(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? path = null;
        try
        {
            InstalledAppUninstallRegistration? live = readRegistration(registration.Id, token);
            token.ThrowIfCancellationRequested();
            if (live is null)
                return new(UninstallAvailability.Changed) { Reason = UninstallReason.RegistrationUnavailable };
            if (live != registration)
                return new(UninstallAvailability.Changed) { Reason = UninstallReason.Changed };
            if (Parse(live, out UninstallReason reason) is not { } candidate)
                return new(UninstallAvailability.Unsupported) { Reason = reason };

            path = candidate.FileName;
            using var target = ValidateTarget(candidate, token, out reason);
            token.ThrowIfCancellationRequested();
            if (target is null)
                return new(reason is UninstallReason.FileMissing ? UninstallAvailability.MissingFile : UninstallAvailability.Unverified,
                    TargetPath: path) { Reason = reason };
            if (target.WindowsHandoffReason != UninstallReason.None)
                return new(UninstallAvailability.WindowsHandoff, TargetPath: path)
                {
                    Reason = target.WindowsHandoffReason, TargetStamp = target.Stamp,
                    InteractiveArguments = candidate.InteractiveArguments, Signature = target.Signature
                };
            return new(UninstallAvailability.Ready, Bind(candidate, target), path)
            {
                TargetStamp = target.Stamp, InteractiveArguments = candidate.InteractiveArguments, Signature = target.Signature
            };
        }
        catch (Exception ex) when (IsCheckFailure(ex))
        {
            token.ThrowIfCancellationRequested();
            return new(UninstallAvailability.Unverified, TargetPath: path)
            {
                Reason = path is null ? UninstallReason.RegistrationUnavailable : UninstallReason.FileInaccessible
            };
        }
    }

    internal LaunchResult Start(InstalledAppUninstallPlan confirmed, CancellationToken token) =>
        StartWithAssessment(confirmed, token, out _);

    internal LaunchResult StartWithAssessment(InstalledAppUninstallPlan confirmed, CancellationToken token,
        out UninstallReason reason) => StartWithDispatchAssessment(confirmed, token, out reason, out _);

    internal LaunchResult StartWithDispatchAssessment(InstalledAppUninstallPlan confirmed, CancellationToken token,
        out UninstallReason reason, out bool needsWindowsAfterDispatch)
    {
        token.ThrowIfCancellationRequested();
        reason = UninstallReason.RegistrationUnavailable;
        needsWindowsAfterDispatch = false;
        bool dispatching = false;
        try
        {
            InstalledAppUninstallRegistration? live = readRegistration(confirmed.Registration.Id, token);
            token.ThrowIfCancellationRequested();
            if (live is null) return LaunchResult.Changed;

            reason = UninstallReason.Changed;
            if (live != confirmed.Registration || Parse(live, out _) is not { } candidate)
                return LaunchResult.Changed;
            reason = UninstallReason.FileInaccessible;
            using var target = ValidateTarget(candidate, token, out UninstallReason verificationReason);
            token.ThrowIfCancellationRequested();

            // Re-read after the file/context checks as well. Do not run a changed or unverified plan.
            reason = UninstallReason.RegistrationUnavailable;
            var rechecked = readRegistration(live.Id, token);
            token.ThrowIfCancellationRequested();
            if (rechecked is null) return LaunchResult.Changed;
            if (rechecked != live)
            {
                reason = UninstallReason.Changed;
                return LaunchResult.Changed;
            }
            if (target is null)
            {
                reason = verificationReason;
                return reason is UninstallReason.FileMissing ? LaunchResult.MissingFile : LaunchResult.Unverified;
            }
            if (Bind(candidate, target) != confirmed)
            {
                reason = UninstallReason.Changed;
                return LaunchResult.Changed;
            }

            // A target routed away from direct launch cannot inherit an unsuitable process token.
            if (target.WindowsHandoffReason != UninstallReason.None)
            {
                reason = target.WindowsHandoffReason;
                return LaunchResult.RequiresElevation;
            }

            var command = confirmed.CreateStartInfo();
            token.ThrowIfCancellationRequested();
            reason = UninstallReason.Other;
            dispatching = true;
            launch(command);
            reason = UninstallReason.None;
            return LaunchResult.Started;
        }
        catch (System.ComponentModel.Win32Exception ex) when (dispatching && ex.NativeErrorCode == 740)
        {
            // 740 on an asInvoker image can lead to a new inspection, never an automatic retry.
            reason = UninstallReason.WindowsMayNeedElevation;
            needsWindowsAfterDispatch = !confirmed.RequiresElevation;
            return LaunchResult.RequiresElevation;
        }
        catch (System.ComponentModel.Win32Exception ex) when (dispatching && ex.NativeErrorCode == 1223)
        {
            return LaunchResult.Cancelled;
        }
        catch (Exception) when (dispatching)
        {
            // A delegate could fail after starting the process. Cancellation cannot recall it.
            return LaunchResult.Failed;
        }
        catch (Exception ex) when (IsCheckFailure(ex) || ex is InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return LaunchResult.Unverified;
        }
    }

    private static InstalledAppUninstallPlan Bind(InstalledAppUninstallPlan plan, InstalledAppUninstallTarget target) =>
        plan with
        {
            TargetStamp = target.Stamp, RequiresElevation = target.RequiresElevation,
            RequiresAdministrator = target.RequiresAdministrator
        };

    private InstalledAppUninstallTarget? ValidateTarget(InstalledAppUninstallPlan candidate, CancellationToken token,
        out UninstallReason reason)
    {
        reason = UninstallReason.None;
        var target = DetailedCheck is { } detailed ? detailed(candidate, token, out reason) : checkTarget(candidate, token);
        if (target is not null)
        {
            if (reason == UninstallReason.None && (!candidate.RequiresMainProgram ||
                TryGetMainExecutable(candidate.Registration.DisplayIcon, candidate.FileName, out _)))
                return target;
            target.Dispose();
            if (reason == UninstallReason.None) reason = UninstallReason.UnknownInstallLocation;
        }
        // A failed verification does not prove absence. Prefer explicit access failures and
        // distinguish a missing leaf or ancestor only on a confirmed, live fixed volume.
        if (reason is UninstallReason.None or UninstallReason.FileMissing &&
            InstalledAppsUninstallVerification.ProbeMissingFile(candidate.FileName, token))
            reason = UninstallReason.FileMissing;
        else if (reason is UninstallReason.None or UninstallReason.FileMissing)
            reason = UninstallReason.Other;
        return null;
    }

    private static bool IsCheckFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or System.ComponentModel.Win32Exception;

    internal static void LaunchProcess(ProcessStartInfo startInfo)
    {
        using Process? process = Process.Start(startInfo);
        if (process is null) throw new InvalidOperationException("Process did not start.");
        // The uninstaller may detach, prompt, fail or be cancelled. Exiting is not success.
    }

    private InstalledAppUninstallPlan? Parse(InstalledAppUninstallRegistration registration, out UninstallReason reason)
    {
        reason = UninstallReason.RegistrationUntrusted;
        if (!Enum.IsDefined(registration.Id.Source)) return null;
        reason = UninstallReason.RegistrationUnavailable;
        if (registration.NoRemove.GetValueOrDefault() != 0 ||
            !InstalledAppsCatalog.IsVisible(registration.SystemComponent, registration.ParentKeyName, registration.ReleaseType) ||
            !IsSafeDisplay(registration.Name) ||
            (registration.Publisher is { Length: > 0 } publisher && !IsSafeDisplay(publisher)))
            return null;

        reason = UninstallReason.ProhibitedCommand;
        if (!TrySplitCommand(registration.UninstallString, out string image, out string tail, allowUnquotedSpaces: true) ||
            HasForbiddenShellSyntax(image) || HasUnsafeInteractiveArguments(tail)) return null;

        if (registration.WindowsInstaller is 1u)
        {
            if (!string.Equals(image, "msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(image, "msiexec", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(image, systemInstallerPath, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!TryUninstallProduct(tail, out Guid product) ||
                !Guid.TryParseExact(registration.Id.SubKey, "B", out Guid subKey) || subKey != product ||
                !IsCanonicalDrivePath(systemInstallerPath))
                return null;
            reason = UninstallReason.None;
            return new(registration, systemInstallerPath, product);
        }

        if (registration.WindowsInstaller.GetValueOrDefault() != 0 ||
            !IsCanonicalDrivePath(image) || IsBlockedExecutableName(image) ||
            !string.Equals(Path.GetExtension(image), ".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string directory = Path.GetDirectoryName(image)!;
        string imageName = Path.GetFileName(image);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length != 0 && (IsBelow(directory, windows) ||
            string.Equals(directory, windows, StringComparison.OrdinalIgnoreCase)))
            return null;

        reason = UninstallReason.UnsupportedCommand;
        if (!TryParseVendorInteractiveArguments(tail, out var args))
            return null;
        if (registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser &&
            args.Any(IsMachineScope))
        {
            reason = UninstallReason.ProhibitedCommand;
            return null;
        }

        string? cache = Path.GetPathRoot(systemInstallerPath) is { } systemRoot
            ? Path.Combine(systemRoot, "ProgramData", "Package Cache") : null;
        bool inCache = cache is not null && (IsBelow(directory, cache) || string.Equals(directory, cache, StringComparison.OrdinalIgnoreCase));
        if (inCache)
        {
            // Burn-style cache entrances are a separate, signed-only exception to the
            // install-directory rule, not an authorization for arbitrary ProgramData files.
            string cacheKey = directory.Length > cache!.Length ? directory[(cache.Length + 1)..] : "";
            if (!Guid.TryParseExact(cacheKey, "B", out var id) || id == Guid.Empty ||
                registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser ||
                (!LooksLikeUninstaller(imageName) && !args.Any(IsUninstallAction)))
            {
                reason = UninstallReason.TargetOutsideLocation;
                return null;
            }
            reason = UninstallReason.None;
            return new(registration, image, null, ProtectedRoot: cache)
            {
                VendorRoute = true, InteractiveArguments = tail, RequiresSignature = true
            };
        }

        if (directory.Length <= 3 || !IsCanonicalDrivePath(directory) ||
            !MatchesUninstallerIdentity(imageName) ||
            (IsGeneralMaintenanceExecutable(imageName) && !imageName.Equals("maintenancetool.exe", StringComparison.OrdinalIgnoreCase) &&
                !args.Any(IsUninstallAction)))
            return null;
        bool requiresMainProgram = false;
        if (!string.IsNullOrWhiteSpace(registration.InstallLocation))
        {
            string location = registration.InstallLocation.Trim().TrimEnd('\\');
            if (!IsCanonicalDrivePath(location) || programFilesRoots.Any(root =>
                string.Equals(root.TrimEnd('\\'), location, StringComparison.OrdinalIgnoreCase)))
            {
                reason = UninstallReason.UnknownInstallLocation;
                return null;
            }
            if (!IsInInstallDirectory(directory, location))
            {
                reason = UninstallReason.TargetOutsideLocation;
                return null;
            }
        }
        else if (!MatchesProductIdentity(Path.GetFileName(directory), registration))
        {
            // The immediate parent alone cannot locate this product. A full verifier must
            // establish the independent main-program binding before authorizing a launch.
            if (DetailedCheck is null)
            {
                reason = UninstallReason.UnknownInstallLocation;
                return null;
            }
            requiresMainProgram = true;
        }

        reason = UninstallReason.None;
        return new(registration, image, null)
        {
            VendorRoute = true,
            InteractiveArguments = tail,
            RequiresMainProgram = requiresMainProgram,
            RequiresSignature = string.IsNullOrWhiteSpace(registration.InstallLocation)
        };
    }

    // DisplayIcon is data, not a command. Interpret only a single executable path and,
    // optionally, its decimal resource index. A resource index cannot affect the file chosen.
    internal static bool TryGetMainExecutable(string? displayIcon, string uninstallPath, out string path)
    {
        path = "";
        if (displayIcon is null || !IsSafeDisplay(displayIcon) || !IsCanonicalDrivePath(uninstallPath))
            return false;

        string icon = displayIcon.Trim(' ');
        string image;
        string suffix;
        if (icon[0] == '"')
        {
            int close = icon.IndexOf('"', 1);
            if (close < 2) return false;
            image = icon[1..close];
            suffix = icon[(close + 1)..].Trim(' ');
        }
        else
        {
            int comma = icon.IndexOf(',');
            image = comma < 0 ? icon : icon[..comma].TrimEnd(' ');
            suffix = comma < 0 ? "" : icon[comma..];
            // Unquoted folder/file names can contain spaces, but never interpret a command
            // with an apparent executable/argument boundary as a DisplayIcon path.
            if (image.Contains(".exe ", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (suffix.Length != 0)
        {
            if (suffix[0] != ',') return false;
            string index = suffix[1..].Trim(' ');
            if (index.Length == 0 || !int.TryParse(index, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out _)) return false;
            // TryParse accepts trailing NULs in some formats; reject every non-digit explicitly.
            int start = index[0] is '-' or '+' ? 1 : 0;
            if (start == index.Length) return false;
            foreach (char digit in index.AsSpan(start))
                if (!char.IsAsciiDigit(digit)) return false;
        }
        if (!IsCanonicalDrivePath(image) || !Path.GetExtension(image).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(image, uninstallPath, StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(image) is not { } imageDirectory ||
            Path.GetDirectoryName(uninstallPath) is not { } uninstallDirectory ||
            !IsCanonicalDrivePath(uninstallDirectory) || !IsInInstallDirectory(imageDirectory, uninstallDirectory))
            return false;
        path = image;
        return true;
    }

    private static readonly HashSet<string> VendorInteractiveFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "/uninstall", "--uninstall", "-uninstall", "/u", "/uninst", "--system-level", "--allusers", "/allusers",
        "/removeonly", "-removeonly", "/modify", "--chrome", "--msedge", "--multi-install", "--user-level",
        "--verbose-logging"
    };

    // Known silent variants are refused before inspecting any external route. An unknown
    // token is not a silent token by definition, but it is never forwarded by this route.
    private static readonly HashSet<string> SilentFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "/s", "-s", "/silent", "-silent", "--silent", "/verysilent", "-verysilent", "--verysilent",
        "/quiet", "-quiet", "--quiet", "/qn", "-qn", "/qn+", "-qn+", "/qb", "/qb!", "/qb+",
        "/qr", "/q", "-q", "/passive", "-passive", "--passive", "/unattended", "-unattended",
        "--unattended", "/norestartprompt", "--no-ui", "--noui", "/noconfirm", "--noconfirm",
        "--no-confirm", "--non-interactive", "--noninteractive", "--headless",
        // Chromium explicitly skips its uninstall UI with this switch. The native
        // AppWiz fallback uses the original registration, so it must also reject it.
        "--force-uninstall"
    };

    internal static bool HasForbiddenShellSyntax(string value) => value.AsSpan().ContainsAny("&|<>^%;`!".AsSpan());

    internal static bool HasUnsafeInteractiveArguments(string value) =>
        HasForbiddenShellSyntax(value) || value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Any(token =>
        {
            var part = token.Trim('"', '\'');
            int separator = part.AsSpan().IndexOfAny('=', ':');
            return SilentFlags.Contains(separator < 0 ? part : part[..separator]);
        });

    internal static bool TryParseVendorInteractiveArguments(string value, out string[] arguments)
    {
        arguments = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return arguments.Length <= 12 && arguments.All(VendorInteractiveFlags.Contains) &&
            arguments.Distinct(StringComparer.OrdinalIgnoreCase).Count() == arguments.Length;
    }

    internal static bool IsBlockedExecutableName(string file) =>
        Path.GetFileNameWithoutExtension(file).ToUpperInvariant() is
            "CMD" or "COMMAND" or "POWERSHELL" or "POWERSHELL_ISE" or "PWSH" or "WSCRIPT" or "CSCRIPT" or "MSHTA" or
            "RUNDLL32" or "REGSVR32" or "SCHTASKS" or "BITSADMIN" or "CERTUTIL" or "MSIEXEC" or "REG" or "CONTROL" or
            "EXPLORER" or "MMC" or "FORFILES" or "MSBUILD" or "INSTALLUTIL" or "REGASM" or "REGSVCS" or
            "PYTHON" or "PYTHONW" or "NODE" or "DOTNET" or "BASH" or "WSL" or "SH";

    private static bool IsUninstallAction(string argument) => argument.ToLowerInvariant() is
        "/uninstall" or "--uninstall" or "-uninstall" or "/u" or "/uninst" or
        "/removeonly" or "-removeonly" or "/modify";

    internal static bool IsMachineScope(string argument) =>
        argument.ToLowerInvariant() is "--system-level" or "--allusers" or "/allusers";

    internal static bool IsGeneralMaintenanceExecutable(string name) =>
        name.ToLowerInvariant() is "setup.exe" or "installer.exe" or "maintenancetool.exe" or "update.exe";

    internal static bool MatchesUninstallerIdentity(string name) =>
        LooksLikeUninstaller(name) || IsGeneralMaintenanceExecutable(name);

    internal static bool MatchesProductIdentity(string name, InstalledAppUninstallRegistration registration)
    {
        string? normalized = NormalizeProductIdentity(name);
        if (normalized is null)
            return false;

        bool Matches(string candidate) =>
            string.Equals(normalized, NormalizeProductIdentity(candidate), StringComparison.OrdinalIgnoreCase);
        if (Matches(registration.Id.SubKey) || Matches(registration.Name))
            return true;

        // Some displays append a version (e.g. "Product 3.12.7"); do not remove arbitrary
        // qualifiers, edition names, a single product number, or a partial word.
        string display = registration.Name.Trim();
        int separator = display.LastIndexOf(' ');
        if (separator <= 0)
            return false;
        string[] version = display[(separator + 1)..].Split('.');
        return version.Length >= 2 && version.All(part => part.Length != 0 && part.All(char.IsAsciiDigit)) &&
            Matches(display[..separator]);
    }

    internal static string? NormalizeProductIdentity(string name)
    {
        if (!IsSafeDisplay(name))
            return null;
        var normalized = new StringBuilder(name.Length);
        foreach (Rune rune in name.Trim().EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
                normalized.Append(rune.ToString());
            else if (rune.Value is not (' ' or '-' or '_' or '.'))
                return null;
        }
        return normalized.Length >= 2 ? normalized.ToString() : null;
    }

    internal static bool LooksLikeUninstaller(string name)
    {
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            name[..^4].Contains("uninst", StringComparison.OrdinalIgnoreCase))
            return true;
        // Inno Setup's numbered stand-alone uninstallers.
        return name.Length == 12 && name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiDigit(name[5]) && char.IsAsciiDigit(name[6]) && char.IsAsciiDigit(name[7]);
    }

    internal static bool IsCanonicalDrivePath(string path)
    {
        if (path.Length is < 4 or > 1024 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).ContainsAny("/:*?\"<>|%~") || !IsSafeDisplay(path))
            return false;
        foreach (string component in path[3..].Split('\\'))
        {
            if (component.Length == 0 || component.EndsWith(' ') || component.EndsWith('.') ||
                component.StartsWith(' ') || Path.GetFileNameWithoutExtension(component) is "" ||
                IsDeviceName(component.Split('.')[0]))
                return false;
        }
        return string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDeviceName(string name)
    {
        string upper = name.TrimEnd(' ').ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) ||
             upper.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(upper[3]));
    }

    private static bool IsBelow(string child, string parent) =>
        child.Length > parent.Length + 1 && child[parent.Length] == '\\' &&
        child.StartsWith(parent, StringComparison.OrdinalIgnoreCase);

    internal static bool IsInInstallDirectory(string directory, string location) =>
        string.Equals(directory, location, StringComparison.OrdinalIgnoreCase) ||
        (IsBelow(directory, location) && directory.AsSpan(location.Length).Count('\\') <= 3);

    private static bool IsSafeDisplay(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024) return false;
        foreach (Rune rune in text.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        return true;
    }

    internal static bool TrySplitCommand(string? raw, out string image, out string tail, bool allowUnquotedSpaces = false)
    {
        image = tail = "";
        if (raw is null || raw.Length > 1024 ||
            !IsSafeDisplay(raw.Replace('\t', ' ')))
            return false;
        string command = raw.Trim(' ', '\t');
        if (command[0] == '"')
        {
            int last = command.IndexOf('"', 1);
            if (last < 2 || (last + 1 < command.Length && command[last + 1] is not (' ' or '\t'))) return false;
            image = command[1..last];
            tail = command[(last + 1)..].Trim(' ', '\t');
            return true;
        }
        int space = command.AsSpan().IndexOfAny(' ', '\t');
        image = space < 0 ? command : command[..space];
        tail = space < 0 ? "" : command[(space + 1)..].Trim(' ', '\t');
        // Direct CreateProcess receives an explicit application path. A legacy unquoted
        // registry string may be recognized there only, without inheriting the ambiguous
        // interpretation that Windows Shell could make of the same raw command.
        if (allowUnquotedSpaces && space >= 0 && Path.GetExtension(image).Length == 0 &&
            image.Length > 3 && char.IsAsciiLetter(image[0]) && image[1..3] == ":\\")
        {
            for (int i = space + 1; i <= command.Length - 4; ++i)
            {
                if (!command.AsSpan(i, 4).Equals(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                int end = i + 4;
                if (end < command.Length && command[end] is not (' ' or '\t')) continue;
                if (!IsCanonicalDrivePath(command[..end])) return false;
                image = command[..end];
                tail = command[end..].Trim(' ', '\t');
                break;
            }
        }
        return !image.Contains('"');
    }

    private static bool TryUninstallProduct(string tail, out Guid product)
    {
        product = default;
        if (tail.Length < 40 || tail[0] != '/' || tail[1] is not ('x' or 'X' or 'i' or 'I'))
            return false;
        string argument = tail[2..].TrimStart(' ', '\t');
        if (argument.Length == 40 && argument[0] == '"' && argument[^1] == '"')
            argument = argument[1..^1];
        // Use exact brace form and reject every other argument, property, transform or action.
        return argument.Length == 38 && Guid.TryParseExact(argument, "B", out product) && product != Guid.Empty;
    }
}
