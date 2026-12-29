package com.pocketdrive.mobile.gallery

import android.content.ContentUris
import android.content.Context
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.os.CancellationSignal
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import java.util.Locale

data class LocalMedia(
    val key: String,
    val uri: Uri,
    val volume: String,
    val id: Long,
    val generation: Long,
    val name: String,
    val relativePath: String,
    val album: String,
    val mime: String,
    val size: Long,
    val capturedAt: Long,
    val modifiedAt: Long,
    val width: Int,
    val height: Int,
    val duration: Long,
) {
    val isVideo: Boolean get() = mime.startsWith("video/")
    val albumKey: String get() = "$volume:$relativePath"
    val originalUri: Uri get() = MediaStore.setRequireOriginal(uri)
}

class MediaCatalog(context: Context) {
    private val app = context.applicationContext
    private val resolver = app.contentResolver

    fun scan(signal: CancellationSignal? = null): List<LocalMedia> {
        return buildList { forEachMedia(signal) { add(it) } }
            .sortedWith(compareByDescending<LocalMedia> { it.capturedAt }.thenByDescending { it.id })
    }

    /** Streams the current authorized selection without retaining a second copy of the library. */
    fun forEachMedia(signal: CancellationSignal?, visit: (LocalMedia) -> Unit) {
        for (kind in Kind.entries) {
            val uri = kind.collection(MediaStore.VOLUME_EXTERNAL)
            read(uri, kind, signal) { cursor, columns ->
                while (cursor.moveToNext()) {
                    signal?.throwIfCanceled()
                    visit(columns.read(cursor))
                }
            }
        }
    }

    fun find(key: String): LocalMedia? {
        val separator = key.lastIndexOf(':')
        if (separator <= 0) return null
        val volume = key.substring(0, separator)
        val id = key.substring(separator + 1).toLongOrNull() ?: return null
        if (volume !in MediaStore.getExternalVolumeNames(app)) return null
        for (kind in Kind.entries) {
            val uri = ContentUris.withAppendedId(kind.collection(volume), id)
            val row = read(uri, kind) { cursor, columns ->
                if (cursor.moveToFirst()) columns.read(cursor) else null
            }
            if (row != null) return row
        }
        return null
    }

    private fun <T> read(
        uri: Uri, kind: Kind, signal: CancellationSignal? = null, load: (Cursor, Columns) -> T,
    ): T? {
        return try {
            resolver.query(uri, kind.projection, null, signal)?.use { load(it, Columns(it, kind)) }
        } catch (_: SecurityException) {
            // Media permission may change while a query is in flight, independently for each collection.
            null
        }
    }

    private enum class Kind(val mimePrefix: String, val fallbackName: String) {
        PHOTO("image/", "Photo"),
        VIDEO("video/", "Video");

        val projection = buildList {
            add(MediaStore.MediaColumns._ID)
            add(MediaStore.MediaColumns.VOLUME_NAME)
            add(MediaStore.MediaColumns.DISPLAY_NAME)
            add(MediaStore.MediaColumns.RELATIVE_PATH)
            add(MediaStore.MediaColumns.MIME_TYPE)
            add(MediaStore.MediaColumns.SIZE)
            add(MediaStore.MediaColumns.DATE_TAKEN)
            add(MediaStore.MediaColumns.DATE_ADDED)
            add(MediaStore.MediaColumns.DATE_MODIFIED)
            add(MediaStore.MediaColumns.WIDTH)
            add(MediaStore.MediaColumns.HEIGHT)
            if (mimePrefix == "video/") add(MediaStore.MediaColumns.DURATION)
            if (Build.VERSION.SDK_INT >= 30) add(MediaStore.MediaColumns.GENERATION_MODIFIED)
        }.toTypedArray()

        fun collection(volume: String): Uri = if (this == VIDEO) MediaStore.Video.Media.getContentUri(volume)
            else MediaStore.Images.Media.getContentUri(volume)
    }

    private class Columns(cursor: Cursor, private val kind: Kind) {
        private val id = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns._ID)
        private val volume = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.VOLUME_NAME)
        private val generation = cursor.getColumnIndex(MediaStore.MediaColumns.GENERATION_MODIFIED)
        private val name = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DISPLAY_NAME)
        private val path = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.RELATIVE_PATH)
        private val mime = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.MIME_TYPE)
        private val size = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.SIZE)
        private val taken = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DATE_TAKEN)
        private val added = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DATE_ADDED)
        private val modified = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DATE_MODIFIED)
        private val width = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.WIDTH)
        private val height = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.HEIGHT)
        private val duration = cursor.getColumnIndex(MediaStore.MediaColumns.DURATION)

        fun read(cursor: Cursor): LocalMedia {
            val rowId = cursor.getLong(id)
            val volumeName = cursor.getString(volume) ?: MediaStore.VOLUME_EXTERNAL_PRIMARY
            val content = kind.collection(volumeName)
            val directory = cursor.getString(path).orEmpty()
            val captured = cursor.getLong(taken).takeIf { it > 0 } ?: cursor.getLong(added) * 1000
            val displayName = cursor.getString(name).orEmpty().ifBlank { kind.fallbackName }
            val extension = displayName.substringAfterLast('.', "").lowercase(Locale.ROOT)
            val detectedMime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(extension)
            val mediaMime = sequenceOf(cursor.getString(mime), detectedMime)
                .filterNotNull().firstOrNull { it.startsWith(kind.mimePrefix) && !it.endsWith("/*") }
                ?: "${kind.mimePrefix}x-unknown"
            return LocalMedia(
                key = "$volumeName:$rowId",
                uri = ContentUris.withAppendedId(content, rowId),
                volume = volumeName,
                id = rowId,
                generation = if (generation < 0) 0 else cursor.getLong(generation),
                name = displayName,
                relativePath = directory,
                album = directory.trimEnd('/').substringAfterLast('/').ifBlank { "Other media" },
                mime = mediaMime,
                size = cursor.getLong(size),
                capturedAt = captured,
                modifiedAt = cursor.getLong(modified) * 1000,
                width = cursor.getInt(width),
                height = cursor.getInt(height),
                duration = if (duration < 0) 0 else cursor.getLong(duration),
            )
        }
    }
}
