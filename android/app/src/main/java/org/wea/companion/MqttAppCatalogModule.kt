package org.wea.companion

import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.json.JSONArray
import org.json.JSONObject
import java.nio.charset.StandardCharsets.UTF_8
import java.util.LinkedHashMap
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

/** App catalog replies use the already authenticated device session and command subscription. */
internal class MqttAppCatalogModule(
    context: Context,
    private val settings: MqttConnectionSettings,
    private val ownerId: String
) : MqttBusinessModule {
    private val appContext = context.applicationContext
    private val normalizedDeviceId = settings.normalizedDeviceId
    private val commandTopic = "wea/devices/$normalizedDeviceId/commands"
    private val metadataProvider = PackageManagerAppMetadataProvider(appContext)

    override val moduleId: String = "android-app-catalog"
    override val topicFilters: Set<String> = setOf(commandTopic)

    override fun onMessage(topic: String, message: MqttMessage) {
        if (topic != commandTopic || message.isRetained || message.payload.size !in 1..MAX_REQUEST_BYTES) return
        val properties = message.properties ?: return
        val userProperties = properties.userProperties.orEmpty()
        val source = userProperties.filter { it.key == SOURCE_ID_PROPERTY }.map { it.value }
        if (source != listOf(HOST_ID)) return
        val expiryValues = userProperties.filter { it.key == EXPIRES_AT_PROPERTY }.map { it.value }
        val expiresAt = expiryValues.singleOrNull()?.toLongOrNull() ?: return
        if (expiresAt <= System.currentTimeMillis()) return

        val correlationData = properties.correlationData ?: return
        val correlationId = String(correlationData, UTF_8)
        if (!CORRELATION_PATTERN.matches(correlationId)) return
        val responseTopic = properties.responseTopic ?: return
        if (!RESPONSE_TOPIC_PATTERN.matches(responseTopic) || responseTopic != "$RESPONSE_PREFIX$correlationId") return

        val request = try { JSONObject(String(message.payload, UTF_8)) } catch (_: Exception) { return }
        if (request.optString("type") != REQUEST_TYPE || request.optInt("version") != PROTOCOL_VERSION) return
        val requestedPackages = try { readRequestedPackages(request) } catch (_: Exception) { return }

        try {
            worker.execute {
                val response = try {
                    encodeCatalog(requestedPackages)
                } catch (_: Exception) {
                    errorResponse("metadata-unavailable")
                }
                publishReply(responseTopic, correlationData, expiresAt, response)
            }
        } catch (_: RejectedExecutionException) {
            // A bounded queue prevents metadata requests from exhausting the MQTT callback thread.
        }
    }

    private fun readRequestedPackages(request: JSONObject): List<String>? {
        if (!request.has("packages")) return null
        val array = request.optJSONArray("packages") ?: throw IllegalArgumentException("Invalid package list")
        if (array.length() > MAX_CATALOG_ENTRIES) throw IllegalArgumentException("Package list too large")
        val result = LinkedHashMap<String, Unit>()
        for (index in 0 until array.length()) {
            val name = array.optString(index, "")
            require(AppMetadataPolicy.isValidPackageName(name))
            result[name] = Unit
        }
        return result.keys.toList()
    }

    private data class CatalogEntry(
        val packageName: String,
        val label: String,
        val system: Boolean,
        val hasLauncher: Boolean?,
        val iconPng: ByteArray?
    )

    private fun readLaunchableCandidates(): List<ApplicationInfo> {
        val packageManager = appContext.packageManager
        val intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        val result = LinkedHashMap<String, ApplicationInfo>()
        @Suppress("DEPRECATION")
        val activities = packageManager.queryIntentActivities(intent, 0)
        for (resolved in activities) {
            val activity = resolved.activityInfo ?: continue
            val info = activity.applicationInfo ?: continue
            val name = info.packageName ?: continue
            if (!activity.exported || name == appContext.packageName || !AppMetadataPolicy.isValidPackageName(name)) continue
            result.putIfAbsent(name, info)
            if (result.size > MAX_CATALOG_ENTRIES) throw IllegalStateException("Catalog limit exceeded")
        }
        return result.values.sortedBy { it.packageName }
    }

    private fun encodeCatalog(requestedPackages: List<String>?): ByteArray {
        val apps = JSONArray()
        if (requestedPackages == null) {
            // The authoritative directory response is deliberately lightweight; full labels and icons use 32-package batches.
            val packageManager = appContext.packageManager
            for (info in readLaunchableCandidates()) {
                val packageName = info.packageName ?: continue
                val rawLabel = try { packageManager.getApplicationLabel(info)?.toString() } catch (_: RuntimeException) { null }
                val label = AppMetadataPolicy.safeLabel(rawLabel, packageName)
                val labelEnd = label.offsetByCodePoints(0, minOf(24, label.codePointCount(0, label.length)))
                apps.put(JSONObject()
                    .put("package", packageName)
                    .put("label", label.substring(0, labelEnd))
                    .put("system", (info.flags and (ApplicationInfo.FLAG_SYSTEM or ApplicationInfo.FLAG_UPDATED_SYSTEM_APP)) != 0)
                    .put("hasLauncher", true))
            }
        } else {
            val entries = requestedPackages.asSequence()
                .filter { it != appContext.packageName }
                .mapNotNull { packageName ->
                    val metadata = (metadataProvider.read(packageName) as? AppMetadataResult.Success)?.value ?: return@mapNotNull null
                    CatalogEntry(packageName, metadata.label, metadata.isSystem, metadata.hasLauncher, metadata.iconPng?.copyBytes())
                }
                .toList()
            if (entries.size > MAX_CATALOG_ENTRIES) throw IllegalStateException("Catalog limit exceeded")
            for (entry in entries) {
                apps.put(JSONObject()
                    .put("package", entry.packageName)
                    .put("label", entry.label)
                    .put("system", entry.system)
                    .put("hasLauncher", entry.hasLauncher ?: JSONObject.NULL)
                    .put("iconPngBase64", entry.iconPng?.let { android.util.Base64.encodeToString(it, android.util.Base64.NO_WRAP) } ?: JSONObject.NULL))
            }
        }
        val bytes = JSONObject()
            .put("type", RESPONSE_TYPE)
            .put("version", PROTOCOL_VERSION)
            .put("apps", apps)
            .toString()
            .toByteArray(UTF_8)
        if (bytes.size > MAX_RESPONSE_BYTES) return errorResponse("catalog-too-large")
        return bytes
    }

    private fun errorResponse(code: String): ByteArray = JSONObject()
        .put("type", ERROR_TYPE)
        .put("version", PROTOCOL_VERSION)
        .put("code", code)
        .toString()
        .toByteArray(UTF_8)

    private fun publishReply(topic: String, correlationData: ByteArray, requestExpiry: Long, payload: ByteArray) {
        val now = System.currentTimeMillis()
        val expiresAt = minOf(requestExpiry, now + MAX_REPLY_LIFETIME_MS)
        if (expiresAt <= now) return
        val expirySeconds = maxOf(1L, TimeUnit.MILLISECONDS.toSeconds(expiresAt - now))
        val properties = MqttProperties().apply {
            setCorrelationData(correlationData.copyOf())
            setMessageExpiryInterval(expirySeconds)
            setUserProperties(listOf(
                UserProperty("wea-message-id", UUID.randomUUID().toString().replace("-", "")),
                UserProperty(EXPIRES_AT_PROPERTY, expiresAt.toString()),
                UserProperty(SOURCE_ID_PROPERTY, normalizedDeviceId)
            ))
        }
        val reply = MqttMessage(payload).apply {
            qos = 1
            isRetained = false
            this.properties = properties
        }
        MqttBusRuntime.connectionFor(settings).publish(ownerId, topic, reply).whenComplete { _, _ -> }
    }

    companion object {
        private const val HOST_ID = "wea-host"
        private const val SOURCE_ID_PROPERTY = "wea-source-device-id"
        private const val EXPIRES_AT_PROPERTY = "wea-expires-at-utc-ms"
        private const val REQUEST_TYPE = "app-catalog-request"
        private const val RESPONSE_TYPE = "app-catalog-response"
        private const val ERROR_TYPE = "app-catalog-error"
        private const val PROTOCOL_VERSION = 1
        private const val MAX_REQUEST_BYTES = 64 * 1024
        private const val MAX_CATALOG_ENTRIES = 2000
        private const val MAX_RESPONSE_BYTES = 960 * 1024
        private const val MAX_REPLY_LIFETIME_MS = 60_000L
        private const val RESPONSE_PREFIX = "wea/bus/replies/$HOST_ID/"
        private val CORRELATION_PATTERN = Regex("^[A-Za-z0-9._-]{1,128}$")
        private val RESPONSE_TOPIC_PATTERN = Regex("^wea/bus/replies/$HOST_ID/[A-Za-z0-9._-]{1,128}$")
        private val worker = ThreadPoolExecutor(
            1, 1, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue(4)
        ) { task -> Thread(task, "wea-app-catalog").apply { isDaemon = true } }
    }
}
