package org.wea.companion

import java.util.concurrent.CancellationException

/** Caller serializes mutations and provides an identity derived from authenticated TLS. */
internal class DesktopEnrollment<T>(
    private val exists: (String)->Boolean,
    private val write: (String,T,()->Boolean)->Unit
) {
    fun add(id: String, value: T, identical: (String,T)->Boolean = { _,_ -> false },
        replaceExisting: Boolean = false, current: ()->Boolean): Boolean {
        require(id.matches(Regex("[0-9a-f]{64}")))
        if (!current()) throw CancellationException()
        if (exists(id)) {
            val alreadySaved = identical(id,value)
            if (!current()) throw CancellationException()
            if (alreadySaved) return true
            if (!replaceExisting) return false
        } else if (replaceExisting) {
            // A replacement approval does not authorize creating a revived record.
            return false
        }
        if (!current()) throw CancellationException()
        write(id,value,current)
        return true
    }
}

