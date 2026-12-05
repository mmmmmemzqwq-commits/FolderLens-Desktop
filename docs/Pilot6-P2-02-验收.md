# FolderLens Desktop Pilot6 · P2-02 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.7.6` · 基于 P2-01 `b52627b`。

## 行为与安全边界

- **启动恢复**：原生 `WebView2RecoveryForm` 区分 Runtime 缺失、本地界面文件不完整和用户目录不可写；其余引擎启动失败另行报告。可复制不含本机路径、账户或密钥的诊断，选择打开数据目录或微软帮助。保留本版本的原位还原入口，不扫描、不暂存、不清空、不覆盖同名文件。历史暂存仍用对应旧包还原。
- **分发**：默认当前用户安装到 `%LOCALAPPDATA%\Programs\FolderLens`；可选所有用户的 Program Files 安装。开始菜单快捷方式默认创建，桌面快捷方式可选。卸载默认保留配置和暂存，也可选择查看数据目录；安装器不会替用户删除数据。数据目录独立为 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P2-02`。
- **更新**：`v=1` 增加设置页专用的 `settings.update.check({})` 与 `settings.update.openReleasePage({})`。不自动发请求；宿主手动请求固定构建地址，HTTPS、无重定向、无 Cookie 或默认凭据，正文至多 32 KiB。清单只含 `version` 和纯文本 `notes`。官方发布页目的地同样固定，只在当前页面确认有新版后另点打开；不会下载、安装或执行。默认发布未配置更新源。
- WebView2 外部导航、资源、Host Objects、DevTools、上下文菜单限制保持。既有 RPC 限额、页面代际、文件句柄与身份复核、AI DPAPI 和只读边界没有放宽。

## 体积实测

| 项目 | P2-01 | P2-02 | 变化 |
| --- | ---: | ---: | ---: |
| 产品 C# 源码（物理行） | 29,325 | 22,962 | −6,363（−21.70%） |
| 正式 `FolderLens.dll`（字节） | 1,559,552 | 1,305,088 | −254,464（−16.32%） |
| 便携 ZIP（字节） | 50,382,951 | 50,285,461 | −97,490 |
| 便携包解压（字节） | 117,895,681 | 117,645,536 | −250,145 |
| 便携包文件数 | 248 | 248 | 不变 |
| Inno 安装 EXE（字节） | — | 37,331,391 | 新增 |

移出产品编译 36 个经典 UI 文件；其中经典卸载窗体仅留在原测试项目，原断言仍运行。19 份既有 ZIP 的大小和 SHA-256 均与改动前一致。

## 门禁与隔离回归

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：通过，Web 单测 **23/23**；另跑桌面 Web 浏览器测试 **15/15**。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过，含 Pilot5 历史门禁、原生恢复及同版本还原、已有经典卸载断言、更新 TLS（27 次本机 GET）、安装器载荷校验。更新测试验证版本排序、畸形和超长清单、拒绝跳转、取消以及错误证书拒绝。
- `./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"`：通过，核对完整文件集和每个 ZIP 成员的哈希。
- `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out`：第二次从新目录隔离解压，**七组通过**：主 EXE 22 步、模块 8 步、卸载 9 步、AI 13 步、文件预览 4 步、原生恢复和 Skill。第一次仅主 EXE 在本机调试端口就绪前超时；未改 EXE、DLL 或断言，相同哈希的主流程独立重跑和完整门禁复跑均通过。三种启动失败均由真实 EXE 显示原生恢复；UI Automation 可定位要求的按钮。
- `node tests/UpdateCheckAcceptance/webview.e2e.mjs $expanded`：用发布 DLL 和网页原字节运行带测试注入的 WebView2。打开首页和设置页都没有更新请求；只有手动检查才向固定回环 HTTPS 发送请求，验证了同版、新版、拒绝跳转、离页取消和固定发布页交接。证书仅在测试进程钉住，不改系统信任。
- `./tools/Build-Installer.ps1 -PayloadDirectory $out -PortableArchive "$out.zip" -IsccPath $iscc -SignMode None`：用经校验的 Inno Setup 6.7.4 编译成功，便携 ZIP 与已验收 ZIP 字节完全一致，两种正式产物均计算 SHA-256。初次编译遇到 Inno 旧式路径长度限制，缩短自有暂存路径后成功。
- `./tests/Invoke-InstallerFixture.ps1 -IsccPath $iscc -PayloadDirectory $out`：使用同一安装脚本和全部 248 个正式载荷文件、禁用真实登记与快捷方式的隔离构建。安装后 248 个文件逐一匹配哈希；卸载后均移除，测试配置、本版及旧版暂存未改变。覆盖替代路径、链接祖先、链接根和子树拒绝，以及测试目录清理。
- 源码包使用 `./tools/Compress-PilotSource.ps1` 生成；用 `./tools/Test-PilotArchive.ps1 -Kind Source -Archive $source -ReferenceDirectory .` 独立核验清单及内容。

[核心门禁](../artifacts/pilot6/p2-02/core-summary.txt) · [主流程独立重跑](../artifacts/pilot6/p2-02/production-standalone.txt) · [正式包隔离回归](../artifacts/pilot6/p2-02/isolated-final-summary.txt) · [安装器实测](../artifacts/pilot6/p2-02/installer-fixture-final.json) · [历史包完整性](../artifacts/pilot6/p2-02/previous-release-integrity.json) · [改动清单](../artifacts/pilot6/p2-02/changed-files.txt)

## 改动范围与未测边界

- 原生：桌面宿主、WebView 启动检查、原生恢复、Windows 固定设置入口和只读更新服务；移除重复经典界面，不移除底层服务。
- Web：设置页更新区、参数与结果解析；原有 AI 配置仍在同页。新增原生、协议、Playwright 及正式包验收。
- 分发：Inno 脚本、可选 Authenticode 签名、归档与校验工具、版本隔离和交接文档。本轮 **没有发布者证书**，应用 EXE、DLL 和安装 EXE 验证均为 `NotSigned`；未实跑 PFX、硬件 Token 或 Azure 签名。
- 未访问线上正式更新源、未实际打开外部发布页；不使用测试证书冒充正式信任。未在实际 Windows 用户目录创建系统卸载登记或快捷方式，未执行提权安装；这些路径仅核对了生产脚本、编译结果和隔离载荷。未切换系统到实际 150% DPI。
