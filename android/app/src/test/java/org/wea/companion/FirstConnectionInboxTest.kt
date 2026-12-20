package org.wea.companion

import org.junit.Assert.*
import org.junit.Test

class FirstConnectionInboxTest {
    private class Attempt : FirstConnectionAttempt {
        var closed = false
        override fun close() { closed = true }
        override fun authenticate(): FirstConnectionSample = error("No test network")
    }

    @Test fun unexpiredOfferIsSingleUseAndCannotBeOverwritten() {
        val queue = FirstConnectionInbox({ 1L })
        val first = Attempt()
        val second = Attempt()
        assertTrue(queue.stage(first))
        assertFalse(queue.stage(second))
        assertTrue(second.closed)
        val claimed = requireNotNull(queue.take())
        val duringActive = Attempt()
        assertFalse(queue.stage(duringActive))
        assertTrue(duringActive.closed)
        assertNull(queue.take())
        assertFalse(first.closed)
        claimed.close()
        assertTrue(first.closed)
        assertTrue(queue.stage(Attempt()))
    }

    @Test fun expiredOfferClosesAndIsNotReturned() {
        var now = 1L
        val queue = FirstConnectionInbox({ now })
        val old = Attempt()
        assertTrue(queue.stage(old))
        now += 20_000L
        assertNull(queue.take())
        assertTrue(old.closed)
    }

    @Test fun replacedExpiredOfferIsClosed() {
        var now = 1L
        val queue = FirstConnectionInbox({ now })
        val old = Attempt()
        val fresh = Attempt()
        assertTrue(queue.stage(old))
        now += 20_000L
        assertTrue(queue.stage(fresh))
        assertTrue(old.closed)
        assertNotNull(queue.take())
    }
}