package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationSourcePolicyTest {
    @Test fun rejectsOtherSourceBeforeReadingAnyPayload() {
        var reads = 0
        val value = NotificationSourcePolicy.readAllowedPayload("org.example.unrelated", 8472, "wea_test") {
            reads++
            null
        }
        assertNull(value)
        assertEquals(0, reads)
        assertFalse(NotificationSourcePolicy.allowsSource("org.example.unrelated", 8472))
    }

    @Test fun acceptsOnlyTheFixedSyntheticEnvelopeAndContent() {
        val pkg = SyntheticNotificationGate.SOURCE_PACKAGE
        var reads = 0
        val accepted = NotificationSourcePolicy.readAllowedPayload(pkg, 8472, "wea_test") {
            reads++
            SyntheticNotificationGate.TEST_TITLE to SyntheticNotificationGate.TEST_TEXT
        }
        assertEquals(SyntheticNotificationGate.TEST_TITLE to SyntheticNotificationGate.TEST_TEXT, accepted)
        assertEquals(1, reads)
        assertNull(NotificationSourcePolicy.readAllowedPayload(pkg, 8472, "other") {
            reads++
            SyntheticNotificationGate.TEST_TITLE to SyntheticNotificationGate.TEST_TEXT
        })
        assertEquals(1, reads)
        assertNull(NotificationSourcePolicy.readAllowedPayload(pkg, 8472, "wea_test") { "different" to "different" })
        assertTrue(NotificationSourcePolicy.synthetic)
    }

    @Test fun queuedOldGeneralSourceCannotPassThePublishGate() {
        val queued = listOf(
            Triple("org.example.unrelated", 8472, "wea_test"),
            Triple(SyntheticNotificationGate.SOURCE_PACKAGE, 8472, "wea_test")
        )
        val permitted = queued.filter { (pkg, id, channel) ->
            NotificationSourcePolicy.allowsQueued(pkg, id, channel, SyntheticNotificationGate.TEST_TITLE, SyntheticNotificationGate.TEST_TEXT) &&
                shouldPublishQueuedNotification(1, 1, 101, 100, forwardingReady = true)
        }
        assertEquals(1, permitted.size)
        assertEquals(SyntheticNotificationGate.SOURCE_PACKAGE, permitted.single().first)
        assertFalse(NotificationSourcePolicy.allowsQueued(SyntheticNotificationGate.SOURCE_PACKAGE, 8472, "wea_test", "wrong", SyntheticNotificationGate.TEST_TEXT))
    }
}
