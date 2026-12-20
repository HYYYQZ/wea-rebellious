package org.wea.companion

import java.io.InputStream
import java.io.OutputStream

/** No test fields or bypasses are present in the shared Android receiver. */
internal object PairingConfigProbe {
    internal val fixture = MqttConnectionSettings(
        60123, "9ee66527-207d-4e16-95d1-31a53207f52d", "fixture", "synthetic-only"
    )

    fun exchange(
        input: InputStream,
        output: OutputStream,
        isCurrent: () -> Boolean,
        save: (MqttConnectionSettings) -> Boolean,
        decode: (String) -> MqttConnectionSettings = MqttPairingConfigCodec::parseInitial
    ): Boolean =
        InitialMqttPairing(
            saveIfUnconfigured = save,
            decode = { body -> decode(body).also { require(it.sameIdentity(fixture)) } }
        ).exchange(
            fixture.normalizedDeviceId,
            // FirstConnectionSample.confirm has already consumed the one-shot foreground grant.
            { true },
            isCurrent,
            input,
            output
        ) == InitialMqttPairing.Result.SAVED
}
