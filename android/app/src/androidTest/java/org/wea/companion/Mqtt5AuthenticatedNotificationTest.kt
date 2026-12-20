package org.wea.companion

import android.Manifest
import android.app.Instrumentation
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.SystemClock
import android.util.Log
import android.provider.Settings
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.util.concurrent.TimeUnit
import java.io.FileInputStream

/** Exercises the debug APK's system-bound listener and authenticated MQTT lifecycle with fixed synthetic data. */
@RunWith(AndroidJUnit4::class)
class Mqtt5AuthenticatedNotificationTest {
    @Test
    fun singleSyntheticNotificationShowsToastAndReceivesAck() {
        val arguments = InstrumentationRegistry.getArguments()
        val deviceId = arguments.getString("weaMqttDeviceId").orEmpty()
        val userName = arguments.getString("weaMqttUserName").orEmpty()
        val password = arguments.getString("weaMqttPassword").orEmpty()
        val brokerPort = arguments.getString("weaMqttPort")?.toIntOrNull() ?: 0
        check(deviceId.isNotBlank() && userName.isNotBlank() && password.isNotBlank() && brokerPort in 1..65535) {
            "Run this synthetic device test through the Windows protected-credential launcher."
        }

        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val store = MqttCredentialStore(context)
        assertTrue("The shared user session must remain enabled", store.isEnabled())
        assertNotNull("The shared user session must retain its protected pairing", store.read())
        val mainActivity = ComponentName(context, MainActivity::class.java).flattenToString()
        val launch = instrumentation.uiAutomation.executeShellCommand(
            "am start -W -n $mainActivity"
        )
        val launchOutput = FileInputStream(launch.fileDescriptor).bufferedReader().use { it.readText() }
        launch.close()
        assertTrue("MainActivity must launch before the user session starts: $launchOutput", launchOutput.contains("Status: ok"))
        instrumentation.runOnMainSync { MqttSessionService.start(context) }
        val userSessionConnected = awaitSharedSession(20_000) {
            it.connected && it.activeOwners == 1
        }
        val initialSnapshot = MqttBusRuntime.snapshot()
        assertTrue(
            "The user-owned session must connect before a business owner attaches; snapshot=$initialSnapshot, pid=${android.os.Process.myPid()}, target=${context.packageName}",
            userSessionConnected
        )

        val ownListener = ComponentName(context, SyntheticMqttNotificationListener::class.java).flattenToString()
        val manager = context.getSystemService(NotificationManager::class.java)
        try {
            awaitTestPermissions(context, ownListener)
            SyntheticMqttNotificationListener.resetTestEvidence()
            assertTrue("The system has connected the debug notification listener", SyntheticMqttNotificationListener.awaitListenerConnected(15_000))
            SyntheticMqttNotificationListener.connectAuthenticated(brokerPort, deviceId, userName, password)
            assertTrue("Authenticated MQTT CONNECT completed", SyntheticMqttNotificationListener.isMqttConnected())
            assertTrue("The Android command and reply SUBACKs completed", SyntheticMqttNotificationListener.areSubscriptionsReady())
            assertTrue("Notification business is enabled only after SUBACK", SyntheticMqttNotificationListener.isBusinessEnabled())
            assertEquals("The notification module shares the existing user connection", 2, MqttBusRuntime.snapshot().activeOwners)

            if (Build.VERSION.SDK_INT >= 26) {
                manager.createNotificationChannel(
                    NotificationChannel(
                        SyntheticMqttNotificationListener.TEST_CHANNEL,
                        "WEA synthetic test",
                        NotificationManager.IMPORTANCE_DEFAULT
                    )
                )
            }
            postSyntheticNotification(instrumentation, context, manager)
            assertSyntheticNotificationAcknowledged(context.packageName)
        } finally {
            manager.cancel(SyntheticMqttNotificationListener.TEST_ID)
            SyntheticMqttNotificationListener.stopAuthenticatedBridge()
        }
        assertTrue("Releasing the notification module must preserve the user session owner", awaitSharedSession(5_000) {
            it.connected && it.activeOwners == 1 && it.activeModules.isEmpty()
        })

    }

    @Test
    fun systemNotificationPublishesThroughServiceAndRecoversAfterBrokerRestart() {
        val arguments = InstrumentationRegistry.getArguments()
        val deviceId = arguments.getString("weaMqttDeviceId").orEmpty()
        val userName = arguments.getString("weaMqttUserName").orEmpty()
        val password = arguments.getString("weaMqttPassword").orEmpty()
        val brokerPort = arguments.getString("weaMqttPort")?.toIntOrNull() ?: 0
        check(deviceId.isNotBlank() && userName.isNotBlank() && password.isNotBlank() && brokerPort in 1..65535) {
            "Run this synthetic device test through the Windows protected-credential launcher."
        }

        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val ownListener = ComponentName(context, SyntheticMqttNotificationListener::class.java).flattenToString()
        Log.i("WEA-MqttTest", "WAITING_FOR_TEST_PERMISSIONS")
        awaitTestPermissions(context, ownListener)
        Log.i("WEA-MqttTest", "TEST_PERMISSIONS_READY")

        SyntheticMqttNotificationListener.resetTestEvidence()
        assertTrue("The system has connected the notification service", SyntheticMqttNotificationListener.awaitListenerConnected(15_000))
        SyntheticMqttNotificationListener.connectAuthenticated(brokerPort, deviceId, userName, password)
        assertTrue("Authenticated MQTT CONNECT completed in the system-bound service", SyntheticMqttNotificationListener.isMqttConnected())
        assertTrue("Android command and reply SUBACKs completed", SyntheticMqttNotificationListener.areSubscriptionsReady())
        assertTrue("Notification business is enabled after MQTT subscriptions are ready", SyntheticMqttNotificationListener.isBusinessEnabled())

        backgroundAndScreenOffWindow()
        Log.i("WEA-MqttTest", "SCREEN_OFF_BACKGROUND_WINDOW_COMPLETE")
        assertTrue("The system-bound service remains connected after Home and screen-off", SyntheticMqttNotificationListener.isListenerConnected())
        assertTrue("MQTT remains connected after Home and screen-off", SyntheticMqttNotificationListener.isMqttConnected())
        assertTrue("MQTT subscriptions remain ready after Home and screen-off", SyntheticMqttNotificationListener.areSubscriptionsReady())

        val manager = context.getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= 26) {
            manager.createNotificationChannel(
                NotificationChannel(
                    SyntheticMqttNotificationListener.TEST_CHANNEL,
                    "WEA synthetic test",
                    NotificationManager.IMPORTANCE_DEFAULT
                )
            )
        }

        try {
            postSyntheticNotification(instrumentation, context, manager)
            assertSyntheticNotificationAcknowledged(context.packageName)
            manager.cancel(SyntheticMqttNotificationListener.TEST_ID)

            SyntheticMqttNotificationListener.expectBrokerReconnect()
            Log.i("WEA-MqttTest", "BROKER_RESTART_WINDOW_OPEN")
            // The authenticated WEA.exe Broker is restarted in its UI while this service remains system-bound.
            assertEquals(true, SyntheticMqttNotificationListener.nextReconnectSubscriptions(90, TimeUnit.SECONDS))
            assertTrue("Paho reconnected and restored exact subscriptions", SyntheticMqttNotificationListener.isMqttConnected())
            assertTrue("Subscriptions are ready after reconnect", SyntheticMqttNotificationListener.areSubscriptionsReady())

            postSyntheticNotification(instrumentation, context, manager)
            assertSyntheticNotificationAcknowledged(context.packageName)

            val listenerComponent = ComponentName(context, SyntheticMqttNotificationListener::class.java).flattenToString()
            val revoke = instrumentation.uiAutomation.executeShellCommand("cmd notification disallow_listener $listenerComponent")
            FileInputStream(revoke.fileDescriptor).bufferedReader().use { it.readText() }
            revoke.close()
            assertTrue("Revoking notification access removes the exact listener and completes unbinding", awaitListenerRevoked(context, listenerComponent, 15_000))
            assertFalse("Revocation stops notification business", SyntheticMqttNotificationListener.isBusinessEnabled())
            assertFalse("Revocation closes the MQTT session", SyntheticMqttNotificationListener.isMqttConnected())
        } finally {
            manager.cancel(SyntheticMqttNotificationListener.TEST_ID)
            SyntheticMqttNotificationListener.stopAuthenticatedBridge()
        }

        assertFalse("Stopping the notification business closes its MQTT session", SyntheticMqttNotificationListener.isMqttConnected())
    }

    private fun postSyntheticNotification(instrumentation: Instrumentation, context: Context, manager: NotificationManager) {
        val builder = if (Build.VERSION.SDK_INT >= 26) {
            Notification.Builder(context, SyntheticMqttNotificationListener.TEST_CHANNEL)
        } else {
            @Suppress("DEPRECATION") Notification.Builder(context)
        }
        instrumentation.runOnMainSync {
            manager.notify(
                SyntheticMqttNotificationListener.TEST_ID,
                builder.setSmallIcon(android.R.drawable.ic_dialog_info)
                    .setContentTitle(SyntheticMqttNotificationListener.TEST_TITLE)
                    .setContentText(SyntheticMqttNotificationListener.TEST_TEXT)
                    .build()
            )
        }
    }

    private fun backgroundAndScreenOffWindow() {
        Log.i("WEA-MqttTest", "SCREEN_OFF_BACKGROUND_WINDOW_OPEN")
        // The host toggles HOME/screen off/on through the already-authorized USB ADB session.
        SystemClock.sleep(12_000)
    }

    private fun awaitTestPermissions(context: Context, listenerComponent: String) {
        val deadline = SystemClock.uptimeMillis() + 90_000
        while (SystemClock.uptimeMillis() < deadline) {
            val postPermissionGranted = Build.VERSION.SDK_INT < 33 ||
                context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
            val enabledListeners = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners").orEmpty()
            if (postPermissionGranted && enabledListeners.split(':').contains(listenerComponent)) return
            SystemClock.sleep(100)
        }
        if (Build.VERSION.SDK_INT >= 33) {
            assertEquals(PackageManager.PERMISSION_GRANTED, context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS))
        }
        val enabledListeners = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners").orEmpty()
        assertTrue("The exact debug MQTT notification listener must be enabled", enabledListeners.split(':').contains(listenerComponent))
    }

    private fun awaitListenerRevoked(context: Context, listenerComponent: String, timeoutMillis: Long): Boolean {
        val deadline = SystemClock.uptimeMillis() + timeoutMillis
        while (SystemClock.uptimeMillis() < deadline) {
            val enabledListeners = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners").orEmpty()
            if (!enabledListeners.split(':').contains(listenerComponent) && !SyntheticMqttNotificationListener.isListenerConnected()) return true
            SystemClock.sleep(100)
        }
        return false
    }

    private fun assertSyntheticNotificationAcknowledged(expectedPackage: String) {
        val captured = SyntheticMqttNotificationListener.awaitCaptured(20_000)
        assertNotNull("The service captured its own exact fixed notification", captured)
        assertEquals(expectedPackage, captured!!.packageName)
        assertEquals(SyntheticMqttNotificationListener.TEST_TITLE, captured.title)
        assertEquals(SyntheticMqttNotificationListener.TEST_TEXT, captured.text)

        val result = SyntheticMqttNotificationListener.awaitPublishResult(30_000)
        assertNotNull("The service published the captured notification and received WEA's ACK", result)
        assertTrue("WEA ACK after Toast API submission; error type=${result?.errorType}", result!!.acknowledged)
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
