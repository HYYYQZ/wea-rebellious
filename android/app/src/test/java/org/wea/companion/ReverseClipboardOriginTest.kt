package org.wea.companion

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ReverseClipboardOriginTest {
    @Test fun ordinaryLabelIsEligible() {
        assertTrue(ReverseClipboardForeground.allowedLabel("ordinary", false, false))
    }

    @Test fun excludesLegacyMqttAndTaggedRemoteClips() {
        assertFalse(ReverseClipboardForeground.allowedLabel("WEA", false, false))
        assertFalse(ReverseClipboardForeground.allowedLabel("different label", true, false))
    }

    @Test fun excludesUnlabelledScrcpyWritesAndSensitiveClips() {
        assertFalse(ReverseClipboardForeground.allowedLabel(null, false, false))
        assertFalse(ReverseClipboardForeground.allowedLabel("  ", false, false))
        assertFalse(ReverseClipboardForeground.allowedLabel("ordinary", false, true))
    }
}