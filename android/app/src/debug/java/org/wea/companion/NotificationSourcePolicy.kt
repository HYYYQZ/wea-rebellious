package org.wea.companion

/** Debug builds accept only the fixed, non-sensitive synthetic test notification. */
internal object NotificationSourcePolicy {
    const val synthetic = true

    fun allowsSource(packageName: String, id: Int, uid: Int? = null): Boolean =
        (packageName == SyntheticNotificationGate.SOURCE_PACKAGE ||
            packageName == SyntheticNotificationGate.SELF_TEST_PACKAGE) &&
            id == SyntheticNotificationGate.TEST_ID

    fun readAllowedPayload(
        packageName: String, id: Int, channelId: String?, read: () -> Pair<String, String>?
    ): Pair<String, String>? {
        if (!allowsSource(packageName, id) ||
            !SyntheticNotificationGate.acceptsEnvelope(packageName, id, channelId)) return null
        val value = read() ?: return null
        return value.takeIf { SyntheticNotificationGate.acceptsPayload(it.first, it.second) }
    }

    @Suppress("UNUSED_PARAMETER")
    fun allowsQueued(packageName: String, id: Int, channelId: String?, title: String, text: String,
        hints: NotificationDeliveryHints = NotificationDeliveryHints(), sourceLabel: String? = null): Boolean =
        allowsSource(packageName, id) &&
            SyntheticNotificationGate.acceptsEnvelope(packageName, id, channelId) &&
            SyntheticNotificationGate.acceptsPayload(title, text)
}
