package org.wea.companion

import org.eclipse.paho.mqttv5.client.IMqttToken
import org.eclipse.paho.mqttv5.client.MqttAsyncClient
import org.eclipse.paho.mqttv5.client.MqttCallback
import org.eclipse.paho.mqttv5.client.MqttConnectionOptions
import org.eclipse.paho.mqttv5.client.persist.MemoryPersistence
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.InvocationHandler
import java.lang.reflect.Proxy
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.CancellationException
import java.util.concurrent.ExecutionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class MqttBusConnectionTest {
    @Test fun sessionHandoverWaitsForOldSocketAndIgnoresStaleScopedRelease() {
        val registry = MqttBusConnectionRegistry { error("Unscoped connection must not be created") }
        val legacy = settings()
        val second = legacy.copy(port=PairedDesktopBrokerProbe.PORT, password="independent-fixture")
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val entered = CountDownLatch(1)
        val finish = CountDownLatch(1)
        val commands = TestModule("commands", setOf("wea/device/commands"))
        fun open(s: MqttConnectionSettings, trust: PairedDesktopBusinessTrust?) =
            registry.acquire(s,"service",listOf(commands),factoryOverride={
                MqttBusConnection(s,trust,factory={ uri,id -> FakeMqttAsyncClient(uri,id).also(clients::add) })
            })
        open(legacy,null).get(5,TimeUnit.SECONDS)
        registry.acquire(legacy,"notification",joinOnly=true).get(5,TimeUnit.SECONDS)
        clients[0].forceCloseAction = { entered.countDown(); check(finish.await(5,TimeUnit.SECONDS)) }
        try {
            val drain = registry.retire(legacy)
            assertTrue(entered.await(5,TimeUnit.SECONDS))
            val pin = PairedDesktopBusinessTrust(ByteArray(32) { 7 })
            assertThrows(ExecutionException::class.java) { open(second,pin).get(5,TimeUnit.SECONDS) }
            assertThrows(ExecutionException::class.java) { registry.acquire(second,"would-be-plaintext").get(5,TimeUnit.SECONDS) }
            assertEquals(1,clients.size)
            finish.countDown()
            drain.get(5,TimeUnit.SECONDS)
            assertFalse(clients[0].isConnected)
            open(second,pin).get(5,TimeUnit.SECONDS)
            assertEquals("ssl://127.0.0.1:21885",clients[1].serverURI)
            registry.acquire(second,"notification",joinOnly=true).get(5,TimeUnit.SECONDS)
            registry.releaseFor(legacy,"notification").get(5,TimeUnit.SECONDS)
            assertEquals(2,registry.snapshot().activeOwners)
            registry.retire(second).get(5,TimeUnit.SECONDS)
            assertFalse(clients[1].isConnected)
        } finally { finish.countDown() }
    }
    @Test fun ordinaryClipboardWritesOnlyWhenEnabledAndCurrent() {
        val writes = CopyOnWriteArrayList<String>()
        val module = MqttSyntheticClipboardModule(settings().deviceId, { writes.add(it) }, { 1000L }, syntheticOnly = false)
        val topic = module.topicFilters.single()
        fun message(id: String, text: String, expiry: Long = 2000L) = MqttMessage(text.toByteArray()).apply {
            properties = MqttProperties().apply { messageExpiryInterval = 1L; userProperties = listOf(UserProperty("wea-source-device-id", "wea-host"), UserProperty("wea-message-id", id), UserProperty("wea-expires-at-utc-ms", expiry.toString())) }
        }
        val sample = "WEA-CLIP-TEXT-1\nsynthetic text"
        module.onSessionMessage(topic, message("a".repeat(32), sample)) { true }; assertTrue(writes.isEmpty())
        module.setEnabled(true)
        module.onSessionMessage(topic, message("a".repeat(32), sample)) { true }
        module.onSessionMessage(topic, message("a".repeat(32), sample)) { true }
        module.onSessionMessage(topic, message("b".repeat(32), sample, 1000L)) { true }
        module.onSessionMessage(topic, message("c".repeat(32), sample)) { false }
        module.onSessionMessage(topic, message("d".repeat(32), "not a versioned clipboard message")) { true }
        module.setEnabled(false)
        module.onSessionMessage(topic, message("e".repeat(32), sample)) { true }
        assertEquals(listOf("synthetic text"), writes.toList())
    }
    @Test
    fun syntheticClipboardUsesSessionModuleAndWritesOnlyOnce() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val connection = newConnection(clients)
        val writes = CopyOnWriteArrayList<String>()
        val module = MqttSyntheticClipboardModule(settings().deviceId, { writes.add(it) }, { 1000L })
        val topic = module.topicFilters.single()
        fun message(id: String, expiry: Long = 2000L) = MqttMessage("{\"type\":\"synthetic-clipboard-text\",\"version\":1,\"text\":\"WEA synthetic clipboard\"}".toByteArray()).apply {
            properties = MqttProperties().apply {
                messageExpiryInterval = 1L
                userProperties = listOf(UserProperty("wea-source-device-id", "wea-host"), UserProperty("wea-message-id", id), UserProperty("wea-expires-at-utc-ms", expiry.toString()))
            }
        }
        connection.acquire("clipboard-test", listOf(module)).get(5, TimeUnit.SECONDS)
        val client = clients.single()
        assertTrue(client.subscribedFilters.contains(topic))
        client.deliver(topic, message("a".repeat(32)))
        connection.publish("clipboard-test", topic, MqttMessage(byteArrayOf(0))).get(5, TimeUnit.SECONDS)
        assertTrue(writes.isEmpty())
        module.setEnabled(true)
        client.deliver(topic, message("a".repeat(32)))
        client.deliver(topic, message("a".repeat(32)))
        client.deliver(topic, message("b".repeat(32), 1000L))
        connection.publish("clipboard-test", topic, MqttMessage(byteArrayOf(0))).get(5, TimeUnit.SECONDS)
        assertEquals(listOf("WEA synthetic clipboard"), writes.toList())
        connection.release("clipboard-test").get(5, TimeUnit.SECONDS)
        module.onSessionMessage(topic, message("c".repeat(32))) { false }
        assertEquals(1, writes.size)
    }
    @Test
    fun duplicateOwnerAcquireDoesNotRemoveExistingOwnerOrModule() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val connection = newConnection(clients)
        val module = TestModule("notifications", setOf("wea/device/commands"))

        connection.acquire("session", listOf(module)).get(5, TimeUnit.SECONDS)
        assertThrows(ExecutionException::class.java) {
            connection.acquire("session", listOf(module)).get(5, TimeUnit.SECONDS)
        }

        val snapshot = connection.snapshot()
        assertTrue(snapshot.connected)
        assertEquals(1, snapshot.activeOwners)
        assertEquals(setOf("notifications"), snapshot.activeModules)
        assertEquals(setOf("notifications"), snapshot.readyModules)

        connection.release("session").get(5, TimeUnit.SECONDS)
        assertFalse(connection.snapshot().connected)
    }

    @Test
    fun rejectedSubackRollsBackPartialModuleAndAllowsRetry() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val connection = newConnection(clients)
        connection.acquire("session").get(5, TimeUnit.SECONDS)
        val connectedClient = clients.single()
        connectedClient.subscriptionReasonCodes = { filter ->
            if (filter == "a/allowed") intArrayOf(1) else intArrayOf(0x87)
        }
        val module = TestModule("notifications", setOf("a/allowed", "b/rejected"))

        assertThrows(ExecutionException::class.java) {
            connection.acquire("notification-module", listOf(module)).get(5, TimeUnit.SECONDS)
        }

        val rolledBack = connection.snapshot()
        assertTrue(rolledBack.connected)
        assertEquals(1, rolledBack.activeOwners)
        assertTrue(rolledBack.activeModules.isEmpty())
        assertTrue(rolledBack.readyModules.isEmpty())
        assertEquals(listOf("a/allowed"), connectedClient.unsubscribedFilters.toList())

        connectedClient.subscriptionReasonCodes = { intArrayOf(1) }
        val retried = connection.acquire("notification-module", listOf(module)).get(5, TimeUnit.SECONDS)
        assertEquals(setOf("notifications"), retried.readyModules)
        assertEquals(2, connectedClient.subscribedFilters.count { it == "a/allowed" })

        connection.release("notification-module").get(5, TimeUnit.SECONDS)
        connection.release("session").get(5, TimeUnit.SECONDS)
    }

    @Test
    fun disconnectedConnectionCannotReportReadyModules() {
        val module = TestModule("notifications", setOf("wea/device/commands"))
        assertTrue(readyBusinessModules(true, listOf(module), setOf("wea/device/commands")).contains("notifications"))
        assertTrue(readyBusinessModules(false, listOf(module), setOf("wea/device/commands")).isEmpty())
    }

    @Test
    fun queuedAcquirePreventsIdleReleaseFromShuttingDownConnection() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val registry = MqttBusConnectionRegistry { settings -> newConnection(settings, clients) }
        registry.acquire(settings(), "first-session").get(5, TimeUnit.SECONDS)

        val firstClient = clients.single()
        val disconnectEntered = CountDownLatch(1)
        val allowDisconnect = CountDownLatch(1)
        firstClient.disconnectWaitAction = {
            disconnectEntered.countDown()
            check(allowDisconnect.await(5, TimeUnit.SECONDS))
        }

        val release = registry.release("first-session")
        assertTrue(disconnectEntered.await(5, TimeUnit.SECONDS))
        val acquire = registry.acquire(settings(), "second-session")
        allowDisconnect.countDown()

        assertEquals(0, release.get(5, TimeUnit.SECONDS).activeOwners)
        val acquired = acquire.get(5, TimeUnit.SECONDS)
        assertTrue(acquired.connected)
        assertEquals(1, acquired.activeOwners)
        assertEquals(2, clients.size)

        registry.release("second-session").get(5, TimeUnit.SECONDS)
    }

    @Test
    fun disabledSessionCanRestartAndRestoreItsSubscriptions() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val registry = MqttBusConnectionRegistry { settings -> newConnection(settings, clients) }
        val module = TestModule("notifications", setOf("wea/device/commands"))

        val first = registry.acquire(settings(), "session", listOf(module)).get(5, TimeUnit.SECONDS)
        assertEquals(setOf("notifications"), first.readyModules)
        assertEquals(1, clients.single().subscribedFilters.size)

        val stopped = registry.release("session").get(5, TimeUnit.SECONDS)
        assertFalse(stopped.connected)
        assertFalse(registry.snapshot().connected)

        val restarted = registry.acquire(settings(), "session", listOf(module)).get(5, TimeUnit.SECONDS)
        assertTrue(restarted.connected)
        assertEquals(1, restarted.activeOwners)
        assertEquals(setOf("notifications"), restarted.readyModules)
        assertEquals(2, clients.size)
        assertEquals(listOf("wea/device/commands"), clients.last().subscribedFilters.toList())

        registry.release("session").get(5, TimeUnit.SECONDS)
    }

    @Test
    fun identitySwitchWaitsUntilPendingReleaseFinishes() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val registry = MqttBusConnectionRegistry { settings -> newConnection(settings, clients) }
        registry.acquire(settings(), "first-session").get(5, TimeUnit.SECONDS)

        val disconnectEntered = CountDownLatch(1)
        val allowDisconnect = CountDownLatch(1)
        clients.single().disconnectWaitAction = {
            disconnectEntered.countDown()
            check(allowDisconnect.await(5, TimeUnit.SECONDS))
        }

        val release = registry.release("first-session")
        assertTrue(disconnectEntered.await(5, TimeUnit.SECONDS))
        val differentIdentity = settings().copy(port = 21884)
        assertThrows(ExecutionException::class.java) {
            registry.acquire(differentIdentity, "second-session").get(5, TimeUnit.SECONDS)
        }
        allowDisconnect.countDown()
        release.get(5, TimeUnit.SECONDS)

        val switched = registry.acquire(differentIdentity, "second-session").get(5, TimeUnit.SECONDS)
        assertTrue(switched.connected)
        assertEquals(1, switched.activeOwners)
        assertEquals(2, clients.size)
        registry.release("second-session").get(5, TimeUnit.SECONDS)
    }

    @Test
    fun queuedPublishRechecksAuthorizationImmediatelyBeforeMqttSubmission() {
        val clients = CopyOnWriteArrayList<FakeMqttAsyncClient>()
        val connection = newConnection(clients)
        connection.acquire("session").get(5, TimeUnit.SECONDS)
        val client = clients.single()
        val firstPublishEntered = CountDownLatch(1)
        val allowFirstPublishToFinish = CountDownLatch(1)
        val waitCalls = AtomicInteger()
        client.publishWaitAction = {
            if (waitCalls.incrementAndGet() == 1) {
                firstPublishEntered.countDown()
                check(allowFirstPublishToFinish.await(5, TimeUnit.SECONDS))
            }
        }

        val topic = "wea/devices/test/notifications"
        val first = connection.publish("session", topic, MqttMessage(byteArrayOf(1)))
        assertTrue(firstPublishEntered.await(5, TimeUnit.SECONDS))

        val allowed = AtomicBoolean(true)
        val authorizationChecks = AtomicInteger()
        val queued = connection.publishIf("session", topic, MqttMessage(byteArrayOf(2))) {
            authorizationChecks.incrementAndGet()
            allowed.get()
        }
        assertEquals(0, authorizationChecks.get())
        allowed.set(false)
        allowFirstPublishToFinish.countDown()

        first.get(5, TimeUnit.SECONDS)
        assertThrows(CancellationException::class.java) { queued.get(5, TimeUnit.SECONDS) }
        assertEquals(1, authorizationChecks.get())
        assertEquals(listOf(topic), client.publishedTopics.toList())
        connection.release("session").get(5, TimeUnit.SECONDS)
    }

    private fun newConnection(clients: MutableList<FakeMqttAsyncClient>): MqttBusConnection =
        newConnection(settings(), clients)

    private fun newConnection(
        settings: MqttConnectionSettings,
        clients: MutableList<FakeMqttAsyncClient>
    ): MqttBusConnection = MqttBusConnection(settings) { serverUri, clientId ->
        FakeMqttAsyncClient(serverUri, clientId).also(clients::add)
    }

    private fun settings() = MqttConnectionSettings(
        port = 21883,
        deviceId = "6df1e097-2dac-4ddd-9e53-fbcee9011a41",
        userName = "synthetic-test-device",
        password = "synthetic-test-password"
    )

    private class TestModule(
        override val moduleId: String,
        override val topicFilters: Set<String>
    ) : MqttBusinessModule {
        override fun onMessage(topic: String, message: MqttMessage) = Unit
    }

    private class FakeMqttAsyncClient(serverUri: String, clientId: String) :
        MqttAsyncClient(serverUri, clientId, MemoryPersistence()) {
        @Volatile private var connected = false
        @Volatile var subscriptionReasonCodes: (String) -> IntArray = { intArrayOf(1) }
        @Volatile var forceCloseAction: () -> Unit = {}
        override fun disconnectForcibly(quiesce: Long, timeout: Long, sendDisconnectPacket: Boolean) { connected = false }
        override fun close(force: Boolean) { forceCloseAction(); close() }

        @Volatile var disconnectWaitAction: () -> Unit = {}
        @Volatile var publishWaitAction: () -> Unit = {}
        val subscribedFilters = CopyOnWriteArrayList<String>()
        val unsubscribedFilters = CopyOnWriteArrayList<String>()
        val publishedTopics = CopyOnWriteArrayList<String>()
        private var callback: MqttCallback? = null

        fun deliver(topic: String, message: MqttMessage) { callback?.messageArrived(topic, message) }

        override fun setCallback(callback: MqttCallback) {
            this.callback = callback
        }

        override fun connect(options: MqttConnectionOptions): IMqttToken {
            connected = true
            return completedToken()
        }

        override fun isConnected(): Boolean = connected

        override fun subscribe(topic: String, qos: Int): IMqttToken {
            subscribedFilters.add(topic)
            return completedToken(subscriptionReasonCodes(topic))
        }

        override fun unsubscribe(topicFilter: String): IMqttToken {
            unsubscribedFilters.add(topicFilter)
            return completedToken(intArrayOf(0))
        }

        override fun disconnect(): IMqttToken {
            connected = false
            return completedToken(onWait = disconnectWaitAction)
        }

        override fun publish(topic: String, message: MqttMessage): IMqttToken {
            publishedTopics.add(topic)
            return completedToken(onWait = publishWaitAction)
        }

        override fun close() {
            connected = false
            callback = null
        }
    }

    private companion object {
        fun completedToken(reasonCodes: IntArray = intArrayOf(), onWait: () -> Unit = {}): IMqttToken {
            val handler = InvocationHandler { proxy, method, arguments ->
                when (method.name) {
                    "waitForCompletion" -> { onWait(); null }
                    "getReasonCodes" -> reasonCodes
                    "getGrantedQos" -> reasonCodes
                    "getException" -> null
                    "isComplete" -> true
                    "getMessageId" -> 1
                    "getTopics" -> emptyArray<String>()
                    "getSessionPresent" -> false
                    "toString" -> "FakeMqttToken"
                    "hashCode" -> System.identityHashCode(proxy)
                    "equals" -> proxy === arguments?.firstOrNull()
                    else -> when (method.returnType) {
                        java.lang.Boolean.TYPE -> false
                        java.lang.Integer.TYPE -> 0
                        java.lang.Long.TYPE -> 0L
                        else -> null
                    }
                }
            }
            return Proxy.newProxyInstance(IMqttToken::class.java.classLoader, arrayOf(IMqttToken::class.java), handler) as IMqttToken
        }
    }
}
