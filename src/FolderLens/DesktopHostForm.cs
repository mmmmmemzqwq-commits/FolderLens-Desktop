using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FolderLens;

internal sealed partial class DesktopHostForm : Form
{
    private const string HostName = "folderlens.example";
    private const string PageUrl = "https://" + HostName + "/desktop.html";
    private readonly string _profile;
    private readonly string _appData;
    private readonly string[] _profileSegments;
    private readonly bool _isFixture;
    private readonly DesktopUiPreferences _uiPreferences;
    private readonly DesktopWindowPlacement _windowPlacement;
    private readonly DesktopWindowState? _savedWindow;
    private FormWindowState _lastNonMinimized = FormWindowState.Normal;
    private readonly Guid _pickerId;
    private readonly DesktopDiskSession _disk;
    private readonly DesktopUninstallSession _apps;
    private readonly Action _openAppSettings;
    private readonly Control _loading = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = "正在打开 FolderLens…", AccessibleName = "启动状态" };
    private WebView2? _view;
    private CoreWebView2? _core;
    private int _generation;
    private bool _closed, _failed;
    private WebView2RecoveryForm? _recovery;
    private WebViewPathPins? _assetPins, _profilePins;
    private DesktopTempSession? _temp;
    private readonly DesktopStartupSession _startup;
    private readonly DesktopNetworkSession _network;
    private string _currentPage = "home";
    private long _viewEpoch;

    internal DesktopHostForm(Guid? fixture = null, IPilotUninstallBackend? uninstallBackend = null, Action? openAppSettings = null,
        DesktopTempSession? tempSession = null, DesktopStartupSession? startupSession = null, DesktopNetworkSession? networkSession = null,
        DiskFileServices? fileServices = null, ReleaseUpdateService? fixtureUpdates = null)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string home = Path.Combine(appData, PreviewStorage.AppFolder);
        _appData = appData;
        _isFixture = fixture.HasValue;
        _profile = fixture is Guid id ? Path.Combine(home, "test-profiles", id.ToString("N")) : home;
        var storeSegments = _profileSegments = fixture is Guid testId
            ? [PreviewStorage.AppFolder, "test-profiles", testId.ToString("N")] : [PreviewStorage.AppFolder];
        _uiPreferences = new DesktopUiPreferences(appData, storeSegments);
        _windowPlacement = new DesktopWindowPlacement(appData, storeSegments);
        _savedWindow = _windowPlacement.Read();
        _pickerId = fixture ?? new Guid("91b92c3d-d85b-4203-bcb9-ab0210ba4bae");
        _aiConfigPath = Path.Combine(_profile, "ai-provider.bin");
        _disk = new DesktopDiskSession(Path.Combine(_profile, "space-baseline.bin"), fileServices);
        _apps = new DesktopUninstallSession(uninstallBackend ?? new PilotUninstallBackend());
        _openAppSettings = openAppSettings ?? WindowsTools.OpenInstalledApps;
        _temp = tempSession;
        _startup = startupSession ?? new DesktopStartupSession(appData, storeSegments);
        _network = networkSession ?? new DesktopNetworkSession();
        _releaseUpdates = fixtureUpdates is null || fixture.HasValue ? fixtureUpdates :
            throw new ArgumentException("An update fixture requires an isolated desktop profile.", nameof(fixtureUpdates));
        Name = "FolderLensDesktop"; Text = ProductCaption.VersionedName; StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        FolderLensIcon.Apply(this);
        ApplyInitialPlacement();
        Controls.Add(_loading); Shown += async (_, _) => await StartWebView();
    }

    private bool ApplyInitialPlacement()
    {
        Rectangle fallback = Screen.FromPoint(Cursor.Position).WorkingArea;
        var workAreas = Array.ConvertAll(Screen.AllScreens, screen => screen.WorkingArea);
        Rectangle initial = DesktopWindowPlacement.Fit(_savedWindow?.Bounds, workAreas, fallback, out bool restored);
        // The form uses real screen coordinates under PerMonitorV2. Clamp the minimum to
        // the current work area rather than letting auto-scaling force the window off-screen.
        MinimumSize = new(Math.Min(DesktopWindowPlacement.Minimum.Width, initial.Width),
            Math.Min(DesktopWindowPlacement.Minimum.Height, initial.Height));
        Bounds = initial;
        return restored;
    }

    protected override void OnLoad(EventArgs e)
    {
        // The pre-handle placement selects the monitor; re-apply the physical bounds after autoscaling.
        if (ApplyInitialPlacement() && _savedWindow is { Maximized: true })
            _lastNonMinimized = WindowState = FormWindowState.Maximized;
        base.OnLoad(e);
    }

    protected override void OnResize(EventArgs e)
    {
        if (WindowState != FormWindowState.Minimized) _lastNonMinimized = WindowState;
        base.OnResize(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (!e.Cancel && !_failed)
        {
            var normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            bool maximized = WindowState == FormWindowState.Maximized ||
                (WindowState == FormWindowState.Minimized && _lastNonMinimized == FormWindowState.Maximized);
            _windowPlacement.Save(normal, maximized);
        }
    }

    private async Task StartWebView()
    {
        try
        {
            var assets = _assetPins = WebViewPathPins.Assets(AppContext.BaseDirectory);
            var profile = _profilePins = WebViewPathPins.Profile(_appData, _profileSegments, webView: true);
            var view = new WebView2 { Dock = DockStyle.Fill, Name = "DesktopWebView", AccessibleName = "FolderLens 工作区" };
            _view = view; Controls.Add(view); _loading.BringToFront();
            // The loader permits both environment and registry overrides. Keep the
            // effective user data folder at the pinned local path in this process only.
            const string folderOverride = "WEBVIEW2_USER_DATA_FOLDER";
            string? previous = Environment.GetEnvironmentVariable(folderOverride, EnvironmentVariableTarget.Process);
            CoreWebView2Environment env;
            try
            {
                Environment.SetEnvironmentVariable(folderOverride, profile.Path, EnvironmentVariableTarget.Process);
                env = await CoreWebView2Environment.CreateAsync(null, profile.Path);
            }
            finally
            {
                Environment.SetEnvironmentVariable(folderOverride, previous, EnvironmentVariableTarget.Process);
            }
            if (_closed) return;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(env.UserDataFolder), profile.Path, StringComparison.OrdinalIgnoreCase))
                throw new WebViewStartupException(WebViewFailure.ProfileUnwritable);
            await view.EnsureCoreWebView2Async(env);
            if (_closed) return;
            CoreWebView2 core = _core = view.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false; core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false; core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false; core.Settings.IsWebMessageEnabled = true;
            core.Settings.IsGeneralAutofillEnabled = false; core.Settings.IsPasswordAutosaveEnabled = false;
            core.SetVirtualHostNameToFolderMapping(HostName, assets.Path, CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, e) => { if (!IsPage(e.Uri)) e.Cancel = true; else { ++_generation; ResetAllViews(); CancelPending(); } };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                var url = e.Request.Uri;
                if (!IsLocalResource(url))
                    e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "Content-Length: 0");
            };
            core.WebMessageReceived += Receive;
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    QueueFallback(new(WebViewFailure.StartupFailed));
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess || !IsPage(core.Source))
                {
                    if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                        QueueFallback(new(WebViewFailure.AssetsIncomplete));
                    return;
                }
                if (!_closed && !_failed) { _loading.Visible = false; view.BringToFront(); view.Focus(); }
            };
            core.Navigate(PageUrl);
        }
        catch (WebView2RuntimeNotFoundException ex) { Fallback(new(WebViewFailure.RuntimeMissing, ex.HResult)); }
        catch (WebViewStartupException ex) { Fallback(ex.Diagnostic); }
        catch (Exception ex) when (!_closed) { Fallback(new(WebViewFailure.StartupFailed, ex.HResult)); }
        catch (Exception) when (_closed) { }
    }
    private static bool IsPage(string? input) => string.Equals(input, PageUrl, StringComparison.Ordinal);
    private static bool IsLocalResource(string input) =>
        Uri.TryCreate(input, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
        url.IdnHost == HostName && url.IsDefaultPort && url.UserInfo.Length == 0;
    private void QueueFallback(WebViewDiagnostic diagnostic)
    {
        if (!IsDisposed && IsHandleCreated && !_closed) BeginInvoke((Action)(() => Fallback(diagnostic)));
    }

    private void Fallback(WebViewDiagnostic diagnostic)
    {
        if (_closed || _failed || IsDisposed) return;
        _failed = true; ++_generation; ResetAllViews(); CancelPending();
        TearDownWebView();
        _loading.Visible = false;
        // The synthetic acceptance profile must never open production recovery data.
        var recovery = _recovery = new WebView2RecoveryForm(diagnostic, OpenRecoveryDataDirectory,
            _isFixture ? null : () => new TempRecoveryService(new TempPreviewService()));
        recovery.FormClosed += (_, _) => { if (!_closed && !IsDisposed) Close(); };
        recovery.Show();
        Hide();
    }

    private void TearDownWebView()
    {
        _core = null;
        try { _view?.Dispose(); }
        finally
        {
            _view = null;
            _assetPins?.Dispose(); _assetPins = null;
            _profilePins?.Dispose(); _profilePins = null;
        }
    }

    private void OpenRecoveryDataDirectory() =>
        DesktopSettingsAbout.OpenDirectory(_appData, _profileSegments, default);
    private void ResetAllViews()
    {
        ++_viewEpoch; _currentPage = "home";
        _diagnosticContext.Discard();
        CancelAiRequests();
        CancelUpdateRequests();
        _optimizer?.Dispose(); _optimizer = null;
        _disk.InvalidateFileView(); _apps.InvalidateView(); _temp?.InvalidateView(); InvalidateCleanup(); InvalidateMaintenance();
        _startup.InvalidateView(); _network.InvalidateView();
    }
    private void SwitchView(string next)
    {
        if (next is not ("home" or "disk" or "temp" or "startup" or "uninstall" or "network" or "settings" or "optimizer"))
            throw new ArgumentException("没有这个工具入口。");
        if (_currentPage == next) return;
        if (_currentPage == "optimizer") _diagnosticContext.Discard();
        if (_currentPage == "settings") { CancelUpdateRequests(); CancelAboutRequests(); }
        // Withdraw any unused confirmation before the new view can receive a response.
        switch (_currentPage)
        {
            case "home": CancelHomeOverview(); break;
            case "disk": CancelDiskInfo(); _disk.InvalidateFileView(); break;
            case "uninstall": _apps.InvalidateView(); break;
            case "temp": _temp?.InvalidateView(); InvalidateCleanup(); InvalidateMaintenance(); break;
            case "startup": _startup.InvalidateView(); break;
            case "network": _network.InvalidateView(); break;
            case "optimizer":
            case "settings": CancelAiRequests(); break;
        }
        ++_viewEpoch; _currentPage = next;
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true; ++_generation; InvalidateMaintenance(); CancelPending(); _optimizer?.Dispose(); _aiProvider?.Dispose();
        _releaseUpdates?.Dispose();
        _diagnosticContext.Discard();
        _apps.Dispose(); _temp?.Dispose(); _startup.Dispose(); _network.Dispose(); _disk.Dispose();
        TearDownWebView();
        _recovery?.Dispose();
        base.OnFormClosed(e);
    }
}
