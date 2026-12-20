package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Test

class MqttConnectionSettingsTest {
    @Test
    fun normalizesDeviceIdentityAndRedactsCredential() {
        val settings = MqttConnectionSettings(
            port = 21883,
            deviceId = "6DF1E097-2DAC-4DDD-9E53-FBCEE9011A41",
            userName = "wea-device-mi10",
            password = "synthetic-secret-for-test"
        )

        assertEquals("6df1e097-2dac-4ddd-9e53-fbcee9011a41", settings.normalizedDeviceId)
        assertFalse(settings.toString().contains("synthetic-secret-for-test"))
    }

    @Test
    fun rejectsInvalidPortAndCredentials() {
        assertThrows(IllegalArgumentException::class.java) {
            MqttConnectionSettings(0, "6df1e097-2dac-4ddd-9e53-fbcee9011a41", "device", "secret")
        }
        assertThrows(IllegalArgumentException::class.java) {
            MqttConnectionSettings(21883, "6df1e097-2dac-4ddd-9e53-fbcee9011a41", "", "secret")
        }
        assertThrows(IllegalArgumentException::class.java) {
            MqttConnectionSettings(21883, "6df1e097-2dac-4ddd-9e53-fbcee9011a41", "device", "")
        }
    }
}
