package org.wea.companion

import android.app.ActivityManager
import android.content.ComponentName
import android.content.Intent
import android.provider.Settings
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class MqttSessionServiceInstrumentationTest {
    @Test
    fun sharedSessionServiceStartsWithoutNotificationListenerAuthorization() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val store = MqttCredentialStore(context)
        assertTrue("the isolated debug app must not retain MQTT credentials", store.read() == null)

        val listenerComponent = ComponentName(context, WeaListener::class.java).flattenToString()
        val enabledListeners = Settings.Secure.getString(
            context.contentResolver,
            "enabled_notification_listeners"
        ).orEmpty().split(':').filter(String::isNotBlank)
        assertFalse("this test requires no WEA notification-listener authorization", listenerComponent in enabledListeners)
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val activity = instrumentation.startActivitySync(
            Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        )

        try {
            // Port 1 is deliberately unused; this checks service ownership and retryable
            // startup without contacting the WEA Broker or publishing any MQTT data.
            store.save(
                MqttConnectionSettings(
                    port = 1,
                    deviceId = UUID.fromString("9e620066-fdf8-4f37-b740-4fcfd3c51637").toString(),
                    userName = "synthetic-service-lifecycle-test",
                    password = "synthetic-only"
                )
            )
            store.setEnabled(true)
            MqttSessionService.start(context)

            assertTrue("the MQTT session service should start without notification access", waitUntil(5_000) {
                isServiceRunning(context)
            })
            assertTrue("the user-enabled MQTT session should be a foreground service", waitUntil(5_000) {
                isServiceForeground(context)
            })
        } finally {
            store.setEnabled(false)
            MqttSessionService.stop(context)
            try {
                assertTrue("the MQTT session service should stop when the user disables the bus", waitUntil(5_000) {
                    !isServiceRunning(context)
                })
            } finally {
                store.clear()
                instrumentation.runOnMainSync { activity.finish() }
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun isServiceRunning(context: android.content.Context): Boolean {
        val manager = context.getSystemService(ActivityManager::class.java)
        return manager.getRunningServices(64).any { it.service.className == MqttSessionService::class.java.name }
    }

    @Suppress("DEPRECATION")
    private fun isServiceForeground(context: android.content.Context): Boolean {
        val manager = context.getSystemService(ActivityManager::class.java)
        return manager.getRunningServices(64).any {
            it.service.className == MqttSessionService::class.java.name && it.foreground
        }
    }

    private fun waitUntil(timeoutMs: Long, predicate: () -> Boolean): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (predicate()) return true
            Thread.sleep(100)
        }
        return predicate()
    }
}
