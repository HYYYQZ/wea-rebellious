package org.wea.companion

import android.app.NotificationManager
import android.os.Build
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification

/** Reports Android's system listener binding; it does not own the shared MQTT session. */
class WeaListener : NotificationListenerService() {
    companion object {
        private val binding = ListenerBindingState()

        fun isSystemBound(): Boolean = binding.isBound()
        internal fun observeBinding(listener: () -> Unit): AutoCloseable = binding.observe(listener)
    }

    override fun onListenerConnected() {
        super.onListenerConnected()
        AndroidNotificationForwarder.onListenerStateChanged(this, true)
        binding.update(true)
    }

    override fun onListenerDisconnected() {
        AndroidNotificationForwarder.onListenerStateChanged(this, false)
        binding.update(false)
        super.onListenerDisconnected()
    }

    override fun onDestroy() {
        AndroidNotificationForwarder.onListenerStateChanged(this, false)
        binding.update(false)
        super.onDestroy()
    }

    override fun onNotificationPosted(sbn: StatusBarNotification?, rankingMap: RankingMap?) {
        val ranking = Ranking()
        if (sbn == null || rankingMap?.getRanking(sbn.key, ranking) != true) {
            AndroidNotificationForwarder.forward(this, sbn)
            return
        }
        val listSuppressed = Build.VERSION.SDK_INT >= 28 && !ranking.matchesInterruptionFilter() &&
            (ranking.suppressedVisualEffects and NotificationManager.Policy.SUPPRESSED_EFFECT_NOTIFICATION_LIST) != 0
        val hidden = ranking.importance == NotificationManager.IMPORTANCE_NONE ||
            (Build.VERSION.SDK_INT >= 28 && ranking.isSuspended) || listSuppressed
        val conversation = Build.VERSION.SDK_INT >= 30 && ranking.isConversation
        AndroidNotificationForwarder.forward(this, sbn, hidden, conversation)
    }
}
