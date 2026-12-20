package org.wea.companion

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.IOException
import org.junit.Assert.*
import org.junit.Test

class InitialMqttPairingExchangeTest {
    private val settings = MqttConnectionSettings(
        21883, "152341d4-f409-479d-a258-966e4e4727e5", "lab-user", "lab-password"
    )

    private fun frame(body: ByteArray = byteArrayOf(0x61), length: Int = body.size) =
        ByteArrayOutputStream().apply { DataOutputStream(this).apply { writeInt(length); write(body) } }
            .toByteArray().inputStream()

    @Test fun additionalDesktopOnlyDisclosesSamePhoneIdentityAfterApproval() {
        val receiver = InitialMqttPairing({ error("wrong identity must not save") },
            { MqttConnectionSettings(21883, "6eb10586-813e-461b-af12-8e8256f90d6b", "lab", "fixture") })
        val out = ByteArrayOutputStream()
        assertEquals(InitialMqttPairing.Result.REJECTED,
            receiver.exchange(settings.normalizedDeviceId, { false }, { true }, frame(), out, true))
        assertEquals(0, out.size())
        assertEquals(InitialMqttPairing.Result.REJECTED,
            receiver.exchange(settings.normalizedDeviceId, { true }, { true }, frame(), out, true))
        assertArrayEquals(("A" + settings.normalizedDeviceId + "N").toByteArray(Charsets.US_ASCII), out.toByteArray())
    }

    @Test fun deniedApprovalNeverAsksHostToSend() {
        val input = frame()
        val output = ByteArrayOutputStream()
        val receiver = InitialMqttPairing({ error("must not save") }, { error("must not decode") })
        val before = input.available()
        assertEquals(InitialMqttPairing.Result.REJECTED,
            receiver.exchange(settings.normalizedDeviceId, { false }, { true }, input, output))
        assertEquals(before, input.available())
        assertEquals(0, output.size())
    }

    @Test fun authenticatedAttemptMaySendOnceAfterApproval() {
        var unused = true
        var stored: MqttConnectionSettings? = null
        val output = ByteArrayOutputStream()
        val receiver = InitialMqttPairing({ stored = it; true }, { assertEquals("a", it); settings })
        fun run() = receiver.exchange(settings.normalizedDeviceId, { unused.also { unused = false } },
            { true }, frame(), output)
        assertEquals(InitialMqttPairing.Result.SAVED, run())
        assertEquals(settings, stored)
        assertEquals(InitialMqttPairing.Result.REJECTED, run())
        assertArrayEquals(byteArrayOf(0x41, 0x59), output.toByteArray())
    }

    @Test fun staleAttemptDoesNotSaveOrEmitFinalReceipt() {
        var live = true
        val output = ByteArrayOutputStream()
        val receiver = InitialMqttPairing({ error("must not save") }, { live = false; settings })
        assertEquals(InitialMqttPairing.Result.REJECTED,
            receiver.exchange(settings.normalizedDeviceId, { true }, { live }, frame(), output))
        assertArrayEquals(byteArrayOf(0x41), output.toByteArray())
    }

    @Test fun badFrameIsRefusedBeforeStorage() {
        val receiver = InitialMqttPairing({ error("must not save") }, { error("must not decode") })
        for (input in listOf(frame(length = 4097), frame(length = 2), frame(byteArrayOf(0xc3.toByte())))) {
            val output = ByteArrayOutputStream()
            assertEquals(InitialMqttPairing.Result.REJECTED,
                receiver.exchange(settings.normalizedDeviceId, { true }, { true }, input, output))
            assertArrayEquals(byteArrayOf(0x41, 0x4e), output.toByteArray())
        }
    }

    @Test fun receiptFailureRetainsSavedSettingsAndRetryDoesNotOverwrite() {
        var stored: MqttConnectionSettings? = null
        val output = object : ByteArrayOutputStream() {
            override fun write(b: Int) {
                if (b == 0x59) throw IOException("fixture transport closed")
                super.write(b)
            }
        }
        val receiver = InitialMqttPairing({ if (stored != null) false else { stored = it; true } }, { settings })
        assertEquals(InitialMqttPairing.Result.SAVED_RECEIPT_LOST,
            receiver.exchange(settings.normalizedDeviceId, { true }, { true }, frame(), output))
        assertEquals(settings, stored)
        assertArrayEquals(byteArrayOf(0x41), output.toByteArray())
        val retry = InitialMqttPairing({ if (stored != null) false else { stored = it; true } },
            { settings.copy(password = "different") })
        val refusal = ByteArrayOutputStream()
        assertEquals(InitialMqttPairing.Result.ALREADY_CONFIGURED,
            retry.exchange(settings.normalizedDeviceId, { true }, { true }, frame(), refusal))
        assertEquals(settings, stored)
        assertArrayEquals(byteArrayOf(0x41, 0x4e), refusal.toByteArray())
    }

    @Test fun revocationWhileWaitingForStorageCannotReportSaved() {
        val output = ByteArrayOutputStream()
        var live = true
        val receiver = InitialMqttPairing({
            live = false
            throw java.util.concurrent.CancellationException()
        }, { settings })
        assertEquals(InitialMqttPairing.Result.REJECTED,
            receiver.exchange(settings.normalizedDeviceId, { true }, { live }, frame(), output))
        assertArrayEquals(byteArrayOf(0x41), output.toByteArray())
    }

    @Test fun unconfirmedStorageNeverSendsSavedReceipt() {
        val output = ByteArrayOutputStream()
        val receiver = InitialMqttPairing({ error("fixture readback failed") }, { settings })
        assertEquals(InitialMqttPairing.Result.SAVE_UNCONFIRMED,
            receiver.exchange(settings.normalizedDeviceId, { true }, { true }, frame(), output))
        assertArrayEquals(byteArrayOf(0x41, 0x55), output.toByteArray())
    }
}
