# 小白要的不是更多按钮，而是知道该做哪一步

以下是公开的一手提问，不是用户数量或占比统计。产品判断仅用于这五个入口，不新增功能入口。

| 实际问题 | 对 FolderLens 的设计要求 |
|---|---|
| 用户看到「已安装应用」占了 68.3 GB，却很难从可见应用了解占用在哪。[提问原文](https://learn.microsoft.com/en-us/answers/questions/5932742/how-to-clean-up-v-drive-on-window-11) | 开屏提供一个主要决策：查系统盘还是指定文件夹。把盘的可用空间、扫描目录的逻辑大小、单个应用的登记估算分开；不要按排行榜推荐删除。 |
| 用户在 D 盘卸载游戏时，提示找不到指定的卸载 EXE，不知道文件还在不在。[提问原文](https://learn.microsoft.com/en-us/answers/questions/3912802/unable-to-uninstall-an-app-game) 另一位用户改过目录名后，软件仍能运行，卸载器却找不到。[提问原文](https://learn.microsoft.com/en-us/answers/questions/3931759/windows-cannot-find-c-user%28user-name%29%28folder%29) | 「缺少卸载程序」只能说明登记的那个路径不存在，不能说软件已卸载。显示缺哪个文件；能核实的带参数、跨盘目标正常走软件内确认。 |
| Windows 的启动管理明确区分「已禁用」和「未测量」，并按注册方式提供不同入口。[微软的启动应用说明](https://support.microsoft.com/zh-cn/windows/experience/startup-boot/configure-startup-applications-in-windows) | 不拿未知状态当关闭，不把推测归属当事实，不把打开设置当作改动成功。 |

## 小范围试用怎么收反馈

给第一次用的人三个任务，不先教步骤：找出试用样本中最大的子目录，并说出第二次扫描多了多少字节；暂存一个测试文件再还原，说明哪一步会真正释放空间；判断“已启动卸载程序”和“安装记录已移除”分别说明什么。记录卡在哪个按钮、误判了哪条反馈，不拿自动化通过当成新手通过。
