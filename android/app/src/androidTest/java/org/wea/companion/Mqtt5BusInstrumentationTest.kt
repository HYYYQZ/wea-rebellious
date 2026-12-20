package org.wea.companion

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.eclipse.paho.mqttv5.client.IMqttToken
import org.eclipse.paho.mqttv5.client.MqttAsyncClient
import org.eclipse.paho.mqttv5.client.MqttCallback
import org.eclipse.paho.mqttv5.client.MqttConnectionOptions
import org.eclipse.paho.mqttv5.client.MqttDisconnectResponse
import org.eclipse.paho.mqttv5.client.persist.MemoryPersistence
import org.eclipse.paho.mqttv5.common.MqttException
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import java.nio.charset.StandardCharsets.UTF_8
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Debug-only MQTT 5 probe. It uses synthetic payloads and a loopback broker reached via adb reverse. */
@RunWith(AndroidJUnit4::class)
class Mqtt5BusInstrumentationTest {
    private lateinit var client: MqttAsyncClient
    private lateinit var replyExecutor: ExecutorService
    private val replies = ConcurrentHashMap<String, CompletableFuture<Pair<String, MqttMessage>>>()
    private val callbackFailure = AtomicReference<Throwable?>(null)
    private val commandReplies = LinkedBlockingQueue<MqttMessage>()
    private val reconnectReady = LinkedBlockingQueue<Boolean>()
    private val reconnectExpected = AtomicBoolean(false)

    private val replyRoot = "wea/bus/replies/wea-synthetic-android/"
    private val commandTopic = "wea/synthetic/android/command"

    @Before
    fun connect() {
        replyExecutor = Executors.newSingleThreadExecutor { task -> Thread(task, "wea-mqtt-test-reply") }
        client = MqttAsyncClient("tcp://127.0.0.1:21883", "wea-synthetic-android", MemoryPersistence())
        client.setCallback(object : MqttCallback {
            override fun disconnected(disconnectResponse: MqttDisconnectResponse?) = Unit
            override fun mqttErrorOccurred(exception: MqttException?) {
                if (exception != null && !reconnectExpected.get()) callbackFailure.compareAndSet(null, exception)
            }
            override fun messageArrived(topic: String, message: MqttMessage) {
                try {
                    if (message.isRetained) throw AssertionError("Unexpected retained synthetic MQTT message")
                    val properties = message.properties
                    val correlation = properties?.correlationData?.let { String(it, UTF_8) }
                    when {
                        topic.startsWith(replyRoot) -> {
                            val pending = correlation?.let(replies::remove)
                            if (pending == null) throw AssertionError("Missing or unmatched MQTT 5 response correlation data")
                            pending.complete(topic to message)
                        }
                        topic == commandTopic -> {
                            val responseTopic = properties?.responseTopic
                                ?: throw AssertionError("Windows request has no Response Topic")
                            val correlationData = properties.correlationData
                                ?: throw AssertionError("Windows request has no Correlation Data")
                            replyExecutor.execute {
                                try {
                                    val responseProperties = MqttProperties().apply { setCorrelationData(correlationData) }
                                    val response = MqttMessage("{\"handler\":\"android\",\"ok\":true}".toByteArray(UTF_8)).apply {
                                        setQos(1)
                                        setRetained(false)
                                        setProperties(responseProperties)
                                    }
                                    client.publish(responseTopic, response).waitForCompletion(10_000)
                                    commandReplies.offer(response)
                                } catch (failure: Throwable) {
                                    callbackFailure.compareAndSet(null, failure)
                                }
                            }
                        }
                        else -> throw AssertionError("Unexpected synthetic MQTT topic: $topic")
                    }
                } catch (failure: Throwable) {
                    callbackFailure.compareAndSet(null, failure)
                }
            }
            override fun deliveryComplete(token: IMqttToken?) = Unit
            override fun connectComplete(reconnect: Boolean, serverURI: String?) {
                if (!reconnect) return
                replyExecutor.execute {
                    try {
                        client.subscribe(replyRoot + "+", 1).waitForCompletion(15_000)
                        client.subscribe(commandTopic, 1).waitForCompletion(15_000)
                        reconnectExpected.set(false)
                        reconnectReady.offer(true)
                    } catch (failure: Throwable) {
                        callbackFailure.compareAndSet(null, failure)
                        reconnectReady.offer(false)
                    }
                }
            }
            override fun authPacketArrived(reasonCode: Int, properties: MqttProperties?) = Unit
        })

        val options = MqttConnectionOptions().apply {
            setCleanStart(true)
            setConnectionTimeout(10)
            setKeepAliveInterval(20)
            setAutomaticReconnect(true)
        }
        client.connect(options).waitForCompletion(15_000)
        assertTrue("MQTT 5 client should connect to the reverse-mapped loopback broker", client.isConnected)
        client.subscribe(replyRoot + "+", 1).waitForCompletion(10_000)
        client.subscribe(commandTopic, 1).waitForCompletion(10_000)
    }

    @After
    fun close() {
        try {
            if (::client.isInitialized) {
                if (client.isConnected) client.disconnect().waitForCompletion(5_000)
                client.close()
            }
        } finally {
            if (::replyExecutor.isInitialized) replyExecutor.shutdownNow()
        }
    }

    @Test
    fun exchangesJsonAndBinaryAndResubscribesAfterBrokerRestart() {
        val ready = request("wea/synthetic/android/ready", "{\"ready\":true}".toByteArray(UTF_8))
        assertArrayEquals("{\"ready\":true}".toByteArray(UTF_8), ready.payload)

        val json = "{\"kind\":\"synthetic-json\",\"value\":42}".toByteArray(UTF_8)
        assertArrayEquals(json, request("wea/synthetic/windows/echo", json).payload)

        val binary = byteArrayOf(0x10, 0x20, 0x30, 0x40)
        assertArrayEquals(binary, request("wea/synthetic/windows/echo", binary).payload)
        assertAndroidCommandReply()

        reconnectExpected.set(true)
        val restart = request("wea/synthetic/android/restart", "{\"restart\":true}".toByteArray(UTF_8))
        assertArrayEquals("{\"restart\":\"accepted\"}".toByteArray(UTF_8), restart.payload)

        assertEquals("Paho reconnect should complete and restore both subscriptions", true, reconnectReady.poll(30, TimeUnit.SECONDS))
        val readyAfterReconnect = request("wea/synthetic/android/ready", "{\"ready\":true}".toByteArray(UTF_8))
        assertArrayEquals("{\"ready\":true}".toByteArray(UTF_8), readyAfterReconnect.payload)

        assertArrayEquals(json, request("wea/synthetic/windows/echo", json).payload)
        assertArrayEquals(binary, request("wea/synthetic/windows/echo", binary).payload)
        assertAndroidCommandReply()
        assertNull("No unexpected MQTT callback or protocol error", callbackFailure.get())
    }

    private fun assertAndroidCommandReply() {
        val windowsCommand = commandReplies.poll(30, TimeUnit.SECONDS)
        assertNotNull("Windows service should request a correlated synthetic Android reply", windowsCommand)
        assertEquals("{\"handler\":\"android\",\"ok\":true}", String(windowsCommand!!.payload, UTF_8))
    }

    private fun request(topic: String, payload: ByteArray): MqttMessage {
        val correlation = UUID.randomUUID().toString().replace("-", "")
        val responseTopic = replyRoot + correlation
        val completion = CompletableFuture<Pair<String, MqttMessage>>()
        check(replies.putIfAbsent(correlation, completion) == null)

        val properties = MqttProperties().apply {
            setResponseTopic(responseTopic)
            setCorrelationData(correlation.toByteArray(UTF_8))
        }
        val request = MqttMessage(payload).apply {
            setQos(1)
            setRetained(false)
            setProperties(properties)
        }
        client.publish(topic, request).waitForCompletion(10_000)
        val received = try {
            completion.get(20, TimeUnit.SECONDS)
        } finally {
            replies.remove(correlation)
        }
        assertEquals(responseTopic, received.first)
        val response = received.second
        assertEquals(correlation, response.properties?.correlationData?.let { String(it, UTF_8) })
        return response
    }
}
