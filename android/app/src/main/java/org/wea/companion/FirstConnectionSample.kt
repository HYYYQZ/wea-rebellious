package org.wea.companion

/** Isolated UI handoff: represents an already authenticated live test connection. */
internal interface FirstConnectionAttempt : java.io.Closeable {
    fun authenticate(): FirstConnectionSample
}

/** Process-local, bounded, single pending handoff. No rebind or persistence. */
internal class FirstConnectionInbox(private val now: () -> Long, private val maxAge: Long = 20_000L) {
    private var pending: Pair<Long, FirstConnectionAttempt>? = null
    private var active = false

    @Synchronized fun stage(attempt: FirstConnectionAttempt): Boolean {
        val last = pending
        val current = now()
        if (active || (last != null && current - last.first in 0L until maxAge)) {
            attempt.close()
            return false
        }
        last?.second?.close()
        pending = current to attempt
        return true
    }

    @Synchronized fun take(): FirstConnectionAttempt? {
        val last = pending ?: return null
        pending = null
        if (now() - last.first !in 0L until maxAge) {
            last.second.close()
            return null
        }
        active = true
        val delegate = last.second
        return object : FirstConnectionAttempt {
            private val closed = java.util.concurrent.atomic.AtomicBoolean()
            override fun authenticate(): FirstConnectionSample {
                check(!closed.get())
                val sample = delegate.authenticate()
                return FirstConnectionSample(sample::confirm) {
                    try { sample.close() } finally { close() }
                }
            }
            override fun close() {
                if (closed.compareAndSet(false, true)) {
                    try { delegate.close() } finally {
                        synchronized(this@FirstConnectionInbox) { active = false }
                    }
                }
            }
        }
    }
}

internal object FirstConnectionStage {
    val inbox = FirstConnectionInbox(android.os.SystemClock::elapsedRealtime)
    val foregroundWake = java.util.concurrent.atomic.AtomicReference<(() -> Unit)?>(null)

    fun wakeIfForeground(): Boolean {
        val wake = foregroundWake.get() ?: return false
        wake()
        return true
    }
}

internal class FirstConnectionSample(
    private val readMarker: (() -> Boolean) -> Boolean,
    private val disconnect: () -> Unit
) {
    var approved = false // Main thread only, for the dialog's lifetime.
    private val closed = java.util.concurrent.atomic.AtomicBoolean()
    private val used = java.util.concurrent.atomic.AtomicBoolean()

    fun confirm(approvalCurrent: () -> Boolean): Boolean =
        !closed.get() && approvalCurrent() && used.compareAndSet(false, true) &&
            readMarker { !closed.get() && approvalCurrent() }
    fun close() {
        if (closed.compareAndSet(false, true)) disconnect()
    }
}