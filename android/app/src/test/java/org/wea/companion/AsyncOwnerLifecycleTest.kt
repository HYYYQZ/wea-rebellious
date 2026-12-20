package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executor

class AsyncOwnerLifecycleTest {
    @Test
    fun delayedAcquireAfterDisableIsReleasedWhenItFinallyCompletes() {
        val acquireResult = CompletableFuture<Unit>()
        val releaseResult = CompletableFuture<Unit>()
        var releases = 0
        val lifecycle = AsyncOwnerLifecycle(
            executor = directExecutor,
            acquire = { acquireResult },
            release = { releases += 1; releaseResult },
            sameIdentity = String::equals
        )

        lifecycle.setDesired("device-a")
        lifecycle.setDesired(null)
        assertEquals(0, releases)

        acquireResult.complete(Unit)
        assertEquals(1, releases)
        releaseResult.complete(Unit)
        lifecycle.setDesired(null)
        assertEquals(1, releases)
    }

    @Test
    fun reenableWaitsForLateReleaseBeforeAcquiringAgain() {
        val acquisitions = mutableListOf<CompletableFuture<Unit>>()
        val releases = mutableListOf<CompletableFuture<Unit>>()
        val lifecycle = AsyncOwnerLifecycle(
            executor = directExecutor,
            acquire = { CompletableFuture<Unit>().also(acquisitions::add) },
            release = { CompletableFuture<Unit>().also(releases::add) },
            sameIdentity = String::equals
        )

        lifecycle.setDesired("device-a")
        acquisitions[0].complete(Unit)
        lifecycle.setDesired(null)
        lifecycle.setDesired("device-a")
        assertEquals(1, acquisitions.size)
        assertEquals(1, releases.size)

        releases[0].complete(Unit)
        assertEquals(2, acquisitions.size)
        acquisitions[1].complete(Unit)
        assertTrue(releases.isNotEmpty())

        lifecycle.setDesired(null)
        assertEquals(2, releases.size)
        releases[1].complete(Unit)
        assertTrue(releases[1].isDone)
    }

    @Test
    fun queuedNotificationMustStillBeCurrentReadyAndUnexpired() {
        assertTrue(shouldPublishQueuedNotification(4, 4, 101, 100, forwardingReady = true))
        assertFalse(shouldPublishQueuedNotification(4, 5, 101, 100, forwardingReady = true))
        assertFalse(shouldPublishQueuedNotification(4, 4, 100, 100, forwardingReady = true))
        assertFalse(shouldPublishQueuedNotification(4, 4, 101, 100, forwardingReady = false))
    }

    private companion object {
        val directExecutor = Executor { command -> command.run() }
    }
}
