namespace FolderLens;

internal sealed partial class AiProvider
{
    // Explicit one-off assessments authorize against the saved provider revision;
    // they do not inherit the opt-in requirement for autonomous tool execution.
    internal DiagnosticContextBuilder.FieldScrubber CreateCleanupRedactor(string revision, CancellationToken token)
    {
        var record = ReadAuthorizedRecord(revision, token);
        var sensitive = new AiDiagnosticRedactor(record.Key);
        try
        {
            return new(Environment.UserName, Environment.MachineName, record.RedactLocalNames,
                sensitive.Mask, sensitive.Dispose);
        }
        catch
        {
            sensitive.Dispose();
            throw;
        }
    }
}
