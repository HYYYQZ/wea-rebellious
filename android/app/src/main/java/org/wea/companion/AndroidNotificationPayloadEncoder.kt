package org.wea.companion

import org.json.JSONObject
import java.nio.charset.StandardCharsets
import java.util.UUID

/** Builds the bounded v1 WEA notification event without retaining notification text. */
internal object AndroidNotificationPayloadEncoder {
    fun encode(packageName: String, appName: String, title: String, text: String, eventId: String, synthetic: Boolean = false, channelId: String? = null): ByteArray {
        require(packageName.isNotBlank() && packageName.length <= 255)
        require(appName.isNotBlank() && appName.length <= 255)
        val normalizedEventId = UUID.fromString(eventId).toString()
        require(normalizedEventId != "00000000-0000-0000-0000-000000000000")

        return JSONObject()
            .put("version", 1)
            .put("type", "notification")
            .put("synthetic", synthetic)
            .put("package", packageName)
            .put("appName", appName.take(255))
            .put("title", title.take(512))
            .put("text", text.take(1500))
            .put("sensitive", !synthetic)
            .put("eventId", normalizedEventId)
            .apply {
                if (channelId != null && channelId.length <= 512 && channelId.isNotBlank() &&
                    channelId.none { it.isISOControl() }) put("channelId", channelId)
            }
            .toString()
            .toByteArray(StandardCharsets.UTF_8)
    }
}
