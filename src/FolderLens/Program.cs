namespace FolderLens;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == DesktopEtwHelper.Mode)
        {
            Environment.ExitCode = DesktopEtwHelper.RunChild(args);
            return;
        }
        if (args.Length > 0 && args[0] == SystemMaintenanceDismHelper.Mode)
        {
            Environment.ExitCode = SystemMaintenanceDismHelper.RunChild(args);
            return;
        }

        ApplicationConfiguration.Initialize();
        // Acceptance runs may isolate their WebView cache and baseline, never redirect them to an arbitrary path.
        Guid? fixture = args is ["--acceptance-profile", var value] && Guid.TryParseExact(value, "N", out var id) ? id : null;
        Application.Run(new DesktopHostForm(fixture));
    }
}
