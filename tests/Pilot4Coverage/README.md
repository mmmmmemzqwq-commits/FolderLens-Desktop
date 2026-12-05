# Pilot4 非磁盘增补验收

在 Pilot4 根目录执行（Windows x64、.NET 10、Microsoft Edge）：

```powershell
dotnet build tests/Pilot4Coverage/Pilot4Coverage.csproj -c Release --source vendor/feed -p:NuGetAudit=false
& .\tests\Pilot4Coverage\bin\Release\net10.0-windows\FolderLens.Pilot3StartupAcceptance.exe --signed-sample "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"

npm.cmd --prefix web ci --no-audit --no-fund
npm.cmd --prefix web run build:desktop
node --test tests/Pilot4Coverage/browser.test.mjs
```

`--signed-sample` 可指定本机固定磁盘上的已签名小型 EXE（有一致的内嵌产品名和公司名、签名链可由本机根离线验证）。测试仅复制此文件，不运行、不修改源文件。省略参数只运行类型和线协议样本。浏览器默认读取 `web/dist-desktop`，可用 `FOLDERLENS_DIST` 指向发布包的 `wwwroot`。通过 `-p:ReferenceDistribution=<解压目录>` 构建可直接引用发布 DLL（无需重新构建产品）。测试项目复用原签名测试友元程序集名，避免扩大发行版内部访问名单。

| 验收项 | 验证层 | 不包含 |
|---|---|---|
| 已核实、推测、未核实；内嵌版本自报、文件名、签名不匹配、静态快捷方式、宿主（包括改名后）不误判 | 合成证据、真实 catalog 判级及会话 JSON；渲染测试独立使用桥接样本 | 合成签名数据不是 Windows 信任结果 |
| 正常签名的 Edge 副本可读出归属，自己构建的未签名副本不能获此标签；副本清理 | Windows 原生 WinVerifyTrust，固定本地文件、同一只读句柄 | 不改注册表、不安装证书、不执行样本、不做签名在线吊销检查 |
| 1280×800 侧栏和 900×600 顶栏；600×400 等效 150% 布局、可滚正文、取消为首个焦点、Tab 循环、Esc 返回触发按钮、不提交、没有布局模拟按钮 | 发布前端产物 + 浏览器桥接样本 | 不等同于 Windows 150% 系统 DPI 或运行包设置；无 WebView2 原生窗口证据 |
| 整机 60 秒图分别实线/虚线、各自独立断点、真正的零≠未知；TCP 连接数不是速率且没有进程速率折线；三个复制选择和程序目录门控 | 发布前端产物 + 桥接样本；既有 Pilot3NetworkAcceptance 在 C# 会话层校验三个字段的实际合成文本并重核目录 | 不读取或改写 Windows 剪贴板，不实际启动资源管理器 |
| Windows 启动设置、应用列表备用入口；不调用修改/卸载；列表错误与选中项提示隔离 | 发布前端产物 + 桥接样本；既有 Pilot3StartupAcceptance 验证固定设置 URI 及独立读回 | 不打开实际设置、不调用厂商卸载、不弹 UAC |
