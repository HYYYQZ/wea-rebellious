package org.wea.companion

import android.app.Notification
import android.content.Context
import android.service.notification.StatusBarNotification
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.json.JSONObject
import java.nio.charset.StandardCharsets.UTF_8
import java.util.LinkedHashMap
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/** User-opted-in Release notification module over the authenticated shared MQTT client. */
internal object AndroidNotificationForwarder {
    const val MODULE_ID = "android-notification-forwarding"

    private const val OWNER_ID = "android-notification-forwarding"
    private const val PREFERENCES = "wea_notification_forwarding"
    private const val KEY_ENABLED = "enabled"
    private const val MAX_PENDING_ACKS = 256
    private const val MESSAGE_LIFETIME_MS = 120_000L

    private val lifecycle = Executors.newSingleThreadExecutor { task -> Thread(task, "wea-notification-forwarding") }
    private val pendingAcks = ConcurrentHashMap<String, Long>()
    private val acknowledged = AtomicInteger(0)
    private val forwardingGeneration = AtomicLong(0)
    private val ownerLifecycle = AsyncOwnerLifecycle<MqttConnectionSettings>(
        executor = lifecycle,
        acquire = { settings ->
            MqttBusRuntime.joinCurrent(
                settings,
                OWNER_ID,
                listOf(NotificationModule(settings.normalizedDeviceId))
            )
        },
        release = { error("Session owner must be scoped") },
        releaseScoped = { settings -> MqttBusRuntime.releaseFor(settings, OWNER_ID) },
        sameIdentity = { left, right -> left.sameIdentity(right) },
        onAcquireComplete = { lastDeliveryStatus = "通知 Topic 已订阅。" },
        onAcquireFailure = { failure ->
            lastDeliveryStatus = "通知订阅未就绪：" + failure.javaClass.simpleName
        },
        onReleaseComplete = { failure ->
            pendingAcks.clear()
            if (failure != null) {
                lastDeliveryStatus = "通知订阅释放异常：" + failure.javaClass.simpleName
            }
        }
    )
    private val seenLock = Any()
    private val seenEvents = LinkedHashMap<String, Long>(256, 0.75f, true)

    @Volatile private var sessionSettings: MqttConnectionSettings? = null
    private val sessionReady get() = sessionSettings != null
    @Volatile private var listenerBound = false
    @Volatile private var lastDeliveryStatus = "通知转发已关闭。"

    data class Status(
        val forwardingEnabled: Boolean,
        val notificationAccessGranted: Boolean,
        val listenerBound: Boolean,
        val mqttEnabled: Boolean,
        val mqttConnected: Boolean,
        val notificationSubscriptionReady: Boolean
    )

    fun isEnabled(context: Context): Boolean = preferences(context).getBoolean(KEY_ENABLED, false)

    fun status(context: Context): Status {
        val appContext = context.applicationContext
        val bus = MqttBusRuntime.snapshot()
        return Status(
            forwardingEnabled = isEnabled(appContext),
            notificationAccessGranted = notificationAccessEnabled(appContext),
            listenerBound = listenerBound,
            mqttEnabled = MqttCredentialStore(appContext).isEnabled(),
            mqttConnected = sessionReady && bus.connected,
            notificationSubscriptionReady = MODULE_ID in bus.readyModules
        )
    }

    fun setEnabled(context: Context, enabled: Boolean) {
        val appContext = context.applicationContext
        if (enabled) {
            check(notificationAccessEnabled(appContext)) { "请先在系统设置中授权 WEA 通知访问。" }
            val store = MqttCredentialStore(appContext)
            check(store.isEnabled() && store.read() != null) { "请先保存并启用 MQTT 公共总线。" }
        }
        check(preferences(appContext).edit().putBoolean(KEY_ENABLED, enabled).commit()) {
            "通知转发开关无法保存。"
        }
        if (!enabled) {
            forwardingGeneration.incrementAndGet()
            lastDeliveryStatus = "通知转发已关闭；不再读取新通知。"
        }
        reconcile(appContext)
    }

    fun onListenerStateChanged(context: Context, connected: Boolean) {
        listenerBound = connected
        if (!connected) forwardingGeneration.incrementAndGet()
        reconcile(context.applicationContext)
    }

    fun onSessionStateChanged(context: Context, settings: MqttConnectionSettings?) {
        sessionSettings = settings
        if (settings == null) {
            pendingAcks.clear()
            synchronized(seenLock) { seenEvents.clear() }
            forwardingGeneration.incrementAndGet()
            lastDeliveryStatus = "MQTT 会话已停用；通知转发暂停。"
        }
        reconcile(context.applicationContext)
    }

    fun businessStatus(context: Context): String = when {
        !isEnabled(context) -> "已关闭；不会读取通知内容"
        !notificationAccessEnabled(context) -> "等待系统通知访问授权"
        !listenerBound -> "等待系统监听绑定"
        !MqttCredentialStore(context).isEnabled() -> "等待启用 MQTT 公共总线"
        !sessionReady -> "等待 MQTT Connected"
        MODULE_ID in MqttBusRuntime.snapshot().readyModules ->
            "订阅就绪；WEA ACK 数 " + acknowledged.get() + "；" + lastDeliveryStatus
        else -> "等待通知 Topic 的 SUBACK"
    }

    @Suppress("DEPRECATION")
    private fun hasMediaSessionControls(notification: Notification): Boolean {
        if (android.os.Build.VERSION.SDK_INT < 30) return false
        val extras = notification.extras ?: return false
        return runCatching {
            val template = extras.getString(Notification.EXTRA_TEMPLATE)
            if (!isMediaSessionControls(template, hasMediaSessionToken = true)) return@runCatching false
            val token = if (android.os.Build.VERSION.SDK_INT >= 33)
                extras.getParcelable(Notification.EXTRA_MEDIA_SESSION, android.media.session.MediaSession.Token::class.java)
            else extras.getParcelable<android.os.Parcelable>(Notification.EXTRA_MEDIA_SESSION)
            token is android.media.session.MediaSession.Token
        }.getOrDefault(false)
    }

    fun forward(context: Context, sbn: StatusBarNotification?, hiddenFromNotificationList: Boolean = false,
        rankedConversation: Boolean = false) {
        val appContext = context.applicationContext
        if (sbn == null || (hiddenFromNotificationList && !NotificationSourcePolicy.synthetic)) return
        // These are OS-reported ownership fields, not notification text. API 26–28
        // have package identity but do not expose the owner's UID in this SDK API.
        val sourcePackage = sbn.packageName
        val sourceId = sbn.id
        val sourceUid = if (android.os.Build.VERSION.SDK_INT >= 29) sbn.uid else null
        if (!NotificationSourcePolicy.allowsSource(sourcePackage, sourceId, sourceUid)) return
        val eventGeneration = forwardingGeneration.get()
        if (!isReadyToForward(appContext)) return
        if (sbn.packageName == appContext.packageName) return

        // Read notification extras only after both user consent and authenticated subscriptions are ready.
        val notification = sbn.notification ?: return
        if (notification.visibility == Notification.VISIBILITY_SECRET) return
        val allowedPayload = NotificationSourcePolicy.readAllowedPayload(sbn.packageName, sbn.id, notification.channelId) {
            val extras = notification.extras ?: return@readAllowedPayload null
            val title = extras.getCharSequence(Notification.EXTRA_TITLE)?.toString().orEmpty().take(512)
            val text = (extras.getCharSequence(Notification.EXTRA_BIG_TEXT)
                ?: extras.getCharSequence(Notification.EXTRA_TEXT))?.toString().orEmpty().take(1500)
            title to text
        } ?: return
        val (title, text) = allowedPayload
        if (title.isBlank() && text.isBlank()) return
        val appLabel = runCatching {
            appContext.packageManager.getApplicationLabel(
                appContext.packageManager.getApplicationInfo(sourcePackage, 0)
            ).toString().take(255).takeUnless { it.isBlank() }
        }.getOrNull()
        val deliveryHints = NotificationDeliveryHints(
            hiddenFromNotificationList = hiddenFromNotificationList,
            ongoing = sbn.isOngoing,
            foregroundService = (notification.flags and Notification.FLAG_FOREGROUND_SERVICE) != 0,
            operationalCategory = notification.category == Notification.CATEGORY_SERVICE ||
                notification.category == Notification.CATEGORY_SYSTEM ||
                notification.category == Notification.CATEGORY_PROGRESS,
            conversation = rankedConversation || notification.category == Notification.CATEGORY_MESSAGE,
            hasContentIntent = notification.contentIntent != null,
            mediaSessionControls = hasMediaSessionControls(notification)
        )
        val channelId = notification.channelId
        fun policyAllows() = NotificationSourcePolicy.allowsSource(sourcePackage, sourceId, sourceUid) &&
            NotificationSourcePolicy.allowsQueued(sourcePackage, sourceId, channelId, title, text, deliveryHints, appLabel)

        val settings = sessionSettings ?: return
        if (eventGeneration != forwardingGeneration.get() || !isReadyToForward(appContext) ||
            !policyAllows()) return
        val dedupeKey = sbn.packageName + "|" + sbn.key + "|" + sbn.postTime
        if (!reserveEvent(dedupeKey, System.currentTimeMillis())) return

        try {
            if (!isReadyToForward(appContext)) {
                synchronized(seenLock) { seenEvents.remove(dedupeKey) }
                return
            }
            val eventId = UUID.randomUUID().toString()
            val messageId = UUID.randomUUID().toString().replace("-", "")
            val expiresAtMillis = System.currentTimeMillis() + MESSAGE_LIFETIME_MS
            val payload = AndroidNotificationPayloadEncoder.encode(
                packageName = sbn.packageName,
                appName = appLabel ?: sourcePackage,
                title = title,
                text = text,
                eventId = eventId,
                synthetic = NotificationSourcePolicy.synthetic, channelId = channelId
            )
            val properties = MqttProperties().apply {
                setMessageExpiryInterval(TimeUnit.MILLISECONDS.toSeconds(MESSAGE_LIFETIME_MS))
                setUserProperties(listOf(
                    UserProperty("wea-message-id", messageId),
                    UserProperty("wea-expires-at-utc-ms", expiresAtMillis.toString())
                ))
            }
            val message = MqttMessage(payload).apply {
                qos = 1
                isRetained = false
                this.properties = properties
            }
            val topic = "wea/devices/" + settings.normalizedDeviceId + "/notifications"
            val now = System.currentTimeMillis()
            val pending = synchronized(pendingAcks) {
                pendingAcks.entries.removeIf { it.value < now }
                if (pendingAcks.size >= MAX_PENDING_ACKS) false
                else {
                    pendingAcks[eventId] = expiresAtMillis
                    true
                }
            }
            if (!pending) {
                synchronized(seenLock) { seenEvents.remove(dedupeKey) }
                lastDeliveryStatus = "未发送通知：待处理业务 ACK 已达上限。"
                return
            }
            lastDeliveryStatus = "通知已排队，等待 MQTT 提交。"
            try {
                MqttBusRuntime.connectionFor(settings).publishIf(OWNER_ID, topic, message) {
                    policyAllows() && shouldPublishQueuedNotification(
                        eventGeneration = eventGeneration,
                        currentGeneration = forwardingGeneration.get(),
                        expiresAtMillis = expiresAtMillis,
                        nowMillis = System.currentTimeMillis(),
                        forwardingReady = isReadyToForward(appContext)
                    )
                }.whenComplete { _, failure ->
                    if (failure == null) {
                        pendingAcks.computeIfPresent(eventId) { _, expiry ->
                            lastDeliveryStatus = "通知已发出，等待 WEA 业务 ACK。"
                            expiry
                        }
                    } else {
                        val wasPending = pendingAcks.remove(eventId) != null
                        synchronized(seenLock) { seenEvents.remove(dedupeKey) }
                        if (wasPending) {
                            val stillCurrent = shouldPublishQueuedNotification(
                                eventGeneration = eventGeneration,
                                currentGeneration = forwardingGeneration.get(),
                                expiresAtMillis = expiresAtMillis,
                                nowMillis = System.currentTimeMillis(),
                                forwardingReady = isReadyToForward(appContext)
                            )
                            lastDeliveryStatus = if (stillCurrent) {
                                "通知发布失败：" + failure.javaClass.simpleName
                            } else {
                                "通知状态已变更；已取消尚未发送的通知。"
                            }
                        }
                    }
                }
            } catch (failure: Exception) {
                pendingAcks.remove(eventId)
                throw failure
            }
        } catch (failure: Exception) {
            synchronized(seenLock) { seenEvents.remove(dedupeKey) }
            lastDeliveryStatus = "通知转发失败：" + failure.javaClass.simpleName
        }
    }

    private fun isReadyToForward(context: Context): Boolean =
        isEnabled(context) && notificationAccessEnabled(context) && listenerBound &&
            MqttCredentialStore(context).isEnabled() && sessionReady &&
            MqttBusRuntime.snapshot().let { it.connected && MODULE_ID in it.readyModules }

    private fun reserveEvent(key: String, now: Long): Boolean = synchronized(seenLock) {
        val iterator = seenEvents.entries.iterator()
        while (iterator.hasNext()) {
            if (now - iterator.next().value > MESSAGE_LIFETIME_MS) iterator.remove()
        }
        if (key in seenEvents) return@synchronized false
        seenEvents[key] = now
        while (seenEvents.size > MAX_PENDING_ACKS) seenEvents.remove(seenEvents.entries.first().key)
        true
    }

    private fun reconcile(context: Context) {
        val appContext = context.applicationContext
        lifecycle.execute {
            try {
                val store = MqttCredentialStore(appContext)
                val settings = if (isEnabled(appContext) && notificationAccessEnabled(appContext) &&
                    listenerBound && store.isEnabled() && sessionReady) {
                    sessionSettings
                } else null
                ownerLifecycle.setDesired(settings)
            } catch (failure: Exception) {
                ownerLifecycle.setDesired(null)
                lastDeliveryStatus = "通知订阅未就绪：" + failure.javaClass.simpleName
            }
        }
    }

    private fun preferences(context: Context) =
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)

    private fun notificationAccessEnabled(context: Context): Boolean {
        val component = android.content.ComponentName(context, WeaListener::class.java).flattenToString()
        return android.provider.Settings.Secure.getString(
            context.contentResolver,
            "enabled_notification_listeners"
        )?.split(':')?.contains(component) == true
    }

    private class NotificationModule(deviceId: String) : MqttBusinessModule {
        override val moduleId: String = MODULE_ID
        private val commandTopic = "wea/devices/" + deviceId + "/commands"
        override val topicFilters: Set<String> = setOf(
            commandTopic,
            "wea/bus/replies/" + deviceId + "/+"
        )

        override fun onMessage(topic: String, message: MqttMessage) {
            if (topic != commandTopic || message.isRetained || message.payload.size > 4096) return
            val source = message.properties?.userProperties?.filter { it.key == "wea-source-device-id" }?.singleOrNull()?.value
            if (source != "wea-host") return
            try {
                val value = JSONObject(String(message.payload, UTF_8))
                val result = value.optString("result")
                if (value.optString("type") != "notification-ack" ||
                    (result != "toast-submitted" && result != "user-filtered")) return
                val eventId = value.optString("eventId")
                val deadline = pendingAcks.remove(eventId) ?: return
                if (deadline < System.currentTimeMillis()) return
                if (result == "user-filtered") {
                    lastDeliveryStatus = "Windows 已按应用与渠道屏蔽这条通知。"
                    return
                }
                acknowledged.incrementAndGet()
                lastDeliveryStatus = "WEA 已提交 Toast 并返回业务 ACK。"
            } catch (_: Exception) {
                // MQTT payloads and notification content are never written to logs.
            }
        }
    }
}
