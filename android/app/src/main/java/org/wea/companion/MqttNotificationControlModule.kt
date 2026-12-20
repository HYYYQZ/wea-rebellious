package org.wea.companion

import android.content.Context
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import java.nio.charset.StandardCharsets.UTF_8
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

/** Status and explicit enable/disable commands over the existing authenticated device session. */
internal class MqttNotificationControlModule(
    context: Context,
    private val settings: MqttConnectionSettings,
    private val ownerId: String
) : MqttBusinessModule, SessionBoundMqttModule {
    private val appContext = context.applicationContext
    private val deviceId = settings.normalizedDeviceId
    private val commandTopic = "wea/devices/$deviceId/commands"
    private val commandGate = NotificationCommandGate()
    private val lifetime = NotificationControlLifetime()
    fun invalidate() = lifetime.invalidate()

    override val moduleId: String = "android-notification-control"
    override val topicFilters: Set<String> = setOf(commandTopic)

    override fun onMessage(topic: String, message: MqttMessage) {
        // Notification control requires the shared connection's session guard.
    }

    override fun onSessionMessage(topic: String, message: MqttMessage, current: () -> Boolean) {
        if (topic != commandTopic || message.isRetained) return
        val properties = message.properties ?: return
        if (properties.userProperties.orEmpty().filter { it.key == SOURCE_ID_PROPERTY }.map { it.value } != listOf(HOST_ID)) return
        val expiresAt = properties.userProperties.orEmpty()
            .filter { it.key == EXPIRES_AT_PROPERTY }
            .map { it.value }
            .singleOrNull()
            ?.toLongOrNull()
            ?: return
        if (expiresAt <= System.currentTimeMillis()) return

        val correlationData = properties.correlationData ?: return
        val correlationId = String(correlationData, UTF_8)
        if (!CORRELATION_PATTERN.matches(correlationId)) return
        val responseTopic = properties.responseTopic ?: return
        if (responseTopic != "$RESPONSE_PREFIX$correlationId") return

        val payload = message.payload.copyOf()
        val action = NotificationBridgeControlProtocol.readRequest(payload) ?: return
        if (action != NotificationBridgeControlProtocol.Action.STATUS && !commandGate.admit(correlationId, expiresAt, System.currentTimeMillis())) return
        try {
            worker.execute {
                if (!lifetime.isActive() || !commandGate.canApply(expiresAt, System.currentTimeMillis(), current)) return@execute
                val response = runCatching { NotificationBridgeControlProtocol.process(payload, expiresAt, System::currentTimeMillis, current) { execute(it, expiresAt, current) } }.getOrNull()
                if (response != null && lifetime.isActive() && current()) publishReply(responseTopic, correlationData, expiresAt, response)
            }
        } catch (_: RejectedExecutionException) {
            // The bounded worker prevents a command burst from blocking Paho's callback thread.
        }
    }

    private fun execute(action: NotificationBridgeControlProtocol.Action, expiry: Long, current: () -> Boolean): NotificationBridgeControlProtocol.Status {
        when (action) {
            NotificationBridgeControlProtocol.Action.STATUS -> Unit
            NotificationBridgeControlProtocol.Action.ENABLE -> {
                val before = status()
                if (!before.notificationAccessGranted) return before.copy(errorCode = "notification-access-required")
                if (!before.listenerBound) return before.copy(errorCode = "notification-listener-not-bound")
                if (!before.mqttEnabled || !before.mqttConnected) return before.copy(errorCode = "mqtt-session-not-ready")
                lifetime.runIfActive { check(commandGate.canApply(expiry, System.currentTimeMillis(), current)); AndroidNotificationForwarder.setEnabled(appContext, true) } ?: error("control module is inactive")
                return awaitStatus(enabled = true)
            }
            NotificationBridgeControlProtocol.Action.DISABLE -> {
                lifetime.runIfActive { check(commandGate.canApply(expiry, System.currentTimeMillis(), current)); AndroidNotificationForwarder.setEnabled(appContext, false) } ?: error("control module is inactive")
                return awaitStatus(enabled = false)
            }
        }
        return status()
    }

    private fun awaitStatus(enabled: Boolean): NotificationBridgeControlProtocol.Status {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(10)
        var current = status()
        while (System.nanoTime() < deadline) {
            if (enabled && (!current.notificationAccessGranted || !current.listenerBound || !current.mqttConnected)) return current
            if (enabled && current.forwardingEnabled && current.notificationSubscriptionReady) return current
            if (!enabled && !current.forwardingEnabled && !current.notificationSubscriptionReady) return current
            Thread.sleep(100)
            current = status()
        }
        return current.copy(errorCode = if (enabled) "notification-subscription-timeout" else "notification-subscription-release-timeout")
    }

    private fun status(errorCode: String = ""): NotificationBridgeControlProtocol.Status =
        AndroidNotificationForwarder.status(appContext).let { state ->
            NotificationBridgeControlProtocol.Status(
                forwardingEnabled = state.forwardingEnabled,
                notificationAccessGranted = state.notificationAccessGranted,
                listenerBound = state.listenerBound,
                mqttEnabled = state.mqttEnabled,
                mqttConnected = state.mqttConnected,
                notificationSubscriptionReady = state.notificationSubscriptionReady,
                errorCode = errorCode
            )
        }

    private fun publishReply(topic: String, correlationData: ByteArray, requestExpiry: Long, payload: ByteArray) {
        val now = System.currentTimeMillis()
        val expiresAt = minOf(requestExpiry, now + MAX_REPLY_LIFETIME_MS)
        if (expiresAt <= now) return
        val expirySeconds = maxOf(1L, TimeUnit.MILLISECONDS.toSeconds(expiresAt - now))
        val properties = MqttProperties().apply {
            setCorrelationData(correlationData.copyOf())
            setMessageExpiryInterval(expirySeconds)
            setUserProperties(listOf(
                UserProperty(MESSAGE_ID_PROPERTY, UUID.randomUUID().toString().replace("-", "")),
                UserProperty(EXPIRES_AT_PROPERTY, expiresAt.toString()),
                UserProperty(SOURCE_ID_PROPERTY, deviceId)
            ))
        }
        val reply = MqttMessage(payload).apply {
            qos = 1
            isRetained = false
            this.properties = properties
        }
        MqttBusRuntime.connectionFor(settings).publish(ownerId, topic, reply).whenComplete { _, _ -> }
    }

    private companion object {
        const val HOST_ID = "wea-host"
        const val SOURCE_ID_PROPERTY = "wea-source-device-id"
        const val EXPIRES_AT_PROPERTY = "wea-expires-at-utc-ms"
        const val MESSAGE_ID_PROPERTY = "wea-message-id"
        const val RESPONSE_PREFIX = "wea/bus/replies/$HOST_ID/"
        const val MAX_REPLY_LIFETIME_MS = 60_000L
        val CORRELATION_PATTERN = Regex("^[A-Za-z0-9._-]{1,128}$")
        val worker = ThreadPoolExecutor(1, 1, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue(4)) { task ->
            Thread(task, "wea-notification-control").apply { isDaemon = true }
        }
    }
}
