package org.wea.companion

import org.junit.Assert.*
import org.junit.Test

class NotificationCommandGateTest {
    @Test fun oldEnableCannotReplayAfterDisable() {
        val gate = NotificationCommandGate(2)
        assertTrue(gate.admit("enable", 100, 10))
        assertTrue(gate.admit("disable", 100, 11))
        assertFalse(gate.admit("enable", 100, 12))
        assertFalse(gate.admit("third", 100, 12))
        assertFalse(gate.admit("enable", 100, 100))
        assertTrue(gate.admit("third", 200, 100))
    }
    @Test fun expiryAndDisconnectInvalidateQueuedWork() {
        val gate = NotificationCommandGate()
        val epoch = MqttSessionEpoch()
        val captured = epoch.capture()
        assertTrue(gate.canApply(20, 10) { epoch.isCurrent(captured) })
        epoch.invalidate() // disconnect; reconnect cannot make the old work current
        epoch.invalidate()
        assertFalse(gate.canApply(20, 10) { epoch.isCurrent(captured) })
        assertFalse(gate.canApply(20, 20) { true })
    }
    @Test fun realStatusPathReadsCurrentAndExpiredCommandDoesNotRun() {
        var target = false
        fun execute(action: NotificationBridgeControlProtocol.Action): NotificationBridgeControlProtocol.Status {
            when (action) { NotificationBridgeControlProtocol.Action.ENABLE -> target = true; NotificationBridgeControlProtocol.Action.DISABLE -> target = false; else -> Unit }
            return NotificationBridgeControlProtocol.Status(target, true, true, true, true, target)
        }
        val enable = NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.ENABLE)
        val status = NotificationBridgeControlProtocol.encodeRequest(NotificationBridgeControlProtocol.Action.STATUS)
        assertNull(NotificationBridgeControlProtocol.process(enable, 20, { 20 }, { true }, ::execute))
        assertFalse(target)
        assertNotNull(NotificationBridgeControlProtocol.process(enable, 20, { 10 }, { true }, ::execute))
        val response = NotificationBridgeControlProtocol.process(status, 20, { 10 }, { true }, ::execute)
        assertTrue(String(response!!).contains("\"forwardingEnabled\":true"))
        assertNull(NotificationBridgeControlProtocol.process(enable, 20, { 10 }, { false }, ::execute))
    }
    @Test fun commandPathKeepsDisableAfterEnableReplay() {
        val gate = NotificationCommandGate()
        val epoch = MqttSessionEpoch()
        var enabled = false
        fun deliver(id: String, action: NotificationBridgeControlProtocol.Action, expiry: Long, now: Long, capturedEpoch: Long): Boolean {
            val bytes = NotificationBridgeControlProtocol.encodeRequest(action)
            if (!gate.admit(id, expiry, now)) return false
            val result = NotificationBridgeControlProtocol.process(bytes, expiry, { now }, { epoch.isCurrent(capturedEpoch) }) {
                enabled = it == NotificationBridgeControlProtocol.Action.ENABLE
                NotificationBridgeControlProtocol.Status(enabled, true, true, true, true, enabled)
            }
            if (result == null) return false
            return epoch.isCurrent(capturedEpoch)
        }

        val beforeDisconnect = epoch.capture()
        assertTrue(gate.admit("old-enable", 100, 10)) // received and queued before disconnect
        epoch.invalidate() // disconnect
        epoch.invalidate() // same device reconnects with a new local epoch
        assertFalse(gate.canApply(100, 11) { epoch.isCurrent(beforeDisconnect) }) // queued old enable is stale

        val afterReconnect = epoch.capture()
        assertTrue(deliver("new-disable", NotificationBridgeControlProtocol.Action.DISABLE, 100, 11, afterReconnect))
        assertFalse(deliver("old-enable", NotificationBridgeControlProtocol.Action.ENABLE, 100, 12, afterReconnect))
        assertFalse(deliver("old-enable", NotificationBridgeControlProtocol.Action.ENABLE, 100, 100, afterReconnect)) // expired QoS replay
        assertFalse(enabled)
    }
}
