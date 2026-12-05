# FolderLens Desktop Pilot6 · P1-04 验收

2026-12-01 · Windows 11 x64 普通用户 · 文件版本 `4.2.5.6` · 基于 P1-03 `d6d97b1`。

## 使用变化

- 进程列表搜索名称或 PID；按进程名、PID、上传、下载、累计或已建立的 TCP 数量排序。默认按总速率降序，TCP 视图按连接数降序；任何方向的排序都不把「未知」当成零。
- 进程累计以核对过的 PID 和创建标识为边界，显示已核验区间的起点。采样中断、事件丢失或计数回退时重建基线，不继承旧区间或复用 PID 的计数。
- 可查看全部活跃网卡，或选择一个物理／虚拟接口。网卡切换只重投影整机趋势，不重建或暂停进程采样；接口集合变化或计数失效时合计断线。峰值及悬停／键盘读数不补零。整机网卡计数含局域网，跨接口可能重复，不代表公网速率。接口来自只读 [GetIfTable2Ex](https://learn.microsoft.com/windows-hardware/drivers/network/getiftable2ex)。

## 只读辅助采集与 RPC

主程序仍是 `asInvoker`。进入页面只使用现有令牌尝试 [网络 ETW](https://learn.microsoft.com/windows/win32/etw/about-event-tracing)，不会弹 UAC。只有实际遇到 Windows 权限拒绝且成功降级到 TCP 视图时，才给出可选确认。

保持 `v=1`。 `network.prepareRates({viewId})` 只签发当前视图的一次性短时令牌；用户确认后 `network.enableRates({viewId,token})` 可提出 UAC 请求，回复区分已连接、取消和不可用。 `network.adapter({viewId,adapterId})` 只接受当前视图签发的网卡 ID 或 `null`（全部），不接收 LUID、路径或命令。网络列表的累计为精确十进制字节字符串；未测得时为 `null`。原有 RPC 来源、容量、并发及页面代际未放宽。

辅助模式不载入桌面或其他业务。仅支持管理员保护的本机 NTFS Program Files 自包含部署：启动前核验运行文件和同目录依赖的 ACL、身份与路径，不从可写解压目录提权，不以管理员重开主程序。管道由同一 Windows 用户访问，两端核对实际进程，使用绑定父进程生命期的随机本机单向通道。只传版本化有界的状态、PID、创建标识和收发计数；无指令、数据包内容、地址、进程名或磁盘输出。暂停、离页和退出关闭通道，辅助端停止自己的 ETW；迟到的 UAC 确认不能重新连入已结束的视图。最终可用性仍取决于系统支持与环境。

本轮不新增限速、断网、防火墙修改、结束进程或 AI 设备采集入口。使用独立 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P1-04`，P1-03 及更早数据仍在原保护范围。

## 实测指标

| 项目 | P1-03 | P1-04 |
| --- | ---: | ---: |
| 运行包文件数 | 248 | 248 |
| 运行包 ZIP（字节） | 50,326,403 | 50,354,000 |
| 运行包解压（字节） | 117,745,513 | 117,819,979 |

ZIP 增加 27,597 字节（约 0.055%），解压仍小于 120 MB。14 份已有 ZIP 逐一核对，大小和 SHA-256 均保持不变。原生只读检查在本机识别到 8 个活跃接口，其中 7 个为虚拟；这是本机读数，不代表其他机器。

## 全量门禁

- `npm.cmd --prefix web run typecheck`、`npm.cmd --prefix web run build:desktop`、`npm.cmd --prefix web test`：全部通过，Web 单测 23/23。
- `./tests/Invoke-Pilot6Core.ps1 -CrossVolumeTestParent H:\`：通过。原 Pilot3 网络验收保留；新增网络计量、会话、真实本机单向管道，以及浏览器 1/1。覆盖同名网卡、精确累计、PID 复用、计数器重置、丢样本、拒绝额外参数、同一令牌不能重放和离页回收。
- 正式 `FolderLens.exe --network-observer invalid` 返回 2，未请求 UAC。实际管道对端、帧校验和断开生命周期使用低权限夹具验证。

## 正式包隔离回归

`./tools/Publish-DesktopPilot.ps1`、`./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` 和 `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out` 通过。ZIP 逐文件校对后在独立目录解压。正式 EXE 主流程 21 步；模块 8 步、卸载 9 步及 AI、文件预览、经典退路与 Skill 校验均通过。首次并行运行在临时文件界面截图阶段超时；使用同一 ZIP 串行复跑通过。

正式包普通权限实测仍使用 TCP 连接视图，进程速率显示「未知」。夹具复验了网卡切换不停止采样、PID 搜索、默认取消、模拟管理员取消及成功后的累计显示。两次成功的模拟辅助会话分别在暂停和离页后回收；没有真实 UAC。

源码包经 `./tools/Compress-PilotSource.ps1` 打包，由 `./tools/Test-PilotArchive.ps1 -Kind Source -ReferenceDirectory .` 校对清单和哈希。

[核心门禁](../artifacts/pilot6/p1-04/verified/core-summary.txt) · [隔离回归](../artifacts/pilot6/p1-04/verified/isolated-final-summary.txt) · [网络模块实测](../artifacts/pilot6/p1-04/verified/isolated-final/modules-e2e/result.json) · [历史包哈希](../artifacts/pilot6/p1-04/verified/previous-release-integrity.json) · [完整改动清单](../artifacts/pilot6/p1-04/verified/changed-files.txt)

## 改动范围与未测边界

原生采集：`NetworkMeter*.cs`、`AppTrafficSource*.cs`、`DesktopEtw*.cs` 和 `Program.cs`。桌面会话及界面：`DesktopNetworkSession*.cs`、网络协议、页面、图表及样式。另有夹具、发布、版本和交接文档。

未将包安装到受保护的 Program Files，也未触发真实 UAC；因此不把受保护安装下提权成功、真实高权限 ETW 字节或跨账户的交互体验列为已实测。不支持的环境继续使用 TCP 降级。未在其他 Windows 构建、企业策略、实际的系统 150% DPI 或其他电脑复验。
