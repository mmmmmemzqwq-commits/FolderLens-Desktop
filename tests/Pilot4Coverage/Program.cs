using System.Text.Json;
using FolderLens;
using Microsoft.Win32;

internal static class Program
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private const string Command = @"""C:\Fixture\Real Product.exe"" --login";
    private const string Source = "只读测试 Run";
    private static async Task Main(string[] args)
    {
        StartupItem Run(string name, StartupExecutableProbe? observed, string command = Command) =>
            StartupCatalog.DescribeRunValue(name, Source, command, RegistryValueKind.String, _ => observed);

        StartupFileMetadata meta = new("Sample Workbench", "Sample Publisher");
        var signed = Run("signed", new(meta, "Sample Publisher"));
        Equal(signed.Attribution.Source, StartupAttributionSource.SignedImage);
        Has(signed.Evidence, "产品名来自同一已签名文件");
        Has(signed.Evidence, "不证明安装或实际启动");

        var self = Run("self", new(meta, null));
        Equal(self.Attribution.Source, StartupAttributionSource.SelfReportedVersion);
        Has(self.Evidence, "文件自报");
        var mismatch = Run("mismatched publisher", new(meta, "Other Publisher"));
        Equal(mismatch.Attribution.Source, StartupAttributionSource.SelfReportedVersion);
        Has(mismatch.Evidence, "未证实归属");

        var incomplete = Run("only publisher", new(new(null, "Sample Publisher"), "Sample Publisher"));
        Equal(incomplete.Attribution.Source, StartupAttributionSource.Filename);
        Has(incomplete.Evidence, "按文件名推测");
        var textNotEvidence = Run("display text is not evidence", new(new("已核实", "Sample Publisher"), null));
        Equal(textNotEvidence.Attribution.Source, StartupAttributionSource.SelfReportedVersion);
        Equal(Run("signer only", new(null, "Sample Publisher")).Attribution.Source, StartupAttributionSource.Filename);
        Equal(Run("no file", null).Attribution.Source, StartupAttributionSource.Filename);
        Equal(Run("escaped company", new(new("Test", "Sample\u202EPublisher"), "Sample\u202EPublisher")).Attribution.Source,
            StartupAttributionSource.SelfReportedVersion);

        var absent = Run("no explicit target", new(meta, "Sample Publisher"), @"%APPDATA%\workbench.exe");
        Equal(absent.Attribution.Source, StartupAttributionSource.Unresolved);
        var host = StartupCatalog.DescribeRunValue("interpreter", Source, @"C:\Fixture\powershell.exe script.ps1",
            RegistryValueKind.String, _ => throw new InvalidOperationException("Do not inspect a host as its payload"));
        Equal(host.Attribution.Source, StartupAttributionSource.Unresolved);
        var renamedHost = Run("renamed host", new(new("Host Product", "Sample Publisher"), "Sample Publisher",
            OriginalFileName: "PowerShell.EXE"));
        Equal(renamedHost.Attribution.Source, StartupAttributionSource.Unresolved);
        var shortcut = StartupCatalog.DescribeStaticShortcut("short.lnk", Source, @"C:\Fixture\Real Product.exe",
            _ => new(meta, "Sample Publisher"));
        Equal(shortcut.Attribution.Source, StartupAttributionSource.StaticShortcut);
        Has(shortcut.Evidence, "静态线索");

        var contradictoryText = absent with { Name = "wording alone", Evidence = "已核实：看起来像有效的归属依据" };
        int writes = 0, settings = 0;
        using (var session = new DesktopStartupSession(_ => new([signed, self, mismatch, incomplete,
                textNotEvidence, absent, host, shortcut, contradictoryText], []),
            (_, _, _) => { writes++; throw new InvalidOperationException("Unexpected write"); },
            _ => settings++))
        {
            var output = JsonSerializer.SerializeToElement(
                await session.ExecuteAsync("startup.list", JsonSerializer.SerializeToElement(new { }), CancellationToken.None), Wire);
            var rows = output.GetProperty("rows").EnumerateArray().ToDictionary(r => (string)r.GetProperty("name").GetString()!);
            foreach (var (item, expected) in new[] { (signed, "verified"), (self, "inferred"), (mismatch, "inferred"),
                (incomplete, "inferred"), (textNotEvidence, "inferred"), (absent, "unverified"), (host, "unverified"),
                (shortcut, "inferred"), (contradictoryText, "unverified") })
            {
                var row = rows[item.Name];
                Equal(row.GetProperty("attribution").GetString(), expected);
                Equal(row.GetProperty("status").GetString(), "unknown");
                Equal(row.GetProperty("canChange").GetBoolean(), false);
            }
        }
        Equal(writes + settings, 0);
        Console.WriteLine("PASS typed attribution + browser wire projection: 3 levels, signed-or-self-reported/mismatch/filename/host/shortcut/format negatives (synthetic signer evidence only)");
        if (args is ["--signed-sample", var file]) LiveSignedCopy(file);
        else Console.WriteLine("NOT RUN native signature integration (pass --signed-sample with a known signed EXE)");
    }

    private static void LiveSignedCopy(string file)
    {
        var root = Directory.CreateTempSubdirectory("FolderLens-Pilot4-signature-");
        string copy = Path.Combine(root.FullName, "copied-signed.exe");
        string unsigned = Path.Combine(root.FullName, "copied-unsigned.exe");
        try
        {
            File.Copy(file, copy, overwrite: false);
            File.Copy(Environment.ProcessPath!, unsigned, overwrite: false);
            StartupItem Read(string name, string image) => StartupCatalog.DescribeRunValue(name, Source,
                "\"" + image + "\"", RegistryValueKind.String, CancellationToken.None);
            var observed = Read("known signed copy", copy);
            Equal(observed.Attribution.Source, StartupAttributionSource.SignedImage, observed.Evidence);
            Has(observed.Evidence, "产品名来自同一已签名文件");
            Equal(Read("locally built test host", unsigned).Attribution.Source == StartupAttributionSource.SignedImage, false);
            Console.WriteLine("PASS native Authenticode: machine-root verified clean copy; locally built unsigned copy not verified (no executable launched or registry read/written)");
        }
        finally
        {
            File.Delete(unsigned); File.Delete(copy);
            root.Delete(recursive: false);
        }
        Equal(Directory.Exists(root.FullName), false);
        Console.WriteLine("PASS signature sample copies removed");
    }

    private static void Has(string value, string fragment)
    {
        if (!value.Contains(fragment, StringComparison.Ordinal)) throw new InvalidOperationException($"Expected '{fragment}' in '{value}'");
    }
    private static void Equal<T>(T value, T expected, string? detail = null)
    {
        if (!EqualityComparer<T>.Default.Equals(value, expected))
            throw new InvalidOperationException($"Expected {expected}; got {value}. {detail}");
    }
}
