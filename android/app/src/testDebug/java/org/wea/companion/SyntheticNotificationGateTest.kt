package org.wea.companion

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SyntheticNotificationGateTest {
    @Test
    fun acceptsOnlyTheFixedDebugSenderAndExactSyntheticEnvelope() {
        assertTrue(SyntheticNotificationGate.acceptsEnvelope(
            SyntheticNotificationGate.SOURCE_PACKAGE,
            SyntheticNotificationGate.TEST_ID,
            SyntheticNotificationGate.TEST_CHANNEL
        ))
        assertTrue(SyntheticNotificationGate.acceptsPayload(
            SyntheticNotificationGate.TEST_TITLE,
            SyntheticNotificationGate.TEST_TEXT
        ))
        assertTrue(SyntheticNotificationGate.acceptsEnvelope(
            SyntheticNotificationGate.SELF_TEST_PACKAGE,
            SyntheticNotificationGate.TEST_ID,
            SyntheticNotificationGate.TEST_CHANNEL
        ))
    }

    @Test
    fun rejectsProductionAndUnrelatedPackagesBeforePayloadRead() {
        assertFalse(SyntheticNotificationGate.acceptsEnvelope(
            "org.wea.companion",
            SyntheticNotificationGate.TEST_ID,
            SyntheticNotificationGate.TEST_CHANNEL
        ))
        assertFalse(SyntheticNotificationGate.acceptsEnvelope(
            "com.example.chat",
            SyntheticNotificationGate.TEST_ID,
            SyntheticNotificationGate.TEST_CHANNEL
        ))
    }

    @Test
    fun rejectsIncorrectIdOrChannel() {
        assertFalse(SyntheticNotificationGate.acceptsEnvelope(
            SyntheticNotificationGate.SOURCE_PACKAGE,
            SyntheticNotificationGate.TEST_ID + 1,
            SyntheticNotificationGate.TEST_CHANNEL
        ))
        assertFalse(SyntheticNotificationGate.acceptsEnvelope(
            SyntheticNotificationGate.SOURCE_PACKAGE,
            SyntheticNotificationGate.TEST_ID,
            "other_channel"
        ))
    }

    @Test
    fun rejectsAnyNonFixedTitleOrBody() {
        assertFalse(SyntheticNotificationGate.acceptsPayload("other title", SyntheticNotificationGate.TEST_TEXT))
        assertFalse(SyntheticNotificationGate.acceptsPayload(SyntheticNotificationGate.TEST_TITLE, "other body"))
    }
}
