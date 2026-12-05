using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class StartupCatalog
{
    private const uint ScManagerConnect = 0x0001, ScManagerEnumerate = 0x0004, ServiceQueryConfig = 0x0001;
    private const uint ServiceWin32 = 0x30, SharedProcess = 0x20, ServiceStatesAll = 3,
        AutoStart = 2, DelayedAutoStartInfo = 3;
    private const int ServiceEnumerationBytes = 256 * 1024, ServiceConfigBytes = 8192;
    private const int MoreData = 234;

    private static unsafe ModernRead<StartupServiceObservation> ReadLocalServices(
        IReadOnlyDictionary<string, string>? restores, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Fixed local SCM, with no permission to change configuration or start/stop services.
        using var manager = OpenSCManagerW(null, null, ScManagerConnect | ScManagerEnumerate);
        if (manager.IsInvalid) return new([], "没有读取本机服务清单的权限，或服务接口不可用。");
        byte[] catalog = new byte[ServiceEnumerationBytes], config = new byte[ServiceConfigBytes];
        var items = new List<StartupServiceObservation>();
        uint resume = 0;
        int visited = 0, unavailable = 0;
        bool limited = false;
        fixed (byte* buffer = catalog, query = config)
        {
            for (int page = 0; page < 8; page++)
            {
                token.ThrowIfCancellationRequested();
                uint prior = resume;
                bool done = EnumServicesStatusExW(manager, 0, ServiceWin32, ServiceStatesAll,
                    buffer, (uint)catalog.Length, out _, out uint returned, ref resume, null);
                if (!done && Marshal.GetLastPInvokeError() != MoreData)
                { unavailable++; break; }
                if (returned > catalog.Length / sizeof(EnumEntry))
                { unavailable++; break; }

                for (int index = 0; index < returned; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (visited++ >= MaxModernRows) { limited = true; break; }
                    var entry = ((EnumEntry*)buffer)[index];
                    string? name = ServiceString(entry.Name, buffer, catalog.Length, 256);
                    if (string.IsNullOrEmpty(name) || name.AsSpan().ContainsAny("\\/\0"))
                    { unavailable++; continue; }
                    string displayName = ServiceString(entry.Display, buffer, catalog.Length, 256) ?? name;
                    var row = ObserveService(manager, name, displayName, query, config.Length,
                        includeManual: restores?.ContainsKey(name) == true, token, out bool unreadable);
                    if (unreadable) unavailable++;
                    if (row is not null) items.Add(row);
                }

                if (done || limited) break;
                if (resume == prior || returned == 0 || page == 7) { limited = true; break; }
            }
        }
        return new(items, limited || unavailable > 0
            ? "部分服务没有读取权限、配置无法核对或超过枚举上限。"
            : null);
    }

    internal static unsafe StartupItem? ReadManagedService(string name, CancellationToken token)
    {
        if (!IsKnownManagedUtility(StartupSourceKind.ManagedService, name)) return null;
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return null;
        byte[] config = new byte[ServiceConfigBytes];
        // Only the already-revalidated writer calls here. It must be able to
        // confirm "manual" before adding a durable record; discovery is narrower.
        fixed (byte* query = config)
            return ObserveService(manager, name, name, query, config.Length, includeManual: true, token, out _) is { } observation
                ? DescribeStartupService(observation, new FileInspection(token).ReadDirectImage, WindowsPath(),
                    path => GetManagedImageWitness(path, token)) : null;
    }

    private static unsafe StartupServiceObservation? ObserveService(ServiceHandle manager, string name, string displayName,
        byte* query, int capacity, bool includeManual, CancellationToken token, out bool unreadable)
    {
        using var service = OpenServiceW(manager, name, ServiceQueryConfig);
        unreadable = service.IsInvalid || !QueryServiceConfigW(service, query, (uint)capacity, out _);
        if (unreadable) return null;
        var settings = *(ServiceConfig*)query;
        if (settings.StartType != AutoStart && !(settings.StartType == 3 && includeManual))
            return null;
        bool shared = (settings.Type & SharedProcess) != 0;
        string? image = ServiceString(settings.BinaryPath, query, capacity, MaxCommandChars);
        int delayed = 0;
        bool? delay = QueryServiceConfig2W(service, DelayedAutoStartInfo, &delayed, sizeof(int), out _) ? delayed != 0 : null;
        string? registeredDisplay = ServiceString(settings.DisplayName, query, capacity, 256);
        string? witness = null;
        if (settings.Type == 0x10 && delay == false && IsKnownManagedUtility(StartupSourceKind.ManagedService, name) &&
            image is not null && ExplicitModernPath(image, WindowsPath(), command: true) is { } literal &&
            (image.Equals(literal, StringComparison.OrdinalIgnoreCase) || image.Equals($"\"{literal}\"", StringComparison.OrdinalIgnoreCase)) &&
            (settings.Dependencies == 0 || ServiceString(settings.Dependencies, query, capacity, 512) == "") &&
            (settings.LoadOrderGroup == 0 || ServiceString(settings.LoadOrderGroup, query, capacity, 256) == "") &&
            ServiceString(settings.StartName, query, capacity, 256) is { } account &&
            TryReadProtectedServiceDescriptor(manager, name, token) is { } descriptor)
            witness = Digest(System.Text.Json.JsonSerializer.Serialize(new { name, image, account,
                settings.Type, settings.ErrorControl, settings.Tag, descriptor }));
        return new(name, registeredDisplay ?? displayName, settings.StartType, delay, image, shared, witness);
    }

    private static unsafe string? TryReadProtectedServiceDescriptor(ServiceHandle manager, string name, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var handle = OpenServiceW(manager, name, 0x00020000 /* READ_CONTROL */);
            if (handle.IsInvalid || !StartupSwitches.HasProtectedServiceRegistration(name, token)) return null;
            byte[] bytes = new byte[8192];
            fixed (byte* buffer = bytes)
            {
                if (!QueryServiceObjectSecurity(handle, 5 /* OWNER | DACL */, buffer, (uint)bytes.Length, out uint needed) ||
                    needed is < 20 or > 8192) return null;
                var data = bytes[..(int)needed];
                // Prevent another principal changing config, deleting or replacing the service
                // while UAC is presented. Administrators/SYSTEM retain their normal authority.
                return ProtectedRegistrationAcl(data, 0x000D0002 /* DELETE | WRITE_DAC | WRITE_OWNER | SERVICE_CHANGE_CONFIG */)
                    ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) : null;
            }
        }
        catch (Exception error) when (ModernReadFailure(error)) { token.ThrowIfCancellationRequested(); return null; }
    }

    private static unsafe string? ServiceString(nint value, byte* buffer, int length, int limit)
    {
        if (value == 0 || (nuint)value < (nuint)buffer) return null;
        nuint offset = (nuint)value - (nuint)buffer;
        if (offset >= (uint)length || (offset & 1) != 0) return null;
        int capacity = Math.Min((length - (int)offset) / sizeof(char), limit + 1);
        var text = new ReadOnlySpan<char>((void*)value, capacity);
        int end = text.IndexOf('\0');
        return end < 0 ? null : text[..end].ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumEntry
    {
        internal nint Name, Display;
        internal uint Type, State, Controls, Win32Exit, SpecificExit, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint Type, StartType, ErrorControl;
        internal nint BinaryPath, LoadOrderGroup;
        internal uint Tag;
        internal nint Dependencies, StartName, DisplayName;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool EnumServicesStatusExW(ServiceHandle manager, uint level, uint type,
        uint state, byte* output, uint size, out uint needed, out uint returned, ref uint resume, string? group);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryServiceConfigW(ServiceHandle service, void* output, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryServiceConfig2W(ServiceHandle service, uint level, void* output, uint size, out uint needed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryServiceObjectSecurity(ServiceHandle service, uint info, void* output, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);
}
