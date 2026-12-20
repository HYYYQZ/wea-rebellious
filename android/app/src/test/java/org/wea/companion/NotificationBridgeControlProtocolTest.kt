package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationBridgeControlProtocolTest {
    @Test
    fun enableAndDisableRequestsRoundTrip() {
        assertEquals(
            NotificationBridgeControlProtocol.Action.ENABLE,
            NotificationBridgeControlProtocol.readRequest(
                NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.ENABLE)
            )
        )
        assertEquals(
            NotificationBridgeControlProtocol.Action.DISABLE,
            NotificationBridgeControlProtocol.readRequest(
                NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.DISABLE)
            )
        )
    }

    @Test
    fun statusContainsOnlyReadinessFlagsAndBoundedErrorCode() {
        val status = NotificationBridgeControlProtocol.Status(
            forwardingEnabled = true,
            notificationAccessGranted = true,
            listenerBound = true,
            mqttEnabled = true,
            mqttConnected = true,
            notificationSubscriptionReady = true,
            errorCode = ""
        )

        assertEquals(
            "{\"type\":\"notification-bridge-status\",\"version\":1," +
                "\"forwardingEnabled\":true,\"notificationAccessGranted\":true," +
                "\"listenerBound\":true,\"mqttEnabled\":true,\"mqttConnected\":true," +
                "\"notificationSubscriptionReady\":true,\"errorCode\":\"\"}",
            String(NotificationBridgeControlProtocol.encodeStatus(status), Charsets.UTF_8)
        )
        val unsafe = NotificationBridgeControlProtocol.encodeStatus(status.copy(errorCode = "bad\"value"))
        assertEquals("control-failed", String(unsafe, Charsets.UTF_8).substringAfter("\"errorCode\":\"").substringBefore('"'))
    }

    @Test
    fun invalidAndOversizedRequestsAreRejected() {
        assertNull(NotificationBridgeControlProtocol.readRequest("{\"type\":\"notification-bridge-control\",\"version\":2,\"action\":\"enable\"}".toByteArray()))
        assertNull(NotificationBridgeControlProtocol.readRequest("{\"type\":\"notification-bridge-control\",\"version\":1,\"action\":\"start-anything\"}".toByteArray()))
        assertNull(NotificationBridgeControlProtocol.readRequest(ByteArray(4097)))
        assertEquals(
            NotificationBridgeControlProtocol.Action.STATUS,
            NotificationBridgeControlProtocol.readRequest(NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.STATUS))
        )
    }
}
