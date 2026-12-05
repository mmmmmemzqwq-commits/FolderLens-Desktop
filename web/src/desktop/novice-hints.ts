/** Familiar Windows names, not a verdict about the item being viewed. No I/O. */
export const NOVICE_HINT_NOTICE = "常见名称参考，请结合实际路径与发布者判断";

export type NoviceHint = Readonly<{ title: string; description: string; caution: string }>;

const hint = (title: string, description: string, caution: string): NoviceHint =>
  Object.freeze({ title, description, caution });
const systemItem = "系统可能依赖这个项目，不要手动删除。";
const softwareFolder = "不要整目录删除；如需移除软件，先查看「软件卸载」。";
const personalFolder = "先看文件内容和用途，不要只按大小删除。";

type Kind = "file" | "folder";
type DiskHintEntry = readonly [Kind, NoviceHint];
const folder = (title: string, description: string, caution: string): DiskHintEntry => ["folder", hint(title, description, caution)];
const file = (title: string, description: string): DiskHintEntry => ["file", hint(title, description, systemItem)];

const driveHints = new Map<string, DiskHintEntry>([
  ["windows", folder("Windows 系统目录", "Windows 自己运行所需的文件和组件通常在这里。", systemItem)],
  ["program files", folder("已安装的软件", "许多应用的程序文件通常放在这里。", softwareFolder)],
  ["program files (x86)", folder("已安装的软件（32 位）", "这里通常存放较旧的 32 位应用。", softwareFolder)],
  ["programdata", folder("软件共用数据", "多个账户共用的软件设置、安装数据或缓存通常在这里。", "不清楚是哪一个软件用的，先不要删除。")],
  ["users", folder("用户资料总目录", "每个 Windows 账户的个人文件与应用数据通常在这个目录下分开存放。", "不要删除其他用户的资料或整个目录。")],
  ["$recycle.bin", folder("回收站数据", "这个盘的 Windows 回收站通常把删除后可恢复的文件暂存在这里。", "如需核对，请在 Windows 回收站查看，不手动删整个目录。")],
  ["system volume information", folder("Windows 磁盘管理数据", "Windows 可能在这里保存还原点、索引或其他卷级数据。", systemItem)],
  ["recovery", folder("Windows 恢复资料", "可能存有 Windows 修复和恢复环境所需的资料。", systemItem)],
  ["windows.old", folder("升级前的 Windows 文件", "升级留下的旧系统文件可能用于回退，也可能含有旧个人文件。", "先确认资料和回退需求；如需清理，用 Windows 存储设置。")],
  ["perflogs", folder("系统性能记录", "Windows 性能诊断可能把记录放在这里。", "有故障正在排查时，先留着这些记录。")],
  ["hiberfil.sys", file("Windows 休眠文件", "休眠或快速启动时保存系统状态，占用可能比较大。")],
  ["pagefile.sys", file("Windows 分页文件", "通常为虚拟内存提供磁盘空间，不是普通的临时文件。")],
  ["swapfile.sys", file("Windows 交换文件", "Windows 管理部分应用内存时可能用到它。")],
  ["bootmgr", file("Windows 启动文件", "负责引导 Windows 的组件之一。")],
]);

const profileHints = new Map<string, DiskHintEntry>([
  ["downloads", folder("下载", "从浏览器或其他应用下载的文件常在这里。", personalFolder)],
  ["desktop", folder("桌面", "Windows 桌面上显示的部分文件通常实际保存在这里。", personalFolder)],
  ["documents", folder("文档", "个人文档和部分应用的数据通常保存在这里。", personalFolder)],
  ["appdata", folder("应用数据", "可能同时存有缓存、聊天数据、游戏存档和应用配置。", "不要整个删除；先进入内层核对是哪一个应用的数据。")],
  ["pictures", folder("图片", "照片、截图和部分应用保存的图片常在这里。", personalFolder)],
  ["videos", folder("视频", "录屏、视频和部分应用导出的文件常在这里。", personalFolder)],
  ["music", folder("音乐", "本地音乐、录音和播放软件的资料可能在这里。", personalFolder)],
  ["saved games", folder("游戏存档", "部分游戏在这里保存本地进度。", "先确认是否有备份或云同步，不要整目录删除。")],
  ["favorites", folder("收藏夹", "部分浏览器或较旧应用可能把收藏链接保存在这里。", personalFolder)],
]);

// Plain ASCII case folding for known Windows labels; do not turn visually similar
// Unicode glyphs, whitespace, commands or path spellings into a known basename.
const fold = (name: string) => name.replace(/[A-Z]/g, c => c.toLowerCase());
const validSegment = (value: string) => value.length > 0 && value.length <= 255 &&
  !/^[.]{1,2}$|[. ]$|[\\/:"<>|?*\x00-\x1f\x7f]/u.test(value) &&
  !/^(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³])(?:\.|$)/i.test(value);

function localPath(path: string, parent: boolean): string[] | null {
  if (typeof path !== "string" || path.length > 2048 || !/^[A-Za-z]:\\/u.test(path)) return null;
  if (path.length === 3) return [fold(path.slice(0, 2))];
  const tail = parent && path.endsWith("\\") ? path.slice(3, -1) : path.slice(3);
  const parts = tail.split("\\");
  return parts.every(validSegment) ? [fold(path.slice(0, 2)), ...parts.map(fold)] : null;
}

/** Both the reported row path and the currently displayed parent must agree. */
export function diskNoviceHint(row: { name: string; kind: Kind; fullPath: string }, parentPath: string): NoviceHint | null {
  if (typeof row.name !== "string" || !validSegment(row.name)) return null;
  const path = localPath(row.fullPath, false), parent = localPath(parentPath, true);
  const key = fold(row.name);
  if (!path || !parent || path.length !== parent.length + 1 ||
    !parent.every((segment, index) => segment === path[index]) || path.at(-1) !== key)
    return null;
  const match = parent.length === 1 ? driveHints.get(key) :
    parent.length === 3 && parent[1] === "users" ? profileHints.get(key) : undefined;
  return match?.[0] === row.kind ? match[1] : null;
}

const processes = new Map<string, NoviceHint>();
const core = "Windows 核心项，不建议关闭。";
const feature = "Windows 功能项，不认识时先保留。";
const app = "常用工具，可按需要决定是否随开机启动。";
function names(aliases: readonly string[], title: string, description: string, caution: string) {
  const value = hint(title, description, caution);
  for (const name of aliases) processes.set(fold(name), value);
}

names(["System"], "Windows 系统", "代表 Windows 内核及部分系统活动。", core);
names(["explorer.exe"], "Windows 资源管理器", "负责文件窗口、桌面和任务栏的一部分界面。", core);
names(["svchost.exe"], "Windows 服务宿主", "同一个名称可承载不同系统服务，所以看到多个同名项很常见。", core);
names(["lsass.exe"], "Windows 登录安全服务", "参与登录身份和安全凭据的核对。", core);
names(["services.exe"], "Windows 服务管理", "负责启动和管理系统服务。", core);
names(["wininit.exe"], "Windows 会话初始化", "在 Windows 启动时准备系统环境。", core);
names(["winlogon.exe"], "Windows 登录管理", "参与登录、锁屏和退出会话。", core);
names(["csrss.exe"], "Windows 会话组件", "为本机 Windows 会话提供底层支持。", core);
names(["smss.exe"], "Windows 会话管理", "系统启动时负责建立 Windows 会话。", core);
names(["dwm.exe"], "桌面窗口管理", "负责合成桌面上的各个窗口并显示画面。", core);
names(["taskhostw.exe"], "Windows 后台任务宿主", "可能承载多个系统任务或应用任务。", feature);
names(["RuntimeBroker.exe"], "Windows 应用权限中介", "帮助 Windows 应用处理通知等权限。", feature);
names(["SearchHost.exe", "SearchApp.exe"], "Windows 搜索界面", "负责开始菜单等地方的搜索界面。", feature);
names(["SearchIndexer.exe", "Windows Search", "WSearch"], "Windows 搜索索引", "建立索引，让查找本机资料更快。", feature);
names(["StartMenuExperienceHost.exe"], "开始菜单", "提供 Windows 开始菜单界面。", feature);
names(["ShellExperienceHost.exe"], "Windows 界面组件", "负责 Windows 外壳的部分图形效果和交互。", feature);
names(["MsMpEng.exe", "Windows Defender", "Microsoft Defender Antivirus Service", "WinDefend"], "Microsoft Defender 防护", "参与 Windows 的恶意软件检查与防护。", core);
names(["NisSrv.exe", "WdNisSvc"], "Defender 网络检查", "为 Microsoft Defender 提供网络流量检查功能。", core);
names(["SecurityHealthSystray", "SecurityHealthSystray.exe", "Windows Security notification icon"], "Windows 安全中心图标", "显示通知区域的安全状态图标，不等同于整套防护。", feature);
names(["SecurityHealthService.exe", "SecurityHealthService", "Windows Security Service"], "Windows 安全状态服务", "汇总 Windows 安全中心的状态。", feature);
names(["WmiPrvSE.exe", "Winmgmt"], "Windows 管理信息", "向部分系统工具提供设备和运行状态信息。", feature);
names(["audiodg.exe"], "Windows 音频处理", "处理应用的音频和部分声音效果。", feature);
names(["spoolsv.exe", "Print Spooler", "Spooler", "打印后台处理程序"], "Windows 打印队列", "管理等待打印的任务。", feature);
names(["ctfmon.exe"], "Windows 输入服务", "帮助输入法和文本输入功能运行。", feature);
names(["conhost.exe"], "Windows 控制台宿主", "为需要控制台的程序提供窗口。", feature);
names(["fontdrvhost.exe"], "Windows 字体处理", "为应用处理并绘制字体。", feature);
names(["sihost.exe"], "Windows 外壳基础组件", "支持桌面外壳的部分图形和交互功能。", feature);
names(["backgroundTaskHost.exe"], "Windows 后台任务", "可承载应用安排的后台任务。", feature);
names(["UserOOBEBroker.exe"], "Windows 初次设置组件", "协助处理首次设置和部分欢迎体验。", feature);
names(["TiWorker.exe"], "Windows 更新组件维护", "安装、整理 Windows 更新相关组件。", feature);
names(["TrustedInstaller.exe", "TrustedInstaller", "Windows Modules Installer"], "Windows 模块安装服务", "维护 Windows 自带组件和一些更新文件。", feature);
names(["CompatTelRunner.exe"], "Windows 兼容性评估", "用于收集本机软件兼容性信息以评估更新。", feature);
names(["Delivery Optimization", "DoSvc", "传递优化"], "Windows 传递优化", "帮助分发 Windows 更新和应用商店内容；可能在后台传输数据。", feature);
names(["Windows Update", "wuauserv"], "Windows 更新", "用来检查、下载或安装 Windows 更新。", feature);
names(["Background Intelligent Transfer Service", "BITS", "后台智能传输服务"], "Windows 后台传输", "帮助 Windows 更新和部分应用在后台传输文件。", feature);
names(["Task Scheduler", "Schedule", "任务计划程序"], "Windows 任务计划程序", "在设定时间或触发条件下启动系统或应用的任务。", feature);
names(["OneDrive", "OneDrive.exe", "Microsoft OneDrive"], "微软 OneDrive", "把所选文件在本机和 OneDrive 账户之间同步。", app);
names(["GoogleDriveFS.exe", "Google Drive"], "Google Drive 云端硬盘", "用于在本机同步或访问 Google Drive 文件。", app);
names(["Dropbox.exe", "Dropbox"], "Dropbox", "同步 Dropbox 文件，通常会在后台运行。", app);
names(["msedge.exe", "Microsoft Edge"], "微软 Edge 浏览器", "用于浏览网页；部分浏览器功能也可能在后台运行。", app);
names(["msedgewebview2.exe", "Microsoft Edge WebView2"], "Edge 网页界面组件", "让桌面应用显示内嵌网页；不一定是你打开了 Edge。", feature);
names(["chrome.exe", "Google Chrome"], "谷歌 Chrome 浏览器", "访问网页；网页、扩展或浏览器后台任务都可能使用网络。", app);
names(["firefox.exe", "Mozilla Firefox"], "Firefox 浏览器", "用于浏览网页，也可能安装更新或同步浏览数据。", app);
names(["opera.exe", "Opera Browser"], "Opera 浏览器", "用于浏览网页；可能有多个浏览器进程。", app);
names(["brave.exe", "Brave Browser"], "Brave 浏览器", "用于浏览网页；标签页及扩展可能分别运行。", app);
names(["WeChat.exe", "Weixin.exe", "WeChat", "微信"], "微信", "消息、文件传输或同步时可能使用网络。", app);
names(["QQ.exe", "QQ", "腾讯 QQ"], "腾讯 QQ", "用于聊天和文件收发。", app);
names(["Teams.exe", "ms-teams.exe", "Microsoft Teams"], "Microsoft Teams", "聊天、会议和文件同步都可能产生网络活动。", app);
names(["slack.exe", "Slack"], "Slack", "工作消息和文件同步工具。", app);
names(["discord.exe", "Discord"], "Discord", "聊天、语音或视频工具。", app);
names(["steam.exe", "Steam"], "Steam 游戏平台", "用于下载、更新和启动游戏，后台下载可能占网速。", app);
names(["steamwebhelper.exe"], "Steam 界面助手", "为 Steam 商店或游戏库加载网页界面。", app);
names(["EpicGamesLauncher.exe", "Epic Games Launcher"], "Epic 游戏平台", "用于管理和下载 Epic 游戏。", app);
names(["AdobeCollabSync.exe", "Adobe Collaboration Synchronizer"], "Adobe 协作同步", "供部分 Adobe 应用同步协作资料。", app);
names(["Spotify.exe", "Spotify"], "Spotify", "负责音乐播放和媒体下载或缓存。", app);
names(["iTunesHelper.exe", "iTunesHelper"], "iTunes 助手", "帮助 iTunes 识别连接的 Apple 设备。", app);
names(["PhoneExperienceHost.exe", "YourPhone.exe", "Phone Link", "手机连接"], "Windows 手机连接", "把受支持手机的部分消息和功能连接到电脑。", feature);
names(["Widgets.exe", "Windows Widgets", "Windows 小组件"], "Windows 小组件", "用于展示天气或其他桌面信息，可能读取在线内容。", feature);

/** Only a full plain known name; no basename extraction or substring guessing. */
export function processNoviceHint(name: string): NoviceHint | null {
  return typeof name === "string" && name.length <= 150 ? processes.get(fold(name)) ?? null : null;
}
