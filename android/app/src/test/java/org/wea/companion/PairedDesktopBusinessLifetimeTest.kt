package org.wea.companion

import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.CompletableFuture

class PairedDesktopBusinessLifetimeTest {
    @Test fun refusesReplacementUntilOldOwnersCloseAndDropsOldCallbacks() {
        val life = PairedDesktopBusinessLifetime()
        val legacy = life.reserve("legacy")!!
        assertTrue(life.ready(legacy))
        assertNull(life.reserve("other"))
        val closing = CompletableFuture<Unit>()
        val done = life.drain(legacy) { closing }
        assertFalse(life.isCurrent(legacy))
        assertNull(life.reserve("other"))
        assertFalse(life.drain(legacy) { error("must not overlap a drain") }.join())
        closing.complete(Unit)
        assertTrue(done.join())
        val next = life.reserve("other")!!
        assertTrue(life.ready(next))
        assertFalse(life.isCurrent(legacy))
        assertFalse(life.drain(legacy) { error("stale owner") }.join())
        assertTrue(life.isCurrent(next))
    }
    @Test fun failedDrainDoesNotFreeAnOldSession() {
        val life = PairedDesktopBusinessLifetime()
        val active = life.reserve("a")!!
        assertTrue(life.ready(active))
        assertTrue(life.drain(active) { CompletableFuture.failedFuture(IllegalStateException()) }.isCompletedExceptionally)
        assertFalse(life.isCurrent(active))
        assertNull(life.reserve("b"))
        assertTrue(life.drain(active) { CompletableFuture.completedFuture(Unit) }.join())
        assertNotNull(life.reserve("b"))
    }
}