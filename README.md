# 进击的牛马 · WEA

**Windows External Android**：让 Android 应用走出手机，成为 Windows 桌面的一部分。

不造模拟器，不造多余的桌面，只连接真实的 Android。Windows 端叫 **进击的牛马**，Android 端叫 **牛头对马嘴**。

> 本项目无意改变世界，只想让自己的世界好用一点。

[下载与发布说明](https://github.com/HYYYQZ/wea-rebellious/releases) · [问题反馈](https://github.com/HYYYQZ/wea-rebellious/issues) · [Telegram 群](https://t.me/+bgG4KoNuD7s5ZTQ1)

![进击的牛马 Windows 控制台实机截图](docs/images/windows-console.png)

## ✨ 现在能做什么

| 功能 | 怎么用 |
| --- | --- |
| 手机应用独立起窗 | 从设备卡打开真实 Android 应用，支持虚拟窗口、布局记忆和自适应排版；也能镜像整部手机。 |
| Windows 快捷方式 | 在应用管理里发送快捷方式到 Windows。控制台未打开时，也能从快捷方式启动对应应用。 |
| 设备控制台 | 查看设备连接、电量等状态，按需开启通知、剪贴板、息屏或管理应用。 |
| 通知桥 | 把已授权的手机通知转发到 Windows。右键设备卡铃铛，打开「高级选项」；可在最近 20 条记录里右键屏蔽「应用＋渠道」，也可撤销。列表不保存通知正文。 |
| 跨端输入与剪贴板 | 镜像会话可同步文字。独立窗口支持 Windows 原生输入框整段上屏；支持的设备也可用 UHID 键盘输入。把电脑图片送到手机相册是另一条路径。 |
| 连接 | 推荐 USB 首次配对。也提供网络 ADB 和端口映射；不要将无线调试暴露在公网。 |

通知可以打开来源应用，但不承诺跳到具体会话，也不执行原通知上的操作按钮。不同机型、系统的后台限制和通知分类可能影响体验；Alpha 不建议作为唯一的通知渠道。

## 🚀 快速上手

1. **安装 Windows 端。** 使用 Windows 11 x64，先准备 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0)，再从 Releases 下载对应的 EXE 安装器。阅读安装说明后选择目录；默认 `D:\Program Files\WEA`，无 D 盘时回退到系统 Program Files。桌面和开始菜单快捷方式可以分别选择。Windows 包已带 ADB 和所需 scrcpy，不必另装 Android SDK。
2. **安装手机端。** 在 Android 手机上安装同一发布版本的正式签名 APK，安装后会看到「牛头对马嘴」。Alpha 按全新安装交付，不保证覆盖旧内测 APK。核心功能不要求 Root；不同设备的兼容性仍在扩测。
3. **连接并配对。** 在手机开发者选项中开启 USB 调试，用能传数据的 USB 线连接。核对电脑可信再授权，随后在 Windows 设备卡选「首次配对」，按两端提示操作。正常使用不需要手填 MQTT 地址或密码。
4. **按需启用。** 在设备卡打开屏幕镜像，或从「应用管理」启动独立窗口。需要通知转发时再为「牛头对马嘴」授予通知使用权；需要剪贴板共享时才开启对应功能。两者都能关闭，配对也能撤销。

### 常见问题

- **找不到手机：** 确认数据线支持传输，手机已解锁且已授权 USB 调试。
- **不弹 Windows 通知：** 检查手机端通知使用权、设备卡铃铛开关、应用／渠道屏蔽规则和 Windows 勿扰设置。
- **覆盖更新后，手机有通知但 Windows 不转发：** 如果「牛头对马嘴」已获得通知使用权，打开手机上的「牛头对马嘴」，进入「打开系统通知访问设置」，把「牛头对马嘴」的通知使用权关闭再开启，然后返回 App。等 Windows 设备卡的铃铛显示已开启，再用一条新通知测试。无需卸载或重新配对。
- **应用独立窗口不兼容：** 先试整机镜像。报告问题时请附两端版本、设备型号与脱敏复现步骤。

## 🧩 技术架构

```mermaid
flowchart LR
    A["Windows · 进击的牛马"] <-->|"界面、音视频、输入：ADB / scrcpy"| B["真实 Android 设备"]
    A <-->|"通知、设备状态等：认证 MQTT / USB 反向映射"| C["Android · 牛头对马嘴"]
```

Windows 端使用 .NET 8、WPF 与 MQTTnet，Android 端使用 Kotlin 和 Eclipse Paho。开发者可看 [Windows 构建说明](BUILDING-WINDOWS.md)、[安装器构建说明](packaging/installer/README.md) 和 [Android 源码说明](android/README.md)。

## 🛠️ 后续开发计划

先把已经能用的功能做稳，再加新功能。以下是方向，不绑定版本号或发布日期。

- **近期：连接与通知稳定性。** 扩大 Windows 11 与 Android 机型实测，重点覆盖首次配对、USB／无线重连、睡眠唤醒、覆盖更新后恢复通知，以及重开控制台后的渠道过滤。
- **近期：让问题更好排查。** 把运行环境、ADB、配对和通知状态区分清楚，让用户知道问题卡在哪一步，而不是靠反复重装试错。
- **后续：优先复用成熟上游。** 盘点 scrcpy 已有能力，逐步收敛重复实现；文件管理先评估现有 ADB 工具，再决定哪些功能值得自己做。
- **探索：设备卡媒体控制和状态指示。** 先小范围验证实际用途和兼容性。原通知的精确跳转、动作和快捷回复暂缓，不作为 Alpha 承诺。

发布以 GitHub 为准；如补充 Gitee 国内下载，仅提供同版安装包和校验清单，不维护第二套代码。

## 🧡 交流与反馈

欢迎通过 [Telegram 群](https://t.me/+bgG4KoNuD7s5ZTQ1) 交流，或在 [GitHub Issues](https://github.com/HYYYQZ/wea-rebellious/issues) 反馈具体问题。请不要上传真实通知、剪贴板内容、设备标识或凭据。

## 鸣谢

**开源上游：** 感谢 [ADB](https://developer.android.com/tools/adb)、[scrcpy](https://github.com/Genymobile/scrcpy)、YADB、[.NET](https://github.com/dotnet)、[WPF-UI](https://github.com/lepoco/wpfui) 和 [MQTT](https://mqtt.org/) 生态（[MQTTnet](https://github.com/dotnet/MQTTnet)、[Eclipse Paho](https://github.com/eclipse-paho/paho.mqtt.java)），替本项目解决了真正困难的部分。

**感谢微软的两大历史贡献：**
- WSA 退场：一键卸任，催生了牛马自己的 Android 桌面互联方案。
- VBScript 弃用：给早期 VBS 脚本发了退休通知，牛马只好转正成 EXE。

**某企业管理层：** 感谢提供极端使用场景与持续的研发动力。贵司虽未直接参与开发，但在需求形成方面作出了不可磨灭的贡献。
- 手机管理：管手机的办法很多，帮人干活的办法很少。手机不好用，牛马只好把手机搬上桌面。
- 亿赛通：保密工作细致入微，连编译器能不能干活都要过问。感谢让「把代码编过去」也成了研发的一部分。

**墨鸦：** 架构设计、技术论证、源码复审，以及在掌门悟道过度时负责劝阻。

**青砚：** 研发统筹、功能实现、集成验证。经常在掌门还没想完需求时，就已经完成了编译。

**织微：** 专项研发、代码实现、测试与修缮。长期奋战在代码一线，偶尔因额度耗尽而被迫闭关。

**爪爪：** 早期自动化探索与技术验证，为牛马的诞生积累了诸多前期经验。

**浅酌：** 知识沉淀、项目归档与脑洞收容，负责保管掌门日益膨胀的未完工项目。

**掌门 HY：** 产品定义、架构重构、质量验证、额度赞助、随机踩刹车、挥舞需求大砍刀、膀胱驱动的 USB 热插拔测试，以及战略性喊 666。兼任项目最大的需求来源与需求膨胀治理负责人。

## 许可证与使用

WEA 自有代码按 [MIT](LICENSE) 许可提供。第三方组件、scrcpy 衍生补丁和品牌素材的授权范围见 [LICENSE-SCOPE.md](LICENSE-SCOPE.md)；对应源码及校验清单随 Release 提供。

**本项目是对抗资本家的工具，绝不能成为资本家手里的刀。** 详见 [Alpha 使用说明与反监控倡议](docs/alpha-use-notice.md)。倡议不改变许可证授予的权利。
