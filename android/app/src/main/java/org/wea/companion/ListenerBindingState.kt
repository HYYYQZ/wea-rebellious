package org.wea.companion

internal class ListenerBindingState {
    private val lock = Any()
    private var bound = false
    private val observers = LinkedHashSet<() -> Unit>()

    fun isBound(): Boolean = synchronized(lock) { bound }
    fun update(value: Boolean) {
        val listeners = synchronized(lock) {
            if (bound == value) return
            bound = value
            observers.toList()
        }
        listeners.forEach { listener -> runCatching { listener() } }
    }
    fun observe(listener: () -> Unit): AutoCloseable {
        synchronized(lock) { observers.add(listener) }
        listener()
        return AutoCloseable { synchronized(lock) { observers.remove(listener) } }
    }
}
