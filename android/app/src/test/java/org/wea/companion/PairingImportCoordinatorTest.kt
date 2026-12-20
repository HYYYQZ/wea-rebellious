package org.wea.companion

import org.junit.Assert.*
import org.junit.Test

class PairingImportCoordinatorTest {
    @Test fun existingActivePairIsNotOverwritten() {
        var saves = 0; var starts = 0
        val result = PairingImportCoordinator.apply({ false }, { saves++ }, { starts++ }, {})
        assertEquals(PairingImportCoordinator.Result.NOT_SAVED, result)
        assertEquals(0, saves); assertEquals(0, starts)
    }
    @Test fun saveFailureDoesNotStart() {
        var starts = 0
        val result = PairingImportCoordinator.apply({ true }, { throw IllegalStateException() }, { starts++ }, {})
        assertEquals(PairingImportCoordinator.Result.NOT_SAVED, result); assertEquals(0, starts)
    }
    @Test fun savedConfigurationAndStartAreReportedSeparately() {
        var saves = 0
        var desired = false
        val result = PairingImportCoordinator.apply({ true }, { saves++ }, { desired = true; throw IllegalStateException() }, { desired = false })
        assertEquals(PairingImportCoordinator.Result.SAVED_NOT_STARTED, result); assertEquals(1, saves)
        assertFalse(desired)
    }
    @Test fun successSavesOnceAndRequestsConnectionOnce() {
        var saves = 0; var starts = 0
        val result = PairingImportCoordinator.apply({ true }, { saves++ }, { starts++ }, {})
        assertEquals(PairingImportCoordinator.Result.START_REQUESTED, result)
        assertEquals(1, saves); assertEquals(1, starts)
    }
    @Test fun failedRollbackIsNotReportedAsStopped() {
        val result = PairingImportCoordinator.apply({ true }, {}, { throw IllegalStateException() }, { throw IllegalStateException() })
        assertEquals(PairingImportCoordinator.Result.ROLLBACK_UNKNOWN, result)
    }
}
