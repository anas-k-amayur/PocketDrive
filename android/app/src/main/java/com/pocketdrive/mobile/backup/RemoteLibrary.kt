package com.pocketdrive.mobile.backup

import android.app.Activity
import android.app.AlertDialog
import android.content.ContentValues
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaDataSource
import android.media.MediaPlayer
import android.provider.MediaStore
import android.util.LruCache
import android.view.Gravity
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.hexDigest
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.Executors

class RemoteLibrary(
    private val activity: Activity,
    private val diskCache: RemoteThumbnailCache,
    private val work: (() -> Unit) -> Unit,
) {
    fun show(
        session: ConnectedServer?,
        entries: List<RemoteMedia>,
        locations: Map<String, StorageLocation>,
        local: Set<String>,
    ) {
        val list = ListView(activity)
        val thumbnails = Executors.newFixedThreadPool(2)
        val cache = object : LruCache<String, Bitmap>(8 * 1024 * 1024) {
            override fun sizeOf(key: String, value: Bitmap) = value.allocationByteCount
        }
        val api = session?.open()
        val missing = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()
        list.adapter = object : BaseAdapter() {
            override fun getCount() = entries.size
            override fun getItem(position: Int) = entries[position]
            override fun getItemId(position: Int) = position.toLong()
            override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
                val row = (convertView as? LinearLayout) ?: LinearLayout(activity).apply {
                    gravity = Gravity.CENTER_VERTICAL
                    val size = (56 * resources.displayMetrics.density).toInt()
                    addView(ImageView(activity).apply { scaleType = ImageView.ScaleType.CENTER_CROP }, size, size)
                    addView(TextView(activity).apply { setPadding(20, 12, 8, 12) })
                }
                val item = getItem(position)
                val image = row.getChildAt(0) as ImageView
                val id = item.id
                row.tag = id
                val loc = locations[item.locationId]
                val locText = if (loc != null) {
                    val state = if (session != null && loc.available) "Available" else "${loc.healthLabel()} (Offline)"
                    "${loc.friendlyMount()} · $state"
                } else if (session == null) "Offline metadata" else "Backup location"
                val presence = if (id in local) "Local · Verified backup" else "Server only"
                (row.getChildAt(1) as TextView).text = "${item.name}\n$presence · ${item.album}\n$locText"
                val cached = cache.get(item.hash)
                image.setImageBitmap(cached)
                if (cached == null && !missing.contains(item.hash) && !thumbnails.isShutdown) {
                    thumbnails.execute {
                        val loaded = diskCache.get(item.hash) ?: if (api != null) {
                            runCatching {
                                api.thumbnail(id).use { resp ->
                                    val bytes = resp.body?.bytes() ?: return@use null
                                    diskCache.save(item.hash, bytes)
                                    BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                                }
                            }.getOrNull()
                        } else null
                        if (loaded == null) missing.add(item.hash) else {
                            cache.put(item.hash, loaded)
                            activity.runOnUiThread { if (row.tag == id) image.setImageBitmap(loaded) }
                        }
                    }
                }
                return row
            }
        }
        list.setOnItemClickListener { _, _, index, _ ->
            val item = entries[index]
            open(session, item, locations[item.locationId])
        }
        val title = if (session != null) "Backup library" else "Backup library (Offline cache)"
        AlertDialog.Builder(activity).setTitle(title).apply {
            if (entries.isEmpty()) setMessage("There are no cached or verified backups yet.") else setView(list)
        }.setNegativeButton("Close", null).create().apply {
            setOnDismissListener { thumbnails.shutdownNow(); api?.close(); cache.evictAll() }
            show()
        }
    }

    private fun open(session: ConnectedServer?, item: RemoteMedia, loc: StorageLocation?) {
        val locAvailable = session != null && (loc?.available == true || session.storage.optBoolean("available", false))
        val dialog = AlertDialog.Builder(activity).setTitle(item.name).create()
        val locLabel = loc?.let { "${it.friendlyMount()} · ${if (session != null) it.healthLabel() else "Drive offline"}" }
            ?: if (session == null) "Windows server offline" else "Unknown location"
        val body = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            addView(TextView(activity).apply {
                text = "${item.album} · ${android.text.format.Formatter.formatFileSize(activity, item.size)}\nLocation: $locLabel"
            })
        }
        dialog.setView(body)
        dialog.setButton(AlertDialog.BUTTON_NEGATIVE, "Close") { _, _ -> }
        if (locAvailable && session != null) {
            dialog.setButton(AlertDialog.BUTTON_POSITIVE, "Restore to gallery") { _, _ ->
                work {
                    restore(session, item)
                    activity.runOnUiThread {
                        android.widget.Toast.makeText(activity, "Restored ${item.name}", android.widget.Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }
        val height = (300 * activity.resources.displayMetrics.density).toInt()
        if (!locAvailable || session == null) {
            val preview = ImageView(activity).apply { scaleType = ImageView.ScaleType.FIT_CENTER }
            val note = TextView(activity).apply {
                text = "Previously backed up to ${loc?.friendlyMount() ?: "external storage"}. Drive or server is currently unavailable — showing cached preview."
            }
            body.addView(note)
            body.addView(preview, ViewGroup.LayoutParams.MATCH_PARENT, height)
            work {
                val bmp = diskCache.get(item.hash)
                activity.runOnUiThread {
                    if (dialog.isShowing) {
                        preview.setImageBitmap(bmp)
                        if (bmp == null) note.append("\nNo cached thumbnail stored yet.")
                    }
                }
            }
            dialog.show()
            return
        }

        if (item.mime.startsWith("video/")) {
            val surface = SurfaceView(activity)
            val player = MediaPlayer()
            val toggle = Button(activity).apply {
                text = "Play / Pause"
                isEnabled = false
                setOnClickListener { if (player.isPlaying) player.pause() else player.start() }
            }
            body.addView(surface, ViewGroup.LayoutParams.MATCH_PARENT, height)
            body.addView(toggle)
            val source = RemoteVideo(session.open(), item)
            surface.holder.addCallback(object : SurfaceHolder.Callback {
                override fun surfaceCreated(holder: SurfaceHolder) {
                    player.setDisplay(holder)
                    try {
                        player.setDataSource(source)
                        player.setOnPreparedListener { toggle.isEnabled = true; it.start() }
                        player.setOnErrorListener { _, _, _ -> toggle.text = "Video unavailable"; toggle.isEnabled = false; true }
                        player.prepareAsync()
                    } catch (_: Exception) {
                        toggle.text = "Video unavailable"
                    }
                }
                override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) = Unit
                override fun surfaceDestroyed(holder: SurfaceHolder) = Unit
            })
            dialog.setOnDismissListener { player.release(); source.close() }
        } else {
            val photo = ImageView(activity).apply { scaleType = ImageView.ScaleType.FIT_CENTER }
            val loading = TextView(activity).apply { text = "Loading photo…" }
            body.addView(photo, ViewGroup.LayoutParams.MATCH_PARENT, height)
            body.addView(loading)
            work {
                val image = runCatching {
                    session.open().use { api ->
                        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                        api.media(item.id).use { BitmapFactory.decodeStream(it.body?.byteStream(), null, options) }
                        options.inJustDecodeBounds = false
                        options.inSampleSize = 1
                        while (maxOf(options.outWidth, options.outHeight) / options.inSampleSize > 2048) {
                            options.inSampleSize *= 2
                        }
                        api.media(item.id).use { BitmapFactory.decodeStream(it.body?.byteStream(), null, options) }
                    }
                }.getOrNull() ?: diskCache.get(item.hash)
                activity.runOnUiThread {
                    if (dialog.isShowing) {
                        photo.setImageBitmap(image)
                        loading.text = if (image == null) "Photo unavailable" else ""
                    }
                }
            }
        }
        dialog.show()
    }

    private fun restore(session: ConnectedServer, item: RemoteMedia) {
        val video = item.mime.startsWith("video/")
        require(video || item.mime.startsWith("image/"))
        val collection = if (video) MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        else MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        val resolver = activity.contentResolver
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, item.name)
            put(MediaStore.MediaColumns.MIME_TYPE, item.mime)
            put(MediaStore.MediaColumns.RELATIVE_PATH, if (video) "Movies/PocketDrive" else "Pictures/PocketDrive")
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        val uri = resolver.insert(collection, values) ?: throw IOException("Android could not create the restored copy.")
        var published = false
        try {
            val digest = MessageDigest.getInstance("SHA-256")
            session.open().use { api ->
                api.media(item.id).use { response ->
                    val input = response.body?.byteStream() ?: throw IOException("Windows returned no media.")
                    val buffer = ByteArray(128 * 1024)
                    var size = 0L
                    val output = resolver.openOutputStream(uri) ?: throw IOException("Android could not open the restored copy.")
                    output.use {
                        while (true) {
                            val count = input.read(buffer)
                            if (count < 0) break
                            size += count
                            if (size > item.size) throw IOException("The backup has an unexpected size.")
                            digest.update(buffer, 0, count)
                            it.write(buffer, 0, count)
                        }
                    }
                    if (size != item.size || digest.digest().hexDigest() != item.hash) {
                        throw IOException("The restored media did not pass integrity verification.")
                    }
                }
            }
            published = resolver.update(uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) },
                null, null) == 1
            if (!published) throw IOException("Android could not publish the restored copy.")
        } finally {
            if (!published) resolver.delete(uri, null, null)
        }
    }
}

private class RemoteVideo(private val api: PocketDriveApi, private val item: RemoteMedia) : MediaDataSource() {
    private var start = -1L
    private var window = ByteArray(0)

    @Synchronized
    override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
        if (size == 0) return 0
        if (position >= item.size) return -1
        if (position < start || position >= start + window.size) {
            val count = minOf(512L * 1024, item.size - position)
            val last = position + count - 1
            api.media(item.id, stream = true, range = "bytes=$position-$last").use { response ->
                val data = response.body ?: throw IOException("Windows returned no video data.")
                if (response.code != 206 || response.header("Content-Range") != "bytes $position-$last/${item.size}" ||
                    data.contentLength() != count) throw IOException("Windows returned an unexpected video range.")
                window = data.bytes()
                start = position
            }
        }
        val index = (position - start).toInt()
        val count = minOf(size, window.size - index)
        window.copyInto(buffer, offset, index, index + count)
        return count
    }

    override fun getSize() = item.size

    override fun close() { api.close() }
}
