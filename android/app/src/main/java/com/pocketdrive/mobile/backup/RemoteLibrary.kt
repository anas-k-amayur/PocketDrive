package com.pocketdrive.mobile.backup

import android.app.Activity
import android.app.AlertDialog
import android.content.ContentUris
import android.content.ContentValues
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Typeface
import android.media.MediaDataSource
import android.media.MediaPlayer
import android.provider.MediaStore
import android.text.format.DateFormat
import android.text.format.Formatter
import android.util.LruCache
import android.view.Gravity
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.Button
import android.widget.HorizontalScrollView
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.gallery.MediaCatalog
import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.hexDigest
import java.io.IOException
import java.security.MessageDigest
import java.util.Date
import java.util.concurrent.Executors

class RemoteLibrary(
    private val activity: Activity,
    private val store: BackupStore,
    private val diskCache: RemoteThumbnailCache,
    private val work: (() -> Unit) -> Unit,
    private val onDeleteRequested: (OfflineLibraryItem) -> Unit,
    private val onMarkMissing: (String, String, String) -> Unit,
    private val onRestored: () -> Unit,
) {
    private enum class LibraryFilter(val title: String) {
        ALL("All"),
        AVAILABLE("Available"),
        OFFLINE("Offline"),
        MISSING("Missing"),
        SERVER_ONLY("Server only"),
    }

    fun show(session: ConnectedServer?, allItems: List<OfflineLibraryItem>) {
        val density = activity.resources.displayMetrics.density
        val pad = (10 * density).toInt()
        var currentFilter = LibraryFilter.ALL
        var filteredItems = allItems

        val container = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, pad / 2)
        }
        val filterRow = LinearLayout(activity)
        val filterScroller = HorizontalScrollView(activity).apply {
            isHorizontalScrollBarEnabled = false
            addView(filterRow)
        }
        val summaryText = TextView(activity).apply {
            textSize = 12f
            setPadding(0, pad / 2, 0, pad / 2)
        }
        val emptyText = TextView(activity).apply {
            textSize = 14f
            gravity = Gravity.CENTER
            setPadding(pad, pad * 2, pad, pad * 2)
        }
        val list = ListView(activity)

        val thumbnails = Executors.newFixedThreadPool(2)
        val cache = object : LruCache<String, Bitmap>(8 * 1024 * 1024) {
            override fun sizeOf(key: String, value: Bitmap) = value.allocationByteCount
        }
        val api = session?.open()
        val missingThumbs = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()

        val adapter = object : BaseAdapter() {
            override fun getCount() = filteredItems.size
            override fun getItem(position: Int) = filteredItems[position]
            override fun getItemId(position: Int) = position.toLong()
            override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
                val row = (convertView as? LinearLayout) ?: LinearLayout(activity).apply {
                    gravity = Gravity.CENTER_VERTICAL
                    setPadding(pad / 2, pad / 2, pad / 2, pad / 2)
                    val size = (58 * density).toInt()
                    addView(ImageView(activity).apply {
                        scaleType = ImageView.ScaleType.CENTER_CROP
                        setBackgroundColor(0x22888888)
                    }, size, size)
                    addView(TextView(activity).apply {
                        setPadding((12 * density).toInt(), (4 * density).toInt(), (6 * density).toInt(), (4 * density).toInt())
                        textSize = 13f
                    }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                }
                val item = getItem(position)
                val image = row.getChildAt(0) as ImageView
                val label = row.getChildAt(1) as TextView
                val rowKey = item.assetId
                row.tag = rowKey

                val locSummary = item.replicas.joinToString("; ") { rep ->
                    val repState = when {
                        rep.media.state == "missing" -> "Missing"
                        rep.locationAvailable -> "Available"
                        else -> "${rep.healthLabel} (Offline)"
                    }
                    "${rep.friendlyMount} · $repState"
                }
                label.text = "${item.name}\n${item.presenceBadge()} · ${item.statusBadge()} · ${item.album}\n$locSummary"

                val cached = cache.get(item.sha256)
                image.setImageBitmap(cached)
                if (cached == null && !missingThumbs.contains(item.sha256) && !thumbnails.isShutdown) {
                    thumbnails.execute {
                        val loaded = diskCache.get(item.sha256) ?: if (api != null) {
                            runCatching {
                                api.thumbnail(item.primaryReplica.id).use { resp ->
                                    val bytes = resp.body?.bytes() ?: return@use null
                                    diskCache.save(item.sha256, bytes)
                                    BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                                }
                            }.getOrNull()
                        } else null
                        if (loaded == null) missingThumbs.add(item.sha256) else {
                            cache.put(item.sha256, loaded)
                            activity.runOnUiThread { if (row.tag == rowKey) image.setImageBitmap(loaded) }
                        }
                    }
                }
                return row
            }
        }
        list.adapter = adapter

        fun applyFilter() {
            filteredItems = when (currentFilter) {
                LibraryFilter.ALL -> allItems
                LibraryFilter.AVAILABLE -> allItems.filter { it.status == LibraryItemStatus.AVAILABLE_ON_DRIVE }
                LibraryFilter.OFFLINE -> allItems.filter { it.status == LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED }
                LibraryFilter.MISSING -> allItems.filter { it.status == LibraryItemStatus.MISSING_ON_DRIVE }
                LibraryFilter.SERVER_ONLY -> allItems.filter { !it.isLocalOnAndroid }
            }
            val availCount = allItems.count { it.status == LibraryItemStatus.AVAILABLE_ON_DRIVE }
            val offlineCount = allItems.count { it.status == LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED }
            val missingCount = allItems.count { it.status == LibraryItemStatus.MISSING_ON_DRIVE }
            summaryText.text = "${allItems.size} items · $availCount available · $offlineCount offline · $missingCount missing"
            adapter.notifyDataSetChanged()
            emptyText.visibility = if (filteredItems.isEmpty()) View.VISIBLE else View.GONE
            list.visibility = if (filteredItems.isEmpty()) View.GONE else View.VISIBLE
            emptyText.text = if (allItems.isEmpty()) {
                "There are no cached or verified backups yet."
            } else {
                "No backed-up items match '${currentFilter.title}'."
            }
            filterRow.removeAllViews()
            for (choice in LibraryFilter.entries) {
                filterRow.addView(Button(activity).apply {
                    text = choice.title
                    textSize = 12f
                    setTypeface(null, if (choice == currentFilter) Typeface.BOLD else Typeface.NORMAL)
                    alpha = if (choice == currentFilter) 1f else 0.72f
                    setOnClickListener {
                        currentFilter = choice
                        applyFilter()
                    }
                })
            }
        }

        container.addView(filterScroller)
        container.addView(summaryText)
        container.addView(emptyText)
        container.addView(list, LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            (420 * density).toInt(),
        ))
        applyFilter()

        val title = if (session != null) "Offline Backup Library" else "Offline Backup Library (Offline)"
        val parentDialog = AlertDialog.Builder(activity)
            .setTitle(title)
            .setView(container)
            .setNegativeButton("Close", null)
            .create()
        list.setOnItemClickListener { _, _, index, _ ->
            val item = filteredItems[index]
            open(session, item, onStateUpdated = { parentDialog.dismiss() })
        }
        parentDialog.setOnDismissListener {
            thumbnails.shutdownNow()
            api?.close()
            cache.evictAll()
        }
        parentDialog.show()
    }

    /** Selected by Places after checking folder, replica state and live storage availability. */
    fun open(session: ConnectedServer, item: RemoteMedia) {
        val replica = LibraryReplicaEntry(item,item.locationName,item.locationName,"",true)
        open(session, OfflineLibraryItem(item.assetId,item.name,item.album,item.path,item.mime,item.size,
            item.hash,item.captured,item.modified,LibraryItemStatus.AVAILABLE_ON_DRIVE,false,listOf(replica),
            item,item,diskCache.exists(item.hash)),onRestored)
    }

    private fun open(session: ConnectedServer?, item: OfflineLibraryItem, onStateUpdated: () -> Unit) {
        val density = activity.resources.displayMetrics.density
        val pad = (12 * density).toInt()
        val height = (280 * density).toInt()

        val dialog = AlertDialog.Builder(activity).setTitle(item.name).create()
        val body = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, pad / 2)
        }
        val dateText = if (item.capturedAt > 0) DateFormat.getDateFormat(activity).format(Date(item.capturedAt)) else "Unknown date"
        val locLines = item.replicas.joinToString("\n") { rep ->
            val state = when {
                rep.media.state == "missing" -> "Missing on drive"
                rep.locationAvailable -> "Available"
                else -> "${rep.healthLabel} (Offline)"
            }
            "• ${rep.friendlyMount} — $state"
        }
        body.addView(TextView(activity).apply {
            text = "${item.album} · ${Formatter.formatFileSize(activity, item.size)} · $dateText\n" +
                "Status: ${item.presenceBadge()} · ${item.statusBadge()}\n" +
                "Backup locations:\n$locLines"
            textSize = 13f
        })
        val statusBanner = TextView(activity).apply {
            textSize = 13f
            setTypeface(null, Typeface.BOLD)
            setPadding(0, pad / 2, 0, pad / 2)
        }
        body.addView(statusBanner)
        val previewFrame = LinearLayout(activity).apply { orientation = LinearLayout.VERTICAL }
        body.addView(previewFrame)
        dialog.setView(body)
        dialog.setButton(AlertDialog.BUTTON_NEGATIVE, "Close") { _, _ -> }

        fun showOfflineOrMissingPreview(message: String, showWarningColor: Boolean) {
            previewFrame.removeAllViews()
            statusBanner.text = message
            statusBanner.setTextColor(if (showWarningColor) 0xFFA32227.toInt() else 0xFFA14F10.toInt())
            val preview = ImageView(activity).apply {
                scaleType = ImageView.ScaleType.FIT_CENTER
                setBackgroundColor(0x18888888)
            }
            val thumbNote = TextView(activity).apply {
                textSize = 12f
                setPadding(0, pad / 3, 0, 0)
            }
            previewFrame.addView(preview, ViewGroup.LayoutParams.MATCH_PARENT, height)
            previewFrame.addView(thumbNote)
            work {
                val bmp = diskCache.get(item.sha256)
                activity.runOnUiThread {
                    if (dialog.isShowing) {
                        preview.setImageBitmap(bmp)
                        thumbNote.text = if (bmp != null) "Showing cached thumbnail preview."
                        else "No cached thumbnail is stored on this phone yet."
                    }
                }
            }
            dialog.getButton(AlertDialog.BUTTON_POSITIVE)?.visibility = View.GONE
            if (!showWarningColor) {
                dialog.getButton(AlertDialog.BUTTON_NEUTRAL)?.visibility = View.GONE
            }
        }

        val downloadTarget = item.downloadReplica
        if (session == null || item.status == LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED) {
            showOfflineOrMissingPreview(OfflineLibraryModel.DISCONNECTED_MESSAGE, showWarningColor = false)
            dialog.show()
            return
        }

        if (item.status == LibraryItemStatus.MISSING_ON_DRIVE || downloadTarget == null) {
            showOfflineOrMissingPreview(OfflineLibraryModel.MISSING_MESSAGE, showWarningColor = true)
            dialog.setButton(AlertDialog.BUTTON_NEUTRAL, "Remove missing record") { _, _ ->
                onStateUpdated()
                onDeleteRequested(item)
            }
            dialog.show()
            return
        }

        // Connected and verified replica exists on an available drive.
        statusBanner.text = "Connected backup available."
        statusBanner.setTextColor(0xFF1A693B.toInt())
        dialog.setButton(AlertDialog.BUTTON_POSITIVE, "Download to Mobile") { _, _ ->
            work {
                try {
                    restore(session, downloadTarget)
                    activity.runOnUiThread {
                        Toast.makeText(activity, "Restored ${downloadTarget.name} to device.", Toast.LENGTH_SHORT).show()
                        onRestored()
                    }
                } catch (error: ApiFailure) {
                    if (error.status == 404 || error.status == 409) {
                        onMarkMissing(session.trusted.id, downloadTarget.locationId, downloadTarget.id)
                        activity.runOnUiThread {
                            Toast.makeText(activity, OfflineLibraryModel.MISSING_MESSAGE, Toast.LENGTH_LONG).show()
                            onRestored()
                        }
                    } else if (error.status == 503) {
                        activity.runOnUiThread {
                            Toast.makeText(activity, OfflineLibraryModel.DISCONNECTED_MESSAGE, Toast.LENGTH_LONG).show()
                        }
                    } else {
                        activity.runOnUiThread {
                            Toast.makeText(activity, error.message ?: "Restore failed.", Toast.LENGTH_LONG).show()
                        }
                    }
                } catch (error: Exception) {
                    activity.runOnUiThread {
                        Toast.makeText(activity, error.message ?: "Could not restore media.", Toast.LENGTH_LONG).show()
                    }
                }
            }
        }
        dialog.setButton(AlertDialog.BUTTON_NEUTRAL, "Delete Backup") { _, _ ->
            onStateUpdated()
            onDeleteRequested(item)
        }

        if (item.isVideo) {
            val surface = SurfaceView(activity)
            val player = MediaPlayer()
            val toggle = Button(activity).apply {
                text = "Play / Pause"
                isEnabled = false
                setOnClickListener { if (player.isPlaying) player.pause() else player.start() }
            }
            previewFrame.addView(surface, ViewGroup.LayoutParams.MATCH_PARENT, height)
            previewFrame.addView(toggle)
            val source = RemoteVideo(session.open(), downloadTarget) { status ->
                if (status == 404 || status == 409) {
                    onMarkMissing(session.trusted.id, downloadTarget.locationId, downloadTarget.id)
                    activity.runOnUiThread {
                        if (dialog.isShowing) showOfflineOrMissingPreview(OfflineLibraryModel.MISSING_MESSAGE, showWarningColor = true)
                    }
                } else if (status == 503) {
                    activity.runOnUiThread {
                        if (dialog.isShowing) showOfflineOrMissingPreview(OfflineLibraryModel.DISCONNECTED_MESSAGE, showWarningColor = false)
                    }
                }
            }
            surface.holder.addCallback(object : SurfaceHolder.Callback {
                override fun surfaceCreated(holder: SurfaceHolder) {
                    player.setDisplay(holder)
                    try {
                        player.setDataSource(source)
                        player.setOnPreparedListener { toggle.isEnabled = true; it.start() }
                        player.setOnErrorListener { _, _, _ ->
                            toggle.text = "Video unavailable"
                            toggle.isEnabled = false
                            true
                        }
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
            previewFrame.addView(photo, ViewGroup.LayoutParams.MATCH_PARENT, height)
            previewFrame.addView(loading)
            work {
                var missingDetected = false
                var disconnectedDetected = false
                val image = try {
                    session.open().use { api ->
                        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                        api.media(downloadTarget.id).use { BitmapFactory.decodeStream(it.body?.byteStream(), null, options) }
                        options.inJustDecodeBounds = false
                        options.inSampleSize = 1
                        while (maxOf(options.outWidth, options.outHeight) / options.inSampleSize > 2048) {
                            options.inSampleSize *= 2
                        }
                        api.media(downloadTarget.id).use { BitmapFactory.decodeStream(it.body?.byteStream(), null, options) }
                    }
                } catch (error: ApiFailure) {
                    if (error.status == 404 || error.status == 409) {
                        missingDetected = true
                        onMarkMissing(session.trusted.id, downloadTarget.locationId, downloadTarget.id)
                    } else if (error.status == 503) {
                        disconnectedDetected = true
                    }
                    null
                } catch (_: Exception) {
                    null
                }
                activity.runOnUiThread {
                    if (!dialog.isShowing) return@runOnUiThread
                    when {
                        missingDetected -> showOfflineOrMissingPreview(OfflineLibraryModel.MISSING_MESSAGE, showWarningColor = true)
                        disconnectedDetected -> showOfflineOrMissingPreview(OfflineLibraryModel.DISCONNECTED_MESSAGE, showWarningColor = false)
                        image != null -> {
                            photo.setImageBitmap(image)
                            loading.text = ""
                        }
                        else -> {
                            photo.setImageBitmap(diskCache.get(item.sha256))
                            loading.text = "Full photo unavailable. Showing cached preview."
                        }
                    }
                }
            }
        }
        dialog.show()
    }

    fun restore(session: ConnectedServer, item: RemoteMedia) {
        val video = item.mime.startsWith("video/")
        require(video || item.mime.startsWith("image/")) { "Unsupported media type for restore." }
        val collection = if (video) MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        else MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        val relativePath = OfflineLibraryModel.resolveRestoreRelativePath(item.path, item.mime)
        val resolver = activity.contentResolver
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, item.name)
            put(MediaStore.MediaColumns.MIME_TYPE, item.mime)
            put(MediaStore.MediaColumns.RELATIVE_PATH, relativePath)
            if (item.captured > 0L) put(MediaStore.MediaColumns.DATE_TAKEN, item.captured)
            if (item.modified > 0L) put(MediaStore.MediaColumns.DATE_MODIFIED, item.modified / 1000L)
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        val uri = try {
            resolver.insert(collection, values)
        } catch (error: SecurityException) {
            throw IOException("Storage permission refused restore. Check Android media permissions.", error)
        } ?: throw IOException("Android could not create the restored copy.")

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
                    val actualHash = digest.digest().hexDigest()
                    if (size != item.size || !OfflineLibraryModel.verifySha256OrNull(item.hash, actualHash)) {
                        throw IOException("The restored media did not pass SHA-256 verification.")
                    }
                }
            }
            published = resolver.update(
                uri,
                ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) },
                null,
                null,
            ) == 1
            if (!published) throw IOException("Android could not publish the restored copy.")

            // Update local index and backup status immediately so the restored copy shows as backed up.
            val rowId = runCatching { ContentUris.parseId(uri) }.getOrNull()
            if (rowId != null) {
                val localKey = "${MediaStore.VOLUME_EXTERNAL_PRIMARY}:$rowId"
                val restoredLocal = MediaCatalog(activity).find(localKey)
                if (restoredLocal != null) {
                    store.index(listOf(restoredLocal))
                    if (item.hash.isNotBlank()) store.saveHash(restoredLocal, item.hash)
                    store.writableDatabase.execSQL("INSERT OR REPLACE INTO place_restore VALUES(?,?,?,?,?)",
                        arrayOf(session.trusted.id,item.folderId,item.assetId,restoredLocal.key,restoredLocal.signature()))
                    com.pocketdrive.mobile.places.Places.refresh(activity)
                    val target = Destination(session.trusted.id, item.locationId.ifBlank { session.storage.optString("id") })
                    store.save(
                        target,
                        BackupRecord(
                            key = restoredLocal.key,
                            signature = restoredLocal.signature(),
                            hash = item.hash.ifBlank { null },
                            status = "backed_up",
                            remoteId = item.id,
                            backedAt = item.backedUp,
                            verifiedAt = System.currentTimeMillis(),
                            operation = null,
                            transfer = null,
                            progress = restoredLocal.size,
                            error = null,
                        ),
                    )
                }
            }
        } finally {
            if (!published) runCatching { resolver.delete(uri, null, null) }
        }
    }
}

private class RemoteVideo(
    private val api: PocketDriveApi,
    private val item: RemoteMedia,
    private val onHttpError: (Int) -> Unit,
) : MediaDataSource() {
    private var start = -1L
    private var window = ByteArray(0)

    @Synchronized
    override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
        if (size == 0) return 0
        if (position >= item.size) return -1
        if (position < start || position >= start + window.size) {
            val count = minOf(512L * 1024, item.size - position)
            val last = position + count - 1
            try {
                api.media(item.id, stream = true, range = "bytes=$position-$last").use { response ->
                    val data = response.body ?: throw IOException("Windows returned no video data.")
                    if (response.code != 206 || response.header("Content-Range") != "bytes $position-$last/${item.size}" ||
                        data.contentLength() != count) throw IOException("Windows returned an unexpected video range.")
                    window = data.bytes()
                    start = position
                }
            } catch (error: ApiFailure) {
                onHttpError(error.status)
                throw error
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
