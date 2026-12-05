# FolderLens Desktop Pilot6 · P2-01 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.6.6` · 基于 P1-04 `3584fd3`。

## 使用变化

- AI 诊断摘要默认全不勾选。不附带时，问题请求沿用原有格式与上下文，不读取工具快照。磁盘、开机启动、软件列表、网络占用，仅用当前窗口之前取得的有限元数据；没有结果的来源不可选。系统概况只在用户选择后点击预览时读取 Windows 版本、逻辑处理器、内存、固定盘剩余比例。
- 勾选后先「预览将发送的脱敏摘要」，按纯文本逐字展示。点「使用此摘要」只确认本地内容，另点「发送」才联网。附件不随下一轮自动发送；只有实际携带的回合呈现模块标签。
- 现有本地勒索、存储、账户保护与疑似凭据拦截优先，不解析附件许可，不向服务商发送。建议仍只读；跳到工具页需用户手动点击，不触发扫描、清理、卸载或系统修改。

## 脱敏与协议边界

仅保留受限字段：磁盘当前扫描根、容量和最多 10 个子项与 5 个精确增长项；启动状态计数及最多 20 个开启项；软件登记计数及最多 15 个可核实大小；网络整机及最多 10 个进程的已观测速率或连接数。不附带命令行、卸载命令、PID、远端地址、端口或 URL；不读取文件内容。未知值不填零。

`DiagnosticContextBuilder` 掩盖路径及字段中的本机用户和计算机名，遮盖其他用户目录名与 UNC 服务器／共享名。二次检测发现疑似凭据、敏感路径或端点就整字段替换为 `[已脱敏]`。总预算 8,192 UTF-8 字节，超限只省略完整条目。自动筛查不是完备的秘密检测，最终发送内容可在本机核对。

`v=1` 增加 `optimizer.context.status`、`optimizer.context.preview` 和 `optimizer.context.discard`。预览不联网、不再次解密 API 配置，只核对已有公开的配置版本。发送前宿主重新核对实际配置、当前页代际、严格模块白名单和短时一次性 `contextHash`；拒绝任意附件正文。发送会复用原预览字符串，不重新读取或拼装诊断值。附带回合的问答均不进入后续共享历史，避免模型复述导致再次上传。WebView2、DPAPI、重定向与只读边界未放宽。

独立数据目录为 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P2-01`，仍保护历史数据目录；不导入旧版 Key、暂存或对话。

## 实测指标

| 项目 | P1-04 | P2-01 |
| --- | ---: | ---: |
| 运行包文件数 | 248 | 248 |
| 运行包 ZIP（字节） | 50,354,000 | 50,382,951 |
| 运行包解压（字节） | 117,819,979 | 117,895,681 |

ZIP 增加 28,951 字节（约 0.057%）；解压仍小于 120 MB。16 份历史 ZIP 的大小及 SHA-256 均未变化。

正式 EXE 连本机孤立服务时，磁盘摘要夹具产生 **354 UTF-8 字节**；实际请求中的摘要与预览逐字一致，包含预期的大项名称和精确字节，不含真实 Windows 用户名、计算机名或夹具秘密字段。预览、带附件的疑似凭据与存储危急拦截均为 **0 HTTP 请求**。取消勾选的下一轮只发送本轮问题和原有系统提示，没有重带摘要。

## 全量门禁

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：通过，Web 单测 **23/23**。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过，含 Pilot5 原回归、摘要组装与脱敏、四类快照原生测试、单次许可、旧配置／视图拒绝及原网络回归。Pilot5 UI 与协议 **19/19**。
- `dotnet run --no-build --project tests/DiagnosticContextAcceptance -c Release -- --native-smoke`：系统标量只读检查通过，不输出机器、用户或采样原值。

## 正式包隔离回归

`./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` 及 `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out` 均通过。运行 ZIP 逐文件核验后隔离解压；正式 EXE 主流程 **21 步**、模块 **8 步**、卸载 **9 步**、AI **13 步**，以及文件预览、经典退路和 Skill 检查均通过。AI 服务只监听临时的本机回环端口；无真实云服务请求。

源码包经 `./tools/Compress-PilotSource.ps1` 打包，由 `./tools/Test-PilotArchive.ps1 -Kind Source -ReferenceDirectory .` 验证文件集与哈希。

[核心门禁](../artifacts/pilot6/p2-01/final/core-summary.txt) · [隔离回归](../artifacts/pilot6/p2-01/final/isolated-summary.txt) · [AI 实测](../artifacts/pilot6/p2-01/final/isolated-e2e/ai-package/result.json) · [历史包哈希](../artifacts/pilot6/p2-01/final/previous-release-integrity.json) · [完整改动清单](../artifacts/pilot6/p2-01/final/changed-files.txt)

## 改动范围与未测边界

原生：`Diagnostic*.cs`、`DesktopHostForm.Diagnostics.cs`、AI 调度及四个工具会话；Web：AI 页面、协议、预览状态和样式。新增定向夹具、正式包 E2E、独立版本和接手资料。

磁盘附件完成真实发布 EXE 到回环服务的逐字对照；其余附件由原生夹具和系统只读检查覆盖，未分别对真实设备做在线发送。没有使用生产密钥、账户或云端模型。未测其他 Windows 构建、企业策略及实际的系统 150% DPI。
