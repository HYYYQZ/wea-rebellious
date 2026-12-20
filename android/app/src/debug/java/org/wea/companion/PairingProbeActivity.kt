package org.wea.companion

import android.app.Activity
import android.os.Bundle
import android.os.SystemClock
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import java.io.Closeable
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyStore
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicReference
import javax.net.ssl.KeyManager
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManagerFactory

/** Non-exported, test-only phone UI. It cannot receive or save a real configuration. */
class PairingProbeActivity : Activity() {
    private val gate = ForegroundPairingApproval(SystemClock::elapsedRealtime)
    private val worker = Executors.newSingleThreadExecutor()
    private var peer: PairingProbePeer? = null
    private var prompt: Any? = null
    private lateinit var status: TextView
    private lateinit var approve: Button
    private lateinit var cancel: Button

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        status = TextView(this).apply { text = "WEA 测试：正在验证连接" }
        approve = Button(this).apply {
            text = "确认接收测试标记"
            isEnabled = false
            setOnClickListener { approveOnce() }
        }
        cancel = Button(this).apply {
            text = "取消"
            setOnClickListener { abort("WEA 测试：已取消") }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(status)
            addView(approve)
            addView(cancel)
        })
    }

    override fun onResume() {
        super.onResume()
        gate.resume()
        val attempt = pending.getAndSet(null)
        if (attempt == null) {
            abort("WEA 测试：没有待验证的请求")
            return
        }
        peer = attempt
        worker.execute {
            try {
                attempt.awaitReady()
                runOnUiThread {
                    if (peer === attempt) {
                        prompt = gate.begin()
                        approve.isEnabled = prompt != null
                        status.text = "WEA 测试：已验证连接，等待确认"
                    }
                }
            } catch (failure: Exception) {
                android.util.Log.d("WEAPairingProbe", "client: " + generateSequence<Throwable>(failure) { it.cause }.take(4).joinToString(" / ") { it.javaClass.simpleName + ": " + it.message })
                runOnUiThread { if (peer === attempt) abort("WEA 测试：连接验证失败") }
            }
        }
    }

    private fun approveOnce() {
        val attempt = peer ?: return
        val token = prompt ?: return
        prompt = null
        approve.isEnabled = false
        val approved = gate.approve(token)
        if (approved == null) {
            abort("WEA 测试：确认已失效")
            return
        }
        status.text = "WEA 测试：正在接收标记"
        worker.execute {
            val matched = try { attempt.receiveMarker(approved) } catch (_: Exception) { false }
            runOnUiThread {
                if (peer === attempt) abort(if (matched) "WEA 测试：收到一次标记" else "WEA 测试：未收到标记")
            }
        }
    }

    private fun abort(message: String) {
        prompt?.let(gate::cancel)
        prompt = null
        approve.isEnabled = false
        val closing = peer
        peer = null
        closing?.close()
        status.text = message
    }

    override fun onPause() {
        gate.pause()
        abort("WEA 测试：已离开前台，确认失效")
        super.onPause()
    }

    override fun onDestroy() {
        worker.shutdownNow()
        super.onDestroy()
    }

    companion object {
        private val pending = AtomicReference<PairingProbePeer?>()
        // Only same-process Android test instrumentation can supply this; no extras,
        // exported components, background service or production credential path.
        internal fun offerForInstrumentation(peer: PairingProbePeer) {
            pending.getAndSet(peer)?.close()
        }
    }
}

internal class PairingProbePeer(
    private val port: Int,
    private val hostCertificate: X509Certificate,
    private val fixtureKey: KeyManager,
    private val saveSynthetic: ((MqttConnectionSettings, () -> Boolean) -> Boolean)? = null
) : Closeable {
    private val raw = Socket()
    private var tls: SSLSocket? = null
    private var configProbe = false
    private var openedAt = 0L
    private val closed = java.util.concurrent.atomic.AtomicBoolean()

    @Throws(IOException::class)
    fun awaitReady() {
        val trust = KeyStore.getInstance(KeyStore.getDefaultType()).apply {
            load(null, null)
            setCertificateEntry("test-host", hostCertificate)
        }
        val tm = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm()).apply { init(trust) }
        val ctx = SSLContext.getInstance("TLS").apply { init(arrayOf(fixtureKey), tm.trustManagers, null) }
        raw.connect(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port), 4_000)
        val socket = ctx.socketFactory.createSocket(raw, "wea-fixture.invalid", port, true) as SSLSocket
        tls = socket
        socket.soTimeout = 8_000
        socket.enabledProtocols = arrayOf("TLSv1.2")
        socket.startHandshake()
        // The independently provisioned exact test certificate is the endpoint
        // identity. Do not rely on a DNS identity for the localhost fixture.
        val presented = socket.session.peerCertificates.firstOrNull() ?: throw IOException("No peer certificate")
        if (!MessageDigest.isEqual(presented.encoded, hostCertificate.encoded)) throw IOException("Unexpected test peer")
        openedAt = SystemClock.elapsedRealtime()
        when (socket.inputStream.read()) {
            0x52 -> Unit // Existing marker-only instrumentation.
            0x53 -> {
                check(saveSynthetic != null)
                configProbe = true
            }
            else -> throw IOException("Missing fixture readiness")
        }
    }

    fun receiveMarker(approvalCurrent: () -> Boolean): Boolean {
        if (!approvalCurrent()) return false
        val socket = tls ?: return false
        if (configProbe) {
            val transferCurrent = {
                !closed.get() && approvalCurrent() && SystemClock.elapsedRealtime() - openedAt in 0L until 20_000L
            }
            return PairingConfigProbe.exchange(socket.inputStream, socket.outputStream, transferCurrent,
                { settings -> checkNotNull(saveSynthetic)(settings, transferCurrent) })
        }
        socket.outputStream.write(0x41)
        socket.outputStream.flush()
        return socket.inputStream.read() == 0x57 && socket.inputStream.read() == -1 && approvalCurrent()
    }

    override fun close() {
        closed.set(true)
        try { raw.close() } catch (_: IOException) {}
    }
}
