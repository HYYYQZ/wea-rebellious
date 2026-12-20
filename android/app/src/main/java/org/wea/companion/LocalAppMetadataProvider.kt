package org.wea.companion

import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.os.Build
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.Drawable
import java.io.IOException

internal data class AppMetadata(
    val packageName: String,
    val label: String,
    val iconPng: BitmapEncoderPngOutput?,
    val isSystem: Boolean,
    // null means the current package-visibility scope cannot prove absence.
    val hasLauncher: Boolean?
)

/** Holds bytes emitted by Android Bitmap.compress only; the header gate is not full PNG validation. */
internal class BitmapEncoderPngOutput private constructor(private val data: ByteArray) {
    fun copyBytes(): ByteArray = data.copyOf()

    companion object {
        fun encode(bitmap: Bitmap): BitmapEncoderPngOutput {
            val output = BoundedByteArrayOutputStream(AppMetadataPolicy.MAX_ICON_PNG_BYTES)
            if (!bitmap.compress(Bitmap.CompressFormat.PNG, 100, output)) {
                throw IOException("Bitmap PNG encoder failed")
            }
            val encoded = output.toByteArray()
            if (!AppMetadataPolicy.hasPngHeaderAndDimensions(encoded)) {
                throw IOException("Bitmap PNG encoder output header mismatch")
            }
            return BitmapEncoderPngOutput(encoded.copyOf())
        }
    }
}

internal enum class AppMetadataFailure { INVALID_PACKAGE, NOT_FOUND_OR_NOT_VISIBLE, ICON_TOO_LARGE, ICON_INVALID, UNAVAILABLE }

internal sealed interface AppMetadataResult {
    data class Success(val value: AppMetadata) : AppMetadataResult
    data class Failure(val reason: AppMetadataFailure) : AppMetadataResult
}

/** Local, single-package lookup only. Call off the UI thread; this class never opens a transport. */
internal fun interface LocalAppMetadataProvider {
    fun read(packageName: String): AppMetadataResult
}

/** Uses the PackageManager for this app's current Android user/profile; never enumerates packages. */
internal class PackageManagerAppMetadataProvider(context: Context) : LocalAppMetadataProvider {
    private val appContext = context.applicationContext
    private val packageManager = appContext.packageManager

    override fun read(packageName: String): AppMetadataResult {
        if (!AppMetadataPolicy.isValidPackageName(packageName)) {
            return AppMetadataResult.Failure(AppMetadataFailure.INVALID_PACKAGE)
        }
        return try {
            @Suppress("DEPRECATION")
            val info = packageManager.getApplicationInfo(packageName, 0)
            val label = AppMetadataPolicy.safeLabel(packageManager.getApplicationLabel(info)?.toString(), packageName)
            val isSystem = (info.flags and (ApplicationInfo.FLAG_SYSTEM or ApplicationInfo.FLAG_UPDATED_SYSTEM_APP)) != 0
            val hasLauncher = try {
                val intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER).setPackage(packageName)
                @Suppress("DEPRECATION")
                val hasIntent = packageManager.queryIntentActivities(intent, 0).any { it.activityInfo?.exported == true }
                val canSeeAll = Build.VERSION.SDK_INT < 30 ||
                    appContext.checkSelfPermission("android.permission.QUERY_ALL_PACKAGES") == PackageManager.PERMISSION_GRANTED
                AppMetadataPolicy.launcherStatus(hasIntent, canSeeAll)
            } catch (_: RuntimeException) { null }
            // A broken or oversized icon must not discard a valid label/classification.
            val png = try { renderPng(packageManager.getApplicationIcon(info)) }
                catch (_: PackageManager.NameNotFoundException) { null }
                catch (_: IOException) { null }
                catch (_: RuntimeException) { null }
            AppMetadataResult.Success(AppMetadata(packageName, label, png, isSystem, hasLauncher))
        } catch (_: PackageManager.NameNotFoundException) {
            AppMetadataResult.Failure(AppMetadataFailure.NOT_FOUND_OR_NOT_VISIBLE)
        } catch (_: OutputLimitExceededException) {
            AppMetadataResult.Failure(AppMetadataFailure.ICON_TOO_LARGE)
        } catch (_: IOException) {
            AppMetadataResult.Failure(AppMetadataFailure.ICON_INVALID)
        } catch (_: RuntimeException) {
            AppMetadataResult.Failure(AppMetadataFailure.UNAVAILABLE)
        }
    }

    private fun renderPng(drawable: Drawable): BitmapEncoderPngOutput {
        val edge = AppMetadataPolicy.ICON_EDGE_PX
        val bitmap = Bitmap.createBitmap(edge, edge, Bitmap.Config.ARGB_8888)
        try {
            val icon = drawable.mutate()
            icon.setBounds(0, 0, edge, edge)
            icon.draw(Canvas(bitmap))
            return BitmapEncoderPngOutput.encode(bitmap)
        } finally {
            bitmap.recycle()
        }
    }
}
