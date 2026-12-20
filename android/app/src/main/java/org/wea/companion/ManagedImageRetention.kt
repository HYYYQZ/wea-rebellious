package org.wea.companion

internal data class ManagedImage(val uri: String, val name: String, val pending: Boolean)
internal enum class ManagedImageState { PENDING, PUBLISHED, MISSING, UNVERIFIED }
internal class ImageRetentionPendingException(cause: Throwable) : IllegalStateException("Image saved; retention is pending", cause)

internal interface ManagedImageLedger {
    fun read(): List<ManagedImage>
    fun write(entries: List<ManagedImage>)
}

internal interface ManagedImageBackend {
    fun create(name: String): ManagedImage
    fun findPending(name: String): ManagedImage?
    fun state(entry: ManagedImage): ManagedImageState
    fun write(entry: ManagedImage, bytes: ByteArray)
    fun publish(entry: ManagedImage)
    fun delete(entry: ManagedImage)
}

internal class ManagedImageRetention(private val ledger: ManagedImageLedger, private val backend: ManagedImageBackend) {
    fun write(bytes: ByteArray, current: () -> Boolean) = synchronized(lock) {
        val entries = ledger.read().toMutableList()
        for (recorded in entries.toList().filter { it.pending }) {
            val entry = if (recorded.uri.isEmpty()) {
                val found = backend.findPending(recorded.name)
                if (found == null) { entries.remove(recorded); ledger.write(entries); continue }
                entries[entries.indexOf(recorded)] = found
                ledger.write(entries)
                found
            } else recorded
            when (backend.state(entry)) {
                ManagedImageState.PUBLISHED -> { entries[entries.indexOf(entry)] = entry.copy(pending = false); ledger.write(entries) }
                ManagedImageState.PENDING -> { backend.delete(entry); entries.remove(entry); ledger.write(entries) }
                ManagedImageState.MISSING -> { entries.remove(entry); ledger.write(entries) }
                ManagedImageState.UNVERIFIED -> error("Pending image ownership cannot be verified")
            }
        }
        check(current())
        val intent = ManagedImage("", "WEA-${java.util.UUID.randomUUID()}.png", true)
        entries.add(intent)
        ledger.write(entries)
        val entry = backend.create(intent.name)
        var published = false
        try {
            entries[entries.indexOf(intent)] = entry
            ledger.write(entries)
            backend.write(entry, bytes)
            check(current())
            backend.publish(entry)
            published = true
            entries[entries.indexOf(entry)] = entry.copy(pending = false)
            ledger.write(entries)
        } catch (failure: Throwable) {
            if (published) throw ImageRetentionPendingException(failure)
            if (!published) {
                try { backend.delete(entry); entries.remove(entry); ledger.write(entries) }
                catch (cleanup: Throwable) { failure.addSuppressed(cleanup) }
            }
            throw failure
        }
        try {
            while (entries.count { !it.pending } > 10) {
                val oldest = entries.first { !it.pending }
                when (backend.state(oldest)) {
                    ManagedImageState.MISSING -> Unit
                    ManagedImageState.PUBLISHED -> backend.delete(oldest)
                    else -> error("Image ownership cannot be verified")
                }
                entries.remove(oldest)
                ledger.write(entries)
            }
        } catch (failure: Exception) { throw ImageRetentionPendingException(failure) }
    }

    private companion object { val lock = Any() }
}
