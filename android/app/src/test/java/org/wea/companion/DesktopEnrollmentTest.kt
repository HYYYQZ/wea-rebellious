package org.wea.companion
import org.junit.Assert.*
import org.junit.Test

class DesktopEnrollmentTest {
    @Test fun independentRecordsNeverOverwriteTheOriginal() {
        val data = mutableMapOf<String,String>()
        val gate=DesktopEnrollment<String>(data::containsKey) { k,v,_ -> data[k]=v }
        val a="a".repeat(64)
        val b="b".repeat(64)
        assertTrue(gate.add(a,"work"){true})
        assertTrue(gate.add(b,"private"){true})
        assertFalse(gate.add(a,"not work"){true})
        assertEquals(mapOf(a to "work", b to "private"),data)
    }
    @Test fun rejectsRevokedAndExpiredForegroundApproval() {
        var now=0L
        val fg=ForegroundPairingApproval { now }
        fg.resume()
        val expired=fg.approve(fg.begin()!!)!!
        val gate=DesktopEnrollment<String>({false}) { _,_,_ -> fail("must not write") }
        val id="a".repeat(64)
        now=60_000L
        assertThrows(java.util.concurrent.CancellationException::class.java){gate.add(id,"ignored",current=expired)}
        val revoked=fg.approve(fg.begin()!!)!!
        fg.pause()
        assertThrows(java.util.concurrent.CancellationException::class.java){gate.add(id,"ignored",current=revoked)}
    }
    @Test fun receiptLossRetryAcknowledgesOnlyTheExactRecordWithoutWriting() {
        val id="e".repeat(64)
        var writes=0
        val gate=DesktopEnrollment<String>({true}) { _,_,_ -> writes++ }
        assertTrue(gate.add(id,"same", { _,candidate -> candidate == "same" }) {true})
        assertFalse(gate.add(id,"different", { _,candidate -> candidate == "same" }) {true})
        assertEquals(0,writes)
    }
    @Test fun explicitRebindTouchesOnlyTheAuthenticatedDesktop() {
        val id="a".repeat(64)
        val other="b".repeat(64)
        val missing="c".repeat(64)
        val data=mutableMapOf(id to "old",other to "work")
        val gate=DesktopEnrollment<String>(data::containsKey) { key,value,current ->
            assertTrue(current())
            data[key]=value
        }
        assertFalse(gate.add(id,"new"){true})
        assertFalse(gate.add(missing,"new",replaceExisting=true){true})
        assertThrows(java.util.concurrent.CancellationException::class.java) {
            gate.add(id,"new",replaceExisting=true){false}
        }
        assertTrue(gate.add(id,"new",replaceExisting=true){true})
        assertEquals(mapOf(id to "new",other to "work"),data)
    }
    @Test fun rechecksConsentAfterLookingUpARecord() {
        var current=true
        val gate=DesktopEnrollment<String>({current=false;false}) { _,_,_ -> fail("must not write") }
        assertThrows(java.util.concurrent.CancellationException::class.java) {
            gate.add("c".repeat(64),"ignored"){current}
        }
    }
}

