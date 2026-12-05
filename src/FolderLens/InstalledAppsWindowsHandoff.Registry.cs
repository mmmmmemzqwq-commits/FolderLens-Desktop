using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class InstalledAppsCatalog
{
    // ARP does not publish a documented mapping from a row to its registry key. Enumerate every
    // exact-name candidate across hives/views, independently of catalog display/visibility policy.
    // Unrelated fields (Publisher, EstimatedSize, etc.) cannot obscure this name-only scan.
    internal static unsafe IReadOnlyList<InstalledAppRegistrationId>? ReadWindowsHandoffNameMatches(
        string name, CancellationToken token)
    {
        CatalogSource[] sources = Environment.Is64BitOperatingSystem
            ? [CatalogSource.CurrentUser, CatalogSource.LocalMachine64, CatalogSource.LocalMachine32]
            : [CatalogSource.CurrentUser, CatalogSource.LocalMachine];
        var matches = new List<InstalledAppRegistrationId>(2);
        char* keyBuffer = stackalloc char[MaxSubKeyChars + 1];
        foreach (CatalogSource source in sources)
        {
            token.ThrowIfCancellationRequested();
            var (hive, view) = SourceHandles(source);
            int status = OpenRoot(hive, view, token, out var root);
            using (root)
            {
                if (status is FileNotFound or PathNotFound) continue;
                if (status != 0 || root is null) return null;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (uint index = 0; ; ++index)
                {
                    token.ThrowIfCancellationRequested();
                    uint length = MaxSubKeyChars + 1;
                    status = RegEnumKeyExW(root, index, keyBuffer, ref length, 0, 0, 0, 0);
                    if (status == NoMoreItems) break;
                    if (status != 0 || index >= MaxEntriesPerSource || length > MaxSubKeyChars) return null;
                    var keyName = new string(keyBuffer, 0, (int)length);
                    if (!IsSingleComponent(keyName) || !seen.Add(keyName)) return null;
                    using var child = OpenComponent(root.DangerousGetHandle(), keyName, QueryValue | view, out _);
                    GC.KeepAlive(root);
                    if (child is null || !TryReadWindowsHandoffName(child, out string? label)) return null;
                    if (label is null || !InstalledAppsWindowsHandoff.SameName(label, name)) continue;
                    if (matches.Count >= InstalledAppsWindowsHandoff.MaxSameNameRows) return null; // Never use a partial inventory.
                    matches.Add(new(source, keyName));
                }
            }
        }
        return matches;
    }

    private static unsafe bool TryReadWindowsHandoffName(SafeRegistryHandle key, out string? name)
    {
        name = null;
        Span<byte> data = stackalloc byte[(MaxValueChars + 1) * sizeof(char)];
        uint length = (uint)data.Length;
        uint type;
        int status;
        fixed (byte* pointer = data)
            status = RegQueryValueExW(key, "DisplayName", 0, out type, pointer, ref length);
        if (status == FileNotFound) return true;
        if (status != 0 || length > data.Length || (length & 1) != 0) return false;
        if (type is not (RegSz or RegExpandSz)) return false;
        string value = Encoding.Unicode.GetString(data[..(int)length]);
        int firstTerminator = value.IndexOf('\0');
        // A Shell display label is NUL-terminated. A malformed value cannot hide a candidate
        // with a matching visible prefix, but needn't block a different product's handoff.
        name = firstTerminator >= 0 ? value[..firstTerminator] : value;
        return true;
    }
}
