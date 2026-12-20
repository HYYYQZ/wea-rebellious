package org.wea.companion

import android.app.Notification
import android.os.SystemClock
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Debug-only, system-bound notification bridge. It reads extras only after the exact synthetic source gate. */
class SyntheticMqttNotificationListener : NotificationListenerService() {
    data class CapturedNotification(val packageName: String, val title: String, val text: String)
    data class PublishResult(val notification: CapturedNotification, val acknowledged: Boolean, val errorType: String?)

    companion object {
        internal const val TEST_ID = SyntheticNotificationGate.TEST_ID
        internal const val TEST_CHANNEL = SyntheticNotificationGate.TEST_CHANNEL
        internal const val TEST_TITLE = SyntheticNotificationGate.TEST_TITLE
        internal const val TEST_TEXT = SyntheticNotificationGate.TEST_TEXT

        private val active = AtomicReference<SyntheticMqttNotificationListener?>(null)
        private val listenerConnected = AtomicBoolean(false)
        private val captured = LinkedBlockingQueue<CapturedNotification>()
        private val publishResults = LinkedBlockingQueue<PublishResult>()

        internal fun awaitListenerConnected(timeoutMillis: Long): Boolean {
            val deadline = SystemClock.uptimeMillis() + timeoutMillis
            while (!listenerConnected.get() && SystemClock.uptimeMillis() < deadline) Thread.sleep(50)
            return listenerConnected.get()
        }

        internal fun awaitListenerDisconnected(timeoutMillis: Long): Boolean {
            val deadline = SystemClock.uptimeMillis() + timeoutMillis
            while (listenerConnected.get() && SystemClock.uptimeMillis() < deadline) Thread.sleep(50)
            return !listenerConnected.get()
        }

        internal fun isListenerConnected(): Boolean = listenerConnected.get()

        internal fun isBusinessEnabled(): Boolean = active.get()?.businessEnabled?.get() == true

        internal fun resetTestEvidence() {
            captured.clear()
            publishResults.clear()
        }

        internal fun connectAuthenticated(brokerPort: Int, deviceId: String, userName: String, password: String) {
            checkNotNull(active.get()) { "The exact synthetic NotificationListenerService is not connected." }
                .connectMqtt(brokerPort, deviceId, userName, password)
        }

        internal fun isMqttConnected(): Boolean = active.get()?.mqttClient?.isConnected() == true

        internal fun areSubscriptionsReady(): Boolean = active.get()?.mqttClient?.areSubscriptionsReady() == true

        internal fun expectBrokerReconnect() {
            checkNotNull(active.get()?.mqttClient) { "The authenticated MQTT session is not running." }.expectBrokerReconnect()
        }

        internal fun nextReconnectSubscriptions(timeout: Long, unit: TimeUnit): Boolean? =
            active.get()?.mqttClient?.nextReconnectSubscriptions(timeout, unit)

        internal fun awaitCaptured(timeoutMillis: Long): CapturedNotification? =
            captured.poll(timeoutMillis, TimeUnit.MILLISECONDS)

        internal fun awaitPublishResult(timeoutMillis: Long): PublishResult? =
            publishResults.poll(timeoutMillis, TimeUnit.MILLISECONDS)

        internal fun stopAuthenticatedBridge() {
            active.get()?.closeMqtt()
        }
    }

    private val publisher = Executors.newSingleThreadExecutor { task -> Thread(task, "wea-synthetic-mqtt-publisher") }
    private val publishInProgress = AtomicBoolean(false)
    private val businessEnabled = AtomicBoolean(false)
    @Volatile private var mqttClient: MqttBusDebugClient? = null

    override fun onListenerConnected() {
        super.onListenerConnected()
        active.set(this)
        listenerConnected.set(true)
    }

    override fun onListenerDisconnected() {
        listenerConnected.set(false)
        closeMqtt()
        active.compareAndSet(this, null)
        super.onListenerDisconnected()
    }

    override fun onDestroy() {
        listenerConnected.set(false)
        closeMqtt()
        active.compareAndSet(this, null)
        publisher.shutdownNow()
        super.onDestroy()
    }

    private fun connectMqtt(brokerPort: Int, deviceId: String, userName: String, password: String) {
        check(listenerConnected.get()) { "The system notification listener is not ready." }
        closeMqtt()
        val client = MqttBusDebugClient(brokerPort, deviceId, userName, password)
        mqttClient = client
        try {
            client.connect()
            check(client.isConnected()) { "Authenticated MQTT CONNECT did not complete." }
            check(client.areSubscriptionsReady()) { "Android command and reply subscriptions are not ready." }
            businessEnabled.set(true)
        } catch (failure: Throwable) {
            closeMqtt()
            throw failure
        }
    }

    private fun closeMqtt() {
        businessEnabled.set(false)
        val client = mqttClient
        mqttClient = null
        try {
            client?.close()
        } catch (_: Throwable) {
            // Never log credentials or notification content during service shutdown.
        }
    }

    override fun onNotificationPosted(sbn: StatusBarNotification?) {
        if (!businessEnabled.get()) return
        if (sbn == null) return
        val notification = sbn.notification ?: return
        if (!SyntheticNotificationGate.acceptsEnvelope(sbn.packageName, sbn.id, notification.channelId)) return

        // Do not access title/body or other extras until exact test package, ID and channel match.
        val extras = notification.extras ?: return
        val title = extras.getCharSequence(Notification.EXTRA_TITLE)?.toString().orEmpty()
        val text = extras.getCharSequence(Notification.EXTRA_TEXT)?.toString().orEmpty()
        if (!SyntheticNotificationGate.acceptsPayload(title, text)) return

        val event = CapturedNotification(sbn.packageName, title, text)
        captured.offer(event)
        val client = mqttClient ?: return
        if (!publishInProgress.compareAndSet(false, true)) return

        try {
            publisher.execute {
                var acknowledged = false
                var errorType: String? = null
                try {
                    acknowledged = client.publishSyntheticNotificationAndAwaitToast(
                        sourcePackage = event.packageName,
                        appName = "WEA synthetic test",
                        title = event.title,
                        text = event.text
                    )
                } catch (failure: Throwable) {
                    errorType = failure.javaClass.simpleName
                } finally {
                    publishResults.offer(PublishResult(event, acknowledged, errorType))
                    publishInProgress.set(false)
                }
            }
        } catch (_: RejectedExecutionException) {
            publishInProgress.set(false)
        }
    }
}
