namespace FolderLens;

internal sealed record DiagnosticSnapshots(DiagnosticDiskSnapshot? Disk, DiagnosticStartupSnapshot? Startup,
    DiagnosticAppsSnapshot? Apps, DiagnosticNetworkSnapshot? Network);
internal sealed record DiagnosticDiskSnapshot(string RootPath, decimal? FreeBytes, decimal? TotalBytes, decimal? ScannedBytes,
    bool Partial, DiagnosticDiskEntry[] Top, DiagnosticDiskChange[] Changes)
{
    // Native handoff only: never put file-system identities in previews or model payloads.
    [System.Text.Json.Serialization.JsonIgnore]
    internal DiagnosticDiskIdentity? RootIdentity { get; init; }
}
internal readonly record struct DiagnosticDiskIdentity(ulong VolumeSerial, ulong FileIdLow, ulong FileIdHigh);
internal sealed record DiagnosticDiskEntry(string Name, decimal? Bytes);
internal sealed record DiagnosticDiskChange(string Name, decimal? DeltaBytes);
internal sealed record DiagnosticStartupSnapshot(DiagnosticStartupEntry[] Rows, bool Partial, int Count, int EnabledCount,
    int DisabledCount, int UnknownCount);
internal sealed record DiagnosticStartupEntry(string Name, string Source, string Attribution, string? Publisher);
internal sealed record DiagnosticAppsSnapshot(DiagnosticAppEntry[] Rows, bool Partial, int Count);
internal sealed record DiagnosticAppEntry(string Name, string? Publisher, decimal? Bytes, string Source);
internal sealed record DiagnosticNetworkSnapshot(DiagnosticNetworkEntry[] Rows, string Mode, bool Partial,
    double? MachineUpBps, double? MachineDownBps);
internal sealed record DiagnosticNetworkEntry(string Name, double? UploadRate, double? DownloadRate, int? TcpConnections);

internal sealed record DiagnosticSystemSnapshot(string? Windows, uint? LogicalProcessors, ulong? MemoryBytes,
    uint? MemoryLoadPercent, DiagnosticFixedDrive[] FixedDrives);
internal sealed record DiagnosticFixedDrive(char Letter, uint? FreePercent);
internal sealed record DiagnosticAttachment(string Text, string[] Modules);
