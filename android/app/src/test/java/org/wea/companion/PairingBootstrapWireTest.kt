package org.wea.companion

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.InputStream
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.spec.ECGenParameterSpec

class PairingBootstrapWireTest {
    private val body = byteArrayOf(0xc0.toByte(), 0x01) + ByteArray(32) { 0x40 } + ByteArray(32) { 0x35 }
    private val proof = PairingBootstrapWire.Proof(byteArrayOf(3, 4), byteArrayOf(5, 6, 7))
    private fun frame(version: Int = 1, declared: Int = body.size, bytes: ByteArray = body) =
        ByteArrayOutputStream().apply {
            DataOutputStream(this).apply { writeByte(version); writeShort(declared); write(bytes) }
        }.toByteArray().inputStream()

    @Test fun onlyKernelShellPeerGetsToRead() {
        val inaccessible = object : InputStream() { override fun read(): Int = error("unexpected read") }
        for (uid in listOf(0, 1000, 10035)) {
            val out = ByteArrayOutputStream()
            assertFalse(PairingBootstrapWire.respond(uid, { true }, inaccessible, out) { error("unexpected sign") })
            assertEquals(0, out.size())
        }
    }

    @Test fun replyOnlyContainsBoundedPublicMaterial() {
        val out = ByteArrayOutputStream()
        assertTrue(PairingBootstrapWire.respond(2000, { true }, frame(), out) { transcript ->
            assertArrayEquals("WEA-FIRST-SETUP-ADB-v1\u0000".toByteArray() + body, transcript)
            proof
        })
        assertArrayEquals(byteArrayOf(1, 0, 2, 3, 4, 0, 3, 5, 6, 7), out.toByteArray())
    }

    @Test fun signatureAuthenticatesTheWholeOffer() {
        val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        var signed = byteArrayOf()
        var signature = byteArrayOf()
        assertTrue(PairingBootstrapWire.respond(2000, { true }, frame(), ByteArrayOutputStream()) {
            signed = it
            signature = Signature.getInstance("SHA256withECDSA").run { initSign(kp.private); update(it); sign() }
            proof.copy(signature = signature)
        })
        fun valid(b: ByteArray) = Signature.getInstance("SHA256withECDSA").run {
            initVerify(kp.public)
            update(b)
            verify(signature)
        }
        assertTrue(valid(signed))
        for (offset in listOf(signed.size - 66, signed.size - 33, signed.size - 1)) {
            assertFalse(valid(signed.copyOf().apply { this[offset] = (this[offset] + 1).toByte() }))
        }
    }

    @Test fun malformedUnsupportedOrUnboundOffersNeverSign() {
        val cases = listOf(frame(version = 2), frame(declared = 4096),
            frame(bytes = body.copyOf().apply { this[0] = 0 }), frame(bytes = body.copyOf().apply { fill(0, 2, 34) }),
            frame(bytes = body.copyOf().apply { fill(0, 34, 66) }))
        for (input in cases) {
            val out = ByteArrayOutputStream()
            assertFalse(PairingBootstrapWire.respond(2000, { true }, input, out) { error("must not sign") })
            assertEquals(0, out.size())
        }
    }

    @Test fun revocationDuringSigningDoesNotSendProof() {
        var current = true
        val out = ByteArrayOutputStream()
        assertFalse(PairingBootstrapWire.respond(2000, { current }, frame(), out) { current = false; proof })
        assertEquals(0, out.size())
    }

    @Test fun partialOfferDoesNotSignAndExpiredOfferNeverReads() {
        val out = ByteArrayOutputStream()
        try {
            PairingBootstrapWire.respond(2000, { true }, frame(bytes = body.copyOf(3)), out) { error("must not sign") }
            fail("expected partial frame")
        } catch (_: EOFException) {}
        assertFalse(PairingBootstrapWire.respond(2000, { false }, frame(), out) { error("must not sign") })
        assertEquals(0, out.size())
    }
}
