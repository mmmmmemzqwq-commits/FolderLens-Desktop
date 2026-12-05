using System.Text.Json;
using System.Runtime.InteropServices;
using FolderLens;

string profile = Directory.CreateTempSubdirectory("FolderLens-DesktopPrefs-").FullName;
try
{
    var prefs = new DesktopUiPreferences(profile);
    Check(Theme(prefs, "desktop.prefs.get", "{}") == "system", "missing prefs follow the system");
    Check(Theme(prefs, "desktop.prefs.set", """{"theme":"dark"}""") == "dark", "set acknowledges valid theme");
    Check(Theme(new(profile), "desktop.prefs.get", "{}") == "dark", "a new instance reads saved appearance");
    var prefsPath = Path.Combine(profile, "ui-prefs.json");
    File.WriteAllText(prefsPath, """{"version":1,"theme":"dark"}""");
    Check(Wire(prefs, "desktop.prefs.get", "{}") == """{"theme":"dark","sizeUnit":"binary"}""",
        "legacy v1 preference preserves its theme and defaults to binary");
    Check(Wire(prefs, "desktop.prefs.set", """{"sizeUnit":"decimal"}""") == """{"theme":"dark","sizeUnit":"decimal"}""",
        "size-only update preserves theme");
    Check(Theme(prefs, "desktop.prefs.set", """{"theme":"light"}""") == "light", "theme-only request still acknowledges the theme");
    Check(Wire(new(profile), "desktop.prefs.get", "{}") == """{"theme":"light","sizeUnit":"decimal"}""",
        "theme-only update preserves decimal and both persist");
    Check(Wire(prefs, "desktop.prefs.set", """{"theme":"dark","sizeUnit":"binary"}""") == """{"theme":"dark","sizeUnit":"binary"}""",
        "both presentation fields can be set together");
    string before = File.ReadAllText(prefsPath);
    foreach (string input in new[] {
        "{}", """{"path":"C:/other.json","theme":"light"}""", """{"theme":"purple"}""",
        """{"theme":"light","theme":"system"}""", """{"theme":0}""",
        """{"sizeUnit":"Binary"}""", """{"sizeUnit":null}""", """{"sizeUnit":1024}""",
        """{"sizeUnit":"binary","sizeUnit":"decimal"}""", """{"sizeUnit":"binary","path":"C:/other.json"}""",
        """{"theme":"light","sizeUnit":"wrong"}""",
    }) Reject(() => Theme(prefs, "desktop.prefs.set", input));
    Reject(() => Theme(prefs, "desktop.prefs.get", """{"theme":"light"}"""));
    Reject(() => Theme(prefs, "desktop.prefs.reset", "{}"));
    Check(File.ReadAllText(prefsPath) == before, "invalid requests have not modified the file");
    foreach (string bad in new[] { "{", new string(' ', 10000), """{"version":999,"theme":"dark"}""", """{"version":1,"theme":"purple"}""",
        """{"version":1,"theme":"dark","sizeUnit":"bad"}""", """{"version":1,"theme":"dark","sizeUnit":"binary","sizeUnit":"decimal"}""",
        """{"version":1,"theme":"dark","sizeUnit":null}""", """{"version":1,"theme":"dark","sizeUnit":"decimal","path":"C:/other.json"}""" })
    {
        File.WriteAllText(prefsPath, bad);
        Check(Theme(prefs, "desktop.prefs.get", "{}") == "system", "invalid or too-large prefs follow system");
        Check(Wire(prefs, "desktop.prefs.get", "{}") == """{"theme":"system","sizeUnit":"binary"}""",
            "invalid saved settings do not override defaults");
    }
    Check(Theme(prefs, "desktop.prefs.set", """{"theme":"light"}""") == "light", "locked theme saves");
    Check(Theme(prefs, "desktop.prefs.set", """{"theme":"system"}""") == "system", "system theme saves");

    var screens = new[] { new Rectangle(0, 0, 1600, 860), new Rectangle(-1600, 0, 1600, 860) };
    var right = screens[0];
    var normal = new Rectangle(130, 140, 880, 645);
    var left = new Rectangle(-1360, 135, 1000, 625);
    var store = new DesktopWindowPlacement(profile);
    Check(store.Read() is null, "a fresh profile has no window geometry");
    store.Save(normal, maximized: true);
    Check(new DesktopWindowPlacement(profile).Read() == new DesktopWindowState(normal, true), "maximized saves a restorable normal rectangle");
    store.Save(left, maximized: false);
    Check(new DesktopWindowPlacement(profile).Read() == new DesktopWindowState(left, false), "negative-coordinate monitors round trip");
    Check(DesktopWindowPlacement.Fit(left, screens, right) == left, "a visible secondary-monitor position is stable");
    var removed = DesktopWindowPlacement.Fit(left, [right], right, out bool restored);
    Check(!restored, "offscreen placement must not apply the saved maximized flag");
    Check(right.Contains(removed) && removed.X > right.Left && removed.Y > right.Top, "unplugged monitor centers within current screen");
    Check(DesktopWindowPlacement.Fit(new Rectangle(1250, 80, 800, 600), screens, right) ==
        new Rectangle(800, 80, 800, 600), "partial overlap clamps without a size jump");
    var compact = new Rectangle(-400, 45, 380, 250);
    Check(compact.Contains(DesktopWindowPlacement.Fit(new Rectangle(-300, 60, 1400, 900), [compact], compact)),
        "smaller high-DPI working area never overflows minimum size");
    var placementPath = Path.Combine(profile, "window-placement.json");
    foreach (string bad in new[] { "{", new string(' ', 10000), """{"version":1,"x":2147483647,"y":0,"width":1600,"height":900,"maximized":true}""",
        """{"version":1,"x":0,"y":0,"width":1600,"height":900}""", """{"version":1,"x":0,"y":0,"width":0,"height":600,"maximized":false}""" })
    {
        File.WriteAllText(placementPath, bad);
        Check(store.Read() is null, "damaged or unsafe geometry falls back to defaults");
    }
    store.Save(new Rectangle(88, 50, 820, 600), maximized: false);
    Check(store.Read() is not null, "invalid geometry can be overwritten on successful close");
    Check(Directory.GetFiles(profile, "*.tmp").Length == 0, "atomic saves leave no temporary files");
    using var icon = FolderLensIcon.Load();
    Check(icon.Size.Width >= 16 && icon.Size.Height >= 16, "packaged assembly contains a valid application icon");
    Check(Theme(new(profile, "fixed", "child"), "desktop.prefs.get", "{}") == "system", "reading does not create a profile");
    Check(!Directory.Exists(Path.Combine(profile, "fixed")), "read leaves the fixed profile absent");
    Check(Theme(new(profile, "fixed", "child"), "desktop.prefs.set", """{"theme":"dark"}""") == "dark", "fixed missing directories are created below the anchor");
    Check(File.Exists(Path.Combine(profile, "fixed", "child", "ui-prefs.json")), "only the fixed child receives the file");

    string privateArea = Directory.CreateDirectory(Path.Combine(profile, "private")).FullName;
    string outside = Directory.CreateDirectory(Path.Combine(profile, "outside")).FullName;
    string outsidePrefs = Path.Combine(outside, "ui-prefs.json");
    const string sentinel = """{"version":1,"theme":"dark"}""";
    File.WriteAllText(outsidePrefs, sentinel);
    string link = Path.Combine(privateArea, "linked-profile");
    using (var create = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
        $"""/d /c mklink /J "{link}" "{outside}" """) { UseShellExecute = false, CreateNoWindow = true }))
    {
        create!.WaitForExit();
        Check(create.ExitCode == 0, "create unprivileged junction fixture");
    }
    try
    {
        Check(Theme(new(privateArea, "linked-profile"), "desktop.prefs.get", "{}") == "system", "directory links are never followed when reading");
        DenyWrite(() => Theme(new(privateArea, "linked-profile"), "desktop.prefs.set", """{"theme":"light"}"""));
        DenyWrite(() => Theme(new(privateArea, "linked-profile"), "desktop.prefs.set", """{"sizeUnit":"decimal"}"""));
        new DesktopWindowPlacement(privateArea, "linked-profile").Save(normal, false);
        Check(File.ReadAllText(outsidePrefs) == sentinel && !File.Exists(Path.Combine(outside, "window-placement.json")),
            "linked parent cannot redirect preference or placement writes");
    }
    finally { Directory.Delete(link); }

    string linkedFile = Path.Combine(privateArea, "ui-prefs.json");
    bool symlinkCreated = false;
    try
    {
        try { File.CreateSymbolicLink(linkedFile, outsidePrefs); symlinkCreated = true; }
        catch (IOException) { /* File symbolic links require a privilege; the junction and hard link do not. */ }
        if (symlinkCreated)
        {
            Check(Theme(new(privateArea), "desktop.prefs.get", "{}") == "system", "file links are never followed when reading");
            DenyWrite(() => Theme(new(privateArea), "desktop.prefs.set", """{"theme":"light"}"""));
            Check(new FileInfo(linkedFile).LinkTarget is not null && File.ReadAllText(outsidePrefs) == sentinel,
                "a target symlink and its contents both remain unchanged");
        }
    }
    finally { if (symlinkCreated) File.Delete(linkedFile); }
    Check(CreateHardLink(linkedFile, outsidePrefs, 0), "create hard link fixture");
    Check(Theme(new(privateArea), "desktop.prefs.get", "{}") == "system", "hard links are rejected");
    DenyWrite(() => Theme(new(privateArea), "desktop.prefs.set", """{"theme":"light"}"""));
    DenyWrite(() => Theme(new(privateArea), "desktop.prefs.set", """{"sizeUnit":"decimal"}"""));
    Check(File.ReadAllText(outsidePrefs) == sentinel, "target hard link did not modify outside content");

    Console.WriteLine("desktop preferences acceptance passed");
}
finally { Directory.Delete(profile, recursive: true); }

static string Theme(DesktopUiPreferences prefs, string operation, string json)
{
    using var document = JsonDocument.Parse(json);
    return prefs.Dispatch(operation, document.RootElement).Theme;
}

static string Wire(DesktopUiPreferences prefs, string operation, string json)
{
    using var document = JsonDocument.Parse(json);
    return JsonSerializer.Serialize(prefs.Dispatch(operation, document.RootElement), new JsonSerializerOptions(JsonSerializerDefaults.Web));
}

static void Reject(Action call)
{
    try { call(); }
    catch (ArgumentException) { return; }
    throw new Exception("invalid preference request was accepted");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void DenyWrite(Action call)
{
    try { call(); }
    catch (InvalidOperationException) { return; }
    throw new Exception("unsafe storage allowed an appearance write");
}

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool CreateHardLink(string link, string existing, nint reserved);
