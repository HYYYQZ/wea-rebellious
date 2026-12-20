package org.wea.companion

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import org.junit.Assert.*
import org.junit.Test

class PairingConfigProbeTest {
    private fun frame(payload: ByteArray, length: Int = payload.size): ByteArray =
        ByteArrayOutputStream().apply {
            DataOutputStream(this).apply { writeInt(length); write(payload) }
        }.toByteArray()

    @Test fun approvedFrameCanBeSavedAndAcked() {
        val reply = ByteArrayOutputStream()
        var writes = 0
        assertTrue(PairingConfigProbe.exchange(frame("sample".toByteArray()).inputStream(), reply, { true },
            { writes++; true }, { body -> assertEquals("sample", body); PairingConfigProbe.fixture }))
        assertEquals(1, writes)
        assertArrayEquals(byteArrayOf(0x41, 0x59), reply.toByteArray())
    }

    @Test fun rejectsOversizeIncompleteInvalidEncodingAndWrongFields() {
        val good = frame("sample".toByteArray())
        val malformed = listOf(frame(byteArrayOf(), 4097), frame(byteArrayOf(0), 2), frame(byteArrayOf(0xc3.toByte())), good)
        for (wire in malformed) {
            val reply = ByteArrayOutputStream()
            var writes = 0
            assertFalse(PairingConfigProbe.exchange(wire.inputStream(), reply, { true },
                { writes++; true }, { PairingConfigProbe.fixture.copy(password = "wrong fixture") }))
            assertEquals(0, writes)
            assertArrayEquals(byteArrayOf(0x41, 0x4e), reply.toByteArray())
        }
    }

    @Test fun staleSessionDoesNotSaveOrAcknowledge() {
        val reply = ByteArrayOutputStream()
        var live = true
        var writes = 0
        assertFalse(PairingConfigProbe.exchange(frame(byteArrayOf(1)).inputStream(), reply, { live },
            { writes++; true }, { live = false; PairingConfigProbe.fixture }))
        assertEquals(0, writes)
        assertArrayEquals(byteArrayOf(0x41), reply.toByteArray())
    }

    @Test fun guardedStoreRefusalGetsNegativeReceipt() {
        val reply = ByteArrayOutputStream()
        assertFalse(PairingConfigProbe.exchange(frame(byteArrayOf(1)).inputStream(), reply, { true },
            { false }, { PairingConfigProbe.fixture }))
        assertArrayEquals(byteArrayOf(0x41, 0x4e), reply.toByteArray())
    }
}