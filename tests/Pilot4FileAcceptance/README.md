# 磁盘文件操作验收

```powershell
dotnet run --project tests/Pilot4FileAcceptance -c Release -p:NuGetAudit=false
# 可选：显式选择与系统临时目录不在同一卷的本机 NTFS 根目录或测试父目录。
dotnet run --project tests/Pilot4FileAcceptance -c Release -p:NuGetAudit=false -- 'H:\'
```

每卷仅在自建的 GUID 专用临时目录中创建、复制、移动、替换和清理测试文件。跨卷用例只确认提示、取消与同名冲突，不会到达源端回收。系统剪贴板、Explorer 和 Windows 回收站不会被此套件操作：通过构造器注入的受控边界记录请求、模拟剪贴板变化与回收站拒绝。文件复制、同卷移动、跨卷冲突、文件系统身份检查、重新扫描和基准比较则在真实 NTFS 上执行。
