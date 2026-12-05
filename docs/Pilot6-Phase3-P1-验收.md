# Pilot 6 · Phase 3（P1）验收

基于 Phase 2 提交 `d994ead`。版本仍为 `4.2.7-preview.6.desktop.6`，不进入 Phase 4，不改 P2-02 数据根，不覆盖之前的发布包。

## 行为和边界

| 改动 | 行为 | 安全约束 |
|---|---|---|
| 安装方式与网络 | 保留仅当前用户安装为默认；需要尝试查看各软件实时网速时，推荐为所有用户安装。仅在宿主确认安装位置未通过核验时，显示 TCP 回退说明 | 无自动提权、重试或对外跳转；不把授权取消、采集失败等归因于安装位置。无样本速率仍是「未知」 |
| Chromium 临时文件 | Chrome／Edge 各从固定的本机 `User Data` 下找 `Default` 和 `Profile <ASCII 数字>`；先选 Default，每个浏览器最多检查 1,024 个直接条目、统计 32 个配置。运行中提示完全退出，Edge 补充「启动增强」 | 不读浏览器配置、凭据或历史。仅扫描 `Cache\Cache_Data`、`Code Cache`、`GPUCache`；保持敏感名称、链接及离线文件排除。达到上限标记不完整。运行中或状态未知只统计 |
| 磁盘快捷路径 | 固定盘符、可核验的下载／桌面／文档。点击只预填并聚焦路径，手动扫描 | 仅返回当前 Windows 用户配置文件下的普通本地路径，不遍历目录内容。不访问 UNC 转移目标、链接或 OneDrive；显示以宿主结果为准 |
| 设置中心 | 常规与显示、AI 助手配置、软件更新与关于。顶栏与设置外观同步；版本与数据目录在页内可见 | 不回填 API Key、不自动发更新请求、不预取诊断。数据目录只显示符号路径；显式点击只打开身份复核后的固定目录，不创建、不接受路径或 URI |

WebView2 沙箱和 RPC v1 信封不变。只在磁盘视图允许 `disk.info({})`；新增 `fixedRoots` 和 `knownFolders`，前端仍接受旧三字段。只在设置视图允许 `settings.about.get({})` 和 `settings.about.openDataDirectory({})`，拒绝附加字段。离页作废并取消相应等待。既有 `network.enableRates` 回复可选添加 `reason: "untrustedLocation"`，不新增提权入口。

新增 Chromium 暂存记录使用 v3，带配置目录的卷与文件身份；旧 v2 Default 记录仍按原路径和身份规则读取和还原。不迁移旧暂存；新增 v3 记录应由本阶段或支持此格式的后续版本还原。暂存可还原、不释放空间；L2 只统计及引导系统工具。同名跳过、确认令牌、文件净变化口径、AI 加密和手动授权均未变。

## 测试更新

- 设置页顶级标题及 `main` 名称从「API 配置」改为「设置」，焦点断言仍要求顶级标题获焦；原表单和更新的测试 ID 保留。新增测试覆盖仅在点击后更新／打开目录，旧页未决响应不能启用新页按钮，桥接拒绝绝对路径、路径参数、超出范围和附加字段。原生夹具检查目录不存在时不会创建、取消无动作、目标固定且已固定句柄、重解析点被拒绝。
- Chrome／Edge 扫描测试新增多配置、32/1,024 条上限、大小写／不合规名称、敏感数据、硬链接／重解析点／离线内容、运行及未知只统计，以及保留缓存身份却置换上层配置后拒绝暂存／还原。旧 v2 还原有单独回归。正式包中，浏览器运行夹具继续核对精确字节、没有暂存且原文件不变。
- 磁盘测试新增不合法盘符、非标准目录、OneDrive／UNC／链接拒绝，旧三字段兼容、主页拒绝取个人快捷路径，以及按钮只预填、不发送扫描操作；现有显式扫描入口仍走原核验。
- 安装器静态约束增加模式文案检查，不删原安装权限、写入与保护规则。网络测试区分取消、真实安装位置拒绝以及可取得速率的状态。

## 实测

Windows x64，2026-12-02（北京时间）。证据目录：`artifacts/pilot6/phase3-p1/`。

| 命令 | 结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过；Vite 提示现有主 JS 体积超过 500 kB |
| `npm.cmd --prefix web test` | 36/36 |
| `npm.cmd --prefix web run test:desktop:browser` | 20/20 |
| `./tests/Invoke-Pilot6Core.ps1 -EvidenceDirectory "$e/core-final" -CrossVolumeTestParent 'H:\'` | 通过，393.76 秒；含 Pilot 3–5 历史门禁、实际双 NTFS 卷和 Pilot 6 原生／浏览器回归 |
| `./tools/Publish-DesktopPilot.ps1` | 成功，13.37 秒；独立名后缀 `20261202-153428-e3e07dfc1b` |
| `./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` | 通过 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out -EvidenceDirectory "$e/isolated-final"` | 通过，141.47 秒；正式 ZIP 中 248 文件逐一验 SHA-256，隔离解压后跑真实 WebView2、各工具、AI、卸载、文件预览、原生启动回退及内置 Skill |
| `./tools/Build-Installer.ps1 -PayloadDirectory $out -PortableArchive "$out.zip" -IsccPath $iscc -SignMode None` | 通过，27.83 秒；使用已验证的 Inno Setup 编译器，产物未签名 |
| `./tests/Invoke-InstallerFixture.ps1 -IsccPath $iscc -PayloadDirectory $out -EvidencePath "$e/installer-fixture.json"` | 隔离安装／卸载通过，25.14 秒；248 项载荷逐字节一致，当前及旧版数据哨兵无变化，无真实 ARP、快捷方式或提权 |
| `node tests/UpdateCheckAcceptance/webview.e2e.mjs $extracted` | 通过，9.47 秒；使用已发布 DLL 与 Web 载荷、浏览器和私有回环 TLS。覆盖手动更新、文本说明、固定发布页交接及离页取消 |

便携 ZIP：**50,311,422 字节**，较 Phase 2 的 50,302,489 增加 **8,933 字节**（约 0.018%）。解包 **117,718,943 字节／248 文件**，增加 **23,742 字节**。生产 JS 从 507,237 增至 515,160 字节，CSS 从 55,384 增至 55,622 字节；未新增运行时依赖。安装 EXE **37,339,271 字节**。此前 28 个 ZIP 复核大小和 SHA-256 均不变。

真实正式包验证了标准用户、1280×800 与 900×600；紧凑弹窗还由浏览器缩小有效视口验证。未更改系统 DPI 设定；未实机安装到 Program Files、确认真实管理员 UAC、采集真实辅助进程 ETW 或启用官方更新源。设置的数据目录实际交接到已核验文件夹由可控原生接收器覆盖，隔离回归不打开用户日常资源管理器。未用真实云账号或发布者签名。
