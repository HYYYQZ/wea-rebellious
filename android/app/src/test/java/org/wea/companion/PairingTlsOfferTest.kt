package org.wea.companion

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.InputStream
import org.junit.Assert.*
import org.junit.Test

class PairingTlsOfferTest {
    private val id = "9ee66527-207d-4e16-95d1-31a53207f52d"
    private val config = MqttConnectionSettings(60123, id, "fixture", "synthetic-only")
    private fun frame() = ByteArrayOutputStream().apply {
        DataOutputStream(this).apply { writeInt(4); writeBytes("test") }
    }.toByteArray().inputStream()

    @Test fun acceptsOnlyCanonicalNonzeroIdInTlsOffer() {
        fun read(marker: Int, value: String) =
            PairingTlsOffer.readLogicalId((byteArrayOf(marker.toByte()) + value.toByteArray()).inputStream())
        assertEquals(id, read(0x53, id))
        assertThrows(IllegalArgumentException::class.java) { read(0x54, id) }
        assertThrows(IllegalArgumentException::class.java) { read(0x53, id.uppercase()) }
        assertThrows(IllegalArgumentException::class.java) { read(0x53, "00000000-0000-0000-0000-000000000000") }
        assertThrows(java.io.EOFException::class.java) { read(0x53, id.take(10)) }
    }

    @Test fun withoutLiveApprovalDoesNotRequestOrReadConfiguration() {
        val out = ByteArrayOutputStream()
        val forbidden = object : InputStream() { override fun read(): Int = error("must not read") }
        assertEquals(InitialMqttPairing.Result.REJECTED,
            PairingTlsOffer.deliver(id, { false }, forbidden, out, { _, _ -> error("must not save") }) { error("must not decode") })
        assertEquals(0, out.size())
    }

    @Test fun doesNotWriteConfigurationForAnotherLogicalDevice() {
        val out = ByteArrayOutputStream()
        val different = "00e66527-207d-4e16-95d1-31a53207f52d"
        assertEquals(InitialMqttPairing.Result.REJECTED,
            PairingTlsOffer.deliver(different, { true }, frame(), out, { _, _ -> error("must not save") }) { config })
        assertArrayEquals(byteArrayOf(0x41, 0x4e), out.toByteArray())
    }

    @Test fun acceptsFourFieldsAndSendsReceiptOnlyAfterSave() {
        val out = ByteArrayOutputStream()
        var saves = 0
        val result = PairingTlsOffer.deliver(id, { true }, frame(), out, { settings, current ->
            assertTrue(current())
            assertTrue(settings.sameIdentity(config))
            assertArrayEquals(byteArrayOf(0x41), out.toByteArray())
            saves++
            true
        }) { config }
        assertEquals(InitialMqttPairing.Result.SAVED, result)
        assertEquals(1, saves)
        assertArrayEquals(byteArrayOf(0x41, 0x59), out.toByteArray())
    }

    @Test fun alreadyConfiguredHasDistinctReceiptOnlyForDesktopEnrollment() {
        for (additional in listOf(false, true)) {
            val out = ByteArrayOutputStream()
            val result = PairingTlsOffer.deliver(id, { true }, frame(), out, { _, _ -> false },
                discloseLogicalId = additional) { config }
            assertEquals(InitialMqttPairing.Result.ALREADY_CONFIGURED, result)
            val prefix = if (additional) byteArrayOf(0x41) + id.toByteArray(Charsets.US_ASCII) else byteArrayOf(0x41)
            assertArrayEquals(prefix + (if (additional) 0x43 else 0x4e).toByte(), out.toByteArray())
        }
    }

    @Test fun approvalRevokedAtStoreDoesNotSendSuccess() {
        var active = true
        val out = ByteArrayOutputStream()
        val result = PairingTlsOffer.deliver(id, { active }, frame(), out, { _, current ->
            active = false
            assertFalse(current())
            throw java.util.concurrent.CancellationException()
        }) { config }
        assertEquals(InitialMqttPairing.Result.REJECTED, result)
        assertArrayEquals(byteArrayOf(0x41), out.toByteArray())
    }
}
