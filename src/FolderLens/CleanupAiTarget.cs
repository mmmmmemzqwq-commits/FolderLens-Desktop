namespace FolderLens;

// Host-issued assessment metadata only. This type never carries a filesystem path,
// a credential, a native operation token, or an action that a model can invoke.
internal sealed record CleanupAiTarget(string Id, string Category, string? Name, string? Bytes,
    int? AgeDays, string Source, CleanupRiskMeta Risk, string? Battery = null);
