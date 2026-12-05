# Pilot 6 · Phase 5B 验收

基于 Phase 5A `2e6899e`。不更改版本、P2-02 数据根、安装器门槛或原生授权规则。

- AI 对话记录使用内部滚动，输入、手动摘要与发送区留在视口可操作范围。
- 设置和优化页均可管理诊断模式；网页先确认已保存的目的地址，启用或取消名称遮盖仍需宿主原生确认。模式只在宿主返回后更新，换址和清除保留既有撤销语义。
- 自主只读调用使用独立的有界进度消息；模型流式文本不能伪装成宿主进度。完成后折叠展示脱敏参数和状态。取消不代表可撤回已发到服务端的内容。

## 实测与产物

Windows 11 x64，2026-12-02（北京时间）。以下是最后一轮顺序执行的结果，退出码均为 0；原始日志在 `artifacts/pilot6/phase5b/final/`。

| 步骤 | 实测结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过，保留 Vite 主 JS 体积提示 |
| `npm.cmd --prefix web test` | 38/38 |
| `npm.cmd --prefix web run test:desktop:browser` | 24/24 |
| `./tests/Invoke-Pilot6Core.ps1 -EvidenceDirectory "$e/core" -CrossVolumeTestParent 'H:\'` | 通过，430.20 秒；AI 协议和浏览器 31/31 |
| `$out = (& ./tools/Publish-DesktopPilot.ps1 \| Select-Object -Last 1)` | 通过，18.07 秒，新包后缀 `20261202-221752-2fe99bb687` |
| `./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` | `ok=True`，248 文件；自包含 app-local，无试用样本 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out -EvidenceDirectory "$e/release-e2e"` | 7 阶段全通过，162.03 秒。先验 ZIP，再从隔离目录运行真实 EXE 和 WebView2 |
| `./tools/Build-Installer.ps1 -PayloadDirectory $out -PortableArchive "$out.zip" -IsccPath $iscc -SignMode None` | 通过，30.43 秒；分发便携副本与被测 ZIP 的 SHA-256 相同 |
| `./tests/Invoke-InstallerFixture.ps1 -IsccPath $iscc -PayloadDirectory $out` | 隔离装卸通过，31.88 秒；248 文件一致，拒绝转移路径和链接，当前与旧版数据完好。未写真实卸载登记或系统快捷方式 |
| `Compress-PilotSource.ps1`＋`Test-PilotArchive.ps1 -Kind Source` | 对照 Git 清单和内容校验 425 项；源码包摘要见 `source-archive.json` |

**布局与授权：**12 轮长对话在 600×400、900×600、1280×800 逻辑视口只滚动记录区，输入、摘要、预览和发送均可达。正式包在两个入口共用授权。网页和实际原生确认均默认「取消」，分别取消均不保存；双确认只改配置，不请求模型。

**只读回合：**正式包对隔离合成目录发起 2 次本机回环模型请求，唯一工具结果为 359 UTF-8 字节；两个文件零改动。原生依次发出读取、等待状态，工具记录默认收起。高危／凭据问题未请求模型；退出模式恢复手动摘要。服务端重定向目标、云端调用均为 0。

**产物：**便携 ZIP 50,347,969 字节（较上个正式包 Phase 4.1 增 35,333 字节），解包 117,825,167 字节，SHA-256 为 `20B98814C48A54DDA9A635BBD7B751B6FFD5D284336F5D73D092A586B6DFF531`。安装器 37,364,846 字节，`NotSigned`，SHA-256 为 `1CBB7BA25F3828CEF970503C2C19120015DDAC84DFAA1177300AF8D1E63CF4B0`。40 个旧 ZIP／安装 EXE 的大小和哈希不变。

未测试具体云 API、真机 Windows 125%／150% 系统 DPI、Win10、签名后 SmartScreen 或真实 Program Files 管理员安装。隔离装卸不是正式安装器的生产装机操作；本候选未对外发布。
