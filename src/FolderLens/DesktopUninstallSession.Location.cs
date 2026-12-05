using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class DesktopUninstallSession
{
    private sealed record LocationWitness(string Path, DirectoryIdentity Identity);

    // Display-only registry metadata. Do not visit the path here: apps.location
    // and the uninstall verifier establish independent identities when needed.
    private static string? RegisteredLocationLabel(string? raw)
    {
        if (raw is not { Length: >= 4 and <= 1024 } || raw.AsSpan(2).ContainsAny("/:%\"<>|?*".AsSpan()))
            return null;
        if (!char.IsAsciiLetter(raw[0]) || raw[1] != ':' || raw[2] != '\\') return null;
        foreach (var rune in raw.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return null;
        string path = Path.TrimEndingDirectorySeparator(raw);
        foreach (string part in path[3..].Split('\\'))
        {
            if (part.Length is 0 or > 255 || part[^1] is '.' or ' ') return null;
            string device = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
            if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
                    device.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(device[3]))
                return null;
        }
        try
        {
            return string.Equals(LocalDirectory.NormalizePath(path), path, StringComparison.OrdinalIgnoreCase) &&
                LocalDirectory.IsFixedDrive(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<object> LocationAsync(string id, CancellationToken caller)
    {
        object view;
        LocationWitness witness;
        Work work;
        lock (_gate)
        {
            RequireOpen(caller);
            if (_leftover is not { } offered || offered.Id != id) return new { id, path = (string?)null };
            view = _view;
            witness = offered.Witness;
            work = BeginWork(caller);
        }
        var worker = work.Start(() => ReadLocation(witness.Path, work.Token));
        try
        {
            LocationWitness? observed;
            try { observed = await work.WaitAsync(worker).ConfigureAwait(false); }
            catch (TimeoutException) { observed = null; }
            lock (_gate)
            {
                RequireOpen(caller);
                return new { id, path = _view == view && _leftover is { } current && current.Id == id &&
                    current.Witness == witness && observed == witness ? witness.Path : null };
            }
        }
        finally { EndWork(work, worker); }
    }

    private static LocationWitness? ReadLocation(string? raw, CancellationToken token)
    {
        if (raw is not { Length: >= 4 and <= 1024 } || raw.IndexOfAny(['/', '%']) >= 0 || raw.Any(char.IsControl)) return null;
        var parents = new List<SafeFileHandle>();
        try
        {
            string path = LocalDirectory.NormalizePath(raw);
            if (path.Length <= 3 || !string.Equals(path, raw.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                !LocalDirectory.IsFixedDrive(path)) return null;
            using var folder = LocalDirectory.OpenPath(path, true, token, out _, parents);
            if (folder is null || LocalDirectory.CheckDirectory(folder, recovery: true) != ScanIssue.None ||
                parents.Any(parent => LocalDirectory.CheckDirectory(parent, recovery: true) != ScanIssue.None) ||
                LocalDirectory.GetIdentity(folder) is not { } identity ||
                LocalHandlePath.GetCanonicalPath(folder) is not { } canonical ||
                !string.Equals(canonical, path, StringComparison.OrdinalIgnoreCase))
                return null;
            return new(canonical, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally { foreach (var parent in parents) parent.Dispose(); }
    }
}
