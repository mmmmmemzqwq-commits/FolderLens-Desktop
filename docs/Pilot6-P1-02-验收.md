# FolderLens Desktop Pilot6 · P1-02 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.3.6` · 基于 P1-01 `402ee13`。

## 行为变化

- **L1**：手动扫描。用户 Temp 最多下钻 8 层，按 `.tmp/.temp/.bak/.log/.dmp` 及 1／3／7 天筛选，默认 7 天。CrashDumps 仅直属至少 7 天的 `.dmp`。缩略图排除占用项、只读。Edge／Chrome 限默认配置的固定磁盘缓存目录，Firefox 限标准本地默认配置的 `cache2\entries`，不读取 Cookie、密码、历史和扩展目录。浏览器运行或状态未知时只统计，不能勾选。
- **暂存与还原**：扫描、聚焦与展开分类不等于勾选。分类全选只包含本组可暂存项。暂存「可还原，不会释放空间」；原位还原不覆盖同名文件，仅在固定来源身份可核验时重建缺失子目录。永久删除默认聚焦「取消」，回执分开显示逐项处理统计和可用空间实测净变化。
- **L2**：手动获取本地固定磁盘回收站、默认传递优化缓存、Windows 更新下载缓存的逻辑大小估算。缺权限时不提权，「未知」不填零，部分统计显示「至少」。FolderLens 不清理这三类数据；用户可另行打开 Windows 存储感知。

## 协议与安全边界

`v=1` 原桥接保留：`temp.scan` 仅增加可选 `ageDays: 1 | 3 | 7`，回复包含分类和精确字节字符串。`temp.system.stats` 与 `temp.system.settings` 只接受空参数。L2 不发放文件 ID，无任意路径、URI、命令、提升权限或删除接口。系统统计只针对固定目录元数据和只读 [SHQueryRecycleBinW](https://learn.microsoft.com/windows/win32/api/shellapi/nf-shellapi-shqueryrecyclebinw)。传递优化只核验 [默认缓存位置](https://learn.microsoft.com/windows/deployment/do/delivery-optimization-workflow)，不跟随策略重定位；设置使用固定 [Windows 设置 URI](https://learn.microsoft.com/windows/uwp/launch-resume/launch-settings-app)。请求大小、并发、来源及 `viewEpoch` 规则未放宽；跨页不继续提交尚未开始的文件重命名或删除。WebView2 沙箱、DPAPI 和 AI 只读边界未修改。

L1 单分类最多检查 32,000 个条目、发布最多 700 个可暂存行；L2 单个缓存最多 12,000 条元数据。暂存仍要求同卷，原生逐段句柄相对打开、拒绝重解析点及离线文件、重校验 `VolumeSerial + FileId` 和文件元数据，浏览器可暂存在提交前再次检查进程。恢复记录保存规则、相对目录、原始名称与文件/目录身份；只操作经过核验的暂存副本。重启后若无法证明一个已重建的父目录身份，保留副本，不写入不明目录。

P1-02 使用独立 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P1-02`。历史版本的暂存数据由其对应旧版打开，不自动迁移；P1-01 数据目录继续受文件操作保护。

## 实测指标

| 项目 | P1-01 | P1-02 |
| --- | ---: | ---: |
| 默认运行包文件数 | 248 | 248 |
| 默认运行包 ZIP（字节） | 50,269,314 | 50,295,049 |
| 默认运行包解压（字节） | 117,588,548 | 117,660,663 |

运行包 ZIP 增加 25,735 字节（约 0.051%）；解压后仍小于 120 MB。8 份历史 ZIP 的大小和 SHA-256 均未变化。

正式包模块夹具将 923 字节的嵌套日志还原到原位，SHA-256 一致；另一已选暂存副本的逻辑大小为 1,209 字节，删除前后实测净变化为 +4,096 字节。另一原生夹具删除的是 8 逻辑字节，同时卷级净变化实测 +11,661,312 字节。其他进程的写入、文件系统分配等都会影响读数；这是整个卷的观测，不是 FolderLens 回收量。L2 的合成数据分别返回 3,000,123／291／503 字节；统计前后夹具文件未变。

## 实跑命令与结果

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：通过，Web 单测 20/20。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过。真实 C:/H: 双 NTFS 跨卷回归、原 Pilot3 临时文件及分级扫描/恢复/系统只读测试均通过；临时文件协议 4/4，Playwright 2/2（含 900×600 与 150% 等效紧凑确认框）。覆盖锁定计数、拒绝目录链接、浏览器在提交或重建前启动、确认作废及冲突不覆盖。
- `./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"`、`./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out`：通过。逐文件核对运行包 ZIP 后隔离解压。正式 EXE 的 21 步主流程通过；模块、卸载、AI、文件预览、经典退路和嵌入 Skill 均通过。
- `./tools/Compress-PilotSource.ps1` 与 `./tools/Test-PilotArchive.ps1 -Kind Source -ReferenceDirectory .`：源码包按清单核对。

[核心门禁](../artifacts/pilot6/p1-02/final/core-summary.txt) · [正式包隔离回归](../artifacts/pilot6/p1-02/final/isolated-summary.txt) · [模块实测](../artifacts/pilot6/p1-02/final/isolated-e2e/modules-e2e/result.json) · [历史包哈希复核](../artifacts/pilot6/p1-02/final/previous-release-integrity.json) · [完整改动文件清单](../artifacts/pilot6/p1-02/final/changed-files.txt)

## 改动范围与未测边界

原生扫描与恢复：`TempPreviewService*.cs`、`TempRecoveryService*.cs`、`RecoveryNative.cs`。系统只读统计与会话：`TempSystemStorage.cs`、`DesktopTempSession*.cs`。Web：`DesktopTempPage.tsx`、`TempCategoryViews.tsx`、`temp-protocol.ts` 和对应 CSS。另有扫描/恢复/浏览器/正式包夹具、版本、发布和文档改动。

未对真实用户文件执行清理或启动、关闭真实浏览器。进程探测使用测试同名进程；回收站和打开系统设置用隔离接收端，没有实测不同 Windows 策略下的系统缓存 ACL、真实 OneDrive 云占位项或其他机器。150% 测试为等效视口，未切换系统的 150% DPI。
