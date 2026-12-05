# FolderLens Desktop Pilot6 · P0-01 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.0.6` · 产品版本 `4.2.0-preview.6.desktop.6`

## 发布体积

| 包 | 文件数 | 解压字节 | ZIP 字节 |
|---|---:|---:|---:|
| Pilot5 原发布包 | 512 | 203,857,409 | 77,247,093 |
| Pilot6 默认便携包 | 248 | 117,461,352 | 50,218,979 |
| Pilot6 `-FrameworkDependent` | 21 | 2,872,762 | 1,094,057 |
| Pilot6 `-IncludeSamples` | 253 | 138,433,518 | 50,248,071 |

默认包解压减少 **42.38%**、ZIP 减少 **34.99%**。达到 120 MB 硬门槛；没有达到 90 MB 争取目标或 25–35 MB ZIP 预期。表中 1 MB 按 1,000,000 字节计。试用样本只在显式选项下打包；默认 ZIP 逐文件核对哈希，未见 WPF、XML、PDB 或样本文件。发布产物从独立目录生成，没有覆盖 Pilot5。Pilot5 ZIP 的 SHA-256 复核与原交付清单一致。

本机测到默认包四次独立 EXE 进程从拉起到页面就绪为 **2.974 / 1.459 / 7.386 / 7.863 秒**，包含测试探针开销；未测 Pilot5 同条件耗时，不据此声称提速。实测默认包从解压目录加载自己的 CoreCLR；极简包从系统运行时加载。

## 行为与安全边界

- 右上角**外观**可选系统、浅色、深色；系统模式即时响应系统主题变化。显式模式重启后保留。可用工作区内的位置、尺寸和最大化状态可重启恢复；离屏位置回到当前工作区中央，不套用无效记录的最大化值。
- EXE 的 Windows 图标资源中实查包含 16/24/32/48/64/256px；现代宿主和经典窗口使用同一嵌入图标。
- WebView2 的本地源、导航、权限和资源限制保持不变。RPC 仍是 v1；新操作 `desktop.prefs.get/set` 只接受空对象或一个合法主题枚举，走相同的载荷、并发和页面代际校验。窗口几何不对网页暴露。配置使用固定文件名、句柄相对打开与原子落盘；目录联接和硬链接反例未改变目标内容。
- 文件安全与 AI 业务边界不变。Pilot5 和 Pilot6 的恢复数据目录都继续受文件操作保护；不迁移旧暂存或 AI Key。原型入口和 Motion 已移除，仍使用的 LiquidGlass 保留，确认框迁到正式桌面目录。

## 实跑门禁

| 命令/套件 | 结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过 |
| `npm.cmd --prefix web test` | 20/20 |
| `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\` | 通过：Pilot3–5 门禁和 Pilot6 偏好验收；包括真实 C:/H: 双 NTFS 卷与 Windows 签名样本 |
| `./tools/Publish-DesktopPilot.ps1` 及两个发布开关 | 三种布局均通过内容和 ZIP 核验 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out` | production 20 步；modules 5 步；uninstall 6 步；AI 7 步；文件操作预览 4 步；经典退路、四份正式 Skill 资源哈希均通过 |

全量门禁保留 Pilot3–5 原生与正式桌面回归。已迁移的 UI 断言覆盖卸载确认撤回、同名记录隔离、过期回执、重复提交防护和暂存跨页保留，不再运行删除的演示入口。第一次跨卷门禁选在源码目录内，按设计被产品拒绝；复验用 H: 盘独立 GUID 样本，不修改保护规则。

## 改动文件

- 发布与归档：`tools/Publish-DesktopPilot.ps1`、`Compress-PilotSource.ps1`、`PilotArchive.Common.ps1`、`Test-PilotArchive.ps1`、`Pilot6-source-files.txt`。
- 桌面宿主：`src/FolderLens/DesktopHostForm*.cs` 的宿主与 RPC 文件、`DesktopUiPreferences.cs`、`DesktopWindowPlacement.cs`、`FolderLensIcon.cs`、`Assets/FolderLens.*`、`MainForm.cs`、`RecoveryNative.cs`、`PreviewStorage.cs`、`BrowserFileOperations.Guard.cs`、项目和版本清单。
- 前端：`web/src/DesktopApp.tsx`、`web/src/desktop/{theme,bridge,ConfirmDialog}` 和确认框引用、样式扫描范围、npm 依赖及 Vite/TS 配置。删除旧原型入口、样本数据、页面、演示和回归项目。
- 回归与交接：新增 Pilot6 核心、包内容、ZIP 隔离入口与原生偏好测试；更新旧门禁和正式浏览器/样本驱动；更新 README、续做进度、前端交接文档和 Pilot6 试用说明。

[完整文件清单](../artifacts/pilot6/verified/changed-files.txt) · [全量原生及 Web 日志](../artifacts/pilot6/verified/core-final) · [正式 ZIP 隔离回归](../artifacts/pilot6/verified/isolated-e2e) · [默认包核验](../artifacts/pilot6/verified/default-inventory.json)

## 未测边界

- 本机的 WebView2 和 .NET Desktop Runtime 已安装。默认包是在将 .NET 环境根置为不存在的路径、并核查实际 CoreCLR 路径的条件下验证；没有卸载宿主 .NET 或使用无 .NET 的另一台机器。官方 NuGet 运行时包端点连接失败，未验证可选的 SDK 自包含分支；正式默认包采用已验证的 app-local 方式。
- 原生窗口在本机实跑正常/最大化重启及注入离屏坐标，另用原生单测模拟副屏消失；未物理拔屏。确认按钮在 900×600 原生客户区及 1.5 倍 WebView 缩放下通过测试，未把系统显示缩放改为 150%。
- 只使用隔离样本、模拟卸载/启动记录和回环 AI 服务。未使用真实云账户、卸载真实软件或修改真实启动项；附加文件操作测试未实际提交 Windows 回收站删除。
