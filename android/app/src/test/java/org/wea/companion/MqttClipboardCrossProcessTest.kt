package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

class MqttClipboardCrossProcessTest {
    @Test(timeout = 45000)
    fun realBrokerWindowsSenderAndAndroidSession() {
        val host = System.getenv("WEA_CLIPBOARD_TEST_HOST")
        assumeTrue(!host.isNullOrBlank())
        val process = ProcessBuilder(host, "--clipboard-cross-process").redirectErrorStream(true).start()
        val reader = process.inputStream.bufferedReader()
        val writer = process.outputStream.bufferedWriter()
        var connection: MqttBusConnection? = null
        try {
            val port = reader.readLine().toInt()
            val settings = MqttConnectionSettings(port, "6df1e097-2dac-4ddd-9e53-fbcee9011a41", "fixture-device", "fixture-device-password")
            val writes = LinkedBlockingQueue<String>()
            val clock = AtomicLong(System.currentTimeMillis())
            val module = MqttSyntheticClipboardModule(settings.deviceId, { writes.offer(it) }, { clock.get() })
            val images = LinkedBlockingQueue<Int>()
            val imageModule = MqttSyntheticPngModule(settings.deviceId, { bytes, current -> if (current()) images.offer(bytes.size) }, { clock.get() })
            connection = MqttBusConnection(settings)
            val session = connection
            val grants = LinkedBlockingQueue<Pair<java.util.UUID, () -> Boolean>>()
            val grantModule = ReverseTextGrantModule(java.util.UUID.fromString(settings.deviceId)) { id, current ->
                grants.offer(id to current)
            }
            assertTrue(session.acquire("cross-fixture", listOf(module, imageModule, grantModule)).get(8, TimeUnit.SECONDS).readyModules.containsAll(listOf(module.moduleId, imageModule.moduleId, grantModule.moduleId)))
            // The fixture triggers desktop opt-in; the grant is delivered only via the authenticated MQTT session.
            writer.write("reverse-arm\n"); writer.flush()
            assertEquals("armed", reader.readLine())
            val (grant, current) = grants.poll(5, TimeUnit.SECONDS) ?: error("MQTT grant missing")
            val sender = ReverseTextPreviewSender(java.util.UUID.fromString(settings.deviceId), grant, current) { topic, packet, mayPublish ->
                session.publishIf("cross-fixture", topic, packet, mayPublish)
            }
            assertTrue(runCatching { sender.submit("marked remote", excludedOrigin = true) }.isFailure)
            sender.submit("hello 世界 🙂\nsecond line", excludedOrigin = false).get(8, TimeUnit.SECONDS)
            assertTrue(runCatching { sender.submit("hello 世界 🙂\nsecond line", excludedOrigin = false) }.isFailure)
            writer.write("reverse-count\n"); writer.flush()
            assertEquals("1", reader.readLine())
            writer.write("reverse-arm\n"); writer.flush()
            assertEquals("armed", reader.readLine())
            val (rejectedGrant, rejectedCurrent) = grants.poll(5, TimeUnit.SECONDS) ?: error("MQTT grant missing")
            val rejected = ReverseTextPreviewSender(java.util.UUID.fromString(settings.deviceId), rejectedGrant, rejectedCurrent) { topic, packet, mayPublish ->
                session.publishIf("cross-fixture", topic, packet, mayPublish)
            }
            val refusal = runCatching { rejected.submit("synthetic Windows write refusal", excludedOrigin = false).get(8, TimeUnit.SECONDS) }
            assertTrue(refusal.exceptionOrNull() is java.util.concurrent.ExecutionException)
            writer.write("reverse-count\n"); writer.flush()
            assertEquals("0", reader.readLine())
            fun send() { writer.write("send\n"); writer.flush(); assertEquals("sent", reader.readLine()) }
            fun sendPng() { writer.write("png\n"); writer.flush(); assertEquals("sent", reader.readLine()) }

            send()
            assertEquals(null, writes.poll(500, TimeUnit.MILLISECONDS))
            module.setEnabled(true)
            clock.set(System.currentTimeMillis())
            send()
            assertEquals("WEA synthetic clipboard", writes.poll(5, TimeUnit.SECONDS))
            assertEquals(null, writes.poll(500, TimeUnit.MILLISECONDS))
            sendPng()
            assertEquals(null, images.poll(500, TimeUnit.MILLISECONDS))
            imageModule.setEnabled(true)
            sendPng()
            assertTrue((images.poll(5, TimeUnit.SECONDS) ?: 0) > 0)
            assertEquals(null, images.poll(500, TimeUnit.MILLISECONDS))
            clock.set(System.currentTimeMillis() + 130_000L)
            send()
            assertEquals(null, writes.poll(500, TimeUnit.MILLISECONDS))
            session.release("cross-fixture").get(8, TimeUnit.SECONDS)
            send()
            clock.set(System.currentTimeMillis())
            session.acquire("cross-fixture", listOf(module, imageModule)).get(8, TimeUnit.SECONDS)
            assertEquals(null, writes.poll(500, TimeUnit.MILLISECONDS))
            session.release("cross-fixture").get(8, TimeUnit.SECONDS)
            val ordinary = MqttSyntheticClipboardModule(settings.deviceId, { writes.offer(it) }, { System.currentTimeMillis() }, syntheticOnly = false)
            ordinary.setEnabled(true)
            session.acquire("cross-fixture", listOf(ordinary)).get(8, TimeUnit.SECONDS)
            writer.write("ordinary\n"); writer.flush(); assertEquals("sent", reader.readLine())
            assertEquals("fixture", writes.poll(5, TimeUnit.SECONDS))
            assertEquals(null, writes.poll(500, TimeUnit.MILLISECONDS))
        } finally {
            runCatching { connection?.release("cross-fixture")?.get(5, TimeUnit.SECONDS) }
            runCatching { writer.write("stop\n"); writer.flush() }
            if (!process.waitFor(5, TimeUnit.SECONDS)) process.destroyForcibly()
        }
    }
}
