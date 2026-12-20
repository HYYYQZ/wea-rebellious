package org.wea.companion

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.os.PersistableBundle
import android.os.SystemClock
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.atomic.AtomicReference

/** Foreground return is opt-in at both ends; no system clipboard listener. */
internal object ReverseClipboardForeground {
    private const val ORIGIN = "org.wea.companion.extra.REMOTE_CLIPBOARD"
    private const val SENSITIVE = "android.content.extra.IS_SENSITIVE"

    fun incoming(text: String): ClipData = ClipData.newPlainText("WEA", text).apply {
        description.extras = PersistableBundle().apply { putBoolean(ORIGIN, true) }
    }

    internal fun allowedLabel(label: String?, remote: Boolean, sensitive: Boolean): Boolean =
        !label.isNullOrBlank() && label != "WEA" && !remote && !sensitive

    private fun plainText(clipboard: ClipboardManager): String? {
        val clip = clipboard.primaryClip ?: return null
        val info = clip.description
        // Our incoming MQTT writes are tagged. The bundled scrcpy input writes
        // ClipData.newPlainText(null, ...), so unlabelled data is ambiguous.
        if (!allowedLabel(info.label?.toString(), info.extras?.getBoolean(ORIGIN) == true,
                info.extras?.getBoolean(SENSITIVE) == true)) return null
        if (clip.itemCount != 1 || !info.hasMimeType(ClipDescription.MIMETYPE_TEXT_PLAIN)) return null
        val item = clip.getItemAt(0)
        return if (item.uri == null && item.intent == null) item.text?.toString() else null
    }

    private class Offer(val owner: String, val expires: Long, val submit: (() -> Boolean, String) -> CompletableFuture<Unit>,
                        val current: () -> Boolean)

    private val offer = AtomicReference<Offer?>()

    fun accept(owner: String, device: UUID, grant: UUID, current: () -> Boolean,
               publish: (String, org.eclipse.paho.mqttv5.common.MqttMessage, () -> Boolean) -> CompletableFuture<Unit>) {
        if (!current()) return
        val deadline = SystemClock.elapsedRealtime() + 45_000
        offer.set(Offer(owner, deadline, { foreground, text ->
            ReverseTextPreviewSender(device, grant, {
                foreground() && current() && SystemClock.elapsedRealtime() < deadline
            }, publish).submit(text, excludedOrigin = false)
        }, current))
    }

    // A status probe consults the grant only; it never reads the clipboard.
    fun remainingSeconds(): Long {
        val active = offer.get() ?: return 0
        if (!active.current()) return 0
        return ((active.expires - SystemClock.elapsedRealtime() + 999) / 1_000).coerceAtLeast(0)
    }

    fun revoke(owner: String) {
        val active = offer.get()
        if (active?.owner == owner) offer.compareAndSet(active, null)
    }

    fun send(clipboard: ClipboardManager, foreground: () -> Boolean): CompletableFuture<Unit>? {
        val active = offer.get() ?: return null
        if (!foreground() || !active.current() || SystemClock.elapsedRealtime() >= active.expires) return null
        // Consume before touching the clipboard, even if the data is excluded.
        if (!offer.compareAndSet(active, null) || !foreground() || !active.current()) return null
        val text = plainText(clipboard) ?: throw IllegalArgumentException("Clipboard is not eligible.")
        return active.submit(foreground, text)
    }
}
