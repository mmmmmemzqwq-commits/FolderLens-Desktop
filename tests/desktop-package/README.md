# 正式 EXE 的普通用户检查

Windows 11 x64 普通用户桌面，PowerShell 7。在工程根目录准备发布后的 Pilot5 目录；不要传旧版本包。以下示例直接使用本次发布的实际路径（重复构建可能带后缀）：

```powershell
$out = (& ./tools/Publish-DesktopPilot.ps1 | Select-Object -Last 1)
$env:PILOT_PWSH = (Get-Command pwsh).Source
$exe = Join-Path $out 'FolderLens.exe'
node tests/desktop-package/run.mjs "$exe" "artifacts/pilot5/我的打包复验"
./tests/Invoke-DesktopFallback.ps1 -Exe $exe -OutputFile ./artifacts/pilot5/我的退路复验.json
```

只对新启动、PID 和路径都相符的测试进程操作窗口；仅该进程使用随机本机调试端口。正式产品不开调试端口。两次启动使用同一个隔离的 GUID 缓存，新建磁盘样本及配置在结束后清理。

磁盘：原生选择框、取消后不扫、文件与文件夹排行、应用内定位且保留完整目录、真实回收确认后分别用取消与 Esc 撤销并核对样本字节未变、保存与跨重启对比、无效路径和取消遍历。测试临时文件页不自动扫描并保留磁盘页状态；实际只读加载开机启动、网络占用，确认只有一个可见应用窗口，离页停止网络采样。不会改真实启动项、扫描用户 Temp、读写剪贴板或真正回收文件。无 WebView2 测试只让测试进程找空的运行时目录，不更改系统 WebView2。

[三页的隔离写入样本](../modules-package/README.md) · [卸载样本](../uninstall-package/README.md)
