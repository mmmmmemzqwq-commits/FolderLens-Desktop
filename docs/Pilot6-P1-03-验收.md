# FolderLens Desktop Pilot6 · P1-03 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.4.6` · 基于 P1-02 `b7e2115`。

## 行为变化

- **开机启动**：新增计划任务（开机／登录）、MSIX 启动声明和自动／延迟启动服务。显示来源、触发条件、可核实的程序路径与发布者，支持搜索和按来源／状态筛选。现代项只读；对第三方包，无法核实的 Windows 有效状态显示「未知」，清单默认值不代替实际状态。
- **经典 Run**：只在原入口可核实、固定的批准键已存在且可读写、已检查的策略未阻止、同名批准值确实缺失时，才允许确认后首次禁用。写入前复核入口和批准值，写入后用原句柄与新读句柄验证，再以系统读回结果更新页面。不创建注册表键、不提权、不自动重试。沿用原有已识别的 12 字节格式；它不是公开稳定的 Windows API。
- **软件卸载**：加入本用户可见 MSIX 清单，排除框架、资源和已知受保护的系统包。MSIX 只交给 Windows 应用设置，不发起卸载。Win32 增加登记版本与安装日期，可按名称、精确登记字节或日期排序；未知值在升降序都排在最后。图标仅接受经句柄核验的小型本地 PNG／ICO 的 PNG 图层，其他资源回退默认图标。
- **残留目录**：不把「已启动卸载程序」说成「安装记录已移除」。只有核对确认原登记移除、原安装目录仍可安全读取时，才显示残留入口。点击后再次核验目录身份，仅把路径填入磁盘占用页，不自动扫描、删除或计算释放空间。

## 协议与安全边界

`v=1` 保持；`startup.list` 和 `apps.list` 加入可选展示字段。`startup.settings` 仍只接受当前所选的行 ID，目的地由宿主选择固定的 Windows 启动设置、任务计划程序或服务控制台，不接收 URI、程序路径或命令。启动项操作继续使用单次确认和原生回读。

`apps.check` 只有确认移除且验证目录后才可返回 `canInspectLocation`；`apps.location({id})` 绑定该结果与当前视图，按句柄重新核对本机固定卷、父级路径、`VolumeSerial + FileId`，拒绝链接、离线文件夹、网络路径、目录替换和旧视图。`apps.settings` 沿用固定设置 URI。WebView2 沙箱、大小／并发限制、DPAPI 与 AI 只读能力未放宽。

原生读取基于 [任务计划程序接口](https://learn.microsoft.com/windows/win32/taskschd/task-scheduler-interfaces)、[服务查询接口](https://learn.microsoft.com/windows/win32/services/service-functions) 和 [当前用户包清单](https://learn.microsoft.com/uwp/api/windows.management.deployment.packagemanager.findpackagesforuser)。[StartupTask 文档](https://learn.microsoft.com/uwp/api/windows.applicationmodel.startuptask.getforcurrentpackageasync) 所示的状态查询面向当前包，不用它推断其他软件的状态；交接走固定 [Windows 设置 URI](https://learn.microsoft.com/windows/apps/develop/launch/launch-settings)。

本轮使用独立 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P1-03`；P1-02 暂存目录继续受保护，旧暂存由其对应版打开。

## 实测指标

| 项目 | P1-02 | P1-03 |
| --- | ---: | ---: |
| 运行包文件数 | 248 | 248 |
| 运行包 ZIP（字节） | 50,295,049 | 50,326,403 |
| 运行包解压（字节） | 117,660,663 | 117,745,513 |

ZIP 增加 31,354 字节（0.062%）；解压仍低于 120 MB。11 份已有 ZIP 的大小与 SHA-256 逐一保持不变。单独运行当前用户 WinRT 只读验证读到 41 个可见包，无清单读取提示；启动声明读取到 0 条并返回 1 条汇总提示，不能据此断言本机没有 MSIX 自启。

## 全量门禁

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：通过，Web 单测 21/21。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过。覆盖原 Pilot3 启动、卸载会话与后端、新增 MSIX／现代启动项目，验证首次禁用的写前双查、写后回读、策略或入口变化拒绝、残留目录替换及离页作废。启动浏览器测试 3/3。
- `dotnet run --no-build --project tests/ModernAppsAcceptance -c Release -- --native-smoke`：通过；只调用当前用户读取接口，不打印包身份。

## 正式包隔离回归

`./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` 和 `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out` 通过。ZIP 逐文件与发布目录一致后，在独立目录解压运行。正式 EXE 主流程 21 步；模块 7 步、卸载 9 步及 AI、文件预览、经典退路和嵌入 Skill 均通过。隔离夹具确认：

- 三类现代启动行无开关或确认令牌，筛选不重读，旧选择不能打开管理工具。
- MSIX 没有可执行卸载按钮，点击只发出固定设置请求；真实 Windows 没有被要求卸载。
- 大小相差 1 字节的登记值仍正确排序；原位残留跳转只填字段，未发出 `disk.scan`。

源码包使用 `./tools/Compress-PilotSource.ps1` 打包，`./tools/Test-PilotArchive.ps1 -Kind Source -ReferenceDirectory .` 校对文件清单和哈希。

[核心门禁](../artifacts/pilot6/p1-03/verified/core-summary.txt) · [隔离回归](../artifacts/pilot6/p1-03/verified/isolated-summary.txt) · [启动快照](../artifacts/pilot6/p1-03/verified/isolated-e2e/modules-e2e/result.json) · [卸载回归](../artifacts/pilot6/p1-03/verified/isolated-e2e/uninstall-e2e/result.json) · [历史包哈希](../artifacts/pilot6/p1-03/verified/previous-release-integrity.json) · [完整改动清单](../artifacts/pilot6/p1-03/verified/changed-files.txt)

## 改动范围与未测边界

原生：`StartupCatalog*.cs`、`StartupSwitches.cs`、`DesktopStartupSession.cs`、`InstalledAppsCatalog.cs`、`ModernAppCatalog*.cs`、本地图标与卸载会话。桌面：启动／卸载页、协议、排序及磁盘输入预填。另有独立夹具、版本及发布变更。

未写入真实启动注册表、计划任务或服务，未卸载真实应用、提权或启动系统控制台。真实服务与任务检查仅为本机读测；MSIX 声明解析和官方交接用夹具验证。未在其他 Windows 构建或企业策略环境验证，也未切换系统至实际 150% DPI。
