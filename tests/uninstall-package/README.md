# 在 Windows 上复验软件内卸载

前提：普通用户桌面、已安装 WebView2、PowerShell 7、Node、.NET 10 x64 SDK/桌面运行时、Windows 自带 .NET Framework 4 编译器。要证明跨盘，请把**本工程副本放在非系统盘**。从工程根目录执行：

```powershell
npm.cmd --prefix web ci --no-audit --no-fund
$out = (& ./tools/Publish-DesktopPilot.ps1 | Select-Object -Last 1)
$env:PILOT_PWSH = (Get-Command pwsh).Source
node tests/uninstall-package/run.mjs "$out"
./tests/Invoke-Pilot5Core.ps1
```

首次测试只在独立 GUID 目录生成样本。辅助程序加载与 Pilot6 运行包逐字节相同的 FolderLens.dll 和本地网页资源，以内存登记和合成签名与 ACL 替代真实系统资料。只有两个普通权限的参数记录程序会启动。管理员直启、Windows 单项动作和 MSIX 都走惰性接收器，不启动管理员样本，不写系统或安装记录。

成功时在 artifacts/pilot5 下生成结果 JSON、按钮截图和测试日志；临时 GUID 样本及对应的 WebView 用户目录会清理。不会弹真实 UAC，也不卸载已安装软件；不要拿真实软件做这项自动验收。要验正式 EXE 的启动、磁盘和经典退路，见同级 desktop-package/README.md。
