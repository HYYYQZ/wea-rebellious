package org.wea.companion

import android.content.ClipData
import android.content.ClipboardManager

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Bundle
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.Alignment
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp

class MainActivity : ComponentActivity() {
    private var accessEnabled by mutableStateOf(false)
    private var listenerBound by mutableStateOf(false)
    private var notificationForwardingEnabled by mutableStateOf(false)
    private var notificationBusinessStatus by mutableStateOf("已关闭；不会读取通知内容")
    private var mqttConfigured by mutableStateOf(false)
    private var mqttEnabled by mutableStateOf(false)
    private var mqttPort by mutableStateOf("21883")
    private var mqttDeviceId by mutableStateOf("")
    private var mqttUserName by mutableStateOf("")
    private var mqttPassword by mutableStateOf("")
    private val foregroundPairing = ForegroundPairingApproval(android.os.SystemClock::elapsedRealtime)
    private var pairingDialog: android.app.AlertDialog? = null
    internal var firstConnectionStatus by mutableStateOf("")
        private set
    private var firstConnectionDialog: android.app.AlertDialog? = null
    private val firstConnectionApproval = ForegroundPairingApproval(android.os.SystemClock::elapsedRealtime)
    private var firstConnectionSample: FirstConnectionSample? = null
    private var firstConnectionAttempt: FirstConnectionAttempt? = null
    private val firstConnectionWorker = java.util.concurrent.Executors.newSingleThreadExecutor()
    private val bootstrapTimer = java.util.concurrent.Executors.newSingleThreadScheduledExecutor()
    private var pairingBootstrapListener: PairingBootstrapListener? = null
    private var ordinaryPairing: ForegroundPairingConnection? = null
    private var ordinaryPairingDialog: android.app.AlertDialog? = null
    private var ordinaryPairingExpiry: java.util.concurrent.Future<*>? = null
    private val firstConnectionWake: () -> Unit = { runOnUiThread { claimStagedFirstConnection() } }
    private var pairingState by mutableStateOf("")
    private var pairingDiagnosticsVisible by mutableStateOf(false)
    private var busState by mutableStateOf(MqttBusSnapshot())
    private var phoneControlsForeground by mutableStateOf(false)
    private var busObserver: AutoCloseable? = null
    private var listenerObserver: AutoCloseable? = null
    private var listenerObserverGeneration = 0L
    @Volatile private var reverseForeground: Any? = null
    private var reverseStatus by mutableStateOf("先在电脑端选择「准备接收一次」。")
    private fun sendReverseClipboard() {
        val ticket = reverseForeground ?: return
        if (!hasWindowFocus()) return
        try {
            val clipboard = getSystemService(ClipboardManager::class.java)
            val transfer = ReverseClipboardForeground.send(clipboard) { reverseForeground === ticket }
            if (transfer == null) {
                reverseStatus = "当前没有可用的接收授权，请在电脑端重新准备。"
                return
            }
            reverseStatus = "正在提交文字…"
            transfer.whenComplete { _, failure -> runOnUiThread {
                if (reverseForeground === ticket) reverseStatus = if (failure == null)
                    "文字已提交；请在电脑端确认写入结果。" else "电脑未确认写入，请查看电脑端状态。"
            } }
        } catch (_: IllegalArgumentException) {
            reverseStatus = "这段内容不可回传，请在手机重新复制普通文字，然后重新准备接收。"
        } catch (_: Exception) {
            reverseStatus = "未能读取或发送，请确认手机在前台、电脑已准备。"
        }
    }

    private var syntheticClipboardModule: MqttSyntheticClipboardModule? = null
    private var syntheticPngModule: MqttSyntheticPngModule? = null
    private var syntheticClipboardState by mutableStateOf("关闭")
    private val syntheticClipboardOwner = "synthetic-clipboard-test-" + java.util.UUID.randomUUID().toString()
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        refreshSavedState()
        setContent {
            val configLocked = mqttEnabled || busState.activeOwners > 0
            MaterialTheme(colorScheme = lightColorScheme()) {
                Surface(Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
                    Column(
                        Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(24.dp),
                        verticalArrangement = Arrangement.spacedBy(16.dp)
                    ) {
                        Text(stringResource(R.string.app_name), style = MaterialTheme.typography.headlineMedium)
                        if (mqttConfigured) PhoneControlCard(phoneControlsForeground &&
                            busState.connected && "phone-desktop-controls" in busState.readyModules)
                        if (!mqttConfigured) Card(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                Text("\u9996\u6b21\u8bbe\u7f6e", style = MaterialTheme.typography.titleMedium)
                                Text(firstConnectionStatus.ifBlank {
                                    "\u5148\u5728\u7535\u8111\u4e0a\u9009\u62e9\u8fd9\u53f0\u624b\u673a\u3002\u914d\u5bf9\u65f6\u8bf7\u6838\u5bf9\u7535\u8111\u540e\u518d\u786e\u8ba4\u3002"
                                })
                            }
                        }
                        Text("Kotlin · Material 3 · MQTT 公共总线")
                        Card(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                val clipboardReady = busState.connected &&
                                    "synthetic-clipboard-text" in busState.readyModules &&
                                    "synthetic-clipboard-png" in busState.readyModules
                                Text(if (clipboardReady) "电脑剪贴板：接收就绪" else "电脑剪贴板：等待配套电脑总线")
                                Text("由配对电脑控制，电脑端默认关闭。图片保存至 Pictures/WEA，只保留本功能登记的最近 10 张。")
                            }
                        }
                        if (BuildConfig.WEA_REVERSE_CLIPBOARD_PREVIEW) {
                            val reverseConnected = mqttEnabled && busState.connected &&
                                "reverse-text-grant" in busState.readyModules
                            var readySeconds by androidx.compose.runtime.remember { mutableStateOf(0L) }
                            LaunchedEffect(reverseConnected) {
                                while (reverseConnected) {
                                    readySeconds = if (hasWindowFocus() && reverseForeground != null)
                                        ReverseClipboardForeground.remainingSeconds() else 0
                                    kotlinx.coroutines.delay(250)
                                }
                                readySeconds = 0
                            }
                            Text(if (readySeconds > 0) "\u7535\u8111\u5df2\u51c6\u5907\u63a5\u6536\u4e00\u6b21 \u00b7 $readySeconds \u79d2" else reverseStatus)
                            Button(onClick = { readySeconds = 0; sendReverseClipboard() },
                                enabled = reverseConnected && readySeconds > 0) {
                                Text("\u628a\u624b\u673a\u526a\u8d34\u677f\u6587\u5b57\u53d1\u56de\u7535\u8111")
                            }
                        }
                        if ((applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE) != 0) {
                            Text("合成文本测试：$syntheticClipboardState")
                            Button(onClick = { toggleSyntheticClipboard() }, enabled = mqttConfigured && mqttEnabled && busState.connected && syntheticClipboardState != "正在订阅") {
                                Text(if (syntheticClipboardModule == null) "启用合成文本测试" else "停用合成文本测试")
                            }
                        }
                        Card(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                Text("通知访问授权：${if (accessEnabled) "已授权" else "未授权"}", style = MaterialTheme.typography.titleMedium)
                                Text("系统监听绑定：${if (listenerBound) "已绑定" else if (accessEnabled) "等待系统绑定" else "未绑定"}")
                                Text("MQTT Connected：${if (busState.connected) "是" else "否"}", style = MaterialTheme.typography.titleMedium)
                                Text("业务订阅：${when { busState.subscriptionsReady -> "就绪"; busState.activeModules.isEmpty() -> "暂无启用的业务模块"; else -> "等待 SUBACK" }}")
                                Text("通知转发业务：$notificationBusinessStatus")
                                if (busState.error != null) Text("连接状态：${busState.error}")
                                Spacer(Modifier.height(4.dp))
                                Text("公共总线连接、系统通知访问和通知转发开关分别管理。只连接 WEA 的 ADB Reverse 回环地址。")
                            }
                        }
                        Button(onClick = { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }, modifier = Modifier.fillMaxWidth()) {
                            Text("打开系统通知访问设置")
                        }

                        Card(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Row(
                                    Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text("转发手机通知", style = MaterialTheme.typography.titleMedium)
                                    Switch(
                                        checked = notificationForwardingEnabled,
                                        enabled = notificationForwardingEnabled || (accessEnabled && mqttConfigured && mqttEnabled),
                                        onCheckedChange = { setNotificationForwarding(it) }
                                    )
                                }
                                Text("默认关闭。启用后，已授权通知的应用标题和正文会经当前设备认证 MQTT Topic 转发到 WEA；关闭后停止读取新通知。")
                            }
                        }

                        if (!mqttConfigured) Text("手机配对尚未完成；安全的自动交付目前不可用。")
                        Button(onClick = { pairingDiagnosticsVisible = !pairingDiagnosticsVisible }, modifier = Modifier.fillMaxWidth()) {
                            Text(if (pairingDiagnosticsVisible) "隐藏配对诊断" else "配对诊断")
                        }
                        if (pairingDiagnosticsVisible) Card(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                Text("MQTT 配置诊断", style = MaterialTheme.typography.titleLarge)
                                Text("仅供开发诊断；剪贴板可能被系统或其他应用保留，不能作为安全交付路径。")
                                Button(onClick = { importPairingConfig() }, enabled = !configLocked, modifier = Modifier.fillMaxWidth()) { Text("粘贴 WEA 配对配置") }
                                OutlinedTextField(
                                    value = mqttPort,
                                    onValueChange = { mqttPort = it.filter(Char::isDigit).take(5) },
                                    label = { Text("共享 MQTT 端口") },
                                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                    singleLine = true,
                                    enabled = !configLocked,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                OutlinedTextField(
                                    value = mqttDeviceId,
                                    onValueChange = { mqttDeviceId = it.take(36) },
                                    label = { Text("WEA 逻辑设备 ID") },
                                    singleLine = true,
                                    enabled = !configLocked,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                OutlinedTextField(
                                    value = mqttUserName,
                                    onValueChange = { mqttUserName = it.take(128) },
                                    label = { Text("MQTT 用户名") },
                                    singleLine = true,
                                    enabled = !configLocked,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                OutlinedTextField(
                                    value = mqttPassword,
                                    onValueChange = { mqttPassword = it.take(512) },
                                    label = { Text("MQTT 密码") },
                                    visualTransformation = PasswordVisualTransformation(),
                                    singleLine = true,
                                    enabled = !configLocked,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                Button(onClick = { saveMqttConfig() }, enabled = !configLocked, modifier = Modifier.fillMaxWidth()) { Text("加密保存配置") }
                                Button(
                                    onClick = { toggleMqttConnection(!mqttEnabled) },
                                    enabled = mqttConfigured || mqttEnabled,
                                    modifier = Modifier.fillMaxWidth()
                                ) { Text(if (mqttEnabled) "停止 MQTT 连接" else "启用 MQTT 公共总线") }
                                Button(
                                    onClick = { clearMqttConfig() },
                                    enabled = mqttConfigured || mqttEnabled,
                                    modifier = Modifier.fillMaxWidth()
                                ) { Text("删除本机 MQTT 配置") }
                                if (pairingState.isNotBlank()) Text(pairingState, style = MaterialTheme.typography.bodyMedium)
                                Text("连接仅使用 127.0.0.1:$mqttPort。启用后 MQTT 会话由伴侣后台服务管理；通知访问授权、系统绑定和通知业务分别管理。仅当上方转发开关、系统授权、认证连接和通知订阅全部就绪时，才读取并发送通知内容。")
                            }
                        }
                    }
                }
            }
        }
    }

    private fun toggleSyntheticClipboard() {
        val previous = syntheticClipboardModule
        if (previous != null) {
            previous.setEnabled(false)
            syntheticPngModule?.setEnabled(false)
            syntheticPngModule = null
            syntheticClipboardModule = null
            syntheticClipboardState = "关闭"
            MqttBusRuntime.release(syntheticClipboardOwner)
            return
        }
        val settings = runCatching { MqttCredentialStore(this).read() }.getOrNull() ?: return
        lateinit var module: MqttSyntheticClipboardModule
        module = MqttSyntheticClipboardModule(settings.normalizedDeviceId, { runOnUiThread { if (syntheticClipboardModule === module) syntheticClipboardState = "收到固定合成文本" } })
        val imageModule = MqttSyntheticPngModule(settings.normalizedDeviceId, { _, current -> if (current()) runOnUiThread { if (syntheticClipboardModule === module) syntheticClipboardState = "收到固定合成图片（未写入相册）" } })
        syntheticClipboardModule = module
        syntheticPngModule = imageModule
        syntheticClipboardState = "正在订阅"
        MqttBusRuntime.acquire(settings, syntheticClipboardOwner, listOf(module, imageModule)).whenComplete { _, failure ->
            runOnUiThread {
                if (syntheticClipboardModule !== module) { MqttBusRuntime.release(syntheticClipboardOwner); return@runOnUiThread }
                if (failure == null) { module.setEnabled(true); imageModule.setEnabled(true); syntheticClipboardState = "已就绪" }
                else { syntheticClipboardModule = null; syntheticPngModule = null; syntheticClipboardState = "订阅失败" }
            }
        }
    }

    override fun onResume() {
        super.onResume()
        phoneControlsForeground = true
        val bindingGeneration = ++listenerObserverGeneration
        listenerObserver?.close()
        listenerObserver = WeaListener.observeBinding {
            runOnUiThread {
                if (listenerObserverGeneration == bindingGeneration) {
                    listenerBound = WeaListener.isSystemBound()
                    refreshNotificationBusinessStatus()
                }
            }
        }
        foregroundPairing.resume()
        firstConnectionApproval.resume()
        if (packageName == "org.wea.companion.pairingprobe") FirstConnectionStage.foregroundWake.set(firstConnectionWake)
        window.decorView.post { claimStagedFirstConnection() }
        showFirstConnectionSample()
        refreshSavedState()
        val addingDesktop = intent.action == "org.wea.companion.action.ADD_DESKTOP"
        if (addingDesktop) intent.action = null
        armOrdinaryPairing(addingDesktop)
        busObserver?.close()
        busObserver = MqttBusRuntime.addStateListener { snapshot ->
            runOnUiThread {
                busState = snapshot
                refreshNotificationBusinessStatus()
            }
        }
        if (mqttEnabled && mqttConfigured) {
            try {
                MqttSessionService.start(this)
            } catch (_: RuntimeException) {
                pairingState = "系统暂时限制后台启动 MQTT 会话；请在伴侣前台重新启用公共总线。"
            }
        }
    }

    // Only the isolated test build can supply a sample. No Intent extras,
    // external credential API or automatic broker start.
    internal fun offerFirstConnectionSample(sample: FirstConnectionSample): Boolean {
        if (packageName != "org.wea.companion.pairingprobe" || mqttConfigured || mqttEnabled ||
            notificationForwardingEnabled || busState.activeOwners > 0 || firstConnectionSample != null) {
            sample.close()
            return false
        }
        firstConnectionSample = sample
        showFirstConnectionSample()
        return true
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // The launch never carries identity material. Only the protected inbox is read.
        if (window.decorView.hasWindowFocus()) claimStagedFirstConnection()
        // Fixed launch action only rearms the short public entry. No Intent data is trusted.
        val resumed = lifecycle.currentState == androidx.lifecycle.Lifecycle.State.RESUMED
        when (intent.action) {
            "org.wea.companion.action.FIRST_PAIRING" -> if (resumed) armOrdinaryPairing()
            "org.wea.companion.action.ADD_DESKTOP" -> {
                if (resumed) armOrdinaryPairing(addingDesktop = true) else setIntent(intent)
            }
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        updateReverseForeground(hasFocus)
        if (hasFocus) claimStagedFirstConnection()
    }

    override fun onPostResume() {
        super.onPostResume()
        updateReverseForeground(hasWindowFocus())
    }

    private fun updateReverseForeground(hasFocus: Boolean) {
        reverseForeground = if (BuildConfig.WEA_REVERSE_CLIPBOARD_PREVIEW && hasFocus &&
            lifecycle.currentState == androidx.lifecycle.Lifecycle.State.RESUMED) reverseForeground ?: Any() else null
    }

    private fun claimStagedFirstConnection() {
        if (packageName != "org.wea.companion.pairingprobe" ||
            lifecycle.currentState != androidx.lifecycle.Lifecycle.State.RESUMED ||
            firstConnectionAttempt != null || firstConnectionSample != null) return
        val attempt = FirstConnectionStage.inbox.take() ?: return
        refreshSavedState()
        if (mqttConfigured || mqttEnabled || notificationForwardingEnabled || busState.activeOwners > 0) {
            attempt.close()
            return
        }
        firstConnectionAttempt = attempt
        firstConnectionWorker.execute {
            val sample = try { attempt.authenticate() } catch (_: Exception) { null }
            runOnUiThread {
                if (firstConnectionAttempt !== attempt) {
                    sample?.close()
                    return@runOnUiThread
                }
                firstConnectionAttempt = null
                if (sample == null) attempt.close() else offerFirstConnectionSample(sample)
            }
        }
    }

    private fun closeFirstConnectionAttempt() {
        val attempt = firstConnectionAttempt
        firstConnectionAttempt = null
        attempt?.close()
    }

    private fun showFirstConnectionSample() {
        val sample = firstConnectionSample ?: return
        if (firstConnectionDialog != null) return
        val token = firstConnectionApproval.begin() ?: return
        val dialog = android.app.AlertDialog.Builder(this)
            .setTitle("\u786e\u8ba4\u8fde\u63a5\u6d4b\u8bd5\u7535\u8111")
            .setMessage("\u6b64\u6b21\u4ec5\u63a5\u6536\u6d4b\u8bd5\u6570\u636e\uff0c\u4e0d\u4f1a\u4fee\u6539\u6b63\u5f0f\u914d\u5bf9\u3001\u542f\u52a8 MQTT \u6216\u542f\u7528\u901a\u77e5\u3002")
            .setNegativeButton("\u53d6\u6d88", null)
            .setPositiveButton("\u786e\u8ba4\u6d4b\u8bd5", null).create()
        dialog.setOnDismissListener {
            if (firstConnectionDialog === dialog) {
                firstConnectionDialog = null
                // Successful consumption belongs to the worker unless onPause revokes the sample.
                if (firstConnectionSample === sample && !sample.approved) {
                    firstConnectionApproval.cancel(token)
                    closeFirstConnectionSample()
                }
            }
        }
        firstConnectionDialog = dialog
        dialog.show()
        val yes = dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE)
        // Record approval on the UI thread before dismiss; no worker race with dismissal.
        yes.setOnClickListener {
            if (firstConnectionSample !== sample || mqttConfigured || mqttEnabled ||
                notificationForwardingEnabled || busState.activeOwners > 0) {
                dialog.dismiss()
                return@setOnClickListener
            }
            val approved = firstConnectionApproval.approve(token)
            if (approved == null) {
                dialog.dismiss()
                return@setOnClickListener
            }
            sample.approved = true
            dialog.dismiss()
            firstConnectionWorker.execute {
                val ok = try { sample.confirm(approved) } catch (_: Exception) { false }
                runOnUiThread {
                    if (firstConnectionSample === sample) {
                        firstConnectionStatus = if (ok) "\u5df2\u6536\u5230\u4e00\u6b21\u6d4b\u8bd5\u6570\u636e" else "\u672a\u6536\u5230\u6d4b\u8bd5\u6570\u636e\uff0c\u8bf7\u91cd\u8bd5"
                        closeFirstConnectionSample()
                    }
                }
            }
        }
    }

    private fun closeFirstConnectionSample() {
        val sample = firstConnectionSample
        firstConnectionSample = null
        sample?.close()
        val dialog = firstConnectionDialog
        firstConnectionDialog = null
        dialog?.dismiss()
    }

    private fun canReceiveDesktopPairing(addingDesktop: Boolean): Boolean {
        if (addingDesktop) return packageName == "org.wea.companion" && mqttConfigured
        return packageName in setOf("org.wea.companion", "org.wea.companion.ordinarypairing") &&
            !mqttConfigured && !mqttEnabled && !notificationForwardingEnabled && busState.activeOwners == 0 &&
            !MqttCredentialStore(this).blocksInitialPairing()
    }

    private fun armOrdinaryPairing(addingDesktop: Boolean = false) {
        if (ordinaryPairing != null || !canReceiveDesktopPairing(addingDesktop)) return
        val store = MqttCredentialStore(this)
        closePairingBootstrap()
        val socketName = when {
            addingDesktop -> "wea-add-desktop-v2"
            packageName == "org.wea.companion.ordinarypairing" -> "wea-first-setup-fixture-v1"
            else -> PairingBootstrapWire.SOCKET
        }
        val blocked: () -> Boolean = if (addingDesktop) ({ false }) else store::blocksInitialPairing
        val bootstrap = PairingBootstrapListener(blocked, bootstrapTimer, socketName) { listener, offer ->
            runOnUiThread { acceptOrdinaryPairing(listener, offer, addingDesktop) }
        }
        pairingBootstrapListener = bootstrap
        firstConnectionWorker.execute(bootstrap::listen)
    }

    private fun acceptOrdinaryPairing(listener: PairingBootstrapListener, offer: PairingBootstrapWire.Offer, addingDesktop: Boolean) {
        if (pairingBootstrapListener !== listener || ordinaryPairing != null ||
            lifecycle.currentState != androidx.lifecycle.Lifecycle.State.RESUMED ||
            !canReceiveDesktopPairing(addingDesktop)) return
        val attempt = ForegroundPairingConnection(offer, android.os.SystemClock::elapsedRealtime)
        ordinaryPairing = attempt
        val expiry = bootstrapTimer.schedule({
            try { attempt.close() } catch (_: java.io.IOException) {}
            runOnUiThread { if (ordinaryPairing === attempt) closeOrdinaryPairing() }
        }, 45, java.util.concurrent.TimeUnit.SECONDS)
        ordinaryPairingExpiry = expiry
        firstConnectionWorker.execute {
            val replaceExisting = try {
                attempt.authenticate(addingDesktop)
                addingDesktop && DesktopPairingStore(this).contains(attempt.authenticatedDesktopKey())
            } catch (_: Exception) { null }
            runOnUiThread {
                if (ordinaryPairing !== attempt) return@runOnUiThread
                if (replaceExisting != null && attempt.isCurrent()) showOrdinaryPairing(attempt, addingDesktop, replaceExisting) else {
                    closeOrdinaryPairing()
                    pairingState = "\u65e0\u6cd5\u5efa\u7acb\u914d\u5bf9\u8fde\u63a5\uff0c\u8bf7\u4ece\u7535\u8111\u91cd\u8bd5\u3002"
                }
            }
        }
    }

    private fun showOrdinaryPairing(attempt: ForegroundPairingConnection, addingDesktop: Boolean, replaceExisting: Boolean) {
        val token = firstConnectionApproval.begin() ?: run { closeOrdinaryPairing(); return }
        var approved = false
        val dialog = android.app.AlertDialog.Builder(this)
            .setTitle(if (replaceExisting) "\u91cd\u65b0\u914d\u5bf9\u8fd9\u53f0\u7535\u8111\uff1f" else if (addingDesktop) "\u6dfb\u52a0\u8fd9\u53f0\u7535\u8111\uff1f" else if (packageName == "org.wea.companion.ordinarypairing")
                "WEA \u9996\u914d\u9694\u79bb\u9a8c\u8bc1" else "\u4e0e\u5f53\u524d\u7535\u8111\u914d\u5bf9\uff1f")
            .setMessage(if (replaceExisting) "\u4ec5\u66ff\u6362\u8fd9\u53f0\u7535\u8111\u7684\u8fde\u63a5\u51ed\u636e\u3002\u4e0d\u4fee\u6539\u5176\u4ed6\u7535\u8111\uff0c\u4e0d\u5207\u6362\u5f53\u524d\u8fde\u63a5\u3002" else if (addingDesktop) "\u53ea\u4fdd\u5b58\u65b0\u914d\u5bf9\uff0c\u4e0d\u5207\u6362\u5f53\u524d\u8fde\u63a5\u3002"
                else "\u786e\u8ba4\u540e\uff0c\u624b\u673a\u4f1a\u63a5\u6536\u5e76\u52a0\u5bc6\u4fdd\u5b58\u8fde\u63a5\u914d\u7f6e\u3002")
            .setNegativeButton("\u53d6\u6d88", null)
            .setPositiveButton(if (replaceExisting) "\u91cd\u65b0\u914d\u5bf9" else "\u786e\u8ba4\u914d\u5bf9", null)
            .create()
        ordinaryPairingDialog = dialog
        dialog.setOnDismissListener {
            if (ordinaryPairingDialog === dialog) ordinaryPairingDialog = null
            if (!approved && ordinaryPairing === attempt) {
                firstConnectionApproval.cancel(token)
                closeOrdinaryPairing()
            }
        }
        dialog.show()
        dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE).setOnClickListener {
            if (ordinaryPairing !== attempt || !attempt.isCurrent() ||
                !canReceiveDesktopPairing(addingDesktop)) {
                dialog.dismiss()
                return@setOnClickListener
            }
            val lease = firstConnectionApproval.approve(token)
            if (lease == null) { dialog.dismiss(); return@setOnClickListener }
            approved = true
            dialog.dismiss()
            firstConnectionWorker.execute {
                val store = MqttCredentialStore(this)
                val result = try {
                    val legacyId = if (addingDesktop) {
                        if (!lease()) throw java.util.concurrent.CancellationException()
                        requireNotNull(store.read()).normalizedDeviceId
                    } else null
                    attempt.deliver(lease, legacyId) { settings, current ->
                        if (packageName == "org.wea.companion.ordinarypairing") {
                            require(settings.sameIdentity(MqttConnectionSettings(
                                60123, "9ee66527-207d-4e16-95d1-31a53207f52d", "fixture", "synthetic-only")))
                        }
                        if (addingDesktop) {
                            require(settings.port == PairedDesktopBrokerProbe.PORT)
                            DesktopPairingStore(this).add(attempt.authenticatedDesktopKey(), settings, replaceExisting) {
                                current() && store.read()?.normalizedDeviceId == legacyId
                            }
                        } else store.saveInitialIfUnconfigured(settings, current)
                    }
                }
                    catch (_: Exception) { InitialMqttPairing.Result.SAVE_UNCONFIRMED }
                runOnUiThread {
                    if (ordinaryPairing !== attempt) return@runOnUiThread
                    firstConnectionApproval.cancel(token)
                    closeOrdinaryPairing()
                    if (addingDesktop) {
                        pairingState = when (result) {
                            InitialMqttPairing.Result.SAVED, InitialMqttPairing.Result.SAVED_RECEIPT_LOST ->
                                if (replaceExisting) "\u8fd9\u53f0\u7535\u8111\u5df2\u91cd\u65b0\u914d\u5bf9\u3002" else
                                    "\u7535\u8111\u914d\u5bf9\u5df2\u4fdd\u5b58\uff1b\u5f53\u524d\u8fde\u63a5\u672a\u5207\u6362\u3002"
                            InitialMqttPairing.Result.ALREADY_CONFIGURED ->
                                "\u8fd9\u53f0\u7535\u8111\u5df2\u914d\u5bf9\uff1b\u672a\u8986\u76d6\u3002"
                            else -> "\u672a\u786e\u8ba4\u65b0\u914d\u5bf9\u5df2\u4fdd\u5b58\u3002"
                        }
                        return@runOnUiThread
                    }
                    refreshSavedState()
                    if (result == InitialMqttPairing.Result.SAVED &&
                        packageName == "org.wea.companion" && mqttConfigured &&
                        !mqttEnabled && !notificationForwardingEnabled) {
                        val startResult = PairingImportCoordinator.startSaved(
                            start = { store.setEnabled(true); MqttSessionService.start(this) },
                            rollback = { store.setEnabled(false) }
                        )
                        refreshSavedState()
                        if (startResult == PairingImportCoordinator.Result.START_REQUESTED) {
                            pairingState = "\u914d\u7f6e\u5df2\u4fdd\u5b58\uff0c\u6b63\u5728\u8fde\u63a5 MQTT\u3002\u901a\u77e5\u8f6c\u53d1\u4ecd\u5173\u95ed\u3002"
                            return@runOnUiThread
                        }
                    }
                    pairingState = when (result) {
                        InitialMqttPairing.Result.SAVED, InitialMqttPairing.Result.SAVED_RECEIPT_LOST ->
                            "\u914d\u7f6e\u5df2\u4fdd\u5b58\uff0c\u5c1a\u672a\u9a8c\u8bc1 MQTT \u8fde\u63a5\u3002"
                        InitialMqttPairing.Result.ALREADY_CONFIGURED ->
                            "\u624b\u673a\u5df2\u6709\u914d\u7f6e\uff0c\u672c\u6b21\u672a\u8986\u76d6\u3002"
                        else -> "\u672a\u786e\u8ba4\u914d\u7f6e\u4fdd\u5b58\uff0c\u8bf7\u68c0\u67e5\u914d\u5bf9\u72b6\u6001\u3002"
                    }
                }
            }
        }
    }

    private fun closeOrdinaryPairing() {
        ordinaryPairingExpiry?.cancel(false)
        ordinaryPairingExpiry = null
        val attempt = ordinaryPairing
        ordinaryPairing = null
        try { attempt?.close() } catch (_: java.io.IOException) {}
        val dialog = ordinaryPairingDialog
        ordinaryPairingDialog = null
        dialog?.dismiss()
    }

    private fun closePairingBootstrap() {
        pairingBootstrapListener?.close()
        pairingBootstrapListener = null
    }

    override fun onDestroy() {
        syntheticClipboardModule?.setEnabled(false)
        syntheticPngModule?.setEnabled(false)
        syntheticPngModule = null
        if (syntheticClipboardModule != null) MqttBusRuntime.release(syntheticClipboardOwner)
        syntheticClipboardModule = null
        closePairingBootstrap()
        closeOrdinaryPairing()
        bootstrapTimer.shutdownNow()
        closeFirstConnectionSample()
        closeFirstConnectionAttempt(); firstConnectionWorker.shutdownNow()
        super.onDestroy()
    }

    override fun onPause() {
        phoneControlsForeground = false
        reverseForeground = null
        listenerObserverGeneration++
        listenerObserver?.close()
        listenerObserver = null
        closePairingBootstrap()
        closeOrdinaryPairing()
        FirstConnectionStage.foregroundWake.compareAndSet(firstConnectionWake, null)
        firstConnectionApproval.pause()
        closeFirstConnectionAttempt()
        closeFirstConnectionSample()
        foregroundPairing.pause()
        pairingDialog?.dismiss()
        busObserver?.close()
        busObserver = null
        super.onPause()
    }

    private fun refreshSavedState() {
        val listener = ComponentName(this, WeaListener::class.java).flattenToString()
        accessEnabled = Settings.Secure.getString(contentResolver, "enabled_notification_listeners")
            ?.split(':')?.contains(listener) == true
        listenerBound = WeaListener.isSystemBound()
        val store = MqttCredentialStore(this)
        mqttConfigured = try { store.read() != null } catch (_: Exception) { false }
        mqttEnabled = store.isEnabled()
        notificationForwardingEnabled = AndroidNotificationForwarder.isEnabled(this)
        refreshNotificationBusinessStatus()
    }

    private fun refreshNotificationBusinessStatus() {
        notificationForwardingEnabled = AndroidNotificationForwarder.isEnabled(this)
        notificationBusinessStatus = when {
            !notificationForwardingEnabled -> "已关闭；不会读取通知内容"
            !accessEnabled -> "等待系统通知访问授权"
            !listenerBound -> "等待系统监听绑定"
            !mqttEnabled -> "等待启用 MQTT 公共总线"
            AndroidNotificationForwarder.MODULE_ID in busState.readyModules ->
                AndroidNotificationForwarder.businessStatus(this)
            else -> "等待 MQTT Connected 与通知 Topic SUBACK"
        }
    }

    private fun setNotificationForwarding(enabled: Boolean) {
        try {
            AndroidNotificationForwarder.setEnabled(this, enabled)
            notificationForwardingEnabled = enabled
            pairingState = if (enabled) "通知转发已启用；等待系统监听和 MQTT 业务订阅就绪。" else "通知转发已关闭；公共 MQTT 会话可继续服务其他模块。"
            refreshNotificationBusinessStatus()
        } catch (failure: Exception) {
            pairingState = "无法更新通知转发：${failure.message ?: failure.javaClass.simpleName}"
        }
    }

    private fun importPairingConfig() {
        try {
            check(!mqttEnabled && busState.activeOwners == 0) { "请先停止当前 MQTT 会话，再导入配置。" }
            check(!AndroidNotificationForwarder.isEnabled(this)) { "请先关闭通知转发。" }
            val clipboard = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clip: ClipData = clipboard.primaryClip ?: error("剪贴板没有 WEA 配对配置。")
            val text = clip.getItemAt(0).coerceToText(this).toString()
            val settings = MqttPairingConfigCodec.parse(text)
            pairingDialog?.dismiss()
            val approval = foregroundPairing.begin() ?: return
            val dialog = android.app.AlertDialog.Builder(this)
                .setTitle("确认导入 WEA 配对")
                .setMessage("确认将所选 WEA 的配置保存在本机并连接？不会开启通知转发。")
                .setNegativeButton("取消") { _, _ -> pairingState = "已取消导入；原配置未改变。" }
                .setPositiveButton("确认导入") { _, _ ->
                    val store = MqttCredentialStore(this)
                    val result = PairingImportCoordinator.apply(
                        isSafe = { foregroundPairing.consume(approval) && !store.isEnabled() && busState.activeOwners == 0 && !AndroidNotificationForwarder.isEnabled(this) },
                        save = {
                            store.save(settings)
                            mqttConfigured = true
                            mqttPort = settings.port.toString()
                            mqttDeviceId = settings.normalizedDeviceId
                            mqttUserName = settings.userName
                            mqttPassword = ""
                        },
                        start = { store.setEnabled(true); mqttEnabled = true; MqttSessionService.start(this) },
                        rollback = { store.setEnabled(false); mqttEnabled = false }
                    )
                    pairingState = when (result) {
                        PairingImportCoordinator.Result.NOT_SAVED -> "导入未完成；请检查当前会话和配置后重试。"
                        PairingImportCoordinator.Result.SAVED_NOT_STARTED -> "配对已保存，但连接启动未完成；请检查总线状态。"
                        PairingImportCoordinator.Result.ROLLBACK_UNKNOWN -> "配对已保存，但启动意愿无法确认；请检查总线开关后再重试。"
                        PairingImportCoordinator.Result.START_REQUESTED -> "配对已保存并请求连接；通知转发保持关闭，请等待实际连接状态。"
                    }
                    refreshNotificationBusinessStatus()
                }.create()
            dialog.setOnDismissListener {
                foregroundPairing.cancel(approval)
                if (pairingDialog === dialog) pairingDialog = null
            }
            pairingDialog = dialog
            dialog.show()
        } catch (failure: Exception) {
            pairingState = "导入失败：配置无效或当前会话仍在使用。"
        }
    }

    private fun saveMqttConfig() {
        try {
            check(!mqttEnabled && busState.activeOwners == 0) { "请先停止当前 MQTT 会话，再更改配对配置。" }
            val settings = MqttConnectionSettings(
                port = mqttPort.toInt(),
                deviceId = mqttDeviceId.trim(),
                userName = mqttUserName.trim(),
                password = mqttPassword
            )
            MqttCredentialStore(this).save(settings)
            mqttConfigured = true
            mqttPort = settings.port.toString()
            mqttDeviceId = settings.normalizedDeviceId
            mqttPassword = ""
            pairingState = "MQTT 凭据已加密保存；总线尚未启用。"
        } catch (failure: Exception) {
            pairingState = "保存失败：${failure.message ?: failure.javaClass.simpleName}"
        }
    }

    private fun toggleMqttConnection(enabled: Boolean) {
        try {
            val store = MqttCredentialStore(this)
            if (enabled) check(store.read() != null) { "请先保存 MQTT 配置。" }
            store.setEnabled(enabled)
            mqttEnabled = enabled
            AndroidNotificationForwarder.onSessionStateChanged(this, null)
            pairingState = if (enabled) "MQTT 公共总线已请求启动；通知访问权限不控制总线连接。" else "MQTT 公共总线已请求停止。"
            if (enabled) MqttSessionService.start(this) else MqttSessionService.stop(this)
            refreshNotificationBusinessStatus()
        } catch (failure: Exception) {
            pairingState = "无法更新 MQTT 状态：${failure.message ?: failure.javaClass.simpleName}"
        }
    }

    private fun clearMqttConfig() {
        try {
            AndroidNotificationForwarder.setEnabled(this, false)
            notificationForwardingEnabled = false
            MqttCredentialStore(this).clear()
            mqttConfigured = false
            mqttEnabled = false
            mqttPassword = ""
            MqttSessionService.stop(this)
            pairingState = "MQTT 凭据已删除。"
        } catch (failure: Exception) {
            pairingState = "删除失败：${failure.message ?: failure.javaClass.simpleName}"
        }
    }
}
