package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import java.nio.ByteBuffer
import java.nio.CharBuffer
import java.nio.charset.CodingErrorAction
import java.util.UUID
import java.util.concurrent.CompletableFuture

/** Preview transport only. The foreground caller must supply a short-lived grant from its live paired session. */
internal class ReverseTextPreviewSender(
    private val device: UUID,
    private val grant: UUID,
    private val stillForegroundAndAuthorized: () -> Boolean,
    private val publish: (String, MqttMessage, () -> Boolean) -> CompletableFuture<Unit>,
) {
    private var attempted = false

    @Synchronized
    fun submit(text: String, excludedOrigin: Boolean): CompletableFuture<Unit> {
        check(!attempted && !excludedOrigin && stillForegroundAndAuthorized())
        require(grant != UUID(0, 0) && device != UUID(0, 0) && text.isNotEmpty() && text.length <= 65536 && '\u0000' !in text)
        val content = Charsets.UTF_8.newEncoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).encode(CharBuffer.wrap(text))
        require(content.remaining() <= 65536)
        val frame = ByteBuffer.allocate(24 + content.remaining())
            .putLong(grant.mostSignificantBits).putLong(grant.leastSignificantBits).putLong(1L).put(content).array()
        attempted = true
        val packet = MqttMessage(frame).apply { qos = 1; isRetained = false }
        return publish("wea/clipboard/$device/to-host/text", packet, stillForegroundAndAuthorized)
    }
}
