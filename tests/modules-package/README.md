# 验收发布包中的临时文件、启动、网络

Windows 普通用户桌面、PowerShell 7。从工程根目录运行：

```powershell
$out = (& ./tools/Publish-DesktopPilot.ps1 | Select-Object -Last 1)
$env:PILOT_PWSH = (Get-Command pwsh).Source
node tests/modules-package/run.mjs "$out" "artifacts/pilot6/我的模块复验"
```

`FolderLens.Pilot3Fixture.exe` 载入 P1-03 发布包的原始 DLL 和 WebView 资源，逐文件核对 SHA-256。全部夹具在 GUID 目录，结束后清理。

- 临时文件：验证 3／7 天阈值、分类勾选不跨组、运行中的合成 Chrome 缓存只读；从嵌套目录暂存后，确认不覆盖同名文件，再以相同 SHA-256 原位还原。永久删除仅处理所选暂存副本，逻辑大小与空间净变化分别核对。
- 系统占用：只读取私有 Windows 目录与合成回收站数字；验证未自动查询、拒绝自带路径或 URI，检查两个缓存目录的文件清单、大小、时间与 SHA-256 不变。「打开 Windows 存储感知」只送到夹具接收端，不启动真实设置。
- 开机启动：两条内存登记。取消不写入；请求写入但读回状态不变时不报成功；随后验证一次真正的内存状态变更。
- 网络占用：合成流量、TCP 连接数与未知速率；复制和打开目录只发送给夹具接收端，暂停或离页停止采样。

`tests/desktop-package/run.mjs` 另外通过正式 EXE 只读加载本机启动列表和网络采样，不写系统开关，也不保留真实进程列表。
