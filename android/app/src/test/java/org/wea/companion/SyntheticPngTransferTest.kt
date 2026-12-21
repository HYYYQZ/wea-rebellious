package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.junit.Assert.*
import org.junit.Test
import java.util.Base64

class SyntheticPngTransferTest {
    private val png = Base64.getDecoder().decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY2BgYGAAAAAFAAGKM+MAAAAAAElFTkSuQmCC")

    @Test fun pngValidatesStructureAndRejectsInvalidOrOversized() {
        assertTrue(PngBounds.valid(png))
        assertFalse(PngBounds.valid(png.copyOfRange(0, png.size - 1)))
        assertFalse(PngBounds.valid(png.copyOf().also { it[15] = 0 }))
        assertFalse(PngBounds.valid(ByteArray(16_777_217)))
        // Valid PNG with an ancillary chunk creates an exact serialized-size boundary.
        val pngLimit = 16_777_216
        fun padded(size: Int): ByteArray {
            val padding = ByteArray(size - png.size - 12)
            val type = "weAt".toByteArray(Charsets.US_ASCII)
            val crc = java.util.zip.CRC32().apply { update(type); update(padding) }.value
            val chunk = java.nio.ByteBuffer.allocate(padding.size + 12).putInt(padding.size).put(type).put(padding).putInt(crc.toInt()).array()
            return png.copyOfRange(0, png.size - 12) + chunk + png.copyOfRange(png.size - 12, png.size)
        }
        assertTrue(PngBounds.valid(padded(1_048_577)))
        assertTrue(PngBounds.valid(padded(pngLimit)))
        assertFalse(PngBounds.valid(padded(pngLimit + 1)))
        fun dimensions(w: Int, h: Int): ByteArray {
            val copy = png.copyOf()
            java.nio.ByteBuffer.wrap(copy, 16, 8).putInt(w).putInt(h)
            val crc = java.util.zip.CRC32().apply { update(copy, 12, 17) }.value
            java.nio.ByteBuffer.wrap(copy,29,4).putInt(crc.toInt())
            return copy
        }
        assertTrue(PngBounds.valid(dimensions(3840,2160)))
        assertTrue(PngBounds.valid(dimensions(4000,4000)))
        assertFalse(PngBounds.valid(dimensions(4096,4096)))
        assertFalse(PngBounds.valid(dimensions(4097,1)))
    }

    @Test fun pendingRecordIsDeletedOnWritePublishOrSessionFailure() {
        class Fake : PendingImageStore {
            var created = 0; var deleted = 0; var published = 0; var fail = ""
            var stored = byteArrayOf()
            override fun create(): Any { created++; return Any() }
            override fun write(target: Any, bytes: ByteArray) { if (fail == "write") error("fake"); stored = bytes.copyOf() }
            override fun publish(target: Any) { if (fail == "publish") error("fake"); published++ }
            override fun delete(target: Any) { deleted++ }
        }
        for (failure in listOf("write", "publish", "session")) {
            val store = Fake(); store.fail = failure
            var checks = 0
            assertThrows(IllegalStateException::class.java) { PendingImageWriter(store).write(png) { ++checks == 1 || failure != "session" } }
            assertEquals(1, store.created); assertEquals(1, store.deleted); assertEquals(0, store.published)
        }
        val store = Fake(); PendingImageWriter(store).write(png) { true }
        assertEquals(1, store.published); assertEquals(0, store.deleted)
        assertArrayEquals(png, store.stored)
    }

    @Test fun moduleRequiresConsentCurrentExpiryAndDeduplicates() {
        val id = "6df1e097-2dac-4ddd-9e53-fbcee9011a41"
        var writes = 0
        val module = MqttSyntheticPngModule(id, { _, current -> if (current()) writes++ }, { 1000L })
        fun message(messageId: String, expiry: Long = 2000L, payload: ByteArray = png) = MqttMessage(payload).apply {
            properties = MqttProperties().apply { messageExpiryInterval = 1L; userProperties = listOf(UserProperty("wea-source-device-id", "wea-host"), UserProperty("wea-message-id", messageId), UserProperty("wea-expires-at-utc-ms", expiry.toString())) }
        }
        val topic = module.topicFilters.single()
        module.onSessionMessage(topic, message("a".repeat(32))) { true }; assertEquals(0, writes)
        module.setEnabled(true)
        module.onSessionMessage(topic, message("a".repeat(32))) { true }
        module.onSessionMessage(topic, message("a".repeat(32))) { true }
        module.onSessionMessage(topic, message("b".repeat(32), 1000L)) { true }
        module.onSessionMessage(topic, message("c".repeat(32))) { false }
        module.onSessionMessage(topic, message("d".repeat(32), payload = byteArrayOf(1))) { true }
        assertEquals(1, writes)
    }
}
