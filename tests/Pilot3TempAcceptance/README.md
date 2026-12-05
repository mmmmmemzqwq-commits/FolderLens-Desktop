# Pilot 3 临时文件验收

从 Pilot 3 副本的项目根目录运行：

~~~powershell
dotnet run --project tests/Pilot3TempAcceptance -c Release
node --test tests/Pilot3TempAcceptance/protocol.test.mjs
npm --prefix web run build:desktop
node --test tests/Pilot3TempAcceptance/browser.e2e.mjs
~~~

- C# 验收生成独立的 AppData/Temp 和暂存区，使用真实 Windows 移动、恢复、删除及固定 NTFS 卷空间读取；不会访问当前用户的实际 Temp，也不会读取真实暂存记录。退出时只清理本次生成的 .fixture- 目录。
- 浏览器验收在 600 × 400 CSS 像素下验证主窗口布局和键盘。页面走实际桥接信封；磁盘变动不执行。用固定数据验证负净值和无法测得。真实文件的删除结果、同名保护和读取范围由 C# 验收覆盖。
