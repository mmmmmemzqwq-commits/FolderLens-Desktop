using System.Diagnostics;

namespace FolderLens;

internal static class WindowsTools
{
    internal const string StartupSettings = "ms-settings:startupapps";
    private const string InstalledAppsSettings = "ms-settings:appsfeatures";
    internal const string WebViewDownload = "https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/#download-section";

    internal static void OpenInstalledApps() => ShellOpen(InstalledAppsSettings);
    internal static void OpenWebViewDownload() => ShellOpen(WebViewDownload);

    internal static void OpenStartupTool(string destination)
    {
        var info = StartupToolStartInfo(destination);
        if (destination == StartupSettings) { ShellOpen(StartupSettings); return; }
        // Directly dispatch the pinned console host. A .msc shell association can
        // be overridden by HKCU and must not choose what executable the app opens.
        using var console = SystemMaintenanceProcessRunner.PinnedTool.TryOpen(info.FileName);
        using var snapIn = SystemMaintenanceProcessRunner.PinnedTool.TryOpen(info.ArgumentList[0]);
        if (console is null || snapIn is null || !console.StillMatches() || !snapIn.StillMatches())
            throw new InvalidOperationException("无法核验 Windows 管理工具。");
        using var process = Process.Start(info);
    }

    internal static ProcessStartInfo StartupToolStartInfo(string destination)
    {
        if (destination == StartupSettings) return new(StartupSettings) { UseShellExecute = true };
        if (destination is not ("taskschd.msc" or "services.msc"))
            throw new ArgumentException("无效的 Windows 管理工具。", nameof(destination));
        string system = Environment.SystemDirectory;
        var command = new ProcessStartInfo(Path.Join(system, "mmc.exe")) { UseShellExecute = true, WorkingDirectory = system };
        command.ArgumentList.Add(Path.Join(system, destination));
        return command;
    }

    private static void ShellOpen(string fixedDestination)
    {
        using var process = Process.Start(new ProcessStartInfo(fixedDestination) { UseShellExecute = true });
    }
}
