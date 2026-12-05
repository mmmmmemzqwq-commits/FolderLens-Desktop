namespace FolderLens;

internal interface IPilotUninstallBackend
{
    InstalledInventory List(CancellationToken token);
    PilotUninstallDecision Inspect(InstalledAppUninstallRegistration registration, CancellationToken token);
    PilotUninstallReceipt Submit(InstalledAppUninstallRegistration registration, PilotUninstallDecision expected, CancellationToken token, nint owner);
    RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token);
    PilotUninstallDecision InspectModern(ModernAppRegistration registration, CancellationToken token) =>
        new("unsupported", "请在 Windows 应用列表中查看可用的卸载选项。", null, [], false, "");
    PilotUninstallReceipt SubmitModern(ModernAppRegistration registration, PilotUninstallDecision expected, CancellationToken token) =>
        new("notSent", "未提交商店应用移除请求。", false);
    RegistrationRemovalStatus CheckModern(ModernAppRegistration registration, CancellationToken token) =>
        RegistrationRemovalStatus.Unknown;
}

// Stamp identifies the exact host-verified target; it is not a command or WebView capability.
internal sealed record PilotUninstallDecision(string State, string Message, string? Path, string[] Arguments, bool MayPrompt, string Stamp)
{
    internal string? Signature { get; init; }
    // Placement warning only; not a statement about the target's ACL or permission to execute.
    internal bool? NonStandardDirectory { get; init; }
}
internal sealed record PilotUninstallReceipt(string State, string Message, bool CanCheck);
