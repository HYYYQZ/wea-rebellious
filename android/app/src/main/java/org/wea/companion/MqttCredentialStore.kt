package org.wea.companion

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import org.json.JSONObject
import java.nio.charset.StandardCharsets.UTF_8
import java.security.KeyStore
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Stores MQTT settings encrypted with a non-exportable Android Keystore AES key. */
class MqttCredentialStore(context: Context) {
    private val preferences = context.applicationContext.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)

    fun save(settings: MqttConnectionSettings) = synchronized(writeLock) { saveLocked(settings) { true } }

    private fun saveLocked(settings: MqttConnectionSettings, isCurrent: () -> Boolean) {
        val cleartext = JSONObject()
            .put("version", 1)
            .put("port", settings.port)
            .put("deviceId", settings.normalizedDeviceId)
            .put("userName", settings.userName)
            .put("password", settings.password)
            .toString()
            .toByteArray(UTF_8)
        try {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.ENCRYPT_MODE, key())
            val ciphertext = cipher.doFinal(cleartext)
            if (!isCurrent()) throw java.util.concurrent.CancellationException()
            val saved = preferences.edit()
                .putString(KEY_IV, Base64.getEncoder().encodeToString(cipher.iv))
                .putString(KEY_CIPHERTEXT, Base64.getEncoder().encodeToString(ciphertext))
                .commit()
            check(saved) { "MQTT credential settings could not be saved." }
        } finally {
            cleartext.fill(0)
        }
    }

    // Distinguish "no pairing" from stale, partial or unreadable stored credentials.
    // No startup, notification change or automatic repair is permitted here.
    internal fun blocksInitialPairing(): Boolean = synchronized(writeLock) {
        preferences.contains(KEY_IV) || preferences.contains(KEY_CIPHERTEXT) || isEnabled()
    }

    internal fun saveInitialIfUnconfigured(
        settings: MqttConnectionSettings,
        isCurrent: () -> Boolean
    ): Boolean = synchronized(writeLock) {
        if (!isCurrent()) throw java.util.concurrent.CancellationException()
        if (blocksInitialPairing()) {
            return@synchronized false
        }
        saveLocked(settings, isCurrent)
        // A positive receipt requires the encrypted record to be readable.
        // On failure retain the markers and let recovery handle the uncertainty.
        check(read()?.sameIdentity(settings) == true) { "Initial configuration readback could not be verified." }
        true
    }

    fun read(): MqttConnectionSettings? {
        val encodedIv = preferences.getString(KEY_IV, null) ?: return null
        val encodedCiphertext = preferences.getString(KEY_CIPHERTEXT, null) ?: return null
        val cleartext = Cipher.getInstance(TRANSFORMATION).run {
            init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(GCM_TAG_BITS, Base64.getDecoder().decode(encodedIv)))
            doFinal(Base64.getDecoder().decode(encodedCiphertext))
        }
        try {
            val stored = JSONObject(String(cleartext, UTF_8))
            require(stored.optInt("version") == 1)
            return MqttConnectionSettings(
                port = stored.getInt("port"),
                deviceId = stored.getString("deviceId"),
                userName = stored.getString("userName"),
                password = stored.getString("password")
            )
        } finally {
            cleartext.fill(0)
        }
    }

    fun isEnabled(): Boolean = preferences.getBoolean(KEY_ENABLED, false)

    fun setEnabled(enabled: Boolean) = synchronized(writeLock) {
        check(preferences.edit().putBoolean(KEY_ENABLED, enabled).commit()) { "MQTT connection preference could not be saved." }
    }

    fun clear() = synchronized(writeLock) {
        check(preferences.edit().remove(KEY_IV).remove(KEY_CIPHERTEXT).putBoolean(KEY_ENABLED, false).commit()) {
            "MQTT credentials could not be cleared."
        }
        val keyStore = KeyStore.getInstance(ANDROID_KEY_STORE).apply { load(null) }
        if (keyStore.containsAlias(KEY_ALIAS)) keyStore.deleteEntry(KEY_ALIAS)
    }

    private fun key(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEY_STORE).apply { load(null) }
        (keyStore.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEY_STORE)
        generator.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setRandomizedEncryptionRequired(true)
                .build()
        )
        return generator.generateKey()
    }

    companion object {
        private val writeLock = Any()
        private const val PREFERENCES = "wea_mqtt_bus"
        private const val KEY_ALIAS = "wea.mqtt.bus.credentials.v1"
        private const val KEY_IV = "credentials.iv"
        private const val KEY_CIPHERTEXT = "credentials.ciphertext"
        private const val KEY_ENABLED = "bus.enabled"
        private const val ANDROID_KEY_STORE = "AndroidKeyStore"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val GCM_TAG_BITS = 128
    }
}
