package org.wea.companion

internal object AppMetadataPolicy {
    const val MAX_PACKAGE_CHARS = 255
    const val MAX_LABEL_CODE_POINTS = 128
    const val ICON_EDGE_PX = 48
    const val MAX_ICON_PNG_BYTES = 16 * 1024

    private val packagePattern = Regex("^[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)*$")
    private val pngSignature = byteArrayOf(0x89.toByte(), 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a)

    // No launch intent under restricted package visibility is inconclusive.
    fun launcherStatus(hasIntent: Boolean, exhaustiveVisibility: Boolean): Boolean? =
        if (hasIntent) true else if (exhaustiveVisibility) false else null

    fun isValidPackageName(value: String): Boolean =
        value.isNotBlank() && value.length <= MAX_PACKAGE_CHARS && packagePattern.matches(value)

    fun safeLabel(value: String?, packageName: String): String {
        val source = value.orEmpty()
        val clean = buildString {
            var index = 0
            var count = 0
            while (index < source.length && count < MAX_LABEL_CODE_POINTS) {
                val cp = source.codePointAt(index)
                index += Character.charCount(cp)
                if (!Character.isISOControl(cp) && cp !in 0xD800..0xDFFF) appendCodePoint(cp)
                count++
            }
        }.trim()
        return clean.ifEmpty { packageName }
    }

    /** Header/size gate only; this does not validate PNG chunks, CRCs, or decodability. */
    fun hasPngHeaderAndDimensions(bytes: ByteArray): Boolean {
        if (bytes.size !in 33..MAX_ICON_PNG_BYTES) return false
        if (!pngSignature.indices.all { bytes[it] == pngSignature[it] }) return false
        if (readUInt32(bytes, 8) != 13L) return false
        if (bytes[12] != 0x49.toByte() || bytes[13] != 0x48.toByte() ||
            bytes[14] != 0x44.toByte() || bytes[15] != 0x52.toByte()) return false
        return readUInt32(bytes, 16) == ICON_EDGE_PX.toLong() &&
            readUInt32(bytes, 20) == ICON_EDGE_PX.toLong()
    }

    private fun readUInt32(bytes: ByteArray, offset: Int): Long =
        ((bytes[offset].toLong() and 0xff) shl 24) or
            ((bytes[offset + 1].toLong() and 0xff) shl 16) or
            ((bytes[offset + 2].toLong() and 0xff) shl 8) or
            (bytes[offset + 3].toLong() and 0xff)
}
