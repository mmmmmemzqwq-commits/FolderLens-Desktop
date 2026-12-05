using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class StartupSwitches
{
    private static readonly nint UserHive = unchecked((int)0x80000001), MachineHive = unchecked((int)0x80000002);
    private const uint NativeView = 0x100, AlternateView = 0x200, QueryValue = 0x1, SetValue = 0x2;
    private const uint RegString = 1, RegBinary = 3, RegDword = 4, RegLink = 6;
    private const int MissingValue = 2, MissingPath = 3, MoreData = 234, NoRegistryLink = 4395;

    private const string Software = "SOFTWARE", MicrosoftKey = "Microsoft", WindowsKey = "Windows", CurrentVersion = "CurrentVersion";
    private const string Explorer = "Explorer", Policies = "Policies", StartupApproved = "StartupApproved";
    private static readonly string[] ExplorerPolicies = [Software, MicrosoftKey, WindowsKey, CurrentVersion, Policies, Explorer];
    private static readonly string[] SystemPolicies = [Software, MicrosoftKey, WindowsKey, CurrentVersion, Policies, "System"];
    private static readonly string[] ExplorerPolicyRun = [Software, MicrosoftKey, WindowsKey, CurrentVersion, Policies, Explorer, "Run"];
    private static readonly string[] Winlogon = [Software, MicrosoftKey, "Windows NT", CurrentVersion, "Winlogon"];

    private readonly record struct ApprovalLocation(nint Hive, string Container);

    private static ApprovalLocation ApprovalLocationFor(StartupSourceKind source) => source switch
    {
        StartupSourceKind.UserRun => new(UserHive, "Run"),
        StartupSourceKind.MachineRun64 => new(MachineHive, "Run"),
        StartupSourceKind.MachineRun32 => new(MachineHive, "Run32"),
        StartupSourceKind.UserFolder => new(UserHive, "StartupFolder"),
        StartupSourceKind.CommonFolder => new(MachineHive, "StartupFolder"),
        _ => throw new NotSupportedException()
    };

    private static SafeRegistryHandle? OpenApprovalKey(ApprovalLocation location, uint view, bool write) =>
        OpenOrdinaryKey(location.Hive,
            [Software, MicrosoftKey, WindowsKey, CurrentVersion, Explorer, StartupApproved, location.Container],
            view, write ? QueryValue | SetValue : QueryValue);

    private static IStartupApprovalAccess? OpenApproval(StartupTarget target, bool write)
    {
        // The 32-bit machine Run source uses the "Run32" bucket of the *native* Explorer,
        // not StartupApproved\Run in the 32-bit view. HKCU\Software is shared.
        var key = OpenApprovalKey(ApprovalLocationFor(target.Source), NativeView, write);
        return key is null ? null : new RegistryStartupApprovalAccess(key, target.RawName, write);
    }

    internal sealed class RegistryStartupApprovalAccess(SafeRegistryHandle key, string name, bool writable) : IStartupApprovalAccess
    {
        public unsafe StartupApprovalValue Read()
        {
            var bytes = new byte[12];
            uint size = (uint)bytes.Length;
            int status;
            uint type;
            fixed (byte* p = bytes)
                status = QueryStartupValue(key, name, 0, out type, p, ref size);
            if (status == MissingValue) return new(StartupApprovalReadKind.Missing);
            if (status == MoreData) return new(StartupApprovalReadKind.Unsupported);
            if (status != 0) throw new Win32Exception(status);
            return size == (uint)bytes.Length && type == RegBinary
                ? new(StartupApprovalReadKind.Binary, bytes)
                : new(StartupApprovalReadKind.Unsupported);
        }

        public unsafe void Write(byte[] bytes)
        {
            if (!writable) throw new UnauthorizedAccessException();
            if (Decode(new(StartupApprovalReadKind.Binary, bytes)).Snapshot is null)
                throw new InvalidDataException("Unsupported startup approval bytes.");
            fixed (byte* p = bytes)
            {
                int status = SetStartupValue(key, name, 0, RegBinary, p, (uint)bytes.Length);
                if (status != 0) throw new Win32Exception(status);
            }
        }

        public void Dispose() => key.Dispose();
    }

    private static unsafe SafeRegistryHandle? OpenOrdinaryKey(nint hive, string[] path, uint view, uint finalRights)
    {
        const uint openLink = 8 /* REG_OPTION_OPEN_LINK */;
        SafeRegistryHandle? parent = null;
        try
        {
            // Apply REG_OPTION_OPEN_LINK at *each* component. A path-wide call applies it only at
            // the final component and could follow a registry link in an intermediate component.
            for (int i = 0; i < path.Length; i++)
            {
                using var rootReference = parent is null ? new SafeRegistryHandle(hive, ownsHandle: false) : null;
                int status = OpenStartupKey(parent ?? rootReference!, path[i], openLink,
                    view | (i == path.Length - 1 ? finalRights : QueryValue), out var child);
                if (status != 0)
                {
                    child?.Dispose();
                    if (status is MissingValue or MissingPath) return null;
                    throw new Win32Exception(status);
                }

                parent?.Dispose();
                parent = child;
                uint ignored = 0;
                status = QueryStartupValue(child, "SymbolicLinkValue", 0, out uint type, null, ref ignored);
                if (status == 0 && type == RegLink) throw new Win32Exception(NoRegistryLink);
                if (status is not (0 or MissingValue)) throw new Win32Exception(status);
            }

            var key = parent;
            parent = null;
            return key;
        }
        finally { parent?.Dispose(); }
    }

    private static string? PolicyReason(StartupTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!NativeWindows11())
            return "此系统不是已识别的 Windows 11 x64 客户端版本，仅显示入口。";
        if (ManagedDeviceReason() is { } managed) return managed;
        using (var machineLogon = OpenOrdinaryKey(MachineHive, Winlogon, NativeView, QueryValue))
        using (var userLogon = OpenOrdinaryKey(UserHive, Winlogon, NativeView, QueryValue))
        {
            if (machineLogon is null || !HasDefaultShell(machineLogon) ||
                (userLogon is not null && HasRegistryValue(userLogon, "Shell")))
                return "无法确认设备使用标准资源管理器登录 Shell，启动批准状态不可修改。";
        }

        // Microsoft's Logon.admx defines Disable{CurrentUser,LocalMachine}Run; machine policy
        // can also restrict user sources. CurrentVersion\Policies is shared under WOW64.
        // Open each shared policy directly in the native view, not through its WOW64 alias.
        foreach (var hive in new[] { UserHive, MachineHive })
        {
            token.ThrowIfCancellationRequested();
            using var explorer = OpenOrdinaryKey(hive, ExplorerPolicies, NativeView, QueryValue);
            if (explorer is not null &&
                (HasNonzeroOrUnrecognizedDword(explorer, "RestrictRun") ||
                 HasNonzeroOrUnrecognizedDword(explorer, "DisallowRun") ||
                 (target.Source == StartupSourceKind.UserRun && HasNonzeroOrUnrecognizedDword(explorer, "DisableCurrentUserRun")) ||
                 (target.Source is StartupSourceKind.MachineRun64 or StartupSourceKind.MachineRun32 &&
                    HasNonzeroOrUnrecognizedDword(explorer, "DisableLocalMachineRun")) ||
                 (target.Source is StartupSourceKind.UserFolder or StartupSourceKind.CommonFolder &&
                    HasNonzeroOrUnrecognizedDword(explorer, "NoStartupItems")) ||
                 (target.Source == StartupSourceKind.CommonFolder && HasNonzeroOrUnrecognizedDword(explorer, "NoCommonGroups"))))
                return "相关登录或资源管理器策略已配置，启动批准状态不可修改。";

            using var system = OpenOrdinaryKey(hive, SystemPolicies, NativeView, QueryValue);
            if (system is not null && HasRegistryValue(system, "Shell"))
                return "检测到自定义登录 Shell 策略，启动批准状态不可修改。";

            using var run = OpenOrdinaryKey(hive, ExplorerPolicyRun, NativeView, QueryValue);
            if (run is not null && HasRegistryValue(run, target.RawName))
                return "同名入口还出现在 Windows 登录策略中，不能确认其作用范围。";
        }

        // Do not select or write a per-user override for an all-users target. If a potentially
        // corresponding record already exists in another scope/view, refuse the ambiguity.
        var location = ApprovalLocationFor(target.Source);
        ApprovalLocation[] alternatives = target.Source switch
        {
            StartupSourceKind.UserRun => [new(UserHive, "Run32"), new(MachineHive, "Run"), new(MachineHive, "Run32")],
            StartupSourceKind.MachineRun64 => [new(UserHive, "Run"), new(UserHive, "Run32"), new(MachineHive, "Run32")],
            StartupSourceKind.MachineRun32 => [new(UserHive, "Run"), new(UserHive, "Run32"), new(MachineHive, "Run")],
            StartupSourceKind.UserFolder => [new(MachineHive, "StartupFolder")],
            StartupSourceKind.CommonFolder => [new(UserHive, "StartupFolder")],
            _ => []
        };
        foreach (var alternative in alternatives)
        {
            token.ThrowIfCancellationRequested();
            using var otherKey = OpenApprovalKey(alternative, NativeView, false);
            if (otherKey is not null && HasRegistryValue(otherKey, target.RawName))
                return "在另一启动批准范围中发现同名记录，不能确认只影响选中的入口。";
        }

        if (location.Hive == MachineHive)
        {
            using var alternateViewKey = OpenApprovalKey(location, AlternateView, false);
            if (alternateViewKey is not null && HasRegistryValue(alternateViewKey, target.RawName))
                return "32 位视图中还存在同名批准记录，不能安全确定批准记录的位置。";
        }
        return null;
    }

    private static unsafe bool HasRegistryValue(SafeRegistryHandle key, string name)
    {
        uint length = 0;
        int status = QueryStartupValue(key, name, 0, out _, null, ref length);
        return status switch { 0 => true, MissingValue => false, _ => throw new Win32Exception(status) };
    }

    private static unsafe bool HasNonzeroOrUnrecognizedDword(SafeRegistryHandle key, string name)
    {
        uint value = 0, length = sizeof(uint);
        int status = QueryStartupValue(key, name, 0, out uint type, (byte*)&value, ref length);
        return status switch
        {
            0 => type != RegDword || length != sizeof(uint) || value != 0,
            MissingValue => false,
            MoreData => true,
            _ => throw new Win32Exception(status)
        };
    }

    private static unsafe bool HasDefaultShell(SafeRegistryHandle machineLogon)
    {
        // One exact literal and terminating NUL are supported. Never resolve another path.
        const string explorer = "explorer.exe";
        Span<char> chars = stackalloc char[explorer.Length + 1];
        uint size = (uint)(chars.Length * sizeof(char));
        int status;
        uint type;
        fixed (char* p = chars)
            status = QueryStartupValue(machineLogon, "Shell", 0, out type, (byte*)p, ref size);
        if (status is MissingValue or MoreData) return false;
        if (status != 0) throw new Win32Exception(status);
        return type == RegString && size == (uint)(chars.Length * sizeof(char)) && chars[^1] == '\0' &&
            chars[..^1].Equals(explorer.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe bool NativeWindows11()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return false;

        var version = new OsVersionInfo { Size = (uint)sizeof(OsVersionInfo) };
        return RtlGetVersion(ref version) == 0 && version.ProductType == 1 /* VER_NT_WORKSTATION */ &&
            version.Major == 10 && version.Minor == 0 &&
            version.Build is 22000 or 22621 or 22631 or 26100 or 26200 or 26300 or 28000;
    }

    private static string? ManagedDeviceReason()
    {
        const string unverified = "无法确认本机设备管理状态，启动批准状态不可修改。";
        int result = NetGetJoinInformation(0, out nint workgroup, out int status);
        try
        {
            if (result != 0 || status is < 1 or > 3) return unverified;
            if (status == 3 /* NetSetupDomainName */) return "设备已加入 Windows 域，启动批准状态不可修改。";
        }
        finally { if (workgroup != 0) _ = NetApiBufferFree(workgroup); }

        result = NetGetAadJoinInformation(0, out nint directoryInfo);
        try
        {
            // HRESULT: an unmanaged local account can report S_FALSE with no join info.
            if (result < 0) return unverified;
            if (directoryInfo != 0) return "设备或工作账户受到组织目录管理，启动批准状态不可修改。";
        }
        finally { if (directoryInfo != 0) NetFreeAadJoinInformation(directoryInfo); }

        return IsDeviceRegisteredWithManagement(out int registered, 0, 0) != 0
            ? unverified
            : registered != 0 ? "设备已注册移动设备管理（MDM），启动批准状态不可修改。" : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OsVersionInfo
    {
        internal uint Size, Major, Minor, Build, Platform;
        internal fixed char ServicePack[128];
        internal ushort ServicePackMajor, ServicePackMinor, SuiteMask;
        internal byte ProductType, Reserved;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlGetVersion(ref OsVersionInfo version);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetGetJoinInformation(nint server, out nint name, out int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(nint buffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetGetAadJoinInformation(nint tenant, out nint info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern void NetFreeAadJoinInformation(nint info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("MDMRegistration.dll", ExactSpelling = true)]
    private static extern int IsDeviceRegisteredWithManagement(out int registered, uint upnLength, nint upn);

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OpenStartupKey(SafeRegistryHandle key, string path, uint options, uint access, out SafeRegistryHandle child);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe int QueryStartupValue(SafeRegistryHandle key, string name, nint reserved, out uint type, byte* data, ref uint size);

    [DllImport("advapi32.dll", EntryPoint = "RegSetValueExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe int SetStartupValue(SafeRegistryHandle key, string name, uint reserved, uint type, byte* data, uint size);
}
