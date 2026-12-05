using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class InstalledAppsRegisteredUninstall
{
    private static RegisteredUninstallProbe OnSta(InstalledAppUninstallRegistration registration, bool confirmed,
        CancellationToken token, nint owner, RegisteredUninstallProbe? expected = null,
        Func<CancellationToken, bool>? confirmTarget = null)
    {
        uint ownerThread = 0;
        RegisteredUninstallProbe Run()
        {
            var resolver = new NativeResolver(owner);
            try
            {
                return RunCore(registration, resolver, confirmed,
                    (menu, action, cancellation) => ((RegisteredUninstallNativeMenu)menu).Submit(action, owner, ownerThread, cancellation),
                    token, ReadOpaqueItemStamp, expected, confirmTarget);
            }
            finally
            {
                // Resource cleanup cannot change a returned submission result.
                try { resolver.Dispose(); }
                catch (Exception) { }
            }
        }

        if (token.IsCancellationRequested) return new(RegisteredUninstallResult.Cancelled, []);
        if (!IsStandardInteractiveHost()) return new(RegisteredUninstallResult.NonstandardHost, []);
        if (confirmed && (expected is null || confirmTarget is null))
            return new(RegisteredUninstallResult.NotSubmitted, []);
        if (confirmed && !TryGetOwnerThread(owner, out ownerThread)) return new(RegisteredUninstallResult.NotSubmitted, []);
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return Run();

        // Each COM session and its PIDLs/menus stay on the same short-lived STA.
        RegisteredUninstallProbe result = new(RegisteredUninstallResult.Unavailable, []);
        bool started = false;
        try
        {
            var thread = new Thread(() => result = Run()) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            started = true;
            thread.Join();
        }
        catch (Exception) { if (confirmed && started) return new(RegisteredUninstallResult.Indeterminate, []); }
        return result;
    }

    private static string? ReadOpaqueItemStamp(WindowsHandoffRow row)
    {
        if (row.Pidl is not { IsInvalid: false } pidl) return null;
        uint size = ILGetSize(pidl);
        if (size is < 2 or > 65536) return null;
        // Opaque Shell identity only. Never interpret private PIDL bytes, use them to
        // find a registration, or reuse them as the item to dispatch after confirmation.
        byte[] opaque = new byte[size];
        Marshal.Copy(pidl.DangerousGetHandle(), opaque, 0, opaque.Length);
        GC.KeepAlive(pidl);
        return Convert.ToHexString(SHA256.HashData(opaque));
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ILGetSize(WindowsHandoffPidl pidl);

    internal static bool IsStandardInteractiveHost()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return false;
        try
        {
            // Matching only the effective identity would incorrectly allow a medium impersonation
            // token on an elevated process, whose eventual native launch may use its primary token.
            using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonated is not null) return false;
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                !ReadZeroTokenValue(identity.AccessToken, 20) || // TokenElevation
                !ReadZeroTokenValue(identity.AccessToken, 26) || // TokenUIAccess
                !ReadZeroTokenValue(identity.AccessToken, 29))   // TokenIsAppContainer
                return false;

            const int tokenIntegrityLevel = 25;
            _ = GetTokenInformation(identity.AccessToken, tokenIntegrityLevel, 0, 0, out int bytes);
            if (bytes is < 16 or > 1024) return false;
            nint buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                if (!GetTokenInformation(identity.AccessToken, tokenIntegrityLevel, buffer, bytes, out _)) return false;
                var integrity = new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
                return integrity.Value == "S-1-16-8192"; // Standard medium integrity only.
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception) { return false; }
    }

    private static unsafe bool ReadZeroTokenValue(SafeAccessTokenHandle token, int informationClass)
    {
        int value;
        return GetTokenInformation(token, informationClass, (nint)(&value), sizeof(int), out int bytes) &&
            bytes == sizeof(int) && value == 0;
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, nint information,
        int length, out int returned);

    internal static bool IsCurrentOwner(nint owner, uint expectedThread) =>
        TryGetOwnerThread(owner, out uint thread) && thread == expectedThread;

    private static bool TryGetOwnerThread(nint owner, out uint thread)
    {
        thread = 0;
        if (owner == 0 || GetAncestor(owner, 2) != owner || !IsWindowVisible(owner)) return false; // GA_ROOT
        thread = GetWindowThreadProcessId(owner, out uint process);
        return thread != 0 && process == (uint)Environment.ProcessId;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    private sealed class NativeResolver(nint owner) : IRegisteredUninstallResolver, IDisposable
    {
        private readonly List<WindowsHandoffShell> folders = [];
        private WindowsHandoffShell? currentFolder;

        public bool IsStandardHost() => IsStandardInteractiveHost();
        public InstalledAppUninstallRegistration? ReadRegistration(InstalledAppRegistrationId id, CancellationToken token) =>
            InstalledAppsCatalog.ReadUninstallRegistration(id, token);
        public bool IsTrustedRegistration(InstalledAppUninstallRegistration registration, CancellationToken token) =>
            registration.Id.Source == InstalledAppsCatalog.CatalogSource.CurrentUser
                // HKCU authority applies to this ordinary user's registration only. Do not run
                // from an elevated, impersonated, or otherwise nonstandard FolderLens host.
                ? IsStandardInteractiveHost() && InstalledAppsCatalog.ReadUninstallRegistration(registration.Id, token) == registration
                : InstalledAppsCatalog.IsSignedVendorProtectedRegistration(registration, token);
        public RegisteredUninstallTarget? PinTarget(InstalledAppUninstallRegistration registration, CancellationToken token) =>
            TryReadInteractiveTarget(registration, out string path, out string[] arguments)
                ? InstalledAppsUninstallVerification.OpenPinnedWindowsUninstall(registration, path, arguments, token)
                : null;
        public IReadOnlyList<InstalledAppRegistrationId>? ReadRegistrations(string name, CancellationToken token) =>
            InstalledAppsCatalog.ReadWindowsHandoffNameMatches(name, token);

        public IReadOnlyList<WindowsHandoffRow>? ReadShellRows(string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var opened = new WindowsHandoffShell(InstalledAppsWindowsHandoff.ProgramsAndFeatures);
            folders.Add(opened);
            currentFolder = opened;
            return opened.ReadRows(name, token);
        }

        public bool IsSameShellItem(WindowsHandoffRow oldRow, WindowsHandoffRow newRow) =>
            WindowsHandoffShell.SameNativeItem(oldRow, newRow);

        public IRegisteredUninstallMenu? ReadMenu(WindowsHandoffRow row, CancellationToken token) =>
            currentFolder?.IsExactChild(row) == true && row.Pidl is { } pidl
                ? RegisteredUninstallNativeMenu.Read(pidl, owner, token) : null;

        public void Dispose()
        {
            foreach (var folder in folders) folder.Dispose();
        }
    }
}
