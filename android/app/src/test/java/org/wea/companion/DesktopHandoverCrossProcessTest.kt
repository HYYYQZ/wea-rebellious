package org.wea.companion

import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.util.Base64
import java.util.concurrent.ExecutionException
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

class DesktopHandoverCrossProcessTest {
    private class Broker(exe: String, role: String): AutoCloseable {
        val process = ProcessBuilder(exe,"--handover",role).redirectErrorStream(true).start()
        private val input = process.inputStream.bufferedReader()
        private val output = process.outputStream.bufferedWriter()
        private val fields = requireNotNull(input.readLine()).split(" ").also { check(it.size==3 && it[0]=="ready"){it.joinToString(" ")} }
        val port = fields[1].toInt()
        val pin = if (fields[2]=="legacy") null else Base64.getDecoder().decode(fields[2])
        fun send() { output.write("send\n"); output.flush(); assertEquals("sent", input.readLine()) }
        override fun close() {
            if (!process.isAlive) return
            runCatching { output.write("stop\n"); output.flush() }
            check(process.waitFor(8, TimeUnit.SECONDS)) { "Fixture did not stop and clean up" }
            check(process.exitValue()==0)
        }
    }

    @Test(timeout=65000) fun realPahoHandoverRefusesWrongPinAndNeverReplaysAcrossComputers() {
        val exe = System.getenv("WEA_HANDOVER_FIXTURE")
        assumeTrue(!exe.isNullOrBlank())
        val registry = MqttBusConnectionRegistry { error("unscoped acquisition") }
        val identity = "6df1e097-2dac-4ddd-9e53-fbcee9011a41"
        val aWrites = LinkedBlockingQueue<String>()
        val bWrites = LinkedBlockingQueue<String>()
        fun config(b: Broker,role: String) = MqttConnectionSettings(b.port,identity,"fixture-device","fixture-device-$role")
        fun open(settings: MqttConnectionSettings, pin: ByteArray?, out: LinkedBlockingQueue<String>) =
            registry.acquire(settings, "service", listOf(MqttSyntheticClipboardModule(identity,{out.offer(it)}).apply {setEnabled(true)}),
                factoryOverride={ MqttBusConnection(settings,pin?.let(::PairedDesktopBusinessTrust)) })
        Broker(exe!!,"legacy").use { a ->
            Broker(exe,"second").use { b ->
                val old = config(a,"legacy")
                val next = config(b,"second")
                try {
                    assertTrue(open(old,null,aWrites).get(12,TimeUnit.SECONDS).subscriptionsReady)
                    a.send(); assertEquals("WEA synthetic clipboard", aWrites.poll(4,TimeUnit.SECONDS))
                    assertThrows(ExecutionException::class.java){open(next,b.pin,bWrites).get(4,TimeUnit.SECONDS)}
                    b.send(); assertNull(bWrites.poll(350,TimeUnit.MILLISECONDS))
                    a.close()
                    val cutoff=System.nanoTime()+TimeUnit.SECONDS.toNanos(8)
                    while(registry.snapshot().connected && System.nanoTime()<cutoff) Thread.sleep(30)
                    assertFalse(registry.snapshot().connected)
                    registry.retire(old).get(8,TimeUnit.SECONDS)
                    val wrong = b.pin!!.clone().also { it[0]=(it[0].toInt() xor 1).toByte() }
                    assertThrows(ExecutionException::class.java){open(next,wrong,bWrites).get(14,TimeUnit.SECONDS)}
                    registry.retire(next).get(8,TimeUnit.SECONDS)
                    assertTrue(open(next,b.pin,bWrites).get(12,TimeUnit.SECONDS).subscriptionsReady)
                    assertNull(bWrites.poll(350,TimeUnit.MILLISECONDS))
                    b.send(); assertEquals("WEA synthetic clipboard", bWrites.poll(5,TimeUnit.SECONDS))
                    assertNull(aWrites.poll(350,TimeUnit.MILLISECONDS))
                } finally {
                    runCatching { registry.retire(old).get(6,TimeUnit.SECONDS) }
                    runCatching { registry.retire(next).get(6,TimeUnit.SECONDS) }
                }
            }
        }
    }
}