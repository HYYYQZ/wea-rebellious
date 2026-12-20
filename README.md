# 进击的牛马 · WEA 0.1.0-alpha.1

WEA 把真实 Android 应用放到 Windows 桌面，不另开一套模拟器。Windows 端叫「进击的牛马」，Android 伴侣叫「牛马共鸣」。

**目前是 Alpha 候选源码，尚未公开发版。**

- 应用独立窗口、整机镜像、应用管理与 Windows 快捷方式。
- USB ADB 配对；已配对的无线 ADB 可按设置自动重连。
- 通知桥可按需开启；点击通知打开来源 App，不保证直达相应会话。
- 镜像会话支持双向文字剪贴板。电脑图片可通过通知桥使用的 MQTT 总线送到手机相册；文字同步不是常驻后台服务。
- Windows 本地输入框可整段上屏，并按设置将 Ctrl+Enter 映射为 Android 的确认键。应用如何处理确认键取决于应用本身。

## 构建与试用

参阅 [Windows 构建说明](BUILDING-WINDOWS.md)。成品运行需要 Windows 11 x64 与 .NET 8 Desktop Runtime x64；匹配的 ADB/scrcpy 运行时与 Android 伴侣应从同一正式发布版本取得。Android 源码位于 `android/`，用 JDK 17、Android SDK 35 和 Gradle 8.9（或匹配的 Android Studio 工具链）构建，例如 `gradle -p android :app:assembleRelease`，所得 APK 未配置发布签名。仅给可信电脑授予 ADB 调试权限。

## 使用和许可

[Alpha 使用说明与反监控倡议](docs/alpha-use-notice.md)介绍授权、通知和剪贴板的行为。WEA 自有代码按 MIT 许可提供，第三方组件、scrcpy 衍生补丁及品牌素材的范围见 [LICENSE-SCOPE.md](LICENSE-SCOPE.md)。本源码快照不含成品、设备配置或签名材料。正式的运行时对应源码获取位置随发布说明提供。

## 通知渠道屏蔽

在设备卡右键单击铃铛，打开「高级选项」。可在最近 20 条通知的列表中右键屏蔽某个应用的指定渠道，也可以撤销。规则按设备保存，其他渠道不受影响；列表不保存通知正文。

## 项目交流

[加入 Telegram 群](https://t.me/+bgG4KoNuD7s5ZTQ1)，交流使用体验、反馈问题。反馈前请先去除个人信息和设备标识。
