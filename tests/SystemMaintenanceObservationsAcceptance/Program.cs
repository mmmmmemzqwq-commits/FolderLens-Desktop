using FolderLens;
using System.Runtime.InteropServices;

static void Same<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; got {actual}.");
}

const string englishDism = """
    Component Store (WinSxS) information:
    Actual Size of Component Store : 6.50 GB
        Backups and Disabled Features : 1.50 GB
        Cache and Temporary Data : 128 KB
    Component Store Cleanup Recommended : Yes
    The operation completed successfully.
    """;
const string chineseDism = """
    组件存储(WinSxS)信息:
        备份和已禁用的功能： 2 MB
        缓存和临时数据 : 1 KB
    推荐使用组件存储清理 : 否
    操作成功完成。
    """;
Same(new MaintenanceComponentAnalysis("1610743808", true), SystemMaintenanceObservations.ParseDism(englishDism));
Same(new MaintenanceComponentAnalysis("2098176", false), SystemMaintenanceObservations.ParseDism(chineseDism));
Same(new MaintenanceComponentAnalysis(null, true), SystemMaintenanceObservations.ParseDism("Component Store Cleanup Recommended : Yes"));
Same(new MaintenanceComponentAnalysis(null, null), SystemMaintenanceObservations.ParseDism(englishDism + "\nError: 740"));
Same(new MaintenanceComponentAnalysis(null, null), SystemMaintenanceObservations.ParseDism(englishDism + "\nComponent Store Cleanup Recommended : No"));
Same(new MaintenanceComponentAnalysis(null, null), SystemMaintenanceObservations.ParseDism(englishDism + "\nBackups and Disabled Features : 2 GB"));
Same(new MaintenanceComponentAnalysis(null, true), SystemMaintenanceObservations.ParseDism(englishDism.Replace("1.50 GB", "-100 MB")));
Same(new MaintenanceComponentAnalysis(null, true), SystemMaintenanceObservations.ParseDism(englishDism.Replace("1.50 GB", "9999999999999999 TB")));
Same(new MaintenanceComponentAnalysis(null, null), SystemMaintenanceObservations.ParseDism(new string(' ', 65_537) + englishDism));
Same(new MaintenanceComponentAnalysis(null, null), SystemMaintenanceObservations.ParseDism("Actual Size of Component Store : 100 GB"));
Console.WriteLine("PASS: DISM bilingual field matching, overhead only, conflict/error/overflow and excess input handling");

Same("enabled", SystemMaintenanceObservations.ParseCompact("The system is in the Compact state.\nIt will remain in this state unless an administrator changes it."));
Same("disabled", SystemMaintenanceObservations.ParseCompact("The system is not in the Compact state because Windows has determined that, it is not beneficial for this system."));
Same("disabled", SystemMaintenanceObservations.ParseCompact("系统未处于 Compact 状态。"));
Same("enabled", SystemMaintenanceObservations.ParseCompact("系统处于压缩状态。它将保持此状态，除非管理员更改它。"));
Same("disabled", SystemMaintenanceObservations.ParseCompact("系统不处于压缩状态，但在需要的情况下可能会变成压缩状态。"));
Same("unknown", SystemMaintenanceObservations.ParseCompact("CompactOS:query"));
Same("unknown", SystemMaintenanceObservations.ParseCompact("The system is in the Compact state.\nThe system is not in the Compact state."));
Same("unknown", SystemMaintenanceObservations.ParseCompact("Error: The system is in the Compact state."));
Same("unknown", SystemMaintenanceObservations.ParseCompact("无法查询系统的压缩状态: 拒绝访问。\n系统处于压缩状态。"));
Same("unknown", SystemMaintenanceObservations.ParseCompact(new string(' ', 65_537) + "The system is in the Compact state."));
Same(false, SystemMaintenanceObservations.HasPowerCfgError(null));
Same(false, SystemMaintenanceObservations.HasPowerCfgError("\r\n\t"));
Same(false, SystemMaintenanceObservations.HasPowerCfgError("已请求更改休眠文件。"));
Same(true, SystemMaintenanceObservations.HasPowerCfgError("Unable to perform operation. An unexpected error (0x65b) has occurred:"));
Same(true, SystemMaintenanceObservations.HasPowerCfgError("无法执行操作。出现意外错误 (0x65b)：函数在执行期间失败。"));
Same(true, SystemMaintenanceObservations.HasPowerCfgError("Hibernation failed with the following error: The request is not supported."));
Same(true, SystemMaintenanceObservations.HasPowerCfgError("下列项目使此系统的休眠操作无法执行。"));
Console.WriteLine("PASS: CompactOS bilingual output and contradictions, PowerCfg success/error diagnostics");

Same("absent", SystemMaintenanceObservations.DecodeBattery(true, 128));
foreach (byte flag in new byte[] { 0, 1, 2, 3, 4, 8, 12 }) Same("present", SystemMaintenanceObservations.DecodeBattery(true, flag));
foreach (byte flag in new byte[] { 16, 129, 255 }) Same("unknown", SystemMaintenanceObservations.DecodeBattery(true, flag));
Same("unknown", SystemMaintenanceObservations.DecodeBattery(false, 0));
Same("reduced", SystemMaintenanceObservations.DecodeHiberMode("present", true, 1, 1));
Same("full", SystemMaintenanceObservations.DecodeHiberMode("present", true, 1, 2));
Same("none", SystemMaintenanceObservations.DecodeHiberMode("absent", true, 0, 0));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("unknown", true, 1, 1));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("absent", true, 1, 2));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("present", true, 0, 1));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("present", true, 1, 0));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("present", true, 1, 3));
Same("unknown", SystemMaintenanceObservations.DecodeHiberMode("present", false, 1, 2));
Same("unknown", new MaintenanceHibernation("present", "513", "present").Mode);

using var fixture = new TemporaryRoot();
using var root = LocalDirectory.OpenPath(fixture.Path, list: false, default, out var problem);
if (root is null || problem != ScanIssue.None || LocalDirectory.GetIdentity(root) is not { } identity)
    throw new InvalidOperationException("Unable to pin the isolated fixture root.");
string file = Path.Join(fixture.Path, "hiberfil.sys");
Same(new MaintenanceHibernation("absent", null, "present"), SystemMaintenanceObservations.ReadHibernationMetadata(root, identity, "present"));
File.WriteAllBytes(file, new byte[513]);
Same(new MaintenanceHibernation("present", "513", "present"), SystemMaintenanceObservations.ReadHibernationMetadata(root, identity, "present"));
Same(new MaintenanceHibernation("unknown", null, "present"), SystemMaintenanceObservations.ReadHibernationMetadata(root, default, "present"));
File.Delete(file);
string anotherFile = Path.Join(fixture.Path, "original.dat");
File.WriteAllBytes(anotherFile, [13]);
fixture.AddHardLink(file, anotherFile);
Same(new MaintenanceHibernation("unknown", null, "present"), SystemMaintenanceObservations.ReadHibernationMetadata(root, identity, "present"));
File.Delete(file);
Directory.CreateDirectory(file);
Same(new MaintenanceHibernation("unknown", null, "absent"), SystemMaintenanceObservations.ReadHibernationMetadata(root, identity, "absent"));
Directory.Delete(file);
string target = Directory.CreateDirectory(Path.Join(fixture.Path, "target")).FullName;
File.WriteAllBytes(Path.Join(target, "sentinel"), [7]);
fixture.AddJunction(file, target);
Same(new MaintenanceHibernation("unknown", null, "present"), SystemMaintenanceObservations.ReadHibernationMetadata(root, identity, "present"));
Same((byte)7, File.ReadAllBytes(Path.Join(target, "sentinel"))[0]);
Console.WriteLine("PASS: battery states; fixed metadata lookup with absent/exact/identity-mismatch/directory/reparse cases; no real power or hibernation operation");

sealed class TemporaryRoot : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("FolderLens-6B-Observations-");
    private string? junction;
    public string Path => root.FullName;

    public void AddHardLink(string link, string target)
    {
        RequireFixturePaths(link, target);
        if (!CreateHardLinkW(link, target, 0)) throw new InvalidOperationException("Unable to create fixture hard link.");
    }

    public void AddJunction(string link, string target)
    {
        RequireFixturePaths(link, target);
        using var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            System.IO.Path.Join(Environment.SystemDirectory, "cmd.exe"), $"/d /c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        command.WaitForExit();
        if (command.ExitCode != 0) throw new InvalidOperationException(command.StandardError.ReadToEnd());
        junction = link;
    }

    private void RequireFixturePaths(string link, string target)
    {
        if (System.IO.Path.GetDirectoryName(link) != Path || System.IO.Path.GetDirectoryName(target) != Path)
            throw new ArgumentException("Fixture links must remain inside the owned test root.");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateHardLinkW(string link, string target, nint reserved);

    public void Dispose()
    {
        if (junction is not null) Directory.Delete(junction);
        var temp = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
        if (!string.Equals(System.IO.Path.GetDirectoryName(Path), temp, StringComparison.OrdinalIgnoreCase)
            || !root.Name.StartsWith("FolderLens-6B-Observations-", StringComparison.Ordinal)
            || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Refusing to remove an unexpected fixture path.");
        root.Delete(recursive: true);
    }
}
