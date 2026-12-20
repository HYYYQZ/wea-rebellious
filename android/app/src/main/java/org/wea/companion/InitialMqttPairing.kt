package org.wea.companion

import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer

/** Called only with the same authenticated, bounded connection used for the foreground approval.
 * This receiver does not authenticate a peer, expose an entry point, or start the MQTT bus.
 */
internal class InitialMqttPairing(
    private val saveIfUnconfigured: (MqttConnectionSettings) -> Boolean,
    private val decode: (String) -> MqttConnectionSettings = MqttPairingConfigCodec::parseInitial
) {
    enum class Result { REJECTED, ALREADY_CONFIGURED, SAVE_UNCONFIRMED, SAVED, SAVED_RECEIPT_LOST }

    fun exchange(
        expectedLogicalId: String,
        consumeForegroundApproval: () -> Boolean,
        isCurrent: () -> Boolean,
        input: InputStream,
        output: OutputStream, discloseLogicalId: Boolean = false
    ): Result {
        var offered = false
        val result = receive(expectedLogicalId, consumeForegroundApproval, isCurrent) {
            if (discloseLogicalId) {
                require(java.util.UUID.fromString(expectedLogicalId).toString() == expectedLogicalId &&
                    expectedLogicalId != "00000000-0000-0000-0000-000000000000")
                output.write(byteArrayOf(0x41) + expectedLogicalId.toByteArray(Charsets.US_ASCII))
            } else output.write(0x41)
            output.flush()
            offered = true
            readFrame(input)
        }
        if (!offered || !isCurrent()) {
            return if (result == Result.SAVED) Result.SAVED_RECEIPT_LOST else result
        }
        try {
            output.write(when (result) {
                Result.SAVED -> 0x59
                Result.SAVE_UNCONFIRMED -> 0x55
                Result.ALREADY_CONFIGURED -> if (discloseLogicalId) 0x43 else 0x4e
                else -> 0x4e
            })
            output.flush()
        } catch (_: IOException) {
            if (result == Result.SAVED) return Result.SAVED_RECEIPT_LOST
        }
        return result
    }

    fun receive(
        expectedLogicalId: String,
        consumeForegroundApproval: () -> Boolean,
        isCurrent: () -> Boolean,
        readPayload: () -> String
    ): Result {
        val config = try {
            if (!isCurrent() || !consumeForegroundApproval() || !isCurrent()) return Result.REJECTED
            decode(readPayload()).also {
                if (it.normalizedDeviceId != expectedLogicalId || !isCurrent()) return Result.REJECTED
            }
        } catch (_: Exception) {
            return Result.REJECTED
        }
        return try {
            if (saveIfUnconfigured(config)) Result.SAVED else Result.ALREADY_CONFIGURED
        } catch (_: java.util.concurrent.CancellationException) {
            Result.REJECTED
        } catch (_: Exception) {
            Result.SAVE_UNCONFIRMED
        }
    }

    private fun readFrame(input: InputStream): String {
        val frame = DataInputStream(input)
        val length = frame.readInt()
        require(length in 1..4096)
        val bytes = ByteArray(length)
        try {
            frame.readFully(bytes)
            return Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString()
        } finally {
            bytes.fill(0)
        }
    }
}
