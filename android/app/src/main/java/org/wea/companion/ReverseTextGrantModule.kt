package org.wea.companion

import org.eclipse.paho.mqttv5.common.MqttMessage
import java.nio.ByteBuffer
import java.util.UUID

/** Testable grant delivery on the same connection that will publish the return. */
internal class ReverseTextGrantModule(
    device: UUID,
    private val deliver: (UUID, () -> Boolean) -> Unit,
) : MqttBusinessModule, SessionBoundMqttModule {
    private val topic = "wea/clipboard/$device/to-device/return-grant"
    override val moduleId = "reverse-text-grant"
    override val topicFilters = setOf(topic)
    override fun onMessage(topic: String, message: MqttMessage) = Unit

    override fun onSessionMessage(topic: String, message: MqttMessage, current: () -> Boolean) {
        if (topic != this.topic || message.isRetained || message.payload.size != 16 || !current()) return
        val props = message.properties ?: return
        if (props.userProperties.orEmpty().filter { it.key == "wea-source-device-id" }.map { it.value } != listOf("wea-host")) return
        if ((props.messageExpiryInterval ?: 0) <= 0) return
        val bytes = ByteBuffer.wrap(message.payload)
        val id = UUID(bytes.long, bytes.long)
        if (id != UUID(0, 0) && current()) deliver(id, current)
    }
}
