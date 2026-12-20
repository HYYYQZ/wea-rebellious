package org.wea.companion

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import java.nio.charset.StandardCharsets.UTF_8
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class NotificationControlParserInstrumentationTest {
    @Test
    fun androidRuntimeParsesControlCallbackWithoutEnqueuingDeviceWork() {
        val deviceId = UUID.fromString("9e620066-fdf8-4f37-b740-4fcfd3c51637").toString()
        val payload = NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.STATUS)

        assertEquals(NotificationBridgeControlProtocol.Action.STATUS, NotificationBridgeControlProtocol.readRequest(payload))
        assertNull(NotificationBridgeControlProtocol.readRequest(payload + "}".toByteArray(UTF_8)))

        val correlationId = "android-runtime-parser-test"
        val properties = MqttProperties().apply {
            setCorrelationData(correlationId.toByteArray(UTF_8))
            setResponseTopic("wea/bus/replies/wea-host/$correlationId")
            setUserProperties(listOf(
                UserProperty("wea-source-device-id", "wea-host"),
                UserProperty("wea-expires-at-utc-ms", (System.currentTimeMillis() + 30_000).toString())
            ))
        }
        val message = MqttMessage(payload).apply { qos = 1; isRetained = false; this.properties = properties }
        val settings = MqttConnectionSettings(
            port = 21883,
            deviceId = deviceId,
            userName = "synthetic-parser-test",
            password = "synthetic-only"
        )
        val module = MqttNotificationControlModule(
            InstrumentationRegistry.getInstrumentation().targetContext,
            settings,
            "notification-parser-test"
        )

        // The real callback/parser path runs, while invalidation and a false session guard
        // ensure no Android notification or MQTT operation can be performed by the worker.
        module.invalidate()
        module.onSessionMessage("wea/devices/$deviceId/commands", message) { false }
    }
}
