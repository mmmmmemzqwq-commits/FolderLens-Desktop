using System.Text.Json;
using FolderLens;
using Source = FolderLens.InstalledAppsCatalog.CatalogSource;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        CheckDirectRecognition();
        CheckPinnedCurrentUser();
        CheckVersionedMainProgram();
        CheckElevatedVendor();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var fixture = new FixtureBackend();
        using var session = new DesktopUninstallSession(fixture);
        int settingsCalls = 0, exit = 1;
        using var form = new PilotClassicUninstallForm(session, () => settingsCalls++);
        form.Shown += async (_, _) =>
        {
            try
            {
                var rows = Find<ListView>(form, "PilotUninstallRows");
                var filter = Find<TextBox>(form, "PilotUninstallFilter");
                var refresh = Find<Button>(form, "PilotUninstallRefresh");
                var uninstall = Find<Button>(form, "PilotUninstallAction");
                var check = Find<Button>(form, "PilotUninstallCheck");
                var settings = Find<Button>(form, "PilotUninstallSettings");
                var status = Find<Label>(form, "PilotUninstallStatus");
                var details = Find<TextBox>(form, "PilotUninstallDetails");
                await Until(() => rows.Items.Count == 3 && refresh.Enabled, "list");
                Require(!uninstall.Visible && !check.Visible, "no action before user selects a row");
                Require(Find<TextBox>(form, "PilotUninstallNotes").Text.Contains("夹具"), "notes stay separate from selection");
                Select(rows, "Docs fixture");
                await Until(() => uninstall.Enabled, "verified cross-drive vendor");
                Require(details.Text.Contains(FixtureBackend.VendorPath) && details.Text.Contains("所有用户（/allusers）"), "exact vendor path and argv disclosure");
                await ExerciseConfirmation(uninstall, dialog =>
                {
                    ConfirmText(dialog, FixtureBackend.VendorPath, "/allusers");
                    Find<Button>(dialog, "PilotUninstallConfirmCancel").PerformClick();
                });
                await Until(() => status.Text.Contains("已取消") && uninstall.Enabled, "cancelled and a fresh verification");
                Require(fixture.Sends == 0, "confirmation cancel cannot submit");
                Console.WriteLine("PASS classic confirmation shows cross-drive path and scope; Cancel is default and sends nothing");

                Select(rows, "Admin fixture");
                await Until(() => uninstall.Enabled && details.Text.Contains("管理员确认"), "confirmed Windows upgrade");
                await ExerciseConfirmation(uninstall, dialog =>
                {
                    ConfirmText(dialog, FixtureBackend.AdminPath, "管理员确认");
                    // A UI event queued before approval must revoke even if a modal result races it.
                    filter.Text = "Broken fixture";
                    dialog.DialogResult = DialogResult.OK;
                });
                await Until(() => rows.Items.Count == 1 && !uninstall.Visible, "filter revoked stale modal");
                Require(fixture.Sends == 0, "stale confirmation cannot submit");
                Select(rows, "Broken fixture");
                await Until(() => details.Text.Contains(FixtureBackend.MissingPath), "missing exact path");
                Require(status.Text.Contains("修复") && !uninstall.Visible && !check.Visible && settingsCalls == 0,
                    "broken file is not executable and never auto-opens settings");
                Console.WriteLine("PASS classic filter invalidates an open Windows confirmation; missing target is never sent");

                filter.Clear();
                await Until(() => rows.Items.Count == 3, "clear filter");
                Select(rows, "Admin fixture");
                await Until(() => uninstall.Enabled && details.Text.Contains("管理员确认"), "fresh Windows decision");
                await ExerciseConfirmation(uninstall, dialog =>
                {
                    ConfirmText(dialog, FixtureBackend.AdminPath, "管理员确认");
                    Find<Button>(dialog, "PilotUninstallConfirmOK").PerformClick();
                });
                uninstall.PerformClick(); // no second send while the original receipt is pending
                await Until(() => check.Enabled && status.Text.Contains("发出卸载请求"), "Windows request receipt");
                Require(fixture.Sends == 1 && fixture.Submitted?.Name == "Admin fixture" && fixture.Owner == form.Handle &&
                    !uninstall.Visible, "exact selected registration, exact owner and only one request");
                check.PerformClick();
                await Until(() => status.Text == "原安装登记仍在。", "still present");
                fixture.Result = RegistrationRemovalStatus.RegistrationRemoved;
                check.PerformClick();
                await Until(() => status.Text == "原安装登记已移除。", "removed");
                Require(fixture.Checks == 2 && fixture.Sends == 1, "checking changes only the observed original-record result");
                Console.WriteLine("PASS classic native approval submits once through shared session; checks present then removed");

                refresh.PerformClick();
                await Until(() => rows.Items.Count == 3 && refresh.Enabled, "refresh");
                Select(rows, "Admin fixture");
                await Until(() => check.Enabled, "attempt survives refresh by original installation record");
                Require(!uninstall.Visible && fixture.Sends == 1 && settingsCalls == 0, "refresh never retries a submitted action");
                settings.PerformClick();
                Require(settingsCalls == 1, "Settings opens only on explicit action");
                exit = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { form.Close(); }
        };
        Application.Run(form);
        if (exit != 0) return exit;
        // The classic tool borrows rather than disposes the desktop host's session.
        _ = session.ExecuteAsync("apps.list", JsonSerializer.SerializeToElement(new { }), 0, CancellationToken.None)
            .GetAwaiter().GetResult();
        Console.WriteLine("PASS classic window closes without disposing the shared session");
        return 0;
    }

    private static void CheckDirectRecognition()
    {
        const string location = @"D:\Portable Apps\Example";
        const string image = location + @"\126.1\Installer\setup.exe";
        const string product = "{A3952E85-4CA4-4C9C-8EEC-EFD71BC2B76D}";
        string msi = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var user = new InstalledAppUninstallRegistration(new(Source.CurrentUser, "Example"), "中文登记", null,
            $"\"{image}\" --chrome --uninstall --verbose-logging", location + "\\", null, null, null, null, null);
        var live = user;
        string stamp = "fixture-image-A";
        int starts = 0;
        System.Diagnostics.ProcessStartInfo? started = null;
        var service = new InstalledAppsUninstallService((id, _) => id == live.Id ? live : null,
            (plan, _) => new(stamp), info => { started = info; starts++; }, msi, []);
        var result = service.Inspect(live, default);
        Require(result is { State: UninstallAvailability.Ready, TargetPath: image, Plan: { } },
            "HKCU, localized registration and two-level setup bound to explicit interactive uninstall");
        Require(service.Start(result.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Started &&
            started is { UseShellExecute: false, FileName: image } &&
            started.ArgumentList.SequenceEqual(["--chrome", "--uninstall", "--verbose-logging"]),
            "direct route hands only individual verified tokens to CreateProcess");
        stamp = "changed";
        Require(service.Start(result.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed && starts == 1,
            "changed target identity is never launched");
        live = user with { UninstallString = image + " --uninstall" };
        Require(service.Inspect(live, default).Plan is { FileName: image },
            "unquoted spaced path is only accepted as an explicit direct process image");

        foreach (string bad in new[] { "/s", "/silent", "/VERYSILENT", "/quiet", "/qn", "/passive", "--silent",
            "--quiet", "\"/S\"", "--force-uninstall", "--uninstall & echo", "--uninstall;other" })
        {
            live = user with { UninstallString = $"\"{image}\" --uninstall {bad}" };
            Require(service.Inspect(live, default).Plan is null, "silent or shell syntax blocked: " + bad);
        }
        foreach (string host in new[] { "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "rundll32",
            "regsvr32", "schtasks", "bitsadmin", "certutil" })
        {
            live = user with { UninstallString = $"\"{location}\\{host}.exe\" --uninstall" };
            Require(service.Inspect(live, default).Plan is null, "proxy host blocked: " + host);
        }
        live = user with { UninstallString = @"\\server\app\uninstall.exe /uninstall" };
        Require(service.Inspect(live, default).Plan is null, "network images cannot be opened");
        live = user with { UninstallString = $"\"{location}\\1\\2\\3\\4\\uninstall.exe\"" };
        Require(service.Inspect(live, default).Plan is null, "uninstaller deeper than three levels");
        string cache = Path.Combine(Path.GetPathRoot(msi)!, "ProgramData", "Package Cache");
        string cached = Path.Combine(cache, product, "Vendor-Installer-x64.exe");
        live = user with { Id = new(Source.LocalMachine64, "Example"), UninstallString = $"\"{cached}\" /uninstall" };
        Require(service.Inspect(live, default).Plan is { RequiresSignature: true, ProtectedRoot: not null },
            "a protected GUID-scoped package cache supports signed maintenance executables");
        live = live with { UninstallString = $"\"{Path.Combine(cache, "not-a-product", "uninstall.exe")}\"" };
        Require(service.Inspect(live, default).Plan is null, "no arbitrary cache subdirectory");

        foreach (string command in new[] { "msiexec /I" + product, "MSIEXEC.EXE /X \"" + product + "\"" })
        {
            live = user with { Id = new(Source.CurrentUser, product), UninstallString = command, WindowsInstaller = 1 };
            Require(service.Inspect(live, default).Plan is { } plan &&
                plan.CreateStartInfo().FileName == msi &&
                plan.CreateStartInfo().ArgumentList.SequenceEqual(["/x", product, "/qf", "/norestart"]),
                "bound MSI uses only fixed interactive Windows Installer command");
        }
        Console.WriteLine("PASS HKCU interactive direct plans, three-level limit, blocklist and fixed MSI arguments");
    }

    private static void CheckPinnedCurrentUser()
    {
        string root = Path.Join(AppContext.BaseDirectory, "folderlens-pinned-uninstall-" + Guid.NewGuid().ToString("N"));
        string directory = Directory.CreateDirectory(Path.Join(root, "App", "1.2", "Installer")).FullName;
        string source = Path.Combine(AppContext.BaseDirectory, "PilotClassicUninstallAcceptance.exe");
        string image = Path.Join(directory, "setup.exe");
        try
        {
            File.Copy(source, image);
            var live = new InstalledAppUninstallRegistration(new(Source.CurrentUser, "Example"), "中文登记", "不同文字",
                $"\"{image}\" --uninstall", Path.Join(root, "App"), null, null, null, null, null);
            bool standardUser = true;
            InstalledAppsUninstallVerification.VerifiedSigner? signer = null;
            int dispatches = 0;
            var service = InstalledAppsUninstallService.CreateWithDetailedVerification((_, _) => live,
                (InstalledAppUninstallPlan plan, CancellationToken token, out UninstallReason reason) =>
                    InstalledAppsUninstallVerification.OpenValidatedTarget(plan, token, (_, _) => false,
                        (_, _) => signer, () => standardUser, out reason),
                info =>
                {
                    Require(info.FileName == image && !info.UseShellExecute &&
                        info.ArgumentList.SequenceEqual(["--uninstall"]), "test dispatch must preserve bound target");
                    try
                    {
                        using var writable = File.Open(image, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        throw new InvalidOperationException("writer opened a pinned file");
                    }
                    catch (IOException) { }
                    dispatches++;
                }, Path.Combine(Environment.SystemDirectory, "msiexec.exe"), []);
            var unsigned = service.Inspect(live, default);
            Require(unsigned is { State: UninstallAvailability.Ready, Signature: null, Plan: not null },
                "unsigned but pinned HKCU executable on fixed NTFS at standard integrity: " + unsigned.Reason);
            Require(InstalledAppsUninstallVerification.OpenValidatedTarget(unsigned.Plan! with { RequiresSignature = true },
                default, (_, _) => false, (_, _) => null, () => true, out UninstallReason signatureReason) is null &&
                signatureReason == UninstallReason.SignatureUnverified, "signed-only policy must reject unsigned bytes");
            Require(service.Start(unsigned.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Started && dispatches == 1,
                "the file must be pinned across dispatch");
            standardUser = false;
            Require(service.Inspect(live, default).Reason == UninstallReason.RequiresStandardUser &&
                service.Start(unsigned.Plan!, default) == InstalledAppsUninstallService.LaunchResult.RequiresElevation && dispatches == 1,
                "do not inherit an elevated host process token");
            standardUser = true;
            signer = new("Actual Verification Org", new('A', 64));
            var signed = service.Inspect(live, default);
            Require(signed is { State: UninstallAvailability.Ready, Signature: "Actual Verification Org" },
                "report trusted signing organization; never compare it to the localized registration");
            Require(service.Start(unsigned.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed && dispatches == 1,
                "a new signing identity also invalidates the first confirmation");
            signer = null;
            using (var changed = File.Open(image, FileMode.Append, FileAccess.Write, FileShare.Read)) changed.WriteByte(1);
            Require(service.Start(unsigned.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed && dispatches == 1,
                "hash change of the same file invalidated the first confirmation");
            string hardLink = Path.Join(directory, "alias.exe");
            Require(CreateHardLinkW(hardLink, image, 0), "make an isolated NTFS hardlink");
            Require(service.Inspect(live, default) is { State: UninstallAvailability.Unverified },
                "an image with another hardlink is not a verified uninstall file");

            string renamedProxy = Path.Join(directory, "uninstall.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), renamedProxy);
            live = live with { UninstallString = $"\"{renamedProxy}\" /uninstall" };
            signer = new("Microsoft Corporation", new('B', 64));
            Require(service.Inspect(live, default) is { State: not UninstallAvailability.Ready },
                "renaming a built-in interpreter must not make it a verified uninstaller");
            Console.WriteLine("PASS unsigned/signed HKCU pin, hash revalidation, signer disclosure, hardlink and renamed interpreter");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void CheckVersionedMainProgram()
    {
        const string product = "RegionalVendorDashboardLauncher";
        const string oldProduct = "PilotClassicUninstallAcceptance";
        string root = Path.Join(AppContext.BaseDirectory, "folderlens-inferred-uninstall-" + Guid.NewGuid().ToString("N"));
        string directory = Directory.CreateDirectory(Path.Join(root, product)).FullName;
        string versioned = Directory.CreateDirectory(Path.Join(directory, "5.0.9.6065")).FullName;
        string image = Path.Join(directory, "Uninstall.exe");
        string main = Path.Join(versioned, product + ".exe");
        string junction = Path.Join(directory, "AliasedVersion");
        try
        {
            byte[] fixture = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, oldProduct + ".exe"));
            File.WriteAllBytes(image, fixture);
            // The synthetic PE's embedded version strings distinguish the main app from
            // its uninstaller, independent of the localized registry display name.
            byte[] originalLeaf = System.Text.Encoding.Unicode.GetBytes(oldProduct + ".dll");
            byte[] validLeaf = System.Text.Encoding.Unicode.GetBytes(product + ".exe");
            ReplaceAll(originalLeaf, validLeaf);
            byte[] originalProduct = System.Text.Encoding.Unicode.GetBytes(oldProduct);
            byte[] validProduct = System.Text.Encoding.Unicode.GetBytes(product);
            ReplaceAll(originalProduct, validProduct);
            File.WriteAllBytes(main, fixture);

            var registration = new InstalledAppUninstallRegistration(new(Source.LocalMachine64, "unrelated-id"), "区域应用", "示例厂商",
                $"\"{image}\" /uninstall", null, null, null, null, null, null) { DisplayIcon = $"\"{main}\",0" };
            var live = registration;
            bool differentSigner = false;
            var service = InstalledAppsUninstallService.CreateWithDetailedVerification(
                (id, _) => id == live.Id ? live : null,
                (InstalledAppUninstallPlan plan, CancellationToken token, out UninstallReason reason) =>
                    InstalledAppsUninstallVerification.OpenValidatedTarget(plan, token, (_, _) => true,
                        (path, _) => new("Fixture Signer", new(path == main && differentSigner ? 'B' : 'A', 64)),
                        () => true, out reason),
                _ => throw new InvalidOperationException("must not execute either fixture"),
                Path.Join(Environment.SystemDirectory, "msiexec.exe"), []);
            var ready = service.Inspect(live, default);
            Require(ready is { State: UninstallAvailability.Ready, Plan.RequiresElevation: false },
                "a versioned main PE in the same pinned product tree corroborates the signed uninstaller: " + ready.Reason);
            differentSigner = true;
            Require(service.Inspect(live, default).Reason == UninstallReason.SignerMismatch,
                "the alternate main program cannot be corroborated by a different signing identity");
            differentSigner = false;
            using (var changed = File.Open(main, FileMode.Append, FileAccess.Write, FileShare.Read))
                changed.WriteByte(1);
            Require(service.Start(ready.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed,
                "changing only the versioned main program rejects the old confirmation");

            live = registration with { DisplayIcon = Path.Join(root, product + ".exe") };
            Require(service.Inspect(live, default).Plan is null, "an icon witness outside the product tree cannot authorize uninstall");

            var make = new System.Diagnostics.ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-CommandWithArgs",
                "New-Item -ItemType Junction -Path $args[0] -Target $args[1] -ErrorAction Stop | Out-Null", junction, versioned })
                make.ArgumentList.Add(arg);
            using (var child = System.Diagnostics.Process.Start(make) ?? throw new IOException("Could not start junction fixture"))
                Require(child.WaitForExit(10000) && child.ExitCode == 0 &&
                    File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint), "fixture contains a real NTFS junction");
            live = registration with { DisplayIcon = Path.Join(junction, product + ".exe") };
            Require(service.Inspect(live, default).Reason == UninstallReason.MainProgramUnverified,
                "reject a redirected version directory even when its target is the original main program");
            Console.WriteLine("PASS nested main executable corroborates a localized signed vendor; signer, identity, outside paths and reparse points still fail closed");

            void ReplaceAll(byte[] from, byte[] to)
            {
                Require(from.Length == to.Length, "fixture must keep PE resource lengths unchanged");
                int total = 0;
                for (int offset = 0; offset <= fixture.Length - from.Length;)
                {
                    int index = fixture.AsSpan(offset).IndexOf(from);
                    if (index < 0) break;
                    to.CopyTo(fixture, offset + index);
                    offset += index + from.Length;
                    total++;
                }
                Require(total != 0, "expected the test PE to supply version metadata");
            }
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckElevatedVendor()
    {
        string root = Path.Join(AppContext.BaseDirectory, "folderlens-uac-uninstall-" + Guid.NewGuid().ToString("N"));
        string first = Directory.CreateDirectory(Path.Join(root, "AppA")).FullName;
        string second = Directory.CreateDirectory(Path.Join(root, "AppB")).FullName;
        string image = Path.Join(second, "uninstall.exe");
        try
        {
            byte[] fixture = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "PilotClassicUninstallAcceptance.exe"));
            byte[] current = System.Text.Encoding.UTF8.GetBytes("<requestedExecutionLevel level=\"asInvoker\" uiAccess=\"false\"/>");
            byte[] elevated = System.Text.Encoding.UTF8.GetBytes("<requestedExecutionLevel level=\"requireAdministrator\"/>");
            int offset = fixture.AsSpan().IndexOf(current);
            Require(offset >= 0 && elevated.Length <= current.Length, "fixture contains the embedded Windows manifest");
            var manifestSlot = fixture.AsSpan(offset, current.Length);
            manifestSlot.Fill((byte)' ');
            elevated.CopyTo(manifestSlot);
            File.WriteAllBytes(image, fixture);

            string dependency = Path.Join(second, "support.dll");
            File.WriteAllText(dependency, "synthetic, never loaded");
            var registration = new InstalledAppUninstallRegistration(new(Source.LocalMachine64, "SameNameB"), "同名软件", "发行者 B",
                $"\"{image}\" /uninstall", second, null, null, null, null, null);
            var other = registration with { Id = new(Source.LocalMachine32, "SameNameA"), Publisher = "发行者 A",
                InstallLocation = first, UninstallString = $"\"{Path.Join(first, "uninstall.exe")}\" /uninstall" };
            bool standardProcess = true, machineKeyProtected = true, dependencyProtected = true;
            InstalledAppsUninstallVerification.VerifiedSigner? signer = new("Fixture Signing Organization", new('C', 64));
            int? launchError = null;
            var reads = new List<InstalledAppRegistrationId>();
            var dispatches = new List<System.Diagnostics.ProcessStartInfo>();
            var service = InstalledAppsUninstallService.CreateWithDetailedVerification(
                (id, _) =>
                {
                    reads.Add(id);
                    return id == registration.Id ? registration : id == other.Id ? other : null;
                },
                (InstalledAppUninstallPlan plan, CancellationToken token, out UninstallReason reason) =>
                    InstalledAppsUninstallVerification.OpenValidatedTarget(plan, token, (_, _) => true,
                        (_, _) => signer, () => standardProcess, out reason, (_, _) => machineKeyProtected,
                        (handle, _) => dependencyProtected || LocalHandlePath.GetCanonicalPath(handle) != dependency),
                info =>
                {
                    dispatches.Add(info);
                    if (launchError is { } code) throw new System.ComponentModel.Win32Exception(code);
                }, Path.Combine(Environment.SystemDirectory, "msiexec.exe"), []);
            var verified = service.Inspect(registration, default);
            Require(verified is { State: UninstallAvailability.Ready, Plan: { RequiresElevation: true }, Signature: "Fixture Signing Organization" },
                "the signed requireAdministrator machine entry uses its exact selected direct route: " + verified.Reason);
            Require(service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Started &&
                dispatches is [{ UseShellExecute: true, Verb: "runas", FileName: var dispatched, WorkingDirectory: var working }] &&
                dispatched == image && working == second && dispatches[0].Arguments.Length == 0 &&
                dispatches[0].ArgumentList.SequenceEqual(["/uninstall"]) && reads.All(id => id == registration.Id),
                "only the chosen key and pinned image are dispatched through the Windows UAC route");
            standardProcess = false;
            Require(service.Start(verified.Plan!, default) != InstalledAppsUninstallService.LaunchResult.Started &&
                dispatches.Count == 1, "an already elevated host cannot broker uninstall");
            standardProcess = true;
            machineKeyProtected = false;
            Require(service.Inspect(registration, default).Reason == UninstallReason.ElevationProtectionUnverified,
                "a signed image is not elevation authority if the exact HKLM registration is writable");
            machineKeyProtected = true;
            dependencyProtected = false;
            Require(service.Inspect(registration, default).Reason == UninstallReason.ElevationProtectionUnverified &&
                service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Unverified &&
                dispatches.Count == 1, "a writable dependency also blocks an already confirmed launch");
            dependencyProtected = true;
            signer = null;
            Require(service.Inspect(registration, default).Reason == UninstallReason.ElevationProtectionUnverified,
                "an unsigned image never enters the elevation route");
            signer = new("Fixture Signing Organization", new('C', 64));
            var exactRegistration = registration;
            registration = registration with { Id = new(Source.CurrentUser, "SameNameB") };
            Require(service.Inspect(registration, default).Reason == UninstallReason.ProhibitedCommand,
                "the signed equivalent HKCU entry cannot prompt for elevation");
            registration = exactRegistration with { Publisher = "Changed after confirmation" };
            Require(service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed &&
                dispatches.Count == 1, "a changed exact registration invalidates approval before dispatch");
            registration = exactRegistration;

            Require(CreateHardLinkW(Path.Join(second, "other-support.dll"), dependency, 0) &&
                service.Inspect(registration, default).Reason == UninstallReason.ElevationProtectionUnverified,
                "the elevated product tree refuses aliases to its dependencies");
            File.Delete(Path.Join(second, "other-support.dll"));
            string junction = Path.Join(second, "linked-dependency");
            try
            {
                var make = new System.Diagnostics.ProcessStartInfo("pwsh.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true
                };
                foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-CommandWithArgs",
                    "New-Item -ItemType Junction -Path $args[0] -Target $args[1] -ErrorAction Stop | Out-Null", junction, first })
                    make.ArgumentList.Add(argument);
                using var child = System.Diagnostics.Process.Start(make) ?? throw new IOException("Junction fixture did not start.");
                Require(child.WaitForExit(10000) && child.ExitCode == 0 &&
                    File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint), "fixture is a real NTFS junction");
                Require(service.Inspect(registration, default).Reason == UninstallReason.ElevationProtectionUnverified &&
                    service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Unverified &&
                    dispatches.Count == 1, "reparse points in the product tree prevent elevated dispatch");
            }
            finally
            {
                // Unlink the isolated fixture before walking the parent tree.
                if (Directory.Exists(junction)) Directory.Delete(junction);
            }
            launchError = 1223;
            Require(service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Cancelled &&
                dispatches.Count == 2, "native UAC cancellation is distinct and does not retry");
            launchError = 740;
            Require(service.StartWithDispatchAssessment(verified.Plan!, default, out _, out bool needsWindows) ==
                InstalledAppsUninstallService.LaunchResult.RequiresElevation && !needsWindows && dispatches.Count == 3,
                "740 on this route does not authorize a retry or probe a different destination");
            launchError = null;
            using (var changed = File.Open(image, FileMode.Append, FileAccess.Write, FileShare.Read)) changed.WriteByte(1);
            Require(service.Start(verified.Plan!, default) == InstalledAppsUninstallService.LaunchResult.Changed &&
                dispatches.Count == 3, "a different hash of the pinned image invalidates approval");
            manifestSlot.Fill((byte)' ');
            System.Text.Encoding.UTF8.GetBytes("<requestedExecutionLevel level=\"highestAvailable\"/>").CopyTo(manifestSlot);
            File.WriteAllBytes(image, fixture);
            var highest = service.Inspect(registration, default);
            Require(highest.Plan is { RequiresElevation: true, RequiresAdministrator: false } &&
                service.Start(highest.Plan, default) == InstalledAppsUninstallService.LaunchResult.Started &&
                dispatches.Count == 4 && dispatches[3] is { UseShellExecute: true, Verb: "open" },
                "highestAvailable goes through ShellExecute, but Windows honors the manifest rather than forcing runas");
            manifestSlot.Fill((byte)' ');
            System.Text.Encoding.UTF8.GetBytes("<requestedExecutionLevel level=\"unknown\"/>").CopyTo(manifestSlot);
            File.WriteAllBytes(image, fixture);
            Require(service.Inspect(registration, default) is
                { State: UninstallAvailability.WindowsHandoff, Plan: null, Reason: UninstallReason.ExecutionLevelUnverified } &&
                dispatches.Count == 4, "unrecognized execution level cannot become an elevated direct plan");
            Console.WriteLine("PASS signed machine vendor elevation uses exact selected subkey, bounded protected tree and inert UAC dispatch; cancellations and changes never retry");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint attributes);

    private static async Task ExerciseConfirmation(Button start, Action<Form> drive)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = new System.Windows.Forms.Timer { Interval = 20 };
        timer.Tick += (_, _) =>
        {
            if (Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Name == "PilotUninstallConfirm") is not { Visible: true } dialog)
                return;
            timer.Stop();
            try { drive(dialog); finished.TrySetResult(); }
            catch (Exception error) { dialog.DialogResult = DialogResult.Cancel; finished.TrySetException(error); }
        };
        timer.Start();
        start.PerformClick();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static void ConfirmText(Form dialog, string path, string fragment)
    {
        var cancel = Find<Button>(dialog, "PilotUninstallConfirmCancel");
        Require(dialog.CancelButton == cancel && dialog.AcceptButton == cancel, "default and escape both cancel");
        var body = Find<TextBox>(dialog, "PilotUninstallConfirmDetails");
        Require(body.Visible && body.Text.Contains(path) && body.Text.Contains(fragment), "confirmation is of the selected exact target");
    }

    private static void Select(ListView rows, string name)
    {
        foreach (ListViewItem item in rows.Items)
            if (item.Selected && item.Text != name) item.Selected = false;
        var target = rows.Items.Cast<ListViewItem>().Single(i => i.Text == name);
        target.Selected = true;
    }

    private static async Task Until(Func<bool> predicate, string title)
    {
        long end = Environment.TickCount64 + 6000;
        while (!predicate())
        {
            if (Environment.TickCount64 >= end) throw new TimeoutException(title);
            await Task.Delay(20);
        }
    }

    private static T Find<T>(Control panel, string name) where T : Control =>
        (T)panel.Controls.Find(name, searchAllChildren: true).Single();

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private sealed class FixtureBackend : IPilotUninstallBackend
    {
        internal const string VendorPath = @"H:\Mock cross\Uninstall Docs.exe";
        internal const string AdminPath = @"H:\Mock app\Uninstall Admin.exe";
        internal const string MissingPath = @"H:\Mock absent\Uninstall Broken.exe";
        private readonly InstalledAppUninstallRegistration _vendor = Make("Docs fixture", VendorPath);
        private readonly InstalledAppUninstallRegistration _admin = Make("Admin fixture", AdminPath);
        private readonly InstalledAppUninstallRegistration _missing = Make("Broken fixture", MissingPath);
        internal int Sends, Checks;
        internal nint Owner;
        internal InstalledAppUninstallRegistration? Submitted;
        internal volatile RegistrationRemovalStatus Result = RegistrationRemovalStatus.StillRegistered;

        public InstalledInventory List(CancellationToken token) => new(
            new[] { _vendor, _admin, _missing }.Select(r => new InstalledApp(r.Name, "Test Publisher", 1250, "Synthetic source")
            { RegistrationId = r.Id, UninstallRegistration = r }).ToArray(), ["夹具清单提示"]);

        public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration registration, CancellationToken token) =>
            registration == _admin ? new("windows", "", AdminPath, [], true, "fixture-admin")
            : registration == _vendor ? new("vendor", "", VendorPath, ["/allusers"], false, "fixture-docs")
            : new("missing", "找不到", MissingPath, [], false, "");

        public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration registration, PilotUninstallDecision expected,
            CancellationToken token, nint owner)
        {
            Require(registration == _admin && expected.Stamp == "fixture-admin", "unapproved launch");
            Owner = owner;
            Submitted = registration;
            Interlocked.Increment(ref Sends);
            return new("requested", "已向 Windows 发出卸载请求。", true);
        }

        public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token)
        {
            Require(registration == _admin, "result is for the original registration");
            Interlocked.Increment(ref Checks);
            return Result;
        }

        private static InstalledAppUninstallRegistration Make(string name, string path) => new(
            new(Source.LocalMachine64, name), name, "Test Publisher", path, @"H:\Mock",
            null, null, null, null, null);
    }
}

namespace FolderLens
{
    // Only the uninstall verifier is linked into this test executable.
    internal sealed record StartupFileMetadata(string? ProductName, string? CompanyName);
    internal sealed record StartupExecutableProbe(StartupFileMetadata? Version, string? VerifiedPublisher,
        string? OriginalFilename, string? InternalName);
}
