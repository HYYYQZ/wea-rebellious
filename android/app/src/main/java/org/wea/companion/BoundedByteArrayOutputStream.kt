package org.wea.companion

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.OutputStream

internal class OutputLimitExceededException : IOException("bounded output limit exceeded")

internal class BoundedByteArrayOutputStream(private val limit: Int) : OutputStream() {
    private val buffer = ByteArrayOutputStream(minOf(limit.coerceAtLeast(1), 1024))

    init { require(limit > 0) }

    override fun write(value: Int) {
        ensureCapacity(1)
        buffer.write(value)
    }

    override fun write(bytes: ByteArray, offset: Int, length: Int) {
        if (offset < 0 || length < 0 || length > bytes.size - offset) throw IndexOutOfBoundsException()
        ensureCapacity(length)
        buffer.write(bytes, offset, length)
    }

    fun toByteArray(): ByteArray = buffer.toByteArray()

    private fun ensureCapacity(additional: Int) {
        if (additional > limit - buffer.size()) throw OutputLimitExceededException()
    }
}
