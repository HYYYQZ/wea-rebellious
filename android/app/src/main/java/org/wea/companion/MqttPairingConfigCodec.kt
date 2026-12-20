package org.wea.companion

import org.json.JSONObject

/** Accepts only the WEA loopback pairing payload; never permits a phone-side network broker address. */
object MqttPairingConfigCodec {
    fun parse(json: String): MqttConnectionSettings {
        require(json.length in 1..4096) { "Pairing configuration size is invalid." }
        val value = JSONObject(json)
        require(value.getInt("version") == 1) { "Unsupported MQTT pairing configuration version." }
        require(value.getString("brokerHost") == "127.0.0.1") { "MQTT must use the configured ADB Reverse loopback." }
        return MqttConnectionSettings(
            port = value.getInt("brokerPort"),
            deviceId = value.getString("deviceId"),
            userName = value.getString("username"),
            password = value.getString("password")
        )
    }

    internal fun parseInitial(json: String): MqttConnectionSettings {
        require(json.length in 1..4096)
        val value = JSONObject(json)
        return initialFields { key -> value.get(key) }
    }

    // First setup does not coerce numbers, strings or noncanonical device IDs.
    internal fun initialFields(field: (String) -> Any?): MqttConnectionSettings {
        require(field("version") == 1 && field("brokerHost") == "127.0.0.1")
        val port = field("brokerPort") as? Int ?: throw IllegalArgumentException()
        val id = field("deviceId") as? String ?: throw IllegalArgumentException()
        val user = field("username") as? String ?: throw IllegalArgumentException()
        val password = field("password") as? String ?: throw IllegalArgumentException()
        return MqttConnectionSettings(port, id, user, password).also {
            require(id == it.normalizedDeviceId)
        }
    }
}
