package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import java.util.UUID
import java.util.zip.CRC32

internal object PngBounds {
    // Byte and pixel bounds match the Windows PNG encoder; other MQTT messages keep their original limits.
    private val signature = byteArrayOf(-119, 80, 78, 71, 13, 10, 26, 10)
    fun valid(bytes: ByteArray): Boolean {
        if (bytes.size !in 45..16_777_216 || !bytes.copyOfRange(0, 8).contentEquals(signature)) return false
        fun number(offset: Int): Long = (0..3).fold(0L) { value, index -> (value shl 8) or (bytes[offset + index].toLong() and 255) }
        var offset = 8
        var header = false
        var data = false
        while (offset + 12 <= bytes.size) {
            val length = number(offset)
            if (length > bytes.size.toLong() - offset - 12) return false
            val count = length.toInt()
            val type = String(bytes, offset + 4, 4, Charsets.US_ASCII)
            val crc = CRC32().apply { update(bytes, offset + 4, count + 4) }.value
            if (crc != number(offset + 8 + count)) return false
            if (!header) {
                if (type != "IHDR" || count != 13) return false
                val width = number(offset + 8); val height = number(offset + 12)
                if (width !in 1..4096 || height !in 1..4096 || width * height > 16_000_000) return false
                header = true
            } else if (type == "IHDR") return false
            if (type == "IDAT") data = true
            offset += count + 12
            if (type == "IEND") return count == 0 && data && offset == bytes.size
        }
        return false
    }
}

internal interface PendingImageStore {
    fun create(): Any
    fun write(target: Any, bytes: ByteArray)
    fun publish(target: Any)
    fun delete(target: Any)
}

internal class PendingImageWriter(private val store: PendingImageStore) {
    fun write(bytes: ByteArray, current: () -> Boolean) {
        check(current())
        val target = store.create()
        try {
            store.write(target, bytes)
            check(current())
            store.publish(target)
        } catch (failure: Throwable) {
            try { store.delete(target) } catch (cleanup: Throwable) { failure.addSuppressed(cleanup) }
            throw failure
        }
    }
}

internal class MqttSyntheticPngModule(
    deviceId: String,
    private val writeImage: (ByteArray, () -> Boolean) -> Unit,
    private val now: () -> Long = System::currentTimeMillis
) : MqttBusinessModule, SessionBoundMqttModule {
    private val topic = "wea/clipboard/${UUID.fromString(deviceId)}/to-device/png"
    private val seen = LinkedHashMap<String, Long>()
    @Volatile private var enabled = false
    override val moduleId = "synthetic-clipboard-png"
    override val topicFilters = setOf(topic)
    fun setEnabled(value: Boolean) { enabled = value }
    override fun onMessage(topic: String, message: MqttMessage) = Unit
    @Synchronized override fun onSessionMessage(topic: String, message: MqttMessage, current: () -> Boolean) {
        if (!enabled || !current() || topic != this.topic || message.isRetained) return
        val props = message.properties ?: return
        val values = props.userProperties.orEmpty()
        if (values.filter { it.key == "wea-source-device-id" }.map { it.value } != listOf("wea-host")) return
        val id = values.filter { it.key == "wea-message-id" }.map { it.value }.singleOrNull() ?: return
        if (!Regex("^[0-9a-f]{32}$").matches(id)) return
        val expiry = values.filter { it.key == "wea-expires-at-utc-ms" }.map { it.value }.singleOrNull()?.toLongOrNull() ?: return
        val time = now()
        if (expiry <= time || expiry > time + 125_000 || props.messageExpiryInterval == null || props.messageExpiryInterval <= 0 || !PngBounds.valid(message.payload)) return
        seen.entries.removeAll { it.value <= time }
        if (seen.containsKey(id) || seen.size >= 256 || !enabled || !current() || expiry <= now()) return
        seen[id] = expiry
        writeImage(message.payload) { enabled && current() && expiry > now() }
    }
}
