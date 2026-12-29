# WEA 0.1.0-alpha.5

## 本次更新

- Android 伴侣「牛头对马嘴」增加电脑联动卡片：独立控制当前设备音频转发，和电脑端设置同步。
- 一键关闭当前配对电脑为本机开启的所有显示窗口，包括独立 App 窗口和整机屏幕镜像；控制台、配对、通知及剪贴板仍保留。
- 支持旧版电脑/手机的虚拟窗关闭协议；新双端才支持整机镜像关闭。Root 用户可选的 UHID 输入法自动切换说明已同步至新手指引。

## 安装与升级

- Windows：`WEA-0.1.0-alpha.5-Windows-x64-Setup.exe`（Windows 11 x64，需 .NET 8 Desktop Runtime x64）。先完全退出旧牛马和所有镜像窗口，安装器要求空目录，可卸载旧 Windows 端后安装。
- Android：`WEA-0.1.0-alpha.3-Companion.apk`（versionCode 8），沿用原发布证书，可直接覆盖同签名版本，不要卸载或清除配对数据。
- 请同时更新双端。原生 ADB、scrcpy 运行时及对应源码归档保持不变；附件完整性见 SHA256SUMS.txt。此版仍为 Alpha 预发布。
- [新手指引](https://github.com/HYYYQZ/wea-rebellious/blob/main/docs/getting-started.zh-CN.md)

本版不包含后续网络互补策略更新。
