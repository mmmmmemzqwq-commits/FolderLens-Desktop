using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal enum WebViewFailure { RuntimeMissing, AssetsIncomplete, ProfileUnwritable, StartupFailed }

internal readonly record struct WebViewDiagnostic(WebViewFailure Failure, int? NativeCode = null)
{
    internal string Code => Failure switch
    {
        WebViewFailure.RuntimeMissing => "runtime-missing",
        WebViewFailure.AssetsIncomplete => "assets-incomplete",
        WebViewFailure.ProfileUnwritable => "profile-unwritable",
        _ => "startup-failed"
    };

    internal string Reason => Failure switch
    {
        WebViewFailure.RuntimeMissing => "缺少 Microsoft Edge WebView2 运行时。",
        WebViewFailure.AssetsIncomplete => "本地界面文件（wwwroot）不完整或无法安全读取。",
        WebViewFailure.ProfileUnwritable => "当前账户无法写入 FolderLens 用户数据目录。",
        _ => "Microsoft Edge WebView2 无法启动或意外关闭。"
    };

    internal string Next => Failure switch
    {
        WebViewFailure.RuntimeMissing => "从微软官方页面安装 Evergreen Runtime，然后重新打开 FolderLens。",
        WebViewFailure.AssetsIncomplete => "请完整解压同版本便携包，或重新安装同版本，然后重试。",
        WebViewFailure.ProfileUnwritable => "请检查本机磁盘剩余空间和当前账户对应用数据目录的写入权限。",
        _ => "请重新打开 FolderLens。若仍失败，可以复制诊断信息。"
    };

    // No exception text, paths, account identifiers, URLs or settings ever enter the clipboard.
    internal string ClipboardText => $"FolderLens {ProductCaption.InformationalVersion}\r\n" +
        $"WebView2: {Code}\r\n{Reason}\r\n" +
        $"Architecture: {RuntimeInformation.ProcessArchitecture}" +
        (NativeCode is int code ? $"\r\nHRESULT: 0x{unchecked((uint)code):X8}" : "");
}

internal sealed class WebViewStartupException(WebViewFailure failure, int? nativeCode = null) : IOException
{
    internal WebViewDiagnostic Diagnostic { get; } = new(failure, nativeCode);
}

// These handles exclude delete sharing: path-only APIs can be handed a verified
// local name while its full ancestor chain and packaged entry assets stay pinned.
internal sealed class WebViewPathPins : IDisposable
{
    private const uint FileReadData = 1, FileWriteData = 2, DeleteAccess = 0x10000, NonDirectory = 0x40;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex EntryAsset = new(
        """\b(?:src|href)\s*=\s*["']\./assets/(?<name>[A-Za-z0-9_-]{1,128}\.(?:js|css))["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly List<SafeFileHandle> _pins = [];
    internal string Path { get; private set; } = "";
    internal DirectoryIdentity? Identity => _pins.Count == 0 ? null : LocalDirectory.GetIdentity(_pins[^1]);

    internal static WebViewPathPins Assets(string baseDirectory)
    {
        var lease = new WebViewPathPins();
        try
        {
            var baseHandle = lease.OpenAbsolute(baseDirectory);
            var wwwroot = lease.OpenDirectory(baseHandle, "wwwroot", create: false);
            var entry = lease.OpenAsset(wwwroot, "desktop.html");
            int length = checked((int)RandomAccess.GetLength(entry));
            if (length > 65_536) throw new IOException();
            var bytes = new byte[length];
            int read = 0;
            while (read < length)
            {
                int count = RandomAccess.Read(entry, bytes.AsSpan(read), read);
                if (count == 0) throw new IOException();
                read += count;
            }
            var names = EntryAsset.Matches(Utf8.GetString(bytes)).Select(match => match.Groups["name"].Value)
                .Distinct(StringComparer.Ordinal).Take(17).ToArray();
            if (names.Length > 16 || !names.Any(n => n.EndsWith(".js", StringComparison.Ordinal)) ||
                !names.Any(n => n.EndsWith(".css", StringComparison.Ordinal)))
                throw new IOException();
            var assets = lease.OpenDirectory(wwwroot, "assets", create: false);
            foreach (string name in names) lease.OpenAsset(assets, name);
            lease.Path = LocalHandlePath.GetCanonicalPath(wwwroot) ?? throw new IOException();
            return lease;
        }
        catch (Exception ex) when (IsFileProblem(ex) || ex is OverflowException or RegexMatchTimeoutException)
        {
            lease.Dispose();
            throw new WebViewStartupException(WebViewFailure.AssetsIncomplete);
        }
        catch { lease.Dispose(); throw; }
    }

    internal static WebViewPathPins Profile(string appData, IReadOnlyList<string> segments, bool webView)
    {
        var lease = new WebViewPathPins();
        try
        {
            string absolute = LocalDirectory.NormalizePath(appData);
            if (!LocalDirectory.IsFixedDrive(absolute)) throw new IOException();
            var current = lease.OpenAbsolute(absolute);
            RecoveryNative.RequireNtfs(current);
            foreach (string segment in segments)
                current = lease.OpenDirectory(current, segment, create: webView);
            if (webView)
            {
                current = lease.OpenDirectory(current, "webview", create: true);
                // Exclusive create + delete-on-close. No pre-existing entry is read, overwritten or removed.
                using var probe = LocalDirectory.OpenRelative(current, ".write-probe-" + Guid.NewGuid().ToString("N"),
                    FileWriteData | DeleteAccess, 0, RecoveryNative.CreateNew, NonDirectory | 0x1000 /* FILE_DELETE_ON_CLOSE */,
                    out _, refuseReparse: true) ?? throw new IOException();
            }
            lease.Path = LocalHandlePath.GetCanonicalPath(current) ?? throw new IOException();
            return lease;
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            lease.Dispose();
            throw new WebViewStartupException(WebViewFailure.ProfileUnwritable);
        }
        catch { lease.Dispose(); throw; }
    }

    private SafeFileHandle OpenAbsolute(string path)
    {
        var file = LocalDirectory.OpenPath(LocalDirectory.NormalizePath(path), list: false, default, out _, _pins)
            ?? throw new IOException();
        _pins.Add(file);
        if (LocalDirectory.CheckDirectory(file, recovery: true) != ScanIssue.None ||
            LocalHandlePath.GetCanonicalPath(file) is null) throw new IOException();
        return file;
    }

    private SafeFileHandle OpenDirectory(SafeFileHandle parent, string component, bool create)
    {
        var child = RecoveryNative.OpenDirectory(parent, component,
            create ? RecoveryNative.OpenOrCreate : RecoveryNative.Open, list: false) ?? throw new IOException();
        _pins.Add(child);
        return child;
    }

    private SafeFileHandle OpenAsset(SafeFileHandle parent, string name)
    {
        var file = LocalDirectory.OpenRelative(parent, name, LocalDirectory.FileReadAttributes | FileReadData,
            1, RecoveryNative.Open, NonDirectory, out _, refuseReparse: true) ?? throw new IOException();
        _pins.Add(file);
        const FileAttributes unsafeFile = FileAttributes.Directory | FileAttributes.ReparsePoint |
            FileAttributes.Offline | FileAttributes.Device | (FileAttributes)(0x40000 | 0x80000 | 0x100000 | 0x400000);
        if ((File.GetAttributes(file) & unsafeFile) != 0 || RandomAccess.GetLength(file) <= 0)
            throw new IOException();
        return file;
    }

    private static bool IsFileProblem(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception;

    public void Dispose()
    {
        for (int i = _pins.Count - 1; i >= 0; i--) _pins[i].Dispose();
        _pins.Clear();
    }
}
