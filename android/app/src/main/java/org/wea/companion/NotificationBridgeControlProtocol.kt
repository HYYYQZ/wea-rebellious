package org.wea.companion

import java.nio.charset.StandardCharsets.UTF_8

/** Small authenticated command contract for the normal WEA notification toggle. */
internal object NotificationBridgeControlProtocol {
    private const val VERSION = 1
    private const val MAX_PAYLOAD_BYTES = 4096
    fun isLive(expiresAt: Long, now: Long): Boolean = expiresAt > now
    fun runIfLive(expiresAt: Long, now: () -> Long, action: () -> Unit) {
        if (isLive(expiresAt, now())) action()
    }

    enum class Action(val wireValue: String) {
        STATUS("status"),
        ENABLE("enable"),
        DISABLE("disable");

        companion object {
            fun fromWire(value: String): Action? = entries.firstOrNull { it.wireValue == value }
        }
    }

    data class Status(
        val forwardingEnabled: Boolean,
        val notificationAccessGranted: Boolean,
        val listenerBound: Boolean,
        val mqttEnabled: Boolean,
        val mqttConnected: Boolean,
        val notificationSubscriptionReady: Boolean,
        val errorCode: String = ""
    )

    private val requestPattern = Regex("^\\s*\\{\\s*\"type\"\\s*:\\s*\"notification-bridge-control\"\\s*,\\s*\"version\"\\s*:\\s*1\\s*,\\s*\"action\"\\s*:\\s*\"(status|enable|disable)\"\\s*\\}\\s*$")
    fun process(payload: ByteArray, expiresAt: Long, now: () -> Long, current: () -> Boolean, execute: (Action) -> Status): ByteArray? {
        if (!isLive(expiresAt, now()) || !current()) return null
        val action = readRequest(payload) ?: return null
        return encodeStatus(execute(action))
    }
    fun encodeRequest(action: Action): ByteArray =
        "{\"type\":\"notification-bridge-control\",\"version\":$VERSION,\"action\":\"${action.wireValue}\"}".toByteArray(UTF_8)

    fun readRequest(payload: ByteArray): Action? {
        if (payload.isEmpty() || payload.size > MAX_PAYLOAD_BYTES) return null
        val match = requestPattern.matchEntire(String(payload, UTF_8)) ?: return null
        return Action.fromWire(match.groupValues[1])
    }

    fun encodeStatus(status: Status): ByteArray {
        val safeError = status.errorCode.takeIf { ERROR_CODE_PATTERN.matches(it) } ?: "control-failed"
        val json = "{\"type\":\"notification-bridge-status\",\"version\":$VERSION," +
            "\"forwardingEnabled\":${status.forwardingEnabled}," +
            "\"notificationAccessGranted\":${status.notificationAccessGranted}," +
            "\"listenerBound\":${status.listenerBound}," +
            "\"mqttEnabled\":${status.mqttEnabled}," +
            "\"mqttConnected\":${status.mqttConnected}," +
            "\"notificationSubscriptionReady\":${status.notificationSubscriptionReady}," +
            "\"errorCode\":\"$safeError\"}"
        return json.toByteArray(UTF_8)
    }

    private val ERROR_CODE_PATTERN = Regex("^[a-z-]{0,64}$")
}
