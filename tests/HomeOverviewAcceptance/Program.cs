using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FolderLens;

var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
using (var empty = JsonDocument.Parse("{}")) HomeOverviewReader.ValidateArguments(empty.RootElement);
foreach (string invalid in new[] { "null", "[]", """{"path":"C:\\Users"}""", """{"serial":1}""", """{"args":{}}""" })
{
    using var json = JsonDocument.Parse(invalid);
    Reject<ArgumentException>(() => HomeOverviewReader.ValidateArguments(json.RootElement));
}
Console.WriteLine("PASS exact empty argument schema.");

const string localBase = @"\\?\GLOBALROOT\Device\HarddiskVolume";
Check(DiagnosticSystemReader.ParseVolumeRoot(@"\Device\HarddiskVolume7" + "\0\0") == localBase + "7\\",
    "volume metadata must use a real device and trailing slash");
foreach (string rejected in new[] { @"\Device\Mup\NetworkShare", @"\??\C:\Users", @"\Device\HarddiskVolume7\path",
    @"\Device\HarddiskVolume", @"\Device\HarddiskVolumeX", @"\Device\HarddiskVolume１" })
    Check(DiagnosticSystemReader.ParseVolumeRoot(rejected + "\0\0") is null, "alias, share or non-local device was accepted");
Check(DiagnosticSystemReader.ParseVolumeRoot(@"\Device\HarddiskVolume7") is null, "unterminated mapping");
Console.WriteLine("PASS rejects DOS aliases/UNC/non-volume targets, never switches to drive-letter I/O after validation.");

uint bits = (1u << 0) | (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5) | (1u << 25) | (1u << 31);
List<char> checkedLetters = [];
List<string> spaceReads = [], labelReads = [];
var snapshot = HomeOverviewReader.Build(bits, @"c:\OSDirectory\NotOnWire", "Windows 11", (ulong.MaxValue, 78),
    letter =>
    {
        checkedLetters.Add(letter);
        return letter is 'A' or 'Z' ? null : localBase + (letter - 'A') + "\\";
    },
    device =>
    {
        spaceReads.Add(device);
        return device switch
        {
            localBase + "2\\" => (long.MaxValue + 7ul, ulong.MaxValue),
            localBase + "3\\" => (21, 20),
            localBase + "5\\" => (0, 123),
            _ => null
        };
    },
    device =>
    {
        labelReads.Add(device);
        return device switch
        {
            localBase + "2\\" => "  测试卷 📁  ",
            localBase + "3\\" => @"\synthetic\account",
            localBase + "4\\" => "synthetic\u202ename",
            _ => new string('x', 65)
        };
    }, default);
Check(checkedLetters.SequenceEqual(new[] { 'A', 'C', 'D', 'E', 'F', 'Z' }) &&
    spaceReads.SequenceEqual(labelReads) && spaceReads.SequenceEqual(new[] { "2", "3", "4", "5" }.Select(i => localBase + i + "\\")),
    "nonfixed letters never query; both allowed probes reuse same device");
Check(snapshot.Drives.SequenceEqual(new HomeDrive[]
    {
        new(@"C:\", "测试卷 📁", "9223372036854775814", "18446744073709551615", true),
        new(@"D:\", null, null, null, false),
        new(@"E:\", null, null, null, false),
        new(@"F:\", null, "0", "123", false)
    }), "normalization, exact capacity or quality mismatch");
Check(snapshot.Memory == new HomeMemory("18446744073709551615", 78), "memory uses exact bytes and a bounded percentage");

var jsonOutput = JsonSerializer.SerializeToElement(snapshot, wire);
Shape(jsonOutput, "drives", "memory", "windowsName");
Shape(jsonOutput.GetProperty("memory"), "totalBytes", "usedPercent");
foreach (var entry in jsonOutput.GetProperty("drives").EnumerateArray())
    Shape(entry, "root", "label", "freeBytes", "totalBytes", "isSystem");
string encoded = jsonOutput.GetRawText();
Check(!encoded.Contains("NotOnWire", StringComparison.Ordinal) && !encoded.Contains("HarddiskVolume", StringComparison.Ordinal) &&
    !encoded.Contains("synthetic", StringComparison.OrdinalIgnoreCase), "private native path or label leaked");
var unknown = HomeOverviewReader.Build(0x04000004u, @"\\server\privateOS", null, (0, 101),
    _ => localBase + "2\\", _ => (0, 0), _ => "user@example.test", default);
Check(unknown.WindowsName is null && unknown.Memory == new HomeMemory(null, null) &&
    unknown.Drives is [{ IsSystem: false, Label: null, FreeBytes: null, TotalBytes: null }],
    "missing data stays unknown while a verified drive remains addressable");
Check(HomeOverviewReader.WindowsName(10, 0, 19045, 1) == "Windows 10" &&
    HomeOverviewReader.WindowsName(10, 0, 22631, 1) == "Windows 11" &&
    HomeOverviewReader.WindowsName(10, 0, 26100, 3) == "Windows Server" &&
    HomeOverviewReader.WindowsName(10, 0, 26100, 0) is null &&
    HomeOverviewReader.WindowsName(12, 0, 1, 1) is null, "do not infer unknown editions or mislabel server build");
Console.WriteLine("PASS exact wire fields, normalized roots, clean labels, unavailable nulls, bounds and Windows naming.");

using (var token = new CancellationTokenSource())
{
    int probes = 0;
    Reject<OperationCanceledException>(() => HomeOverviewReader.Build(uint.MaxValue, null, null, null,
        _ => { probes++; return localBase + "1\\"; },
        _ => { token.Cancel(); return null; },
        _ => throw new InvalidOperationException("cancellation must preclude the remaining label query"), token.Token));
    Check(probes == 1, "cancellation must preclude subsequent drives");
    Reject<OperationCanceledException>(() => HomeOverviewReader.Read(token.Token));
}
Console.WriteLine("PASS cancellation before work and between the bounded volume reads.");

if (OperatingSystem.IsWindows())
{
    var clock = Stopwatch.StartNew();
    var live = HomeOverviewReader.Read(default);
    double cold = clock.Elapsed.TotalMilliseconds;
    Check(live.Drives.Length <= 26 && live.Drives.Count(drive => drive.IsSystem) <= 1 &&
        live.Drives.All(drive => drive.Root.Length == 3 && char.IsAsciiLetterUpper(drive.Root[0]) &&
            drive.Root.EndsWith(":\\", StringComparison.Ordinal)), "live caps/normalization");
    var times = new double[15];
    for (int i = 0; i < times.Length; ++i)
    {
        clock.Restart();
        _ = HomeOverviewReader.Read(default);
        times[i] = clock.Elapsed.TotalMilliseconds;
    }
    Array.Sort(times);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"LIVE fixed drives={live.Drives.Length}, caps={live.Drives.Count(d => d.TotalBytes is not null)}, labels={live.Drives.Count(d => d.Label is not null)}, memory={(live.Memory.TotalBytes is not null)}, windows={(live.WindowsName is not null)}; cold={cold:F2} ms, 15 warm reads median={times[7]:F2} ms, max={times[^1]:F2} ms."));
}

static void Shape(JsonElement value, params string[] fields) =>
    Check(value.EnumerateObject().Select(field => field.Name).ToHashSet(StringComparer.Ordinal).SetEquals(fields),
        "unexpected wire fields");

static void Reject<T>(Action use) where T : Exception
{
    try { use(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
