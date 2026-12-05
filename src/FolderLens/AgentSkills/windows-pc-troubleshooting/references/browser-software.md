# 浏览器通知、捆绑软件与复发入口

按需查阅，不把下列动作当成授权。[主流程第 2 节](../SKILL.md)决定分流、暂停和何时恢复；暂停就只保留已有证据，不进入本页的新采集、工具或变更。先用现成信息，不运行陌生程序做取证。

## 不点击，先问有无暴露，再区分通知渠道

- 不点通知、弹窗按钮或其中的链接，不扫二维码、不拨其中的电话。交互史不明，按主流程问一次；只打开页面而无运行、安装、授权、泄露或活跃异常的，可从浏览器界面关标签页。若只下载未打开，不打开它来证明是否有害。
- **把三种「允许」分开。** 站点发通知是浏览器站点权限，不等于授权读取邮箱或云盘；给第三方应用账号数据权限，即使没输密码，也按[账号暴露细则](recovery.md)处理。装可疑扩展是本机／浏览器暴露，先走高风险分支；如同时发现凭据、账号授权或支付暴露，按主流程并行处理。仅说「点了允许」时，请用户回忆当时显示的权限类型，不回访、不索要登录页面或二维码。
- 无更优先风险才从独立入口核对实际安全产品。产品不明且允许查看时，可在「Windows 安全 → 设置 → 管理提供程序」只读确认实际防病毒提供程序；不改设定。有 Defender 时查看「保护历史记录」：这是界面保留窗口，官方说明为两周，查威胁详情需管理员权限。看不到则报「防护记录未核验」，不提权、不替换防护、不据此判干净。没有其他风险才继续核对通知来源。
- **只看屏幕和接管鼠标键盘要分开。** 以微软快速协助为例，允许屏幕共享与批准请求控制是两项权限。确认仅共享且陌生人还在看时，用户先结束共享；仅共享也可能让对方看到账号、验证码、支付或工作资料，按已暴露的内容分流，不要求重讲内容本身。不能从「对方没碰鼠标」推定没授予控制；陌生人仍连着且有控制权不等操作出现，按主流程紧急处理。已给过陌生人控制，即使会话窗口消失仍按本机高风险，暂不用它办敏感事务。正规协助由用户经独立核实的官方／组织渠道主动发起，不给陌生来电者代码，也不为取证重新连接。见[微软：快速协助的共享和控制权限](https://learn.microsoft.com/zh-hk/windows/client-management/client-tools/quick-assist)。

| 看到什么 | 只读先查 | 确认后可考虑的措施 |
|---|---|---|
| 右下角「检测到病毒」，有浏览器名称 | 先从开始菜单独立打开「Windows 安全 → 病毒和威胁防护 → 保护历史记录」或实际使用的安全产品，核对同一时间的检测和处置；随后只看 Win11 通知中心（`Win + N`）或 Win10 操作中心（`Win + A`）还可见的时间与发出者，不点开通知。必要时在对应浏览器配置文件的设置内搜索「通知／站点权限」。 | 浏览器名称、右下角位置或允许列表中的陌生域名都不能证明来源。只有现存通知信息等证据能对应到**具体站点和配置文件**，获授权后才改该站点。查不到就不改、不卸载、不批量关；不回访取证。 |
| 只在网页、标签页或浏览器窗口内出现 | 区分网页内容、开新窗的广告与系统通知。不测试页面的「修复」「续费」「下载」「联系客服」。 | 可以让用户从浏览器界面关闭标签页；不要为了复测回访可疑网站。不要扫码、转账、给验证码或安装来路不明的远控。 |
| 新标签页、主页、搜索引擎被改 | 核对当前配置文件、扩展、启动页、默认搜索和快捷方式；区分用户设置、同步恢复和管理策略。 | 仅在确认异常项、经授权并保存所需书签等资料后，改一项。不同步恢复整套未知配置；不默认清空云数据。 |
| 扩展「由组织管理」或不能移除 | 已知公司／受管设备时，记扩展名称、出现时间和实际影响，直接转 IT。只在允许时用 `edge://policy`、`chrome://policy` 看策略来源及作用范围，不贴出含单位信息的全页。私人设备也先核实是否有组织账号、厂商安全产品或家长控制；管理标记不证明恶意。 | 不给强卸、删策略或绕安全控制的步骤；策略由有权的 IT 或管理方核对和处置。 |
| 桌面／开机广告标明应用，或装 A 后出现 B／C | 核对进程与应用发布者、用途、来源、时间。安装日期也可能反映更新；不能用相近日期或同名认定归因。 | 如果应用确实需要，获授权后可只调整一个推荐开关；不需要且已经确认身份才按正常卸载流程。只关推荐不等于移除捆绑组件。 |
| 多个浏览器跳转或证书异常 | 用既有信息对照同网络其他设备，区分本机、同步与网络；不点击证书警告的「继续」。 | 公司代理、VPN、证书交 IT，不重置。个人机也只在身份与影响核实后决定后续，不盲清代理或证书。 |

若独立安全产品有真实记录，区分**运行前已拦截、已隔离但执行史不明、仍待处理**；以时间、目标和处置记录核对，不把同时出现的通知归为同一事件。微软将潜在不需要的应用（PUA）和病毒／恶意软件区分；PUA 可能是广告、捆绑或低信誉软件，不等于无风险。标签本身不说明执行过或已处置，也不作为放行理由；按本机实际记录核对。确认运行前已拦截且无其他异常时保留记录、观察，不放行也不额外扫描；有运行迹象、处置未完成或执行史不明且仍有异常，走主流程高风险。见[微软：PUA 定义及检测](https://learn.microsoft.com/en-us/defender-endpoint/detect-block-potentially-unwanted-apps-microsoft-defender-antivirus)。

站点权限变更前，记录浏览器配置文件、对应站点及原权限。若阻止错了可信站点，获授权后恢复其原权限；不为回退恢复已知诈骗通知。复测只在正常使用中观察原时段，并确认合法提醒未受影响。

## 正常卸载有条件，不为删而删

1. 先过[主流程第 2、4 节](../SKILL.md)的分流、暂停和授权门。已有相应风险或接手范围内，不进普通卸载；受管组件由有权 IT 处置。门槛通过后才核对准确应用、版本、用途、依赖及可信安装来源；同名另一个对象不算。
2. 先确认本地聊天记录、书签、项目、许可证、离线下载和配置的保留办法；必要时抽验独立备份能恢复。事先说明重装已知可信版本和导回所需数据是否可行，不能保证的不要称为可逆。未知来源应用不以重新安装可疑程序作为回退。
3. 变更获授权后，已确认正常的应用先安全退出。Win11 常见「设置 → 应用 → 已安装的应用」，Win10 常见「设置 → 应用 → 应用和功能」；不同版本可用设置搜索，传统应用也可能从控制面板的「程序和功能」卸载。找不到正常入口时，核对可信厂商说明或转交；不下载陌生强卸工具、不按名字删目录或注册表。
4. 核对卸载结果、关键关联功能和原复发条件。按厂商要求且获授权才重启；不要把每次卸载都自动串上重启。反复出现就先定位来源，不反复执行同一卸载。

## 找谁再次启动或下发

- 先记已有的出现时间、名称、PID、路径、发布者、版本和既有安全检测；只有在允许范围内才查看命令行、签名和父进程，不打开可疑文件。命令行可能含路径、账号、令牌，不发原样。`AppData`、签名有效／缺失、缺文件项、父进程名均不能单独定性。
- **先确认重新出现的是什么。** 只看到桌面或开始菜单图标时，先问是图标、浏览器扩展／网页应用，还是已确认重新安装的 Windows 程序，不点图标取证。Edge 安装的网页应用（PWA）也可能出现在 Windows 已安装应用及开始菜单；如果看到浏览器线索，先在相应配置文件的应用列表核对（如 `edge://apps`，不选「打开」）。通过 Windows 备份恢复后，原应用的固定项也可能回来；固定项不证明已经重新安装。见[微软：Edge 网页应用与 Windows 集成](https://learn.microsoft.com/zh-tw/microsoft-edge/progressive-web-apps/ux)、[Windows 备份与还原](https://support.microsoft.com/en-us/windows/experience/backup-recovery/back-up-and-restore-with-windows-backup)。
- 根据对象和时机只选一个入口：登录后查启动应用；固定时刻查已知任务的触发器和动作；与某应用更新同现时核对相关更新来源。若在浏览器登录后出现的是扩展或网页应用，再核对同一配置文件的实际同步／保存类别和管理状态。[Edge 企业同步](https://learn.microsoft.com/zh-cn/deployedge/microsoft-edge-enterprise-sync)可包含扩展与设置，[桌面 Chrome 的账号保存](https://support.google.com/chrome/answer/165139?co=GENIE.Platform%3DDesktop&hl=zh-Hans)可包括扩展与 Web 应用，[Mozilla 文档](https://support.mozilla.org/en-US/kb/how-do-i-choose-what-information-sync-firefox)说明 Firefox 可同步桌面扩展。支持该类别、甚至开着同步，都不证明它导致了本次复发；已核实是原生程序重装时，应查实际安装来源，不能用「浏览器同步已开」结案。计划任务看触发和目标，服务看关联产品与依赖，不按名字、目录或签名批量禁用。
- 自带视图不能区分、存储健康且允许时，才考虑官方 Sysinternals。每次按**工具／版本、目标 Windows 版别与生成版本、架构、权限／管理状态**查 `Runs on` 或厂商兼容说明，记来源和核对日期。2026-11-30 文档快照：Process Explorer v17.21 与 Process Monitor v4.13 官方列明的客户端为 Windows 11 及以上，不向 Win10 推荐这两版；Autoruns v14.3 的单工具文档未列最低客户端。兼容无依据就用自带视图或转 IT，不把套件说明当单工具依据，不找第三方旧版。
- **Process Explorer** 看父子关系与签名；**Autoruns** 看与触发有关的登录、计划任务、服务或 Explorer 项，隐藏微软条目不代表剩下的恶意；**Process Monitor** 仅在已有安全复现窗口、明确采集时限与停止条件时关联写入来源，单个 `NAME NOT FOUND` 或 `ACCESS DENIED` 不定性。不启动可疑程序做对照。下载、提权、开始跟踪、写跟踪文件均有独立副作用，不自动做。
- **本地查看不等于不外传。** 运行前确认联网信誉查询（如 VirusTotal）、哈希查询和文件／样本提交都未启用，包括此前保留的设置。未经单独授权或数据政策不允许时不启用；如果事前无法保证工具不自动外传，就不启动。企业样本交 IT。Procmon 的显示筛选不等于删除数据或完成脱敏，原始跟踪可能仍含命令行、账号和路径；默认不外发原始文件，只分享经人工核对、获准的最小脱敏摘要。
- 只对确认非关键、关联已验证的项目做获授权的可逆试验：保存原状态，优先单项停用而不是删除。按[主流程第 5 节](../SKILL.md)记录浏览器配置文件／应用、自然触发条件、截止时间和关键功能；登录一次不能替代隔天的同步窗口。不为验收启动未知母程序，不恢复可疑项；再出现先按新证据分流，不重复卸载。

## 减少复发入口

软件从可信商店或厂商官方渠道获取，核对下载域名、发布者和用途；安装时只选所需组件，取消无关捆绑。不要用广告下载按钮、万能驱动包或来历不明的装机包。浏览器或软件同步恢复后先观察可信设置是否还在，不整套恢复旧配置或一键清空账号数据。

## 官方参考

- 防护与通知：[微软：保护历史记录](https://support.microsoft.com/en-us/windows/security/windows-security/protection-history-in-the-windows-security-app)、[Windows 安全提供程序](https://support.microsoft.com/en-us/windows/security/windows-security/windows-security-app-settings)、[Windows 通知入口](https://support.microsoft.com/windows/find-your-notifications-cccdb22c-bda9-5ad5-897d-897ac67f7e39)、[防范在线诈骗](https://support.microsoft.com/en-us/support/protect-yourself-from-online-scams-and-attacks)。
- 浏览器：[微软：Edge 网站通知](https://support.microsoft.com/en-us/edge/manage-website-notifications-in-microsoft-edge)、[Google：Chrome 通知](https://support.google.com/chrome/answer/3220216?hl=zh-Hans)、[Mozilla：Firefox 网站推送及单站点权限](https://support.mozilla.org/en-US/kb/push-notifications-firefox)、[Chrome 扩展及其权限](https://support.google.com/chrome/answer/2664769?hl=zh-Hans)、[检查 Chrome 是否受管理](https://support.google.com/chrome/answer/9281740?hl=zh-Hans)。
- 软件：[微软：卸载或移除 Windows 应用和程序](https://support.microsoft.com/en-us/windows/apps/uninstall-or-remove-apps-and-programs-in-windows)。
- 微软 Sysinternals：[Process Explorer](https://learn.microsoft.com/zh-cn/sysinternals/downloads/process-explorer)、[Autoruns](https://learn.microsoft.com/zh-cn/sysinternals/downloads/autoruns)（含 VirusTotal 查询与提交说明）、[Process Monitor](https://learn.microsoft.com/zh-cn/sysinternals/downloads/procmon)（含非破坏性筛选与原生日志说明）。
