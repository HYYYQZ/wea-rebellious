package org.wea.companion

/** Local connection lifetime; never sent over MQTT or persisted. */
internal class MqttSessionEpoch {
    private val value = java.util.concurrent.atomic.AtomicLong()
    fun capture(): Long = value.get()
    fun invalidate() { value.incrementAndGet() }
    fun isCurrent(captured: Long): Boolean = value.get() == captured
}
