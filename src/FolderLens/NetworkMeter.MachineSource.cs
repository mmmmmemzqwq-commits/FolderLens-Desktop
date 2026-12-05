using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;

namespace FolderLens;

internal static unsafe class NetworkMeterMachineSource
{
    private const int MibIfTableRaw = 1;
    private const uint ErrorAccessDenied = 5;
    private const uint IfOperStatusUp = 1, IfAdminStatusUp = 1;
    private const uint MediaConnectStateUnknown = 0;
    private const uint MediaConnectStateConnected = 1;
    private const uint IfTypeSoftwareLoopback = 24;
    private const uint IfTypeVirtual = 53, IfTypeTunnel = 131;
    private const uint NdisMediumTunnel = 15;
    private const uint NdisMediumLoopback = 17;
    private const uint AccessLoopback = 1;
    private const byte HardwareInterface = 1 << 0;
    private const byte ExcludedInterfaceFlags = (1 << 1) | (1 << 3) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7);
    private const int AliasCapacity = 257, MaxDisplayAlias = 120;

    internal static MachineTrafficReading Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MibIfTable2* table = null;
        try
        {
            uint status = GetIfTable2Ex(MibIfTableRaw, out table);
            if (status != 0 || table == null)
            {
                string reason = status == ErrorAccessDenied ? "权限不足" : $"失败（Windows {status}）";
                string issue = $"Windows 网卡采样{reason}。";
                return new MachineTrafficReading([], issue + " 速率未知。", false) { Issue = issue };
            }

            if (table->NumEntries > 8192)
            {
                const string issue = "Windows 网卡表超出采样上限。";
                return new MachineTrafficReading([], issue + " 总量未知。", false) { Issue = issue };
            }

            var rows = new List<MachineTrafficCounter>();
            MibIfRow2* first = &table->FirstRow;
            for (int i = 0; i < table->NumEntries; i++)
            {
                token.ThrowIfCancellationRequested();
                MibIfRow2* row = first + i;
                if (!IsActiveInterface(row->InterfaceLuid, row->OperStatus, row->AdminStatus, row->MediaConnectState,
                    row->Type, row->TunnelType, row->MediaType, row->AccessType, row->InterfaceFlags, out bool isVirtual))
                    continue;
                if (rows.Count == NetworkMeter.MaxMachineInterfaces)
                {
                    const string issue = "活跃网卡数量超过采样上限。";
                    return new([], issue + " 总量未知。", false) { Issue = issue };
                }
                rows.Add(new MachineTrafficCounter(row->InterfaceLuid, row->OutOctets, row->InOctets)
                {
                    Name = InterfaceName(new ReadOnlySpan<char>(row->Alias, AliasCapacity), row->InterfaceIndex, row->InterfaceLuid),
                    IsVirtual = isVirtual
                });
            }

            return rows.Count == 0
                ? new MachineTrafficReading([], "Windows 未报告符合条件的活跃网卡，速率未知。", true)
                : new MachineTrafficReading(rows,
                    $"活跃网卡：{rows.Count} 个（物理或虚拟，按 Windows 驱动报告）。合计含局域网，跨网卡流量可能重复；不代表公网速率。",
                    true);
        }
        finally
        {
            if (table != null)
            {
                FreeMibTable(table);
            }
        }
    }

    internal static bool IsActiveInterface(ulong luid, uint operational, uint administrative, uint mediaState,
        uint type, uint tunnelType, uint medium, uint accessType, byte flags, out bool isVirtual)
    {
        isVirtual = (flags & HardwareInterface) == 0 || type is IfTypeVirtual or IfTypeTunnel ||
            tunnelType != 0 || medium == NdisMediumTunnel;
        return luid != 0 && operational == IfOperStatusUp && administrative == IfAdminStatusUp &&
            type != IfTypeSoftwareLoopback && medium != NdisMediumLoopback && accessType != AccessLoopback &&
            (flags & ExcludedInterfaceFlags) == 0 &&
            (mediaState == MediaConnectStateConnected || (isVirtual && mediaState == MediaConnectStateUnknown));
    }

    internal static string InterfaceName(ReadOnlySpan<char> alias, uint index, ulong key)
    {
        if (alias.Length > AliasCapacity) alias = alias[..AliasCapacity];
        int nul = alias.IndexOf('\0');
        if (nul > 0)
        {
            var safe = new StringBuilder(MaxDisplayAlias);
            foreach (Rune rune in alias[..nul].EnumerateRunes())
            {
                if (safe.Length + rune.Utf16SequenceLength > MaxDisplayAlias) break;
                UnicodeCategory category = Rune.GetUnicodeCategory(rune);
                if (Rune.IsControl(rune) || category is UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar)
                    safe.Append(' ');
                else
                    safe.Append(rune.ToString());
            }
            string name = safe.ToString().Trim();
            if (name.Length > 0) return name;
        }
        return "网卡 " + (index != 0 ? index.ToString(CultureInfo.InvariantCulture) : key.ToString(CultureInfo.InvariantCulture));
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetIfTable2Ex(int level, out MibIfTable2* table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void FreeMibTable(MibIfTable2* memory);

    // The enclosing layout supplies the alignment padding before the first row.
    // All members are blittable; pointer arithmetic uses the native row stride.
    [StructLayout(LayoutKind.Sequential)]
    private struct MibIfTable2
    {
        public uint NumEntries;
        public MibIfRow2 FirstRow;
    }

    // MIB_IF_ROW2 from the Windows SDK (netioapi.h).
    [StructLayout(LayoutKind.Sequential)]
    private struct MibIfRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        public fixed char Alias[257];
        public fixed char Description[257];
        public uint PhysicalAddressLength;
        public fixed byte PhysicalAddress[32];
        public fixed byte PermanentPhysicalAddress[32];
        public uint Mtu;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte InterfaceFlags;
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed;
        public ulong ReceiveLinkSpeed;
        public ulong InOctets;
        public ulong InUcastPkts;
        public ulong InNUcastPkts;
        public ulong InDiscards;
        public ulong InErrors;
        public ulong InUnknownProtos;
        public ulong InUcastOctets;
        public ulong InMulticastOctets;
        public ulong InBroadcastOctets;
        public ulong OutOctets;
        public ulong OutUcastPkts;
        public ulong OutNUcastPkts;
        public ulong OutDiscards;
        public ulong OutErrors;
        public ulong OutUcastOctets;
        public ulong OutMulticastOctets;
        public ulong OutBroadcastOctets;
        public ulong OutQLen;
    }
}
