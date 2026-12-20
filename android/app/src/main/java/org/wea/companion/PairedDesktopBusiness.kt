package org.wea.companion

import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.X509TrustManager
import java.util.concurrent.CompletableFuture

/** Reuse the SPKI fingerprint saved by enrollment; pin the business socket itself,
 * not a prior probe. Paho sends MQTT CONNECT only after this TLS check. */
internal class PairedDesktopBusinessTrust(
    expectedFingerprint: ByteArray
) : X509TrustManager {
    private val expected = expectedFingerprint.copyOf().also { require(it.size == 32) }

    fun socketFactory(): SSLSocketFactory = SSLContext.getInstance("TLS").also {
        it.init(null, arrayOf(this), null)
    }.socketFactory

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("Desktop broker is a server")
    }
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw CertificateException("No desktop broker certificate")
        leaf.checkValidity()
        val actual = MessageDigest.getInstance("SHA-256").digest(leaf.publicKey.encoded)
        if (!MessageDigest.isEqual(expected,actual))
            throw CertificateException("Desktop broker pairing does not match")
    }
}

/** No replacement on stop-request, only on confirmed completion of all old owners.
 * A failed drain keeps the lease closed to business but reserved for cleanup retry. */
internal class PairedDesktopBusinessLifetime(private val arbiter: DesktopSessionArbiter = DesktopSessionArbiter()) {
    fun reserve(authenticatedId: String) = arbiter.reserve(authenticatedId)
    fun ready(lease: DesktopSessionArbiter.Lease) = arbiter.activate(lease)
    fun isCurrent(lease: DesktopSessionArbiter.Lease) = arbiter.acceptsBusiness(lease)
    private val drainGate = Any()
    private val drains = HashSet<DesktopSessionArbiter.Lease>()
    fun drain(lease: DesktopSessionArbiter.Lease, closeAllOwners: () -> CompletableFuture<Unit>): CompletableFuture<Boolean> {
        synchronized(drainGate) {
            if (lease in drains || !arbiter.beginClose(lease)) return CompletableFuture.completedFuture(false)
            drains.add(lease)
        }
        val result = CompletableFuture<Boolean>()
        fun finish(failure: Throwable?) {
            val released = synchronized(drainGate) {
                drains.remove(lease)
                failure == null && arbiter.finishClose(lease)
            }
            if (failure == null) result.complete(released) else result.completeExceptionally(failure)
        }
        try {
            closeAllOwners().whenComplete { _, failure -> finish(failure) }
        } catch (failure: Exception) { finish(failure) }
        return result
    }
}
/** Probe sends only a TLS handshake. Use its completed leaf to select one local
 * pairing; the subsequent MQTT socket pins that exact record again. */
internal object PairedDesktopBrokerProbe {
    const val PORT = 21885
    data class Candidate(val fingerprint: ByteArray, val settings: MqttConnectionSettings)

    fun select(
        stored: Set<String>,
        lookup: (ByteArray) -> MqttConnectionSettings?,
        connect: (Set<String>) -> ByteArray = ::certificateFromLoopback
    ): Candidate? {
        val valid = stored.filterTo(mutableSetOf()) { it.matches(Regex("[0-9a-f]{64}")) }
        if (valid.isEmpty() || valid.size > 32) return null
        val fingerprint = try { connect(valid) } catch (_: java.io.IOException) { return null }
        if (fingerprint.size != 32 || hex(fingerprint) !in valid) return null
        val settings = lookup(fingerprint) ?: return null
        return if (settings.port == PORT) Candidate(fingerprint.copyOf(), settings) else null
    }

    private fun certificateFromLoopback(known: Set<String>): ByteArray {
        val verifier = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                throw CertificateException("Desktop broker is a server")
            }
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                val leaf = chain?.firstOrNull() ?: throw CertificateException("No desktop broker certificate")
                leaf.checkValidity()
                if (hex(fingerprint(leaf)) !in known) throw CertificateException("Desktop is not paired")
            }
        }
        val context = SSLContext.getInstance("TLS").apply { init(null, arrayOf(verifier), null) }
        val addr = java.net.InetAddress.getByAddress(byteArrayOf(127,0,0,1))
        java.net.Socket().use { raw ->
            raw.connect(java.net.InetSocketAddress(addr, PORT), 500)
            raw.soTimeout = 750
            (context.socketFactory.createSocket(raw, "127.0.0.1", PORT, true) as javax.net.ssl.SSLSocket).use { tls ->
                tls.enabledProtocols = arrayOf("TLSv1.2")
                tls.startHandshake()
                val cert = tls.session.peerCertificates.firstOrNull() as? X509Certificate
                    ?: throw javax.net.ssl.SSLPeerUnverifiedException("No authenticated leaf")
                return fingerprint(cert)
            }
        }
    }

    private fun fingerprint(cert: X509Certificate) = MessageDigest.getInstance("SHA-256").digest(cert.publicKey.encoded)
    private fun hex(bytes: ByteArray) = bytes.joinToString("") { "%02x".format(it.toInt() and 255) }
}