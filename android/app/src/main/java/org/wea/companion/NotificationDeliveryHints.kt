package org.wea.companion

/** Local observations only; notification ranking and flags never go onto MQTT. */
internal data class NotificationDeliveryHints(
    val hiddenFromNotificationList: Boolean = false,
    val ongoing: Boolean = false,
    val foregroundService: Boolean = false,
    val operationalCategory: Boolean = false,
    val conversation: Boolean = false,
    val hasContentIntent: Boolean = false,
    val mediaSessionControls: Boolean = false
)

// Match the platform media styles, not music apps, ongoing state, or transport category alone.
internal fun isMediaSessionControls(template: String?, hasMediaSessionToken: Boolean): Boolean =
    hasMediaSessionToken && (template == "android.app.Notification\$MediaStyle" ||
        template == "android.app.Notification\$DecoratedMediaCustomViewStyle")
