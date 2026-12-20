package org.wea.companion

/** Exclude infrastructure and status-only notifications, not ordinary apps based on installation flags. */
internal object NotificationSourcePolicy {
    const val synthetic = false

    // Android allocates one 100,000-UID range per Android user; app IDs below 10,000
    // are reserved for the OS/daemons. The offset makes the check work for work profiles too.
    private const val PER_USER_RANGE = 100_000
    private const val FIRST_APPLICATION_UID = 10_000
    private val infrastructurePackages = setOf(
        "android",
        "com.android.systemui",
        "com.android.settings",
        "com.android.shell",
        "com.android.phone",
        "com.android.server.telecom",
        "com.android.permissioncontroller",
        "com.google.android.permissioncontroller",
        "com.android.packageinstaller",
        "com.google.android.packageinstaller",
        "com.miui.packageinstaller",
        "com.android.networkstack",
        "com.google.android.networkstack",
        "com.android.networkstack.tethering",
        "com.google.android.networkstack.tethering",
        "com.android.updater"
    )

    fun allowsSource(packageName: String, id: Int, uid: Int? = null): Boolean =
        packageName !in infrastructurePackages &&
            (uid == null || uid < 0 || uid % PER_USER_RANGE >= FIRST_APPLICATION_UID)

    fun readAllowedPayload(
        packageName: String, id: Int, channelId: String?, read: () -> Pair<String, String>?
    ): Pair<String, String>? = if (allowsSource(packageName, id)) read() else null

    // Exact texts from the reported transient status examples. Never use them
    // against messaging/conversations or when there is separate user-facing content.
    private val knownTransientStatusText = setOf(
        "\u6B63\u5728\u83B7\u53D6\u670D\u52A1\u4FE1\u606F",
        "\u5168\u573A\u666F\u97F3\u4E50\u670D\u52A1\u8FD0\u884C\u4E2D",
        "\u8BBE\u5907\u72B6\u6001\u540C\u6B65\u670D\u52A1\u5F00\u542F\u4E2D"
    )

    fun allowsQueued(packageName: String, id: Int, channelId: String?, title: String, text: String,
        hints: NotificationDeliveryHints = NotificationDeliveryHints(), sourceLabel: String? = null): Boolean {
        if (!allowsSource(packageName, id) || hints.hiddenFromNotificationList ||
            (title.isBlank() && text.isBlank())) return false
        if (hints.conversation) return true
        if (hints.mediaSessionControls) return false
        val label = sourceLabel?.trim()?.takeUnless { it.isBlank() }
        if (label != null && title.trim() == label && text.trim() in knownTransientStatusText) return false
        // Generic FGS/sync/progress banners are not useful with no title. Do not
        // use absence of a cached Windows app icon as evidence of any kind.
        if (title.isBlank() && hints.ongoing && hints.operationalCategory) return false
        val onlyText = when {
            title.isBlank() -> text.trim()
            text.isBlank() -> title.trim()
            else -> return true
        }
        return onlyText !in knownTransientStatusText ||
            (hints.hasContentIntent && !hints.operationalCategory && !hints.foregroundService)
    }
}
