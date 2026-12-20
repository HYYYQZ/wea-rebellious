package org.wea.companion

/** Exact source and payload allowlist; this type exists only in the Debug variant. */
internal object SyntheticNotificationGate {
    const val SOURCE_PACKAGE = "org.wea.syntheticnotificationtest"
    const val SELF_TEST_PACKAGE = "org.wea.companion.mqttdebug"
    const val TEST_ID = 8472
    const val TEST_CHANNEL = "wea_test"
    const val TEST_TITLE = "WEA synthetic test"
    const val TEST_TEXT = "Synthetic payload — no real notification data"

    fun acceptsEnvelope(packageName: String, id: Int, channelId: String?): Boolean =
        (packageName == SOURCE_PACKAGE || packageName == SELF_TEST_PACKAGE) &&
            id == TEST_ID && channelId == TEST_CHANNEL

    fun acceptsPayload(title: String, text: String): Boolean =
        title == TEST_TITLE && text == TEST_TEXT
}
