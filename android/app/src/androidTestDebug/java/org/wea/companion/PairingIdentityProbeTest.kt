package org.wea.companion

import android.net.Uri
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.fail
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PairingIdentityProbeTest {
    @Test fun ordinaryAppUidIsRejected() {
        val ctx = InstrumentationRegistry.getInstrumentation().targetContext
        assumeTrue(ctx.packageName == "org.wea.companion.pairingprobe")
        val target = Uri.parse("content://${ctx.packageName}.pairingidentity")
        try {
            ctx.contentResolver.call(target, "prove", "01".repeat(32), null)
            fail("A non-shell application UID must not access the probe")
        } catch (expected: SecurityException) {
            org.junit.Assert.assertEquals("ADB shell only", expected.message)
        }
    }
}
