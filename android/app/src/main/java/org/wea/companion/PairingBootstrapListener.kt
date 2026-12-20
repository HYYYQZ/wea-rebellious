package org.wea.companion

import android.net.LocalServerSocket
import android.net.LocalSocket
import android.os.SystemClock
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.system.Os
import android.system.OsConstants
import java.io.Closeable
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit

/** A single foreground-only listener. No service, exported component or authentication beyond the local peer. */
internal class PairingBootstrapListener(
    private val blocked: () -> Boolean,
    private val timer: ScheduledExecutorService,
    private val socketName: String = PairingBootstrapWire.SOCKET,
    private val onOffer: (PairingBootstrapListener, PairingBootstrapWire.Offer) -> Unit
) : Closeable {
    private val expiresAt = SystemClock.elapsedRealtime() + 15_000L
    @Volatile private var closed = false
    private var listener: LocalServerSocket? = null
    private var peer: LocalSocket? = null

    fun listen() {
        var deadline: java.util.concurrent.Future<*>? = null
        try {
            if (!isCurrent()) return
            deadline = timer.schedule({ close() }, (expiresAt - SystemClock.elapsedRealtime()).coerceAtLeast(0), TimeUnit.MILLISECONDS)
            val local = synchronized(this) {
                if (closed || listener != null) return
                LocalServerSocket(socketName).also { listener = it }
            }
            repeat(4) {
                val candidate = local.accept()
                synchronized(this) {
                    if (closed) {
                        candidate.close()
                        return
                    }
                    peer = candidate
                }
                candidate.use {
                    // The OS reports this value. Never infer it from a frame or an Intent.
                    val uid = candidate.peerCredentials.uid
                    if (uid == PairingBootstrapWire.ADB_SHELL_UID) {
                        candidate.soTimeout = 2_000
                        PairingBootstrapWire.respond(uid, ::isCurrent, candidate.inputStream,
                            candidate.outputStream, { onOffer(this, it) }, PairingBootstrapIdentity::sign)
                        return
                    }
                }
                synchronized(this) { if (peer === candidate) peer = null }
            }
        } catch (_: Exception) {
            // Timeout, collision and unsupported ROM all stop bootstrap without affecting normal MQTT.
        } finally {
            deadline?.cancel(false)
            close()
        }
    }

    private fun isCurrent(): Boolean = !closed && SystemClock.elapsedRealtime() < expiresAt && !blocked()

    @Synchronized override fun close() {
        if (closed) return
        closed = true
        try { peer?.close() } catch (_: Exception) {}
        try { listener?.fileDescriptor?.let { Os.shutdown(it, OsConstants.SHUT_RDWR) } } catch (_: Exception) {}
        try { listener?.close() } catch (_: Exception) {}
        peer = null
        listener = null
    }
}

internal object PairingBootstrapIdentity {
    private const val ALIAS = "wea.first-setup.identity.v1"
    private const val STORE = "AndroidKeyStore"

    @Synchronized fun entry(): KeyStore.PrivateKeyEntry {
        val ks = KeyStore.getInstance(STORE).apply { load(null) }
        if (!ks.containsAlias(ALIAS)) {
            KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, STORE).apply {
                initialize(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_NONE).build())
            }.generateKeyPair()
        }
        return ks.getEntry(ALIAS, null) as KeyStore.PrivateKeyEntry
    }

    fun sign(transcript: ByteArray): PairingBootstrapWire.Proof {
        val key = entry()
        val signature = Signature.getInstance("SHA256withECDSA").run {
            initSign(key.privateKey)
            update(transcript)
            sign()
        }
        return PairingBootstrapWire.Proof(key.certificate.encoded, signature)
    }
}
