// Test executable only. No registry, networking, elevation request, delete or uninstall operations.
using System;
using System.IO;
using System.Reflection;
using System.Security.Principal;
[assembly: AssemblyCompany("FolderLens QA Publisher")]
#if DOCS
[assembly: AssemblyProduct("TencentDocs")]
#elif MUSIC
[assembly: AssemblyProduct("CloudMusic")]
#else
[assembly: AssemblyProduct("LeiGod")]
#endif
#if MAIN
[assembly: AssemblyTitle("LeiGod")]
#else
[assembly: AssemblyTitle("FolderLens QA Uninstall Recorder")]
#endif
[assembly: AssemblyVersion("1.0.0.0")]
internal class FixtureRecorder {
  [STAThread] static int Main(string[] args) {
#if ADMIN || MAIN
    // Evidence-only PE for the system action fixture. It is NEVER a launch target.
    return 13;
#else
    try {
      string exe=Assembly.GetExecutingAssembly().Location;
      var dir=new DirectoryInfo(Path.GetDirectoryName(exe)); var root=dir.Parent.Parent;
      Guid tag;
      if(root.Parent.Name!="ui-fixtures" || !Guid.TryParseExact(root.Name,"N",out tag) ||
        dir.Parent.Name!="自选 安装位置" || !String.Equals(dir.FullName,Environment.CurrentDirectory,StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(Path.Combine(root.FullName,"folderlens-qa.marker")) ||
        File.ReadAllText(Path.Combine(root.FullName,"folderlens-qa.marker")).Trim()!=root.Name) return 2;
      foreach(var a in new[]{dir,dir.Parent,root}) if((a.Attributes & FileAttributes.ReparsePoint)!=0)return 3;
      if(new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))return 4;
      string[] lines=new string[args.Length+2]; lines[0]=args.Length.ToString(); lines[1]=exe; Array.Copy(args,0,lines,2,args.Length);
      File.WriteAllLines(Path.Combine(dir.FullName,"argv-"+Guid.NewGuid().ToString("N")+".txt"),lines);
      return 0;
    }catch{return 5;}
#endif
  }
}
