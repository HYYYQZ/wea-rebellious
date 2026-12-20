package org.wea.companion

import org.junit.Assert.*
import org.junit.Test

class ForegroundPairingApprovalTest {
    @Test fun onlyTheCurrentPromptMayApproveOnce() {
        val gate = ForegroundPairingApproval { 0L }
        assertNull(gate.begin())
        gate.resume()
        val first = requireNotNull(gate.begin())
        val second = requireNotNull(gate.begin())
        assertFalse(gate.consume(first))
        assertTrue(gate.consume(second))
        assertFalse(gate.consume(second))
    }

    @Test fun leavingTheForegroundInvalidatesThePromptEvenAfterReturn() {
        val gate = ForegroundPairingApproval { 0L }
        gate.resume()
        val prompt = requireNotNull(gate.begin())
        gate.pause()
        assertFalse(gate.consume(prompt))
        gate.resume()
        assertFalse(gate.consume(prompt))
        assertTrue(gate.consume(requireNotNull(gate.begin())))
    }


    @Test fun backgroundRevokesApprovalAlreadyHandedToWorker() {
        val gate = ForegroundPairingApproval { 0L }
        gate.resume()
        val prompt = requireNotNull(gate.begin())
        val lease = requireNotNull(gate.approve(prompt))
        assertTrue(lease())
        assertNull(gate.approve(prompt))
        gate.pause()
        gate.resume()
        assertFalse(lease())
    }

    @Test fun approvalExpiresAndDoesNotCarryOverToNewPrompt() {
        var now = 10L
        val gate = ForegroundPairingApproval { now }
        gate.resume()
        val lease = requireNotNull(gate.approve(requireNotNull(gate.begin())))
        now += 59_999
        assertTrue(lease())
        now++
        assertFalse(lease())
        val second = requireNotNull(gate.approve(requireNotNull(gate.begin())))
        assertTrue(second())
        val thirdPrompt = requireNotNull(gate.begin())
        assertFalse(second())
        val third = requireNotNull(gate.approve(thirdPrompt))
        gate.cancel(thirdPrompt)
        assertFalse(third())
    }

    @Test fun sampleChecksTheSameApprovalAgainAfterReading() {
        val gate = ForegroundPairingApproval { 0L }
        gate.resume()
        val lease = requireNotNull(gate.approve(requireNotNull(gate.begin())))
        var accepted = 0
        val attempt = FirstConnectionSample({ current ->
            assertTrue(current())
            gate.pause()
            if (current()) accepted++
            current()
        }, {})
        assertFalse(attempt.confirm(lease))
        assertFalse(attempt.confirm { true })
        assertEquals(0, accepted)
    }

    @Test fun dismissalAndExpiryCannotApplyConfiguration() {
        var now = 10L
        val gate = ForegroundPairingApproval { now }
        gate.resume()
        val cancelled = requireNotNull(gate.begin())
        gate.cancel(cancelled)
        assertFalse(gate.consume(cancelled))
        val expired = requireNotNull(gate.begin())
        now += 60_000
        var saves = 0
        var starts = 0
        val result = PairingImportCoordinator.apply({ gate.consume(expired) }, { saves++ }, { starts++ }, {})
        assertEquals(PairingImportCoordinator.Result.NOT_SAVED, result)
        assertEquals(0, saves)
        assertEquals(0, starts)
    }
}
