# Pilot 6 · Phase 4（P2）发布候选验收

本轮基线为 Phase 3 的 `e98764d`。不改运行时代码、权限、RPC、版本与数据根。新包在独立路径生成，不覆盖旧包。

## 收敛内容

- 源码白名单与本轮 Git 清单对账，共 407 项；源码 ZIP 使用同一白名单，并在打包后逐项对照大小与 SHA-256。默认源包名改为 `FolderLens-Desktop-Pilot6-Phase4-P2-source.zip`。
- 正式载荷内的《先读我》改用本轮试用说明。README 区分可实测的发布候选和不能仅凭自动化认定的公开发布条件。
- 归档门禁保留原 Runtime 断言；新增 Source 白名单正例，以及漏项、多项、同长度内容篡改的拒绝测试。

## 实测结果

2026-12-02（北京时间），Windows 11 x64（构建 26300.9974）；证据保存在 `artifacts/pilot6/phase4-p2/`。以下七步按序运行，退出码均为 0。

| 命令 | 实测结果 |
|---|---|
| `npm.cmd --prefix web run typecheck` | 通过 |
| `npm.cmd --prefix web run build:desktop` | 通过；主 JS 仍有超过 500 kB 的 Vite 体积提示，非错误 |
| `npm.cmd --prefix web test` | 36/36 |
| `./tests/Invoke-Pilot6Core.ps1 -EvidenceDirectory "$e/core" -CrossVolumeTestParent 'H:\'` | 通过，388.62 秒；含双 NTFS 卷、Web 浏览器回归 20/20、历史及现行原生回归、源码归档正反例 |
| `$out = (& ./tools/Publish-DesktopPilot.ps1 \| Select-Object -Last 1)` | 成功，12.83 秒；生成独立后缀 `20261202-163203-f74997447f` 的构建 |
| `./tests/Invoke-Pilot6PackageTests.ps1 -Directory $out -Archive "$out.zip"` | `ok=True`；自包含、app-local，不含试用样本 |
| `./tests/Invoke-Pilot6ReleaseE2E.ps1 -RuntimeDirectory $out -EvidenceDirectory "$e/release-e2e"` | 通过，129.47 秒；248 文件逐项校验，真实 WebView2 隔离运行，7 项阶段全部通过 |

随后以 `Build-Installer.ps1 -SignMode None` 从同一载荷生成仅用于验证的未签名安装器，`Invoke-InstallerFixture.ps1` 隔离装卸通过：248 个文件内容一致，当前和旧版数据未改动，没有真实提权、写入卸载登记或建立系统快捷方式。应用 EXE、DLL 和安装器的签名状态均为 `NotSigned`。

## 产物对账

- **便携 ZIP**：50,311,266 字节；比 Phase 3 少 **156 字节**。解包 117,718,477 字节，共 248 文件；文件集合不变，只有《先读我》内容不同，程序载荷逐文件 SHA-256 均未变。便携 ZIP 的 SHA-256 为 `562079BE3B2320E803C2395550FB9767749EE95F0A73B4627CE959C8B0EC691A`。
- **安装器**：37,336,626 字节；SHA-256 为 `665B6E3D08C05E85C1BA2B84964D5641A2EFD00ECD2225555B1B4D28080417E3`。发布目录的便携副本与测试过的 ZIP 完全一致。
- **源码 ZIP**：包内文件按白名单核验；最终 SHA-256 和逐项报告单独记录在 `source-archive.json`，避免将包本身的哈希写回包内。
- **旧发布包**：34 个既有 ZIP／安装 EXE 的长度与 SHA-256 均未变化。

## 公开发布前还需人工确认

| 待确认 | 真机/环境验收 |
|---|---|
| Windows 10 兼容性 | 如计划支持 Win10，分别用 19044/19045 实机或干净 VM 测便携启动、WebView2 正常和恢复、TCP 降级、手动打开 Windows 存储感知（`ms-settings:storagesense`）及应用列表（`ms-settings:appsfeatures`）。本候选安装器仍为 22000 起，按软件的 ETW 路径仍需 22621；未验证不放宽。 |
| 正式固定数据根 | 本候选仍读写 P2-02 数据目录。只有公开版确定稳定目录并完成旧根保护、同一账户 DPAPI、历史快照和暂存可还原回归后再切换；不能把旧根降为可修改的普通目录，也不做静默迁移。 |
| Authenticode 与真机安装 | 配置获授权的发布身份，再生成并逐项验签一个新的同源载荷；校验时间戳和签名后的哈希。干净 Win11 标准用户验证每用户模式无提权、全用户模式的确认、拒绝保持 TCP、确认后的真实辅助采集与离页停止；SmartScreen 行为需要实机记录，不能承诺签名即无提示。 |
| 125% / 150% DPI | 用 Windows 实际显示比例测试 900×600、1280×800、键盘焦点、滚动和取消按钮可达；缩小浏览器逻辑视口不是 120/144 DPI 系统实测。 |
| 3–5 名新手盲测 | 只用可丢弃样本，未经教学完成四件事：找 C 盘大文件；暂存再还原，或确认永久删除并核对空间变化；关闭受控启动项并读回；用网络或离线 AI 建议排查卡顿。记录完成、耗时、误操作及卡点。 |
