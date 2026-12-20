package org.wea.companion

/** A duplicate remains rejected until its original MQTT expiry; full means fail closed. */
internal class NotificationCommandGate(private val capacity: Int = 512) {
    private val seen = LinkedHashMap<String, Long>()
    @Synchronized fun admit(id: String, expiresAt: Long, now: Long): Boolean {
        seen.entries.removeAll { it.value <= now }
        if (expiresAt <= now || id in seen || seen.size >= capacity) return false
        seen[id] = expiresAt
        return true
    }
    fun canApply(expiresAt: Long, now: Long, current: () -> Boolean): Boolean = expiresAt > now && current()
}
