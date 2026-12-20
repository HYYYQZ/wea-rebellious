package org.wea.companion

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class MqttConfigStorageInstrumentationTest {
    @Test
    fun parsesLoopbackPairingAndEncryptsCredentialsInAndroidKeystore() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val store = MqttCredentialStore(context)
        val password = "synthetic-keystore-test-secret"
        val encoded = """
            {"version":1,"brokerHost":"127.0.0.1","brokerPort":21883,
             "deviceId":"6df1e097-2dac-4ddd-9e53-fbcee9011a41",
             "username":"wea-device-mi10","password":"$password"}
        """.trimIndent()

        try {
            val parsed = MqttPairingConfigCodec.parse(encoded)
            assertEquals(21883, parsed.port)
            assertEquals("6df1e097-2dac-4ddd-9e53-fbcee9011a41", parsed.normalizedDeviceId)

            store.save(parsed)
            store.setEnabled(true)
            val restored = store.read()
            assertEquals(parsed, restored)
            assertTrue(store.isEnabled())
            assertFalse(restored.toString().contains(password))
        } finally {
            store.clear()
        }

        assertNull(store.read())
        assertFalse(store.isEnabled())
    }

    @Test
    fun rejectsNonLoopbackPairingHost() {
        val remoteBroker = """
            {"version":1,"brokerHost":"192.0.2.10","brokerPort":21883,
             "deviceId":"6df1e097-2dac-4ddd-9e53-fbcee9011a41",
             "username":"wea-device-mi10","password":"synthetic-secret"}
        """.trimIndent()

        assertThrows(IllegalArgumentException::class.java) {
            MqttPairingConfigCodec.parse(remoteBroker)
        }
    }
}
