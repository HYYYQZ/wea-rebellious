package org.wea.companion

import java.io.Closeable
import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyStore
import java.security.MessageDigest
import java.security.Principal
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509TrustManager

/** One TLS connection through the temporary ADB reverse, owned by the foreground activity. */
internal class ForegroundPairingConnection(
    private val offer: PairingBootstrapWire.Offer,
    private val now: () -> Long
) : Closeable {
    private val deadline = now() + 45_000L
    private val raw = Socket()
    private var channel: SSLSocket? = null
    private var logicalId: String? = null
    private var authenticatedDesktopKey: ByteArray? = null
    private val used = java.util.concurrent.atomic.AtomicBoolean()

    fun isCurrent(): Boolean = !raw.isClosed && now() < deadline

    fun authenticate(addingDesktop: Boolean = false) {
        check(isCurrent())
        val context = SSLContext.getInstance("TLS").apply {
            init(arrayOf(pairingClientKey(PairingBootstrapIdentity.entry())), arrayOf(pinnedPairingHost(offer.hostPin)), null)
        }
        val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
        raw.connect(InetSocketAddress(loopback, offer.port), 3_000)
        raw.soTimeout = 4_000
        val tls = (context.socketFactory.createSocket(raw, "127.0.0.1", offer.port, true) as SSLSocket)
        channel = tls
        tls.enabledProtocols = arrayOf("TLSv1.2")
        tls.startHandshake()
        check(tls.session.localCertificates?.isNotEmpty() == true)
        val peer = tls.session.peerCertificates.firstOrNull() as? X509Certificate
            ?: throw CertificateException("Missing authenticated desktop key")
        authenticatedDesktopKey = MessageDigest.getInstance("SHA-256").digest(peer.publicKey.encoded)
        if (addingDesktop) {
            require(tls.inputStream.read() == 0x45)
        } else logicalId = PairingTlsOffer.readLogicalId(tls.inputStream)
        check(isCurrent())
    }

    fun deliver(approved: () -> Boolean, legacyId: String? = null, save: (MqttConnectionSettings, () -> Boolean) -> Boolean): InitialMqttPairing.Result {
        if (!isCurrent() || !approved() || !used.compareAndSet(false, true)) return InitialMqttPairing.Result.REJECTED
        val tls = checkNotNull(channel)
        val current = { isCurrent() && approved() }
        check((logicalId == null) == (legacyId != null))
        return PairingTlsOffer.deliver(legacyId ?: checkNotNull(logicalId), current,
            tls.inputStream, tls.outputStream, save, discloseLogicalId = legacyId != null)
    }

    /** Pass only to explicit enrollment after deliver's foreground consent, never to the v1 store. */
    fun authenticatedDesktopKey(): ByteArray {
        check(isCurrent())
        return checkNotNull(authenticatedDesktopKey).copyOf()
    }

    override fun close() { raw.close() }
}

internal object PairingTlsOffer {
    fun readLogicalId(input: InputStream): String {
        val frame = DataInputStream(input)
        require(frame.readUnsignedByte() == 0x53)
        val bytes = ByteArray(36)
        frame.readFully(bytes)
        val id = bytes.toString(Charsets.US_ASCII)
        require(UUID.fromString(id).toString() == id && id != "00000000-0000-0000-0000-000000000000")
        return id
    }

    fun deliver(
        logicalId: String, current: () -> Boolean, input: InputStream, output: OutputStream,
        save: (MqttConnectionSettings, () -> Boolean) -> Boolean,
        discloseLogicalId: Boolean = false, decode: (String) -> MqttConnectionSettings = MqttPairingConfigCodec::parseInitial
    ): InitialMqttPairing.Result =
        InitialMqttPairing({ save(it, current) }, decode).exchange(logicalId, current, current, input, output, discloseLogicalId)
}

internal fun pinnedPairingHost(pin: ByteArray): X509TrustManager {
    require(pin.size == 32)
    val expected = pin.copyOf()
    return object : X509TrustManager {
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            throw CertificateException("Client trust is not used")
        }
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing pairing host certificate")
            val actual = MessageDigest.getInstance("SHA-256").digest(leaf.encoded)
            if (!MessageDigest.isEqual(actual, expected)) throw CertificateException("Pairing host mismatch")
            leaf.checkValidity()
        }
    }
}

internal fun pairingClientKey(entry: KeyStore.PrivateKeyEntry): X509ExtendedKeyManager =
    object : X509ExtendedKeyManager() {
        override fun getClientAliases(type: String?, issuers: Array<out Principal>?) =
            if (type == "EC") arrayOf("phone") else null
        override fun chooseClientAlias(types: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?) =
            if (types?.contains("EC") == true) "phone" else null
        override fun getServerAliases(type: String?, issuers: Array<out Principal>?): Array<String>? = null
        override fun chooseServerAlias(type: String?, issuers: Array<out Principal>?, socket: Socket?): String? = null
        override fun getCertificateChain(alias: String?) =
            if (alias == "phone") arrayOf(entry.certificate as X509Certificate) else null
        override fun getPrivateKey(alias: String?) = if (alias == "phone") entry.privateKey else null
    }
