package org.wea.companion

import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.eclipse.paho.mqttv5.common.MqttMessage
import org.eclipse.paho.mqttv5.common.packet.MqttProperties
import org.eclipse.paho.mqttv5.common.packet.UserProperty
import org.json.JSONObject

internal data class PhoneControlStatus(val ok: Boolean, val enabled: Boolean, val running: Boolean,
    val switching: Boolean, val windows: Int, val displays: Int? = null, val session: String = "") {
    companion object {
        fun decode(payload: ByteArray): PhoneControlStatus {
            require(payload.size in 1..512)
            val json=JSONObject(payload.toString(Charsets.UTF_8))
            val windows=json.getInt("windows").also { require(it>=0) }
            val displays=if(json.has("displays")) json.getInt("displays").also { require(it>=windows) } else null
            return PhoneControlStatus(json.getBoolean("ok"),json.getBoolean("enabled"),json.getBoolean("running"),
                json.getBoolean("switching"),windows,displays)
        }
    }
}

/** Only the current authenticated primary service owns this client. No queued or
 * retained commands, and no success inferred from broker PUBACK alone. */
internal class PhoneControlModule(private val settings: MqttConnectionSettings, private val owner: String):
    MqttBusinessModule, SessionBoundMqttModule {
    private val device=settings.normalizedDeviceId
    private val sessionId=UUID.randomUUID().toString()
    private val root="wea/bus/replies/$device/"
    override val moduleId="phone-desktop-controls"
    override val topicFilters=setOf(root+"+")
    private data class Pending(val id:String,val deadline:Long,val response:CompletableFuture<PhoneControlStatus>)
    private val pending=AtomicReference<Pending?>(null)
    fun activate() { active=this }
    fun invalidate() {
        if (active===this) active=null
        pending.getAndSet(null)?.response?.cancel(false)
    }
    override fun onMessage(topic:String,message:MqttMessage)=Unit
    override fun onSessionMessage(topic:String,message:MqttMessage,current:()->Boolean) {
        val request=pending.get() ?: return
        if(active!==this || !current() || message.isRetained || topic!=root+request.id ||
            System.currentTimeMillis()>=request.deadline) return
        val properties=message.properties ?: return
        if(properties.correlationData?.toString(Charsets.UTF_8)!=request.id ||
            properties.userProperties.orEmpty().filter { it.key=="wea-source-device-id" }.map { it.value }!=listOf("wea-host")) return
        val expires=properties.userProperties.orEmpty().filter { it.key=="wea-expires-at-utc-ms" }
            .map { it.value }.singleOrNull()?.toLongOrNull() ?: return
        if(expires<=System.currentTimeMillis() || !current()) return
        runCatching { PhoneControlStatus.decode(message.payload) }.onSuccess { request.response.complete(it) }
    }

    private fun requestBlocking(action:String):PhoneControlStatus {
        require(action in setOf("status","audio-on","audio-off","close-windows","close-displays"))
        check(active===this && MqttBusRuntime.snapshot().connected)
        val id=UUID.randomUUID().toString().replace("-","")
        val deadline=System.currentTimeMillis()+9000L
        val request=Pending(id,deadline,CompletableFuture())
        check(pending.compareAndSet(null,request))
        try {
            val message=MqttMessage(action.toByteArray(Charsets.UTF_8)).apply {
                qos=1
                isRetained=false
                properties=MqttProperties().apply {
                    setCorrelationData(id.toByteArray(Charsets.UTF_8))
                    setResponseTopic(root+id)
                    setMessageExpiryInterval(9L)
                    setUserProperties(listOf(UserProperty("wea-message-id",id),
                        UserProperty("wea-expires-at-utc-ms",deadline.toString())))
                }
            }
            MqttBusRuntime.connectionFor(settings).publishIf(owner,"wea/devices/$device/desktop-control",message) {
                active===this && pending.get()===request && System.currentTimeMillis()<deadline
            }.whenComplete { _,error -> if(error!=null) request.response.completeExceptionally(error) }
            return request.response.get(9,TimeUnit.SECONDS).also { check(active===this) }.copy(session=sessionId)
        } finally { pending.compareAndSet(request,null) }
    }
    companion object {
        @Volatile private var active:PhoneControlModule?=null
        suspend fun request(action:String, expectedSession:String?=null):PhoneControlStatus = withContext(Dispatchers.IO) {
            val module=active ?: error("No active desktop")
            if(action!="status") check(module.sessionId==expectedSession) { "Desktop session changed" }
            module.requestBlocking(action)
        }
    }
}
