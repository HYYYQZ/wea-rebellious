package org.wea.companion

/** One foreground approval, revocable while the authenticated worker receives the payload.
 * The guard does not authenticate peers and never holds its lock during socket or disk I/O.
 */
internal class ForegroundPairingApproval(private val elapsedMillis: () -> Long) {
    private var foreground = false
    private var pending: Any? = null
    private var approved: Any? = null
    private var openedAt = 0L

    @Synchronized fun resume() { foreground = true }

    @Synchronized fun pause() {
        foreground = false
        pending = null
        approved = null
    }

    @Synchronized fun begin(): Any? {
        if (!foreground) return null
        approved = null
        openedAt = elapsedMillis()
        return Any().also { pending = it }
    }

    @Synchronized fun cancel(token: Any) {
        if (pending === token) pending = null
        if (approved === token) approved = null
    }

    // The worker may check the resulting lease, but it cannot renew it.
    @Synchronized fun approve(token: Any): (() -> Boolean)? {
        if (!foreground || pending !== token) return null
        pending = null
        if (!withinDeadline()) return null
        approved = token
        return { isApproved(token) }
    }

    fun consume(token: Any): Boolean = approve(token) != null

    @Synchronized private fun isApproved(token: Any): Boolean =
        foreground && approved === token && withinDeadline()

    private fun withinDeadline() = elapsedMillis() - openedAt in 0L until 60_000L
}
