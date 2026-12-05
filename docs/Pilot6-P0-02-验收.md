# FolderLens Desktop Pilot6 · P0-02 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.1.6` · 产品版本 `4.2.1-preview.6.desktop.6` · 基于 P0-01 `b7cbef0`。

## 行为变化

- AI 优化用单次原生 Chat Completions 请求接收 SSE。经审查且封闭的句段可在请求结束前显示；65 ms 合并预览，用户向上翻阅时不拉回。使用系统减少动态效果时光标不闪烁。服务返回普通 JSON 时直接解析同一响应，不重发 POST；`length` 保留已生成的合法文本并标注。普通连接测试仍是短、非流式请求。
- 取消、离页或配置失效作废当前预览，只有匹配的终态可记入历史。断流、401、重定向分别提示原因，不自动重试。
- 模型回复用 React 白名单节点展示段落、三级标题、列表、引用、粗斜体及行内代码。URL 不可点击；不生成 HTML、图片、iframe 或操作按钮。正常排查工具名称按文本保留并附本地只读提醒；发现凭据、可执行指令或伪造已替用户操作等内容时拒收。截断及本地提醒不回传服务。
- 六项服务商选择只填表或提示模型名，不联网；获取模型列表必须对已保存地址确认一次 GET，不发送对话，失败可手填。仅返回去重、有界 ID。地址未变且只改模型时保留会话及未发送草稿；更换地址或移除配置清空会话，换地址不复用旧 Key。

## 安全边界

RPC 仍为 `v=1`：`optimizer.ask` 新增形状受限的 `progress{text}`，绑定请求 ID、页面代际及取消状态；`ai.config.models({revision})` 只接受当前已保存修订，返回最多 100 个模型 ID。WebView2 沙箱、DPAPI、原子落盘、Mutex、Revision、禁自动重定向及本机回环直连逻辑保持。响应总限 256 KiB，答复总限 32 KiB；已保存 Key 检测跨事件，敏感尾段不先发送。对话仅驻内存；不读取本机设备以供模型、接入 Shell 或执行清理。P0-01 数据目录仍受文件操作保护。本版使用 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P0-02`，不迁移 P0-01 数据。

SSE 和模型列表兼容实现参考 [WHATWG SSE 事件流](https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation)、[Chat Completions](https://developers.openai.com/api/reference/resources/chat) 与 [Models list](https://developers.openai.com/api/reference/resources/models/methods/list)。本应用不会自动重连或跟随重定向。

## 实跑结果

| 版本 | 默认包文件数 | 解压字节 | ZIP 字节 |
|---|---:|---:|---:|
| Pilot6 P0-01 | 248 | 117,461,352 | 50,218,979 |
| Pilot6 P0-02 | 248 | 117,498,184 | 50,236,050 |

默认包仅增加 36,832 解压字节，仍低于 120 MB。P0-01 的四个交付 ZIP 与本轮开始前哈希相同。首次隔离回归发现 Windows 在较深路径下拒绝加载随包的 WinForms；隔离解压改为与日志分开的短目录后，正式 EXE 回归通过。未更改 Windows 系统设置。

| 命令/套件 | 实跑结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过 |
| `npm.cmd --prefix web test` | 20/20 |
| `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\` | 通过；含 Pilot5Provider、有界预览/分级审查等 13 项 Pilot5Optimizer、16 项 AI 协议与浏览器测试、真实双 NTFS 卷及原功能 |
| `./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` | 通过；核对正式 ZIP 目录、内容与哈希 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out` | 通过；解压正式 ZIP 后运行桌面、模块、卸载、AI、文件预览、经典退路及嵌入 Skill 哈希核验 |

[全量门禁](../artifacts/pilot6/p0-02/verified/core) · [正式 ZIP 隔离回归](../artifacts/pilot6/p0-02/verified/isolated-e2e) · [改动文件清单](../artifacts/pilot6/p0-02/verified/changed-files.txt)

回环服务主动暂停在首段与最终事件之间，初次正式 ZIP 验收测得首段写出到预览可见 **95 ms**；这不是远端模型性能指标。同一正式 ZIP 的 [AI 专项补充复验](../artifacts/pilot6/p0-02/verified/ai-final/result.json) **12 项通过**；首段 104 ms，14 次均为本机请求（模型列表 1 次），重定向目标和真实云请求均为 0。配置和助手截图分别使用 900×600 与 1280×800 逻辑像素。

## 改动范围与未测边界

传输：`AiProvider.cs`、`AiProvider.Network.cs`、`AiProvider.Stream.cs`。会话审查：`OptimizerAgent*.cs`。桥接：`DesktopHostForm.Ai.cs`、`DesktopHostForm.Bridge.cs`、`bridge.ts`、`ai-protocol.ts`。界面：AI 两个页面、`OptimizerMarkdown.tsx`、预设与样式。门禁扩展 Provider、Optimizer、AI 浏览器/协议及正式包脚本。另更新版本、发布和旧数据路径保护；未修改嵌入排查 Skill、DPAPI 存储或五个既有工具的业务功能。

未用真实云账号或实际生产 Key，也未验证每家服务商、付费配额、代理或所有兼容网关。非 SSE 网关需对同一个请求直接返回可解析的 JSON；拒绝流式参数的网关不会自动重试。没有在未安装系统 .NET 的另一台机器重测；本机核对了正式 EXE 实际加载随包 CoreCLR。未改系统 DPI；沿用紧凑布局和 1.5 倍 WebView 校验，不代表物理显示缩放或全部键盘/屏幕阅读器组合。
