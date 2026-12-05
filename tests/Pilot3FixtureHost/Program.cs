using FolderLens;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is not [var marker] || !Guid.TryParseExact(marker, "N", out var id)) return 2;
        var stage = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (stage.Name != "host" || stage.Parent is not { } root || root.Name != id.ToString("N") ||
            root.Parent?.Name != "module-fixtures" || !File.Exists(Path.Join(root.FullName,"qa.marker")) ||
            File.ReadAllText(Path.Join(root.FullName,"qa.marker")) != marker) return 3;
        try
        {
            void Log(string s) { lock (gate) File.AppendAllText(Path.Join(root.FullName,"events.txt"), s + "\n"); }
            ApplicationConfiguration.Initialize();
            string data = Path.Join(root.FullName, "Fixture Local");
            string windows = Path.Join(root.FullName, "Fixture Windows");
            var preview = new TempPreviewService(data, Path.Join(data, "Temp"),
                browserRunning: rule => rule == TempSourceRule.ChromeCache);
            var system = new TempSystemStorage(windows, token =>
            {
                token.ThrowIfCancellationRequested();
                Log("temp.system.stats");
                return new TempSystemGroup("recycle", null, "3000123", "complete", null);
            }, () => Log("temp.system.settings:ms-settings:storagesense"));
            var temp = new DesktopTempSession(preview, tiered: true, system: system);
            var state = StartupState.Enabled;
            var source = new StartupTarget(StartupSourceKind.UserRun, "QA tray", new string('A',64));
            var unknownSource = new StartupTarget(StartupSourceKind.UserRun, "QA unidentified", new string('B',64));
            string modernProgram = Path.Join(data, "QA Modern", "fixture-agent.exe");
            StartupExecutableProbe? InspectFixtureImage(string path) => path == modernProgram
                ? new(new StartupFileMetadata("QA Modern Agent", null), "QA Signed Publisher") : null;
            StartupInventory Read(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested(); Log("startup.read");
                List<StartupItem> rows = [new StartupItem("样本托盘", new(StartupAttributionSource.Filename, "样本工作台", null), "当前用户 · QA", "影响下次登录，不影响手动打开。", "文件名线索。")
                        { Target=source, Switch=new StartupFlag(state,true,"","sample-"+state) },
                    new StartupItem("未识别样本", new(StartupAttributionSource.Unresolved, null, null), "当前用户 · QA", "未知", "无可核实的文件。")
                        { Target=unknownSource, Switch=new StartupFlag(StartupState.Unknown,false,"测试来源没有可读的状态记录。",null) }];
                // The first part of the regression still exercises precisely the prior
                // classic fixture; enable these synthetic observations on explicit refresh.
                if (File.Exists(Path.Join(root.FullName, "enable-modern-startup")))
                {
                    rows.Add(StartupCatalog.DescribeScheduledStartup(
                        new(@"\QA\ArchiveFixture", "样本计划任务", true, true, false, modernProgram),
                        InspectFixtureImage, windows) ?? throw new InvalidOperationException("QA modern task missing"));
                    rows.Add(StartupCatalog.DescribeStartupService(
                        new("QAFixtureService", "样本自启服务", 2, true, $"\"{modernProgram}\"", false),
                        InspectFixtureImage, windows) ?? throw new InvalidOperationException("QA modern service missing"));
                    rows.Add(StartupCatalog.DescribeMsixStartup("QA.Fixture_msix", "QA Modern Package", "FixtureStartup",
                        "样本 MSIX 启动项", "QA Package Publisher", modernProgram, true));
                }
                return new(rows, []);
            }
            StartupChangeResult Toggle(StartupItem item,StartupState desired,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Log("startup.apply.attempt");
                if (item.Target != source || item.Switch.State != state) throw new InvalidOperationException("过期的测试项");
                Log("startup.apply"); if (!File.Exists(Path.Join(root.FullName,"simulate-mismatch"))) state=desired;
                return new(true,"已请求更改。");
            }
            var startup = new DesktopStartupSession(Read, Toggle, destination =>
            {
                Log("settings");
                Log("startup.settings:" + destination); // record the fixed route only; never launch an OS tool
            });
            int cycle=0;
            DesktopNetworkFeed Feed()
            {
                Log("network.begin");
                int attempts = 0;
                bool promoted = false;
                NetworkView Net(CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested(); int n=Interlocked.Increment(ref cycle); Log("network.read");
                    bool rates = Volatile.Read(ref promoted);
                    return new(800+n,2400+n,[new(2,700,2200),new(1,null,null),new(0,800+n,2400+n)],
                        [new AppNetworkRow(4242,34742,"样本进程", rates ? 16 : null, rates ? 96 : null, [])
                        { EstablishedTcpConnections = 3, SessionUpBytes = rates ? 20000UL : null,
                            SessionDownBytes = rates ? 9007199254740993UL : null,
                            ObservedSince = rates ? new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero) : null }],
                        "", "")
                    {
                        AppsMode = rates ? AppNetworkMode.Traffic : AppNetworkMode.TcpConnections,
                        CanRequestElevation = !rates,
                        Adapters = [new(41, "QA 以太网", false, 123, 456, [new(0,123,456)]),
                            new(42, "QA 虚拟网卡", true, null, null, [])]
                    };
                }
                return new(Net, () => { if (promoted) Log("network.helper.closed"); Log("network.end"); })
                {
                    PreflightInstall = ct => { ct.ThrowIfCancellationRequested(); return DesktopEtwStatus.Ready; },
                    EnableRates = ct =>
                    {
                        ct.ThrowIfCancellationRequested();
                        Log("network.helper.request");
                        if (++attempts == 1) return Task.FromResult(new NetworkRateStart(NetworkRateState.Cancelled,
                            "已取消管理员确认，继续显示 TCP 连接。"));
                        Volatile.Write(ref promoted, true);
                        return Task.FromResult(new NetworkRateStart(NetworkRateState.Started, "夹具只读计数器已连接。"));
                    }
                };
            }
            var network=new DesktopNetworkSession(Feed,
                (row,ct)=>row.Pid==4242 ? new ContentsFolder(data,new(1,default)) : throw new IOException("未知进程"),
                (folder,ct)=>{if(folder.Path!=data)throw new IOException("目录不匹配");Log("folder");},(str,ct)=>Log("copy:"+str));
            using var host = new DesktopHostForm(id,new NoUninstall(),()=>Log("settings-uninstall"),temp,startup,network);
            Application.Run(host);
            return 0;
        }
        catch(Exception error) { File.WriteAllText(Path.Join(root.FullName,"qa-error.txt"),error.ToString());return 4; }
    }
    private static readonly object gate = new();
    private sealed class NoUninstall : IPilotUninstallBackend {
        public InstalledInventory List(CancellationToken _) => new([], []);
        public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration _, CancellationToken ct) => throw new InvalidOperationException();
        public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration _, PilotUninstallDecision __, CancellationToken ct,nint h)=>throw new InvalidOperationException();
        public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration _,CancellationToken ct)=>throw new InvalidOperationException();
    }
}
