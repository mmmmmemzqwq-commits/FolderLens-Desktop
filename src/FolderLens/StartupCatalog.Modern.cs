using System.Globalization;
using System.Runtime.InteropServices;

namespace FolderLens;

internal enum StartupModernKind { ScheduledTask, Service, MsixStartupTask }
internal enum StartupSettingsTarget { TaskScheduler, Services, WindowsStartup }

internal sealed record StartupModernInfo(StartupModernKind Kind, string Location, string? ProgramPath,
    string[] Triggers, StartupSettingsTarget SettingsTarget);

internal sealed record ScheduledStartupObservation(string Path, string Name, bool? Enabled,
    bool? Boot, bool? Logon, string? Program, bool OtherActions = false, string? ManagementWitness = null,
    bool OtherTriggers = false);
internal sealed record StartupServiceObservation(string Name, string DisplayName, uint StartType,
    bool? Delayed, string? Command, bool SharedProcess, string? ManagementWitness = null);

internal static partial class StartupCatalog
{
    private const int MaxModernRows = 512;
    private static readonly SemaphoreSlim TaskInventoryLane = new(1, 1), ServiceInventoryLane = new(1, 1);
    private static readonly TimeSpan ModernNativeWait = TimeSpan.FromSeconds(3);

    private static void AddModernStartup(List<StartupItem> items, List<string> notes, CancellationToken token,
        ManagedServiceRestoreStore? restoreStore)
    {
        var taskInspection = new FileInspection(token);
        var tasks = ReadBoundedModern(ReadLocalScheduledTasks, TaskInventoryLane, "任务计划程序", notes, token);
        foreach (var task in tasks)
        {
            token.ThrowIfCancellationRequested();
            if (DescribeScheduledStartup(task, taskInspection.ReadDirectImage, WindowsPath(),
                path => GetManagedImageWitness(path, token)) is { } row)
                items.Add(row);
        }
        taskInspection.AppendLimitNote(notes);

        var restores = restoreStore?.Read();
        var services = ReadBoundedModern(
            stop => ReadLocalServices(restores, stop), ServiceInventoryLane, "自动启动服务", notes, token);
        var serviceInspection = new FileInspection(token);
        string windows = WindowsPath();
        int shared = 0;
        foreach (var service in services)
        {
            token.ThrowIfCancellationRequested();
            if (service.SharedProcess) { shared++; continue; }
            if (DescribeStartupService(service, serviceInspection.ReadDirectImage, windows,
                path => GetManagedImageWitness(path, token)) is { } row &&
                (service.StartType == 2 || row.Target is { } target && ManagedServiceRestoreStore.Matches(restores, target)))
                items.Add(row);
        }
        if (shared > 0) notes.Add("自动启动服务：未按共享宿主的签名推断其托管组件归属，未列入共享宿主项。");
        serviceInspection.AppendLimitNote(notes);

        try
        {
            var packages = ModernAppCatalog.ReadStartupTasks(token);
            foreach (var task in packages.Items.Take(MaxModernRows))
            {
                token.ThrowIfCancellationRequested();
                items.Add(DescribeMsixStartup(task.PackageFamilyName, task.PackageName, task.TaskId, task.DisplayName,
                    task.Publisher, task.ProgramPath, task.ManifestEnabled));
            }
            foreach (var note in packages.Notes.Take(10))
                notes.Add(Display(note, 300, "部分 MSIX 启动声明无法读取。"));
            if (packages.Items.Count > MaxModernRows) notes.Add("MSIX 启动声明：达到条目上限。");
        }
        catch (Exception error) when (ModernReadFailure(error))
        {
            token.ThrowIfCancellationRequested();
            notes.Add("MSIX 启动声明读取失败，仅显示其他已读取来源。");
        }
    }

    private sealed record ModernRead<T>(IReadOnlyList<T> Items, string? Note = null);

    private static IReadOnlyList<T> ReadBoundedModern<T>(Func<CancellationToken, ModernRead<T>> read,
        SemaphoreSlim lane, string source, List<string> notes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!lane.Wait(0))
        {
            notes.Add(source + "：上次本机只读查询尚未返回。");
            return [];
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken stopToken = stop.Token;
        var work = Task.Run(() =>
        {
            try { return read(stopToken); }
            catch (OperationCanceledException) { return new ModernRead<T>([]); }
            catch (Exception error) when (ModernReadFailure(error))
            { return new ModernRead<T>([], "当前账户无权读取，或本机只读接口不可用。"); }
            finally { lane.Release(); }
        });
        try
        {
            var result = work.WaitAsync(ModernNativeWait, token).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (result.Note is { } note) notes.Add(source + "：" + note);
            return result.Items;
        }
        catch (TimeoutException)
        {
            notes.Add(source + "：本机查询未在等待时限内返回，未确认此来源。");
            return [];
        }
        finally { stop.Cancel(); }
    }

    private static bool ModernReadFailure(Exception error) => IsReadFailure(error) ||
        error is COMException or InvalidComObjectException or InvalidOperationException or InvalidCastException or
        System.Reflection.TargetInvocationException or System.ComponentModel.Win32Exception or
        Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or DllNotFoundException or EntryPointNotFoundException;

    internal static bool IsWindowsTaskPath(string path) =>
        path.Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);

    internal static StartupItem? DescribeScheduledStartup(ScheduledStartupObservation task,
        Func<string, StartupExecutableProbe?> inspect, string windowsDirectory, Func<string, string?>? imageWitness = null)
    {
        if ((task.Boot is null && task.Logon is null) || task.Path.Length is < 2 or > MaxPathChars ||
            task.Path[0] != '\\' || IsWindowsTaskPath(task.Path)) return null;
        const string source = "任务计划程序 · 只读";
        const string reason = "没有核验到可安全管理的任务登记。请在 Windows 任务计划程序中查看。";
        var program = ExplicitModernPath(task.Program, windowsDirectory, command: false);
        var attribution = ModernAttribution(program, inspect);
        var triggers = new List<string>(3);
        if (task.Boot is { } boot) triggers.Add(boot ? "开机" : "开机（触发器关闭）");
        if (task.Logon is { } logon) triggers.Add(logon ? "登录" : "登录（触发器关闭）");
        if (task.OtherTriggers) triggers.Add("其他计划");
        var state = task.Enabled switch
        {
            false => StartupState.Disabled,
            true when task.Boot == true || task.Logon == true => StartupState.Enabled,
            true => StartupState.Disabled,
            _ => StartupState.Unknown
        };
        string evidence = "本机任务计划程序登记；状态表示所列触发器的配置，不证明任务已运行。" +
            (program is null ? "没有可静态核验的本地 EXE 目标；未解析命令、脚本或 COM 处理器。" :
                "只显示登记的首个可核对本地 EXE；未执行或读取参数。") +
            (task.OtherActions ? "存在其他或未完整核验的动作。" : "");
        var row = new StartupItem(Display(task.Name, 150, "未命名任务"), attribution, source,
            "任务影响取决于条件、延迟和执行内容；未测量开机耗时。", evidence)
        {
            Switch = new(state, false, reason, null),
            Modern = new(StartupModernKind.ScheduledTask, Display(task.Path, MaxPathChars, "未知"),
                program, triggers.ToArray(), StartupSettingsTarget.TaskScheduler)
        };
        if (task.OtherActions || task.OtherTriggers || task.Enabled is null || task.Boot != true && task.Logon != true) return row;
        return WithModernManagement(row, StartupSourceKind.ManagedTask, task.Path, task.ManagementWitness, windowsDirectory, imageWitness);
    }

    internal static StartupItem? DescribeStartupService(StartupServiceObservation service,
        Func<string, StartupExecutableProbe?> inspect, string windowsDirectory, Func<string, string?>? imageWitness = null)
    {
        const uint automaticStart = 2;
        if (service.SharedProcess || service.StartType != automaticStart &&
            !(service.StartType == 3 && service.ManagementWitness is not null)) return null;
        const string source = "自动启动服务 · 只读";
        const string reason = "没有核验到可安全管理的服务登记。可在 Windows 服务管理中核对。";
        var program = ExplicitModernPath(service.Command, windowsDirectory, command: true);
        StartupExecutableProbe? recovered = null;
        var attribution = ModernAttribution(program, path => recovered = inspect(path));
        if (program is not null && IsVerifiedWindowsCore(program, windowsDirectory, recovered)) return null;
        string trigger = service.Delayed switch { true => "自动（延迟）", false => "自动", _ => "自动（延迟状态未核验）" };
        if (service.StartType == 3) trigger = "手动";
        var row = new StartupItem(Display(service.DisplayName, 150, Display(service.Name, 150, "未命名服务")), attribution, source,
            "这里显示自动启动配置，不代表服务当前运行，也未测量启动耗时。",
            "来源为本机服务控制管理器。" +
            (attribution.Source == StartupAttributionSource.SignedImage ? "发布者来自离线核对的本地程序签名。"
                : "未核验是否为第三方；不以程序名或文件自报信息证明归属。"))
        {
            Switch = new(service.StartType == automaticStart ? StartupState.Enabled : StartupState.Disabled, false, reason, null),
            Modern = new(StartupModernKind.Service, Display(service.Name, 256, "未知"), program, [trigger],
                StartupSettingsTarget.Services)
        };
        if (service.Delayed != false) return row;
        return WithModernManagement(row, StartupSourceKind.ManagedService, service.Name, service.ManagementWitness, windowsDirectory, imageWitness);
    }

    private static StartupAttribution ModernAttribution(string? program, Func<string, StartupExecutableProbe?> inspect)
    {
        if (program is null || IsHostName(Path.GetFileName(program)))
            return new(StartupAttributionSource.Unresolved, null, null);
        var probe = inspect(program);
        if (IsHostName(probe?.OriginalFileName) || IsHostName(probe?.InternalName))
            return new(StartupAttributionSource.Unresolved, null, null);
        string title = Display(probe?.Version?.ProductName, 120, Path.GetFileNameWithoutExtension(program));
        string verifiedPublisher = Display(probe?.VerifiedPublisher, 120, "");
        if (verifiedPublisher.Length > 0 && verifiedPublisher == probe?.VerifiedPublisher)
            return new(StartupAttributionSource.SignedImage, title, verifiedPublisher);
        return new(probe?.Version is null ? StartupAttributionSource.Filename : StartupAttributionSource.SelfReportedVersion,
            title, null);
    }

    private static bool IsVerifiedWindowsCore(string program, string windowsDirectory, StartupExecutableProbe? probe)
    {
        if (windowsDirectory.Length == 0 || !IsMicrosoftStartupPublisher(probe?.VerifiedPublisher)) return false;

        string product = (probe?.Version?.ProductName ?? "").Replace("®", "", StringComparison.Ordinal);
        if (!product.Equals("Microsoft Windows Operating System", StringComparison.OrdinalIgnoreCase)) return false;
        string basePath = windowsDirectory.TrimEnd('\\');
        return program.StartsWith(basePath + @"\System32\", StringComparison.OrdinalIgnoreCase) ||
            program.StartsWith(basePath + @"\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
            program.StartsWith(basePath + @"\WinSxS\", StringComparison.OrdinalIgnoreCase);
    }

    internal static StartupItem DescribeMsixStartup(string family, string package, string id, string displayName,
        string? publisher, string? programPath, bool? manifestEnabled)
    {
        const string source = "MSIX / UWP 启动声明 · 只读";
        const string reason = "其他应用的实际用户或策略状态无法核验。请在 Windows 启动设置中查看。";
        string title = Display(package, 140, "已安装的 MSIX 应用");
        string organization = Display(publisher, 140, "");
        string defaultState = manifestEnabled switch { true => "声明默认启用", false => "声明默认禁用", _ => "未声明默认状态" };
        string location = Display(family, 255, title) + " · " + Display(id, 128, "未知任务 ID");
        string? effectiveProgram = programPath is not null && IsExplicitExePath(programPath) ? programPath : null;
        return new(Display(displayName, 150, title), new(StartupAttributionSource.PackageRegistration, title,
            organization.Length == 0 ? null : organization), source,
            "这里只列出包声明，不表示已经启用、运行或被策略允许。",
            "由当前用户的本机安装登记和包清单读取；" + defaultState + "，不代表实际状态。")
        {
            Switch = new(StartupState.Unknown, false, reason, null),
            Modern = new(StartupModernKind.MsixStartupTask, location, effectiveProgram, ["应用启动声明"],
                StartupSettingsTarget.WindowsStartup)
        };
    }

    private static string WindowsPath()
    {
        string path = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return IsLocalPath(path) ? path : "";
    }

    private static string? ExplicitModernPath(string? raw, string windowsDirectory, bool command)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxCommandChars || raw.IndexOf('\0') >= 0) return null;
        string path = raw.Trim(' ', '\t');
        int start = command && path.StartsWith('"') ? 1 : 0;
        string[] allowed = [@"%SystemRoot%\", @"%windir%\", @"\SystemRoot\"];
        foreach (var prefix in allowed)
        {
            if (!path.AsSpan(start).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsLocalPath(windowsDirectory) || windowsDirectory.Length <= 3) return null;
            path = path[..start] + windowsDirectory.TrimEnd('\\') + "\\" + path[(start + prefix.Length)..];
            break;
        }
        return command ? (TryGetRunExecutable(path, out string literal) ? literal : null) :
            IsExplicitExePath(path) ? path : null;
    }
}
