using System.Globalization;

namespace FolderLens;

internal sealed partial class DesktopDiskSession
{
    private DiagnosticDiskSnapshot? _diagnostic;
    // Link comparisons to this exact observed scan without keeping a second full ScanResult alive.
    private WeakReference<ScanResult>? _diagnosticRoot;

    internal bool HasDiagnosticSnapshot { get { lock (_gate) return _diagnostic is not null; } }

    internal DiagnosticDiskSnapshot? GetDiagnosticSnapshot()
    {
        lock (_gate)
            return _diagnostic is { } snapshot ? snapshot with { Top = [.. snapshot.Top], Changes = [.. snapshot.Changes] } : null;
    }

    private static DiagnosticDiskSnapshot CreateDiagnosticSnapshot(ScanResult root, string? free, string? total,
        decimal? measured, string quality)
    {
        static decimal? Capacity(string? value) =>
            decimal.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out decimal bytes) ? bytes : null;
        // The successful manual scanner has already ordered this list by decreasing measured size.
        var top = root.Rows.Take(10)
            .Select(row => new DiagnosticDiskEntry(row.Name, row.Issues == ScanIssue.None ? row.Bytes : null))
            .ToArray();
        return new(root.RootPath!, Capacity(free), Capacity(total), measured, quality != "complete", top, [])
        {
            RootIdentity = root.RootIdentity is { } id && id.File != default ?
                new(id.VolumeSerial, id.File.Low, id.File.High) : null,
        };
    }

    private void AttachDiagnosticGrowth(ScanResult root, IReadOnlyList<ScanChange> changes)
    {
        if (_diagnostic is not { } snapshot || _diagnosticRoot?.TryGetTarget(out var observed) != true ||
            !ReferenceEquals(observed, root)) return;
        // The compare engine leaves Delta unknown whenever arithmetic is not justified.
        var growth = changes.TakeWhile(row => row.Delta is > 0)
            .Take(5).Select(row => new DiagnosticDiskChange(row.Name, row.Delta)).ToArray();
        _diagnostic = snapshot with { Changes = growth };
    }
}
