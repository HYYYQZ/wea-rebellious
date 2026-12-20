package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.json.JSONObject
import java.nio.charset.StandardCharsets.UTF_8
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Debug-only fixed synthetic notification driver over the product's shared MQTT connection. */
class MqttBusDebugClient(
    brokerPort: Int,
    deviceId: String,
    userName: String,
    password: String
) : AutoCloseable {
    private val normalizedDeviceId = UUID.fromString(deviceId).toString()
    private val ownerId = "synthetic-notification-test"
    private val notificationTopic = "wea/devices/$normalizedDeviceId/notifications"
    private val commandTopic = "wea/devices/$normalizedDeviceId/commands"
    private val replyTopic = "wea/bus/replies/$normalizedDeviceId/+"
    private val acknowledgements = java.util.concurrent.ConcurrentHashMap<String, CompletableFuture<Boolean>>()
    private val callbackFailure = AtomicReference<Throwable?>(null)
    private val reconnectSubscriptions = LinkedBlockingQueue<Boolean>()
    private val reconnectExpected = AtomicBoolean(false)
    private val testStarted = AtomicBoolean(false)
    private val connectionLost = AtomicBoolean(false)
    private val moduleId = "synthetic-notification-test"
    private val module = object : MqttBusinessModule {
        override val moduleId: String = this@MqttBusDebugClient.moduleId
        override val topicFilters: Set<String> = setOf(commandTopic, replyTopic)

        override fun onMessage(topic: String, message: MqttMessage) {
            if (topic != commandTopic || message.isRetained) {
                callbackFailure.compareAndSet(null, IllegalStateException("Unexpected MQTT business command."))
                return
            }
            try {
                val source = message.properties?.userProperties?.firstOrNull { it.key == "wea-source-device-id" }?.value
                if (source != "wea-host") throw SecurityException("Command did not come from the authenticated WEA host.")
                val payload = JSONObject(String(message.payload, UTF_8))
                if (payload.optString("type") != "notification-ack" || payload.optString("result") != "toast-submitted")
                    throw IllegalStateException("Unexpected WEA business acknowledgement.")
                acknowledgements.remove(payload.getString("eventId"))?.complete(true)
            } catch (failure: Throwable) {
                callbackFailure.compareAndSet(null, failure)
            }
        }
    }
    private val bus: MqttBusConnection
    private val stateListener: AutoCloseable

    init {
        require(brokerPort in 1..65535)
        require(userName.isNotBlank() && userName.length <= 128)
        require(password.isNotBlank() && password.length <= 512)
        val settings = MqttConnectionSettings(brokerPort, normalizedDeviceId, userName, password)
        MqttBusRuntime.acquire(settings, ownerId, listOf(module)).get(20, TimeUnit.SECONDS)
        bus = MqttBusRuntime.connectionFor(settings)
        stateListener = bus.addStateListener { state ->
            if (!testStarted.get()) return@addStateListener
            if (!state.connected) connectionLost.set(true)
            if (connectionLost.get() && moduleId in state.readyModules) {
                connectionLost.set(false)
                if (reconnectExpected.compareAndSet(true, false)) reconnectSubscriptions.offer(true)
            }
        }
    }

    fun connect(timeoutMillis: Long = 15_000) {
        val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMillis)
        while (System.nanoTime() < deadline) {
            val state = bus.snapshot()
            if (state.connected && moduleId in state.readyModules) {
                testStarted.set(true)
                callbackFailure.get()?.let { throw IllegalStateException("MQTT callback reported a protocol failure.", it) }
                return
            }
            Thread.sleep(50)
        }
        throw IllegalStateException("Authenticated MQTT CONNECT or Android SUBACK did not complete.")
    }

    fun isConnected(): Boolean = bus.snapshot().connected
    fun areSubscriptionsReady(): Boolean = moduleId in bus.snapshot().readyModules
    fun nextReconnectSubscriptions(timeout: Long, unit: TimeUnit): Boolean? = reconnectSubscriptions.poll(timeout, unit)

    fun publishSyntheticNotificationAndAwaitToast(
        timeoutMillis: Long = 25_000,
        sourcePackage: String = "com.android.settings",
        appName: String = "WEA synthetic test",
        title: String = "WEA synthetic MQTT notification",
        text: String = "Fixed synthetic content; no real notification data."
    ): Boolean {
        check(isConnected()) { "MQTT client is disconnected." }
        check(areSubscriptionsReady()) { "Android business subscriptions are not ready." }
        callbackFailure.get()?.let { throw IllegalStateException("MQTT callback failed.", it) }

        val eventId = UUID.randomUUID().toString()
        val messageId = UUID.randomUUID().toString().replace("-", "")
        val expiresAtMillis = System.currentTimeMillis() + TimeUnit.MINUTES.toMillis(2)
        val payload = JSONObject()
            .put("version", 1)
            .put("type", "notification")
            .put("synthetic", true)
            .put("package", sourcePackage)
            .put("appName", appName)
            .put("title", title)
            .put("text", text)
            .put("sensitive", true)
            .put("eventId", eventId)
            .toString()
            .toByteArray(UTF_8)
        val properties = MqttProperties().apply {
            setMessageExpiryInterval(120L)
            setUserProperties(listOf(
                UserProperty("wea-message-id", messageId),
                UserProperty("wea-expires-at-utc-ms", expiresAtMillis.toString())
            ))
        }
        val completion = CompletableFuture<Boolean>()
        check(acknowledgements.putIfAbsent(eventId, completion) == null)
        try {
            val message = MqttMessage(payload).apply {
                qos = 1
                isRetained = false
                this.properties = properties
            }
            bus.publish(ownerId, notificationTopic, message).get(15, TimeUnit.SECONDS)
            val accepted = completion.get(timeoutMillis, TimeUnit.MILLISECONDS)
            callbackFailure.get()?.let { throw IllegalStateException("MQTT callback failed.", it) }
            return accepted
        } finally {
            acknowledgements.remove(eventId)
        }
    }

    fun expectBrokerReconnect() { reconnectExpected.set(true) }

    override fun close() {
        stateListener.close()
        MqttBusRuntime.release(ownerId).get(10, TimeUnit.SECONDS)
    }
}
