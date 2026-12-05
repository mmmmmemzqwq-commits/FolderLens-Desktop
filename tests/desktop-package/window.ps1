# Operates only on the exact packaged test process; no global input or desktop enumeration outside that PID.
param([int]$OwnerPid,[string]$Exe,[ValidateSet('size','native','pick','dismissPicker','close','info','fallback','maximize','restore','diagnosticsAccept','diagnosticsCancel','riskAccept','riskCancel')][string]$Action,[int]$Width=900,[int]$Height=600,[string]$Match='',[string]$Fixture='')
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$pr=Get-Process -Id $OwnerPid -ErrorAction Stop
if(![string]::Equals($pr.Path,[IO.Path]::GetFullPath($Exe),[StringComparison]::OrdinalIgnoreCase)){throw 'Process path did not match test executable.'}
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class PilotWindow {
 public struct R{ public int X,Y,Right,Bottom; }
 private delegate bool EnumCB(IntPtr h,IntPtr p);
 [DllImport("user32.dll")] static extern bool EnumWindows(EnumCB cb,IntPtr p);
 [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h,out int pid);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,StringBuilder s,int n);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder s,int n);
 [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h,out R r);
 [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h,out R r);
 [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
 [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h,uint flags);
 [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public uint Size; public R Full,Work; public uint Flags; }
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h,ref MonitorInfo data);
 public static R Bounds(IntPtr h){if(!GetWindowRect(h,out var r))throw new Exception("window rectangle unavailable");return r;}
 public static R WorkArea(IntPtr h){var m=new MonitorInfo { Size=(uint)Marshal.SizeOf(typeof(MonitorInfo)) };if(!GetMonitorInfo(MonitorFromWindow(h,2),ref m))throw new Exception("monitor work area unavailable");return m.Work;}
 [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int ht,uint flags);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h,int id);
 [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h,uint command);
 [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
 [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
 [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent,EnumCB cb,IntPtr p);
 [DllImport("user32.dll",EntryPoint="SendMessageTimeoutW")] static extern IntPtr SendBounded(IntPtr h,uint msg,IntPtr w,IntPtr l,uint flags,uint timeout,out IntPtr result);
 [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")] static extern IntPtr ReadBounded(IntPtr h,uint msg,IntPtr w,StringBuilder l,uint flags,uint timeout,out IntPtr result);
 public static bool IsOwnedDiagnostic(IntPtr dialog,IntPtr main,int pid,bool risk){
   GetWindowThreadProcessId(dialog,out int actual);
   return main!=IntPtr.Zero&&actual==pid&&GetWindow(dialog,4)==main&&
     IsWindowVisible(dialog)&&Cls(dialog)=="#32770"&&Title(dialog)==(risk?"确认 AI 清理风险判别":"确认 AI 自主只读诊断");
 }
 public static void RespondToDiagnostic(IntPtr dialog,IntPtr main,int pid,int id,string endpoint,bool risk){
   if(!IsOwnedDiagnostic(dialog,main,pid,risk)||(id!=1&&id!=2))throw new Exception("Diagnostic modal ownership changed.");
   var body=new StringBuilder();
   EnumChildWindows(dialog,(h,p)=>{
     GetWindowThreadProcessId(h,out int actual);
     if(actual==pid&&GetParent(h)==dialog&&Cls(h)=="Static"){
       var text=new StringBuilder(1400);
       var read=ReadBounded(h,0x000d,(IntPtr)text.Capacity,text,2,1000,out var length); // WM_GETTEXT
       if(read!=IntPtr.Zero&&length.ToInt64()>0)body.AppendLine(text.ToString());
     }
     return true;
   },IntPtr.Zero);
   string notice=body.ToString();
   if(!Array.Exists(notice.Split('\n'), line=>line.TrimEnd('\r').Equals(endpoint,StringComparison.Ordinal))||
      !notice.Contains("不读取文件内容",StringComparison.Ordinal)||
      !notice.Contains("可能发给你配置的 AI 服务商",StringComparison.Ordinal)||
      (risk&&!notice.Contains("不执行任何清理或系统操作",StringComparison.Ordinal)))
     throw new Exception("Did not verify the expected endpoint and privacy description in the owned diagnostic modal.");
   var button=GetDlgItem(dialog,id);
   GetWindowThreadProcessId(button,out int actual);
   if(button==IntPtr.Zero||actual!=pid||GetParent(button)!=dialog||Cls(button)!="Button"||!IsWindowEnabled(button))
     throw new Exception("Expected owned diagnostic response control.");
   var ok=SendBounded(dialog,0x0400,IntPtr.Zero,IntPtr.Zero,2,1000,out var value); // DM_GETDEFID
   if(ok==IntPtr.Zero||value.ToInt64()!=0x534b0002)throw new Exception("Default diagnostic control is not Cancel.");
   if(!PostMessage(dialog,0x0111,(IntPtr)id,button))throw new Exception("Diagnostic click could not be posted.");
 }
 public static string Title(IntPtr h){var b=new StringBuilder(600);GetWindowText(h,b,600);return b.ToString();}
 public static string Cls(IntPtr h){var b=new StringBuilder(100);GetClassName(h,b,100);return b.ToString();}
 public static IntPtr[] Windows(int pid){var a=new List<IntPtr>();EnumWindows((h,p)=>{int i;GetWindowThreadProcessId(h,out i);if(i==pid&&IsWindowVisible(h))a.Add(h);return true;},IntPtr.Zero);return a.ToArray();}
 public static void Resize(IntPtr h,int w,int height){R r,c;GetWindowRect(h,out r);GetClientRect(h,out c);double d=GetDpiForWindow(h)/96d;if(!SetWindowPos(h,IntPtr.Zero,0,0,(int)Math.Round(w*d)+r.Right-r.X-c.Right,(int)Math.Round(height*d)+r.Bottom-r.Y-c.Bottom,0x16))throw new Exception("resize failed");}
}
'@
[void][PilotWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
if($Action -in 'pick','fallback'){Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes}
$end=[datetime]::UtcNow.AddSeconds(12)
do {
  $windows=[PilotWindow]::Windows($OwnerPid)
  $main=$windows | Where-Object {[PilotWindow]::Title($_) -eq 'FolderLens M4.2 Preview 6 · 桌面集成 6'} | Select-Object -First 1
  $target=switch($Action){
    {$_ -in 'pick','dismissPicker'} {$windows | Where-Object {[PilotWindow]::Cls($_) -eq '#32770' -and [PilotWindow]::Title($_) -match '选择'} |Select-Object -First 1;break}
    'native' {$windows |Where-Object {[PilotWindow]::Title($_) -match $Match -and $_ -ne $main}|Select-Object -First 1;break}
    'fallback' {$windows | Where-Object {[PilotWindow]::Title($_) -eq 'FolderLens M4.2 Preview 6 · 桌面集成 6 · 界面恢复'} | Select-Object -First 1;break}
    {$_ -in 'diagnosticsAccept','diagnosticsCancel','riskAccept','riskCancel'} {
      $windows | Where-Object {[PilotWindow]::IsOwnedDiagnostic($_, [IntPtr]$main, $OwnerPid,$Action.StartsWith('risk'))} | Select-Object -First 1
      break
    }
    default {$main}
  }
  if($target){break}
  Start-Sleep -Milliseconds 100
} until([datetime]::UtcNow -ge $end)
if(!$target){$names=$windows|ForEach-Object {"$([PilotWindow]::Cls($_))=$([PilotWindow]::Title($_))"};throw "Expected owned window not found: $Action / $Match; owned visible windows: $names"}
$h=[IntPtr]$target; $title=[PilotWindow]::Title($h)
function AsRect($r){[ordered]@{x=$r.X;y=$r.Y;width=($r.Right-$r.X);height=($r.Bottom-$r.Y)}}
# WM_CLOSE may destroy the HWND before this probe exits; take the read-only snapshot first.
$dpi=[PilotWindow]::GetDpiForWindow($h)
$bounds=AsRect ([PilotWindow]::Bounds($h))
$work=AsRect ([PilotWindow]::WorkArea($h))
$maximized=[PilotWindow]::IsZoomed($h)

switch($Action){
 'size' {[PilotWindow]::Resize($h,$Width,$Height)}
 'maximize' {[void][PilotWindow]::PostMessage($h,0x112,[IntPtr]0xf030,[IntPtr]::Zero)}
 'restore' {[void][PilotWindow]::PostMessage($h,0x112,[IntPtr]0xf120,[IntPtr]::Zero)}
 {$_ -in 'close','native','dismissPicker'} {[void][PilotWindow]::PostMessage($h,0x10,[IntPtr]::Zero,[IntPtr]::Zero)}
 {$_ -in 'diagnosticsAccept','diagnosticsCancel','riskAccept','riskCancel'} {
   if($Match -notmatch '^http://127\.0\.0\.1:[0-9]{1,5}/v1$'){throw 'Diagnostics acceptance may target only a loopback fixture.'}
   [PilotWindow]::RespondToDiagnostic($h,[IntPtr]$main,$OwnerPid,$(if($Action.EndsWith('Accept')){1}else{2}),$Match,$Action.StartsWith('risk'))
 }
 'pick' {
   if(![IO.Directory]::Exists($Fixture)){throw 'No fixture folder.'}
   $el=[Windows.Automation.AutomationElement]::FromHandle($h)
   $pickEnd=[datetime]::UtcNow.AddSeconds(7)
   do {
     $all=$el.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
     $nameHost=$all |Where-Object {$_.Current.AutomationId -eq 'FileNameControlHost'}|Select-Object -First 1
     $edit=if($nameHost){$nameHost.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Edit))}
     if(!$edit){$edit=$all|Where-Object {$_.Current.ControlType -eq [Windows.Automation.ControlType]::Edit -and ($_.Current.AutomationId -in '1001','1152','1148' -or $_.Current.Name -match '^(文件夹|Folder)')}|Select-Object -First 1}
     if(!$edit){Start-Sleep -Milliseconds 200}
   }while(!$edit -and [datetime]::UtcNow -lt $pickEnd)
   # Some Win11 pickers expose only the current folder, not a filename edit. This test has just scanned Fixture.
   if($edit){($edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)).SetValue($Fixture)}
   else {
     $seenFixture=$all | Where-Object {$_.Current.Name -like ('*'+$Fixture+'*')} | Select-Object -First 1
     if(!$seenFixture){throw 'The picker does not expose a filename edit or the exact fixture address. Nothing selected.'}
   }
   $ok=$all |Where-Object {($_.Current.AutomationId -eq '1' -or $_.Current.Name -match '^(选择文件夹|Select Folder|确定)(\(.*\))?$') -and $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button}|Select-Object -First 1
   if($ok){($ok.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)).Invoke()}
   else {
     $b=[PilotWindow]::GetDlgItem($h,1)
     if($b -eq [IntPtr]::Zero -or [PilotWindow]::Cls($b) -ne 'Button'){throw 'Select folder button not found.'}
     [void][PilotWindow]::PostMessage($b,0xF5,[IntPtr]::Zero,[IntPtr]::Zero)
   }
 }
 'fallback' {
   $expected=@{
     'runtime-missing'='缺少 Microsoft Edge WebView2 运行时。'
     'assets-incomplete'='本地界面文件（wwwroot）不完整或无法安全读取。'
     'profile-unwritable'='当前账户无法写入 FolderLens 用户数据目录。'
   }
   if(!$expected.ContainsKey($Match)){throw 'Select an exact expected WebView startup failure.'}
   $el=[Windows.Automation.AutomationElement]::FromHandle($h)
   $expiry=[datetime]::UtcNow.AddSeconds(8)
   $controls=@('打开微软官方 WebView2 下载说明','复制诊断信息','打开数据目录','还原本版本暂存文件…','关闭')
   do {
     $shown=$el.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
     $names=@($shown|ForEach-Object {$_.Current.Name})
     if($controls[-1] -in $names){break}
     Start-Sleep -Milliseconds 120
   }while([datetime]::UtcNow -lt $expiry)
   if($expected[$Match] -notin $names){throw "Wrong WebView recovery reason; expected $Match. Visible names: $names"}
   foreach($name in $controls){
     $button=$shown|Where-Object {$_.Current.Name -eq $name -and $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button}|Select-Object -First 1
     if(!$button){throw "Missing accessible recovery button: $name"}
   }
   if('打开经典界面' -in $names){throw 'Legacy classic launcher unexpectedly present.'}
   # No clipboard change, browser launch or external Shell action in acceptance.
   [void][PilotWindow]::PostMessage($h,0x10,[IntPtr]::Zero,[IntPtr]::Zero)
 }
}
$framework=try{($pr.Modules |Where-Object ModuleName -eq 'coreclr.dll'|Select-Object -First 1).FileName}catch{''}
[pscustomobject]@{visibleWindows=@([PilotWindow]::Windows($OwnerPid)).Count;title=$title;dpi=$dpi;pid=$OwnerPid;coreclr=$framework;bounds=$bounds;work=$work;maximized=$maximized;admin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))}|ConvertTo-Json -Compress
