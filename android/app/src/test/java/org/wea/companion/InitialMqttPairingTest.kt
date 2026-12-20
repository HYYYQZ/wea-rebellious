package org.wea.companion

import org.junit.Assert.*
import org.junit.Test

class InitialMqttPairingTest {
    private val id = "9ee66527-207d-4e16-95d1-31a53207f52d"
    private val fields = mapOf(
        "version" to 1, "brokerHost" to "127.0.0.1", "brokerPort" to 21883,
        "deviceId" to id, "username" to "fixture", "password" to "synthetic-only"
    )

    private inner class Fixture {
        var current = true
        private val approval = ForegroundPairingApproval { 1L }.apply { resume() }
        private val token = checkNotNull(approval.begin())
        fun pause() = approval.pause()
        var reads = 0
        var writes = 0
        var configured = false
        var failSave = false
        var delivered: MqttConnectionSettings? = null

        fun receive(input: Map<String, Any> = fields, onRead: () -> Unit = {}): InitialMqttPairing.Result {
            val receiver = InitialMqttPairing(
                saveIfUnconfigured = {
                    if (failSave) throw IllegalStateException()
                    if (configured) false else { writes++; configured = true; delivered = it; true }
                },
                decode = { MqttPairingConfigCodec.initialFields(input::get) }
            )
            return receiver.receive(id, { approval.consume(token) }, { current }) {
                reads++
                onRead()
                "fixture frame"
            }
        }
    }

    @Test fun noReadOrWriteWithoutApproval() {
        val f = Fixture().apply { pause() }
        assertEquals(InitialMqttPairing.Result.REJECTED, f.receive())
        assertEquals(0, f.reads)
        assertEquals(0, f.writes)
    }

    @Test fun disconnectDuringReadDoesNotWrite() {
        val f = Fixture()
        assertEquals(InitialMqttPairing.Result.REJECTED, f.receive { f.current = false })
        assertEquals(0, f.writes)
    }

    @Test fun incompleteOrWrongTypeDoesNotWrite() {
        for (input in listOf(fields - "password", fields + ("brokerPort" to "21883"),
            fields + ("password" to 123), fields + ("brokerHost" to "192.0.2.1"))) {
            val f = Fixture()
            assertEquals(InitialMqttPairing.Result.REJECTED, f.receive(input))
            assertEquals(0, f.writes)
        }
    }

    @Test fun payloadMustMatchAttemptIdentity() {
        val f = Fixture()
        assertEquals(InitialMqttPairing.Result.REJECTED,
            f.receive(fields + ("deviceId" to "8ee66527-207d-4e16-95d1-31a53207f52d")))
        assertEquals(0, f.writes)
    }

    @Test fun storedPairingAloneBlocksAutomaticSave() {
        val f = Fixture().apply { configured = true }
        assertEquals(InitialMqttPairing.Result.ALREADY_CONFIGURED, f.receive())
        assertEquals(0, f.writes)
    }

    @Test fun successfulReceiveSavesOnceWithoutRequestingConnectionOrNotification() {
        val f = Fixture()
        assertEquals(InitialMqttPairing.Result.SAVED, f.receive())
        assertEquals(MqttConnectionSettings(21883, id, "fixture", "synthetic-only"), f.delivered)
        assertEquals(InitialMqttPairing.Result.REJECTED, f.receive())
        assertEquals(1, f.writes)
    }

    @Test fun storageFailureIsNotReportedAsSaved() {
        val f = Fixture().apply { failSave = true }
        assertEquals(InitialMqttPairing.Result.SAVE_UNCONFIRMED, f.receive())
        assertEquals(0, f.writes)
    }
}