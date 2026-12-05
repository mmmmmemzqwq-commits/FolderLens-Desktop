# Pilot4 磁盘正式界面验收

参考 `web/BUTTON_STATE_SPEC.md` 和 `web/CODEX_HANDOFF.md`。复用正式磁盘页和 `RequestLane`，不在浏览器写系统剪贴板、不启动文件。右键和详情共用同一套菜单；粘贴的目标是当前目录，绝不会隐式改为右键项目。

覆盖：

- `files.*` 只接受页标识、行标识和一次性令牌；拒绝任意路径参数、永久删除命令和不完整刷新回执。
- 右键／`Shift+F10`、方向键、`Esc`、`Tab`、取消默认焦点、双次确认点击、过期审批、未确认提交与重新扫描。
- 假设剪贴板状态读取无回执，用 `Shift+F10 → End → Enter` 验证回收站菜单仍响应。粘贴由宿主验证实际剪贴板；剪贴板已变时不进入确认。
- 900×600、1280×800、150% 缩放等效 CSS 视口（600×400），以及 200% 系统 DPI + 150% 缩放等效 CSS 视口（300×200）。
- 当前目录、扫描根目录、资源管理器文件定位、基准路径／时间、不同范围的恢复按钮、精确字节详情。

```powershell
Set-Location web
npm.cmd run build:desktop
Set-Location ..
node --test tests/Pilot4DiskUI/protocol.test.mjs tests/Pilot4DiskUI/browser.e2e.mjs
```

浏览器使用系统 Edge，或通过 `FOLDERLENS_BROWSER` 指定 Chromium 路径。可用 `FOLDERLENS_DISK_UI_DIST` 指向待验收的独立 `dist-desktop`。测试不访问真实文件、回收站或系统剪贴板。
