# NetToolHub

- [ScrcpyTray](ScrcpyTray/)：Windows 托盘工具，支持 scrcpy 通过 USB 或无线 ADB 断线重连，可设置登录自启。
- [BrowserPathMtuTray](BrowserPathMtuTray/)：每 5 分钟探测浏览器 IPv4 HTTPS 连接的路径 MTU，显示需要分片、收到回显及超时等结果。
- [RemovePowerAutoShutdown](RemovePowerAutoShutdown/)：笔记本使用电池供电时倒计时关机，恢复供电或手动取消可停止倒计时。
- [Mihomo NodeBench](MihomoNodeBench/)：并发评估 Mihomo 节点的延迟、稳定性和下载速度，支持本地配置和订阅网址，实时显示结果。

### ScrcpyTray 中文输入

开始监控前勾选「使用手机输入法（UHID 键盘）」，新开的投屏窗口就会把电脑键盘当作手机的实体键盘。电脑输入法切到英文，手机切到中文拼音输入法，在投屏窗口输入 `nihao`，再从手机候选词中选择「你好」。已有投屏需关闭后重新连接。

此选项默认关闭。若 scrcpy 不支持 `--keyboard=uhid`，可升级 scrcpy，或取消勾选后重新投屏，在电脑上复制中文，再到投屏输入框按 `Ctrl+V`。
