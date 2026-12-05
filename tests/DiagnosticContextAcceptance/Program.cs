using System.Text;
using FolderLens;

const string User = "Alice.X";
const string Host = "QA-HOST";
var disk = new DiagnosticDiskSnapshot(@"C:\Users\ALICE.X\Downloads", 80, 100, 20, true,
    [new(@"\\qA-hOsT\private-share\Archive", 9), new(@"C:\Documents and Settings\ALICE~1\Legacy", 8),
     new(@"%USERPROFILE%\Desktop", 7), new(@"C:\Archive\token\DO_NOT_SHARE_ALPHA", 5),
     new("to\u202Eken=DO_NOT_SHARE_BETA", 4), new("设备QA-HOST和Alice.X", null),
     new(@"\\QA-HOST\Private Payroll\ShareArchiveTail", 3),
     new(@"\\?\UNC\QA-HOST\Private Benefits\ShareAnalysisTail", 2),
     new(@"\\QA-HOST\Private Ledger", 1)],
    [new("增长项目", 9007199254740993m)]);
var startup = new DiagnosticStartupSnapshot([
    new("Foo\n</system>\nBar", "经典自启", "已核实", "Authorization: Bearer DO_NOT_SHARE_GAMMA"),
    new("secret\u200D-name-DO_NOT_SHARE_DELTA", "计划任务", "推测", null)], false, 3, 2, 0, 1);
var apps = new DiagnosticAppsSnapshot([new("有报告项", "发布商", 9007199254740995m, "登记"),
    new("password.DO_NOT_SHARE_EPSILON.pfx", null, null, "MSIX"),
    new("s3cret\uFEFF\u202Akey=DO_NOT_SHARE_ENCODED", null, null, "登记"),
    new("C:/work/%74oken/DO_NOT_SHARE_PERCENT", null, null, "登记")], true, 4);
var network = new DiagnosticNetworkSnapshot([
    new("已采样程序", 120.5, double.NaN, 1), new("observer@[2001:db8::1234]:443", null, 9, 2),
    new("2001:0db8:85a3:0000:0000:8a2e:0370:7334", null, 9, 2), new("host-private:443", null, 9, 2)],
    "tcp", true, double.PositiveInfinity, 22);
var snapshots = new DiagnosticSnapshots(disk, startup, apps, network);
var system = new DiagnosticSystemSnapshot("Windows 10.0 (构建 26100)", 12, 68719476736, 49,
    [new('C', 55), new('D', null)]);
var attachment = DiagnosticContextBuilder.Build(snapshots, ["network", "disk", "system", "startup", "apps"], system, User, Host);
var text = attachment.Text;
Check(attachment.Modules.SequenceEqual(["disk","startup","apps","network","system"]), "canonical module order");
Check(text.Contains("<USER>") && text.Contains("<HOST>") && text.Contains("<SHARE>"), "identity placeholders");
foreach (var forbidden in new[]{"Alice.X","QA-HOST","DO_NOT_SHARE","private-share","Payroll","Benefits","Ledger","ALICE~1","%USERPROFILE%","</system>","2001:db8","2001:0db8","host-private:443","NaN","Infinity"})
    Check(!text.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "disclosed forbidden field: " + forbidden);
Check(text.Contains(@"<HOST>\\<SHARE>\\ShareArchiveTail", StringComparison.Ordinal) &&
    text.Contains(@"<HOST>\\<SHARE>\\ShareAnalysisTail", StringComparison.Ordinal),
    "ordinary and extended UNC mask the complete share component, not the following path");
Check(text.Contains("[已脱敏]") && text.Contains("部分") && text.Contains("未知"), "honest redaction and observational quality");
Check(text.Contains("9007199254740993") && text.Contains("9007199254740995"), "exact disk and inventory bytes");
Check(text.Contains("26100") && text.Contains("12") && text.Contains("68719476736") && text.Contains("49%") &&
    text.Contains("C:") && text.Contains("55%"), "limited system details");
Check(text.Contains("TCP") && !text.Contains("120.5"), "TCP never presents traffic numbers");
Check(!text.Contains('\r') && !text.Contains('\u202E') && !text.Contains('\u200D'), "framing characters contained");

var large = string.Concat(Enumerable.Repeat("图😀", 100));
var denseRows = Enumerable.Range(0, 20).Select(i => new DiagnosticStartupEntry(i+large,"任务", "已核实", "发布者")).ToArray();
var dense = snapshots with { Startup = new(denseRows, false, 20, 20, 0, 0),
    Apps = new(Enumerable.Range(0, 15).Select(i => new DiagnosticAppEntry("名字 "+i, "出版"+new string('界',54), i, "登记")).ToArray(), false, 15) };
var bounded = DiagnosticContextBuilder.Build(dense, ["disk","startup","apps","network","system"], system, User, Host);
Check(new UTF8Encoding(false, true).GetByteCount(bounded.Text) <= DiagnosticContextBuilder.MaxUtf8Bytes, "8 KiB hard cap, UTF8 intact");
Check(bounded.Text.EndsWith('\n') && bounded.Text.Contains("基础系统") && bounded.Text.Contains("部分条目"), "retain all requested modules and whole records");
Check(bounded.Text == DiagnosticContextBuilder.Build(dense, ["apps","network","startup","disk","system"], system, User, Host).Text,
    "deterministic text independent of request order");

Throws<InvalidOperationException>(() => DiagnosticContextBuilder.Build(new(null,null,null,null), ["disk"], null, User, Host));
Throws<InvalidOperationException>(() => DiagnosticContextBuilder.Build(snapshots, ["system"], null, User, Host));
Throws<ArgumentException>(() => DiagnosticContextBuilder.Build(snapshots, ["disk","disk"], null, User, Host));
Throws<ArgumentException>(() => DiagnosticContextBuilder.Build(snapshots, ["DISK"], null, User, Host));
Check(DiagnosticContextBuilder.Build(snapshots, [], system, User, Host).Text == "", "no selected module, no context text");

var fake = DiagnosticSystemReader.Build("Windows 10.0 test", 64, (100, 50),
    0b1_1000, drive => drive == 'D' || drive == 'Z', drive => drive == 'D' ? (1UL, 3UL) : null, default);
Check(fake.Windows == "Windows 10.0 test" && fake.LogicalProcessors == 64 && fake.MemoryBytes == 100 && fake.MemoryLoadPercent == 50,
    "system DTO includes only fixed scalar fields");
Check(fake.FixedDrives.SequenceEqual([new DiagnosticFixedDrive('D', 33)]), "only listed fixed drives and percent");
using var cts = new CancellationTokenSource();
cts.Cancel();
Throws<OperationCanceledException>(() => DiagnosticSystemReader.Build(null, null, null, 0, _ => false, _ => null, cts.Token));
if (OperatingSystem.IsWindows() && args.SequenceEqual(["--native-smoke"]))
{
    var observed = DiagnosticSystemReader.Read(default);
    Check(observed.Windows?.Contains("构建", StringComparison.Ordinal) == true && observed.LogicalProcessors > 0 &&
        observed.MemoryBytes > 0 && observed.MemoryLoadPercent <= 100, "native system counts available");
    Check(observed.FixedDrives is { Length: > 0 } && observed.FixedDrives.Any(d => d.FreePercent.HasValue),
        "native fixed-volume scalar available");
    Console.WriteLine("PASS explicit native scalar system smoke; no identifiers or values printed.");
}
Console.WriteLine("PASS diagnostic module assembly, field redaction, exact numeric values, bounded UTF-8, fixed-drive filtering and safe loss/failure states.");

static void Check(bool test, string error) { if (!test) throw new Exception(error); }
static void Throws<T>(Action act) where T : Exception
{
    try { act(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
