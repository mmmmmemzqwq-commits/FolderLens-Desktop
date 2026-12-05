using System.Runtime.InteropServices;

namespace FolderLens;

internal static partial class ModernAppCatalog
{
    // Slots count IUnknown and IInspectable (six entries). Verified against Windows 11
    // Windows.Management.winmd, Windows.ApplicationModel.winmd and Windows.Foundation.winmd.
    private const string ManagerClass = "Windows.Management.Deployment.PackageManager";
    private const int FindPackagesForUser = 12;
    internal const int RemovePackageAsyncSlot = 8, FindFamilyForUserSlot = 20;
    internal const int AsyncStatusSlot = 7, AsyncWithProgressGetResultsSlot = 10, DeploymentExtendedErrorSlot = 8;
    private static readonly Guid ManagerId = new("9a7d4b65-5e8f-4fc7-a2e5-7f6925cb8b53");
    private static readonly Guid AsyncInfoId = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid DeploymentResultId = new("2563b9ae-b77d-4c1f-8a7b-20e6ad515ef3");
    private static readonly Guid PackageId = new("163c792f-bd75-413c-bf23-b1fe7b95d825");
    private static readonly Guid Package2Id = new("a6612fb6-7688-4ace-95fb-359538e7aa01");
    private static readonly Guid Package3Id = new("5f738b61-f86a-4917-93d1-f1ee9d3b35d9");
    private static readonly Guid Package4Id = new("65aed1ae-b95b-450c-882b-6255187f397e");
    private static readonly Guid Package8Id = new("2c584f7b-ce2a-4be6-a093-77cfbb2a7ea1");
    private static readonly HashSet<string> ProtectedFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.WindowsStore_8wekyb3d8bbwe", "Microsoft.StorePurchaseApp_8wekyb3d8bbwe",
        "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "Microsoft.SecHealthUI_8wekyb3d8bbwe",
        "Microsoft.AAD.BrokerPlugin_cw5n1h2txyewy", "Microsoft.Windows.CloudExperienceHost_cw5n1h2txyewy",
        "Microsoft.Windows.ShellExperienceHost_cw5n1h2txyewy", "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy",
        "MicrosoftWindows.Client.CBS_cw5n1h2txyewy", "windows.immersivecontrolpanel_cw5n1h2txyewy"
    };

    private static unsafe PackageRead ReadNative(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return new([], "当前 Windows 不支持读取现代应用清单。");
        int initialize = RoInitialize(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 0 : 1);
        if (initialize < 0) return new([], "未能初始化 Windows 应用清单。");
        var rows = new List<PackageObservation>();
        bool partial = false;
        try
        {
            Require(WindowsCreateString(ManagerClass, (uint)ManagerClass.Length, out nint type));
            using var active = Activate(type);
            using var manager = active.Query(ManagerId);
            nint iterable = 0;
            Require(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)manager.Slot(FindPackagesForUser))(manager.Value, 0, &iterable));
            using var packages = new Reference(iterable);
            using var iterator = packages.Pointer(6);
            bool hasItem = iterator.Boolean(7);
            for (int i = 0; hasItem && i < 2048; i++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var item = iterator.Pointer(6);
                    var observed = Observe(item);
                    if (observed is not null) rows.Add(observed);
                }
                catch (COMException) { partial = true; }
                hasItem = iterator.Boolean(8);
            }
            partial |= hasItem;
        }
        catch (Exception ex) when (ex is COMException or EntryPointNotFoundException or InvalidOperationException)
        { partial = true; }
        finally { RoUninitialize(); }
        return new(rows, partial ? "部分现代应用未能读取。" : null);
    }

    internal static ModernRemovalStatus InspectRemoval(ModernAppRegistration registration, CancellationToken token) =>
        WithRemovalManager(ModernRemovalStatus.Unknown, token, manager => InspectRemovalCore(registration,
            (selected, stop) => ReadRemovalFamily(manager, selected, stop), token));

    internal static ModernRemovalSubmission SubmitRemoval(ModernAppRegistration registration, CancellationToken token) =>
        WithRemovalManager(ModernRemovalSubmission.Failed, token, manager => SubmitRemovalCore(registration,
            (selected, stop) => ReadRemovalFamily(manager, selected, stop),
            (fullName, stop) => StartRemoval(manager, fullName, stop), token));

    private static T WithRemovalManager<T>(T unavailable, CancellationToken token, Func<Reference, T> action)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return unavailable;
        int initialize = RoInitialize(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 0 : 1);
        if (initialize < 0) return unavailable;
        try
        {
            Require(WindowsCreateString(ManagerClass, (uint)ManagerClass.Length, out nint type));
            using var active = Activate(type);
            using var manager = active.Query(ManagerId);
            return action(manager);
        }
        catch (Exception error) when (error is COMException or EntryPointNotFoundException or InvalidOperationException)
        {
            return unavailable;
        }
        finally { RoUninitialize(); }
    }

    private static unsafe IReadOnlyList<RemovalPackage>? ReadRemovalFamily(Reference manager,
        ModernAppRegistration selected, CancellationToken token)
    {
        Require(WindowsCreateString(selected.PackageFamilyName, (uint)selected.PackageFamilyName.Length, out nint family));
        nint iterable = 0;
        try
        {
            // Empty HSTRING is the current user. Never enumerate another user or the machine.
            Require(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)manager.Slot(FindFamilyForUserSlot))
                (manager.Value, 0, family, &iterable));
        }
        finally { WindowsDeleteString(family); }

        using var packages = new Reference(iterable);
        using var iterator = packages.Pointer(6);
        bool hasItem = iterator.Boolean(7);
        var found = new List<RemovalPackage>();
        while (hasItem && found.Count < 64)
        {
            token.ThrowIfCancellationRequested();
            using var item = iterator.Pointer(6);
            using var package = item.Query(PackageId);
            using var identity = package.Pointer(6);
            string? fullName = identity.Text(12, 255);
            string? familyName = identity.Text(13, 255);
            if (fullName is null || familyName is null) return null;
            PackageObservation? observation = fullName.Equals(selected.PackageFullName, StringComparison.OrdinalIgnoreCase)
                ? Observe(item) : null;
            string? path = InstalledAppPinnedFile.LocalPath(observation?.InstallLocation);
            found.Add(new(familyName, fullName, path, observation is not null && path is not null));
            hasItem = iterator.Boolean(8);
        }
        return hasItem ? null : found;
    }

    private static unsafe ModernRemovalSubmission StartRemoval(Reference manager, string fullName, CancellationToken token)
    {
        Require(WindowsCreateString(fullName, (uint)fullName.Length, out nint name));
        nint operation = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            // Only the native one-argument overload: Windows controls servicing,
            // checks removal policy, and limits the operation to the current user.
            int result = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)manager.Slot(RemovePackageAsyncSlot))
                (manager.Value, name, &operation);
            if (result < 0 && operation == 0) return ModernRemovalSubmission.Failed;
        }
        finally { WindowsDeleteString(name); }

        try
        {
            using var asyncOperation = new Reference(operation);
            using var info = asyncOperation.Query(AsyncInfoId);
            return WaitForRemoval(() => info.Integer(AsyncStatusSlot), () =>
            {
                using var result = asyncOperation.Pointer(AsyncWithProgressGetResultsSlot);
                using var deployment = result.Query(DeploymentResultId);
                return deployment.Integer(DeploymentExtendedErrorSlot);
            }, token, TimeSpan.FromSeconds(8));
        }
        catch (COMException) { return ModernRemovalSubmission.Indeterminate; }
    }

    private static unsafe Reference Activate(nint type)
    {
        try
        {
            Require(RoActivateInstance(type, out nint value));
            return new(value);
        }
        finally { WindowsDeleteString(type); }
    }

    private static unsafe PackageObservation? Observe(Reference item)
    {
        using var package = item.Query(PackageId);
        if (package.Boolean(8)) return null; // IsFramework
        using var details = item.Query(Package2Id);
        if (details.Boolean(10) || details.Boolean(11) || details.Boolean(12)) return null; // resource, bundle, loose/dev
        using var flags = item.Query(Package4Id);
        int signature = flags.Integer(6);
        if (signature is not (1 or 2 or 3) || flags.Boolean(7)) return null; // unsigned/system/optional
        using var info = package.Pointer(6);
        string? fullName = info.Text(12, 255);
        if (fullName is null || GetStagedPackageOrigin(fullName, out int origin) != 0 || !UserAppSignature(signature, origin))
            return null; // Exclude inbox, unsigned and unclassified registrations.
        string? family = info.Text(13, 255);
        if (family is null || IsKnownProtectedFamily(family)) return null;
        using var entryApi = item.Query(Package8Id);
        using var entries = entryApi.Pointer(16); // GetAppListEntries
        if (entries.Integer(7) <= 0 || entryApi.Boolean(17)) return null; // no visible entry or package stub
        string? packageName = info.Text(6, 255);
        if (packageName is null) return null;
        ulong version = 0;
        Require(((delegate* unmanaged[Stdcall]<nint, ulong*, int>)info.Slot(7))(info.Value, &version));
        string versionText = FormattableString.Invariant($"{version & 65535}.{version >> 16 & 65535}.{version >> 32 & 65535}.{version >> 48 & 65535}");
        DateOnly? date = null;
        using (var dates = item.Query(Package3Id))
        {
            long value = 0;
            if (((delegate* unmanaged[Stdcall]<nint, long*, int>)dates.Slot(7))(dates.Value, &value) >= 0 && value > 0)
                try { date = DateOnly.FromDateTime(DateTime.FromFileTime(value)); } catch (ArgumentOutOfRangeException) { }
        }
        return new(packageName, family, fullName, details.Text(6, 256), details.Text(7, 256),
            info.Text(10, 1024), versionText, entryApi.Text(9, 2048), date);
    }

    internal static bool UserAppSignature(int signature, int origin) => signature is 1 or 2 or 3 && origin is 3 or 5 or 6 or 7;
    internal static bool IsKnownProtectedFamily(string family) => ProtectedFamilies.Contains(family);

    private static void Require(int result)
    {
        if (result < 0) throw new COMException("Windows API request failed.", result);
    }

    private sealed unsafe class Reference(nint pointer) : IDisposable
    {
        internal nint Value { get; private set; } = pointer != 0 ? pointer : throw new COMException("Null Windows interface.");
        internal nint Slot(int slot) => (*(nint**)Value)[slot];
        internal Reference Query(Guid id)
        {
            nint result = 0;
            Require(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(0))(Value, &id, &result));
            return new(result);
        }
        internal Reference Pointer(int slot)
        {
            nint result = 0;
            Require(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(slot))(Value, &result));
            return new(result);
        }
        internal bool Boolean(int slot)
        {
            byte result = 0;
            Require(((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(slot))(Value, &result));
            return result != 0;
        }
        internal int Integer(int slot)
        {
            int result = 0;
            Require(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(slot))(Value, &result));
            return result;
        }
        internal string? Text(int slot, int max)
        {
            nint result = 0;
            try
            {
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(slot))(Value, &result) < 0 || result == 0)
                    return null;
                nint value = WindowsGetStringRawBuffer(result, out uint length);
                return value != 0 && length > 0 && length <= max ? new((char*)value, 0, (int)length) : null;
            }
            finally { if (result != 0) WindowsDeleteString(result); }
        }
        public void Dispose()
        {
            if (Value == 0) return;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(2))(Value);
            Value = 0;
        }
    }

    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoInitialize(int mode);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern void RoUninitialize();
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoActivateInstance(nint type, out nint instance);
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string value, uint length, out nint text);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);
    [DllImport("kernelbase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetStagedPackageOrigin(string fullName, out int origin);
}
