package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.nio.charset.StandardCharsets
import java.util.UUID

internal class MqttSyntheticClipboardModule(
    deviceId: String,
    private val writeText: (String) -> Unit,
    private val now: () -> Long = System::currentTimeMillis,
    private val syntheticOnly: Boolean = true
) : MqttBusinessModule, SessionBoundMqttModule {
    private val topic = "wea/clipboard/${UUID.fromString(deviceId)}/to-device/text"
    private val seen = LinkedHashMap<String, Long>()
    @Volatile private var enabled = false
    override val moduleId = "synthetic-clipboard-text"
    override val topicFilters = setOf(topic)

    fun setEnabled(value: Boolean) { enabled = value }
    override fun onMessage(topic: String, message: MqttMessage) = Unit

    @Synchronized override fun onSessionMessage(topic: String, message: MqttMessage, current: () -> Boolean) {
        if (!enabled || !current() || topic != this.topic || message.isRetained || message.payload.size !in 1..65536) return
        val properties = message.properties ?: return
        val items = properties.userProperties.orEmpty()
        if (items.filter { it.key == "wea-source-device-id" }.map { it.value } != listOf("wea-host")) return
        val id = items.filter { it.key == "wea-message-id" }.map { it.value }.singleOrNull() ?: return
        if (!Regex("^[0-9a-f]{32}$").matches(id)) return
        val expiry = items.filter { it.key == "wea-expires-at-utc-ms" }.map { it.value }.singleOrNull()?.toLongOrNull() ?: return
        val time = now()
        if (expiry <= time || expiry > time + 125_000 || properties.messageExpiryInterval == null || properties.messageExpiryInterval <= 0) return
        val payload = try {
            StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(message.payload)).toString()
        } catch (_: Exception) { return }
        val text = if (syntheticOnly) {
            if (payload != "{\"type\":\"synthetic-clipboard-text\",\"version\":1,\"text\":\"WEA synthetic clipboard\"}") return
            "WEA synthetic clipboard"
        } else {
            if (!payload.startsWith("WEA-CLIP-TEXT-1\n")) return
            payload.substringAfter('\n').takeIf { it.isNotEmpty() } ?: return
        }
        seen.entries.removeAll { it.value <= time }
        if (seen.containsKey(id) || seen.size >= 256 || !enabled || !current() || expiry <= now()) return
        seen[id] = expiry
        writeText(text)
    }
}
