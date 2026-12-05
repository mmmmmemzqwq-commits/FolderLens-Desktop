using FolderLens;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool diagnose = args is [_, "--diagnose"];
        if ((!diagnose && args.Length != 1) || !Guid.TryParseExact(args[0],"N",out var id)) return 2;
        // The root is derived from the test executable's staged location. The production program has no fixture switch for uninstalls.
        var stage = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (stage.Name != "host" || stage.Parent is not { } root || root.Name != id.ToString("N") ||
            root.Parent?.Name != "ui-fixtures" || !File.Exists(Path.Combine(root.FullName,"folderlens-qa.marker")) ||
            File.ReadAllText(Path.Combine(root.FullName,"folderlens-qa.marker")).Trim() != id.ToString("N")) return 3;
        try
        {
            var samples = new FixtureInventory(root.FullName);
            if (diagnose)
            {
                bool valid = samples.Diagnose(out string report);
                File.WriteAllText(Path.Combine(root.FullName, "diagnose.json"), report);
                return valid ? 0 : 5;
            }
            ApplicationConfiguration.Initialize();
            using var form = new DesktopHostForm(id, samples.MakeBackend(), samples.SettingsOnly);
            File.WriteAllText(Path.Combine(root.FullName,"fixture-ready.txt"), id.ToString("N"));
            Application.Run(form);
            return 0;
        }
        catch(Exception e){ File.WriteAllText(Path.Combine(root.FullName,"fixture-error.txt"),e.ToString());return 4; }
    }
}
