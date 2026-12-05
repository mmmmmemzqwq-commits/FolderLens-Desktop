namespace FolderLens;

internal enum CleanupCacheAnchor { Local, Roaming }

internal sealed record CleanupCacheRoot(TempSourceRule Rule, CleanupCacheAnchor Anchor,
    IReadOnlyList<string> Parts, IReadOnlyList<string> Processes);

// Only fixed, ordinary cache subdirectories. An application profile/data folder,
// extension store, installation tree or the entire npm cache is never a source.
internal static class CleanupRuleCatalog
{
    private static readonly CleanupCacheRoot[] Roots =
    [
        Local(TempSourceRule.WindowsReports, ["Microsoft", "Windows", "WER", "ReportArchive"], "WerFault.exe", "WerFaultSecure.exe", "wermgr.exe"),
        Local(TempSourceRule.WindowsReports, ["Microsoft", "Windows", "WER", "ReportQueue"], "WerFault.exe", "WerFaultSecure.exe", "wermgr.exe"),
        // Resident services and control panels do not reserve the entire shader cache.
        // Each file still requires the exclusive rename handle at preview and stage.
        Local(TempSourceRule.ShaderCaches, ["D3DSCache"]),
        Local(TempSourceRule.ShaderCaches, ["NVIDIA", "DXCache"]),
        Local(TempSourceRule.ShaderCaches, ["NVIDIA", "GLCache"]),
        Local(TempSourceRule.ShaderCaches, ["AMD", "DxCache"]),
        .. Electron(CleanupCacheAnchor.Local, ["Steam", "htmlcache"], "steam.exe", "steamwebhelper.exe"),
        .. Electron(CleanupCacheAnchor.Roaming, ["Code"], "Code.exe"),
        .. Electron(CleanupCacheAnchor.Roaming, ["discord"], "Discord.exe"),
        .. Electron(CleanupCacheAnchor.Roaming, ["LarkShell"], "Lark.exe", "LarkShell.exe"),
        .. Electron(CleanupCacheAnchor.Roaming, ["DingTalk"], "DingTalk.exe"),
        .. Electron(CleanupCacheAnchor.Roaming, ["Tencent", "WeMeet"], "wemeetapp.exe", "WeMeet.exe"),
        .. Electron(CleanupCacheAnchor.Local, ["Netease", "CloudMusic"], "cloudmusic.exe"),
        .. Electron(CleanupCacheAnchor.Local, ["Tencent", "QQMusic"], "QQMusic.exe"),
        // _npx contains working packages, not just download cache data.
        Local(TempSourceRule.DeveloperCaches, ["npm-cache", "_cacache"], "node.exe", "npm.exe", "npx.exe"),
        Local(TempSourceRule.DeveloperCaches, ["pip", "Cache"], "python.exe", "pythonw.exe", "python3.exe", "py.exe", "pip.exe", "pip3.exe")
    ];

    private static readonly string[] ProtectedNames =
    [
        ".env", ".ssh", ".gnupg", ".npmrc", ".pypirc", ".git", "credentials", "credential", "password", "passwords",
        "passwd", "tokens", "token", "auth", "oauth", "keychain", "secrets", "secret", "apikey", "api_key", "api key",
        "privatekey", "private_key", "private key", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "known_hosts",
        "account", "accounts", "config", "settings", "profile", "userdata", "user data", "chat", "chats", "messages",
        "install", "installer", "installers", "installation", "update", "updates", "updater", "upgrade", "upgrades",
        "download", "downloads", "package-lock.json", "package.json", "node_modules", "site-packages", "registry",
        "WinSxS", "DriverStore", "SoftwareDistribution"
    ];
    private static readonly string[] ProtectedPrefixes = ["install", "update", "upgrade", "credential", "password", "privatekey", "private-key", "api-key", "access-token"];
    private static readonly string[] ProtectedExtensions = [".key", ".pem", ".pfx", ".p12", ".ppk", ".kdb", ".kdbx", ".exe", ".dll", ".msi", ".msix", ".sys"];

    internal static bool IsCatalogRule(TempSourceRule rule) => rule is TempSourceRule.WindowsReports or
        TempSourceRule.ShaderCaches or TempSourceRule.AppCaches or TempSourceRule.DeveloperCaches;

    internal static IEnumerable<CleanupCacheRoot> ForRule(TempSourceRule rule) => Roots.Where(root => root.Rule == rule);

    internal static CleanupCacheRoot? Match(TempSourceRule rule, IReadOnlyList<string> parts) => ForRule(rule).FirstOrDefault(root =>
        root.Parts.SequenceEqual(parts, StringComparer.OrdinalIgnoreCase));

    internal static bool IsProtectedName(string name) =>
        ProtectedNames.Any(x => name.Equals(x, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(x, StringComparison.OrdinalIgnoreCase) && name.Length > x.Length &&
            name[x.Length] is '.' or '-' or '_' or ' ') ||
        ProtectedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
        ProtectedExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) ||
        name.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase) ||
        name.Any(ch => char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format);

    private static CleanupCacheRoot Local(TempSourceRule rule, string[] parts, params string[] processes) =>
        new(rule, CleanupCacheAnchor.Local, Array.AsReadOnly(parts), Array.AsReadOnly(processes));

    private static CleanupCacheRoot[] Electron(CleanupCacheAnchor anchor, string[] path, params string[] processes) =>
    [
        new(TempSourceRule.AppCaches, anchor, Array.AsReadOnly<string>([.. path, "Cache", "Cache_Data"]), Array.AsReadOnly(processes)),
        new(TempSourceRule.AppCaches, anchor, Array.AsReadOnly<string>([.. path, "Code Cache"]), Array.AsReadOnly(processes)),
        new(TempSourceRule.AppCaches, anchor, Array.AsReadOnly<string>([.. path, "GPUCache"]), Array.AsReadOnly(processes))
    ];
}
