using FolderLens;
using Source = FolderLens.InstalledAppsCatalog.CatalogSource;

internal static class NativeFallback
{
    private const string Setup = @"D:\Paper Trail\Maintenance\setup.exe";
    private const string ShieldSetup = @"D:\Program Files (x86)\InstallShield Installation Information\{E6EC63E3-8627-4C90-BA49-70B64E40DC42}\setup.exe";
    private const string Arguments = "-runfromtemp -l0x0009 -removeonly";

    internal static void Run()
    {
        var registration = new InstalledAppUninstallRegistration(new(Source.CurrentUser, "paper-trail"),
            "Paper Trail", null, $"\"{Setup}\" {Arguments}", @"D:\Paper Trail", null, null, null, null, null);
        Require(InstalledAppsRegisteredUninstall.TryReadInteractiveTarget(registration, out var path, out var args) &&
            path == Setup && args.SequenceEqual(Arguments.Split(' ')), "valid native InstallShield target");
        foreach (string command in new[]
        {
            $"\"{Setup}\" {Arguments} /S", $"\"{Setup}\" {Arguments} --quiet",
            $"\"{Setup}\" -removeonly --force-uninstall", $"\"{Setup}\" -removeonly /qn+", $"\"{Setup}\" -removeonly /passive",
            $"\"{Setup}\" -removeonly -l0xGGGG", $"\"{Setup}\" -removeonly \"--silent\"",
            $"\"{Setup}\" -removeonly & hostname", $"\"{Setup}\" -removeonly --script=C:\\test.txt",
            $"\"{Setup}\" -runfromtemp", "D:\\Uninstall.cmd /uninstall",
            "C:\\Windows\\System32\\rundll32.exe -removeonly", "D:\\custom\\powershell.exe /uninstall",
            "D:\\custom\\msiexec.exe /uninstall", "\\\\server\\share\\uninst.exe /uninstall",
            "D:\\custom\\uninst.exe \"\\\\server\\share\\file\"",
            "D:\\custom\\uninstall~1.exe /uninstall",
        })
            Require(!InstalledAppsRegisteredUninstall.TryReadInteractiveTarget(registration with { UninstallString = command },
                out _, out _), "unsafe fallback admitted: " + command);
        var machine = registration with { Id = new(Source.LocalMachine64, "paper-trail") };
        string[] roots = [@"D:\Program Files (x86)", @"D:\Program Files"];
        const string common = @"D:\ProgramData";
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(registration, Setup, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.InstallDirectory, "in-scope current-user install");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(machine, ShieldSetup, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.ProtectedCache, "bounded machine InstallShield cache");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(registration, ShieldSetup, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "HKCU cannot authorize a shared installer");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(
            registration with { InstallLocation = Path.GetDirectoryName(ShieldSetup) }, ShieldSetup, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "forged HKCU install location cannot authorize cache");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(
            machine with { InstallLocation = Path.GetDirectoryName(ShieldSetup) }, ShieldSetup, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.ProtectedCache, "declared cache location still requires verified signer");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(machine, @"D:\Program Files (x86)\not-the-app\setup.exe",
            common, roots) == InstalledAppsRegisteredUninstall.NativeLocation.Unverified,
            "a random path outside InstallLocation is not a cache");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(machine,
            @"D:\ProgramData\Package Cache\not-a-GUID\setup.exe", common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "package cache subtree requires GUID");
        const string offProgramFiles = @"D:\Software\Paper Trail\setup.exe";
        var inferred = machine with { InstallLocation = null };
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred, offProgramFiles, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.MachineProductDirectory,
            "a signed-only machine route may independently locate an exact product outside Program Files");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(machine, offProgramFiles, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified,
            "a conflicting recorded InstallLocation cannot be replaced by inference");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred, @"D:\Software\Paper Trail Extras\setup.exe", common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "partial product name is not an identity");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred with { Id = registration.Id }, offProgramFiles, common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "HKCU must not use machine inference");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred with { Name = "Software" }, @"D:\Software\setup.exe", common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "generic folder immediately below a volume root is not an inferred product directory");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred with { Name = "Downloads" }, @"D:\Shared\Downloads\setup.exe", common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "a generic shared folder is not an inferred product directory");
        string altDrive = Path.GetPathRoot(Environment.SystemDirectory)!.Equals(@"G:\", StringComparison.OrdinalIgnoreCase) ? @"H:\" : @"G:\";
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred,
            Path.Join(altDrive, "Paper Trail", "uninstall.exe"), common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.AlternateDriveProduct,
            "a positively identified product can occupy a first-level folder on a non-system drive");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred with { Name = "OneDrive" },
            Path.Join(altDrive, "OneDrive", "uninstall.exe"), common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified, "a sync folder cannot be inferred as a product tree");
        Require(InstalledAppsRegisteredUninstall.ClassifyLocation(inferred,
            Path.Join(Path.GetPathRoot(Environment.SystemDirectory), "Paper Trail", "uninstall.exe"), common, roots) ==
            InstalledAppsRegisteredUninstall.NativeLocation.Unverified,
            "new first-level support must not infer on the system drive");
        Console.WriteLine("PASS Windows native command accepts known interactive InstallShield mode and rejects silent, shell, proxy and redirected paths");

        var resolver = new Resolver(registration);
        var shellRow = resolver.Rows[0];
        Require(InstalledAppsWindowsHandoff.HasMatchingMetadata(registration, shellRow),
            "blank publisher/version and trailing separator must be tolerated");
        Require(!InstalledAppsWindowsHandoff.HasMatchingMetadata(registration with { Publisher = "First Software" }, shellRow) &&
            !InstalledAppsWindowsHandoff.HasMatchingMetadata(registration with { DisplayVersion = "2.0" }, shellRow) &&
            !InstalledAppsWindowsHandoff.HasMatchingMetadata(registration, shellRow with { InstallLocation = @"D:\Sibling" }),
            "different nonempty publisher, version or path must not match");

        int sent = 0;
        var none = CancellationToken.None;
        var probe = InstalledAppsRegisteredUninstall.RunCore(registration, resolver, false, Invoke, none, _ => "opaque-item");
        Require(probe is { Result: RegisteredUninstallResult.Available, TargetPath: Setup, TargetStamp: "image-v1" } &&
            probe.Arguments.SequenceEqual(args) && resolver.Leases == 0 && sent == 0,
            "same-user exact native fallback must inspect without sending");
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Invoke, none, _ => "opaque-item")
            .Result == RegisteredUninstallResult.NotSubmitted && sent == 0, "bound confirmation is mandatory");

        resolver.Rows = [shellRow, shellRow with { Publisher = "Different Company" }];
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Invoke, none, _ => "opaque-item",
            probe, _ => true).Result == RegisteredUninstallResult.Ambiguous && sent == 0, "duplicate Shell names fail closed");
        resolver.Rows = [shellRow];
        resolver.DuplicateRegistration = true;
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, false, Invoke, none, _ => "opaque-item")
            .Result == RegisteredUninstallResult.Ambiguous && sent == 0, "duplicate registry names fail closed");
        resolver.DuplicateRegistration = false;
        resolver.Stamp = "image-v2";
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Invoke, none, _ => "opaque-item",
            probe, _ => true).Result == RegisteredUninstallResult.Changed && sent == 0, "different pinned hash denies old confirmation");
        resolver.Stamp = "image-v1";
        resolver.OrdinaryHost = false;
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Invoke, none, _ => "opaque-item",
            probe, _ => true).Result == RegisteredUninstallResult.NonstandardHost && sent == 0, "nonstandard host is blocked");
        resolver.OrdinaryHost = true;
        Require(InstalledAppsRegisteredUninstall.RunCore(registration, resolver, true, Invoke, none, _ => "opaque-item",
            probe, _ => true).Result == RegisteredUninstallResult.Submitted && sent == 1 && resolver.Leases == 0,
            "one bound removal preserves and releases the image lease");
        Console.WriteLine("PASS Windows native fallback binds HKCU, unique ARP action, image hash and retained lease to confirmation");
        VerifySameNameBinding(registration);
        VerifySameNameWithoutLocation(registration);

        RegisteredUninstallResult Invoke(IRegisteredUninstallMenu menu, RegisteredUninstallAction action, CancellationToken token)
        {
            Require(resolver.Leases == 1 && menu.Actions.Contains(action) && action.CanonicalName == "remove",
                "no dispatch until the exact file and action are held");
            sent++;
            return RegisteredUninstallResult.Submitted;
        }
    }

    private static void VerifySameNameWithoutLocation(InstalledAppUninstallRegistration fixture)
    {
        var selected = fixture with
        {
            Id = new(Source.LocalMachine32, "Maintenance"), Name = "同名软件", Publisher = "Vendor A",
            DisplayVersion = "2.0", InstallLocation = null
        };
        var other = selected with { Id = new(Source.LocalMachine64, "other-app"), Publisher = null, DisplayVersion = "1.0" };
        var selectedRow = new WindowsHandoffRow(selected.Name, selected.Publisher, selected.DisplayVersion, null, null);
        var otherRow = new WindowsHandoffRow(other.Name, other.Publisher, other.DisplayVersion, null, null);
        var resolver = new Resolver(selected) { Other = other, Rows = [otherRow, selectedRow] };
        int submits = 0;
        var token = CancellationToken.None;
        var probe = InstalledAppsRegisteredUninstall.RunCore(selected, resolver, false, Invoke, token, Stable);
        Require(probe.Result == RegisteredUninstallResult.Available && resolver.MenuRow == selectedRow && submits == 0,
            "without location, exact publisher plus version can corroborate the chosen Shell row when a competing version conflicts");
        Require(InstalledAppsRegisteredUninstall.RunCore(selected, resolver, true, Invoke, token, Stable, probe, _ => true)
                .Result == RegisteredUninstallResult.Submitted && submits == 1,
            "revalidating the same publisher and version permits only the exact item");

        resolver.Rows = [otherRow with { Version = null }, selectedRow];
        Require(InstalledAppsRegisteredUninstall.RunCore(selected, resolver, false, Invoke, token, Stable).Result ==
            RegisteredUninstallResult.Ambiguous && submits == 1, "missing competing Shell metadata is not a disagreement");
        resolver.Rows = [otherRow, selectedRow with { Version = null }];
        Require(InstalledAppsRegisteredUninstall.RunCore(selected, resolver, false, Invoke, token, Stable).Result ==
            RegisteredUninstallResult.Ambiguous && submits == 1, "one positive Shell field is not sufficient");
        resolver.Rows = [otherRow, selectedRow];
        resolver.Other = other with { DisplayVersion = null };
        Require(InstalledAppsRegisteredUninstall.RunCore(selected, resolver, false, Invoke, token, Stable).Result ==
            RegisteredUninstallResult.Ambiguous && submits == 1, "missing competing registry metadata is not a disagreement");
        Console.WriteLine("PASS Windows same-name matching without install location requires publisher and version with real contradictory evidence");

        string Stable(WindowsHandoffRow row) => row == selectedRow ? "selected" : "different";
        RegisteredUninstallResult Invoke(IRegisteredUninstallMenu menu, RegisteredUninstallAction action, CancellationToken _)
        {
            Require(resolver.MenuRow == selectedRow && resolver.Leases == 1 && menu.Actions.Contains(action),
                "inspect and submit agree on the exact corroborated menu and protected target");
            submits++;
            return RegisteredUninstallResult.Submitted;
        }
    }

    private static void VerifySameNameBinding(InstalledAppUninstallRegistration fixture)
    {
        var selected = fixture with { Name = "三角洲行动", Publisher = "Vendor A", DisplayVersion = "2.0" };
        var other = selected with
        {
            Id = new(Source.LocalMachine64, "other-install"),
            Publisher = "Vendor B", DisplayVersion = "1.0", InstallLocation = @"G:\Independent"
        };
        var resolver = new Resolver(selected) { Other = other };
        var selectedRow = new WindowsHandoffRow(selected.Name, selected.Publisher, selected.DisplayVersion,
            selected.InstallLocation + "\\", null);
        var otherRow = new WindowsHandoffRow(other.Name, other.Publisher, other.DisplayVersion, other.InstallLocation, null);
        resolver.Rows = [otherRow, selectedRow];
        int submissions = 0;
        var probe = Probe();
        Require(probe.Result == RegisteredUninstallResult.Available && resolver.MenuRow == selectedRow && submissions == 0,
            "same name with corroborated distinct publisher, version and path binds the selected registration only");
        Require(Submit(probe, _ => true) == RegisteredUninstallResult.Submitted && resolver.MenuRow == selectedRow && submissions == 1,
            "only the bound same-name item's canonical action is submitted");
        int shown = 0;
        int listed = 0;
        Require(ShowWindows() == WindowsHandoffResult.Located && shown == 1 && listed == 0,
            "the passive Windows handoff selects the same corroborated row");

        resolver.Rows = [otherRow, selectedRow, selectedRow with { Publisher = null, Version = null, InstallLocation = null }];
        Require(Probe().Result == RegisteredUninstallResult.Ambiguous && submissions == 1,
            "third Shell item with missing fields cannot be assumed a different installation");
        Require(ShowWindows() == WindowsHandoffResult.ListOnly && shown == 1 && listed == 1,
            "ambiguous passive handoff does not preselect an item");
        resolver.Rows = Enumerable.Repeat(otherRow, InstalledAppsWindowsHandoff.MaxSameNameRows).Append(selectedRow).ToArray();
        Require(Probe().Result == RegisteredUninstallResult.Unavailable && submissions == 1,
            "same-name enumeration limit must not silently truncate candidates");
        resolver.Rows = [otherRow, selectedRow with { Publisher = null, Version = null }];
        Require(Probe().Result == RegisteredUninstallResult.Ambiguous && submissions == 1,
            "one positive field cannot authorize same-name native uninstall");
        resolver.Rows = [otherRow, selectedRow];
        var unknownOther = other with { Publisher = null, DisplayVersion = null, InstallLocation = null };
        resolver.Other = unknownOther;
        Require(Probe().Result == RegisteredUninstallResult.Ambiguous && submissions == 1,
            "known selected metadata cannot exclude a registration with no corroborating fields");
        resolver.Other = unknownOther with { Publisher = "未知" };
        Require(Probe().Result == RegisteredUninstallResult.Ambiguous && submissions == 1,
            "a placeholder publisher is unknown, not positive evidence of a separate installation");
        resolver.Other = other with { Publisher = null, DisplayVersion = "1.0", InstallLocation = selected.InstallLocation };
        resolver.Rows = [selectedRow with { Version = null }, otherRow with { InstallLocation = selected.InstallLocation }];
        Require(Probe().Result == RegisteredUninstallResult.Ambiguous && submissions == 1,
            "chosen Shell row must contradict the competitor itself, not only match the selected registration");

        resolver.Other = other;
        resolver.Rows = [otherRow, selectedRow];
        Require(Submit(probe, _ => { resolver.Other = unknownOther; return true; }) == RegisteredUninstallResult.Ambiguous &&
            submissions == 1 && resolver.Leases == 0,
            "same-name ambiguity introduced while confirming is rechecked before native dispatch");
        resolver.Other = other;
        Require(Submit(probe, _ =>
        {
            resolver.Rows = [otherRow, selectedRow, selectedRow with { Version = null, Publisher = null, InstallLocation = null }];
            return true;
        }) == RegisteredUninstallResult.Ambiguous && submissions == 1 && resolver.Leases == 0,
            "observable Shell ambiguity introduced during the target recheck prevents dispatch");
        Console.WriteLine("PASS Windows same-name match binds corroborated registration and Shell row; missing, extra or changed competitors fail closed");

        WindowsHandoffResult ShowWindows() => InstalledAppsWindowsHandoff.OpenCore(selected,
            id => resolver.ReadRegistration(id, CancellationToken.None),
            name => resolver.ReadRegistrations(name, CancellationToken.None), _ => resolver.Rows,
            row =>
            {
                Require(row == selectedRow, "passive handoff must not open a different same-name row");
                shown++;
                return WindowsHandoffResult.Located;
            },
            () => { listed++; return true; });
        RegisteredUninstallProbe Probe() => InstalledAppsRegisteredUninstall.RunCore(selected, resolver, false, Invoke,
            CancellationToken.None, Stable);
        RegisteredUninstallResult Submit(RegisteredUninstallProbe expected, Func<CancellationToken, bool> confirm) =>
            InstalledAppsRegisteredUninstall.RunCore(selected, resolver, true, Invoke, CancellationToken.None, Stable,
                expected, confirm).Result;
        RegisteredUninstallResult Invoke(IRegisteredUninstallMenu menu, RegisteredUninstallAction action, CancellationToken token)
        {
            Require(resolver.MenuRow == selectedRow && resolver.Leases == 1 && menu.Actions.Contains(action),
                "remove must belong to the selected row with the exact image still pinned");
            submissions++;
            return RegisteredUninstallResult.Submitted;
        }
        string Stable(WindowsHandoffRow row) => row == otherRow ? "other-item" : "selected-item";
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    private sealed class Resolver(InstalledAppUninstallRegistration row) : IRegisteredUninstallResolver
    {
        public IReadOnlyList<WindowsHandoffRow> Rows =
            [new(row.Name, "Paper Trail LLC", "1.0", row.InstallLocation + "\\", null)];
        public bool DuplicateRegistration;
        public InstalledAppUninstallRegistration? Other;
        public bool OrdinaryHost = true;
        public string Stamp = "image-v1";
        public int Leases;
        public WindowsHandoffRow? MenuRow;

        public bool IsStandardHost() => OrdinaryHost;
        public InstalledAppUninstallRegistration? ReadRegistration(InstalledAppRegistrationId id, CancellationToken token) =>
            row.Id == id ? row : Other?.Id == id ? Other : null;
        public bool IsTrustedRegistration(InstalledAppUninstallRegistration selected, CancellationToken token) => row == selected;
        public IReadOnlyList<InstalledAppRegistrationId>? ReadRegistrations(string name, CancellationToken token) =>
            Other is not null ? [Other.Id, row.Id] :
            DuplicateRegistration ? [row.Id, new(Source.LocalMachine64, "second")] : [row.Id];
        public IReadOnlyList<WindowsHandoffRow>? ReadShellRows(string name, CancellationToken token) => Rows;
        public bool IsSameShellItem(WindowsHandoffRow oldRow, WindowsHandoffRow newRow) => oldRow == newRow;
        public RegisteredUninstallTarget? PinTarget(InstalledAppUninstallRegistration selected, CancellationToken token)
        {
            if (selected != row || !InstalledAppsRegisteredUninstall.TryReadInteractiveTarget(selected, out var path, out var args) ||
                InstalledAppsRegisteredUninstall.ClassifyLocation(selected, path, @"D:\ProgramData", [@"D:\Program Files"]) is not
                    (InstalledAppsRegisteredUninstall.NativeLocation.InstallDirectory or
                     InstalledAppsRegisteredUninstall.NativeLocation.MachineProductDirectory))
                return null;
            Leases++;
            return new(path, args, "Paper Trail LLC", Stamp, new Lease(this));
        }
        public IRegisteredUninstallMenu? ReadMenu(WindowsHandoffRow selected, CancellationToken token)
        {
            MenuRow = selected;
            return new Menu();
        }

        private sealed class Lease(Resolver owner) : IDisposable
        {
            public void Dispose() => owner.Leases--;
        }
        private sealed class Menu : IRegisteredUninstallMenu
        {
            public IReadOnlyList<RegisteredUninstallAction> Actions { get; } = [new(2, "remove", "Remove", true)];
            public void Dispose() { }
        }
    }
}
