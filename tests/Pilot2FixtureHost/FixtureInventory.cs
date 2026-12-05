using FolderLens;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

// Test-only OS boundary: no real inventory provider, COM object, elevation or uninstaller is reachable here.
internal sealed class FixtureInventory : IRegisteredUninstallResolver
{
    internal const string Publisher = "FolderLens QA Publisher";
    private readonly string _root;
    private readonly Dictionary<InstalledAppRegistrationId, (InstalledAppUninstallRegistration Row, string Image, string Key)> _entries = [];
    private readonly Dictionary<string,string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _logLock=new();
    private const string Cert = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string NativeOnlyArgs = "-runfromtemp -l0x0009 -removeonly";
    private ModernAppRegistration StoreRegistration => new("FolderLens.TestPackage_xxxxxxxxxxxxx",
        "FolderLens.TestPackage_1.2.3.4_x64__xxxxxxxxxxxxx", Path.Join(_root, "MSIX Preview"));
    private ModernAppRegistration ProtectedRegistration => new("FolderLens.Protected_xxxxxxxxxxxxx",
        "FolderLens.Protected_1.0.0.0_x64__xxxxxxxxxxxxx", null);

    internal FixtureInventory(string root)
    {
        _root = Path.GetFullPath(root);
        Add("docs","腾讯文档 3.12.7","TencentDocs","TencentDocs","Uninstall TencentDocs.exe","/allusers",false,true,"3.12.7");
        Add("admin","雷神加速器","LeiGod","LeiGod_Acc","Uninstall.exe",NativeOnlyArgs,false,true,"1.0.0.0","LeiGod.exe");
        Add("admin-direct","管理员直启测试项","DirectSample","CheckedAdmin","Uninstall.exe","/uninstall",true,true,"2.0.0.0");
        Add("music","网易云音乐","CloudMusic","CloudMusic","UnInstall.exe","",true,false,"1.0.0.0");
        Add("cloud","网易云游戏","CloudGaming","Cloud Gaming","unins000.exe","",true,false,"1.0.0.0");
    }
    private void Add(string key,string name,string subKey,string directory,string image,string argument,bool hasLocation,bool x64,string version,string? main=null)
    {
        var dir=Path.Combine(_root,"自选 安装位置",directory); var path=Path.Combine(dir,image);
        var id=new InstalledAppRegistrationId(x64?InstalledAppsCatalog.CatalogSource.LocalMachine64:InstalledAppsCatalog.CatalogSource.LocalMachine32,subKey);
        string cmd="\""+path+"\""+(argument==""?"":" "+argument);
        var row=new InstalledAppUninstallRegistration(id,name,Publisher,cmd,hasLocation?dir:null,0,0,0,null,null){
            DisplayVersion=version, DisplayIcon=main is null?null:"\""+Path.Combine(dir,main)+"\",0"};
        _entries.Add(id,(row,path,key));
        if(key!="cloud") _hashes[path]=Hash(path);
        if(main!=null){var full=Path.Combine(dir,main);_hashes[full]=Hash(full);}
    }
    private static string Hash(string file){using var s=File.OpenRead(file);return Convert.ToHexString(SHA256.HashData(s));}
    private string Mode(string key){var p=Path.Combine(_root,"outcome-"+key+".txt");return File.Exists(p)?File.ReadAllText(p).Trim():"present";}
    private InstalledAppUninstallRegistration? Read(InstalledAppRegistrationId id,CancellationToken t)
    {
        t.ThrowIfCancellationRequested();
        if(!_entries.TryGetValue(id,out var s))return null;
        return Mode(s.Key) switch { "removed"=>null, "changed"=> s.Row with { DisplayVersion="9.9.9" }, _=>s.Row };
    }
    private InstalledInventory List(CancellationToken t)
    {
        var items=new List<InstalledApp>();
        foreach (var (id, s) in _entries)
        {
            var r = Read(id, t);
            if (r is null) continue;
            long? bytes = s.Key switch { "docs" => 9007199254740992, "music" => 9007199254740993, _ => null };
            DateOnly? date = s.Key switch { "docs" => new(2025, 12, 31), "music" => new(2026, 1, 1), _ => null };
            items.Add(new InstalledApp(r.Name, Publisher, bytes,
                id.Source==InstalledAppsCatalog.CatalogSource.LocalMachine64?"测试登记 · HKLM (64)":"测试登记 · HKLM (32)")
                { RegistrationId = id, UninstallRegistration = r, DisplayVersion = r.DisplayVersion, InstallDate = date });
        }
        if (Mode("store") != "removed")
            items.Add(new("MSIX 测试阅读器", Publisher, null, "Microsoft Store / MSIX")
            {
                DisplayVersion = "1.2.3.4", ModernRegistration = StoreRegistration
            });
        items.Add(new("MSIX 受保护测试应用", Publisher, null, "Microsoft Store / MSIX")
        {
            DisplayVersion = "1.0.0.0", ModernRegistration = ProtectedRegistration
        });
        Log("list");return new(items,[]);
    }
    private InstalledAppUninstallTarget? Verify(InstalledAppUninstallPlan p,CancellationToken t,out UninstallReason reason)
    {
        return InstalledAppsUninstallVerification.OpenValidatedTarget(p,t,(r,c)=>Read(r.Id,c)==r,
            (fn,_)=>_hashes.TryGetValue(fn,out string? known)&&Hash(fn)==known?new InstalledAppsUninstallVerification.VerifiedSigner(Publisher,Cert):null,
            ()=>true, out reason,
            (r,c)=>_entries[r.Id].Key=="admin-direct" && Read(r.Id,c)==r,
            (_,_)=>_entries[p.Registration.Id].Key=="admin-direct");
    }
    private void Launch(ProcessStartInfo info)
    {
        var fixture=_entries.Values.Single(e=>string.Equals(e.Image,info.FileName,StringComparison.OrdinalIgnoreCase));
        if (fixture.Key=="admin-direct")
        {
            if (!info.UseShellExecute || info.Verb!="runas" ||
                !info.ArgumentList.SequenceEqual(["/uninstall"]) || !string.IsNullOrEmpty(info.Arguments) ||
                !string.Equals(info.WorkingDirectory,Path.GetDirectoryName(info.FileName),StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_hashes[fixture.Image],Hash(fixture.Image),StringComparison.Ordinal))
                throw new InvalidOperationException("Expected exactly the verified fixture elevation request.");
            // Evidence only: never start this image or prompt for real administrator authorization.
            Log("direct-uac-simulated",fixture.Key);
            return;
        }
        if(fixture.Key is not ("docs" or "music") || info.UseShellExecute || info.Verb?.Length>0 ||
           !string.Equals(_hashes[info.FileName],Hash(info.FileName),StringComparison.Ordinal) ||
           !string.Equals(info.WorkingDirectory,Path.GetDirectoryName(info.FileName),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Not a benign fixture recorder.");
        string[] expected=fixture.Key=="docs"?["/allusers"]:[];
        if(!info.ArgumentList.SequenceEqual(expected) || !string.IsNullOrEmpty(info.Arguments))throw new InvalidOperationException("Unexpected argv.");
        using var child=Process.Start(info)??throw new IOException("Fixture recorder did not start.");
        Log("started",fixture.Key);
    }
    private RegistrationRemovalStatus Check(InstalledAppUninstallRegistration r,CancellationToken t) =>
        InstalledAppsUninstallOutcome.CheckCore(r,t,(id,c)=>{
            var mode=Mode(_entries[id].Key);
            return mode switch {
                "unknown"=>new RegistrationRemovalObservation(5,null),
                "removed"=>new RegistrationRemovalObservation(0,2,ConfirmedMissingLeaf:true),
                _=>new RegistrationRemovalObservation(0,0,true,Read(id,c))
            };});
    private InstalledAppsUninstallService MakeService() => InstalledAppsUninstallService.CreateWithDetailedVerification(
        Read, Verify, Launch, Path.Combine(Environment.SystemDirectory, "msiexec.exe"), []);

    internal IPilotUninstallBackend MakeBackend(InstalledAppsUninstallService? service = null)
    {
        return new PilotUninstallBackend(List, service ?? MakeService(),
            (r,t)=>InstalledAppsRegisteredUninstall.RunCore(r,this,false,(_,_,_)=>throw new InvalidOperationException("Unexpected probe dispatch"),t,Stable),
            (r,expected,t,owner,confirm)=>InstalledAppsRegisteredUninstall.RunCore(r,this,true,(_,op,ct)=>{
                ct.ThrowIfCancellationRequested();
                if(_entries[r.Id].Key!="admin" || op.CanonicalName!="remove" || owner==0)throw new InvalidOperationException("Wrong OS sink.");
                // Simulated OS prompt/return only: never execute the admin PE or invoke the real Shell.
                var modeFile=Path.Combine(_root,"system-receipt.txt");
                var result=File.Exists(modeFile)?File.ReadAllText(modeFile).Trim():"requested";
                Log("system-"+result,"admin");
                return result switch {"cancelled"=>RegisteredUninstallResult.Cancelled,"uncertain"=>RegisteredUninstallResult.Indeterminate,_=>RegisteredUninstallResult.Submitted};
            },t,Stable,expected,confirm).Result,Check, ReadStore, SubmitStore);
    }

    private ModernRemovalStatus ReadStore(ModernAppRegistration registration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (registration == ProtectedRegistration) return ModernRemovalStatus.NotRemovable;
        if (registration != StoreRegistration) return ModernRemovalStatus.Unknown;
        return Mode("store") switch
        {
            "removed" => ModernRemovalStatus.Removed,
            "changed" => ModernRemovalStatus.Changed,
            _ => ModernRemovalStatus.Available
        };
    }

    private ModernRemovalSubmission SubmitStore(ModernAppRegistration registration, CancellationToken token)
    {
        if (ReadStore(registration, token) != ModernRemovalStatus.Available) return ModernRemovalSubmission.Changed;
        Log("store-requested", "store");
        return ModernRemovalSubmission.Submitted;
    }

    internal bool Diagnose(out string report)
    {
        var service = MakeService();
        var backend = MakeBackend(service);
        bool passed = true;
        List<object> results = [];
        foreach (var (registration, image, sample) in _entries.Values)
        {
            var assessment = service.Inspect(registration, CancellationToken.None);
            var decision = backend.Inspect(registration, CancellationToken.None);
            var expected = sample switch { "admin" => "windows", "cloud" => "missing", _ => "vendor" };
            string[] expectedArguments = sample switch
            {
                "docs" => ["/allusers"], "admin" => NativeOnlyArgs.Split(' '), "admin-direct" => ["/uninstall"], _ => []
            };
            passed &= decision.State == expected && decision.Path == image &&
                decision.MayPrompt == (sample is "admin" or "admin-direct") && decision.Arguments.SequenceEqual(expectedArguments);
            object? headers = null;
            if (File.Exists(image))
            {
                var version = FileVersionInfo.GetVersionInfo(image);
                using var pe = new PEReader(File.OpenRead(image));
                var header = pe.PEHeaders.PEHeader!;
                headers = new { imageKind = header.Magic.ToString(), header.AddressOfEntryPoint,
                    resources = header.ResourceTableDirectory.Size, version.CompanyName, version.ProductName,
                    version.FileDescription, version.OriginalFilename };
            }
            results.Add(new { sample, expected, decision.State, decision.Path, decision.Arguments, decision.MayPrompt,
                decision.Message, reason = assessment.Reason.ToString(), headers });
        }
        report = JsonSerializer.Serialize(new { passed, results }, new JsonSerializerOptions { WriteIndented = true });
        return passed;
    }
    private static string Stable(WindowsHandoffRow row)=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("test-only-shell-item:"+row.Name)));
    public bool IsStandardHost()=>true;
    public InstalledAppUninstallRegistration? ReadRegistration(InstalledAppRegistrationId id,CancellationToken t)=>Read(id,t);
    public bool IsTrustedRegistration(InstalledAppUninstallRegistration r,CancellationToken t)=>Read(r.Id,t)==r;
    public RegisteredUninstallTarget? PinTarget(InstalledAppUninstallRegistration r,CancellationToken t)
    {
        t.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(r.Id,out var fixture) ||
            !InstalledAppsRegisteredUninstall.TryReadInteractiveTarget(r,out var target,out var args) ||
            !string.Equals(fixture.Image,target,StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target)) return null;
        return new RegisteredUninstallTarget(target,args,Publisher,Hash(target));
    }
    public IReadOnlyList<InstalledAppRegistrationId>? ReadRegistrations(string name,CancellationToken t)=>_entries.Keys.Where(k=>Read(k,t)?.Name==name).ToList();
    public IReadOnlyList<WindowsHandoffRow>? ReadShellRows(string name,CancellationToken t)=>_entries.Keys.Select(i=>Read(i,t)).Where(r=>r?.Name==name).Select(r=>new WindowsHandoffRow(r!.Name,r.Publisher,r.DisplayVersion,r.InstallLocation,null)).ToList();
    public bool IsSameShellItem(WindowsHandoffRow a,WindowsHandoffRow b)=>a==b;
    public IRegisteredUninstallMenu? ReadMenu(WindowsHandoffRow r,CancellationToken t)=>new FakeMenu();
    private sealed class FakeMenu : IRegisteredUninstallMenu {public IReadOnlyList<RegisteredUninstallAction> Actions{get;}=[new(1,"properties","属性",true),new(4,"remove","卸载",true)];public void Dispose(){}}
    private void Log(string action,string? sample=null)
    {
        lock(_logLock)File.AppendAllText(Path.Combine(_root,"actions.ndjson"),JsonSerializer.Serialize(new {action,sample})+Environment.NewLine);
    }
    internal void SettingsOnly()=>Log("settings");
}
