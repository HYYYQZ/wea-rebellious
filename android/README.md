# 牛头对马嘴 · Android 伴侣

本目录是「牛头对马嘴」Android 应用（`org.wea.companion`）的产品工程，由 WEA 仓库统一维护。世人皆道牛头不对马嘴，贫道偏要让它们互联互通。旧 Android 仓库仅供只读参考，不再作为开发或交付位置。

桌面入口和通知访问设置中的应用名称统一为「牛头对马嘴」。Android launcher 图标使用 Issue #4 确认的透明原图派生资源；仓库只保存应用所需的图标资源，不保存文件库元数据或传输文件。

使用 JDK 17、Android SDK 35 和 Gradle 8.9。可在本目录运行 `gradle --offline :app:testDebugUnitTest :app:assembleDebug :app:assembleRelease`。Release 默认未配置签名；不要将密钥、设备配置或构建产物提交到仓库。

文字剪贴板由 scrcpy 会话同步；图片使用独立的牛马图片分享通道，不由 scrcpy 同步。Windows 到 Android 的图片接收需在认证会话中启用；Android 10 及以上通过 MediaStore 写入 `Pictures/WEA`，旧版本不新增存储权限。成功接收后轮换最多 10 张仍能确认由本功能写入的图片。Android Alpha.2 限制单张 PNG 不超过 16 MiB、一边不超过 4096 像素、总像素不超过 1600 万；请配套 Windows Alpha.4 使用。Windows 显示「已提交总线」不等于手机已写入；请在手机相册核对。

Broker 的剪贴板订阅证据关联认证设备、当前连接、精确主题及授权代次；断线、撤权、会话复用或多连接歧义时不提供可用证据。它只是查询时的状态快照，不能证明查询后连接仍在或内容已写入。

Debug 伴侣的通用通知转发仅接受固定合成测试来源、通知 ID、频道和固定标题／正文；在读取正文之前检查来源，并在排队及 MQTT 提交前再次检查。Debug 的该消息标记为合成数据；Release 保持原有用户授权的通知行为。排队门禁和非测试来源不读取正文有 JVM 回归。客户端使用进程内 MQTT 持久层与新会话；这不证明升级前已经交给 Broker 的旧消息已消失，真机测试需先确认旧流量已停止并等待其有效期结束。

基线源码来自旧伴侣提交 `cd69078`，许可证见本目录的 LICENSE。迁移不包含旧仓库历史、设备数据和本机配置。

### Release notification filtering

The listener uses explicit Android ranking suppression and narrow service-status rules. On Android 11+ it also excludes platform media-control cards confirmed by both the media template and a MediaSession token. Ordinary silent or low-priority notifications are not excluded simply for being quiet. Public listener APIs do not expose the exact OEM notification-shade layout; proprietary media/control cards without these platform signals need device validation.
