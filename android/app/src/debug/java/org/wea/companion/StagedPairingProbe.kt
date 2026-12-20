package org.wea.companion

import java.net.Socket
import java.security.Principal
import java.security.cert.X509Certificate
import javax.net.ssl.X509ExtendedKeyManager

internal fun deviceProofKeyManager(): X509ExtendedKeyManager {
    val entry = ProbeKeyStore.entry()
    return object : X509ExtendedKeyManager() {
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
}

internal class StagedPairingProbe(
    private val port: Int,
    private val certificate: X509Certificate,
    private val storeSynthetic: (MqttConnectionSettings, () -> Boolean) -> Boolean
) : FirstConnectionAttempt {
    private var peer: PairingProbePeer? = null
    private var closed = false

    override fun authenticate(): FirstConnectionSample {
        val created = synchronized(this) {
            check(!closed && peer == null)
            PairingProbePeer(port, certificate, deviceProofKeyManager()) { settings, current ->
                synchronized(this) {
                    if (closed || !current()) throw java.util.concurrent.CancellationException()
                    storeSynthetic(settings, current)
                }
            }.also { peer = it }
        }
        created.awaitReady()
        return FirstConnectionSample(created::receiveMarker, this::close)
    }

    @Synchronized override fun close() {
        closed = true
        peer?.close()
        peer = null
    }
}