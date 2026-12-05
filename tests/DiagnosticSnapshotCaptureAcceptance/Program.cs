using System.Text.Json;
using FolderLens;

await Disk();
await Startup();
await Apps();
await Network();
Console.WriteLine("Native diagnostic snapshot capture passed 4 suites (disk/startup/apps/network).");

static async Task Disk()
{
    var sandbox = Directory.CreateTempSubdirectory("FolderLens-DiagnosticCapture-");
    try
    {
        string root = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "root")).FullName;
        string alternate = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "alternate")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        File.WriteAllBytes(Path.Combine(child, "nested"), new byte[3]);
        for (int i = 1; i <= 12; i++) File.WriteAllBytes(Path.Combine(root, $"item-{i:D2}"), new byte[i]);
        string target = Path.Combine(root, "item-12");
        using var disk = new DesktopDiskSession(Path.Combine(sandbox.FullName, "baseline.json"));
        Check(!disk.HasDiagnosticSnapshot && disk.GetDiagnosticSnapshot() is null, "disk empty before explicit scan");
        await disk.ExecuteAsync("disk.info", JsonSerializer.SerializeToElement(new { }), _ => { }, default);
        Check(!disk.HasDiagnosticSnapshot, "capacity inquiry does not count as a scan");
        var page = await DiskCall(disk, "disk.scan", new { path = root });
        var saved = disk.GetDiagnosticSnapshot()!;
        Check(disk.HasDiagnosticSnapshot && Path.GetFileName(saved.RootPath) == "root" && !saved.Partial, "disk root and exact quality");
        Check(saved.FreeBytes is >= 0 && saved.TotalBytes >= saved.FreeBytes, "disk capacity captured");
        Check(saved.ScannedBytes == 81 && saved.Top.Length == 10 && saved.Top[0] == new DiagnosticDiskEntry("item-12", 12),
            "disk exact logical total and Top 10 direct children");
        saved.Top[0] = new("tampered", 0);
        Check(disk.GetDiagnosticSnapshot()!.Top[0].Name == "item-12", "disk copies bounded row array");
        var scanId = Id(page);
        await DiskCall(disk, "disk.remember", new { scanId, replace = false });
        using (var stream = File.Open(target, FileMode.Open, FileAccess.Write)) stream.SetLength(22);
        string childId = page.GetProperty("rows").EnumerateArray().Single(row => row.GetProperty("name").GetString() == "child")
            .GetProperty("id").GetString()!;
        var childPage = await DiskCall(disk, "disk.enter", new { scanId, id = childId });
        Check(disk.GetDiagnosticSnapshot()!.ScannedBytes == 81, "navigation does not change root observation");
        var rootPage = await DiskCall(disk, "disk.root", new { scanId = Id(childPage) });
        var refreshed = await DiskCall(disk, "disk.refresh", new { scanId = Id(rootPage) });
        Check(disk.GetDiagnosticSnapshot()!.ScannedBytes == 91, "explicit root refresh captures a fresh scan");
        await DiskCall(disk, "disk.compare", new { scanId = Id(refreshed) });
        Check(disk.GetDiagnosticSnapshot()!.Changes.SequenceEqual(new[] { new DiagnosticDiskChange("item-12", 10) }),
            "known growth is attached to same captured root observation");
        await Reject<IOException>(() => DiskCall(disk, "disk.scan", new { path = Path.Join(root, "absent") }));
        Check(disk.GetDiagnosticSnapshot()!.Changes.Length == 1, "failed replacement does not erase prior disk snapshot");
        using (var cancelled = new CancellationTokenSource())
            await Reject<OperationCanceledException>(() => disk.ExecuteAsync("disk.scan",
                JsonSerializer.SerializeToElement(new { path = alternate }), _ => cancelled.Cancel(), cancelled.Token));
        Check(disk.GetDiagnosticSnapshot()!.Changes.Length == 1, "cancelled scan does not erase prior disk snapshot");
        disk.InvalidateFileView();
        Check(disk.HasDiagnosticSnapshot, "view exit retains disk summary");
        var other = await DiskCall(disk, "disk.scan", new { path = alternate });
        await DiskCall(disk, "disk.compare", new { scanId = Id(other) });
        Check(disk.GetDiagnosticSnapshot() is { Changes.Length: 0, ScannedBytes: 0 }, "new root never inherits old comparison growth");
        disk.Dispose();
        Check(!disk.HasDiagnosticSnapshot, "disk disposed state");
    }
    finally
    {
        if (!sandbox.Name.StartsWith("FolderLens-DiagnosticCapture-", StringComparison.Ordinal) ||
            !string.Equals(sandbox.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(sandbox.FullName) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to clean an unexpected fixture path.");
        sandbox.Delete(recursive: true);
    }

    static string Id(JsonElement result) => result.GetProperty("scanId").GetString()!;
}

static async Task Startup()
{
    int reads = 0;
    bool fail = false;
    using var startup = new DesktopStartupSession(_ =>
    {
        reads++;
        if (fail) throw new IOException("fixture failed read after prior capture");
        var items = Enumerable.Range(0, 25).Select(i => StartupItem(i, StartupState.Enabled)).Concat([
            StartupItem(28, StartupState.Disabled), StartupItem(29, StartupState.Unknown)]);
        return new(items.ToArray(), ["fixture-note-secret"]);
    }, (_, _, _) => throw new Exception("startup mutation should not occur"), _ => throw new Exception("no startup launch"));
    Check(!startup.HasDiagnosticSnapshot && startup.GetDiagnosticSnapshot() is null && reads == 0, "startup initial check is passive");
    await startup.ExecuteAsync("startup.list", JsonSerializer.SerializeToElement(new { }), default);
    var snapshot = startup.GetDiagnosticSnapshot()!;
    Check(snapshot is { Count: 27, EnabledCount: 25, DisabledCount: 1, UnknownCount: 1, Partial: true } &&
        snapshot.Rows.Length == 20 && snapshot.Rows[0] == new DiagnosticStartupEntry("Startup 0", "fixture type", "已核实", "Fixture Publisher"),
        "startup state distribution, attribution and first 20 enabled");
    Check(!JsonSerializer.Serialize(snapshot).Contains("fixture-secret") &&
        !JsonSerializer.Serialize(snapshot).Contains("fixture-note-secret"), "startup command/evidence/notes excluded");
    startup.InvalidateView();
    Check(startup.HasDiagnosticSnapshot && startup.GetDiagnosticSnapshot()!.Rows.Length == 20 && reads == 1,
        "startup view exit and getter do not reread");
    fail = true;
    await Reject<InvalidOperationException>(() => startup.ExecuteAsync("startup.list", JsonSerializer.SerializeToElement(new { }), default));
    Check(startup.GetDiagnosticSnapshot()!.Count == 27 && reads == 2, "failed startup replacement does not overwrite");

    static StartupItem StartupItem(int index, StartupState state) => new($"Startup {index}",
        new(StartupAttributionSource.SignedImage, "Product", "Fixture Publisher"), "fixture type", "impact",
        "fixture-secret") { Switch = new(state, false, "fixture-secret-reason", "fixture-secret-stamp") };
}

static async Task Apps()
{
    var backend = new FixtureBackend();
    using var apps = new DesktopUninstallSession(backend);
    Check(!apps.HasDiagnosticSnapshot && apps.GetDiagnosticSnapshot() is null && backend.Reads == 0, "apps initial check is passive");
    await apps.ExecuteAsync("apps.list", JsonSerializer.SerializeToElement(new { }), 0, default);
    var snapshot = apps.GetDiagnosticSnapshot()!;
    Check(snapshot.Count == 22 && snapshot.Partial && snapshot.Rows.Length == 15 && snapshot.Rows[0].Name == "App 21" &&
        snapshot.Rows[0].Bytes == 21 * 4096L && snapshot.Rows[14].Name == "App 7", "apps Top 15 by registered bytes, unknown omitted");
    Check(!JsonSerializer.Serialize(snapshot).Contains("fixture-secret"), "app uninstall command/installation path/registry key excluded");
    apps.InvalidateView();
    Check(apps.HasDiagnosticSnapshot && apps.GetDiagnosticSnapshot()!.Rows.Length == 15 && backend.Reads == 1,
        "apps view exit and getter do not relist");
}

static async Task Network()
{
    int reads = 0, closes = 0;
    bool fail = false;
    string viewId = "0123456789abcdef0123456789abcdef";
    var rows = Enumerable.Range(1, 13).Select(i => new AppNetworkRow(3000 + i, i, $"App {i}",
        i == 13 ? double.NaN : i, i * 2, []) { EstablishedTcpConnections = i }).ToArray();
    using var network = new DesktopNetworkSession(() => new(_ =>
    {
        reads++;
        if (fail) throw new IOException("fixture failed sample after prior capture");
        return new(100 * reads, 200 * reads, [], rows, "fixture-secret-machine-note", "fixture-secret-app-note")
        {
            AppsMode = reads == 1 ? AppNetworkMode.TcpConnections : AppNetworkMode.Traffic,
            Adapters = [new(1, "fixture adapter", false, 1, 2, [])]
        };
    }, () => closes++), (_, _) => throw new Exception("network location should not occur"), (_, _) => { }, (_, _) => { });
    Check(!network.HasDiagnosticSnapshot && network.GetDiagnosticSnapshot() is null && reads == 0, "network initial check is passive");
    var initial = JsonSerializer.SerializeToElement(await network.ExecuteAsync("network.start",
        JsonSerializer.SerializeToElement(new { viewId }), default));
    var first = network.GetDiagnosticSnapshot()!;
    Check(first is { Mode: "tcp", MachineUpBps: 100, MachineDownBps: 200, Partial: false } && first.Rows.Length == 10 &&
        first.Rows[0] == new DiagnosticNetworkEntry("App 13", null, null, 13),
        "network TCP ignores fake process rates and retains measured whole-machine rates");
    string? adapterId = initial.GetProperty("adapters")[0].GetProperty("id").GetString();
    await network.ExecuteAsync("network.adapter", JsonSerializer.SerializeToElement(new { viewId, adapterId }), default);
    Check(network.GetDiagnosticSnapshot()!.MachineUpBps == 100 && reads == 1,
        "selecting an adapter neither queries nor changes aggregate context");
    await network.ExecuteAsync("network.sample", JsonSerializer.SerializeToElement(new { viewId }), default);
    var second = network.GetDiagnosticSnapshot()!;
    Check(second is { Mode: "traffic", MachineUpBps: 200, MachineDownBps: 400, Partial: true } &&
        second.Rows[0] == new DiagnosticNetworkEntry("App 12", 12, 24, 12) &&
        second.Rows.Single(x => x.Name == "App 13").UploadRate is null, "network Top 10 rate ranking and invalid rate suppression");
    string json = JsonSerializer.Serialize(second);
    Check(!json.Contains("fixture-secret") && !json.Contains("Pid") && !json.Contains("StartKey"),
        "network context doesn't retain notes, process identifiers or connection details");
    fail = true;
    await Reject<IOException>(() => network.ExecuteAsync("network.sample", JsonSerializer.SerializeToElement(new { viewId }), default));
    await network.ExecuteAsync("network.stop", JsonSerializer.SerializeToElement(new { viewId }), default);
    Check(network.HasDiagnosticSnapshot && network.GetDiagnosticSnapshot()!.MachineUpBps == 200 && reads == 3 && closes == 1,
        "network stop and failed sample leave last successful frame and perform no new read");
}

static async Task<JsonElement> DiskCall(DesktopDiskSession disk, string action, object payload) =>
    JsonSerializer.SerializeToElement(await disk.ExecuteAsync(action, JsonSerializer.SerializeToElement(payload), _ => { }, default));

static async Task Reject<T>(Func<Task> operation) where T : Exception
{
    try { await operation(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static void Check(bool pass, string label)
{
    if (!pass) throw new Exception(label);
}

file sealed class FixtureBackend : IPilotUninstallBackend
{
    internal int Reads { get; private set; }

    public InstalledInventory List(CancellationToken token)
    {
        Reads++;
        var id = new InstalledAppRegistrationId(InstalledAppsCatalog.CatalogSource.CurrentUser, "fixture-secret-key");
        var items = Enumerable.Range(0, 22).Select(i => new InstalledApp($"App {i}", "Fixture Publisher",
            i == 0 ? null : i * 4096L, "fixture source")
        {
            RegistrationId = id,
            UninstallRegistration = new(id, "fixture", "Fixture publisher", "fixture-secret-command",
                "fixture-secret-installation", null, null, null, null, null)
        });
        return new(items.ToArray(), ["fixture-secret-note"]);
    }

    public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration registration, CancellationToken token) => throw new NotSupportedException();
    public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration registration, PilotUninstallDecision expected, CancellationToken token, nint owner) => throw new NotSupportedException();
    public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token) => throw new NotSupportedException();
}
