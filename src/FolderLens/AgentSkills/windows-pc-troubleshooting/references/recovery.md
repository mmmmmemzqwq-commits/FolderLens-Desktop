# 安全保全、扫描与系统恢复

按需查阅。分流、暂停、恢复和授权只按[主流程](../SKILL.md)。高风险维护供有权技术人员判断；不把这里的命令当成普通用户的首答、自动批处理或执行授权。组织级应急、密钥托管和受管策略由 IT 处理。

## 保全和升级

- **疑似坏盘：**磁盘忙不是故障判据。HDD 的轻微寻道声不等同磨刮或重复硬敲；SSD 无活动机械部件，但也会报 I/O 错。只核对已有症状、声音来源和独立副本，不让用户为区分风扇／磁盘再触发。确认明显机械异常、掉盘、读卡死、反复 I/O 报错，或不可替代资料无可用副本，停止使用，转专业恢复／IT；已关机不再试着通电。盘况或断电方式不明由现场专业人员判断，不让 Agent 关机。
- **健康告警不是全盘体检。** 已从可信界面确认的 Windows 存储关键警告（如可靠性下降）或厂商 SMART 健康告警，都是保全信号，即使盘暂时可读、没到 100% 或旧测试曾通过。微软注明这项 Windows 存储健康监测覆盖 NVMe SSD，不覆盖 SATA SSD 或 HDD；没有警告或没有显示健康字段，不能排除故障。只用已有证据，不让已有严重症状的用户再去读原盘取证。见[微软：存储设备的关键警告及覆盖范围](https://support.microsoft.com/de-de/windows/experience/storage-filemanagement/what-to-do-about-a-critical-warning-for-a-storage-device)、[Seagate：SMART 告警与通过检测可以并存](https://www.seagate.com/cn/zh/support/kb/my-system-reported-a-smart-error-on-the-drive-184619en/)。
- **备份与检查不能加重盘况。** 优先在健康设备／介质抽验已有独立副本。仅在不存在主流程的任何保全停止条件、已有证据表明稳定且风险可接受、有权方同意时，才考虑少量关键文件复制到另一物理介质；有新异响、报错、卡死或掉盘即停，不续拷、不重试。不要用全盘读测、跑分、克隆或 SMART 正常结果证明健康。微软说明 `chkdsk /f` 会修复并写入，`/r` 包含 `/f` 且增加扫描；这些都不是物理坏盘恢复手段。疑盘原盘不做扫描、修复或重装。见 [Seagate：硬盘声音与风险](https://www.seagate.com/support/kb/lacie/identifying-hard-drive-sounds-and-determining-what-they-mean/)、[微软：chkdsk](https://learn.microsoft.com/zh-cn/windows-server/administration/windows-commands/chkdsk)。
- **紧急后续：正在加密或有陌生远控。** 有权在场人员拔下受害机的网线并关闭仍连接的 Wi‑Fi 等联网方式；受管设备由 IT 按预案隔离，不擅自改共享设备。电话或其他可信设备联络，不等截图、扫描或保住远控。未能确认断网就标「隔离未确认」；已断网也不等于本地破坏停止。若无法隔离或破坏仍在继续，立即呼叫有权的现场人员／应急支持，不让 Agent 操作电源或自行重连。仅在无法用其他办法断开网络且需阻止勒索继续传播时，由有权在场人员按应急预案或可信应急指导权衡最后手段停机；会失去内存证据，也可能丢失未保存数据。不要把停机当作断网后的默认下一步。加密与疑似盘坏并存时，报明两种风险，由现场负责人决定后续，不接备份介质、不继续读盘或反复通电。不删除已有告警、日志或其他证据。参见 [CISA 勒索响应清单](https://www.cisa.gov/stopransomware/ransomware-guide)。

### 账号核验与止损

只从另一台可信设备，用已知官网、可信书签或官方应用进入，不跟提醒链接或搜索广告。服务商不明时只问名称；不收集账号细节、密钥、验证码、登录链接或完整记录。工作或学校账号按组织渠道转 IT；已付款、卡号等支付数据暴露时，用可信设备并行联系银行／支付机构的官方渠道，询问适用于该交易的处置，不承诺追回、不等本机核验。见[FTC：受骗后的支付处置](https://consumer.ftc.gov/articles/what-do-if-you-were-scammed)（联系支付机构的原则；可用手续及权利因地区而异）。

| 已知情况 | 查什么／怎么确认 |
|---|---|
| 仅有提醒 | 查同时间是否本人、被拦、非本人成功，及有无未知设备、恢复渠道或 MFA 变化。位置偏差不是定案依据；历史可能不全，无匹配记录仍待核。Google「您的设备」可能列出同机的多个会话和近期已注销的会话，时间也可能来自后台同步；条目数／通信时间不等于实体设备数／新成功登录。对照实际安全事件，不能凭这些差异宣告失窃或排除失窃。仅见拦截不等于曾登录；有独立凭据／授权暴露证据则不降级。见[Google：有权访问账号的设备与会话](https://support.google.com/accounts/answer/3067630?hl=zh-Hans)。 |
| 确有可疑第三方数据授权 | 在官方账号安全页查看连接类型、具体应用及访问的数据，按服务商说明撤销那项数据访问并复核状态。以 Google 为例，停止「使用 Google 账号登录」和移除第三方对账号数据的访问是不同类型；只关通知、卸载应用、改密码都不能代替核对该授权。撤销不会收回已被复制的数据；有泄露迹象再按受影响数据升级。不随意吊销其他正常连接。 |
| 非本人成功登录、可疑安全变更或登录凭据已暴露 | 按服务商流程处理密码（如适用）、异常会话、恢复方式、MFA 和相关授权。若同一密码还用在别处，优先在可信设备保护可能受影响的账号。按线索核查邮箱的异常转发、过滤规则和应用权限；无权或进不了安全页则走官方找回／支持。 |
| 止损后复核 | 核对适用项目分别在官方入口生效：登录与恢复方式由本人控制、异常会话或访问授权已按说明撤销、其余有关项已处理。个人 Microsoft 账号的「在所有位置注销」可需最多 24 小时，且不涵盖 Xbox 主机；不能用点下按钮或没有新提醒当生效证据。服务商窗口未过或有关项目未确认，报「止损待确认」。账号状态不替代本机验收；本机是否可继续只看主流程。 |

官方依据：[微软：异常登录](https://support.microsoft.com/en-us/accounts-billing/security/what-happens-if-there-s-an-unusual-sign-in-to-your-account)、[最近活动及显示范围](https://support.microsoft.com/en-us/accounts-billing/security/what-is-the-recent-activity-page)、[个人 Microsoft 账号全端注销及例外](https://support.microsoft.com/en-us/accounts-billing/manage/how-to-sign-out-of-your-microsoft-account-everywhere)、[Google：保护遭盗用的账号](https://support.google.com/accounts/answer/6294825?hl=zh-Hans)、[Google：区分并管理第三方关联](https://support.google.com/accounts/answer/13533235?hl=zh-Hans)。

## 安全扫描不是只读，也不能替代止损

1. [主流程第 2 节](../SKILL.md)若要求保全、暂停或由有权方接手，不进入本页的本机扫描（包括脱机）；账号只报已受理不等于可以开始。否则先核实实际安全产品、已有检测和本轮必须验证的问题；有证据和逐项授权才由用户／有权方考虑已部署防护的针对性扫描。是否扩大范围由证据、负载和风险决定。扫描会耗 I/O、可能写日志或自动隔离；明确影响和验收，不叠加实时防护、不关保护跑清理器、不为更新安全情报重连隔离机。用检测名称、时间、对象、实际处置分别验收；不自动放回可疑隔离项。
2. 较深的持久化怀疑才由有权在场技术人员评估 **Microsoft Defender 脱机扫描**，不由 Agent 代执行。按[微软文档](https://learn.microsoft.com/zh-cn/defender-endpoint/microsoft-defender-offline)核对架构（Windows 11 x64；Windows 10 x64／x86；不适用 ARM）、本地管理员权限、WinRE 已启用、主要防护与安全情报更新状态。Defender Antivirus 须为主要防护、非被动模式才获得脱机扫描更新；不为凑条件关闭其他防护、重连隔离的设备或未经授权开启 WinRE。WinRE 未启用时可能没有报错，扫描也未运行。

### 脱机扫描与 BitLocker：先安排退出，再尝试进入

1. **先判系统卷是否加密，再决定可否开始。** 脱机扫描会重启；保存工作，单独确认扫描、重启和窗口。Windows 家庭版也可能启用采用 BitLocker 的设备加密，不能凭版别判断。由有权在场人员核对目标系统卷和保护状态；**系统卷启用了 BitLocker 时，本技能按微软文档把临时挂起保护列为扫描前置条件**，同时核对对应恢复密钥能在另一可信设备／位置取回。知道密钥不是跳过挂起的理由。若确认未加密，不挂起；若加密或保护状态不明、加密卷原保护异常关闭、无法核对密钥、不同意挂起或恢复，均不发起。不要靠触发恢复来测试密钥，不在聊天或远控共享中展示密钥。
2. **挂起和恢复须预先分别授权。** 仅有权现场人员按受支持方法在足够短的明确窗口处理系统卷。先约定在场恢复责任人、独立联络、截止时间和失联／取消／没重启也须主动核对的预案；任何一项缺失就不挂起。挂起不解密，但解锁用的密钥以明文形式可用，离线保护减弱。有限重启次数不能代替人工核验，不用无限期挂起。确认挂起确实按预期完成，且所有前提仍成立，才可由在场技术人员从「Windows 安全 → 病毒和威胁防护 → 扫描选项」发起；挂起效果不明时改走退出核验，不尝试扫描。
3. **所有退出路径都先核验保护。** 正常完成，或因取消、未能发起／未能重启、失败、超时、挂起结果不明、会话中断而退出时，都不再次发起扫描。由约定的有权在场人员核对原系统卷；若本次挂起仍在且恢复授权有效，按微软的受支持方式恢复，确认该卷的**保护状态为开启**。不要用再次重启赌自动恢复，也不要由 Agent 绕过已撤回的权限。若进不了系统、权限改变或无法核验／恢复，则按事先联络安排立即交接，如实标「仍挂起」或「保护恢复未确认」；不能报已恢复，不能开始下一轮。遇到真正的 BitLocker 恢复界面，由有权人员本地处理，不关闭加密、不清除 TPM，也不把密钥发到聊天。
4. **扫描结果单独验收。** 用同一轮的「保护历史记录」及有权人员可见的 Defender Operational 日志核对执行、检测和实际处置。[事件 2030](https://learn.microsoft.com/zh-cn/defender-endpoint/troubleshoot-microsoft-defender-antivirus#event-id-2030)仅表明安排下次重启运行，不是完成。没有本轮完成证据就写「扫描未确认」；即使 BitLocker 已恢复，也不改这一结论。若退出时扫描可能仍排在下次重启，保护开启不表示排程已撤销；标明「下次重启风险待核实」，交由在场技术人员按微软支持路径核对，不为查证触发重启、不自行改注册表。没有检出不等于完全干净。

官方依据：[Defender 脱机扫描的前置条件与结果](https://learn.microsoft.com/zh-cn/defender-endpoint/microsoft-defender-offline)、[Windows 设备加密（含家庭版）](https://support.microsoft.com/en-us/windows/security/encryption/device-encryption-in-windows)、[BitLocker 挂起的影响、期限与恢复](https://learn.microsoft.com/en-us/powershell/module/bitlocker/suspend-bitlocker?view=windowsserver2025-ps)、[查找对应恢复密钥](https://support.microsoft.com/windows/find-your-bitlocker-recovery-key-6b71ad27-0b89-ea08-f143-056f5ab347d6)。

## 干净启动：有限的冲突试验

常规只读证据指向第三方后台冲突、能安全复现，且有管理权限、停用范围和重启授权时才考虑。按[微软干净启动说明](https://support.microsoft.com/zh-cn/windows/experience/startup-boot/how-to-perform-a-clean-boot-in-windows)先隐藏 Microsoft 服务；这不保证其余项都能停。记录启动项、服务原状态及必要依赖，只试验确认可停的第三方项；不关闭防护、加密、远控、输入设备或组织必要服务，不修改高级引导选项。预先商定在场接手和失联后恢复；停用后即使试验中断，仍须按基线由有权人员恢复、复核功能，不把原本禁用的都打开。无改善不能判硬件坏，干净启动状态也不作为优化保留。受管电脑由 IT 判断。

## 系统组件修复：先读结果，再决定下一步

适用于已看到组件损坏或系统功能异常的证据，不用于广告通知、单独磁盘高占用、一般卡顿或物理磁盘故障。排除未处置的高优先级风险，个人机确认健康存储、保存工作、具备备份与可接受的恢复计划，组织机由 IT 处理。微软标准路径（授权后、管理员命令提示符）：

1. 修复正在运行的 Windows 组件存储：

   ```bat
   DISM.exe /Online /Cleanup-Image /RestoreHealth
   ```

   **只有明确报告「操作成功完成」才继续。** 失败或结果不明，停止这一流程，保留精确错误码和经授权脱敏的日志。默认修复源通常是 Windows Update（受策略约束）；有源或网络问题时交有权人员核对与目标系统兼容的官方修复源，不连回隔离网络、不从论坛下载 DLL、不循环重跑。
2. DISM 成功且下一步仍在授权范围内，才检查和修复受保护的系统文件：

   ```bat
   sfc /scannow
   ```

   区分未发现完整性问题、成功修复、仍有无法修复项、未完成等结果。不能把到 100% 当成修好；回到原来发生故障的任务复测，失败则记录证据并升级。

参考：[微软 SFC 指南](https://support.microsoft.com/en-us/windows/experience/backup-recovery/using-system-file-checker-in-windows)、[微软：配置 Windows 修复源](https://learn.microsoft.com/en-za/windows-hardware/manufacture/desktop/configure-a-windows-repair-source?view=windows-11)。

## 恢复方式：先确认要保留什么

在任何可能覆盖数据或让系统无法启动的步骤前，确认授权、对象、版本、加密和对应密钥可取回、现场接手人及独立备份。抽验能从副本恢复关键文件；核对聊天／邮件、本地项目、虚拟机、书签、密码管理器恢复路径、证书、许可证和离线资料。没有通用撤销：先明确失败时用已验证的备份／启动恢复途径还是交 IT／厂商；条件缺失就取消，不能用还原点当数据备份。

**判断恢复项是否可用。** 仅在符合主流程且会影响下一步时，通过「设置 → 系统 → 关于」和 Windows Update 已安装的更新历史只读核对版别、版本、OS 内部版本、架构，以及更新管理状态；不用用户提交设备 ID、产品 ID 或密钥。微软对「使用 Windows 更新修复问题」的[现行功能说明](https://support.microsoft.com/en-us/windows/deployment/install-upgrade/fix-issues-by-reinstalling-the-current-version-of-windows)和[带门槛说明的官方页面存档](https://web.archive.org/web/20251213234016/https://support.microsoft.com/de-de/windows/beheben-von-problemen-durch-erneutes-installieren-der-aktuellen-version-von-windows-497ac6da-7cac-4641-82a5-f50398d879a0)给出：Windows 11 2022 年度更新（22H2）或较新版本，且有 2024 年 2 月可选更新或较新更新；更新受组织管理（如 Autopatch、更新部署服务或相关更新策略）的设备可能不提供此项。这是入口条件，不代表旧版仍有安全支持；以实际入口、当前微软支持及审批为准。不因入口缺失改变策略、安装额外更新或改用破坏性方案。

| 方案 | 何时考虑和必须停下的情况 |
|---|---|
| 回退单项更改 | 与已知驱动、应用、扩展或设置的近期更改对应时，优先回到已知可信状态。先记录原／目标版本、来源与回退路径。安全处置不套用「无效全部撤回」。 |
| 系统还原 | 确有可用还原点且故障与系统配置变更有关；它可能撤销还原点之后的应用、驱动和设置。不是备份，不把它当成感染清除。 |
| 通过 Windows Update 修复当前版本 | 只在系统可用、健康非隔离、证据指向组件／更新问题、满足上文且 Windows 11「设置 → 系统 → 恢复」有该入口时评估。它重装同版本、修复系统文件与组件，设计为保留应用、文件、设置，不是功能升级或入侵清除。先验备份、加密恢复准备、可用空间、持续供电及联网，单独取得重启授权；不默认自动重启，不为此重连隔离机。 |
| 安装介质就地修复 | Windows 能启动且有组件故障，目标是在受支持条件下保留应用和资料。确认官方介质与当前版本、版别、语言、架构兼容，核对供电、空间、备份及重启安排；从**当前 Windows 内**启动介质的安装程序，不从 U 盘引导走干净安装。如果预期保留应用和资料，在最终确认页没有「保留个人文件和应用」或摘要与预期不符，**取消**；不自动选「仅保留文件」「不保留」或改走重置。两种修复方式都不能保证清除入侵。 |
| 重置「保留我的文件」 | 常规修复无效且同意重新布置；它保留个人文件，但会移除应用和设置，不可当作备份或安全清除。若向导有「恢复预安装的应用」且开启，可能重新应用 PC 厂商自定义，已确认的 OEM 应用回来不独立证明入侵；核对原向导及应用身份，不为验证再重置。先验独立备份及向导。重置中可能暂时黑屏或自动重启，不因短时黑屏手动打断；超出商定窗口且结果不明时交现场技术人员。见[微软：重置电脑](https://support.microsoft.com/en-us/windows/experience/backup-recovery/reset-your-pc)及[重置选项说明的官方存档](https://web.archive.org/web/20250303213820/https://support.microsoft.com/en-us/windows/reset-your-pc-0ef73740-b927-549b-b7c9-e6f2b48d275e)。 |
| 官方介质干净安装 | 需重建且已办妥账号止损、证据、备份与授权。明确目标盘、版本和不可逆范围，恢复已验证的可信资料与官方应用，不整套导回旧浏览器、脚本、不明安装包或带宏文件。计划安装前若仍在处理入侵或疑盘，先由专业人员保全；受管设备交 IT。 |

恢复后分别验证原故障、资料恢复、授权应用、联网／打印／同步和安全保护，再分批恢复可信配置。曾隔离的设备由应急接手方明确准许并管理重连，不能为联网功能验收而提前重连。稳定后定期抽验备份，重要资料有不长期挂载的独立副本；恢复密钥由本人或 IT 安全保管。不把一次启动、空白保护历史或未覆盖原周期当作结案。参见[微软：安装介质重装](https://support.microsoft.com/en-us/windows/deployment/install-upgrade/reinstall-windows-with-the-installation-media)、[微软：恢复选项](https://support.microsoft.com/en-us/windows/experience/backup-recovery/recovery-options-in-windows)、[CISA：恢复与重新联网](https://www.cisa.gov/stopransomware/ransomware-guide)。
