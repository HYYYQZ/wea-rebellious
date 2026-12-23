package org.wea.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper

/** Owns the user-enabled shared MQTT session independently of notification access. */
class MqttSessionService : Service() {
    private val handler = Handler(Looper.getMainLooper())
    @Volatile private var requested = false
    private var acquiring = false
    private var ownerAcquired = false
    private var generation = 0L
    private var stateListener: AutoCloseable? = null
    private val probeWorker = java.util.concurrent.Executors.newSingleThreadExecutor()
    private val lifetime = PairedDesktopBusinessLifetime()
    private var currentLease: DesktopSessionArbiter.Lease? = null
    private var sessionSettings: MqttConnectionSettings? = null
    private var draining = false
    private var pendingStop: (() -> Unit)? = null
    private var notificationControl: MqttNotificationControlModule? = null
    private var phoneControls: PhoneControlModule? = null

    private class ClipboardReceiver(
        val owner: String,
        val text: MqttSyntheticClipboardModule,
        val png: MqttSyntheticPngModule
    )

    @Volatile private var clipboardReceiver: ClipboardReceiver? = null

    private fun startClipboardReceiver(settings: MqttConnectionSettings) {
        if (!requested || clipboardReceiver != null) return
        val context = applicationContext
        val owner = "paired-clipboard-" + java.util.UUID.randomUUID().toString()
        lateinit var receiver: ClipboardReceiver
        val text = MqttSyntheticClipboardModule(settings.normalizedDeviceId, { value ->
            if (requested && clipboardReceiver === receiver) {
                val clipboard = context.getSystemService(android.content.ClipboardManager::class.java)
                clipboard.setPrimaryClip(ReverseClipboardForeground.incoming(value))
            }
        }, syntheticOnly = false)
        val png = MqttSyntheticPngModule(settings.normalizedDeviceId, { bytes, current ->
            if (requested && clipboardReceiver === receiver && current()) {
                runCatching { MediaStorePngWriter(context).write(bytes) { requested && clipboardReceiver === receiver && current() } }
            }
        })
        receiver = ClipboardReceiver(owner, text, png)
        clipboardReceiver = receiver
        val modules = mutableListOf<MqttBusinessModule>(text, png)
        if (BuildConfig.WEA_REVERSE_CLIPBOARD_PREVIEW) {
            val device = java.util.UUID.fromString(settings.normalizedDeviceId)
            modules += ReverseTextGrantModule(device) { id, current ->
                fun live() = requested && clipboardReceiver === receiver && current()
                if (live()) ReverseClipboardForeground.accept(owner, device, id, ::live) { topic, message, allowed ->
                    MqttBusRuntime.connectionFor(settings).publishIf(owner, topic, message, allowed)
                }
            }
        }
        MqttBusRuntime.joinCurrent(settings, owner, modules).whenComplete { _, failure ->
            handler.post {
                if (!requested || clipboardReceiver !== receiver) return@post
                if (failure == null) { text.setEnabled(true); png.setEnabled(true) }
                else stopClipboardReceiver()
            }
        }
    }

    private fun stopClipboardReceiver() {
        val receiver = clipboardReceiver ?: return
        clipboardReceiver = null
        ReverseClipboardForeground.revoke(receiver.owner)
        receiver.text.setEnabled(false)
        receiver.png.setEnabled(false)
        sessionSettings?.let { MqttBusRuntime.releaseFor(it,receiver.owner) }
    }

    private val retry = Runnable { acquireIfNeeded() }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSession(startId)
            return START_NOT_STICKY
        }

        val store = MqttCredentialStore(this)
        if (!store.isEnabled() || runCatching { store.read() }.getOrNull() == null) {
            AndroidNotificationForwarder.onSessionStateChanged(this, null)
            stopSession(startId)
            return START_NOT_STICKY
        }

        requested = true
        promoteToForeground()
        handler.removeCallbacks(retry)
        if (ownerAcquired) sessionSettings?.let(::startClipboardReceiver)
        acquireIfNeeded()
        return START_STICKY
    }

    private fun acquireIfNeeded() {
        if (!requested || acquiring || ownerAcquired || draining || sessionSettings != null) return
        acquiring = true
        val ticket = ++generation
        val context = applicationContext
        probeWorker.execute {
            val legacy = runCatching { MqttCredentialStore(context).read() }.getOrNull()
            val paired = if (legacy == null) null else runCatching {
                val registry = DesktopPairingStore(context)
                PairedDesktopBrokerProbe.select(registry.fingerprints(), registry::read)
                    ?.takeIf { it.settings.normalizedDeviceId == legacy.normalizedDeviceId }
            }.getOrNull()
            handler.post {
                if (!requested || ticket != generation || draining) return@post
                if (legacy == null) {
                    acquiring = false
                    scheduleRetry()
                    return@post
                }
                val settings = paired?.settings ?: legacy
                val trust = paired?.let { PairedDesktopBusinessTrust(it.fingerprint) }
                val owner = paired?.let { java.util.Base64.getEncoder().encodeToString(it.fingerprint) } ?: "legacy"
                beginSession(ticket,owner,settings,trust)
            }
        }
    }

    private fun beginSession(ticket: Long, owner: String, settings: MqttConnectionSettings,
        trust: PairedDesktopBusinessTrust?) {
        val lease = lifetime.reserve(owner) ?: run { acquiring = false; scheduleRetry(); return }
        sessionSettings = settings
        currentLease = lease
        val control = MqttNotificationControlModule(applicationContext, settings, SESSION_OWNER)
        notificationControl = control
        val phone = PhoneControlModule(settings, SESSION_OWNER)
        phoneControls = phone
        MqttBusRuntime.acquirePrimary(settings, SESSION_OWNER,
            listOf(MqttAppCatalogModule(applicationContext, settings, SESSION_OWNER),control,phone),trust
        ).whenComplete { snapshot, failure ->
            handler.post {
                if (ticket != generation || currentLease !== lease) return@post
                acquiring = false
                if (!requested || failure != null || snapshot?.subscriptionsReady != true ||
                    !MqttBusRuntime.snapshot().connected || !lifetime.ready(lease)) {
                    drainSession()
                    return@post
                }
                ownerAcquired = true
                phone.activate()
                AndroidNotificationForwarder.onSessionStateChanged(this,settings)
                startClipboardReceiver(settings)
                handler.removeCallbacks(retry)
                stateListener = MqttBusRuntime.addStateListener { state ->
                    if (!state.connected) handler.post {
                        if (ticket == generation && currentLease === lease && !MqttBusRuntime.snapshot().connected)
                            drainSession()
                    }
                }
            }
        }
    }

    private fun scheduleRetry() {
        if (requested) {
            handler.removeCallbacks(retry)
            handler.postDelayed(retry, RETRY_DELAY_MS)
        }
    }

    private fun drainSession() {
        ++generation
        acquiring = false
        ownerAcquired = false
        stateListener?.close()
        stateListener = null
        stopClipboardReceiver()
        notificationControl?.invalidate()
        notificationControl = null
        phoneControls?.invalidate()
        phoneControls = null
        AndroidNotificationForwarder.onSessionStateChanged(this,null)
        val settings = sessionSettings
        val lease = currentLease
        if (settings == null || lease == null) {
            pendingStop?.also { pendingStop = null }?.invoke()
            scheduleRetry()
            return
        }
        if (draining) return
        draining = true
        lifetime.drain(lease) { MqttBusRuntime.retire(settings) }.whenComplete { released, failure ->
            handler.post {
                draining = false
                if (failure == null && released == true) {
                    sessionSettings = null
                    currentLease = null
                    pendingStop?.also { pendingStop = null }?.invoke()
                    scheduleRetry()
                } else handler.postDelayed({ if (currentLease === lease) drainSession() }, RETRY_DELAY_MS)
            }
        }
    }

    private fun stopSession(startId: Int) {
        requested = false
        handler.removeCallbacks(retry)
        pendingStop = {
            if (!requested) {
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelfResult(startId)
            }
        }
        drainSession()
    }
    private fun promoteToForeground() {
        val manager = getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            manager.createNotificationChannel(
                NotificationChannel(CHANNEL_ID, CHANNEL_NAME, NotificationManager.IMPORTANCE_LOW).apply {
                    description = CHANNEL_DESCRIPTION
                    setShowBadge(false)
                }
            )
        }

        val contentIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val notification = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_mqtt)
            .setContentTitle(CHANNEL_NAME)
            .setContentText("会话已启用；连接与业务状态可在伴侣中查看。")
            .setCategory(Notification.CATEGORY_SERVICE)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(contentIntent)
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    override fun onDestroy() {
        requested = false
        handler.removeCallbacks(retry)
        drainSession()
        probeWorker.shutdown()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }
    override fun onBind(intent: Intent?): IBinder? = null

    companion object {
        private const val SESSION_OWNER = "android-companion-session"
        private const val ACTION_START = "org.wea.companion.action.START_MQTT_SESSION"
        private const val ACTION_STOP = "org.wea.companion.action.STOP_MQTT_SESSION"
        private const val RETRY_DELAY_MS = 5_000L
        private const val CHANNEL_ID = "wea_mqtt_session"
        private const val CHANNEL_NAME = "WEA MQTT 公共总线"
        private const val CHANNEL_DESCRIPTION = "用户启用时保持与已配对 WEA 桌面之间的 MQTT 会话。"
        private const val NOTIFICATION_ID = 4810

        fun start(context: Context) {
            context.startForegroundService(Intent(context, MqttSessionService::class.java).setAction(ACTION_START))
        }

        fun stop(context: Context) {
            context.startService(Intent(context, MqttSessionService::class.java).setAction(ACTION_STOP))
        }
    }
}
