# 性能、开机与硬件判断

按需查阅。先过[主流程第 2 节](../SKILL.md)的分流、保全和暂停门槛；不把本页当清单轮流跑。有疑盘或活跃受害就停，不抓跟踪、不跑分、不再读原盘。只读和变更分别按主流程判断。

## 先选一个可比较的现象

- **开机慢：**分开「按电源到登录界面」「登录到桌面可用」「桌面可用到指定应用可用」。厂商标志阶段尚未进 Windows，不先查桌面自启；记录已知外设情况，交设备厂商定位。启用快速启动时，普通关机再开与重启可能走不同路径，不混作对照，也不为统一口径改快速启动。见[微软：快速启动与重启的区别](https://learn.microsoft.com/en-us/troubleshoot/windows-client/setup-upgrade-and-drivers/fast-startup-causes-system-hibernation-shutdown-fail)。
- **只有聊天软件慢：**在下一次正常使用中，记登录后桌面可用、聊天窗口出现、能正常收发这三个时间点。窗口迟迟不出现，先只读看该应用的启动入口；窗口已开但一直等连接，先看同设备的正常联网表现或该服务官方状态，选一项。正常截图未必覆盖慢的那段；若确有同阶段的持续趋势且未见内存压力，就降低内存不足的优先级，而不是否定体验。不为测试而先关自启、重启或购买硬件。
- **资源检查：**`Ctrl + Shift + Esc` 打开任务管理器，「进程」按相关列看归属，「性能」看资源趋势；菜单标签以 Windows 实际版本为准。只查看症状相关的一项，比较正常与卡顿的同一任务。若用户无法截图，请其口述资源、进程名和出现时间即可。

| 现象 | 第一项有用证据及其限制 |
|---|---|
| 登录后整机慢 | 看任务管理器「启动」／「启动应用」或「设置 → 应用 → 启动」。如果恰有已知更新、同步或防护扫描，优先等它自然结束再观察，不先关防护。启动影响列表不是全部入口，也不证明哪个应用造成了这一次慢。 |
| CPU 高／总 CPU 不高但应用卡 | 对照现场进程和工作内容；总量不高时可看逻辑处理器是否有个别忙碌，以及磁盘、网络等待。单次峰值、同名进程、单核忙都不足以定因，不结束系统关键进程。 |
| 怀疑内存不足 | 只在实际卡顿阶段看「可用」和「已提交／上限」的持续趋势，必要时再对照相关进程的硬错误和磁盘读。提交量不是物理 RAM 占用；硬页错误可来自页文件、程序映像或映射文件，不是内存条损坏，也不能单凭它判断缺 RAM。只有持续压力有证据且反复与症状同现，才评估加内存；不按百分比阈值盲改分页文件。见[微软：提交量与硬页错误](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/how-to-determine-the-appropriate-page-file-size-for-64-bit-versions-of-windows#performance-counters)。 |
| 内存随使用增长 | 固定版本与工作负载，在同一操作中看增长是否持续、是否影响使用。应用退出释放资源并不能单独证明泄漏；也可能是缓存。再在已授权的安全测试中单独验证扩展、版本等变量。 |
| 磁盘活动时间 100%，吞吐不高 | 无故障信号才看「性能 → 磁盘」的介质类型、活动时间和响应时间，必要时用资源监视器对照进程与文件。活动时间不是容量、也不是跑满吞吐；随机 I/O、分页、同步、故障都可能出现。若另有疑似盘体异响、I/O 报错、掉盘或卡死，立即回主流程的保全分支，不继续这一行。 |
| 系统盘空间低 | 「设置 → 系统 → 存储」只读看主要占用。不默认改存储感知或立即清理；先确认「下载」、回收站、以前的 Windows 安装和同步目录是否含需保留内容。删除旧系统文件可能丢失回退。OneDrive 按需文件的「释放空间」把已在云端的文件变为仅联机（影响离线可用），而「删除」可能同步到云端和其他设备；先核对同步已完成、数据保留要求及回退。见[微软：存储感知](https://support.microsoft.com/en-us/windows/experience/storage-filemanagement/manage-drive-space-with-storage-sense)和[OneDrive 按需文件](https://support.microsoft.com/en-us/onedrive/save-disk-space-with-onedrive-files-on-demand-for-windows)。 |
| 插电／电池、发热或风扇响时变慢 | 同任务对照电源识别、电量、温度、频率、功耗和时间。风扇声或一次高温不证明热降频，更不一定是盘体异响。先观察通风和适配器是否符合机型；不关闭散热保护、强开高性能或盲目拆机。 |
| 仅游戏或网页慢 | 分开看帧时间与网络延迟、丢包；对照安全的本地任务、同网络其他设备或可信其他网络。先定位设备、链路还是服务；不把改 DNS、关安全软件或改组织代理／VPN 当通用提速。 |
| 资源管理器右键、文件夹或特定文档卡 | 对比安全的本地普通目录、网络／同步目录或非机密测试文件，区分网络路径、内容、打印机、加载项或 Shell 扩展。不为验证而放开宏、受保护视图或上传机密文档。 |
| 只在睡眠唤醒后异常 | 对照已发生的正常启动与异常唤醒：网络、显示、扩展坞和外设哪个先异常。可核对对应厂商驱动，不先永久禁用休眠、快速启动或现代待机。 |
| 蓝屏、黑屏或意外重启 | 用已有时间对照可靠性历史 `perfmon /rel` 或事件查看器 `eventvwr.msc`。`Kernel-Power 41` 仅说明上次非正常关机，不证明电源坏；需看之前的事件、错误码和近期变化。若同时有存储故障迹象先保全。 |

## 何时才升级诊断或试验

- 资源监视器（`resmon`）可把已有症状关联到进程、文件、响应时间或连接；连接存在不等于恶意。用可靠性历史查已经发生的崩溃，比盲扫全部日志更有效。
- 任务管理器始终抓不到短时卡顿时，才评估 WPR／WPA。Windows 自带 WPR 命令行版；WPR 图形界面和 WPA 可通过官方 Windows ADK 获取，不假设已安装。先确认支持的版本、健康存储、足够空间和授权，再设定短采集窗口、要验证的指标和停止条件。跟踪有性能开销并写文件，可能含路径、账号或命令行；显示筛选不是脱敏，只分享获准且经人工核对的最小摘要。工具不存在或不熟悉时，不自动下载、安装或提权；可由 IT／厂商接手。
- 某个可明确识别、非关键的自启项有证据影响登录时，若获授权，先记录启用状态、用途及恢复入口，试停一项，按相同启动路径复测；无改善或有副作用就恢复。不要凭名字关闭输入法、键鼠／音频、同步、安全、加密或管理组件。第三方冲突无法再缩小时，才考虑[干净启动](recovery.md)，不是默认省资源方案。

## 用实际任务验收，不用跑分替代

1. 变更前约定真实指标（如「桌面可用到可以正常收发」）、最低改善值、观测截止时间及不能退步的功能（如登录、同步、通知）。先留对照基线，改一个变量；若没有可比基线，不凭印象报收益。
2. 用相同启动路径、应用版本和近似电源／网络／后台条件的自然使用比较；记条件、原始耗时、中位数和范围，另记超时或失败，不只挑跑成功的样本。安全时各取 3 次，不为凑样本而重启或改变风险。三次是实用对照，不是统计证明；中位数只快 1 秒而改前自然波动有 5 秒，报「改善未证实」。
3. 确认收益达到约定门槛、没有可信波动或条件差异能解释该改善，且关键功能正常，才验收该任务，不推广到整机。到期仍无可证收益，或复测中一旦出现关键功能退步，暂停试验；只有恢复仍安全且获授权，才回到原状态，再核对改动与受影响功能。结果不明或回退无权就如实交接，不叠加改动。

## 何时值得改变硬件或长期配置

- 只有健康 HDD 已证实是实际瓶颈，才评估换 SSD，并核对接口、尺寸、容量和迁移可行性；疑似坏盘不自行反复克隆或跑分。只有实际负载证实内存压力，才核对能否升级、规格、槽位和上限。
- SSD 的 Windows「优化驱动器」与给 HDD 做传统碎片整理不是一回事；微软说明 SSD 的优化包含 TRIM。证据不足不手动加频率，不为了让活动时间下降而给疑盘做优化，不用第三方强做碎片整理。见[微软：优化 Windows 数据驱动器](https://support.microsoft.com/en-us/windows/experience/storage-filemanagement/defragment-optimize-your-data-drives-in-windows)。不要清空预取、关闭分页文件、防火墙、UAC、Defender、设备加密等来提速，也不跑来历不明的清理器。
- 系统与驱动从 Windows Update 或整机／硬件厂商获得，不用通用驱动包。若慢或功能退步紧随更新，先看已安装的生成版本、KB 或驱动版本，核对对应组件、时间和[微软发布运行状况的已知问题](https://learn.microsoft.com/zh-cn/windows/release-health/)或厂商公告；时间相近不是因果。设备未获某功能更新不等于系统损坏；若已有官方兼容性保护暂停，不绕过、不用安装助手强升。见[微软：兼容性保护暂停](https://learn.microsoft.com/en-us/windows/deployment/update/safeguard-holds)。
- Windows 10 Home／Pro 常规支持于 2025-10-14 结束，不表示电脑停用，也不表示所有 LTSC 或已加入 ESU 的设备处境相同。需要给支持建议时，先核对版别、版本、更新历史及实际 ESU 注册／组织状态；消费者与组织渠道分别查微软。ESU 只提供其范围内的安全更新，不恢复常规支持。优化不能取代受支持的系统和安全更新。

## 官方参考

- [微软：配置 Windows 启动应用](https://support.microsoft.com/en-us/windows/experience/startup-boot/configure-startup-applications-in-windows)、[perfmon 参数](https://learn.microsoft.com/zh-cn/windows-server/administration/windows-commands/perfmon)
- [微软：Kernel-Power 事件 41](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/event-id-41-restart)、[WPR／WPA 排查](https://learn.microsoft.com/zh-cn/troubleshoot/windows-server/support-tools/support-tools-xperf-wpa-wpr)
- [微软：Windows 10 Home 和 Pro 生命周期](https://learn.microsoft.com/zh-cn/lifecycle/products/windows-10-home-and-pro)、[Windows 10 发布信息和不同维护通道](https://learn.microsoft.com/zh-cn/windows/release-health/release-information)、[消费者扩展安全更新（ESU）](https://www.microsoft.com/windows/extended-security-updates)。
