package org.wea.companion



/** A claimed side effect precedes invalidation; invalidation never waits for it. */
internal class NotificationControlLifetime {
    private val state = java.util.concurrent.atomic.AtomicInteger(0) // active, claimed, invalid, invalid+claimed
    fun isActive(): Boolean = state.get() < 2
    fun invalidate() { state.getAndUpdate { if (it < 2) it + 2 else it } }
    fun <T> runIfActive(action: () -> T): T? {
        if (!state.compareAndSet(0, 1)) return null
        try { return action() } finally { state.getAndUpdate { if (it == 1) 0 else 2 } }
    }
}
