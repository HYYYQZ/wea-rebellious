package org.wea.companion

import android.content.Intent
import android.content.pm.PackageManager
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class FirstPairingLaunchContractTest {
    @Test
    fun pairingActionResolvesToTheExistingForegroundActivity() {
        val app = InstrumentationRegistry.getInstrumentation().targetContext
        val request = Intent("org.wea.companion.action.FIRST_PAIRING").setPackage(app.packageName)
        // Package-scoped resolution checks the packaged filter, not merely that an
        // explicit class exists. The desktop still launches only this exact activity.
        @Suppress("DEPRECATION")
        val activity = app.packageManager.resolveActivity(request, PackageManager.MATCH_DEFAULT_ONLY)?.activityInfo
        assertNotNull(activity)
        assertEquals(app.packageName, activity?.packageName)
        assertEquals(MainActivity::class.java.name, activity?.name)
    }
}
