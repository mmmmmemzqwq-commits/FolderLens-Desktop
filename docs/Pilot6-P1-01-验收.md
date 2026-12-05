# FolderLens Desktop Pilot6 · P1-01 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.2.6` · 基于 P0-02 `c37bbb9`。

## 使用变化

- 并行扫描只在用户主动选择目录后开始。目录下钻命中时标注「基于本次扫描缓存」；可手动刷新当前目录。超出缓存深度回退为只读实扫；更名、替换或权限撤销时拒绝沿用旧身份，提示重扫。
- 占用排行增加已读字节占比、名称搜索和十进制最小体积筛选。新增全局及按类型 Top 100，配合七类文件数和逻辑字节分布。未知项不填零、不画占比；部分项显示「至少」。大文件只定位到重新核验的普通列表，不执行文件。
- 同一路径最多 3 个快照，全库最多 12 份、总上限 32 MiB。可切换时间点比较精确字节，删除只删选定快照，默认焦点在取消。当前数据目录中的合法旧单份记录可只读比较，不会被快照操作改动；更早版本的独立目录不自动导入。

## 协议与保护

`v=1` 新增 `disk.refresh`、`disk.analysis`、`disk.locateTop` 和 `disk.snapshots.*`，均绑定当前 `scanId` 和页面代际。大文件只接受当前分析的 ID；快照删除另需短时、单用确认令牌和存储版本复核。原来 `disk.remember/compare` 保留供兼容测试。

并行度按 CPU 限在 2–6；缓存深度 4、单目录最多 1,500 行、总量 24,000 槽位。命中缓存先逐段核验目录路径、列举权限和 `VolumeSerial/FileId`（[Microsoft FILE_ID_INFO](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_info)），不再枚举目录；旧文件行仍经过原生实时核验。重解析点和离线文件不跟随。快照使用固定存储路径、句柄相对操作、卷身份核验与原子替换。WebView2、DPAPI 和 AI 只读边界未放宽。

独立目录使用 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P1-01`。Pilot5 / Pilot6 前两轮的数据目录仍在文件操作保护范围内，旧暂存用原版还原。

## 实测指标

| 项目 | 基线 / 对照 | P1-01 |
|---|---:|---:|
| 暖文件系统缓存扫描，15 对交替的中位数 | 1 工作者 7.411 ms | 6 工作者 3.650 ms |
| 完整门禁中的暖缓存下钻原生响应 | — | 0.88 ms |
| 正式 EXE 中下钻到缓存标记出现 | — | 25 ms |
| 在分支持有目录句柄时取消 12 次 | 343 个进程句柄 | 343 个，峰值 349 |
| 默认发布文件数 | 248 | 248 |
| 默认包解压字节 | 117,498,184 | 117,588,548 |
| 默认包 ZIP 字节 | 50,236,050 | 50,269,314 |

夹具 4,504 文件、9,002,378 逻辑字节，6 个均衡的一级分支。1/6 工作者在夹具上的精确字节、Issue、身份和排序一致。1/6 工作者用同一新引擎对照，未与 P0-02 发布包做扫描性能对照。数据仅代表本机暖缓存，不外推到冷盘或不均衡目录。[暖缓存扫描原始数据](../artifacts/p1-01-scan-bench-3ef30775/warm-timings.json)。

默认包仍低于 120 MB。P0-01 / P0-02 的 6 个运行/源码 ZIP 均逐个复核 SHA-256，未覆盖。

## 实跑命令与结果

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：均通过，Web 单测 20/20。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过，含旧门禁、真实 C:/H: 双 NTFS 卷和新增扫描/快照原生套件；磁盘会话 13/13、磁盘协议及浏览器 13/13。
- `./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"`，以及从核对过的 ZIP 隔离解压运行 `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out`：全部通过。正式 EXE 主流程 21 步，模块、卸载、AI、文件预览、经典退路和嵌入 Skill 核验也通过。

[全量门禁证据](../artifacts/pilot6/p1-01/verified/core) · [正式 ZIP 隔离回归](../artifacts/pilot6/p1-01/verified/release-final) · [完整改动文件清单](../artifacts/pilot6/p1-01/verified/changed-files.txt)

## 改动范围与未测边界

扫描与缓存：`FolderScanner.cs`、`DiskScanDetails.cs`、`DesktopDiskSession.Navigation.cs`。快照：`ScanBaselineStore*.cs`、`DesktopDiskSession.Snapshots.cs`。页面与桥接：`DesktopHostForm.Bridge.cs`、`bridge.ts`、`disk-analysis-protocol.ts`、磁盘页、排行/分类、比对视图及请求状态。另更新发布版本、数据目录、回归与文档。AI 业务不改，只运行与既有模块一起的回归。

未测冷盘、不同物理盘/多台机器、大型真实用户目录、真实 OneDrive 云占位项触发下载及系统 150% 缩放。拒绝链接及权限变化由本机 NTFS 夹具覆盖；既有 150% WebView 紧凑确认框回归仍运行。没有清理真实用户文件或使用生产 AI 密钥。
