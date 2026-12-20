package org.wea.companion

import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class ManagedImageRetentionTest {
    private class Ledger : ManagedImageLedger {
        var entries = listOf<ManagedImage>()
        override fun read() = entries.toList()
        override fun write(entries: List<ManagedImage>) { this.entries = entries.toList() }
    }
    private class Backend : ManagedImageBackend {
        var next = 0
        val rows = linkedMapOf<String, ManagedImageState>()
        val removed = mutableListOf<String>()
        val names = mutableMapOf<String, String>()
        var failWrite = false
        var failDelete = false
        var unverified: String? = null
        override fun create(name: String): ManagedImage { val id = (++next).toString(); rows[id] = ManagedImageState.PENDING; names[id] = name; return ManagedImage(id, name, true) }
        override fun findPending(name: String): ManagedImage? = names.entries.singleOrNull { it.value == name && rows[it.key] == ManagedImageState.PENDING }?.let { ManagedImage(it.key, name, true) }
        override fun state(entry: ManagedImage): ManagedImageState = if (entry.uri == unverified) ManagedImageState.UNVERIFIED else rows[entry.uri] ?: ManagedImageState.MISSING
        override fun write(entry: ManagedImage, bytes: ByteArray) { if (failWrite) error("write") }
        override fun publish(entry: ManagedImage) { rows[entry.uri] = ManagedImageState.PUBLISHED }
        override fun delete(entry: ManagedImage) { if (failDelete) error("delete"); rows.remove(entry.uri); removed.add(entry.uri) }
    }

    @Test fun elevenAndRestartKeepFifoWithoutTouchingUnmanaged() {
        val ledger = Ledger(); val backend = Backend(); backend.rows["unmanaged"] = ManagedImageState.PUBLISHED
        repeat(11) { ManagedImageRetention(ledger, backend).write(byteArrayOf(1)) { true } }
        assertEquals((2..11).map(Int::toString), ledger.entries.map { it.uri })
        assertEquals(listOf("1"), backend.removed)
        assertTrue(backend.rows.containsKey("unmanaged"))
    }

    @Test fun failureDoesNotDeleteOldAndDeleteFailureCanRetry() {
        val ledger = Ledger(); val backend = Backend(); val retention = ManagedImageRetention(ledger, backend)
        repeat(10) { retention.write(byteArrayOf(1)) { true } }
        backend.failWrite = true
        assertThrows(IllegalStateException::class.java) { retention.write(byteArrayOf(1)) { true } }
        assertEquals((1..10).map(Int::toString), ledger.entries.map { it.uri })
        backend.failWrite = false; backend.failDelete = true
        assertThrows(IllegalStateException::class.java) { retention.write(byteArrayOf(1)) { true } }
        assertEquals(11, ledger.entries.size); assertTrue(backend.rows.containsKey("1"))
        backend.failDelete = false
        ManagedImageRetention(ledger, backend).write(byteArrayOf(1)) { true }
        assertEquals(10, ledger.entries.size); assertEquals(listOf("11", "1", "2"), backend.removed)
    }

    @Test fun unverifiedOwnershipNeverDeletesAndPendingRecoveryIsRecorded() {
        val ledger = Ledger(); val backend = Backend(); val retention = ManagedImageRetention(ledger, backend)
        repeat(10) { retention.write(byteArrayOf(1)) { true } }
        backend.unverified = "1"
        assertThrows(IllegalStateException::class.java) { retention.write(byteArrayOf(1)) { true } }
        assertTrue(backend.rows.containsKey("1")); assertTrue(backend.removed.isEmpty())
        assertEquals(11, ledger.entries.size)
        backend.unverified = null
        val pending = backend.create("test-pending"); ledger.write(ledger.read() + pending)
        retention.write(byteArrayOf(1)) { true }
        assertTrue(backend.removed.contains(pending.uri)); assertEquals(10, ledger.entries.size)
    }

    @Test fun concurrentSavesSerialize() {
        val ledger = Ledger(); val backend = Backend(); val executor = Executors.newFixedThreadPool(4)
        val start = CountDownLatch(1)
        try {
            val jobs = (1..24).map { executor.submit { start.await(); ManagedImageRetention(ledger, backend).write(byteArrayOf(1)) { true } } }
            start.countDown(); jobs.forEach { it.get(5, TimeUnit.SECONDS) }
            assertEquals((15..24).map(Int::toString), ledger.entries.map { it.uri })
            assertEquals(14, backend.removed.size)
        } finally { executor.shutdownNow() }
    }

    @Test fun intentRecoveryUsesOnlyExactPendingName() {
        val ledger = Ledger(); val backend = Backend()
        val orphan = backend.create("reserved-name")
        val unrelated = backend.create("different-name")
        ledger.write(listOf(ManagedImage("", "missing-name", true), ManagedImage("", "reserved-name", true)))
        ManagedImageRetention(ledger, backend).write(byteArrayOf(1)) { true }
        assertTrue(backend.removed.contains(orphan.uri))
        assertTrue(backend.rows.containsKey(unrelated.uri))
        assertEquals(1, ledger.entries.size)
        assertFalse(ledger.entries.single().pending)
    }
}
