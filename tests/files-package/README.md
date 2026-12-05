# 发布包磁盘文件操作

在仓库根目录执行；需要 Windows x64、WebView2、.NET 10、已安装的 `web/node_modules` 和实际的 C:、H: NTFS 卷。证据输出目录须尚不存在。

```powershell
node tests/files-package/run.mjs '.\release\FolderLens-Desktop-Pilot5-win-x64' '.\artifacts\pilot5\file-final'
```

测试宿主只加载该发布包的 `FolderLens.dll` 和 `wwwroot`，逐个对照 SHA-256。夹具通过构造器注入剪贴板与资源管理器接收器；不启用产品命令行测试开关。测试在真实原生窗口设置 900×600 客户区和 `WebView2.ZoomFactor=1.5`，记录实际 DPI 和 CSS 视口。

- 键盘：Shift+F10、方向键、End、Escape 复焦；确认默认焦点在「取消」，仅用 Tab/Enter 可提交。
- 文件：详情复制和路径定位回执、真实同卷粘贴、跨盘说明及取消、真实 C→H 跨盘剪切、普通回收取消及确认。
- 跨盘目标比较 SHA-256；原件由生产观察句柄核验进入源盘回收站。普通回收也走生产 Windows Shell 及原文件 ID 校验。
- 实际回收仅影响两个名称有本轮 GUID 的小文本样本，可在系统回收站选择还原；报告列出原路径。不枚举或清空系统回收站，不使用永久删除兜底。活文件、两卷夹具目录、测试宿主和 WebView2 测试配置独立清理。

追加 `--preview-only` 可预验候选包的缩放、菜单、同卷粘贴和回收/跨盘取消，跳过两次真实回收；它不是正式文件门禁。结果目录中的 `result.json`、`host-events.jsonl`、`cleanup.txt` 与截图分别记录功能断言、实际宿主事件、清理和确认画面。

截图由夹具自身的 `CoreWebView2.CapturePreviewAsync` 获取，仅截取本应用 WebView2 客户区；从 PNG 文件头校验尺寸等于 900×600，避免在高 DPI 下出现浏览器调试截图裁切。同一结果同时校验确认和取消按钮的整段文本边界及默认焦点。
