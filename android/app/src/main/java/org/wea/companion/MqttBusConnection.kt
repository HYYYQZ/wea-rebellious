package org.wea.companion

import org.eclipse.paho.mqttv5.client.IMqttToken
import org.eclipse.paho.mqttv5.client.MqttAsyncClient
import org.eclipse.paho.mqttv5.client.MqttCallback
import org.eclipse.paho.mqttv5.client.MqttConnectionOptions
import org.eclipse.paho.mqttv5.client.MqttDisconnectResponse
import org.eclipse.paho.mqttv5.client.persist.MemoryPersistence
import org.eclipse.paho.mqttv5.common.MqttException
import org.eclipse.paho.mqttv5.common.MqttMessage
import java.util.UUID
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Per-device configuration. The password is redacted from generated representations. */
data class MqttConnectionSettings(
    val port: Int,
    val deviceId: String,
    val userName: String,
    val password: String
) {
    val normalizedDeviceId: String = UUID.fromString(deviceId).toString()

    init {
        require(port in 1..65535)
        require(userName.isNotBlank() && userName.length <= 128)
        require(password.isNotBlank() && password.length <= 512)
    }

    internal fun sameIdentity(other: MqttConnectionSettings): Boolean =
        port == other.port && normalizedDeviceId == other.normalizedDeviceId && userName == other.userName && password == other.password

    override fun toString(): String = "MqttConnectionSettings(port=$port, deviceId=$normalizedDeviceId, userName=[redacted], password=[redacted])"
}

data class MqttBusSnapshot(
    val connected: Boolean = false,
    val subscriptionsReady: Boolean = false,
    val activeOwners: Int = 0,
    val activeModules: Set<String> = emptySet(),
    val readyModules: Set<String> = emptySet(),
    val error: String? = null
)

/** A business module owns only its subscriptions and handler, never the MQTT client. */
interface MqttBusinessModule {
    val moduleId: String
    val topicFilters: Set<String>
    fun onMessage(topic: String, message: MqttMessage)
}

internal interface SessionBoundMqttModule {
    fun onSessionMessage(topic: String, message: MqttMessage, current: () -> Boolean)
}

/** Shared MQTT 5 client with explicit owner/module lifetimes and resubscription after reconnect. */
class MqttBusConnection internal constructor(
    val settings: MqttConnectionSettings,
    private val clientFactory: (serverUri: String, clientId: String) -> MqttAsyncClient = { serverUri, clientId ->
        MqttAsyncClient(serverUri, clientId, MemoryPersistence())
    }
) {
    private val executor: ExecutorService = Executors.newSingleThreadExecutor { task -> Thread(task, "wea-mqtt-bus") }
    private val stateListeners = CopyOnWriteArrayList<(MqttBusSnapshot) -> Unit>()
    private val owners = LinkedHashMap<String, Set<String>>()
    private val modules = LinkedHashMap<String, MqttBusinessModule>()
    private val activeSubscriptions = LinkedHashSet<String>()
    @Volatile private var client: MqttAsyncClient? = null
    @Volatile private var currentSnapshot = MqttBusSnapshot()
    @Volatile private var hasConnected = false
    @Volatile private var closed = false
    private val connectionEpoch = MqttSessionEpoch()
    private var desktopTrust: PairedDesktopBusinessTrust? = null
    internal var serviceControlled = false
        private set
    private var retiringClient: MqttAsyncClient? = null
    internal constructor(settings: MqttConnectionSettings, trust: PairedDesktopBusinessTrust?,
        serviceControlled: Boolean = true,
        factory: (String,String)->MqttAsyncClient = { uri,id -> MqttAsyncClient(uri,id,MemoryPersistence()) }
    ) : this(settings,factory) {
        this.serviceControlled = serviceControlled
        desktopTrust = trust
    }

    fun snapshot(): MqttBusSnapshot = currentSnapshot

    fun addStateListener(listener: (MqttBusSnapshot) -> Unit): AutoCloseable {
        stateListeners.add(listener)
        listener(currentSnapshot)
        return AutoCloseable { stateListeners.remove(listener) }
    }

    fun acquire(ownerId: String, businessModules: Collection<MqttBusinessModule> = emptyList()): CompletableFuture<MqttBusSnapshot> {
        val result = CompletableFuture<MqttBusSnapshot>()
        executor.execute {
            var ownerRegistered = false
            try {
                check(!closed) { "MQTT session has already been closed." }
                require(ownerId.isNotBlank() && ownerId.length <= 128)
                check(!owners.containsKey(ownerId)) { "MQTT owner is already active." }
                val moduleIds = businessModules.map { it.moduleId }
                require(moduleIds.distinct().size == moduleIds.size)
                businessModules.forEach { module ->
                    require(module.moduleId.isNotBlank() && module.moduleId.length <= 128)
                    module.topicFilters.forEach(::validateTopicFilter)
                    val existing = modules[module.moduleId]
                    check(existing == null || existing === module) { "A different module already uses this module ID." }
                }
                owners[ownerId] = moduleIds.toSet()
                ownerRegistered = true
                businessModules.forEach { modules[it.moduleId] = it }
                connectIfNeeded()
                subscribeCurrentModules()
                currentSnapshot = createSnapshot(error = null)
                notifyState()
                result.complete(currentSnapshot)
            } catch (failure: Throwable) {
                if (ownerRegistered) {
                    owners.remove(ownerId)?.forEach { moduleId -> removeUnusedModule(moduleId) }
                    try { unsubscribeUnusedSubscriptions() } catch (_: Throwable) { }
                }
                if (owners.isEmpty() && !serviceControlled) closeClient()
                currentSnapshot = createSnapshot(error = failure.javaClass.simpleName)
                notifyState()
                result.completeExceptionally(failure)
            }
        }
        return result
    }

    fun release(ownerId: String): CompletableFuture<MqttBusSnapshot> {
        val result = CompletableFuture<MqttBusSnapshot>()
        executor.execute {
            try {
                val releasedModuleIds = owners.remove(ownerId).orEmpty()
                releasedModuleIds.forEach(::removeUnusedModule)
                unsubscribeUnusedSubscriptions()
                if (owners.isEmpty() && !serviceControlled) closeClient()
                currentSnapshot = createSnapshot(error = null)
                notifyState()
                result.complete(currentSnapshot)
            } catch (failure: Throwable) {
                if (owners.isEmpty() && !serviceControlled) closeClient()
                currentSnapshot = createSnapshot(error = failure.javaClass.simpleName)
                notifyState()
                result.completeExceptionally(failure)
            }
        }
        return result
    }

    fun publish(ownerId: String, topic: String, message: MqttMessage): CompletableFuture<Unit> =
        publishIf(ownerId, topic, message) { true }

    /** Evaluates the supplied authorization on the MQTT executor immediately before handing off the packet. */
    internal fun publishIf(
        ownerId: String,
        topic: String,
        message: MqttMessage,
        mayPublish: () -> Boolean
    ): CompletableFuture<Unit> {
        val result = CompletableFuture<Unit>()
        executor.execute {
            try {
                check(owners.containsKey(ownerId)) { "MQTT owner is not active." }
                require(topic.isNotBlank() && '+' !in topic && '#' !in topic)
                val connectedClient = client
                check(connectedClient?.isConnected == true) { "MQTT is disconnected." }
                if (!mayPublish()) throw CancellationException("MQTT publish was cancelled before submission.")
                val publication = connectedClient.publish(topic, message)
                publication.waitForCompletion(15_000)
                if (topic.startsWith("wea/clipboard/") && topic.endsWith("/to-host/text")) {
                    val codes = publication.getReasonCodes() ?: intArrayOf()
                    check(codes.size == 1 && codes.single() == 0) {
                        "The PC did not confirm the clipboard write."
                    }
                } else if (topic == "wea/devices/${settings.normalizedDeviceId}/desktop-control") {
                    val codes = publication.getReasonCodes() ?: intArrayOf()
                    check(codes.size == 1 && codes.single() == 0) {
                        "The PC did not admit the desktop control request."
                    }
                }
                result.complete(Unit)
            } catch (failure: Throwable) {
                result.completeExceptionally(failure)
            }
        }
        return result
    }

    internal fun retireAllOwners(): CompletableFuture<Unit> {
        val result = CompletableFuture<Unit>()
        executor.execute {
            connectionEpoch.invalidate()
            retiringClient = client ?: retiringClient
            client = null
            hasConnected = false
            owners.clear()
            modules.clear()
            activeSubscriptions.clear()
            try {
                retiringClient?.let { old ->
                    try { old.disconnectForcibly(0L, 1000L, false) } catch (_: Exception) {}
                    old.close(true)
                }
                retiringClient = null
                currentSnapshot = createSnapshot(error = null)
                notifyState()
                result.complete(Unit)
            } catch (failure: Exception) {
                result.completeExceptionally(failure)
            }
        }
        return result
    }

    internal fun isIdle(): Boolean = currentSnapshot.activeOwners == 0

    internal fun shutdown() {
        if (closed) return
        closed = true
        executor.shutdown()
    }

    private fun connectIfNeeded() {
        var activeClient = client
        if (activeClient == null) {
            activeClient = createClient()
            client = activeClient
        }
        if (activeClient.isConnected) return
        if (hasConnected) {
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(15)
            while (!activeClient.isConnected && System.nanoTime() < deadline) Thread.sleep(100)
            check(activeClient.isConnected) { "MQTT reconnect did not complete before the deadline." }
            return
        }
        val options = MqttConnectionOptions().apply {
            desktopTrust?.let { setSocketFactory(it.socketFactory()); setHttpsHostnameVerificationEnabled(false) }
            setUserName(settings.userName)
            setPassword(settings.password.toByteArray(Charsets.UTF_8))
            setCleanStart(true)
            setConnectionTimeout(10)
            setKeepAliveInterval(20)
            setAutomaticReconnect(!serviceControlled)
        }
        activeClient.connect(options).waitForCompletion(15_000)
        check(activeClient.isConnected) { "Authenticated MQTT CONNECT did not complete." }
        hasConnected = true
    }

    private fun createClient(): MqttAsyncClient {
        val clientId = "wea-android-${UUID.randomUUID().toString().replace("-", "").take(12)}"
        val scheme = if (desktopTrust == null) "tcp" else "ssl"
        val created = clientFactory("$scheme://127.0.0.1:${settings.port}", clientId)
        created.setCallback(object : MqttCallback {
            override fun disconnected(response: MqttDisconnectResponse?) {
                if (client !== created) return
                connectionEpoch.invalidate()
                executor.execute {
                    if (client === created) {
                        activeSubscriptions.clear()
                        currentSnapshot = createSnapshot(error = null)
                        notifyState()
                    }
                }
            }

            override fun mqttErrorOccurred(exception: MqttException?) {
                if (client !== created || exception == null) return
                executor.execute {
                    if (client === created) {
                        currentSnapshot = createSnapshot(error = exception.javaClass.simpleName)
                        notifyState()
                    }
                }
            }

            override fun messageArrived(topic: String, message: MqttMessage) {
                if (client !== created) return
                val epoch = connectionEpoch.capture()
                val current = { !closed && client === created && created.isConnected && connectionEpoch.isCurrent(epoch) }
                val payload = message.payload.copyOf()
                val copy = MqttMessage(payload).apply {
                    qos = message.qos
                    isRetained = message.isRetained
                    properties = message.properties
                }
                executor.execute {
                    modules.values.toList().filter { module -> module.topicFilters.any { topicMatches(it, topic) } }
                        .forEach { module -> if (module is SessionBoundMqttModule) { if (current()) module.onSessionMessage(topic, copy, current) } else module.onMessage(topic, copy) }
                }
            }

            override fun deliveryComplete(token: IMqttToken?) = Unit

            override fun connectComplete(reconnect: Boolean, serverURI: String?) {
                if (!reconnect || client !== created) return
                connectionEpoch.invalidate()
                executor.execute {
                    try {
                        if (client === created) {
                            activeSubscriptions.clear()
                            currentSnapshot = createSnapshot(error = null)
                            notifyState()
                            if (owners.isNotEmpty()) subscribeCurrentModules()
                            currentSnapshot = createSnapshot(error = null)
                        }
                    } catch (failure: Throwable) {
                        currentSnapshot = createSnapshot(error = failure.javaClass.simpleName)
                    }
                    notifyState()
                }
            }

            override fun authPacketArrived(reasonCode: Int, properties: org.eclipse.paho.mqttv5.common.packet.MqttProperties?) = Unit
        })
        return created
    }

    private fun subscribeCurrentModules() {
        val connectedClient = client ?: error("MQTT client was not created.")
        check(connectedClient.isConnected) { "MQTT is disconnected." }
        requestedTopicFilters().sorted().forEach { filter ->
            if (filter !in activeSubscriptions) {
                val subscription = connectedClient.subscribe(filter, 1)
                subscription.waitForCompletion(15_000)
                val reasonCodes: IntArray = subscription.getReasonCodes() ?: intArrayOf()
                check(reasonCodes.size == 1 && reasonCodes.single() < 0x80) {
                    "The MQTT Broker rejected a business subscription (reason codes: ${reasonCodes.joinToString()})."
                }
                activeSubscriptions.add(filter)
            }
        }
    }

    private fun unsubscribeUnusedSubscriptions() {
        val stale = activeSubscriptions.filterNot { it in requestedTopicFilters() }
        if (stale.isEmpty()) return

        val connectedClient = client
        if (connectedClient?.isConnected == true) {
            stale.forEach { filter ->
                connectedClient.unsubscribe(filter).waitForCompletion(15_000)
                activeSubscriptions.remove(filter)
            }
        } else {
            activeSubscriptions.removeAll(stale.toSet())
        }
    }

    private fun requestedTopicFilters(): Set<String> = modules.values.flatMap { it.topicFilters }.toSet()

    private fun removeUnusedModule(moduleId: String) {
        if (owners.values.any { moduleId in it }) return
        modules.remove(moduleId)
    }

    private fun closeClient() {
        connectionEpoch.invalidate()
        val closing = client
        client = null
        activeSubscriptions.clear()
        hasConnected = false
        try {
            if (closing?.isConnected == true) closing.disconnect().waitForCompletion(5_000)
        } catch (_: Throwable) {
            // Shutdown must not expose credentials or MQTT payloads.
        } finally {
            try { closing?.close() } catch (_: Throwable) { }
        }
    }

    private fun createSnapshot(error: String?): MqttBusSnapshot {
        val connected = client?.isConnected == true
        val requested = requestedTopicFilters()
        val readyModules = readyBusinessModules(connected, modules.values, activeSubscriptions)
        return MqttBusSnapshot(
            connected = connected,
            subscriptionsReady = requested.isNotEmpty() && connected && requested.all { it in activeSubscriptions },
            activeOwners = owners.size,
            activeModules = modules.keys.toSet(),
            readyModules = readyModules,
            error = error
        )
    }

    private fun notifyState() {
        val snapshot = currentSnapshot
        stateListeners.forEach { listener -> try { listener(snapshot) } catch (_: Throwable) { } }
    }

    private fun validateTopicFilter(filter: String) {
        require(filter.isNotBlank() && filter.length <= 65535)
        val parts = filter.split('/')
        parts.forEachIndexed { index, part ->
            require(('+' !in part || part == "+") && ('#' !in part || part == "#" && index == parts.lastIndex))
        }
    }

    private fun topicMatches(filter: String, topic: String): Boolean {
        val filters = filter.split('/')
        val topics = topic.split('/')
        for (index in filters.indices) {
            val part = filters[index]
            if (part == "#") return true
            if (index >= topics.size || part != "+" && part != topics[index]) return false
        }
        return filters.size == topics.size
    }

    companion object {
        internal fun failedFuture(failure: Throwable): CompletableFuture<MqttBusSnapshot> =
            CompletableFuture<MqttBusSnapshot>().also { it.completeExceptionally(failure) }
    }
}

/** Coordinates one process-wide MQTT connection and prevents idle shutdown from overtaking queued owners. */
internal class MqttBusConnectionRegistry(
    private val connectionFactory: (MqttConnectionSettings) -> MqttBusConnection
) {
    private val gate = Any()
    private val observers = CopyOnWriteArrayList<(MqttBusSnapshot) -> Unit>()
    private var connection: MqttBusConnection? = null
    private var connectionObserver: AutoCloseable? = null
    private val pending = java.util.IdentityHashMap<MqttBusConnection,Int>()
    private var retiring: MqttBusConnection? = null

    fun snapshot(): MqttBusSnapshot = synchronized(gate) { connection?.snapshot() ?: MqttBusSnapshot() }

    internal fun connectionFor(settings: MqttConnectionSettings): MqttBusConnection = synchronized(gate) {
        connection?.takeIf { it.settings.sameIdentity(settings) }
            ?: throw IllegalStateException("The requested MQTT connection is not active.")
    }

    fun addStateListener(listener: (MqttBusSnapshot) -> Unit): AutoCloseable {
        observers.add(listener)
        listener(snapshot())
        return AutoCloseable { observers.remove(listener) }
    }

    fun acquire(settings: MqttConnectionSettings, ownerId: String, modules: Collection<MqttBusinessModule> = emptyList(),
        joinOnly: Boolean = false, factoryOverride: (() -> MqttBusConnection)? = null): CompletableFuture<MqttBusSnapshot> {
        val active = synchronized(gate) {
            val current = connection
            if (retiring != null || (joinOnly && current?.settings !== settings) ||
                (factoryOverride != null && current != null) ||
                (settings.port == PairedDesktopBrokerProbe.PORT && !joinOnly && factoryOverride == null))
                return MqttBusConnection.failedFuture(IllegalStateException("The requested MQTT session is unavailable."))
            if (current != null && !current.settings.sameIdentity(settings)) {
                if (current.serviceControlled || (pending[current] ?: 0) > 0 || !current.isIdle()) {
                    return MqttBusConnection.failedFuture(IllegalStateException("Another MQTT identity is still active."))
                }
                detachConnection(current)
            }
            val selected = connection ?: (factoryOverride?.invoke() ?: connectionFactory(settings)).also { created ->
                connection = created
                connectionObserver = created.addStateListener { state -> observers.forEach { observer -> try { observer(state) } catch (_: Throwable) { } } }
            }
            pending[selected] = (pending[selected] ?: 0) + 1
            selected
        }
        val operation = try {
            active.acquire(ownerId, modules)
        } catch (failure: Throwable) {
            completeOperation(active)
            return MqttBusConnection.failedFuture(failure)
        }
        return operation.whenComplete { _, _ -> completeOperation(active) }
    }

    fun release(ownerId: String): CompletableFuture<MqttBusSnapshot> {
        val active = synchronized(gate) {
            val selected = connection ?: return CompletableFuture.completedFuture(MqttBusSnapshot())
            if (retiring != null) return CompletableFuture.completedFuture(MqttBusSnapshot())
            pending[selected] = (pending[selected] ?: 0) + 1
            selected
        }
        val operation = try {
            active.release(ownerId)
        } catch (failure: Throwable) {
            completeOperation(active)
            return MqttBusConnection.failedFuture(failure)
        }
        return operation.whenComplete { _, _ -> completeOperation(active) }
    }

    internal fun releaseFor(settings: MqttConnectionSettings, ownerId: String): CompletableFuture<MqttBusSnapshot> =
        synchronized(gate) {
            if (connection?.settings !== settings || retiring != null)
                CompletableFuture.completedFuture(MqttBusSnapshot())
            else release(ownerId)
        }

    internal fun retire(settings: MqttConnectionSettings): CompletableFuture<Unit> {
        val active = synchronized(gate) {
            val selected = connection?.takeIf { it.settings === settings }
                ?: return CompletableFuture.completedFuture(Unit)
            retiring = selected
            selected
        }
        return active.retireAllOwners().thenApply {
            synchronized(gate) {
                if (connection === active && retiring === active) {
                    detachConnection(active)
                    retiring = null
                    observers.forEach { try { it(MqttBusSnapshot()) } catch (_: Throwable) {} }
                }
            }
        }
    }

    private fun completeOperation(active: MqttBusConnection) {
        synchronized(gate) {
            val count = pending[active] ?: 0
            if (count > 1) pending[active] = count - 1 else pending.remove(active)
            if (connection === active && !active.serviceControlled && retiring == null && pending[active] == null && active.isIdle()) {
                detachConnection(active)
                observers.forEach { observer -> try { observer(MqttBusSnapshot()) } catch (_: Throwable) { } }
            }
        }
    }

    private fun detachConnection(active: MqttBusConnection) {
        if (connection !== active) return
        connectionObserver?.close()
        connectionObserver = null
        active.shutdown()
        connection = null
    }
}

/** One process-wide client; stopping a business owner leaves other owners connected. */
object MqttBusRuntime {
    private val registry = MqttBusConnectionRegistry { settings -> MqttBusConnection(settings) }

    fun snapshot(): MqttBusSnapshot = registry.snapshot()

    internal fun connectionFor(settings: MqttConnectionSettings): MqttBusConnection = registry.connectionFor(settings)

    fun addStateListener(listener: (MqttBusSnapshot) -> Unit): AutoCloseable = registry.addStateListener(listener)

    fun acquire(settings: MqttConnectionSettings, ownerId: String, modules: Collection<MqttBusinessModule> = emptyList()): CompletableFuture<MqttBusSnapshot> =
        registry.acquire(settings, ownerId, modules)

    internal fun acquirePrimary(settings: MqttConnectionSettings, ownerId: String, modules: Collection<MqttBusinessModule>,
        trust: PairedDesktopBusinessTrust?) =
        registry.acquire(settings,ownerId,modules,factoryOverride={ MqttBusConnection(settings,trust) })
    internal fun joinCurrent(settings: MqttConnectionSettings, ownerId: String, modules: Collection<MqttBusinessModule>) =
        registry.acquire(settings,ownerId,modules,joinOnly=true)
    internal fun releaseFor(settings: MqttConnectionSettings, ownerId: String) = registry.releaseFor(settings,ownerId)
    internal fun retire(settings: MqttConnectionSettings) = registry.retire(settings)

    fun release(ownerId: String): CompletableFuture<MqttBusSnapshot> = registry.release(ownerId)
}

internal fun readyBusinessModules(
    connected: Boolean,
    modules: Collection<MqttBusinessModule>,
    activeSubscriptions: Set<String>
): Set<String> = if (!connected) emptySet() else modules.filter { module ->
    module.topicFilters.isNotEmpty() && module.topicFilters.all { it in activeSubscriptions }
}.map { it.moduleId }.toSet()
