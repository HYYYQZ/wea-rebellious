package org.wea.companion

import android.content.ContentValues
import android.content.ContentUris
import android.content.Context
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import org.json.JSONArray
import org.json.JSONObject

internal class MediaStorePngWriter(context: Context) {
    private val resolver = context.applicationContext.contentResolver
    private val appContext = context.applicationContext
    fun write(bytes: ByteArray, current: () -> Boolean) {
        check(Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q)
        require(PngBounds.valid(bytes))
        val image = BitmapFactory.decodeByteArray(bytes, 0, bytes.size) ?: error("Invalid PNG")
        image.recycle()
        val ledger = object : ManagedImageLedger {
            private val preferences = appContext.getSharedPreferences("wea_received_image_ledger", Context.MODE_PRIVATE)
            override fun read(): List<ManagedImage> {
                val array = JSONArray(preferences.getString("entries", "[]"))
                require(array.length() <= 10000)
                return (0 until array.length()).map { index ->
                    val row = array.getJSONObject(index)
                    ManagedImage(row.getString("uri"), row.getString("name"), row.getBoolean("pending"))
                }
            }
            override fun write(entries: List<ManagedImage>) {
                val array = JSONArray()
                entries.forEach { array.put(JSONObject().put("uri", it.uri).put("name", it.name).put("pending", it.pending)) }
                check(preferences.edit().putString("entries", array.toString()).commit())
            }
        }
        val store = object : ManagedImageBackend {
            private fun verifiedUri(entry: ManagedImage): Uri {
                require(Regex("^WEA-[0-9a-f-]{36}\\.png$").matches(entry.name))
                val uri = Uri.parse(entry.uri)
                val id = ContentUris.parseId(uri)
                require(id > 0 && uri == ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, id))
                return uri
            }
            override fun create(name: String): ManagedImage {
                require(Regex("^WEA-[0-9a-f-]{36}\\.png$").matches(name))
                val values = ContentValues().apply {
                    put(MediaStore.Images.Media.DISPLAY_NAME, name)
                    put(MediaStore.Images.Media.MIME_TYPE, "image/png")
                    put(MediaStore.Images.Media.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/WEA")
                    put(MediaStore.Images.Media.IS_PENDING, 1)
                }
                val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values) ?: error("Unable to create image")
                return ManagedImage(uri.toString(), name, true)
            }
            @Suppress("DEPRECATION")
            override fun findPending(name: String): ManagedImage? {
                require(Regex("^WEA-[0-9a-f-]{36}\\.png$").matches(name))
                val selection = "${MediaStore.Images.Media.DISPLAY_NAME}=? AND ${MediaStore.Images.Media.OWNER_PACKAGE_NAME}=? AND ${MediaStore.Images.Media.MIME_TYPE}=? AND ${MediaStore.Images.Media.RELATIVE_PATH}=? AND ${MediaStore.Images.Media.IS_PENDING}=?"
                val arguments = arrayOf(name, appContext.packageName, "image/png", Environment.DIRECTORY_PICTURES + "/WEA/", "1")
                val query = MediaStore.setIncludePending(MediaStore.Images.Media.EXTERNAL_CONTENT_URI)
                val cursor = resolver.query(query, arrayOf(MediaStore.Images.Media._ID), selection, arguments, null) ?: error("Cannot verify pending image")
                return cursor.use {
                    if (!it.moveToFirst()) return@use null
                    val id = it.getLong(0)
                    check(id > 0 && !it.moveToNext())
                    ManagedImage(ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, id).toString(), name, true)
                }
            }
            override fun state(entry: ManagedImage): ManagedImageState {
                val uri = try { verifiedUri(entry) } catch (_: Exception) { return ManagedImageState.UNVERIFIED }
                val columns = arrayOf(MediaStore.Images.Media.DISPLAY_NAME, MediaStore.Images.Media.OWNER_PACKAGE_NAME, MediaStore.Images.Media.MIME_TYPE, MediaStore.Images.Media.RELATIVE_PATH, MediaStore.Images.Media.IS_PENDING)
                val cursor = resolver.query(uri, columns, null, null, null) ?: return ManagedImageState.UNVERIFIED
                return cursor.use {
                    if (!it.moveToFirst()) return@use ManagedImageState.MISSING
                    if (it.getString(0) != entry.name || it.getString(1) != appContext.packageName || it.getString(2) != "image/png" ||
                        it.getString(3) != Environment.DIRECTORY_PICTURES + "/WEA/") return@use ManagedImageState.UNVERIFIED
                    if (it.getInt(4) == 1) ManagedImageState.PENDING else ManagedImageState.PUBLISHED
                }
            }
            override fun write(entry: ManagedImage, bytes: ByteArray) {
                check(state(entry) == ManagedImageState.PENDING)
                (resolver.openOutputStream(verifiedUri(entry), "w") ?: error("Unable to open image")).use { it.write(bytes); it.flush() }
            }
            override fun publish(entry: ManagedImage) {
                check(state(entry) == ManagedImageState.PENDING)
                val count = resolver.update(verifiedUri(entry), ContentValues().apply { put(MediaStore.Images.Media.IS_PENDING, 0) }, null, null)
                check(count == 1)
            }
            override fun delete(entry: ManagedImage) {
                check(state(entry) == if (entry.pending) ManagedImageState.PENDING else ManagedImageState.PUBLISHED)
                val selection = "${MediaStore.Images.Media.DISPLAY_NAME}=? AND ${MediaStore.Images.Media.OWNER_PACKAGE_NAME}=? AND ${MediaStore.Images.Media.MIME_TYPE}=? AND ${MediaStore.Images.Media.RELATIVE_PATH}=? AND ${MediaStore.Images.Media.IS_PENDING}=?"
                val arguments = arrayOf(entry.name, appContext.packageName, "image/png", Environment.DIRECTORY_PICTURES + "/WEA/", if (entry.pending) "1" else "0")
                check(resolver.delete(verifiedUri(entry), selection, arguments) == 1)
            }
        }
        ManagedImageRetention(ledger, store).write(bytes, current)
    }
}
