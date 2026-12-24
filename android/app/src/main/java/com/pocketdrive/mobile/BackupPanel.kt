package com.pocketdrive.mobile

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.text.format.DateFormat
import android.text.format.Formatter
import android.view.View
import android.widget.Button
import android.widget.CheckBox
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import com.google.zxing.integration.android.IntentIntegrator
import com.pocketdrive.mobile.backup.AuthorizedFolder
import com.pocketdrive.mobile.backup.AutomaticBackup
import com.pocketdrive.mobile.backup.BackupEngine
import com.pocketdrive.mobile.backup.BackupPreferences
import com.pocketdrive.mobile.backup.BackupRecord
import com.pocketdrive.mobile.backup.BackupStatusRollup
import com.pocketdrive.mobile.backup.BackupStore
import com.pocketdrive.mobile.backup.Destination
import com.pocketdrive.mobile.backup.RemoteLibrary
import com.pocketdrive.mobile.backup.RemoteThumbnailCache
import com.pocketdrive.mobile.backup.StorageLocation
import com.pocketdrive.mobile.backup.signature
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.connection.PairingQr
import com.pocketdrive.mobile.connection.QrScannerActivity
import com.pocketdrive.mobile.connection.ServerConnection
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.transport.ApiFailure
import org.json.JSONException
import java.util.Date
import java.util.concurrent.Executors
import kotlin.concurrent.withLock

class BackupPanel(private val activity: Activity) {
    private val preferences = BackupPreferences(activity)
    private val connections = ServerConnection(activity)
    private val store = BackupStore(activity)
    private val engine = BackupEngine(activity, store)
    private val tasks = Executors.newSingleThreadExecutor()
    private val clock = Handler(Looper.getMainLooper())
    private val connectionLabel = TextView(activity)
    private val reconnect = Button(activity).apply { text = "Reconnect"; setOnClickListener { refresh() } }
    private val scan = Button(activity).apply { text = "Scan QR code"; setOnClickListener { scanCode() } }
    val header: View = column().apply {
        addView(connectionLabel)
        addView(LinearLayout(activity).apply {
            addView(reconnect)
            addView(scan)
        })
    }

    var onChanged: (() -> Unit)? = null
    private var details: LinearLayout? = null
    private var media = emptyList<LocalMedia>()
    private var records = mutableMapOf<String, BackupRecord>()
    private var knownLocations = emptyList<StorageLocation>()
    private var knownFolders = emptyList<AuthorizedFolder>()
    private var cachedReplicasByHash = emptyMap<String, List<com.pocketdrive.mobile.backup.RemoteReplica>>()
    private var lastProgressRefresh = 0L
    @Volatile private var session: ConnectedServer? = null
    @Volatile private var active = false
    @Volatile private var closed = false
    private var statusMessage = ""
    private var busy = false
    private var progress: BackupEngine.Progress? = null
    private var permissionAction: (() -> Unit)? = null
    private var deleteCandidates = emptyList<LocalMedia>()
    private val thumbCache = RemoteThumbnailCache(activity)
    private val library = RemoteLibrary(activity, thumbCache) { action -> submit(action = action) }
    private val tick = object : Runnable {
        override fun run() {
            if (active) refresh()
            if (!closed) clock.postDelayed(this, if (session == null) 30_000L else 120_000L)
        }
    }
    private val mediaChanged = Runnable { if (active) refresh() }
    private val observer = object : ContentObserver(clock) {
        override fun onChange(selfChange: Boolean) {
            clock.removeCallbacks(mediaChanged)
            clock.postDelayed(mediaChanged, 1_000)
        }
    }

    fun start() {
        activity.contentResolver.registerContentObserver(MediaStore.Files.getContentUri("external"), true, observer)
        redraw()
        submit {
            val local = engine.catalog.scan()
            store.index(local)
            seedLegacyLocationIfNeeded()
            val serverId = preferences.server
            val cached = cachedDestination()?.let(store::records).orEmpty()
            val locs = if (serverId.isNotBlank()) store.locations(serverId) else emptyList()
            val flds = if (serverId.isNotBlank()) store.folders(serverId) else emptyList()
            val reps = if (serverId.isNotBlank()) store.allReplicas(serverId).groupBy { it.sha256 } else emptyMap()
            ui {
                media = local
                records = cached.toMutableMap()
                knownLocations = locs
                knownFolders = flds
                cachedReplicasByHash = reps
                redraw()
                onChanged?.invoke()
                refresh()
            }
        }
        clock.postDelayed(tick, 30_000L)
    }

    fun resume() {
        active = true
        if (!busy && preferences.lastConnection > 0) refresh()
    }

    fun stop() { active = false }

    fun close() {
        closed = true
        active = false
        clock.removeCallbacksAndMessages(null)
        activity.contentResolver.unregisterContentObserver(observer)
        tasks.execute { store.close() }
        tasks.shutdown()
    }

    fun status(key: String): String = displayStatus(records[key])

    fun canBackup(): Boolean = session?.storage?.optBoolean("available") == true

    fun status(item: LocalMedia): String {
        val record = records[item.key]
        if (record != null && record.signature != item.signature()) {
            return if (record.remoteId != null) "modified" else "not_backed_up"
        }
        return displayStatus(record)
    }

    private fun displayStatus(record: BackupRecord?): String =
        when {
            record?.status == "backing_up" && progress == null -> "queued"
            record != null -> record.status
            preferences.server.isBlank() -> "unknown"
            else -> "not_backed_up"
        }

    fun backupDetails(mediaKey: String): String {
        val record = records[mediaKey]
        val locMap = knownLocations.associateBy { it.id }
        val connected = session != null
        val replicaLines = record?.hash?.let { cachedReplicasByHash[it] }
            ?.filter { it.state == "verified" }
            ?.map { rep ->
                val loc = locMap[rep.locationId]
                val statusText = when {
                    loc == null -> "Offline"
                    connected && loc.available -> "Available"
                    else -> "${loc.healthLabel()} (Offline)"
                }
                "Location  ${loc?.friendlyMount() ?: rep.locationId.take(8)} · $statusText"
            }.orEmpty()
        val fallbackDest = if (replicaLines.isEmpty()) {
            preferences.storage?.optString("name")?.takeIf { it.isNotBlank() }?.let { "Destination  $it" }
        } else null
        return (replicaLines + listOfNotNull(
            fallbackDest,
            record?.backedAt?.takeIf { it > 0 }?.let { "Last backup  ${date(it)}" },
            record?.verifiedAt?.takeIf { it > 0 }?.let { "Last verified  ${date(it)}" },
            record?.error?.let { "Backup error  $it" },
        )).joinToString("\n")
    }

    fun albumEnabled(album: String) = preferences.albumEnabled(album)

    fun setAlbumEnabled(album: String, enabled: Boolean) {
        preferences.setAlbumEnabled(album, enabled)
    }

    fun backup(keys: Collection<String>) = withOriginalPermission {
        val current = session?.takeIf { it.storage.optBoolean("available") }
        if (current == null) {
            statusMessage = "Connect to an available backup destination."
            redraw()
            return@withOriginalPermission
        }
        preferences.paused = false
        submit {
            BackupEngine.operations.withLock {
                val local = engine.catalog.scan()
                store.index(local)
                val target = engine.destination(current)
                engine.queue(target, local.filter { it.key in keys })
                publish(target, local)
                upload(current, local)
                publish(target, local)
            }
        }
    }

    fun dashboard(): View = ScrollView(activity).apply {
        details = column().also { addView(it) }
        drawDashboard()
    }

    fun settings(): View = column().apply {
            addView(CheckBox(activity).apply {
                text = "Automatic backup"
                isChecked = preferences.automatic
                setOnCheckedChangeListener { _, enabled ->
                    fun change() {
                        preferences.automatic = enabled
                        AutomaticBackup.schedule(activity, preferences)
                        if (enabled) refresh()
                    }
                    if (enabled) withOriginalPermission(::change) else change()
                }
            })
            addView(CheckBox(activity).apply {
                text = "Automatic backup only while charging"
                isChecked = preferences.charging
                setOnCheckedChangeListener { _, enabled ->
                    preferences.charging = enabled
                    AutomaticBackup.schedule(activity, preferences)
                }
            })
            addView(button("Select backup albums") { chooseAlbums() })
    }

    fun onPermissionResult(requestCode: Int, grantResults: IntArray): Boolean {
        if (requestCode != ORIGINAL_PERMISSION) return false
        val action = permissionAction
        permissionAction = null
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) action?.invoke()
        else {
            statusMessage = "Media location access allows PocketDrive to preserve original bytes and metadata."
            redraw()
        }
        return true
    }

    fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?): Boolean {
        if (requestCode == DELETE_REQUEST) {
            if (resultCode == Activity.RESULT_OK) refresh()
            return true
        }
        val scan = IntentIntegrator.parseActivityResult(requestCode, resultCode, data) ?: return false
        if (scan.contents == null) return true
        try {
            refresh(PairingQr.parse(scan.contents))
        } catch (_: JSONException) {
            statusMessage = "This is not a PocketDrive pairing QR code."
            redraw()
        } catch (error: IllegalArgumentException) {
            statusMessage = error.message ?: "The PocketDrive QR code is invalid."
            redraw()
        }
        return true
    }

    private fun scanCode() {
        IntentIntegrator(activity).setCaptureActivity(QrScannerActivity::class.java)
            .setDesiredBarcodeFormats(IntentIntegrator.QR_CODE).setPrompt("Scan the QR code shown on Windows")
            .setBeepEnabled(false).setOrientationLocked(true).initiateScan()
    }

    private fun refresh(qr: PairingQr? = null) {
        if (closed || busy && qr == null) return
        submit {
            val local = engine.catalog.scan()
            if (qr == null && connections.last() == null) {
                ui { media = local; redraw() }
                return@submit
            }
            val current = try {
                connections.connect(qr)
            } catch (error: Exception) {
                session = null
                publish(cachedDestination(), local)
                throw error
            }
            session = current
            preferences.connection(current.trusted.id, current.trusted.name, current.storage)
            val target = engine.destination(current)
            BackupEngine.operations.withLock {
                engine.reconcile(current, local)
                if (current.storage.optBoolean("available") && !preferences.paused) {
                    if (preferences.automatic && originalPermission() && AutomaticBackup.chargingAllowed(activity, preferences)) {
                        val saved = store.records(target)
                        engine.queue(target, local.filter {
                            preferences.albumEnabled(it.albumKey) && saved[it.key]?.status != "failed"
                        }, automatic = true)
                    }
                    publish(target, local)
                    upload(current, local)
                }
            }
            publish(target, local)
        }
    }

    private fun upload(current: ConnectedServer, local: List<LocalMedia>) {
        val target = engine.destination(current)
        try {
            engine.uploadQueue(current, local, { closed || preferences.paused },
                { preferences.automatic && preferences.albumEnabled(it.albumKey) &&
                    AutomaticBackup.chargingAllowed(activity, preferences) }) { value, row ->
                ui {
                    val changed = records[row.key]?.status != row.status
                    progress = value
                    records[row.key] = row
                    val now = android.os.SystemClock.elapsedRealtime()
                    if (changed || value == null || now - lastProgressRefresh >= 400) {
                        lastProgressRefresh = now
                        redraw()
                    }
                    if (changed) onChanged?.invoke()
                }
            }
        } catch (error: java.io.IOException) {
            session = if (error is ApiFailure && error.status in setOf(409, 503, 507)) {
                val storage = runCatching { current.open().use { it.storage() } }.getOrNull()
                storage?.let { current.copy(storage = it) }
            } else null
            publish(target, local)
            throw error
        }
    }

    private fun publish(target: Destination?, local: List<LocalMedia>) {
        val updated = target?.let(store::records).orEmpty()
        val serverId = target?.server ?: preferences.server
        val locs = if (serverId.isNotBlank()) store.locations(serverId) else emptyList()
        val flds = if (serverId.isNotBlank()) store.folders(serverId) else emptyList()
        val reps = if (serverId.isNotBlank()) store.allReplicas(serverId).groupBy { it.sha256 } else emptyMap()
        ui {
            media = local
            records = updated.toMutableMap()
            knownLocations = locs
            knownFolders = flds
            cachedReplicasByHash = reps
            redraw()
            onChanged?.invoke()
        }
    }

    private fun seedLegacyLocationIfNeeded() {
        val serverId = preferences.server.takeIf { it.isNotBlank() } ?: return
        val storageJson = preferences.storage ?: return
        val locId = storageJson.optString("id").takeIf { it.isNotBlank() } ?: return
        val existing = store.locations(serverId).firstOrNull { it.id == locId }
        if (existing == null || existing.name.startsWith("Previous destination (")) {
            store.upsertSingleLocation(StorageLocation.fromStorageJson(serverId, storageJson, selected = true))
        }
    }

    private fun submit(action: () -> Unit) {
        if (closed) return
        busy = true
        statusMessage = ""
        redraw()
        tasks.execute {
            try {
                action()
            } catch (error: Exception) {
                ui { statusMessage = error.message ?: "PocketDrive could not finish the operation." }
            } finally {
                ui { busy = false; redraw() }
            }
        }
    }

    private fun redraw() {
        val connected = session
        val storage = connected?.storage ?: preferences.storage
        val activeAvailable = connected?.storage?.optBoolean("available") == true
        val offlineBacked = media.count { status(it) == "backed_up_offline" }
        val pending = media.count { status(it) !in setOf("backed_up", "backed_up_offline") }
        val backup = records.values.maxOfOrNull { it.backedAt } ?: 0
        val freeBytes = storage?.let { if (it.has("freeBytes") && !it.isNull("freeBytes")) it.optLong("freeBytes") else null }
        val capBytes = storage?.let { if (it.has("capacityBytes") && !it.isNull("capacityBytes")) it.optLong("capacityBytes") else null }
        val summary = mutableListOf(
            if (connected == null) "System not connected" else "Connected to ${connected.trusted.name}",
            if (connected == null) "Last connection ${date(preferences.lastConnection)} · Cached backup status"
            else if (activeAvailable) BackupStatusRollup.formatCapacity(freeBytes, capBytes, true, ::bytes)
            else "Backup destination unavailable (${storage?.optString("name").orEmpty()})",
            "$pending pending" + (if (offlineBacked > 0) " · $offlineBacked backed up offline" else "") + " · Last backup ${date(backup)}",
        )
        progress?.let { summary += "Backing up ${it.name} · ${bytes(it.bytes)} of ${bytes(it.size)}" }
        if (statusMessage.isNotBlank()) summary += statusMessage
        connectionLabel.text = summary.joinToString("\n")
        reconnect.isEnabled = !busy
        reconnect.visibility = if (connected == null) View.VISIBLE else View.GONE
        scan.isEnabled = !busy
        drawDashboard()
    }

    private fun drawDashboard() {
        val container = details ?: return
        container.removeAllViews()
        val available = session?.storage?.optBoolean("available") == true
        val storage = session?.storage ?: preferences.storage
        val backedLive = media.count { status(it) == "backed_up" }
        val backedOffline = media.count { status(it) == "backed_up_offline" }
        val pending = media.filter { status(it) !in setOf("backed_up", "backed_up_offline") }
        val offlineItems = media.filter { status(it) == "backed_up_offline" }
        val failed = pending.filter { status(it) == "failed" }
        val videos = media.count { it.isVideo }
        container.addView(label("Backup", 24f))
        if (knownFolders.isNotEmpty()) {
            val f = knownFolders.first()
            container.addView(label("Folder: ${f.profileName} / ${f.displayName}", 14f))
        }
        container.addView(label(
            "${media.size - videos} photos · $videos videos\n" +
                "$backedLive backed up (available) · $backedOffline backed up (drive offline)\n" +
                "${pending.size} pending · ${failed.size} failed · ${bytes(pending.sumOf { it.size })} pending",
        ))
        container.addView(label("Last backup ${date(records.values.maxOfOrNull { it.backedAt } ?: 0L)}"))
        storage?.let {
            val free = if (it.has("freeBytes") && !it.isNull("freeBytes")) it.optLong("freeBytes") else null
            val cap = if (it.has("capacityBytes") && !it.isNull("capacityBytes")) it.optLong("capacityBytes") else null
            container.addView(label("${it.optString("name")}\n${BackupStatusRollup.formatCapacity(free, cap, available, ::bytes)}"))
        }
        if (knownLocations.isNotEmpty()) {
            val locLines = knownLocations.joinToString("\n") { loc ->
                val stateLabel = if (session != null) loc.healthLabel() else "${loc.healthLabel()} (Offline)"
                val activeTag = if (loc.isSelected) " [Active]" else ""
                "• ${loc.friendlyMount()}$activeTag — $stateLabel"
            }
            container.addView(label("Known storage locations:\n$locLines", 13f))
        }
        progress?.let {
            container.addView(ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
                max = 1000
                progress = if (it.size == 0L) max else (it.bytes * max / it.size).toInt()
            })
            val remaining = pending.sumOf { item ->
                val row = records[item.key]
                if (row?.status in setOf("queued", "backing_up")) (item.size - (row?.progress ?: 0L)).coerceAtLeast(0)
                else 0L
            }
            val eta = if (it.bytesPerSecond > 0) "About ${remaining / it.bytesPerSecond} s for the queue" else "Calculating"
            container.addView(label("${bytes(it.bytesPerSecond)}/s · $eta"))
        }
        container.addView(button("Back up now", available && !busy) { backup(pending.map { it.key }) })
        if (offlineItems.isNotEmpty()) {
            container.addView(button("Copy ${offlineItems.size} offline-backed items to active location", available && !busy) {
                backup(offlineItems.map { it.key })
            })
        }
        container.addView(button("Pause backup", available && !preferences.paused) { preferences.paused = true; redraw() })
        container.addView(button("Resume backup", available && preferences.paused && !busy) { preferences.paused = false; refresh() })
        container.addView(button("Cancel backup", available) {
            preferences.paused = true
            val current = session ?: return@button
            submit {
                BackupEngine.operations.withLock { engine.cancel(current) }
                publish(engine.destination(current), engine.catalog.scan())
            }
        })
        container.addView(button("Retry failed items", available && !busy && failed.isNotEmpty()) { backup(failed.map { it.key }) })
        container.addView(button("Select backup albums") { chooseAlbums() })
        container.addView(button(if (preferences.automatic) "Disable automatic backup" else "Enable automatic backup") {
            if (preferences.automatic) {
                preferences.automatic = false
                AutomaticBackup.schedule(activity, preferences)
                redraw()
            } else withOriginalPermission {
                preferences.automatic = true
                AutomaticBackup.schedule(activity, preferences)
                refresh()
            }
        })
        // Backup Library remains accessible offline using locally cached SQLite metadata & thumbnails.
        container.addView(button(if (available) "Backup library" else "Backup library (offline cache)",
            !busy && preferences.server.isNotBlank()) { openLibrary() })
        // Free Up Space strictly requires live verified backups on an available destination.
        container.addView(button("Free up space", available && !busy && backedLive > 0) { freeSpace() })
    }

    private fun chooseAlbums() {
        val albums = media.distinctBy { it.albumKey }.sortedBy { it.album }
        val enabled = BooleanArray(albums.size) { albumEnabled(albums[it].albumKey) }
        AlertDialog.Builder(activity).setTitle("Automatic backup albums")
            .setMultiChoiceItems(albums.map { it.album }.toTypedArray(), enabled) { _, which, checked -> enabled[which] = checked }
            .setPositiveButton("Save") { _, _ ->
                albums.forEachIndexed { index, item -> setAlbumEnabled(item.albumKey, enabled[index]) }
                onChanged?.invoke()
            }.setNegativeButton("Cancel", null).show()
    }

    private fun openLibrary() {
        val current = session
        val serverId = current?.trusted?.id ?: preferences.server.takeIf { it.isNotBlank() } ?: return
        submit {
            val activeTarget = current?.let(engine::destination) ?: cachedDestination()
            val known = activeTarget?.let(store::records).orEmpty()
            val local = engine.catalog.scan().mapNotNullTo(hashSetOf()) { item ->
                known[item.key]?.takeIf {
                    it.status in setOf("backed_up", "backed_up_offline") && it.signature == item.signature()
                }?.remoteId
            }
            val rows = store.allVerifiedManifest(serverId)
            val locMap = store.locations(serverId).associateBy { it.id }
            ui { library.show(current, rows, locMap, local) }
        }
    }

    private fun freeSpace() = withOriginalPermission {
        val current = session ?: return@withOriginalPermission
        val target = engine.destination(current)
        submit {
            val local = engine.catalog.scan()
            val known = store.records(target)
            val candidates = local.asSequence()
                .filter { known[it.key]?.status == "backed_up" && known[it.key]?.signature == it.signature() }
                .take(500).toList()
            ui {
                deleteCandidates = candidates
                if (candidates.isEmpty()) return@ui
                val names = candidates.take(20).joinToString("\n") { it.name } +
                    if (candidates.size > 20) "\nand ${candidates.size - 20} more" else ""
                AlertDialog.Builder(activity).setTitle("Free up mobile storage")
                    .setMessage("${candidates.size} files · ${bytes(candidates.sumOf { it.size })}\n$names\n\nThe Windows backup drive may hold the only remaining copy. PocketDrive will recheck each copy before requesting Android deletion.")
                    .setPositiveButton("Verify copies") { _, _ -> verifyDeletion(current, target) }
                    .setNegativeButton("Cancel", null).show()
            }
        }
    }

    private fun verifyDeletion(current: ConnectedServer, target: Destination) {
        val candidates = deleteCandidates
        submit {
            val now = connections.connect()
            require(engine.destination(now) == target && now.storage.optBoolean("available")) {
                "The expected backup destination is unavailable."
            }
            val known = store.records(target)
            val checked = now.open().use { api ->
                candidates.mapNotNull { item ->
                    val row = known[item.key] ?: return@mapNotNull null
                    val remote = row.remoteId ?: return@mapNotNull null
                    val local = engine.catalog.find(item.key) ?: return@mapNotNull null
                    if (session?.trusted?.id != current.trusted.id || local.signature() != item.signature()) return@mapNotNull null
                    val hash = engine.digest(local, fresh = true)
                    val verified = try {
                        api.verify(remote, target.id)
                    } catch (error: ApiFailure) {
                        if (error.status in setOf(404, 409)) return@mapNotNull null
                        throw error
                    }
                    local.takeIf { verified.getString("state") == "verified" && verified.getString("sha256") == hash &&
                        verified.getLong("size") == local.size && engine.catalog.find(local.key)?.signature() == local.signature() }
                }
            }
            ui {
                if (checked.isEmpty()) {
                    statusMessage = "No copies passed verification."
                    redraw()
                } else if (android.os.Build.VERSION.SDK_INT >= 30) {
                    val selected = BooleanArray(checked.size) { true }
                    val total = bytes(checked.sumOf { it.size })
                    AlertDialog.Builder(activity).setTitle("Verified copies · $total")
                        .setMultiChoiceItems(checked.map { it.name }.toTypedArray(), selected) { _, index, delete ->
                            selected[index] = delete
                        }
                        .setPositiveButton("Delete selected local copies") { _, _ ->
                            val uris = checked.filterIndexed { index, _ -> selected[index] }.map { it.uri }
                            if (uris.isNotEmpty()) {
                                val consent = MediaStore.createDeleteRequest(activity.contentResolver, uris)
                                activity.startIntentSenderForResult(consent.intentSender, DELETE_REQUEST, null, 0, 0, 0)
                            }
                        }
                        .setNegativeButton("Cancel", null).show()
                } else {
                    statusMessage = "Batch deletion requires Android 11 or later. Use the viewer to remove individual copies."
                    redraw()
                }
            }
        }
    }

    private fun withOriginalPermission(action: () -> Unit) {
        if (originalPermission()) action()
        else {
            permissionAction = action
            activity.requestPermissions(arrayOf(Manifest.permission.ACCESS_MEDIA_LOCATION), ORIGINAL_PERMISSION)
        }
    }

    private fun originalPermission() = activity.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) ==
        PackageManager.PERMISSION_GRANTED

    private fun cachedDestination(): Destination? =
        preferences.storage?.optString("id")?.takeIf { it.isNotBlank() && preferences.server.isNotBlank() }
            ?.let { Destination(preferences.server, it) }

    private fun ui(action: () -> Unit) = activity.runOnUiThread { if (!closed && !activity.isFinishing) action() }
    private fun column() = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        val pad = (14 * resources.displayMetrics.density).toInt()
        setPadding(pad, pad / 2, pad, pad / 2)
    }
    private fun label(value: String, size: Float = 16f) = TextView(activity).apply { text = value; textSize = size }
    private fun button(title: String, enabled: Boolean = true, action: () -> Unit) = Button(activity).apply {
        text = title
        isEnabled = enabled
        setOnClickListener { action() }
    }
    private fun bytes(value: Long) = Formatter.formatShortFileSize(activity, value)
    private fun date(value: Long) = if (value <= 0) "never" else DateFormat.getDateFormat(activity).format(Date(value))

    companion object {
        private const val ORIGINAL_PERMISSION = 716
        private const val DELETE_REQUEST = 717
    }
}
