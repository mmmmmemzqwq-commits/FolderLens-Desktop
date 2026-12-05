# FolderLens · 桌面集成 6（Phase 6.3C）

Windows 11 x64 · 文件版本 **4.2.7.6** · 产品版本 **4.2.7-preview.6.desktop.6**。便携版完整解压到较短路径（如 `D:\FolderLens`），双击 **FolderLens.exe**。安装版默认仅限当前用户，可选所有用户；两版使用同一应用载荷。原五个工具无需 API。

默认包内置 .NET 10，仍需 [Edge WebView2 Evergreen Runtime](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution)。若无法启动，原生恢复窗口会提示原因，并提供复制诊断、打开数据目录与微软官方帮助。

本候选保留 P2-02 数据根，不迁移更早的独立版本。安装器最低 Windows 构建 22000；应用内按软件采集速率需要 22621，采集不可用时仍可查看 TCP 连接数。未进行 Win10 真机验证，不宣称支持 Win10。

「设置 → 检查更新」只在点击后检查，未配置官方源时显示未配置；不会自动下载或安装。「外观」可选择系统、浅色或深色；「容量显示单位」默认按 Windows 的 1024 进制，可切换十进制。外观、显示单位和窗口位置会保存。

## 首页

打开后显示固定磁盘容量、物理内存和 Windows 版本。读不到的值显示「未知」，不会自动扫描文件或检测系统健康。点盘符只会填入扫描位置；「开机慢」入口只筛选已开启的启动项。磁盘、启动项和网络详情可显示常见名称的解释，仍以实际路径、发布者和核验结果为准。

## 网络占用

可按进程名或 PID 筛选、按收发速率、累计量或已建立的 TCP 连接排序。累计从各进程的已核验采样起点算起，PID 复用或采样中断会重新建立基线。网卡下拉只切换当前上下行速率和趋势的统计范围，不改变进程采样；无样本显示「未知」。

- **为所有用户安装（需要查看各软件实时网速时推荐）：**默认装到受管理员保护的本机 Program Files。也可在安装向导中确认其他固定盘上受管理员保护的目录；普通权限下，这种安装不提供需受保护 Program Files 的进程实时网速采集与 WinSxS 报告回读。安装成功不等于获得速率，仍须手动开启并确认只读采集。
- **仅为当前用户安装（默认）：**不需要管理员权限。普通权限无法采集速率时，可在「TCP 连接」模式查看已建立连接数，进程速率显示「未知」。进入该视图时，若只读预检已确认安装位置不符合要求，直接显示切换建议，不提示启用也不弹 UAC。

普通启动不提权。暂停、离页或退出停止采样。没有限速、断网或结束进程操作。

## 开机启动与软件卸载

- **开机启动：**可搜索并按来源、状态筛选。经典 Run 项沿用原权限与回读规则，不提权。只有身份和权限已核验的普通第三方服务及计划任务可在警告确认后更改；整个 `\Microsoft\` 任务目录、系统、安全、沙箱及未能核验的项目没有应用内修改入口。服务改为手动不会停止正在运行的服务；Windows 状态读回确认后，恢复记录保留在本版本数据目录，重启后仍会重新核对服务身份。
- **软件卸载：**可按桌面软件／商店应用筛选。直启按所选登记复核，不按软件名称匹配。需要管理员权限的厂商卸载程序，仅在机器级登记、数字签名和安装树访问权限均通过核验时才直接交给 Windows 授权，也适用于具备相同保护的其他固定 NTFS 盘。确认前可查看路径、参数、签名及非默认目录提醒。
- **备用与结果检查：**详情的「登记安装位置」只展示规范本地路径，不扫描目录。缺安装位置时，可核对位于版本子目录、签名证书相同的主程序。Windows 单项卸载遇同名时须有至少两项明确元数据匹配（安装路径、发布者、版本）并能排除竞争候选；不能区分时保留 Windows 应用列表。签名不替代目录保护，静默参数（含 `--force-uninstall`）和脚本宿主不会执行。提交不代表卸载成功，可用「检查卸载结果」核对原登记或应用包。

## 深度清理

- **日常与软件清理：**点「一键扫描」同时查看缓存、旧安装包和回收站统计，不清理也不默认勾选。缓存分类默认折叠，只按需展开明细；「勾选全部低风险推荐项」不选择手动确认项。可筛选不限天数、1、3 或 7 天未写入，默认 1 天；用户 Temp 和崩溃转储至少保留一天。Chrome／Edge 各最多查看 32 个标准配置，只看白名单缓存；浏览器或相关软件运行时不暂存其占用缓存，着色器和 Windows 缩略图按文件判断是否占用。npm／pip 下载缓存仍为中风险。
- **下载目录旧安装包：**只查看当前用户固定本机「下载」目录的第一层，不跟随链接或云位置。列出超过 30 天未修改的 `.exe`、`.msi`、`.msix`、`.iso`、`.cab`；最多列 200 项，每次可明确选中最多 64 项。确认后只移入 Windows 回收站，可在清空前还原。
- **回收站：**在「日常与软件清理」查看总项数与估算体积；未知不当成零。清空不可还原，需要网页及 Windows 原生确认，两处默认「取消」。完成后重读统计，单列系统盘可用空间净变化；净变化不等于本次释放的体积。
- **系统深度瘦身：**进入后自动读取无需 UAC 的 CompactOS、休眠文件、电池和更新缓存估算；不会自动运行 DISM 或修改系统。WinSxS 分析仍需显式确认。已提权进程直接捕获固定 DISM 分析报告；普通权限只允许在已核验、受保护的全用户安装中启动单用途授权分析子模式。安装安全核验未通过时，明确说明没有请求 UAC，并给出受保护安装或可信管理员运行的选择。DISM 清理及其他变更保持固定 Windows 工具与原生确认，不使用 `/ResetBase`。
- **系统维护结果：**执行后读取压缩或休眠实际状态；DISM 清理后将旧分析作废，不自动再次提权。仅解析本次有界分析报告，不读取共享日志来猜结果。两次容量读数来自同一已核验系统盘时才显示精确净变化；取消等待不会结束 Windows 工具或自动重试。
- **更新与传递优化：**只读统计传递优化和 Windows 更新下载缓存。需要处理时可打开 Windows 存储感知；不强行停止更新，也不直接处理 Windows Installer、DriverStore 或注册表。
- **大户专治指引：**点「查看微信与 QQ 占用」后才统计固定本机「文档」下的指定目录，整次最多等待 15 秒，每个目录目标最多读取 100,000 项和 8,192 个目录。超时或达到上限会保留已核验的体积下限；未完成路径复核不提供磁盘跳转。不读文件内容、不删，不计入可清理体积。
- **暂存区与记录：**暂存可还原，不会释放空间。暂存结果提供直达清单入口；确认无异常后，在清单中勾选并另行确认永久删除。每次最多 3500 项；还原遇到同名文件时跳过，永久删除后单列磁盘可用空间净变化。

休眠文件大小仅读元数据，模式由 Windows 电源能力回读核对。检测到电池时，关闭或精简前应谨慎；精简模式只支持快速启动。系统工具须在已核验的 x64 Windows `C:\Windows\System32`，不符合时不启动。详见微软的 [WinSxS 清理](https://learn.microsoft.com/windows-hardware/manufacture/desktop/clean-up-the-winsxs-folder?view=windows-11)、[CompactOS](https://learn.microsoft.com/windows-server/administration/windows-commands/compact) 和 [PowerCfg](https://learn.microsoft.com/windows-hardware/design/device-experiences/powercfg-command-line-options?view=windows-11) 说明。

**AI 风险判别：**配置 AI 后，无需开启自主诊断。勾选日常清理项目、选择「AI 判别系统项」，或从风险详情发起单条解读。只需在页面确认一次；最多发送 20 项脱敏元信息，不发送路径或文件内容，也不执行清理。兼容 JSON 代码围栏及 `items`／`results` 包装。模型不能降低本机风险等级；单条建议不合规时只回退该条，不自动重试。结果在当前会话按项目与配置修订缓存。取消等待不能撤回已发出的请求。

本轮不重打既有安装包，旧包与数据目录保持不变。

## 磁盘占用

点首页盘符，或磁盘页的盘符、下载、桌面、文档快捷入口，都只填路径。未扫描时，卡片显示待扫描路径；若不是系统盘根目录，点击「扫描此位置」才扫描，也可明确改扫系统盘。不可核验的本机目录不会列入快捷位置。在原生目录选择器中确认会直接开始扫描。排行显示当前目录已统计字节的占比，可按名称和最低体积筛选；大文件排行和类型分布以本次根目录扫描为准。「查看所在位置」只定位，不运行文件。缓存页面会标注来源；怀疑文件已变化时，点「刷新当前目录」或重扫。统计不完整显示「至少」，不可读显示「未知」。切换显示单位不重新扫描，也不改变精确字节和差值。

保存快照后，可在「和上次比」选同一目录的历史时间点。每个路径最多 3 份，总计最多 12 份；删除快照不会删除扫描目录的文件。本候选仍可读取同一 P2-02 数据目录中的快照和兼容暂存记录。P2-02 之前独立目录中的数据不导入；请用对应版本还原。自 Phase 3 起新增的 Chrome／Edge v3 暂存记录需要支持 v3 的版本还原。

## 设置中心

「常规与显示」管理外观和容量单位；「软件更新与关于」显示当前版本，可手动检查更新并打开本机数据目录。

在 **设置 → AI 助手配置** 选择服务商预设或手填 **Base URL**、**模型 ID**、**API Key**。云端预设填入可编辑的推荐模型；选预设和保存都不发请求。不知道模型 ID 时，可先留空模型保存接口地址和 Key，再手动确认 **获取模型列表**。列表只从该接口查询模型 ID，不发送对话；选中模型后仍需保存。模型未保存时不能测试或在线问答；本机回环服务没有鉴权可不填 Key。

- **云服务**：使用服务商给的 HTTPS 地址。比如 DeepSeek 的 Chat Completions 使用 `https://api.deepseek.com`；模型 ID 以你能用的模型为准。[DeepSeek 官方接口示例](https://api-docs.deepseek.com/)
- **本机服务**：例如已运行的 Ollama 可填 `http://localhost:11434/v1`，模型 ID 填本机已安装的模型。[Ollama 兼容接口说明](https://docs.ollama.com/api/openai-compatibility)
- 使用 Chat Completions，不是服务商登录页面。路径按填写值保留并接 `/chat/completions`；也可直接粘贴该完整端点。API Key 不在界面回填；更换接口地址不沿用旧 Key。配置保存在当前用户的 `%LOCALAPPDATA%\FolderLens-Desktop-Pilot6-P2-02\ai-provider.bin`，[Windows DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata) 加密整个配置。移除本机配置不会撤销服务商签发的 Key。

## AI 优化能做什么

自主诊断默认用非流式工具请求。OpenAI 官方地址的推理模型自动走 Responses；第三方网关默认走 Chat Completions，可在确认兼容后保存协议偏好。切换协议不影响普通对话或清理风险判别。遇到工具协议冲突时提示切换，不自动重试。模型发现最多列 300 项，账号支持的模型以服务商返回为准。

选 **AI 优化**，描述电脑何时变慢、看到什么，或先点示例编辑。助手按内置 Windows 排查 Skill 分流，一轮聚焦一个下一步，可以追问。比如输入「磁盘空间快用完了，哪个文件夹占用最多？」：相关的正常回复下可**手动打开磁盘占用**；只是打开页面，不会自动扫描或把扫描结果发给模型。

未配置 API 时，普通问题可获得三步本地建议，不检测设备、不改动系统。在线问答发送问题及允许的对话上下文，支持流式预览和基础 Markdown；流式请求收到普通 JSON 时直接解析，不重发。高危现象和疑似凭据先在本机分流。会话只驻留在窗口内存；换地址或移除配置会清空在线会话。取消等待不会撤回服务商已收到的内容。

- **隐私模式（默认）：**不自动读取本机。需要本机事实时，手动勾选摘要，预览脱敏原文并确认后发送。本模式的磁盘、启动项、软件和网络只复用本窗口已经取得的结果；基础系统摘要只在预览时读取。摘要最多 8 KiB，不沿用到下一轮。
- **自主诊断（只读）：**从「AI 优化」顶栏或「设置 → AI 助手配置」切换。开启自主诊断或取消名称遮盖，要先核对当前接口，再确认 Windows 原生提示。发送问题后，AI 可按需查看磁盘和目录体积、临时文件、启动、软件、进程及网络概况，元数据发往当前保存的接口。默认遮盖用户名、电脑名；常见凭据和已保存 Key 始终拦截。不读文件内容，不执行 Shell、清理、卸载或任何系统修改。更换接口或清除配置撤销此授权。
- **只读记录：**回复区显示当前查看的项目，完成后可展开脱敏参数和读取状态。每轮最多 6 次工具调用和 4 次模型请求；服务不接受工具调用时，请切回隐私模式手动附带摘要，或换用支持工具调用的模型。

## 打包与复验

- [Phase 6C 历史试用说明](docs/Pilot6-Phase6C-试用说明.txt) · [Phase 5B 历史验收](docs/Pilot6-Phase5B-验收.md)
- [Phase 5A 原生验收](docs/Pilot6-Phase5A-验收.md) · [Phase 4.1 历史验收](docs/Pilot6-Phase4.1-验收.md)
- [Phase 4（P2）历史验收](docs/Pilot6-Phase4-P2-验收.md)
- [Phase 3（P1）历史验收](docs/Pilot6-Phase3-P1-验收.md)
- [Phase 2（P1）验收](docs/Pilot6-Phase2-P1-验收.md)
- [Phase 1（P0）验收](docs/Pilot6-Phase1-P0-验收.md)
- [P2-02 试用说明](docs/Pilot6-P2-02-试用说明.txt) · [P2-02 验收](docs/Pilot6-P2-02-验收.md) · [源码逐文件清单](tools/Pilot6-source-files.txt)
- [P2-01 基线验收](docs/Pilot6-P2-01-验收.md)
- [P1-04 基线验收](docs/Pilot6-P1-04-验收.md)
- [P1-03 基线验收](docs/Pilot6-P1-03-验收.md)
- [P1-02 基线验收](docs/Pilot6-P1-02-验收.md) · [P1-01 基线验收](docs/Pilot6-P1-01-验收.md) · [P0-02 基线验收](docs/Pilot6-P0-02-验收.md) · [P0-01 基线验收](docs/Pilot6-验收.md) · [Pilot5 历史验收](docs/Pilot5-验收.md)
- 默认包不含试用样本。用 `-IncludeSamples` 额外打入样本；`-FrameworkDependent` 生成需安装 x64 .NET 10 Desktop Runtime 的极简包。打包时如未缓存标准 SDK 运行时包且没有指定正式 NuGet 源，使用本机同版 .NET 10 的精简应用本地运行时；不修改系统运行时，不使用 IL 裁剪。

Windows x64、PowerShell 7、Node、.NET 10 x64 SDK/桌面运行时：

```powershell
npm.cmd --prefix web ci --prefer-offline --no-audit --no-fund
npm.cmd --prefix web run typecheck
npm.cmd --prefix web run build:desktop
npm.cmd --prefix web test
npm.cmd --prefix web run test:desktop:browser
./tests/Invoke-Pilot6Core.ps1
$out = (& ./tools/Publish-DesktopPilot.ps1 | Select-Object -Last 1)
./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"
./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out
```

核心门禁会运行浏览器回归。两块可用 NTFS 卷时，核心脚本可加 `-CrossVolumeTestParent <第二卷上的夹具父目录>`，覆盖实际跨卷路径；不提供时不能声称做过跨卷实测。

继续打包本地验证用的未签名安装器与源码：

```powershell
./tools/Build-Installer.ps1 -PayloadDirectory $out -PortableArchive "$out.zip" -IsccPath $iscc -SignMode None
./tests/Invoke-InstallerFixture.ps1 -PayloadDirectory $out -IsccPath $iscc
$source = (& ./tools/Compress-PilotSource.ps1 -OutputFile "release/FolderLens-Desktop-Pilot6-Phase6.1D-source.zip")
./tools/Test-PilotArchive.ps1 -Kind Source -Archive $source -ReferenceDirectory (Get-Location).Path
```

安装器需要 [Inno Setup](https://jrsoftware.org/isinfo.php) 的 `ISCC.exe`（也可用 `-IsccPath` 指定）；运行安装器夹具前，将 `$iscc` 设为官方已签名编译器的路径。发布目录里的 `checksums.sha256` 覆盖正式便携 ZIP 和安装 EXE；`payload.sha256` 是共用载荷清单。没有发布证书时，生成的包没有发布者签名。

有证书时，用 `Publish-DesktopPilot.ps1 -NoArchive` 构建源载荷，再用 `Build-Installer.ps1 -PayloadDirectory $out` 生成两包，**不要**传已经做好的便携 ZIP。用一种签名配置：`FOLDERLENS_SIGN_PFX`（密码从 CI 密钥输入 `FOLDERLENS_SIGN_PFX_PASSWORD`）、`FOLDERLENS_SIGN_THUMBPRINT`（当前用户 `My` 证书存储或可用的硬件 Token），或 `FOLDERLENS_SIGN_AZURE_DLIB` 和 `FOLDERLENS_SIGN_AZURE_METADATA`。签名前先配置对应供应商；流水线会用 [SignTool / RFC 3161](https://learn.microsoft.com/en-us/windows/win32/seccrypto/time-stamping-authenticode-signatures) 验签并对最终产物计算哈希。共享 CI 宜使用证书存储或托管签名，不使用会把密码短暂传给子进程的 PFX 方式。

有正式更新服务时，用 `Publish-DesktopPilot.ps1` 的 `-UpdateManifestUrl` 与 `-ReleasePageUrl` 同时指定正式 HTTPS 地址。接口返回 UTF-8 `application/json`，只包含 `version`（例如 `4.2.7-preview.6`）和纯文本 `notes`，不返回下载或发布页地址。默认构建不配置这两个参数。

正式包回归先逐文件核验 ZIP，再从新目录解压运行；回归面向未配置更新源的构建，AI 和更新夹具只连接本机测试服务。
