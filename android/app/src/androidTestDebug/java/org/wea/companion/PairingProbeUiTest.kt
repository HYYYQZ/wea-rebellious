package org.wea.companion

import android.app.Activity
import android.content.Intent
import android.os.SystemClock
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import java.net.InetAddress
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.KeyManager
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509KeyManager
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PairingProbeUiTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))

    @Test fun approvalReceivesOneMarker() = exercise("approve")
    @Test fun cancelSendsNothing() = exercise("cancel")
    @Test fun leavingForegroundSendsNothing() = exercise("background")

    private fun exercise(action: String) {
        org.junit.Assume.assumeTrue(instrumentation.targetContext.packageName == "org.wea.companion.pairingprobe")
        val keyguard = instrumentation.targetContext.getSystemService(android.app.KeyguardManager::class.java)
        assertFalse("Unlock the test phone before launching the probe", keyguard.isKeyguardLocked)
        val host = loadFixture("host.p12")
        val phone = loadFixture("phone.p12")
        val hostCert = host.getCertificate("fixture") as X509Certificate
        val phoneCert = phone.getCertificate("fixture") as X509Certificate
        var activity: Activity? = null
        try {
            val tm = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm()).apply {
                init(KeyStore.getInstance(KeyStore.getDefaultType()).apply {
                    load(null, null)
                    setCertificateEntry("fixture-client", phoneCert)
                })
            }
            val ctx = SSLContext.getInstance("TLS").apply {
                init(fixtureKeys(host), tm.trustManagers, null)
            }
            (ctx.serverSocketFactory.createServerSocket(0, 1, loopback) as SSLServerSocket).use { server ->
                server.needClientAuth = true
                server.enabledProtocols = arrayOf("TLSv1.2")
                server.soTimeout = 12_000
                val observed = FutureTask<Int> {
                    (server.accept() as SSLSocket).use { socket ->
                        socket.soTimeout = 10_000
                        try { socket.startHandshake() } catch (failure: Exception) { android.util.Log.d("WEAPairingProbe", "server: " + failure.javaClass.simpleName + ": " + failure.message); throw failure }
                        socket.outputStream.write(0x52)
                        socket.outputStream.flush()
                        val code = socket.inputStream.read()
                        if (code == 0x41) {
                            socket.outputStream.write(0x57)
                            socket.outputStream.flush()
                        }
                        code
                    }
                }
                Thread(observed, "WEA fixture loopback").apply { isDaemon = true; start() }
                val peer = PairingProbePeer(server.localPort, hostCert, fixtureKeys(phone).first())
                PairingProbeActivity.offerForInstrumentation(peer)
                val open = instrumentation.startActivitySync(
                    Intent(instrumentation.targetContext, PairingProbeActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                )
                activity = open
                assertTrue("Android TLS never reached foreground approval", awaitText(open, "WEA 测试：已验证连接，等待确认"))
                instrumentation.runOnMainSync {
                    val layout = (open.findViewById<ViewGroup>(android.R.id.content)).getChildAt(0) as ViewGroup
                    when (action) {
                        "approve" -> assertTrue((layout.getChildAt(1) as Button).performClick())
                        "cancel" -> assertTrue((layout.getChildAt(2) as Button).performClick())
                        "background" -> open.finish()
                        else -> error("Unexpected fixture action")
                    }
                }
                assertEquals(if (action == "approve") 0x41 else -1, observed.get(12, TimeUnit.SECONDS))
                if (action == "approve") {
                    assertTrue(awaitText(open, "WEA 测试：收到一次标记"))
                }
            }
        } finally {
            activity?.let { instrumentation.runOnMainSync { it.finish() } }
        }
    }

    @Test fun windowsEndpoint() {
        val args = InstrumentationRegistry.getArguments()
        if (args.getString("weaStagedUi") == "1") {
            assertEquals("org.wea.companion.pairingprobe", instrumentation.targetContext.packageName)
            val action = args.getString("weaProbeAction")
            require(action == "approve" || action == "cancel")
            exerciseMainSetup(null, requireNotNull(action))
            return
        }
        val port = args.getString("weaProbePort")?.toIntOrNull()
        org.junit.Assume.assumeTrue(port != null && instrumentation.targetContext.packageName == "org.wea.companion.pairingprobe")
        require(port in 49152..65535)
        val action = args.getString("weaProbeAction")
        require(action == "approve" || action == "cancel" || action == "background" || action == "reject")
        val keyguard = instrumentation.targetContext.getSystemService(android.app.KeyguardManager::class.java)
        assertFalse("Unlock the test phone before launching the probe", keyguard.isKeyguardLocked)
        val suppliedHost = args.getString("weaSessionHost")
        val host = if (suppliedHost != null) {
            val binary = android.util.Base64.decode(suppliedHost, android.util.Base64.NO_WRAP)
            java.security.cert.CertificateFactory.getInstance("X.509")
                .generateCertificate(binary.inputStream()) as X509Certificate
        } else loadFixture("host.p12").getCertificate("fixture") as X509Certificate
        val phone = if (suppliedHost == null) fixtureKeys(loadFixture("phone.p12")).first() else deviceProofKeyManager()
        val peer = PairingProbePeer(requireNotNull(port), host, phone)
        if (args.getString("weaMainSetup") == "1") {
            require(action == "approve" || action == "cancel")
            peer.use { exerciseMainSetup(peer, requireNotNull(action)) }
            return
        }
        PairingProbeActivity.offerForInstrumentation(peer)
        val open = instrumentation.startActivitySync(
            Intent(instrumentation.targetContext, PairingProbeActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        )
        try {
            if (action == "reject") {
                val rejected = "WEA 测试：连接验证失败"
                assertTrue("Rejected peer must not reach foreground approval", awaitText(open, rejected))
                return
            }
            val ready = "WEA 测试：已验证连接，等待确认"
            assertTrue("Android TLS never reached foreground approval", awaitText(open, ready))
            instrumentation.runOnMainSync {
                val layout = (open.findViewById<ViewGroup>(android.R.id.content)).getChildAt(0) as ViewGroup
                when (action) {
                    "approve" -> assertTrue((layout.getChildAt(1) as Button).performClick())
                    "cancel" -> assertTrue((layout.getChildAt(2) as Button).performClick())
                    "background" -> open.finish()
                }
            }
            if (action == "approve") {
                val delivered = "WEA 测试：收到一次标记"
                assertTrue("Android did not receive exactly one marker", awaitText(open, delivered))
            }
        } finally {
            instrumentation.runOnMainSync { open.finish() }
        }
    }

    private fun exerciseMainSetup(peer: PairingProbePeer?, action: String) {
        val main = instrumentation.startActivitySync(
            Intent(instrumentation.targetContext, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        ) as MainActivity
        try {
            if (peer != null) peer.awaitReady() // Legacy path injects an already authenticated connection.
            instrumentation.runOnMainSync {
                if (peer != null) assertTrue(main.offerFirstConnectionSample(FirstConnectionSample(peer::receiveMarker, peer::close)))
            }
            val button = if (action == "approve") "\u786e\u8ba4\u6d4b\u8bd5" else "\u53d6\u6d88"
            val visible = awaitAccessibleText(button) ?: error("Ordinary setup dialog did not appear")
            if (peer == null) SystemClock.sleep(1700) // Allow the desktop duplicate-offer check while this prompt remains open.
            val current = if (peer == null) awaitAccessibleText(button) ?: error("Confirmation no longer in foreground") else visible
            assertTrue(current.performAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_CLICK))
            if (action == "approve") {
                val deadline = SystemClock.elapsedRealtime() + 6_000
                var result = ""
                do {
                    instrumentation.runOnMainSync { result = main.firstConnectionStatus }
                    if (result.isNotEmpty()) break
                    SystemClock.sleep(50)
                } while (SystemClock.elapsedRealtime() < deadline)
                assertEquals("Main setup confirmation outcome", "\u5df2\u6536\u5230\u4e00\u6b21\u6d4b\u8bd5\u6570\u636e", result)
            }
        } finally {
            instrumentation.runOnMainSync { main.finish() }
        }
    }

    private fun awaitAccessibleText(wanted: String): android.view.accessibility.AccessibilityNodeInfo? {
        val deadline = SystemClock.elapsedRealtime() + 8_000
        do {
            val root = instrumentation.uiAutomation.rootInActiveWindow
            val result = root?.findAccessibilityNodeInfosByText(wanted)
                ?.firstOrNull { it.text?.toString() == wanted }
            if (result != null) return result
            SystemClock.sleep(65)
        } while (SystemClock.elapsedRealtime() < deadline)
        return null
    }

    private fun awaitText(activity: Activity, expected: String): Boolean {
        val deadline = SystemClock.elapsedRealtime() + 10_000
        do {
            var actual: String? = null
            instrumentation.runOnMainSync {
                val group = activity.findViewById<ViewGroup>(android.R.id.content)
                actual = ((group.getChildAt(0) as ViewGroup).getChildAt(0) as TextView).text.toString()
            }
            if (actual == expected) return true
            SystemClock.sleep(40)
        } while (SystemClock.elapsedRealtime() < deadline)
        return false
    }

    private fun loadFixture(name: String): KeyStore = KeyStore.getInstance("PKCS12").apply {
        instrumentation.context.assets.open(name).use { load(it, "wea-fixture".toCharArray()) }
    }

    private fun fixtureKeys(store: KeyStore): Array<KeyManager> =
        KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply {
            init(store, "wea-fixture".toCharArray())
        }.keyManagers
}
