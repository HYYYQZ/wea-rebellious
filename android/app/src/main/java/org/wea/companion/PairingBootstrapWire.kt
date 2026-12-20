package org.wea.companion

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.InputStream
import java.io.OutputStream

/** Public, versioned bootstrap only. Never carries credentials or authorizes configuration writes. */
internal object PairingBootstrapWire {
    // The socket name routes the public offer over the selected, already-authorized ADB connection.
    const val SOCKET = "wea-first-setup-v1"
    const val ADB_SHELL_UID = 2000
    private const val VERSION = 1
    private const val BODY_SIZE = 66  // big-endian TLS port, nonce, and SHA-256 host certificate pin
    private val DOMAIN = "WEA-FIRST-SETUP-ADB-v1\u0000".toByteArray(Charsets.US_ASCII)

    data class Offer(val port: Int, val hostPin: ByteArray)

    data class Proof(val certificate: ByteArray, val signature: ByteArray)

    fun respond(
        peerUid: Int,
        isCurrent: () -> Boolean,
        input: InputStream,
        output: OutputStream,
        onOffer: (Offer) -> Unit = {},
        sign: (ByteArray) -> Proof
    ): Boolean {
        if (peerUid != ADB_SHELL_UID || !isCurrent()) return false
        val request = DataInputStream(input)
        if (request.readUnsignedByte() != VERSION || request.readUnsignedShort() != BODY_SIZE) return false
        val body = ByteArray(BODY_SIZE)
        request.readFully(body)
        val port = ((body[0].toInt() and 255) shl 8) or (body[1].toInt() and 255)
        if (port < 49152 || body.sliceArray(2 until 34).all { it == 0.toByte() } ||
            body.sliceArray(34 until 66).all { it == 0.toByte() } || !isCurrent()) return false
        val proof = sign(DOMAIN + body)
        if (proof.certificate.size !in 1..1024 || proof.signature.size !in 1..80 || !isCurrent()) return false
        DataOutputStream(output).apply {
            writeByte(VERSION)
            writeShort(proof.certificate.size)
            write(proof.certificate)
            writeShort(proof.signature.size)
            write(proof.signature)
            flush()
        }
        if (!isCurrent()) return false
        onOffer(Offer(port, body.copyOfRange(34, 66)))
        return true
    }
}
