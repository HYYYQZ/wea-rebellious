package org.wea.companion

import android.content.ComponentName
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assume.assumeTrue
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.FileInputStream

/** Waits for a user to tap the separate fixed-notification source app during an isolated test. */
@RunWith(AndroidJUnit4::class)
class ExternalSyntheticNotificationTest {
    @Test
    fun externalSyntheticNotificationShowsToastAndReceivesAck() {
        val arguments = InstrumentationRegistry.getArguments()
        assumeTrue(
            "Opt-in manual-source instrumentation; skipped by default.",
            arguments.getString("weaRunExternalSyntheticNotification") == "true"
        )
        val deviceId = arguments.getString("weaMqttDeviceId").orEmpty()
        val userName = arguments.getString("weaMqttUserName").orEmpty()
        val password = arguments.getString("weaMqttPassword").orEmpty()
        val brokerPort = arguments.getString("weaMqttPort")?.toIntOrNull() ?: 0
        check(deviceId.isNotBlank() && userName.isNotBlank() && password.isNotBlank() && brokerPort in 1..65535) {
            "Run this synthetic device test through the Windows protected-credential launcher."
        }

        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val launchIntent = context.packageManager.getLaunchIntentForPackage(SyntheticNotificationGate.SOURCE_PACKAGE)
        assertNotNull("Install the isolated Debug synthetic notification source app first", launchIntent)

        val store = MqttCredentialStore(context)
        assertTrue("The Debug package's user session must remain enabled", store.isEnabled())
        assertNotNull("The Debug package must have its own protected pairing", store.read())
        val mainActivity = ComponentName(context, MainActivity::class.java).flattenToString()
        val launch = instrumentation.uiAutomation.executeShellCommand("am start -W -n $mainActivity")
        val launchOutput = FileInputStream(launch.fileDescriptor).bufferedReader().use { it.readText() }
        launch.close()
        assertTrue("MainActivity must launch before the user session starts: $launchOutput", launchOutput.contains("Status: ok"))
        instrumentation.runOnMainSync { MqttSessionService.start(context) }
        assertTrue("The paired user MQTT session must connect", awaitSharedSession(20_000) {
            it.connected && it.activeOwners == 1
        })

        val listenerComponent = ComponentName(context, SyntheticMqttNotificationListener::class.java).flattenToString()
        SyntheticMqttNotificationListener.resetTestEvidence()
        try {
            assertTrue("Grant notification access to the Debug listener in Android Settings", awaitNotificationListener(context, listenerComponent, 90_000))
            SyntheticMqttNotificationListener.awaitListenerConnected(15_000)
            SyntheticMqttNotificationListener.connectAuthenticated(brokerPort, deviceId, userName, password)
            assertTrue("Authenticated MQTT CONNECT completed", SyntheticMqttNotificationListener.isMqttConnected())
            assertTrue("Command and reply SUBACKs completed", SyntheticMqttNotificationListener.areSubscriptionsReady())
            assertTrue("Notification business enabled after SUBACK", SyntheticMqttNotificationListener.isBusinessEnabled())

            Log.i("WEA-MqttTest", "READY_FOR_FIXED_EXTERNAL_SYNTHETIC_NOTIFICATION")
            val captured = SyntheticMqttNotificationListener.awaitCaptured(120_000)
                ?: error("Tap the fixed notification button in WEA 合成通知来源")
            assertEquals(SyntheticNotificationGate.SOURCE_PACKAGE, captured.packageName)
            assertEquals(SyntheticNotificationGate.TEST_TITLE, captured.title)
            assertEquals(SyntheticNotificationGate.TEST_TEXT, captured.text)

            val result = SyntheticMqttNotificationListener.awaitPublishResult(30_000)
            assertTrue("WEA must acknowledge after Toast API submission", result?.acknowledged == true)
        } finally {
            SyntheticMqttNotificationListener.stopAuthenticatedBridge()
        }

        assertTrue("Stopping the notification module must preserve the user session", awaitSharedSession(5_000) {
            it.connected && it.activeOwners == 1 && it.activeModules.isEmpty()
        })
    }

    private fun awaitNotificationListener(context: android.content.Context, component: String, timeoutMillis: Long): Boolean {
        val deadline = SystemClock.uptimeMillis() + timeoutMillis
        while (SystemClock.uptimeMillis() < deadline) {
            val enabled = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners").orEmpty()
            if (enabled.split(':').contains(component) && SyntheticMqttNotificationListener.isListenerConnected()) return true
            SystemClock.sleep(100)
        }
        return false
    }

    private fun awaitSharedSession(timeoutMillis: Long, predicate: (MqttBusSnapshot) -> Boolean): Boolean {
        val deadline = SystemClock.uptimeMillis() + timeoutMillis
        while (SystemClock.uptimeMillis() < deadline) {
            if (predicate(MqttBusRuntime.snapshot())) return true
            SystemClock.sleep(100)
        }
        return predicate(MqttBusRuntime.snapshot())
    }
}
