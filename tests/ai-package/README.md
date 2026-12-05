# 从正式 EXE 复验 API 与优化助手

在 Windows 11 x64 普通用户桌面、已有 WebView2 与 PowerShell 7 的环境，安装源码锁定的 web 开发依赖后运行：

```powershell
$out = (& ./tools/Publish-DesktopPilot.ps1 -NoArchive | Select-Object -Last 1)
$env:PILOT_PWSH=(Get-Command pwsh).Source
node tests/ai-package/run.mjs "$out" ./artifacts/pilot6/p0-02/my-ai-run
```

证据目录须是尚不存在的新目录。只启动本次构建的 FolderLens.exe 和本机两个随机回环端口，使用一次性配置目录、假 Key、合成问题和固定回答；无真实账户、远程 API 或个人数据。证据只含通过的步骤、散列、请求数与使用假数据的截图，不保存密钥或请求正文。

覆盖本地紧急分流；保存和取消测试零发送；真实 HTTP 路径、凭据、按需知识与多轮历史；只在用户点开时跳到现有工具；凭据拦截；取消及迟到应答；重启后重读配置但不留历史；401、重定向与移除配置。固定回复只证明通路和交互，不评价某家真实模型的回答质量。

P0-02 回归还覆盖：逐段 SSE 预览、JSON 截断、流中取消、断流、跨块 Key、模型列表与同地址换模型。模型列表请求无正文；真实云账户不参与。
