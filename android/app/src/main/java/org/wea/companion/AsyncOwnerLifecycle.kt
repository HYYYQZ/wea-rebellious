package org.wea.companion

import java.util.concurrent.CompletableFuture
import java.util.concurrent.CompletionException
import java.util.concurrent.ExecutionException
import java.util.concurrent.Executor

/** Serializes asynchronous owner acquire/release while always reconciling to the latest desired state. */
internal class AsyncOwnerLifecycle<T>(
    private val executor: Executor,
    private val acquire: (T) -> CompletableFuture<*>,
    private val release: () -> CompletableFuture<*>,
    private val sameIdentity: (T, T) -> Boolean,
    private val onAcquireComplete: (T) -> Unit = {},
    private val onAcquireFailure: (Throwable) -> Unit = {},
    private val onReleaseComplete: (Throwable?) -> Unit = {},
    private val releaseScoped: ((T) -> CompletableFuture<*>)? = null
) {
    private var desired: T? = null
    private var active: T? = null
    private var acquireToken: Any? = null
    private var releaseToken: Any? = null

    /** Must be called on the supplied serial executor. */
    fun setDesired(value: T?) {
        desired = value
        reconcile()
    }

    private fun reconcile() {
        if (acquireToken != null || releaseToken != null) return

        val current = active
        val target = desired
        if (current != null) {
            if (target != null && sameIdentity(current, target)) return
            startRelease(current)
            return
        }
        if (target != null) startAcquire(target)
    }

    private fun startAcquire(target: T) {
        val token = Any()
        acquireToken = token
        val operation = try {
            acquire(target)
        } catch (failure: Throwable) {
            failedFuture(failure)
        }
        operation.whenComplete { _, failure ->
            executor.execute {
                if (acquireToken !== token) return@execute
                acquireToken = null
                if (failure == null) {
                    active = target
                    onAcquireComplete(target)
                    val latest = desired
                    if (latest == null || !sameIdentity(target, latest)) reconcile()
                } else {
                    onAcquireFailure(unwrap(failure))
                    val latest = desired
                    if (latest != null && !sameIdentity(target, latest)) reconcile()
                }
            }
        }
    }

    private fun startRelease(target: T) {
        val token = Any()
        releaseToken = token
        val operation = try {
            releaseScoped?.invoke(target) ?: release()
        } catch (failure: Throwable) {
            failedFuture(failure)
        }
        operation.whenComplete { _, failure ->
            executor.execute {
                if (releaseToken !== token) return@execute
                releaseToken = null
                active = null
                onReleaseComplete(failure?.let(::unwrap))
                reconcile()
            }
        }
    }

    private fun failedFuture(failure: Throwable): CompletableFuture<Unit> =
        CompletableFuture<Unit>().also { it.completeExceptionally(failure) }

    private fun unwrap(failure: Throwable): Throwable {
        var current = failure
        while ((current is CompletionException || current is ExecutionException) && current.cause != null) {
            current = current.cause!!
        }
        return current
    }
}

internal fun shouldPublishQueuedNotification(
    eventGeneration: Long,
    currentGeneration: Long,
    expiresAtMillis: Long,
    nowMillis: Long,
    forwardingReady: Boolean
): Boolean = eventGeneration == currentGeneration && expiresAtMillis > nowMillis && forwardingReady
