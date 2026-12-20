package org.wea.companion

/**
 * Serializes companion business sessions; pairing and peer authentication happen before
 * reserve(). The connection owner must retain its lease until transport shutdown finishes.
 * Neither IP addresses, ADB presence, nor an unverified peer identifier grant admission.
 */
internal class DesktopSessionArbiter {
    /** A grant for a specific connection attempt, not a durable pairing credential. */
    class Lease internal constructor(val desktopId: String)

    private enum class Phase { RESERVED, ACTIVE, DRAINING }

    private var owner: Lease? = null
    private var phase: Phase? = null

    @Synchronized
    fun reserve(authenticatedDesktopId: String): Lease? {
        require(authenticatedDesktopId.isNotBlank())
        if (owner != null) return null
        return Lease(authenticatedDesktopId).also {
            owner = it
            phase = Phase.RESERVED
        }
    }

    /** Call after authentication and subscriptions are ready. */
    @Synchronized
    fun activate(lease: Lease): Boolean {
        if (owner !== lease || phase != Phase.RESERVED) return false
        phase = Phase.ACTIVE
        return true
    }

    @Synchronized
    fun acceptsBusiness(lease: Lease): Boolean = owner === lease && phase == Phase.ACTIVE

    /** Immediately stop admitting business; a replacement still cannot start yet. */
    @Synchronized
    fun beginClose(lease: Lease): Boolean {
        if (owner !== lease) return false
        phase = Phase.DRAINING
        return true
    }

    /** Only the owner may release, after its transport and handlers have stopped. */
    @Synchronized
    fun finishClose(lease: Lease): Boolean {
        if (owner !== lease || phase != Phase.DRAINING) return false
        owner = null
        phase = null
        return true
    }
}

