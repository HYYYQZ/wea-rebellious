package org.wea.companion

import android.content.ContentProvider
import android.content.ContentValues
import android.database.Cursor
import android.net.Uri
import android.os.Binder
import android.os.Bundle
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Signature
import java.security.spec.ECGenParameterSpec

/** Disposable test provider. No settings, credentials, or arbitrary payload signing. */
class PairingIdentityProbeProvider : ContentProvider() {
    // Android AID_SHELL. Root, system, and ordinary app callers are not accepted.
    private val shellUid = 2000
    override fun onCreate() = true

    override fun call(method: String, arg: String?, extras: Bundle?): Bundle {
        if (Binder.getCallingUid() != shellUid) throw SecurityException("ADB shell only")
        check(context?.packageName == "org.wea.companion.pairingprobe")
        if (method == "prepare") {
            require(extras == null || extras.isEmpty)
            require(arg != null && arg.length in 16..3090)
            val fields = arg.split(':', limit = 2)
            val port = fields.firstOrNull()?.toIntOrNull()
            require(port != null && port in 49152..65535 && fields.size == 2)
            require(fields[1].matches(Regex("[A-Za-z0-9+/=]{10,3072}")))
            val der = Base64.decode(fields[1], Base64.NO_WRAP)
            val stream = der.inputStream()
            val cert = java.security.cert.CertificateFactory.getInstance("X.509")
                .generateCertificate(stream) as java.security.cert.X509Certificate
            require(stream.available() == 0)
            cert.checkValidity()
            val store = MqttCredentialStore(checkNotNull(context))
            if (store.blocksInitialPairing()) return Bundle().apply {
                putBoolean("staged", false)
                putBoolean("alreadyConfigured", true)
            }
            return Bundle().apply {
                val staged = FirstConnectionStage.inbox.stage(
                    StagedPairingProbe(port, cert) { settings, current ->
                        val app = checkNotNull(context)
                        check(app.packageName == "org.wea.companion.pairingprobe")
                        MqttCredentialStore(app).saveInitialIfUnconfigured(settings, current)
                    }
                )
                putBoolean("staged", staged)
                putBoolean("foreground", staged && FirstConnectionStage.wakeIfForeground())
            }
        }
        require(method == "prove" && arg != null && arg.matches(Regex("[0-9a-f]{64}")) && (extras == null || extras.isEmpty))
        val nonce = arg.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        return run {
            val key = ProbeKeyStore.entry()
            val proof = Signature.getInstance("SHA256withECDSA").run {
                initSign(key.privateKey)
                update("WEA-TEST-ADB-IDENTITY-v1\u0000".toByteArray(Charsets.US_ASCII))
                update(nonce)
                sign()
            }
            Bundle().apply {
                putString("pub", Base64.encodeToString(key.certificate.publicKey.encoded, Base64.NO_WRAP))
                putString("proof", Base64.encodeToString(proof, Base64.NO_WRAP))
            }
        }
    }

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?,
        selectionArgs: Array<out String>?, sortOrder: String?): Cursor = unsupported()
    override fun getType(uri: Uri): String = unsupported()
    override fun insert(uri: Uri, values: ContentValues?): Uri = unsupported()
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = unsupported()
    override fun update(uri: Uri, values: ContentValues?, selection: String?,
        selectionArgs: Array<out String>?): Int = unsupported()
    private fun unsupported(): Nothing = throw UnsupportedOperationException("No data API")
}

internal object ProbeKeyStore {
    @Synchronized fun entry(): KeyStore.PrivateKeyEntry {
        val alias = "wea-isolated-identity-probe-tls-v2"
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!ks.containsAlias(alias)) {
            KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                initialize(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_NONE).build())
            }.generateKeyPair()
        }
        return ks.getEntry(alias, null) as KeyStore.PrivateKeyEntry
    }
}
