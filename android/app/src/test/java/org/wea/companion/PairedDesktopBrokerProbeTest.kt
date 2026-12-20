package org.wea.companion
import org.junit.Assert.*
import org.junit.Test

class PairedDesktopBrokerProbeTest {
    private val a = ByteArray(32) { 17 }
    private val b = ByteArray(32) { 34 }
    private val known = setOf("11".repeat(32), "22".repeat(32))
    private fun settings(port: Int) =
        MqttConnectionSettings(port,"6eb10586-813e-461b-af12-8e8256f90d6b","fixture","synthetic")

    @Test fun selectsOnlyTheCompletedHandshakePeer() {
        val result = PairedDesktopBrokerProbe.select(known,{
            assertArrayEquals(b,it)
            settings(PairedDesktopBrokerProbe.PORT)
        }) { b }
        assertArrayEquals(b,result!!.fingerprint)
    }
    @Test fun unknownAndRejectedPeerNeverReadCredentials() {
        val lookup: (ByteArray)->MqttConnectionSettings? = { error("No credential lookup") }
        assertNull(PairedDesktopBrokerProbe.select(setOf("22".repeat(32)),lookup) { a })
        assertNull(PairedDesktopBrokerProbe.select(known,lookup) { throw javax.net.ssl.SSLHandshakeException("fixture") })
        assertNull(PairedDesktopBrokerProbe.select(emptySet(),lookup) { error("No probe") })
    }
    @Test fun refusesLegacyPortOnNewProfile() {
        assertNull(PairedDesktopBrokerProbe.select(known,{ settings(21883) }) { a })
    }
}