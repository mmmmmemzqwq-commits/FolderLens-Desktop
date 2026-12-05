using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using FolderLens;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

Check(InstalledAppsCatalog.ParseInstallDate("20240229") == new DateOnly(2024, 2, 29), "date is calendar-validated");
foreach (string date in new[] { "20230229", "2024-02-29", " 20240229", "20241200", "" })
    Check(InstalledAppsCatalog.ParseInstallDate(date) is null, "invalid date remains unknown");
Check(ModernAppCatalog.UserAppSignature(3, 3) && ModernAppCatalog.UserAppSignature(1, 5), "signed user packages are eligible");
foreach (var (signature, origin) in new[] { (4, 3), (3, 2), (0, 5), (3, 0), (3, 4) })
    Check(!ModernAppCatalog.UserAppSignature(signature, origin), "system/inbox/unsigned origin is not user-app authority");

var good = new ModernAppCatalog.PackageObservation("Contoso.Sample", "Contoso.Sample_abc", "Contoso.Sample_1_neutral__abc",
    "  Sample\u202e App ", "Sample Publisher", "CN=Sample Publisher", "1.2.3.4", @"\\not-a-real-host.invalid\share", new(2024, 2, 29));
var duplicate = good with { FullName = "Contoso.Sample_0_neutral__abc" };
var bad = good with { Name = "Spoof/Path", Family = "Spoof/Path_abc" };
var store = good with { Name = "Microsoft.WindowsStore", Family = "Microsoft.WindowsStore_8wekyb3d8bbwe", FullName = "Microsoft.WindowsStore_1_neutral__8wekyb3d8bbwe" };
var inventory = ModernAppCatalog.Project(new([good, duplicate, bad, store], "fixture"), CancellationToken.None);
Check(inventory.Items.Count == 1 && inventory.Notes.Count == 1, "only normalized package identity is projected");
var row = inventory.Items[0];
Check(row.Name == "Sample App" && row.Publisher == "Sample Publisher" && row.DisplayVersion == "1.2.3.4" &&
    row.InstallDate == good.Installed && row.ModernRegistration?.PackageFullName == good.FullName &&
    row.ModernRegistration.InstallLocation is null && row.UninstallRegistration is null && row.SizeBytes is null &&
    row.Source == "Microsoft Store / MSIX", "project localized metadata without a Win32 uninstall plan nor remote path");

var manifest = """
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:d="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
  <Identity Name="Contoso.Sample" Publisher="CN=Sample Publisher"/>
  <Applications><Application Executable="app.exe"><Extensions>
    <d:Extension Category="windows.startupTask" Executable="bin\app.exe">
      <d:StartupTask TaskId="Known.Startup" Enabled="true" DisplayName="Start Up"/>
    </d:Extension>
    <d:Extension Category="windows.startupTask" Executable="..\outside.exe">
      <d:StartupTask TaskId="Unverified.Path" Enabled="false" DisplayName="ms-resource:Unread"/>
    </d:Extension>
    <d:Extension Category="windows.fullTrustProcess">
      <d:StartupTask TaskId="NonStartup"/>
    </d:Extension>
  </Extensions></Application></Applications>
</Package>
""";
IReadOnlyList<ModernStartupTask>? Parse(string xml, Func<string, string?> image)
{
    using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
    return ModernAppCatalog.ManifestTasks(good, ms, image);
}
var requests = new List<string>();
var tasks = Parse(manifest, path => { requests.Add(path); return @"C:\Fixture\app.exe"; });
Check(tasks is { Count: 2 } && tasks[0].TaskId == "Known.Startup" && tasks[0].ManifestEnabled == true &&
    tasks[1].ManifestEnabled == false && tasks[1].ProgramPath is null && tasks[1].DisplayName == "Sample App" &&
    requests.SequenceEqual([@"bin\app.exe"]), "manifest exposes declarations only and refuses traversal");
Check(Parse(manifest.Replace("Contoso.Sample", "Other.Package"), _ => null) is null, "wrong manifest identity is rejected");
Check(Parse("<!DOCTYPE Package SYSTEM 'https://not-a-real-host.invalid/definition'>" + manifest, _ => null) is null,
    "DTD is rejected before any resolution");
Console.WriteLine("PASS bounded MSIX identity, visibility policy, metadata and manifest declarations");

// Simulate current-user Windows observations; no test calls the deployment API.
const string family = "Contoso.Sample_0123456789abc";
const string full = "Contoso.Sample_1.2.3.4_x64__0123456789abc";
const string rootPath = @"C:\Program Files\WindowsApps\Contoso.Sample";
var removal = new ModernAppRegistration(family, full, rootPath);
var exact = new ModernAppCatalog.RemovalPackage(family, full, rootPath, Eligible: true);
ModernRemovalStatus Probe(params ModernAppCatalog.RemovalPackage[] packages) =>
    ModernAppCatalog.InspectRemovalCore(removal, (_, _) => packages, CancellationToken.None);
Check(Probe(exact) == ModernRemovalStatus.Available, "exact current-user eligible app is removable");
Check(Probe() == ModernRemovalStatus.Removed, "complete empty family query confirms removal");
Check(Probe(exact with { FullName = full.Replace("1.2.3.4", "2.0.0.0") }) == ModernRemovalStatus.Changed,
    "replacement package is not confused with successful removal");
Check(Probe(exact with { Eligible = false }) == ModernRemovalStatus.NotRemovable &&
    Probe(exact with { Path = @"C:\Program Files\WindowsApps\Different" }) == ModernRemovalStatus.Changed &&
    Probe(exact, exact) == ModernRemovalStatus.Unknown &&
    Probe(exact with { Family = "Other_0123456789abc" }) == ModernRemovalStatus.Unknown &&
    ModernAppCatalog.InspectRemovalCore(removal, (_, _) => null, CancellationToken.None) == ModernRemovalStatus.Unknown,
    "policy deny, moved package, duplicate, inconsistent family or unreadable query do not authorize deployment");
int calls = 0;
ModernRemovalSubmission Submit(ModernAppRegistration selected, params ModernAppCatalog.RemovalPackage[] packages) =>
    ModernAppCatalog.SubmitRemovalCore(selected, (id, _) =>
    {
        Check(id == selected, "scope query to the snapshot family and full name");
        return packages;
    }, (id, _) =>
    {
        calls++;
        Check(id == full, "deployment receives only the exact authoritative full name");
        return ModernRemovalSubmission.Submitted;
    }, CancellationToken.None);
var protectedPackage = new ModernAppRegistration("Microsoft.WindowsStore_8wekyb3d8bbwe",
    "Microsoft.WindowsStore_1.2.3.4_x64__8wekyb3d8bbwe", rootPath);
Check(Submit(protectedPackage) == ModernRemovalSubmission.NotRemovable &&
    Submit(removal with { PackageFullName = "Contoso2.Sample_1.2.3.4_x64__0123456789abc" }) == ModernRemovalSubmission.NotRemovable &&
    Submit(removal, exact with { Eligible = false }) == ModernRemovalSubmission.NotRemovable &&
    Submit(removal) == ModernRemovalSubmission.Changed && calls == 0,
    "protected family, forged identity, ineligible package and disappearance cannot reach deployment");
using (var stop = new CancellationTokenSource())
{
    try
    {
        _ = ModernAppCatalog.SubmitRemovalCore(removal, (_, _) => { stop.Cancel(); return [exact]; },
            (_, _) => { calls++; return ModernRemovalSubmission.Failed; }, stop.Token);
        throw new InvalidOperationException("cancelled dispatch must stop");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Check(calls == 0, "cancellation after requery stops before deployment");
}
Check(Submit(removal, exact) == ModernRemovalSubmission.Submitted && calls == 1,
    "exact snapshot is submitted only once");
Check(Submit(removal with { PackageFullName = full.ToLowerInvariant() }, exact) == ModernRemovalSubmission.Submitted && calls == 2,
    "hands the deployment API the full name from the revalidated WinRT object, not a caller variant");
using (var stop = new CancellationTokenSource())
{
    stop.Cancel();
    Check(ModernAppCatalog.WaitForRemoval(() => throw new InvalidOperationException("cancelled wait read status"),
        () => throw new InvalidOperationException("cancelled wait read result"), stop.Token, TimeSpan.FromSeconds(1)) ==
        ModernRemovalSubmission.Indeterminate, "post-dispatch wait cancel does not claim deployment never ran");
}
int samples = 0;
Check(ModernAppCatalog.WaitForRemoval(() => samples++ == 0 ? 0 : 1, () => 0, CancellationToken.None, TimeSpan.FromSeconds(1)) ==
    ModernRemovalSubmission.Submitted &&
    ModernAppCatalog.WaitForRemoval(() => 1, () => unchecked((int)0x80073CFA), CancellationToken.None, TimeSpan.FromSeconds(1)) ==
    ModernRemovalSubmission.Failed &&
    ModernAppCatalog.WaitForRemoval(() => 3, () => throw new InvalidOperationException("Windows reported failure"),
        CancellationToken.None, TimeSpan.FromSeconds(1)) == ModernRemovalSubmission.Failed &&
    ModernAppCatalog.WaitForRemoval(() => 0, () => throw new InvalidOperationException("still running"),
        CancellationToken.None, TimeSpan.FromMilliseconds(25)) == ModernRemovalSubmission.Indeterminate,
    "bounded wait distinguishes a completed receipt, Windows failure and an unknown outcome");
Console.WriteLine("PASS guarded current-user MSIX eligibility, exact full name, revalidation and bounded deployment receipt");

foreach (string path in new[] { @"\\not-a-real-host.invalid\foo\app.ico", "https://not-a-real-host.invalid/a.png", @"%TEMP%\icon.ico",
    @"C:\Vendor\app.exe,0", @"C:\Vendor\app.dll,0", @"C:\Vendor\app.png:other", @"\\?\C:\Vendor\app.png" })
    Check(InstalledAppSmallIcon.PathFromRegistration(path) is null, "no unsafe icon path may reach file decoding");
byte[] icon = Png(16);
string expected = "data:image/png;base64," + Convert.ToBase64String(icon);
Check(InstalledAppSmallIcon.DataUrl(icon, false) == expected, "small static PNG is allowed");
var damaged = icon.ToArray();
damaged[45] ^= 1;
Check(InstalledAppSmallIcon.DataUrl(damaged, false) is null && InstalledAppSmallIcon.DataUrl(Png(65), false) is null,
    "damaged or out-of-range content falls back");
byte[] ico = new byte[22 + icon.Length];
ico[2] = 1;
ico[4] = 1;
ico[6] = ico[7] = 16;
BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(14), icon.Length);
BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(18), 22);
icon.CopyTo(ico, 22);
Check(InstalledAppSmallIcon.DataUrl(ico, true) == expected, "bounded ICO PNG frame is recognized");
string fixture = Path.Join(Path.GetTempPath(), "FolderLens-modern-apps-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
try
{
    string file = Path.Join(fixture, "sample.png");
    File.WriteAllBytes(file, icon);
    Check(InstalledAppSmallIcon.Read(file, CancellationToken.None) == expected &&
        InstalledAppSmallIcon.Read($"\"{file}\",0", CancellationToken.None) == expected, "pinned local file and cache");
}
finally
{
    File.Delete(Path.Join(fixture, "sample.png"));
    Directory.Delete(fixture);
}
Console.WriteLine("PASS size-bounded pinned local icon, unsafe path fallback and cache");

if (args.Contains("--native-smoke", StringComparer.Ordinal))
{
    AssertWinRtSlot("Windows.Management", "IPackageManager", ModernAppCatalog.RemovePackageAsyncSlot, "RemovePackageAsync", 1);
    AssertWinRtSlot("Windows.Management", "IPackageManager", ModernAppCatalog.FindFamilyForUserSlot, "FindPackagesForUser", 2);
    AssertWinRtSlot("Windows.Foundation", "IAsyncInfo", ModernAppCatalog.AsyncStatusSlot, "get_Status", 0);
    AssertWinRtSlot("Windows.Foundation", "IAsyncOperationWithProgress`2", ModernAppCatalog.AsyncWithProgressGetResultsSlot, "GetResults", 0);
    AssertWinRtSlot("Windows.Management", "IDeploymentResult", ModernAppCatalog.DeploymentExtendedErrorSlot, "get_ExtendedErrorCode", 0);
    Console.WriteLine("PASS removal and asynchronous result ABI slots match installed Windows WinMD metadata");
    var native = ModernAppCatalog.Read(CancellationToken.None);
    Check(native.Items.All(app => app.ModernRegistration is not null && app.UninstallRegistration is null) &&
        native.Items.Select(app => app.ModernRegistration!.PackageFamilyName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == native.Items.Count,
        "read-only native inventory records");
    Console.WriteLine($"PASS current-user WinRT ABI smoke: {native.Items.Count} visible package(s), {native.Notes.Count} note(s); no package identities printed");
    ModernRemovalStatus[] probes = native.Items.Take(8).Select(app =>
        ModernAppCatalog.InspectRemoval(app.ModernRegistration!, CancellationToken.None)).ToArray();
    Check(probes.Length == 0 || probes.Contains(ModernRemovalStatus.Available),
        "current-user family ABI smoke resolved at least one exact visible app");
    var missing = new ModernAppRegistration("FolderLens.NonexistentFixture_0123456789abc",
        "FolderLens.NonexistentFixture_1.2.3.4_x64__0123456789abc", null);
    Check(ModernAppCatalog.InspectRemoval(missing, CancellationToken.None) == ModernRemovalStatus.Removed,
        "valid absent family returns an empty authoritative WinRT query");
    Console.WriteLine($"PASS current-user targeted WinRT ABI smoke: {probes.Count(p => p == ModernRemovalStatus.Available)} of {probes.Length} eligible; no package removal attempted");
    var startup = ModernAppCatalog.ReadStartupTasks(CancellationToken.None);
    Check(startup.Items.All(item => item.TaskId.Length > 0), "bounded native startup declarations");
    Console.WriteLine($"PASS current-user pinned manifest smoke: {startup.Items.Count} startup declaration(s), {startup.Notes.Count} note(s); no package identities printed");
}

static void AssertWinRtSlot(string metadataFile, string type, int slot, string name, int parameters)
{
    string path = Path.Join(Environment.SystemDirectory, "WinMetadata", metadataFile + ".winmd");
    using var image = new PEReader(File.OpenRead(path));
    MetadataReader metadata = image.GetMetadataReader();
    TypeDefinition abi = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(t => metadata.GetString(t.Name) == type);
    MethodDefinition method = metadata.GetMethodDefinition(abi.GetMethods().ElementAt(slot - 6));
    var signature = metadata.GetBlobReader(method.Signature);
    Check(metadata.GetString(method.Name) == name && signature.ReadSignatureHeader().IsInstance &&
        signature.ReadCompressedInteger() == parameters, $"WinRT ABI matches {type} slot {slot} ({name})");
}

static byte[] Png(int width)
{
    using var file = new MemoryStream();
    file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    byte[] header = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(header, width);
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), width);
    header[8] = 8;
    header[9] = 6;
    Chunk(file, "IHDR", header);
    using var zipped = new MemoryStream();
    using (var encoder = new ZLibStream(zipped, CompressionLevel.Fastest, leaveOpen: true))
        encoder.Write(new byte[width * (width * 4 + 1)]);
    Chunk(file, "IDAT", zipped.ToArray());
    Chunk(file, "IEND", []);
    return file.ToArray();
}

static void Chunk(Stream file, string name, byte[] bytes)
{
    Span<byte> number = stackalloc byte[4];
    BinaryPrimitives.WriteInt32BigEndian(number, bytes.Length);
    file.Write(number);
    byte[] type = Encoding.ASCII.GetBytes(name);
    file.Write(type);
    file.Write(bytes);
    uint crc = uint.MaxValue;
    foreach (byte item in type.Concat(bytes))
    {
        crc ^= item;
        for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc % 2 == 0) ? 0u : 0xedb88320u);
    }
    BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
    file.Write(number);
}
