package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationSourcePolicyReleaseTest {
    @Test fun allowsUserApplicationsEvenWhenNormallyPreinstalled() {
        assertFalse(NotificationSourcePolicy.synthetic)
        for (pkg in listOf("org.example.any", "com.android.chrome", "com.google.android.gm", "com.miui.notes", "com.android.deskclock")) {
            assertTrue(pkg, NotificationSourcePolicy.allowsSource(pkg, 42, 10_042))
        }
        assertEquals("title" to "text", NotificationSourcePolicy.readAllowedPayload("org.example.any", 42, "channel") { "title" to "text" })
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.any", 42, "channel", "title", "text"))
    }

    @Test fun excludesOperatingSystemPackagesBeforeReadingContent() {
        for (pkg in listOf("android", "com.android.systemui", "com.android.settings", "com.miui.packageinstaller", "com.android.updater")) {
            assertFalse(pkg, NotificationSourcePolicy.allowsSource(pkg, 42, 10_042))
            assertFalse(pkg, NotificationSourcePolicy.allowsSource(pkg, 42))
            assertNull(NotificationSourcePolicy.readAllowedPayload(pkg, 42, "any") { error("system content was read") })
            assertFalse(pkg, NotificationSourcePolicy.allowsQueued(pkg, 42, "any", "ordinary title", "ordinary text"))
        }
    }

    @Test fun explicitlyHiddenContentIsExcludedEvenWhenItLooksLikeAMessage() {
        assertFalse(NotificationSourcePolicy.allowsQueued("org.example.chat", 42, "messages", "sender", "hello",
            NotificationDeliveryHints(hiddenFromNotificationList = true, conversation = true)))
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.chat", 42, "messages", "sender", "hello",
            NotificationDeliveryHints(conversation = true)))
    }

    @Test fun reportedStatusOnlyCasesAndEmptyServiceAreSuppressedWithoutBrandWideRules() {
        for (body in listOf("\u6B63\u5728\u83B7\u53D6\u670D\u52A1\u4FE1\u606F",
            "\u5168\u573A\u666F\u97F3\u4E50\u670D\u52A1\u8FD0\u884C\u4E2D", "\u8BBE\u5907\u72B6\u6001\u540C\u6B65\u670D\u52A1\u5F00\u542F\u4E2D")) {
            assertFalse(NotificationSourcePolicy.allowsQueued("vendor.service", 77, "status", "", body))
            assertFalse(NotificationSourcePolicy.allowsQueued("vendor.service", 77, "status", body, "",
                NotificationDeliveryHints(ongoing = true, foregroundService = true, hasContentIntent = true)))
            assertTrue(NotificationSourcePolicy.allowsQueued("org.example.chat", 77, "messages", "", body,
                NotificationDeliveryHints(conversation = true)))
            assertTrue(NotificationSourcePolicy.allowsQueued("org.example.any", 77, "news", "News", body))
        }
        assertFalse(NotificationSourcePolicy.allowsQueued("vendor.service", 77, "progress", "", "percent",
            NotificationDeliveryHints(ongoing = true, operationalCategory = true)))
        assertFalse(NotificationSourcePolicy.allowsQueued("vendor.service", 77, "status", " ", "\t"))
    }

    @Test fun preservesOrdinaryTitleOnlyBodyOnlyAndActionableServiceNotifications() {
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.any", 42, null, "Only title", ""))
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.any", 42, null, "", "Only text"))
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.player", 42, "media", "Song", "",
            NotificationDeliveryHints(ongoing = true, foregroundService = true, hasContentIntent = true)))
        assertTrue(NotificationSourcePolicy.allowsQueued("org.example.sync", 42, "status", "Backup failed", "Tap to retry",
            NotificationDeliveryHints(operationalCategory = true, foregroundService = true, ongoing = true, hasContentIntent = true)))
    }

    @Test fun sourceLabelIsNotASeparateTitleForKnownSyncStatus() {
        val body = "\u8BBE\u5907\u72B6\u6001\u540C\u6B65\u670D\u52A1\u5F00\u542F\u4E2D"
        val label = "\u7C73\u5BB6"
        val clickable = NotificationDeliveryHints(hasContentIntent = true)
        assertFalse(NotificationSourcePolicy.allowsQueued("example.home", 42, "status", label, body, clickable, label))
        assertTrue(NotificationSourcePolicy.allowsQueued("example.home", 42, "alert", label, "Leak detected", clickable, label))
        assertTrue(NotificationSourcePolicy.allowsQueued("example.home", 42, "news", "Details", body, clickable, label))
        assertTrue(NotificationSourcePolicy.allowsQueued("example.home", 42, "messages", label, body,
            clickable.copy(conversation = true), label))
        assertTrue(NotificationSourcePolicy.allowsQueued("example.home", 42, "status", label, body, clickable))
    }

    @Test fun mediaControlsRequireActualTokenAndExactPlatformStyle() {
        assertTrue(isMediaSessionControls("android.app.Notification\$MediaStyle", true))
        assertTrue(isMediaSessionControls("android.app.Notification\$DecoratedMediaCustomViewStyle", true))
        assertFalse(isMediaSessionControls("android.app.Notification\$MediaStyle", false))
        assertFalse(isMediaSessionControls("example.app.MediaStyle", true))
        assertFalse(isMediaSessionControls(null, true))
        val ordinary = NotificationDeliveryHints(ongoing = true, foregroundService = true, hasContentIntent = true)
        assertFalse(NotificationSourcePolicy.allowsQueued("example.player", 42, "media", "Track", "Artist",
            ordinary.copy(mediaSessionControls = true)))
        assertTrue(NotificationSourcePolicy.allowsQueued("example.player", 42, "media", "Download finished", "", ordinary))
    }

    @Test fun coreUidIsExcludedForEveryAndroidUserAndUnknownIsNotGuessed() {
        for (uid in listOf(0, 1000, 9999, 1_001_000)) {
            assertFalse(NotificationSourcePolicy.allowsSource("vendor.core.service", 42, uid))
        }
        assertTrue(NotificationSourcePolicy.allowsSource("org.example.work", 42, 1_010_000))
        assertTrue(NotificationSourcePolicy.allowsSource("org.example.legacy", 42))
    }
}
