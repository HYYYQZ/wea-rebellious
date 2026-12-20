package org.wea.companion

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Separate from v1. Adding a peer cannot change the inherited pairing or active session. */
internal class DesktopPairingStore(context: Context) {
    private val directory = File(context.applicationContext.noBackupFilesDir,"desktop-pairings-v2")
    private fun path(id: String) = File(directory,"$id.bin")
    private val records = DesktopEnrollment(
        exists = { id -> path(id).let { it.exists() || File(it.path + ".bak").exists() } },
        write = ::writeLocked
    )
    fun add(fingerprint: ByteArray, settings: MqttConnectionSettings, replaceExisting: Boolean = false, approved: () -> Boolean): Boolean =
        synchronized(lock) {
            val id = fingerprintId(fingerprint)
            records.add(id, settings, { key, candidate ->
                readLocked(key, path(key)).sameIdentity(candidate)
            }, replaceExisting = replaceExisting, current = approved)
        }
    fun contains(fingerprint: ByteArray): Boolean = synchronized(lock) {
        val f = path(fingerprintId(fingerprint))
        f.exists() || File(f.path + ".bak").exists()
    }

    fun fingerprints(): Set<String> = synchronized(lock) {
        directory.list().orEmpty().mapNotNull { filename ->
            val id = filename.removeSuffix(".bak").removeSuffix(".bin")
            if (filename != id && id.matches(Regex("[0-9a-f]{64}"))) id else null
        }.toSet()
    }
    fun read(fingerprint: ByteArray): MqttConnectionSettings? = synchronized(lock) {
        val id = fingerprintId(fingerprint)
        val f = path(id)
        if (!f.exists() && !File(f.path + ".bak").exists()) null else readLocked(id, f)
    }
    private fun writeLocked(id: String, cfg: MqttConnectionSettings, current: () -> Boolean) {
        check(directory.isDirectory || directory.mkdirs()) { "Cannot open desktop pairing directory" }
        val existing = path(id)
        if (!existing.exists() && !File(existing.path + ".bak").exists()) {
            check(directory.list()?.count { it.endsWith(".bin") || it.endsWith(".bak") }?.let { it < 32 } == true)
        }
        val plain = JSONObject()
            .put("version", 2).put("port", cfg.port).put("deviceId", cfg.normalizedDeviceId)
            .put("userName", cfg.userName).put("password", cfg.password).toString().toByteArray(Charsets.UTF_8)
        val f = AtomicFile(path(id))
        try {
            val cipher = Cipher.getInstance(TRANSFORM).apply {
                init(Cipher.ENCRYPT_MODE, key(create = true))
                updateAAD(id.toByteArray(Charsets.US_ASCII))
            }
            val encrypted = cipher.doFinal(plain)
            check(cipher.iv.size == 12 && encrypted.size in 16..8192)
            if (!current()) throw java.util.concurrent.CancellationException()
            val out = f.startWrite()
            try {
                out.write(cipher.iv)
                out.write(encrypted)
                out.fd.sync()
                if (!current()) throw java.util.concurrent.CancellationException()
                f.finishWrite(out)
            } catch (t: Throwable) { f.failWrite(out); throw t }
            check(readLocked(id, path(id)).sameIdentity(cfg)) { "Pairing readback failed" }
        } finally { plain.fill(0) }
    }
    private fun readLocked(id: String, file: File): MqttConnectionSettings {
        val blob = AtomicFile(file).openRead().use { input ->
            val data = ByteArray(8205)
            var count=0
            while (count<data.size) {
                val size=input.read(data,count,data.size-count)
                if (size < 0) break
                count += size
            }
            require(count in 28..8204)
            data.copyOf(count)
        }
        val plain = Cipher.getInstance(TRANSFORM).run {
            init(Cipher.DECRYPT_MODE, key(create = false), GCMParameterSpec(128, blob.copyOfRange(0,12)))
            updateAAD(id.toByteArray(Charsets.US_ASCII))
            doFinal(blob,12,blob.size-12)
        }
        try {
            val obj = JSONObject(String(plain,Charsets.UTF_8))
            require(obj.getInt("version") == 2)
            return MqttConnectionSettings(obj.getInt("port"),obj.getString("deviceId"),
                obj.getString("userName"),obj.getString("password"))
        } finally { plain.fill(0) }
    }
    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(ALIAS,null) as? SecretKey)?.let { return it }
        check(create) { "Desktop pairing key is missing" }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder(ALIAS,KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setRandomizedEncryptionRequired(true).build())
        }.generateKey()
    }
    companion object {
        private val lock = Any()
        private const val ALIAS="wea.desktop.pairings.v2"
        private const val TRANSFORM="AES/GCM/NoPadding"
        private fun fingerprintId(bytes: ByteArray): String {
            require(bytes.size == 32)
            return bytes.joinToString("") { "%02x".format(it.toInt() and 255) }
        }
    }
}

