# Pilot 6 · Phase 4.1 体验抛光验收

基于 Phase 4 `52fc5cc`。版本、数据目录与 Windows 门槛不变，不覆盖旧发布包。

## 改动

- 磁盘未扫描时，卡片显示选中路径并将「扫描此位置」作为主按钮。无路径或路径为系统盘根时使用原主按钮；其他路径保留明确的系统盘次操作。任何预填都不发起扫描。
- 宿主每个网络视图至多预检一次，仅在 TCP 的权限降级路径中按需执行，读取安装位置并立即释放核验句柄，不启动进程、不提权。已确认不符合安装要求时，快照回复 `canRequestElevation: false` 与可选 `elevationReason: "untrustedLocation"`，不发放提权令牌。快照原因不用于流量视图。
- 预检通过只决定是否显示入口；实际启用仍走确认令牌与原有的完整安装位置、进程、管道和身份核验。位置在确认前后发生变化时继续以现场核验为准。
- AI 第二个示例显式询问开机自启软件，与三步离线建议的「打开开机启动」按钮一致。点击示例只填文字，工具跳转只在手动点击时发生。离线页脚指向「设置 → AI 助手配置」；分流正则和隐私拦截保持原样。

## 验证记录

2026-12-02（北京时间），Windows 11 x64。以下命令按序执行，全部退出 0；原始输出在 `artifacts/pilot6/phase4-1/01-*.txt` 至 `08-*.txt`。

| 命令 | 实测结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过；Vite 的 500 kB 主 JS 体积提醒仍在 |
| `npm.cmd --prefix web test` | 37/37 |
| `npm.cmd --prefix web run test:desktop:browser` | 24/24 |
| `./tests/Invoke-Pilot6Core.ps1 -EvidenceDirectory "$e/core" -CrossVolumeTestParent 'H:\'` | 通过，404.79 秒；含真实双 NTFS 卷、网络原生预检与权限回归、AI 原生与浏览器回归 |
| `$out = (& ./tools/Publish-DesktopPilot.ps1 \| Select-Object -Last 1)` | 通过，15.62 秒；生成独立后缀 `20261202-175829-74adb08060` 的发布产物 |
| `./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` | `ok=True`，248 文件，自包含、app-local、不带样本 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out -EvidenceDirectory "$e/release-e2e"` | 7 个阶段全部通过，约 131 秒；从核验过的 ZIP 隔离解压运行真实 WebView2 |

正式包中用隔离目录实测磁盘空白态主按钮，并确认快捷入口不扫描。网络实际收到 TCP 快照的 `untrustedLocation`，提示卡可见、启用按钮不存在。未配置 AI 时，实际宿主返回三步开机慢建议和新页脚；手动点击才切到开机启动，测试服务未接到请求。

### 调整的旧断言

- 原生 AI 页脚期望从旧设置名称换为新名称，同时拒绝旧文案；保留旧示例仅是描述症状、不能触发工具跳转的反例。
- 网络原生夹具新增显式预检通过才能提供令牌。位置在启用时失效后，该视图不再签发令牌；旧的在途取消、释放和拒绝迟到操作断言移到重新开启的视图，保留并补测旧视图拒绝。
- 磁盘正式包首次扫描改由空白态主按钮执行，补验填路径不扫描；顶部手动扫描和原生选择器仍独立验证。浏览器测试保留系统盘未知时禁用该入口，新增此时可手动扫描其他路径。

### 产物

- 便携 ZIP **50,312,636 字节**，较 Phase 4 增 **1,370 字节**；解包 **117,722,979 字节／248 文件**，逐项校验通过。ZIP SHA-256：`F218C82E94ED8C923158437A28112090AF300A1FEC126D097D6A985AE902581E`。
- Git 与源码白名单 **409 项**完全一致；源码 ZIP 逐文件验证，最终 SHA-256 单列在 `source-archive.json`。之前 **38** 个 ZIP／安装 EXE 的大小及 SHA-256 均未变化。
- 本轮未实机执行已授权的 Program Files ETW 启用流程，未重打安装器或验签；不改变 Phase 4 的人工确认项。
