package org.wea.companion

internal object PairingImportCoordinator {
    enum class Result { NOT_SAVED, SAVED_NOT_STARTED, ROLLBACK_UNKNOWN, START_REQUESTED }
    fun apply(isSafe: () -> Boolean, save: () -> Unit, start: () -> Unit, rollback: () -> Unit): Result {
        try { if (!isSafe()) return Result.NOT_SAVED; save() } catch (_: Exception) { return Result.NOT_SAVED }
        return startSaved(start, rollback)
    }

    fun startSaved(start: () -> Unit, rollback: () -> Unit): Result {
        return try { start(); Result.START_REQUESTED } catch (_: Exception) {
            try { rollback(); Result.SAVED_NOT_STARTED } catch (_: Exception) { Result.ROLLBACK_UNKNOWN }
        }
    }
}
